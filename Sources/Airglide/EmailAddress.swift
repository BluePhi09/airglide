import Foundation

/// An e-mail address the way it is typed or spoken.
enum EmailAddress {
    /// The one address the words hold, or nil when they hold none. Speech recognizers write a spoken address as
    /// "alex at example dot com", "alex at example.com" or "Alex@example.com.", so "at" and "dot" between words
    /// count as "@" and ".", and the mark that ends the sentence is no part of the address. The domain is
    /// lower-cased always. A spoken part before the "@" is lower-cased too, because its capitals come from the
    /// recognizer's sentence and name casing; a typed one keeps its case.
    static func parse(_ words: String, spoken: Bool) -> String? {
        var text = words.trimmingCharacters(in: .whitespacesAndNewlines)
            .replacingOccurrences(of: #"^(?i:mailto:)"#, with: "", options: .regularExpression)
            .trimmingCharacters(in: CharacterSet(charactersIn: "<>\"'“”‘’").union(.whitespacesAndNewlines))
            .replacingOccurrences(of: #"[.,;:!?]+$"#, with: "", options: .regularExpression)
        for (word, mark) in [("at", "@"), ("dot", "."), ("underscore", "_"), ("dash", "-"), ("hyphen", "-")] {
            text = text.replacingOccurrences(of: #"(?i)\s+"# + word + #"\s+"#, with: mark, options: .regularExpression)
        }
        text = text.replacingOccurrences(of: #"\s*([@._+-])\s*"#, with: "$1", options: .regularExpression)
        guard text.rangeOfCharacter(from: .whitespacesAndNewlines) == nil,
              text.filter({ $0 == "@" }).count == 1, SelectionImport.isEmail(text),
              let at = text.firstIndex(of: "@") else { return nil }
        let local = String(text[..<at])
        let domain = String(text[text.index(after: at)...])
        return (spoken ? local.lowercased() : local) + "@" + domain.lowercased()
    }

    /// The value with the domain of its address lower-cased. A value that is no address, such as a name, stays as it is.
    static func lowercasingDomain(_ value: String) -> String {
        guard SelectionImport.isEmail(value), let at = value.lastIndex(of: "@") else { return value }
        return String(value[..<at]) + "@" + value[value.index(after: at)...].lowercased()
    }
}
