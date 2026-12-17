import Foundation

/// The words Accessibility gives for one control, as a click on a named control compares them. A text field's value
/// is never among them: only the hint it shows while empty, its identifier and the words that describe it.
struct ControlLabels: Equatable, Sendable {
    var title: String?
    var description: String?
    var help: String?
    var placeholder: String?
    var identifier: String?
    var roleDescription: String?
    var role: String
    var subrole: String?
    /// Calculator's buttons carry English digit names, so "seven" presses 7.
    var calculatorButton = false

    init(title: String? = nil, description: String? = nil, help: String? = nil, placeholder: String? = nil,
         identifier: String? = nil, roleDescription: String? = nil, role: String, subrole: String? = nil,
         calculatorButton: Bool = false) {
        self.title = title
        self.description = description
        self.help = help
        self.placeholder = placeholder
        self.identifier = identifier
        self.roleDescription = roleDescription
        self.role = role
        self.subrole = subrole
        self.calculatorButton = calculatorButton
    }

    /// Each label with where it came from, in the order a tie between two of them is reported. A role description
    /// counts only for a text field, where it can say more than the role, as Safari's "smart search field" does;
    /// a button's says only "button".
    var sources: [(source: LabelSource, text: String)] {
        var list: [(LabelSource, String?)] = [(.title, title), (.description, description), (.identifier, identifier),
                                              (.placeholder, placeholder), (.help, help)]
        if NamedControlMatch.fieldRoles.contains(role) { list.append((.roleDescription, roleDescription)) }
        return list.compactMap { source, text in
            guard let text = text?.trimmingCharacters(in: .whitespacesAndNewlines), !text.isEmpty else { return nil }
            return (source: source, text: String(text.prefix(256)))
        }
    }
}

/// Where the words that matched came from.
enum LabelSource: String, Equatable, Sendable {
    case title
    case description
    case identifier
    case placeholder
    case help
    case roleDescription = "role description"
}

/// How well the words fit a label, best first.
enum MatchKind: Int, Comparable, Sendable {
    /// The label is the words: "Reload" for "reload", or the identifier "BackButton" for "back".
    case exact
    /// The label is the words with only small words around them: "Go back" for "back", "Reload this page" for "reload".
    case words
    /// The label names the same control in other words, for its role: "Reload this page" for "refresh".
    case synonym
    /// The label holds the words among others: "Go back and forward" for "back". Never acted on.
    case contains

    static func < (lhs: MatchKind, rhs: MatchKind) -> Bool { lhs.rawValue < rhs.rawValue }

    var name: String {
        switch self {
        case .exact: return "exact match"
        case .words: return "whole-word match"
        case .synonym: return "synonym"
        case .contains: return "partial match"
        }
    }
}

/// The best way the words fit one control: how, and which of its labels.
struct LabelMatch: Equatable, Sendable {
    var kind: MatchKind
    var source: LabelSource
    var text: String
}

/// A control that fits the words, by its place in the list it came from.
struct RankedControl: Equatable, Sendable {
    var index: Int
    var match: LabelMatch
}

/// What a click on a named control decided among the controls it read.
struct NamedChoice: Equatable, Sendable {
    /// The controls that fit, best kind first, in the order given within a kind.
    var ranked: [RankedControl] = []
    /// The one to act on: the only control with the best kind, when that kind is better than a partial match.
    var chosen: Int?
    /// With none chosen, the controls that share the best kind.
    var tied: [Int] = []
}

/// Which control a click on a name means. One pure rule, labels in and ranked controls out, so a scan of the window
/// and anything else holding the same labels decide alike.
///
/// An exact match beats a whole-word match, which beats a synonym. A control is chosen only when no other shares its
/// kind; two that do are named back to the person instead of one being guessed. A partial match, where the words sit
/// among other words, is never acted on: "close" must not press "Close Other Tabs". Words inside a longer word never
/// match at all, so "back" finds neither "Feedback" nor "Background".
enum NamedControlMatch {
    static let buttonRoles: Set<String> = ["AXButton", "AXMenuButton"]
    static let fieldRoles: Set<String> = ["AXTextField", "AXComboBox", "AXTextArea"]

