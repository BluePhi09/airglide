import AppKit
import ApplicationServices
import AVFoundation
import Carbon
import Combine
import Speech

/// The benchmark mode. `--bench <requests.json> --bench-out <folder>` runs the app through a list of requests
/// the way finished spoken requests run, records what the app does with each one, writes observed.jsonl and quits.
/// `--bench-probe` only records what macOS lets the app do. Without either option nothing here runs and every
/// hook returns at once.
enum Bench {
    static let options = BenchOptions(arguments: CommandLine.arguments)
    /// With `--bench-speech` the words reach the app through this stand-in recognizer,
    /// so the app's own end-of-speech detection decides when they are a request.
    @MainActor static let dictation: BenchDictation? = options?.speech == true ? BenchDictation() : nil
    static let marks: BenchMarks? = options == nil ? nil : BenchMarks()
    @MainActor private static var runner: BenchRunner?

    /// Takes over the session for a benchmark run when one was asked for.
    @MainActor
    static func attach(_ session: Session) {
        guard let options else { return }
        session.launchSettings = options.settings
        let runner = BenchRunner(session: session, options: options)
        Self.runner = runner
        Task { await runner.run() }
    }

    /// A request was submitted as finished words.
    static func submitted(_ text: String) {
        marks?.add(.submitted, ["text": text])
    }

    /// The path a request takes, from the facts runRequest uses, in the order it uses them.
    /// `shortcut` and `directAlways` describe versions of runRequest with built-in shortcuts and built-in commands
    /// that run under every model.
    static func route(secondary: Bool, tool: @autoclosure () -> Any?, edit: Bool, click: Bool, shortcut: Bool = false,
                      open: Bool, locate: Bool, direct: @autoclosure () -> String?, local: Bool, native: Bool,
                      movie: Bool, directAlways: Bool = false) {
        guard let marks else { return }
        marks.add(.route, ["route": routeName(secondary: secondary, tool: tool(), edit: edit, click: click,
                                              shortcut: shortcut, open: open, locate: locate, direct: direct(),
                                              local: local, native: native, movie: movie, directAlways: directAlways)])
    }

    static func routeName(secondary: Bool, tool: Any?, edit: Bool, click: Bool, shortcut: Bool = false, open: Bool,
                          locate: Bool, direct: String?, local: Bool, native: Bool, movie: Bool,
                          directAlways: Bool = false) -> String {
        if secondary { return "other_screen" }
        if let tool { return "tool:" + String(String(describing: tool).prefix { $0.isLetter || $0.isNumber }) }
        if edit { return "focused_edit" }
        if click { return "named_click" }
        if shortcut { return "shortcut" }
        if open { return "open_app" }
        if locate { return "locate_control" }
        if !local && direct == "calculate" { return "calculator" }
        if local { return movie ? "movie_edit" : direct != nil ? "mac_command" : "tools_planner" }
        if direct != nil && (native || directAlways) { return "mac_command" }
        return "model"
    }

    /// The app is about to bring an app to the front: a named app, a model's open action or the app a request names.
    static func opened(_ name: String) {
        marks?.add(.opened, ["app": name])
    }

    /// A model request leaves now.
    static func modelSent() {
        marks?.add(.modelSent)
    }

    /// A model response arrived.
    static func modelReceived() {
        marks?.add(.modelReceived)
    }

    /// Desktop input the app is about to post to an app.
    @MainActor
    static func input(_ input: DesktopInput, pid: pid_t) {
        guard marks != nil else { return }
        let (kind, value) = describe(input)
        Self.input(kind: kind, value: value, pid: pid)
    }

    @MainActor
    static func input(kind: String, value: String, pid: pid_t) {
        guard let marks else { return }
        let app = NSRunningApplication(processIdentifier: pid)?.localizedName ?? "pid \(pid)"
        marks.add(.input, ["kind": kind, "value": value, "app": app])
    }

    static func describe(_ input: DesktopInput) -> (kind: String, value: String) {
        switch input {
        case .move(let point, _):
            return ("point", String(format: "%.3f,%.3f", point.x, point.y))
        case .click(let point, _, _, _):
            return ("click", String(format: "%.3f,%.3f", point.x, point.y))
        case .scroll(_, let deltaY, let deltaX, _):
            if deltaY != 0 { return ("scroll", deltaY > 0 ? "up" : "down") }
            return ("scroll", deltaX > 0 ? "left" : "right")
        case .drag:
            return ("drag", "")
        case .key(let name, let modifiers, _), .keyHold(let name, let modifiers, _):
            return modifiers.isEmpty ? ("key", name.lowercased()) : ("shortcut", shortcut(name, modifiers))
        case .type(let text):
            return ("type", text)
        }
    }

    static func shortcut(_ name: String, _ modifiers: KeyModifiers) -> String {
        var parts: [String] = []
        if modifiers.contains(.control) { parts.append("ctrl") }
        if modifiers.contains(.option) { parts.append("opt") }
        if modifiers.contains(.shift) { parts.append("shift") }
        if modifiers.contains(.command) { parts.append("cmd") }
        return (parts + [name.lowercased()]).joined(separator: "+")
    }

    /// The partial transcripts a live recognizer writes while the words are spoken: one more word each time.
    static func partials(_ line: String) -> [String] {
        let words = line.split(whereSeparator: \.isWhitespace).map(String.init)
        return words.indices.map { words[...$0].joined(separator: " ") }
    }
}

