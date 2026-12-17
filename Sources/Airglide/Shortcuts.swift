import Foundation

/// A key or keyboard shortcut from a fixed list. Models and spoken commands can press only these,
/// always in the front app and after the same review as other input.
struct KeyShortcut: Equatable, Sendable {
    /// How models write it, such as "cmd+w".
    let text: String
    /// What pressing it does, for the review.
    let name: String
    /// The key, by the name DesktopKeyCode knows.
    let key: String
    let command: Bool
    let shift: Bool
    /// Closing, quitting and saving change an app or a file, so their review is a file or app action.
    let changesFilesOrApps: Bool

    private init(_ text: String, _ name: String, key: String, command: Bool = true, shift: Bool = false,
                 changesFilesOrApps: Bool = false) {
        self.text = text
        self.name = name
        self.key = key
        self.command = command
        self.shift = shift
        self.changesFilesOrApps = changesFilesOrApps
    }

    static let all: [KeyShortcut] = [
        KeyShortcut("cmd+w", "Close tab or window", key: "w", changesFilesOrApps: true),
        KeyShortcut("cmd+shift+w", "Close window", key: "w", shift: true, changesFilesOrApps: true),
        KeyShortcut("cmd+q", "Quit app", key: "q", changesFilesOrApps: true),
        KeyShortcut("cmd+s", "Save", key: "s", changesFilesOrApps: true),
        KeyShortcut("cmd+t", "New tab", key: "t"),
        KeyShortcut("cmd+n", "New window", key: "n"),
        KeyShortcut("cmd+c", "Copy", key: "c"),
        KeyShortcut("cmd+v", "Paste", key: "v"),
        KeyShortcut("cmd+x", "Cut", key: "x"),
        KeyShortcut("cmd+z", "Undo", key: "z"),
        KeyShortcut("cmd+shift+z", "Redo", key: "z", shift: true),
        KeyShortcut("cmd+a", "Select all", key: "a"),
        KeyShortcut("cmd+f", "Find", key: "f"),
        KeyShortcut("cmd+r", "Reload", key: "r"),
        KeyShortcut("cmd+[", "Back", key: "leftbracket"),
        KeyShortcut("cmd+]", "Forward", key: "rightbracket"),
        KeyShortcut("cmd+=", "Zoom in", key: "equal"),
        KeyShortcut("cmd+-", "Zoom out", key: "minus"),
        KeyShortcut("cmd+0", "Actual size", key: "0"),
        KeyShortcut("pagedown", "page down", key: "pagedown", command: false),
        KeyShortcut("pageup", "page up", key: "pageup", command: false),
        KeyShortcut("home", "home", key: "home", command: false),
        KeyShortcut("end", "end", key: "end", command: false)
    ] + Action.keys.map { KeyShortcut($0, $0, key: $0, command: false) }

    /// The list as models read it, such as "cmd+w (close tab or window), cmd+t (new tab)".
    static let menu = all.filter(\.command).map { "\($0.text) (\($0.name.lowercased()))" }.joined(separator: ", ")
        + ", " + all.filter { !$0.command }.map(\.text).joined(separator: ", ")

    /// The keys as macOS menus show them, such as ⇧⌘W.
    var symbols: String {
        let glyphs = ["leftbracket": "[", "rightbracket": "]", "equal": "=", "minus": "-"]
        return (shift ? "⇧" : "") + (command ? "⌘" : "") + (glyphs[key] ?? key.uppercased())
    }

    /// The words the review shows. Plain keys read as before, as in “Press return”.
    var label: String { command ? "Press \(symbols) · \(name)" : "Press \(name)" }

    private static let keyNames = [
        "[": "leftbracket", "]": "rightbracket", "=": "equal", "plus": "equal", "equals": "equal",
        "-": "minus", "enter": "return", "esc": "escape", "backspace": "delete",
        "uparrow": "up", "downarrow": "down", "leftarrow": "left", "rightarrow": "right",
        "pgdn": "pagedown", "pgup": "pageup", "zero": "0"
    ]