    /// Small words that change nothing about which control is meant: "Go back", "Reload this page".
    static let lightWords: Set<String> = ["a", "an", "the", "this", "go", "page"]

    /// Words that name the same control, for the roles it has. Each phrase belongs to one group only, and none is so
    /// general that two different controls in one window would both fit it: "search field" is left out, since a page's
    /// own search box fits it as well as the address field. "Close button" and "new tab button" need no entry: a last
    /// "button" is dropped from both sides.
    static let synonyms: [(roles: Set<String>, phrases: [String])] = [
        (roles: buttonRoles, phrases: ["back", "go back", "previous page"]),
        (roles: buttonRoles, phrases: ["forward", "go forward", "next page"]),
        (roles: buttonRoles, phrases: ["reload", "refresh"]),
        (roles: ["AXTextField", "AXComboBox"], phrases: ["address bar", "address field", "url bar", "url field",
                                                         "location bar", "smart search field"])
    ]

    /// Each group's phrases as the words a label is compared by.
    static let synonymCores: [(roles: Set<String>, cores: [[String]])] = synonyms.map { group in
        (roles: group.roles, cores: group.phrases.map { core(words($0)) })
    }

    /// The words of a label as a click compares them: lower case, split at anything but letters and digits, with
    /// apostrophes dropped so "Don’t Save" reads "dont save". An identifier is also split where its case changes, so
    /// "BackButton" reads "back button" and "WEB_BROWSER_ADDRESS_AND_SEARCH_FIELD" reads "web browser address and
    /// search field". A last "button" goes, as it goes from what is said: "click the back button" asks for "back".
    static func words(_ text: String, identifier: Bool = false) -> [String] {
        let characters = Array(text.replacingOccurrences(of: "’", with: "").replacingOccurrences(of: "'", with: ""))
        var tokens: [String] = []
        var current = ""
        func flush() {
            if !current.isEmpty { tokens.append(current.lowercased()) }
            current = ""
        }
        for (index, character) in characters.enumerated() {
            guard character.isLetter || character.isNumber else {
                flush()
                continue
            }
            if identifier, let previous = current.last {
                let nextIsLower = index + 1 < characters.count && characters[index + 1].isLowercase
                if (previous.isLowercase && character.isUppercase)
                    || (previous.isUppercase && character.isUppercase && nextIsLower) {
                    flush()
                }
            }
            current.append(character)
        }
        flush()
        if tokens.count > 1, tokens.last == "button" { tokens.removeLast() }
        return tokens
    }

    private static func core(_ words: [String]) -> [String] {
        words.filter { !lightWords.contains($0) }
    }

    /// The best way the spoken words fit a control with these labels, or nil when they do not fit it.
    static func match(_ spoken: String, _ labels: ControlLabels) -> LabelMatch? {
        let said = words(spoken)
        guard !said.isEmpty else { return nil }
        if labels.calculatorButton, let wanted = NativeControl.digit(spoken.trimmingCharacters(in: .whitespaces)) {
            for (source, text) in labels.sources where [.title, .description, .identifier].contains(source) {
                if NativeControl.digit(text) == wanted { return LabelMatch(kind: .exact, source: source, text: text) }
            }
        }
        var best: LabelMatch?
        for (source, text) in labels.sources {
            guard let kind = kind(said, words(text, identifier: source == .identifier), role: labels.role) else { continue }
            if best.map({ kind < $0.kind }) ?? true { best = LabelMatch(kind: kind, source: source, text: text) }
        }
        return best
    }

    private static func kind(_ said: [String], _ label: [String], role: String) -> MatchKind? {
        guard !label.isEmpty else { return nil }
        if label == said { return .exact }
        let wanted = core(said)
        let shown = core(label)
        guard !wanted.isEmpty, !shown.isEmpty else { return nil }
        if shown == wanted { return .words }
        if synonymCores.contains(where: { $0.roles.contains(role) && $0.cores.contains(wanted) && $0.cores.contains(shown) }) {
            return .synonym
        }
        if shown.count > wanted.count, appears(wanted, in: shown) { return .contains }
        return nil
    }