/// The options of a benchmark run, read from the launch arguments.
struct BenchOptions {
    var list: URL?
    var out: URL
    var provider = Provider.demo
    var endpoint = "http://127.0.0.1:8765/v1/chat/completions"
    var model = "bench-stub"
    var screen = true
    var actions = true
    var passes = 1
    /// When the hearing variants are said: in the first pass, in every pass, or never.
    var variants = "first"
    var decline = false
    var speech = false
    var wordGap: Duration = .milliseconds(300)
    var timeout: Duration = .seconds(20)
    var only: Set<String> = []
    var shots = false
    var probeOnly = false
    /// Runs entries whatever they list as needed, to record what the app sends even without a permission.
    var ignoreNeeds = false
    /// The first item to run, counted from 0, to go on after an earlier run of the same list stopped.
    var start = 0
    /// Apps this machine cannot run; entries that set them up are skipped.
    var without: Set<String> = []
    /// Steps that put the desktop in the state an entry describes in words, keyed by those words.
    var states: URL?

    init?(arguments: [String]) {
        func value(_ name: String) -> String? {
            guard let index = arguments.firstIndex(of: name), index + 1 < arguments.count else { return nil }
            return arguments[index + 1]
        }
        probeOnly = arguments.contains("--bench-probe")
        list = value("--bench").map { URL(fileURLWithPath: $0) }
        guard list != nil || probeOnly else { return nil }
        out = URL(fileURLWithPath: value("--bench-out") ?? "bench-out", isDirectory: true)
        switch value("--bench-provider")?.lowercased() {
        case "chat", "openai": provider = .chat
        case "tools", "mac-tools": provider = .tools
        default: provider = .demo
        }
        endpoint = value("--bench-endpoint") ?? endpoint
        model = value("--bench-model") ?? model
        screen = value("--bench-screen") != "off"
        actions = value("--bench-actions") != "off"
        passes = max(1, Int(value("--bench-passes") ?? "") ?? 1)
        variants = value("--bench-variants") ?? variants
        decline = arguments.contains("--bench-decline")
        speech = arguments.contains("--bench-speech")
        if let gap = Int(value("--bench-word-ms") ?? "") { wordGap = .milliseconds(max(0, gap)) }
        if let seconds = Double(value("--bench-timeout") ?? "") { timeout = .milliseconds(Int(seconds * 1000)) }
        only = Set((value("--bench-only") ?? "").split(separator: ",").map { $0.trimmingCharacters(in: .whitespaces) })
        shots = arguments.contains("--bench-shots")
        ignoreNeeds = arguments.contains("--bench-ignore-needs")
        start = max(0, Int(value("--bench-start") ?? "") ?? 0)
        without = Set((value("--bench-without") ?? "").split(separator: ",").map { $0.trimmingCharacters(in: .whitespaces) })
        states = value("--bench-states").map { URL(fileURLWithPath: $0) }
    }

    /// The model settings of the run. The offline preview is set explicitly, so a saved profile never takes part.
    var settings: Settings {
        guard provider != .demo else { return Settings() }
        return Settings(provider: provider, endpoint: endpoint, model: model, allowActions: actions, screenContext: screen)
    }
}

/// What happened during the current request, in order, from any thread.
final class BenchMarks: @unchecked Sendable {
    enum Kind: String {
        case submitted, route, modelSent = "model_sent", modelReceived = "model_received", input, opened
    }

    struct Mark {
        let kind: Kind
        let time: ContinuousClock.Instant
        let detail: [String: String]
    }

    private let lock = NSLock()
    private var marks: [Mark] = []

    func add(_ kind: Kind, _ detail: [String: String] = [:]) {
        let mark = Mark(kind: kind, time: .now, detail: detail)
        lock.lock()
        marks.append(mark)
        lock.unlock()
    }

    func snapshot() -> [Mark] {
        lock.lock()
        defer { lock.unlock() }
        return marks
    }

    func clear() {
        lock.lock()
        marks = []
        lock.unlock()
    }
}

/// Hands the app recognizer results that the benchmark writes, as a live recognizer would.
@MainActor
final class BenchDictation: Dictation {
    private(set) var turns = 0
    private var text: ((String, Bool) -> Void)?
    private var level: ((Double) -> Void)?

    var ready: Bool { text != nil }

    func start(onText: @escaping (String, Bool) -> Void, onLevel: @escaping (Double) -> Void,
               onError: @escaping (String) -> Void) async throws {
        turns += 1
        text = onText
        level = onLevel
    }

    func stop() {
        text = nil
        level = nil
    }

    func partial(_ words: String) {
        text?(words, false)
    }

    /// Feeds the input level every 20 ms, as the audio tap does.
    func sound(_ value: Double, for duration: Duration) async {
        let end = ContinuousClock.now + duration
        while ContinuousClock.now < end {
            level?(value)
            do { try await Task.sleep(for: .milliseconds(20)) } catch { return }
        }
    }
}

/// One entry of the request list. Only the fields the app needs; the judge reads the rest.
struct BenchEntry: Decodable {
    let id: String
    let category: String?
    let say: String
    let variants: [String]?
    let setup: BenchSetup?
}

/// One step towards a described state: a shortcut, a page opened in the front app, typed text,
/// text on the clipboard or a pause.
struct BenchStep: Decodable {
    var keys: String?
    var page: String?
    var type: String?
    var clipboard: String?
    var wait: Int?
}

struct BenchSetup: Decodable {
    var front: String?
    /// The state the desktop should be in, in words, such as "Safari has two tabs open."
    var state: String?
    var open: [String] = []
    var selection: String?
    var after: String?
    var needs: [String] = []
    /// Shortcuts pressed in the front app once it is in front, such as "cmd+n" for a new document.
    var keys: [String] = []

    private enum Keys: String, CodingKey { case front, state, open, selection, after, needs, keys }