    /// The shortcut a model or a person names, as in "cmd+w", "Command-W" or "⇧⌘Z", or nil when it is not on the list.
    static func named(_ raw: String) -> KeyShortcut? {
        var text = raw.lowercased()
            .replacingOccurrences(of: "⌘", with: "cmd+")
            .replacingOccurrences(of: "⇧", with: "shift+")
            .replacingOccurrences(of: "command", with: "cmd")
            .filter { !$0.isWhitespace }
        text = text.replacingOccurrences(of: #"(cmd|shift)-(?=.)"#, with: "$1+", options: .regularExpression)
        var parts = text.split(separator: "+", omittingEmptySubsequences: false).map(String.init)
        guard let last = parts.popLast(), !last.isEmpty else { return nil }
        var command = false
        var shift = false
        for part in parts {
            switch part {
            case "cmd": command = true
            case "shift": shift = true
            default: return nil
            }
        }
        let key = keyNames[last] ?? last
        return all.first { $0.key == key && $0.command == command && $0.shift == shift }
    }
}

/// A short spoken request that one shortcut in the front app answers, such as “close this tab” or “copy that”.
/// Only the whole request counts, so “copy the chart into an email” or “save the diagram as png” stay as they were.
struct ShortcutRequest: Equatable {
    enum Intent: Equatable {
        /// The same keys in every app.
        case keys(KeyShortcut)
        /// ⌘W, which closes a tab for certain only in a web browser.
        case closeTab
        /// ⇧⌘W in a web browser, ⌘W elsewhere.
        case closeWindow
        /// Browsers only.
        case reload
        /// Browsers and Finder only.
        case back, forward
        /// ⌘Q.
        case quit
    }

    /// What the request needs from the front app before anything is pressed.
    enum Need: Equatable {
        case nothing
        /// A window of the front app on this screen.
        case window
        /// A focused field or item to put the content in or take it from.
        case focus
    }

    let intent: Intent
    /// The app a “quit Safari” or “close the Chrome tab” names. It comes to the front first.
    let app: String?

    private static func keys(_ text: String) -> Intent {
        guard let shortcut = KeyShortcut.named(text) else { preconditionFailure("Unknown shortcut \(text)") }
        return .keys(shortcut)
    }

