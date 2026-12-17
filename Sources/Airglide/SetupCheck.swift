import Foundation

/// What the setup check looks at: the permissions macOS reports, the chosen model and,
/// when the person asked for one, the result of a test request.
struct SetupFacts: Equatable {
    var permissions: PermissionSnapshot
    var settings: Settings
    /// Whether a key is saved for the chosen model. The key itself is never read for this.
    var keyStored: Bool
    /// Spoken commands go through Apple speech recognition unless a bundled Whisper model is chosen.
    var appleSpeech = true
    /// The test request the person started, for these settings.
    var probe: ProbeResult?
}

/// The one thing that fixes a finding.
enum SetupFix: Equatable {
    /// macOS has not asked about this permission yet, so asking shows its prompt.
    case enable(PermissionKind)
    /// The permission's pane in System Settings → Privacy & Security.
    case openSettings(PermissionKind)
    case manageModels
    case testAgain

    /// The button that applies the fix in the setup view.
    var button: String {
        switch self {
        case .enable: return "Enable"
        case .openSettings: return "Open Settings"
        case .manageModels: return "Manage Models…"
        case .testAgain: return "Test Again"
        }
    }

    /// Where the fix is, for the plain text report.
    var place: String {
        switch self {
        case .enable: return "Airglide → Check Setup… → Enable"
        case .openSettings(let kind): return "System Settings → Privacy & Security → \(kind.title)"
        case .manageModels: return "Airglide → Settings… (Manage Models)"
        case .testAgain: return "Airglide → Check Setup… → Test Again"
        }
    }
}

struct SetupFinding: Equatable, Identifiable {
    enum Kind: String {
        case noModel, modelID, endpoint, key
        case localServer, unreachable, serverError, keyRefused, modelNotFound, rateLimited, unreadableReply, textOnly
        case accessibility, screenRecording, screenContext, actions, microphone, speechRecognition
    }

    let kind: Kind
    /// What is missing, in a few words.
    let title: String
    /// What it stops Airglide from doing, and anything the fix needs to know.
    let effect: String
    let fix: SetupFix

    var id: Kind { kind }
    /// A switch left off in Manage Models. Nothing is broken, but it is the usual reason
    /// Airglide says it can’t do something.
    var isSwitch: Bool { kind == .screenContext || kind == .actions }
    /// The finding as it is read out.
    var sentence: String { title + ". " + effect }
}

/// Names what stops Airglide from working, most important first: the model, then what macOS
/// lets it do, then the switches in Manage Models, then voice, which typing replaces.
enum SetupCheck {
    static let allGood = "Everything is set up."

    static func findings(_ facts: SetupFacts) -> [SetupFinding] {
        var found: [SetupFinding] = []
        if let model = modelFinding(facts, includingTest: true) { found.append(model) }
        let permissions = facts.permissions
        if !permissions.accessibility { found.append(permission(.accessibility, permissions)) }
        if !permissions.screenRecording { found.append(permission(.screenRecording, permissions)) }
        let settings = facts.settings
        if hasSwitches(settings) {
            if !settings.usesScreen {
                let effect = settings.allowActions
                    ? "This model can’t see your screen. Turn on “Use screen context” in Manage Models, under Capabilities and permissions."
                    : "Airglide can only answer in words with this model. Turn on “Use screen context” in Manage Models, under Capabilities and permissions, so it can see your screen."
                found.append(SetupFinding(kind: .screenContext, title: "Screen context is off", effect: effect, fix: .manageModels))
            }
            if !settings.allowActions {
                let effect = settings.usesScreen
                    ? "This model can point and explain, but it won’t click or type for you. Turn on the desktop actions switch in Manage Models, under Capabilities and permissions."
                    : "This model won’t click or type for you. Turn on the desktop actions switch in Manage Models, under Capabilities and permissions."
                found.append(SetupFinding(kind: .actions, title: "Desktop actions are off", effect: effect, fix: .manageModels))
            }
        }
        if !permissions.microphone.isGranted { found.append(permission(.microphone, permissions)) }
        if facts.appleSpeech && !permissions.speechRecognition.isGranted {
            found.append(permission(.speechRecognition, permissions))
        }
        return found
    }

    /// The reply to a spoken or typed check: the most important finding, and how many more the setup view shows.
    static func summary(_ findings: [SetupFinding]) -> String {
        guard let first = findings.first else { return allGood }
        switch findings.count {
        case 1: return first.sentence
        case 2: return first.sentence + " Setup shows 1 more thing."
        default: return first.sentence + " Setup shows \(findings.count - 1) more things."
        }
    }