    init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: Keys.self)
        func list(_ key: Keys) -> [String] {
            if let items = try? container.decode([String].self, forKey: key) { return items }
            if let item = try? container.decode(String.self, forKey: key) { return [item] }
            return []
        }
        front = try? container.decode(String.self, forKey: .front)
        state = try? container.decode(String.self, forKey: .state)
        open = list(.open)
        selection = try? container.decode(String.self, forKey: .selection)
        after = try? container.decode(String.self, forKey: .after)
        needs = list(.needs)
        keys = list(.keys)
    }
}

struct BenchRequestList: Decodable {
    let requests: [BenchEntry]

    /// The entries in the order they run: a follow-up right after the request it follows.
    var ordered: [BenchEntry] {
        let ids = Set(requests.map(\.id))
        var result: [BenchEntry] = []
        var placed: Set<String> = []
        func place(_ entry: BenchEntry) {
            guard !placed.contains(entry.id) else { return }
            placed.insert(entry.id)
            result.append(entry)
            for next in requests where next.setup?.after == entry.id { place(next) }
        }
        for entry in requests where entry.setup?.after.map({ !ids.contains($0) }) ?? true { place(entry) }
        for entry in requests { place(entry) }
        return result
    }
}

/// One line to say: an entry's own line or one of its hearing variants, in one pass.
struct BenchItem {
    let entry: BenchEntry
    let line: String
    let variant: Int
    let pass: Int
    /// Runs on what the item before it left, without a fresh start.
    let followUp: Bool
}

/// The record of one item, as written to observed.jsonl.
struct BenchRecord: Encodable {
    struct Input: Encodable {
        let kind: String
        let value: String
        let app: String
        let ms: Double
    }

    var id: String
    var said: String
    var provider: String
    var mode: String
    var pass: Int
    var variant: Int
    var category: String?
    var skipped: String?
    var setup_failed: String?
    var hung: String?
    var seconds: Double?
    var setup: [String] = []
    var front_before: String?
    var front_app: String?
    var submitted_text: String?
    var route: String?
    var routes: [String] = []
    var reply: String?
    var replies: [String] = []
    var status: String?
    var statuses: [String] = []
    var error: String?
    var review: String?
    var reviews: [String] = []
    var calls = 0
    var inputs: [Input] = []
    var activations: [String] = []
    /// Apps the app itself set out to bring forward, in order.
    var opens: [String] = []
    var files: [String] = []
    var timed_out = false
    var ms: [String: Double] = [:]
}

/// What macOS lets the app do, as the app itself sees it.
struct BenchPermissions: Encodable {
    var parent_pid: Int32
    var launched_by: String
    var accessibility: Bool
    var post_events: Bool
    var listen_events: Bool
    var screen_recording: Bool
    var screenshot: String
    var microphone: String
    var microphone_device: Bool
    var speech_recognition: String
    var automation: [String: String]
    var display: String
    var os: String
    var pace: String
    var automatic_actions: Bool
}

/// Watches the session and the desktop while one item runs.
@MainActor
final class BenchWatcher: NSObject {
    private(set) var statuses: [(ContinuousClock.Instant, String)] = []
    private(set) var replies: [(ContinuousClock.Instant, String)] = []
    private(set) var errors: [(ContinuousClock.Instant, String)] = []
    private(set) var reviews: [(ContinuousClock.Instant, String)] = []
    private(set) var activations: [(ContinuousClock.Instant, String)] = []
    private(set) var windows: [ContinuousClock.Instant] = []
    private(set) var lastChange = ContinuousClock.now
    private var watching: Set<AnyCancellable> = []
    private var watchedWorkers: Set<ObjectIdentifier> = []
    private let initialWorkers: Set<ObjectIdentifier>
    private var knownWindows: Set<ObjectIdentifier>
    private let session: Session

    init(session: Session) {
        self.session = session
        initialWorkers = Set(session.workers.map { ObjectIdentifier($0) })
        knownWindows = Set(NSApp.windows.filter(\.isVisible).map { ObjectIdentifier($0) })
        super.init()
        session.$status.dropFirst().sink { [weak self] status in
            guard let self, !status.isEmpty else { return }
            statuses.append((.now, status))
            lastChange = .now
        }.store(in: &watching)
        session.$pending.dropFirst().sink { [weak self] pending in
            guard let self, let pending else { return }
            reviews.append((.now, pending.message ?? pending.label))
            lastChange = .now
        }.store(in: &watching)
        NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(activated(_:)),
            name: NSWorkspace.didActivateApplicationNotification, object: nil)
        check()
    }

    func stop() {
        watching.removeAll()
        NSWorkspace.shared.notificationCenter.removeObserver(self)
    }

    @objc private func activated(_ notification: Notification) {
        guard let app = notification.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication,
              app.processIdentifier != getpid() else { return }
        activations.append((.now, app.localizedName ?? app.bundleIdentifier ?? "unknown"))
        lastChange = .now
    }

    /// Picks up assistants and windows that appeared since the last look.
    func check() {
        for worker in session.workers where !watchedWorkers.contains(ObjectIdentifier(worker)) {
            watchedWorkers.insert(ObjectIdentifier(worker))
            // An assistant that opened for this request may already hold its reply.
            let skip = initialWorkers.contains(ObjectIdentifier(worker)) ? 1 : 0
            worker.$result.dropFirst(skip).sink { [weak self] reply in
                guard let self, let reply else { return }
                replies.append((.now, reply.text))
                lastChange = .now
            }.store(in: &watching)
            worker.$error.dropFirst(skip).sink { [weak self] error in
                guard let self, let error else { return }
                errors.append((.now, error))
                lastChange = .now
            }.store(in: &watching)
        }
        for window in NSApp.windows where window.isVisible && !knownWindows.contains(ObjectIdentifier(window)) {
            knownWindows.insert(ObjectIdentifier(window))
            windows.append(.now)
            lastChange = .now
        }
    }
}

