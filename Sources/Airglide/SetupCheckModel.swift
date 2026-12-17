import Foundation

extension Notification.Name {
    /// Opens the setup view after a spoken or typed setup check found something to fix.
    static let openSetupCheck = Notification.Name("AirglideOpenSetupCheck")
}

extension Settings {
    /// The local Mac tools model that --local starts with.
    static let localLaunch = Settings(provider: .tools, endpoint: Provider.tools.endpoint, model: "local")
}

extension SetupFacts {
    /// Reads what macOS reports now and whether a key is saved. Nothing is sent over the network.
    @MainActor
    static func current(settings: Settings, defaults: UserDefaults = .standard) async -> SetupFacts {
        let permissions = LivePermissionClient().snapshot(
            requestedScreen: defaults.bool(forKey: PermissionsCoordinator.requestedScreenKey),
            requestedControl: defaults.bool(forKey: PermissionsCoordinator.requestedControlKey)
        )
        // Keychain lookups can block, so they stay off the interface thread.
        let stored = await Task.detached { SetupCheck.keyStored(for: settings) }.value
        return SetupFacts(permissions: permissions, settings: settings, keyStored: stored,
                          appleSpeech: CommandLine.value("--whisper") == nil)
    }
}

extension SetupCheck {
    /// Whether a key is saved for the model, found without reading the key.
    static func keyStored(for settings: Settings) -> Bool {
        guard needsKey(settings), let account = try? settings.account() else { return false }
        return Vault.contains(account: account)
    }

    /// Sends the same text-only test request as Manage Models, with its timeout. It throws only when
    /// cancelled, and gives nil when the request could not be made, as when the key can't be read.
    static func test(_ settings: Settings) async throws -> ProbeResult? {
        do {
            let client = try await Client.load(settings)
            return try await client.probe()
        } catch is CancellationError {
            throw CancellationError()
        } catch {
            try Task.checkCancellation()
            return nil
        }
    }

    /// The spoken or typed check: what macOS and the model settings say, then a test request
    /// when a model is chosen, since the person asked for the check.
    @MainActor
    static func run(settings: Settings, progress: (String) -> Void) async throws -> [SetupFinding] {
        var facts = await SetupFacts.current(settings: settings)
        if canTest(facts) {
            progress("Testing your model")
            facts.probe = try await test(settings)
        }
        return findings(facts)
    }

    /// Prints the check for --check-setup and quits. The connection is tested only with --test-connection.
    @MainActor
    static func printReportAndExit(settings: Settings, testConnection: Bool) {
        Task {
            var facts = await SetupFacts.current(settings: settings)
            if testConnection && canTest(facts) {
                facts.probe = try? await test(settings)
            }
            // An app opened by Launch Services is a child of launchd. From a shell, macOS
            // may answer permission questions for the shell app instead.
            let lines = report(facts, testRequested: testConnection, fromShell: getppid() != 1)
            print(lines.joined(separator: "\n"))
            fflush(stdout)
            exit(0)
        }
    }
}

enum SetupTestState: Equatable {
    case idle
    case testing
    case finished(ProbeResult)
    case cancelled
    case couldNotStart
}

/// The setup view's check: the chosen model, whether its key is saved, and a test request
/// that runs only when the person clicks Test Connection.
@MainActor
final class SetupCheckModel: ObservableObject {
    typealias KeyLookup = (Settings) -> Bool
    typealias TestAction = (Settings) async throws -> ProbeResult?

    @Published private(set) var settings: Settings
    @Published private(set) var keyStored: Bool
    @Published private(set) var test: SetupTestState = .idle

    private let current: @MainActor () -> Settings
    private let keyLookup: KeyLookup
    private let testAction: TestAction
    private let appleSpeech: Bool
    private var testTask: Task<Void, Never>?
    private var generation = 0

    init(settings: @escaping @MainActor () -> Settings,
         keyLookup: @escaping KeyLookup = SetupCheck.keyStored(for:),
         testAction: @escaping TestAction = SetupCheck.test,
         appleSpeech: Bool = CommandLine.value("--whisper") == nil) {
        current = settings
        self.keyLookup = keyLookup
        self.testAction = testAction
        self.appleSpeech = appleSpeech
        let chosen = settings()
        self.settings = chosen
        keyStored = keyLookup(chosen)
    }

    var probe: ProbeResult? {
        if case .finished(let result) = test { return result }
        return nil
    }

    func facts(permissions: PermissionSnapshot) -> SetupFacts {
        SetupFacts(permissions: permissions, settings: settings, keyStored: keyStored,
                   appleSpeech: appleSpeech, probe: probe)
    }

    /// The line beside Test Connection.
    var note: String {
        switch test {
        case .idle: return "Sends a text-only check without screenshots or desktop actions."
        case .testing: return "Testing your model…"
        case .finished(let result): return result.status == .verified ? "Your model answered the test." : ""
        case .cancelled: return "Test cancelled."
        case .couldNotStart: return "The test couldn’t start. Check the model in Manage Models."
        }
    }

    /// Reads the chosen model and its key again. A test of another model no longer counts.
    func refresh() {
        let chosen = current()
        if chosen != settings {
            cancelTest(markCancelled: false)
            test = .idle
            settings = chosen
        }
        keyStored = keyLookup(chosen)
    }

    func startTest() {
        cancelTest(markCancelled: false)
        generation += 1
        let run = generation
        let settings = self.settings
        let action = testAction
        test = .testing
        testTask = Task { [weak self] in
            let outcome: SetupTestState
            do {
                if let result = try await action(settings) {
                    outcome = result.status == .cancelled ? .cancelled : .finished(result)
                } else {
                    outcome = .couldNotStart
                }
            } catch {
                outcome = .cancelled
            }
            guard let self, self.generation == run else { return }
            self.test = outcome
            self.testTask = nil
        }
    }

    func cancelTest(markCancelled: Bool = true) {
        generation += 1
        testTask?.cancel()
        testTask = nil
        if test == .testing { test = markCancelled ? .cancelled : .idle }
    }
}