    /// A test request makes sense once a model is chosen and nothing found without the network stops it.
    static func canTest(_ facts: SetupFacts) -> Bool {
        facts.settings.provider != .demo && modelFinding(facts, includingTest: false) == nil
    }

    /// True when the model runs on this Mac, where a key is optional.
    static func isLocal(_ settings: Settings) -> Bool {
        guard let host = (try? settings.validatedEndpointURL())?.host else { return false }
        return ["localhost", "127.0.0.1", "[::1]", "::1"].contains(host)
    }

    /// Providers on the internet need an API key. A Custom JSON adapter decides for itself.
    static func needsKey(_ settings: Settings) -> Bool {
        switch settings.provider {
        case .demo, .custom: return false
        default: return !isLocal(settings)
        }
    }

    /// Mac tools and the offline preview have no screen context or desktop actions switches.
    static func hasSwitches(_ settings: Settings) -> Bool {
        settings.provider != .demo && settings.provider != .tools
    }

    private static func permission(_ kind: PermissionKind, _ permissions: PermissionSnapshot) -> SetupFinding {
        let fix: SetupFix = permissions.grant(for: kind) == .notDetermined ? .enable(kind) : .openSettings(kind)
        switch kind {
        case .accessibility:
            return SetupFinding(kind: .accessibility, title: "Accessibility is off",
                                effect: "Airglide can’t click, type or press keys for you.", fix: fix)
        case .screenRecording:
            let relaunch = permissions.needsRelaunchHint ? " After you turn it on, relaunch Airglide." : ""
            return SetupFinding(kind: .screenRecording, title: "Screen Recording is off",
                                effect: "Airglide can’t see your screen." + relaunch, fix: fix)
        case .microphone:
            return SetupFinding(kind: .microphone, title: "Microphone is off",
                                effect: "Airglide can’t hear you. Typing still works.", fix: fix)
        case .speechRecognition:
            return SetupFinding(kind: .speechRecognition, title: "Speech Recognition is off",
                                effect: "Airglide can’t understand what you say. Typing still works.", fix: fix)
        }
    }

    private static func modelFinding(_ facts: SetupFacts, includingTest: Bool) -> SetupFinding? {
        let settings = facts.settings
        if settings.provider == .demo {
            return SetupFinding(kind: .noModel, title: "No model is chosen",
                                effect: "Only the built-in commands work, like opening an app.", fix: .manageModels)
        }
        if settings.provider != .custom && settings.model.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            return SetupFinding(kind: .modelID, title: "No model ID is set",
                                effect: "Airglide can’t send your requests to a model.", fix: .manageModels)
        }
        if (try? settings.validatedEndpointURL()) == nil {
            return SetupFinding(kind: .endpoint, title: "Your model’s endpoint isn’t valid",
                                effect: "Airglide can’t reach it. Use an https address, or http on this Mac.", fix: .manageModels)
        }
        if needsKey(settings) && !facts.keyStored {
            return SetupFinding(kind: .key, title: "No API key is saved for this model",
                                effect: "Airglide can’t send your requests without one.", fix: .manageModels)
        }
        guard includingTest, let probe = facts.probe else { return nil }
        switch probe.status {
        case .verified, .cancelled:
            return nil
        case .reachableTextOnly:
            return SetupFinding(kind: .textOnly, title: "Your model doesn’t reply in Airglide’s format",
                                effect: "Some requests may fail. A model with structured replies works better.", fix: .manageModels)
        case .accessDenied:
            return SetupFinding(kind: .keyRefused, title: "Your API key was refused",
                                effect: "Your requests won’t go through. Check the key in Manage Models.", fix: .manageModels)
        case .modelUnavailable:
            return SetupFinding(kind: .modelNotFound, title: "Your model wasn’t found",
                                effect: "Your requests won’t go through. Check the model ID in Manage Models.", fix: .manageModels)
        case .rateLimited:
            return SetupFinding(kind: .rateLimited, title: "Your provider’s limit is reached",
                                effect: "Requests won’t go through for now. Wait a little, then test again.", fix: .testAgain)
        case .invalidResponse:
            return SetupFinding(kind: .unreadableReply, title: "Your model’s reply can’t be read",
                                effect: "Your requests will fail. Check the model settings in Manage Models.", fix: .manageModels)
        case .connectionFailed:
            if probe.httpStatus != nil {
                return SetupFinding(kind: .serverError, title: "Your model’s server reported an error",
                                    effect: "Your requests won’t go through right now. Wait a little, then test again.", fix: .testAgain)
            }
            if isLocal(settings) {
                return SetupFinding(kind: .localServer, title: "Your local model server isn’t answering",
                                    effect: "Airglide can’t reach it on this Mac. Start the server, then test again.", fix: .testAgain)
            }
            return SetupFinding(kind: .unreachable, title: "Airglide can’t reach your model",
                                effect: "Your requests won’t go through. Check your internet connection, then test again.", fix: .testAgain)
        }
    }
}