/// Holds what a bounded wait produced.
@MainActor
final class BenchBox<T> {
    var value: T?
    var done = false
}

/// Ends the run when the app stops answering: a step that takes far longer than any request may take.
final class BenchWatchdog: @unchecked Sendable {
    private let lock = NSLock()
    private var phase = "starting"
    private var since = Date()
    private var item: [String: String] = [:]
    private let limit: TimeInterval
    private let file: URL

    init(limit: TimeInterval, file: URL) {
        self.limit = limit
        self.file = file
        let thread = Thread { [weak self] in
            while let self {
                Thread.sleep(forTimeInterval: 1)
                self.check()
            }
        }
        thread.start()
    }

    func enter(_ phase: String, item: [String: String]? = nil) {
        lock.lock()
        self.phase = phase
        since = Date()
        if let item { self.item = item }
        lock.unlock()
    }

    private func check() {
        lock.lock()
        let stuck = Date().timeIntervalSince(since) > limit
        var record = item
        let phase = self.phase
        lock.unlock()
        guard stuck, !record.isEmpty else { return }
        record["hung"] = phase
        if let line = try? JSONSerialization.data(withJSONObject: record, options: [.sortedKeys]),
           let handle = try? FileHandle(forWritingTo: file) {
            handle.seekToEndOfFile()
            handle.write(line + Data("\n".utf8))
            try? handle.close()
        }
        FileHandle.standardError.write(Data("bench: the app stopped answering during \(phase) of \(record["id"] ?? "")\n".utf8))
        exit(3)
    }
}

/// Runs the list and writes what the app did.
@MainActor
final class BenchRunner {
    private let session: Session
    private let options: BenchOptions
    private var observed: FileHandle?
    private var baseline: Set<pid_t> = []
    private var scratch = 0
    private var finishedItems = 0
    /// The quiet room after the words, fed until the item ends.
    private var quiet: Task<Void, Never>?

    init(session: Session, options: BenchOptions) {
        self.session = session
        self.options = options
    }

    private func log(_ line: String) {
        FileHandle.standardError.write(Data(("bench: " + line + "\n").utf8))
    }

    func run() async {
        await pause(.seconds(2))
        let manager = FileManager.default
        do {
            try manager.createDirectory(at: options.out, withIntermediateDirectories: true)
        } catch {
            log("cannot create \(options.out.path): \(error.localizedDescription)")
            exit(2)
        }
        let permissions = await probe()
        write(permissions, to: "probe.json")
        log("accessibility \(permissions.accessibility), post events \(permissions.post_events), "
            + "screen recording \(permissions.screen_recording), screenshot \(permissions.screenshot), "
            + "launched by \(permissions.launched_by)")
        if options.probeOnly { exit(0) }
        guard let url = options.list, let data = try? Data(contentsOf: url),
              let list = try? JSONDecoder().decode(BenchRequestList.self, from: data) else {
            log("cannot read the request list at \(options.list?.path ?? "(none)")")
            exit(2)
        }
        let path = options.out.appendingPathComponent("observed.jsonl")
        if options.start == 0 || !manager.fileExists(atPath: path.path) {
            manager.createFile(atPath: path.path, contents: nil)
        }
        observed = try? FileHandle(forWritingTo: path)
        observed?.seekToEndOfFile()
        baseline = runningApps()
        let items = plan(list)
        let watchdog = BenchWatchdog(limit: options.timeout.inSeconds + 40, file: path)
        log("\(items.count) items from \(options.start), provider \(options.settings.provider.rawValue), "
            + (options.speech ? "end-of-speech mode" : "finished-words mode"))
        for (index, item) in items.enumerated() where index >= options.start {
            let next = index + 1 < items.count ? items[index + 1] : nil
            let began = ContinuousClock.now
            watchdog.enter("setup", item: ["id": item.entry.id, "said": item.line, "provider": providerName,
                                           "mode": options.speech ? "speech" : "text", "pass": String(item.pass),
                                           "variant": String(item.variant)])
            var record = await run(item, keepState: next?.followUp == true, watchdog: watchdog)
            record.seconds = ((ContinuousClock.now - began).inSeconds * 10).rounded() / 10
            if let line = try? encoder.encode(record) {
                observed?.write(line + Data("\n".utf8))
            }
            finishedItems = index + 1
            let shown = record.skipped ?? record.setup_failed ?? record.reply ?? record.error ?? record.status ?? ""
            log("\(finishedItems)/\(items.count) \(item.entry.id) [\(item.variant)] "
                + String(format: "%.1f s, ", record.seconds ?? 0) + "\(record.route ?? "-"), "
                + "\(record.ms["action"].map { String(format: "first action %.0f ms", $0) } ?? "no action"), "
                + "\(record.calls) model calls\(record.timed_out ? ", timed out" : ""): " + String(shown.prefix(100)))
        }
        watchdog.enter("finishing", item: [:])
        try? observed?.close()
        session.stop()
        await quitLaunchedApps()
        log("done")
        exit(0)
    }

    private var encoder: JSONEncoder {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
        return encoder
    }

    private func write<T: Encodable>(_ value: T, to name: String) {
        let encoder = encoder
        encoder.outputFormatting.insert(.prettyPrinted)
        try? encoder.encode(value).write(to: options.out.appendingPathComponent(name))
    }

    private func pause(_ duration: Duration) async {
        do { try await Task.sleep(for: duration) } catch {}
    }