    private static let phrases: [String: Intent] = {
        var table: [String: Intent] = [:]
        func add(_ intent: Intent, _ list: [String]) { for phrase in list { table[phrase] = intent } }
        func keys(_ text: String) -> Intent { ShortcutRequest.keys(text) }
        add(.closeTab, ["close this tab", "close the tab", "close tab", "close current tab", "close the current tab",
                        "close that tab"])
        add(.closeWindow, ["close this window", "close the window", "close window", "close current window",
                           "close the current window", "close that window"])
        add(keys("cmd+t"), ["new tab", "newtab", "a new tab", "open a new tab", "open new tab", "open another tab",
                            "open a tab", "make a new tab", "create a new tab"])
        add(keys("cmd+n"), ["new window", "a new window", "open a new window", "open new window", "open another window",
                            "make a new window", "create a new window"])
        add(.quit, ["quit this app", "quit the app", "quit app", "quit this application", "quit the application",
                    "quit the current app"])
        add(keys("cmd+s"), ["save", "save this", "save it", "save that", "save the file", "save this file",
                            "save the document", "save this document", "save my work", "save changes", "save the changes",
                            "save my changes"])
        add(keys("cmd+c"), ["copy", "copy this", "copy that", "copy it", "copy the selection", "copy selection",
                            "copy the selected text", "copy selected text"])
        add(keys("cmd+v"), ["paste", "paste this", "paste that", "paste it", "paste here", "paste it here", "paste that here"])
        add(keys("cmd+x"), ["cut", "cut this", "cut that", "cut it", "cut the selection", "cut selection",
                            "cut the selected text"])
        add(keys("cmd+z"), ["undo", "undo that", "undo this", "undo it", "undo the last change"])
        add(keys("cmd+shift+z"), ["redo", "redo that", "redo this", "redo it"])
        add(keys("cmd+a"), ["select all", "select everything", "select all text", "select all the text", "select it all"])
        add(keys("cmd+f"), ["find", "find on page", "find on this page", "find in page", "find in this page",
                            "search this page", "search the page", "search on this page", "search in this page", "open find"])
        add(.reload, ["reload", "reload the page", "reload this page", "reload page", "refresh", "refresh the page",
                      "refresh this page", "refresh page"])
        add(.back, ["go back", "go back a page", "go back one page", "back one page", "go to the previous page"])
        add(.forward, ["go forward", "go forward a page", "go forward one page", "forward one page"])
        add(keys("cmd+="), ["zoom in"])
        add(keys("cmd+-"), ["zoom out"])
        add(keys("cmd+0"), ["actual size", "reset zoom", "reset the zoom"])
        add(keys("pagedown"), ["scroll down", "page down", "scroll down a page", "scroll down one page", "scroll a page down"])
        add(keys("pageup"), ["scroll up", "page up", "scroll up a page", "scroll up one page", "scroll a page up"])
        add(keys("home"), ["scroll to the top", "scroll to top", "go to the top", "go to top", "back to the top",
                           "scroll all the way up"])
        add(keys("end"), ["scroll to the bottom", "scroll to bottom", "go to the bottom", "go to bottom",
                          "scroll all the way down"])
        // "press return", "hit the escape key", "press the up arrow".
        let named = ["return": "return", "enter": "return", "escape": "escape", "esc": "escape", "tab": "tab",
                     "delete": "delete", "backspace": "delete", "up": "up", "down": "down", "left": "left", "right": "right",
                     "up arrow": "up", "down arrow": "down", "left arrow": "left", "right arrow": "right",
                     "page up": "pageup", "page down": "pagedown", "home": "home", "end": "end"]
        for verb in ["press", "hit", "push", "tap"] {
            for (spoken, key) in named {
                for article in ["", "the "] {
                    for suffix in ["", " key", " button"] { table["\(verb) \(article)\(spoken)\(suffix)"] = keys(key) }
                }
            }
        }
        return table
    }()

    private static let leadIns = [
        "hey airglide ", "ok airglide ", "airglide ", "please ", "can you please ", "could you please ",
        "would you please ", "can you ", "could you ", "would you ", "will you ", "go ahead and ", "now ", "just ",
        "ok ", "okay ", "um ", "uh "
    ]
    private static let tails = [" please", " now", " for me", " thanks", " thank you"]
    private static let notApps: Set<String> = ["it", "this", "that", "the", "current", "everything", "all", "now"]

