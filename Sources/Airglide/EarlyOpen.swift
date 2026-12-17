import Foundation

/// `--early-open`, off unless a launch asks for it. A spoken "open X" or "switch to X" that names an app outright runs
/// after the shorter command pause instead of the usual one. Words that begin with "and" or "then" and are heard within
/// a second of it join it as the rest of the request, and run once the app is in front, as the rest of "open Calculator
/// and add 2 and 2" does. Nothing else joins: any other words are a request of their own.
enum EarlyOpen {
    static let option = "--early-open"
    /// How soon after the open the next words must begin to join it.
    static let window: Duration = .seconds(1)

    /// True for words that only open or switch to an app named outright, with nothing after the name, and no other app
    /// whose name goes on from the one heard, such as "Safari Technology Preview" after "Safari". A name heard in part,
    /// or one a longer name begins with, waits the usual pause, so a name still being said is not opened early.
    @MainActor
    static func opensOnly(_ prompt: String) -> Bool {
        guard let parsed = AppPromptParser.parse(prompt), ["open", "switch to"].contains(parsed.verb),
              case let .resolved(target, kind) = AppTarget.resolveResult(prompt), kind != .tokenPrefix else { return false }
        let name = target.name.lowercased() + " "
        return !AppCatalog.live.entries.contains { $0.name.lowercased().hasPrefix(name) }
    }

    /// The words after a first "and", "then" or "and then", or nil when the words begin with anything else or hold
    /// nothing after it.
    static func rest(of words: String) -> String? {
        let trimmed = words.trimmingCharacters(in: .whitespacesAndNewlines.union(.punctuationCharacters))
        guard let lead = trimmed.range(of: #"(?i)^(?:and then|and|then)\b[\s,]*"#, options: .regularExpression) else {
            return nil
        }
        let rest = String(trimmed[lead.upperBound...]).trimmingCharacters(in: .whitespacesAndNewlines)
        return rest.isEmpty ? nil : rest
    }

    /// True for words that are only "and" or "then", which wait for a rest that may never come.
    static func isLeadAlone(_ words: String) -> Bool {
        let said = TaskCompleteness.words(words)
        return !said.isEmpty && said.allSatisfy { $0 == "and" || $0 == "then" }
    }
}