    private func plan(_ list: BenchRequestList) -> [BenchItem] {
        let entries = list.ordered.filter { options.only.isEmpty || options.only.contains($0.id) }
        var items: [BenchItem] = []
        for pass in 1...options.passes {
            var previous: String?
            for entry in entries {
                let variants = options.variants == "all" || (options.variants == "first" && pass == 1)
                    ? (entry.variants ?? []) : []
                for (index, line) in ([entry.say] + variants).enumerated() {
                    let followUp = index > 0 ? entry.setup?.after != nil
                        : entry.setup?.after != nil && entry.setup?.after == previous
                    items.append(BenchItem(entry: entry, line: line, variant: index, pass: pass, followUp: followUp))
                }
                previous = entry.id
            }
        }
        return items
    }

    // MARK: One item

    private var skippedAfter: Set<String> = []

    /// Apps that did not come to the front once; later entries do not wait for them again.
    private var unavailable: Set<String> = []

    private func run(_ item: BenchItem, keepState: Bool, watchdog: BenchWatchdog) async -> BenchRecord {
        var record = BenchRecord(id: item.entry.id, said: item.line, provider: providerName,
                                 mode: options.speech ? "speech" : "text", pass: item.pass, variant: item.variant,
                                 category: item.entry.category)
        let setup = item.entry.setup
        if let app = ([setup?.front].compactMap { $0 } + (setup?.open ?? [])).first(where: options.without.contains) {
            record.skipped = "\(app) is left out on this machine"
        } else if !options.ignoreNeeds, let missing = setup?.needs.first(where: { !has($0) }) {
            record.skipped = "needs \(missing)"
        } else if let after = setup?.after, skippedAfter.contains(after) {
            record.skipped = "follows \(after), which was skipped"
        } else if let after = setup?.after, !item.followUp {
            record.setup.append("ran without \(after) just before it")
        }
        if record.skipped != nil {
            skippedAfter.insert(item.entry.id)
            return record
        }
        skippedAfter.remove(item.entry.id)
        if !item.followUp {
            session.stop()
            var notes = record.setup
            let failed = await setUp(item, notes: &notes)
            record.setup = notes
            record.setup_failed = failed
        }
        if record.setup_failed != nil {
            skippedAfter.insert(item.entry.id)
            if !keepState {
                watchdog.enter("cleanup")
                session.stop()
                await quitLaunchedApps()
            }
            return record
        }
        watchdog.enter("request")
        record.front_before = NSWorkspace.shared.frontmostApplication?.localizedName
        if NSWorkspace.shared.frontmostApplication?.bundleIdentifier == "com.apple.UserNotificationCenter" {
            record.setup.append("a system alert is in front")
        }
        let filesBefore = outputFiles()
        writeCurrent(item)
        Bench.marks?.clear()
        let watcher = BenchWatcher(session: session)
        defer { watcher.stop() }

        let start: ContinuousClock.Instant
        if options.speech, let mic = Bench.dictation {
            start = await speak(item.line, mic: mic, notes: &record.setup)
        } else {
            start = .now
            session.submit(item.line, spoken: true)
            // A reply given during submit belongs to an assistant the submit may have just opened.
            watcher.check()
        }
        await wait(from: start, watcher: watcher, record: &record)
        quiet?.cancel()
        quiet = nil

        let marks = Bench.marks?.snapshot() ?? []
        func ms(_ time: ContinuousClock.Instant) -> Double {
            ((time - start).inSeconds * 10_000).rounded() / 10
        }
        record.submitted_text = marks.first { $0.kind == .submitted }?.detail["text"]
        record.routes = marks.filter { $0.kind == .route }.compactMap { $0.detail["route"] }
        record.calls = marks.filter { $0.kind == .modelSent }.count
        record.opens = marks.filter { $0.kind == .opened }.compactMap { $0.detail["app"] }
        record.inputs = marks.filter { $0.kind == .input }.map {
            BenchRecord.Input(kind: $0.detail["kind"] ?? "", value: $0.detail["value"] ?? "",
                              app: $0.detail["app"] ?? "", ms: ms($0.time))
        }
        record.replies = watcher.replies.map(\.1)
        record.reply = record.replies.last
        // In the end-of-speech mode the status line shows the words while they are heard; those are not results.
        let submittedAt = marks.first { $0.kind == .submitted }?.time
        let shown = submittedAt.map { at in watcher.statuses.filter { $0.0 >= at } } ?? watcher.statuses
        record.statuses = shown.map(\.1)
        record.status = record.statuses.last
        record.error = watcher.errors.last?.1
        record.reviews = watcher.reviews.map(\.1)
        record.review = record.reviews.first
        record.activations = watcher.activations.map(\.1)
        record.front_app = NSWorkspace.shared.frontmostApplication?.localizedName
        record.files = outputFiles().subtracting(filesBefore).sorted()

        var times: [String: ContinuousClock.Instant] = [:]
        times["submitted"] = submittedAt
        times["route"] = marks.first { $0.kind == .route }?.time
        times["model_sent"] = marks.first { $0.kind == .modelSent }?.time
        times["model_received"] = marks.first { $0.kind == .modelReceived }?.time
        times["input"] = marks.first { $0.kind == .input }?.time
        times["app"] = watcher.activations.first?.0
        times["window"] = watcher.windows.first
        times["reply"] = watcher.replies.first?.0
        times["status"] = submittedAt == nil ? nil : shown.first?.0
        times["error"] = watcher.errors.first?.0
        times["review"] = watcher.reviews.first?.0
        times["action"] = [times["input"], times["app"], times["window"], times["reply"]].compactMap { $0 }.min()
        times["feedback"] = [times["action"], times["status"], times["error"]].compactMap { $0 }.min()
        for (name, time) in times { record.ms[name] = ms(time) }
        for (name, value) in record.ms where value < 0 { record.ms[name] = nil }
        if let finished = record.ms["finished"], let submitted = record.ms["submitted"] {
            record.ms["total"] = ((finished - submitted) * 10).rounded() / 10
        }
        record.ms["model_wait"] = modelWait(marks).map { ($0 * 10_000).rounded() / 10 }
        record.route = record.routes.first ?? quickRoute(record)

        watchdog.enter("cleanup")
        if options.shots && item.pass == 1 { await shot(item) }
        if !keepState {
            session.stop()
            await quitLaunchedApps()
        }
        return record
    }