// MARK: - Spoken and typed check

extension SetupCheck {
    private static let phrases: Set<String> = [
        "check my setup", "check setup", "check the setup", "check your setup",
        "check airglide setup", "check my airglide setup", "run the setup check", "run setup check", "setup check",
        "what's missing", "whats missing", "what is missing",
        "why can't you do anything", "why cant you do anything", "why can you not do anything",
        "why isn't it working", "why isnt it working", "why is it not working",
        "why isn't airglide working", "why is airglide not working",
        "why aren't you working", "why are you not working",
        "why doesn't it work", "why does it not work", "why doesn't airglide work"
    ]

    /// "Check my setup", "what's missing" and "why can't you do anything", typed or as speech writes them.
    /// Only the whole request counts, so "what's missing in this list" stays an ordinary request.
    static func matches(_ words: String) -> Bool {
        let text = CommandPhrase.normalized(words.replacingOccurrences(of: "’", with: "'"))
            .replacingOccurrences(of: "set-up", with: "setup")
            .replacingOccurrences(of: "set up", with: "setup")
            .replacingOccurrences(of: #"^(?:(?:hey|ok|okay)[ ,]+)?(?:air ?glide[ ,]+)?(?:please[ ,]+)?"#,
                                  with: "", options: .regularExpression)
            .replacingOccurrences(of: #"[ ,]+please$"#, with: "", options: .regularExpression)
        return phrases.contains(text)
    }
}

// MARK: - Plain text report

extension SetupCheck {
    /// How to run the check so macOS reports Airglide's own permissions rather than the shell's.
    static let shellNote = "Note: started from a shell, so macOS may report the shell app’s permissions. For Airglide’s own, run: open -n -W --stdout \"$(tty)\" -a Airglide --args --check-setup"

    /// The check as plain lines for --check-setup. It names the provider but never the key,
    /// the endpoint or the model ID, which can carry account names.
    static func report(_ facts: SetupFacts, testRequested: Bool, fromShell: Bool) -> [String] {
        var lines = ["Airglide setup check"]
        if fromShell { lines.append(shellNote) }
        let permissions = facts.permissions
        for kind in [PermissionKind.accessibility, .screenRecording, .microphone, .speechRecognition] {
            lines.append("\(kind.title): \(permissions.grant(for: kind).label)")
        }
        let settings = facts.settings
        if settings.provider == .demo {
            lines.append("Model: none (\(Provider.demo.rawValue))")
        } else {
            lines.append("Model: " + settings.provider.rawValue + (isLocal(settings) ? ", on this Mac" : ""))
            lines.append("API key: " + (needsKey(settings) ? (facts.keyStored ? "saved" : "not saved") : "not needed"))
            if hasSwitches(settings) {
                lines.append("Screen context: " + (settings.usesScreen ? "on" : "off"))
                lines.append("Desktop actions: " + (settings.allowActions ? "on" : "off"))
            }
            let connection: String
            if let probe = facts.probe {
                switch probe.status {
                case .verified: connection = "works"
                case .cancelled: connection = "test cancelled"
                default: connection = "problem found"
                }
            } else if canTest(facts) && !testRequested {
                connection = "not tested (add --test-connection to test it)"
            } else {
                connection = "not tested"
            }
            lines.append("Connection: " + connection)
        }
        let found = findings(facts)
        if found.isEmpty {
            lines.append(allGood)
        } else {
            lines.append("To fix, most important first:")
            for (index, finding) in found.enumerated() {
                lines.append("\(index + 1). \(finding.sentence)")
                lines.append("   Fix: \(finding.fix.place)")
            }
        }
        return lines
    }
}