    /// The words as compared: the command normalisation the other built-in commands use, inner punctuation
    /// read as spaces, and polite lead-ins and endings dropped.
    static func comparable(_ prompt: String) -> String {
        var text = CommandPhrase.normalized(prompt)
            .replacingOccurrences(of: "’", with: "'")
            .replacingOccurrences(of: #"[,.!?;:+\-]"#, with: " ", options: .regularExpression)
            .split(whereSeparator: \.isWhitespace).joined(separator: " ")
        var changed = true
        while changed {
            changed = false
            for lead in leadIns where text.hasPrefix(lead) {
                text.removeFirst(lead.count)
                changed = true
            }
            for tail in tails where text.hasSuffix(tail) {
                text.removeLast(tail.count)
                changed = true
            }
        }
        return text
    }

    /// A shortcut a model chose from the list, pressed in the front app.
    init(_ shortcut: KeyShortcut) {
        intent = .keys(shortcut)
        app = nil
    }

    /// - Parameter isApp: true when the words name an app, for “quit Safari” and “close the Chrome tab”.
    ///   It runs only once the rest of the phrase matched.
    init?(_ prompt: String, isApp: (String) -> Bool = { _ in false }) {
        let text = Self.comparable(prompt)
        guard !text.isEmpty, text.count <= 60 else { return nil }
        if let intent = Self.phrases[text] {
            self.intent = intent
            app = nil
            return
        }
        // "press command w", "hit command shift z": only shortcuts on the list.
        if let match = Self.groups(text, #"^(?:press|hit|push) (?:the )?((?:command|cmd|shift)(?: (?:command|cmd|shift))*) (\w+)(?: key)?$"#) {
            let modifiers = match[0].split(separator: " ").joined(separator: "+")
            guard let shortcut = KeyShortcut.named(modifiers + "+" + match[1]), shortcut.command else { return nil }
            intent = .keys(shortcut)
            app = nil
            return
        }
        // "quit Safari", "close the Chrome tab", "close the tab in Chrome": the app it names comes forward first.
        let named: [(String, Intent)] = [
            (#"^quit (?:the )?(.+?)(?: app| application)?$"#, .quit),
            (#"^close (?:the |this |that )?(.+?) tab$"#, .closeTab),
            (#"^close (?:the |this |that )?(?:current )?tab (?:in|on) (?:the )?(.+?)(?: app)?$"#, .closeTab),
            (#"^close (?:the |this |that )?(.+?) window$"#, .closeWindow),
            (#"^close (?:the |this |that )?(?:current )?window (?:in|on|of) (?:the )?(.+?)(?: app)?$"#, .closeWindow)
        ]
        for (pattern, intent) in named {
            guard let match = Self.groups(text, pattern) else { continue }
            let name = match[0]
            guard !Self.notApps.contains(name), name.split(separator: " ").count <= 4, isApp(name) else { return nil }
            self.intent = intent
            app = name
            return
        }
        return nil
    }

    private static func groups(_ text: String, _ pattern: String) -> [String]? {
        guard let regex = try? NSRegularExpression(pattern: pattern),
              let match = regex.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)) else { return nil }
        return (1..<match.numberOfRanges).map { index in
            Range(match.range(at: index), in: text).map { String(text[$0]) } ?? ""
        }
    }

    private static let browsers: Set<String> = [
        "com.apple.safari", "com.apple.safaritechnologypreview", "com.google.chrome", "com.google.chrome.canary",
        "org.chromium.chromium", "org.mozilla.firefox", "com.microsoft.edgemac", "com.brave.browser"
    ]

    /// True for the web browsers whose tab, window and page shortcuts are known for certain.
    static func isBrowser(_ bundle: String?) -> Bool {
        browsers.contains(bundle?.lowercased() ?? "")
    }

    var need: Need {
        switch intent {
        case .keys(let shortcut) where ["v", "x"].contains(shortcut.key) && shortcut.command && !shortcut.shift:
            return .focus
        case .keys(let shortcut) where ["t", "n"].contains(shortcut.key) && shortcut.command:
            return .nothing
        case .quit: return .nothing
        default: return .window
        }
    }

    /// The shortcut for this request in the front app, and a question to ask first when that app may not do what
    /// was asked. Throws when the request does not fit the front app at all.
    func plan(frontBundle: String?, frontName: String) throws -> (shortcut: KeyShortcut, question: String?) {
        let browser = Self.isBrowser(frontBundle)
        func named(_ text: String) -> KeyShortcut { KeyShortcut.named(text)! }
        switch intent {
        case .keys(let shortcut): return (shortcut, nil)
        case .quit: return (named("cmd+q"), nil)
        case .closeTab:
            // Outside a browser ⌘W may close the whole window, so ask first.
            return (named("cmd+w"), browser ? nil : "Close this \(frontName) window? (⌘W)")
        case .closeWindow: return (named(browser ? "cmd+shift+w" : "cmd+w"), nil)
        case .reload:
            guard browser else { throw UserIssue("Reload works in a web browser. Bring one to the front, then try again.") }
            return (named("cmd+r"), nil)
        case .back, .forward:
            guard browser || frontBundle?.lowercased() == "com.apple.finder" else {
                throw UserIssue("Back and forward work in a web browser or Finder. Bring one to the front, then try again.")
            }
            return (named(intent == .back ? "cmd+[" : "cmd+]"), nil)
        }
    }

    static let needsAccessibility = "Airglide needs Accessibility to press keys. Enable it in Airglide → Permissions."
    static let needsFrontApp = "Bring the app you want to the front, then try again."
    static func needsWindow(_ app: String) -> String { "There’s no \(app) window on this screen. Open one, then try again." }
    static let needsFocus = "Click the text or item first, then try again."
}