    private var providerName: String {
        switch options.settings.provider {
        case .demo: return "demo"
        case .chat: return "chat"
        case .tools: return "tools"
        default: return options.settings.provider.rawValue
        }
    }

    /// A request that started no task: answered at once, or only a status line.
    private func quickRoute(_ record: BenchRecord) -> String? {
        guard record.submitted_text != nil else { return nil }
        if record.statuses.contains("Choose a model in Settings to continue.") { return "needs_model" }
        if record.reply != nil { return "answered_at_once" }
        return record.status != nil ? "status_only" : "nothing"
    }

    /// Seconds spent waiting on model responses, summed over the item's calls.
    private func modelWait(_ marks: [BenchMarks.Mark]) -> Double? {
        var sent: ContinuousClock.Instant?
        var total = 0.0
        var any = false
        for mark in marks {
            if mark.kind == .modelSent { sent = mark.time }
            if mark.kind == .modelReceived, let start = sent {
                total += (mark.time - start).inSeconds
                any = true
                sent = nil
            }
        }
        return any ? total : nil
    }

    private func has(_ need: String) -> Bool {
        switch need {
        case "accessibility": return AXIsProcessTrusted()
        case "screen": return CGPreflightScreenCaptureAccess()
        case "model": return options.settings.provider != .demo
        default: return true
        }
    }

    /// Waits until the app has finished with the request, approving or declining each review.
    private func wait(from start: ContinuousClock.Instant, watcher: BenchWatcher, record: inout BenchRecord) async {
        let speechLimit = start + .seconds(12)
        let deadline = start + options.timeout
        var answered = 0
        var idleSince: ContinuousClock.Instant?
        while true {
            watcher.check()
            let now = ContinuousClock.now
            let submitted = Bench.marks?.snapshot().contains { $0.kind == .submitted } ?? false
            if session.pending != nil && watcher.reviews.count > answered {
                answered = watcher.reviews.count
                await Task.yield()
                if options.decline { session.denyReview() } else { session.approve() }
                // The first review's answer, so the review wait pairs with the first review shown.
                if record.ms["answered"] == nil {
                    record.ms["answered"] = ((ContinuousClock.now - start).inSeconds * 10_000).rounded() / 10
                }
            }
            if !submitted {
                if now >= speechLimit {
                    record.setup.append("the words were never submitted")
                    return
                }
            } else {
                let idle = !session.running && session.pending == nil && session.workers.allSatisfy { $0.queue.isEmpty }
                if idle {
                    let since = idleSince ?? now
                    idleSince = since
                    if now - since >= .milliseconds(600) && now - watcher.lastChange >= .milliseconds(600) {
                        record.ms["finished"] = ((since - start).inSeconds * 10_000).rounded() / 10
                        return
                    }
                } else {
                    idleSince = nil
                }
            }
            if now >= deadline {
                record.timed_out = true
                session.stop()
                return
            }
            await pause(.milliseconds(5))
        }
    }

    /// Says the line through the stand-in recognizer: one partial transcript per word, with sound while speaking.
    /// Returns the moment the last words were heard, which is when the person stopped talking.
    private func speak(_ line: String, mic: BenchDictation, notes: inout [String]) async -> ContinuousClock.Instant {
        if !session.listening { session.toggleMic() }
        let ready = ContinuousClock.now + .seconds(2)
        while !mic.ready && ContinuousClock.now < ready { await pause(.milliseconds(5)) }
        if !mic.ready { notes.append("the stand-in recognizer was not started") }
        await mic.sound(0.004, for: .milliseconds(200))
        var last = ContinuousClock.now
        // Each word is heard while it is spoken, and its partial transcript arrives as the word ends,
        // so the last transcript change and the end of the voice come together.
        for words in Bench.partials(line) {
            await mic.sound(0.3, for: options.wordGap)
            mic.partial(words)
            last = .now
        }
        // The recognizer's last change comes as the voice stops; the room stays quiet after it.
        quiet?.cancel()
        quiet = Task { [weak mic] in await mic?.sound(0.004, for: .seconds(14)) }
        return last
    }

    // MARK: Setting up

    /// Puts the desktop in the state the entry asks for. Returns why it could not, when the front app is wrong.
    private func setUp(_ item: BenchItem, notes: inout [String]) async -> String? {
        guard let setup = item.entry.setup else { return nil }
        for name in setup.open {
            let started = await launchInBackground(name)
            if !started { notes.append("\(name) could not be started") }
        }
        if let selection = setup.selection {
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(selection, forType: .string)
        }
        if let front = setup.front {
            guard !unavailable.contains(front) else { return "\(front) did not come to the front earlier in this run" }
            let isTextEdit = AppTarget.resolve("open " + front)?.bundle == "com.apple.TextEdit"
            let ok: Bool
            if isTextEdit {
                ok = await openDocument(item, text: setup.selection ?? "")
            } else {
                ok = await bringToFront(front)
            }
            if !ok {
                unavailable.insert(front)
                return "\(front) did not come to the front"
            }
            if isTextEdit, let selection = setup.selection, !selection.isEmpty, !selectAll(selection) {
                notes.append("the text could not be selected")
            }
        }
        for keys in setup.keys {
            if !press(keys) { notes.append("could not press \(keys)") }
            await pause(.milliseconds(700))
        }
        if let state = setup.state {
            if let steps = states[state] {
                for step in steps { await perform(step, notes: &notes) }
            } else {
                notes.append("no steps for the state: \(state)")
            }
        }
        await pause(.milliseconds(400))
        return nil
    }