    /// True when every word of `wanted` appears in `shown`, whole and in the same order.
    private static func appears(_ wanted: [String], in shown: [String]) -> Bool {
        var rest = wanted[...]
        for word in shown where word == rest.first {
            rest = rest.dropFirst()
            if rest.isEmpty { return true }
        }
        return rest.isEmpty
    }

    /// Which of these matches to act on, by their places in the list.
    static func decide(_ matches: [LabelMatch?]) -> NamedChoice {
        let ranked = matches.enumerated()
            .compactMap { index, match in match.map { RankedControl(index: index, match: $0) } }
            .sorted { ($0.match.kind, $0.index) < ($1.match.kind, $1.index) }
        guard let best = ranked.first?.match.kind else { return NamedChoice() }
        let top = ranked.filter { $0.match.kind == best }.map(\.index)
        if best != .contains, top.count == 1 { return NamedChoice(ranked: ranked, chosen: top[0]) }
        return NamedChoice(ranked: ranked, tied: top)
    }

    /// What to call a control a click found by words other than its title or description: a field's role description
    /// when it says more than the role, as "smart search field" does, or the hint it shows while empty; then its help
    /// or its identifier.
    static func displayName(_ labels: ControlLabels) -> String? {
        let generic: Set<String> = ["text field", "search text field", "text entry area", "combo box"]
        let described = labels.roleDescription.flatMap { generic.contains($0.lowercased()) ? nil : $0 }
        let ordered = fieldRoles.contains(labels.role)
            ? [described, labels.placeholder, labels.help, labels.identifier]
            : [labels.help, labels.identifier]
        return ordered.compactMap { $0?.trimmingCharacters(in: .whitespacesAndNewlines) }.first { !$0.isEmpty }
    }

    /// Labels in, ranked controls out.
    static func rank(_ spoken: String, _ candidates: [ControlLabels]) -> NamedChoice {
        decide(candidates.map { match(spoken, $0) })
    }

    /// What a click says when more than one control fits the words equally well, naming them.
    static func question(_ spoken: String, names: [String], app: String) -> String {
        var distinct: [String] = []
        for name in names where !distinct.contains(where: { $0.caseInsensitiveCompare(name) == .orderedSame }) {
            distinct.append(name)
        }
        guard distinct.count > 1 else {
            return "\(app) shows \(names.count) “\(distinct.first ?? spoken)” controls. Couldn’t tell which one you mean."
        }
        var listed = Array(distinct.prefix(3))
        if distinct.count > 3 { listed.append("another one") }
        let last = listed.removeLast()
        return "Which “\(spoken)” in \(app): \(listed.joined(separator: ", ")) or \(last)?"
    }

    /// One line for the request report and the timings record: the control chosen and why, or the candidates.
    static func summary(_ spoken: String, choice: NamedChoice, names: [String], roles: [String]) -> String {
        func cut(_ text: String) -> String { text.count > 40 ? String(text.prefix(40)) + "…" : text }
        func describe(_ item: RankedControl) -> String {
            let name = names.indices.contains(item.index) ? cut(names[item.index]) : "?"
            let role = roles.indices.contains(item.index) ? roles[item.index] : "?"
            return "\(name) (\(role)) by \(item.match.source.rawValue) “\(cut(item.match.text))”, \(item.match.kind.name)"
        }
        let head = "named click “\(cut(spoken))”"
        let count = choice.ranked.count == 1 ? "1 candidate" : "\(choice.ranked.count) candidates"
        if let chosen = choice.chosen, let item = choice.ranked.first(where: { $0.index == chosen }) {
            return "\(head) chose \(describe(item)), of \(count)"
        }
        guard let best = choice.ranked.first?.match.kind else { return "\(head) chose none: no control fits" }
        let tied = choice.ranked.filter { choice.tied.contains($0.index) }.prefix(4).map(describe)
        let reason = best == .contains ? "only partial matches" : "\(choice.tied.count) fit equally"
        return "\(head) chose none, \(reason): " + tied.joined(separator: "; ")
    }
}