    /// Waits for an operation at most this long. One that takes longer goes on by itself and gives nothing.
    private func bounded<T>(_ seconds: Double, _ operation: @escaping @MainActor () async -> T) async -> T? {
        let box = BenchBox<T>()
        Task { @MainActor in
            box.value = await operation()
            box.done = true
        }
        let deadline = ContinuousClock.now + .milliseconds(Int(seconds * 1000))
        while !box.done && ContinuousClock.now < deadline {
            await pause(.milliseconds(20))
        }
        return box.value
    }

    private lazy var states: [String: [BenchStep]] = {
        guard let url = self.options.states, let data = try? Data(contentsOf: url) else { return [:] }
        return (try? JSONDecoder().decode([String: [BenchStep]].self, from: data)) ?? [:]
    }()

    private func perform(_ step: BenchStep, notes: inout [String]) async {
        if let keys = step.keys, !press(keys) { notes.append("could not press \(keys)") }
        if let text = step.clipboard {
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(text, forType: .string)
        }
        if let text = step.type {
            let driver = LiveDesktopDriver()
            for unit in text.utf16 {
                try? driver.postKeyDown(code: 0, modifiers: [], units: [unit])
                try? driver.postKeyUp(code: 0, modifiers: [], units: [unit])
                await pause(.milliseconds(15))
            }
        }
        if let page = step.page, let folder = options.states?.deletingLastPathComponent(),
           let front = NSWorkspace.shared.frontmostApplication, let app = front.bundleURL {
            let url = folder.appendingPathComponent(page)
            let opened = await bounded(8) { (try? await NSWorkspace.shared.open([url], withApplicationAt: app, configuration: .init())) != nil }
            if opened != true {
                notes.append("could not open \(page)")
            }
            await pause(.milliseconds(1500))
        }
        await pause(.milliseconds(step.wait ?? 600))
    }

    private func bringToFront(_ name: String) async -> Bool {
        guard let target = AppTarget.resolve("open " + name) else { return false }
        let display = session.desktop
        _ = await bounded(8) { _ = try? await target.open(display: display) }
        return await waitForFront(bundle: target.bundle, window: target.bundle != "com.apple.finder")
    }

    private func waitForFront(bundle: String, window: Bool) async -> Bool {
        let deadline = ContinuousClock.now + .seconds(6)
        while ContinuousClock.now < deadline {
            let state = Workspace(session.desktop)
            if state.frontBundle == bundle && (!window || state.windows.contains { $0.pid == state.front }) {
                return true
            }
            await pause(.milliseconds(50))
        }
        return false
    }

    /// A TextEdit document of its own for each item, holding the selection text or nothing.
    private func openDocument(_ item: BenchItem, text: String) async -> Bool {
        let folder = options.out.appendingPathComponent("scratch", isDirectory: true)
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        scratch += 1
        let file = folder.appendingPathComponent("\(item.entry.id)-\(scratch).txt")
        guard (try? Data(text.utf8).write(to: file)) != nil,
              let app = NSWorkspace.shared.urlForApplication(withBundleIdentifier: "com.apple.TextEdit") else { return false }
        _ = await bounded(8) { _ = try? await NSWorkspace.shared.open([file], withApplicationAt: app, configuration: .init()) }
        return await waitForFront(bundle: "com.apple.TextEdit", window: true)
    }

    /// Selects all the text in the focused text area of the front app.
    private func selectAll(_ text: String) -> Bool {
        guard let pid = NSWorkspace.shared.frontmostApplication?.processIdentifier else { return false }
        var focused: CFTypeRef?
        guard AXUIElementCopyAttributeValue(AXUIElementCreateApplication(pid), kAXFocusedUIElementAttribute as CFString,
                                            &focused) == .success, let element = focused,
              CFGetTypeID(element) == AXUIElementGetTypeID() else { return false }
        var range = CFRange(location: 0, length: text.utf16.count)
        guard let value = AXValueCreate(.cfRange, &range) else { return false }
        return AXUIElementSetAttributeValue(element as! AXUIElement, kAXSelectedTextRangeAttribute as CFString,
                                            value) == .success
    }

    /// Presses a shortcut such as "cmd+n" in the front app.
    private func press(_ keys: String) -> Bool {
        let parts = keys.lowercased().split(separator: "+").map(String.init)
        guard let name = parts.last, let code = DesktopKeyCode.code(for: name) else { return false }
        var modifiers: KeyModifiers = []
        for part in parts.dropLast() {
            switch part {
            case "cmd", "command": modifiers.insert(.command)
            case "shift": modifiers.insert(.shift)
            case "opt", "option", "alt": modifiers.insert(.option)
            case "ctrl", "control": modifiers.insert(.control)
            default: return false
            }
        }
        let driver = LiveDesktopDriver()
        do {
            try driver.postKeyDown(code: code, modifiers: modifiers, units: [])
            try driver.postKeyUp(code: code, modifiers: modifiers, units: [])
            return true
        } catch {
            return false
        }
    }

    private func launchInBackground(_ name: String) async -> Bool {
        guard let target = AppTarget.resolve("open " + name),
              let url = target.url ?? NSWorkspace.shared.urlForApplication(withBundleIdentifier: target.bundle)
        else { return false }
        let configuration = NSWorkspace.OpenConfiguration()
        configuration.activates = false
        return await bounded(8) { (try? await NSWorkspace.shared.openApplication(at: url, configuration: configuration)) != nil } == true
    }

    // MARK: Cleaning up

    private func runningApps() -> Set<pid_t> {
        Set(NSWorkspace.shared.runningApplications.filter { $0.activationPolicy == .regular }.map(\.processIdentifier))
    }

    /// Quits the apps that started during the run, so each item starts from the same desktop.
    private func quitLaunchedApps() async {
        let launched = NSWorkspace.shared.runningApplications.filter {
            $0.activationPolicy == .regular && !baseline.contains($0.processIdentifier)
                && $0.processIdentifier != getpid() && $0.bundleIdentifier != "com.apple.finder"
        }
        guard !launched.isEmpty else { return }
        for app in launched { app.terminate() }
        var deadline = ContinuousClock.now + .milliseconds(1500)
        while ContinuousClock.now < deadline && launched.contains(where: { !$0.isTerminated }) {
            await pause(.milliseconds(50))
        }
        // A document with changes asks to be saved before it closes; the benchmark's documents never need it.
        for app in launched where !app.isTerminated { app.forceTerminate() }
        deadline = ContinuousClock.now + .seconds(3)
        while ContinuousClock.now < deadline && launched.contains(where: { !$0.isTerminated }) {
            await pause(.milliseconds(50))
        }
    }

    // MARK: Files and probes

    private var outputFolder: URL {
        FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Airglide", isDirectory: true)
    }

    /// File names in the app's output folder, relative to it.
    private func outputFiles() -> Set<String> {
        let root = outputFolder
        guard let walker = FileManager.default.enumerator(at: root, includingPropertiesForKeys: nil) else { return [] }
        var names: Set<String> = []
        let prefix = root.path + "/"
        for case let url as URL in walker where !url.hasDirectoryPath {
            names.insert(url.path.hasPrefix(prefix) ? String(url.path.dropFirst(prefix.count)) : url.lastPathComponent)
        }
        return names
    }

    /// Tells a stand-in model which request the next calls belong to.
    private func writeCurrent(_ item: BenchItem) {
        let current: [String: String] = ["id": item.entry.id, "said": item.line, "pass": String(item.pass),
                                         "variant": String(item.variant)]
        try? JSONEncoder().encode(current).write(to: options.out.appendingPathComponent("current.json"))
    }

    private func shot(_ item: BenchItem) async {
        let folder = options.out.appendingPathComponent("shots", isDirectory: true)
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let task = Process()
        task.executableURL = URL(fileURLWithPath: "/usr/sbin/screencapture")
        let name = String(format: "%03d", finishedItems + 1) + "-\(item.entry.id)-\(item.variant).jpg"
        task.arguments = ["-x", "-t", "jpg", folder.appendingPathComponent(name).path]
        try? task.run()
        let deadline = ContinuousClock.now + .seconds(5)
        while task.isRunning && ContinuousClock.now < deadline { await pause(.milliseconds(20)) }
        if task.isRunning { task.terminate() }
    }

    private func probe() async -> BenchPermissions {
        let parent = getppid()
        let display = session.desktop
        let shots = options.shots
        let folder = options.out
        let screenshot = await bounded(10) { () -> String in
            do {
                let image = try await display.screenshot()
                if shots { try? image.jpeg.write(to: folder.appendingPathComponent("probe-screenshot.jpg")) }
                return "\(image.jpeg.count) bytes, \(Set(image.pixels).count) gray levels"
            } catch {
                return "failed: " + error.localizedDescription
            }
        } ?? "did not finish in 10 seconds"
        let microphone: String
        switch AVCaptureDevice.authorizationStatus(for: .audio) {
        case .authorized: microphone = "authorized"
        case .denied: microphone = "denied"
        case .restricted: microphone = "restricted"
        case .notDetermined: microphone = "not determined"
        @unknown default: microphone = "unknown"
        }
        let speech: String
        switch SFSpeechRecognizer.authorizationStatus() {
        case .authorized: speech = "authorized"
        case .denied: speech = "denied"
        case .restricted: speech = "restricted"
        case .notDetermined: speech = "not determined"
        @unknown default: speech = "unknown"
        }
        var automation: [String: String] = [:]
        for bundle in ["com.apple.finder", "com.apple.systemevents", "com.apple.Safari", "com.apple.TextEdit"] {
            automation[bundle] = Self.automation(bundle)
        }
        let bounds = session.desktop.bounds
        return BenchPermissions(
            parent_pid: parent, launched_by: parent == 1 ? "launchd" : "a parent process",
            accessibility: AXIsProcessTrusted(), post_events: CGPreflightPostEventAccess(),
            listen_events: CGPreflightListenEventAccess(), screen_recording: CGPreflightScreenCaptureAccess(),
            screenshot: screenshot, microphone: microphone,
            microphone_device: AVCaptureDevice.default(for: .audio) != nil, speech_recognition: speech,
            automation: automation, display: "\(Int(bounds.width))x\(Int(bounds.height))",
            os: ProcessInfo.processInfo.operatingSystemVersionString, pace: ActionPace.current.rawValue,
            automatic_actions: UserDefaults.standard.bool(forKey: AccessSetup.automaticKey))
    }

    /// Whether the app may send Apple events to another app, asked without prompting.
    private static func automation(_ bundle: String) -> String {
        var target = AEAddressDesc()
        let data = Array(bundle.utf8)
        let created = data.withUnsafeBytes { AECreateDesc(typeApplicationBundleID, $0.baseAddress, $0.count, &target) }
        guard created == 0 else { return "error \(created)" }
        defer { AEDisposeDesc(&target) }
        let status = AEDeterminePermissionToAutomateTarget(&target, typeWildCard, typeWildCard, false)
        switch status {
        case 0: return "allowed"
        case OSStatus(errAEEventNotPermitted): return "denied"
        case OSStatus(errAEEventWouldRequireUserConsent): return "would ask"
        case OSStatus(procNotFound): return "app not running"
        default: return "status \(status)"
        }
    }
}
