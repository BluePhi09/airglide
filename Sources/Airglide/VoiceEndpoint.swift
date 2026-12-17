import Foundation

/// Collects one spoken request until its words describe a task. Every listening timing lives here.
struct VoiceEndpoint {
    struct Timing: Equatable, Sendable {
        /// Quiet needed after the last transcript change and after the last sound before the words are judged.
        var pause: Duration = .milliseconds(800)
        /// A transcript unchanged for this long is judged even while the room stays loud.
        var stall: Duration = .seconds(2)
        /// Quiet after an unfinished request before its words move into the command field.
        var hold: Duration = .seconds(8)
        /// The longest single request.
        var ceiling: Duration = .seconds(60)
        /// Fewer words than this are not a request on their own.
        var minimumWords = 3
    }

    /// What the listener does with the words when they are judged.
    enum Outcome: Equatable {
        /// The words describe a task: run them as one command.
        case submit(String)
        /// Only fillers or the wake word: forget them and keep listening.
        case drop
        /// An unfinished request after the hold: keep it as a draft, run nothing.
        case draft(String)
    }

    var timing = Timing()
    /// A draft the next speech continues.
    private var carried = ""
    /// Recognizer finals and transcripts the recognizer dropped when it started over.
    private var earlier = ""
    /// The recognizer's current hypothesis.
    private var segment = ""
    /// Words at the start of the recognizer's transcript that were already used.
    private var consumed: [String] = []
    private var startedAt: ContinuousClock.Instant?
    private var changedAt: ContinuousClock.Instant?
    /// The change that was last judged unfinished.
    private var judgedAt: ContinuousClock.Instant?
    private(set) var lastSound: ContinuousClock.Instant?

    init(timing: Timing = Timing()) {
        self.timing = timing
    }

    var isOpen: Bool { startedAt != nil }

    /// Everything heard so far in this request.
    var text: String {
        [carried, earlier, segment].filter { !$0.isEmpty }.joined(separator: " ")
    }

    mutating func heardSound(at now: ContinuousClock.Instant) {
        lastSound = now
    }

    func heardSound(within window: Duration, of now: ContinuousClock.Instant) -> Bool {
        guard let lastSound else { return false }
        return now < lastSound + window
    }

    /// Continues a draft with the next words heard.
    mutating func carry(_ draft: String) {
        guard !isOpen else { return }
        carried = draft.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// A new recognition task starts its transcript from nothing.
    mutating func newTranscript() {
        consumed = []
    }

    /// Takes the recognizer's newest hypothesis. A final is kept and listening goes on.
    /// Returns false when nothing changed.
    @discardableResult
    mutating func hear(_ words: String, at now: ContinuousClock.Instant, final: Bool = false) -> Bool {
        var words = words.trimmingCharacters(in: .whitespacesAndNewlines)
        if !consumed.isEmpty {
            let parts = words.split(whereSeparator: \.isWhitespace)
            if parts.count >= consumed.count,
               zip(parts, consumed).allSatisfy({ Self.plain($0.0) == $0.1 }) {
                words = parts.dropFirst(consumed.count).joined(separator: " ")
            } else {
                consumed = []
            }
        }
        if words.isEmpty {
            if final {
                consumed = []
                segment = ""
            }
            return false
        }
        guard words != segment || final else { return false }
        if final { Timings.recognizerFinal(changed: words != segment, at: now) }
        let before = TaskCompleteness.words(text)
        // A recognizer can start its transcript over after a pause. Keep what it dropped.
        // Words already judged unfinished are settled, so new words that do not extend them follow them.
        let settled = judgedAt != nil && judgedAt == changedAt
        if Self.startsOver(from: segment, to: words) || (settled && !Self.extends(segment, with: words)) {
            earlier = Self.join(earlier, segment)
        }
        segment = words
        if final {
            // The recognizer is done with these words; its next transcript starts empty.
            earlier = Self.join(earlier, segment)
            segment = ""
            consumed = []
        }
        if startedAt == nil { startedAt = now }
        // A final or a revision that only confirms the words already heard is no new speech:
        // the pause keeps running from the last real change.
        if changedAt != nil && TaskCompleteness.words(text) == before { return false }
        changedAt = now
        return true
    }

    /// The next moment the words are judged, given what has been heard so far.
    var deadline: ContinuousClock.Instant? {
        guard let startedAt, let changedAt else { return nil }
        var due = changedAt + timing.pause
        if let lastSound {
            due = max(due, min(lastSound + timing.pause, changedAt + timing.stall))
        }
        // Unfinished words wait the hold from the same quiet moment.
        if judgedAt == changedAt { due = due - timing.pause + timing.hold }
        return min(due, startedAt + timing.ceiling)
    }

    /// True while unfinished words wait the hold for the rest of the request.
    var waitsForTheRest: Bool { judgedAt != nil && judgedAt == changedAt }

    /// Judges the words once their deadline has passed. Returns nil while listening goes on.
    mutating func settle(at now: ContinuousClock.Instant, isCommand: (String) -> Bool) -> Outcome? {
        guard let startedAt, let changedAt, let due = deadline, now >= due else { return nil }
        let words = text
        let verdict = TaskCompleteness.verdict(words, minimumWords: timing.minimumWords, isCommand: isCommand)
        switch verdict.completeness {
        case .filler:
            drop()
            return .drop
        case .complete:
            cancel()
            return .submit(verdict.request)
        case .incomplete:
            if now >= startedAt + timing.ceiling { return .submit(finish()) }
            if judgedAt == changedAt { return .draft(park()) }
            judgedAt = changedAt
            return nil
        }
    }

    mutating func finish() -> String {
        Timings.speechEnded(VoiceMarks(start: startedAt, lastWords: changedAt, lastSound: lastSound, deadline: deadline))
        let spoken = text
        cancel()
        return spoken
    }

    mutating func cancel() {
        carried = ""
        earlier = ""
        segment = ""
        consumed = []
        startedAt = nil
        changedAt = nil
        judgedAt = nil
    }

    /// Forgets the words but remembers that the recognizer's transcript already holds them.
    private mutating func drop() {
        let used = segment.split(whereSeparator: \.isWhitespace).map { Self.plain($0) }
        cancel()
        consumed = used
    }

    private mutating func park() -> String {
        let words = text
        drop()
        return words
    }

    /// A revision keeps its length or its opening word. A fresh start has neither.
    static func startsOver(from previous: String, to next: String) -> Bool {
        let before = previous.lowercased().split(whereSeparator: \.isWhitespace)
        let after = next.lowercased().split(whereSeparator: \.isWhitespace)
        guard before.count >= 3, let first = after.first, after.count * 2 <= before.count else { return false }
        return first != before[0]
    }

    /// True when the next hypothesis revises or extends the previous one rather than starting fresh.
    static func extends(_ previous: String, with next: String) -> Bool {
        let before = TaskCompleteness.words(previous)
        let after = TaskCompleteness.words(next)
        guard let first = before.first else { return true }
        return after.first == first
    }

    private static func join(_ first: String, _ second: String) -> String {
        first.isEmpty ? second : second.isEmpty ? first : first + " " + second
    }

    private static func plain<S: StringProtocol>(_ word: S) -> String {
        TaskCompleteness.plain(word)
    }
}

extension VoiceEndpoint.Timing {
    /// The pauses, in milliseconds, that a launch may ask for.
    static let pauseRange = 200...2000
    /// The timings for this run. `--pause-ms <milliseconds>` sets the pause for one run only, so testers
    /// can measure how short it can be before people are cut off.
    static let launch = withPause(CommandLine.value("--pause-ms"))

    /// The usual timings with the pause given in milliseconds, kept within `pauseRange`.
    static func withPause(_ milliseconds: String?) -> Self {
        var timing = Self()
        if let value = milliseconds.flatMap({ Int($0.trimmingCharacters(in: .whitespaces)) }) {
            timing.pause = .milliseconds(min(max(value, pauseRange.lowerBound), pauseRange.upperBound))
        }
        return timing
    }
}

/// Decides whether collected words describe a task. All word lists live here.
enum TaskCompleteness: Equatable {
    case complete
    case incomplete
    case filler

    /// Words that carry no request on their own, including greetings and the wake word.
    static let fillers: Set<String> = [
        "um", "uh", "hmm", "er", "okay", "ok", "so", "well", "like", "yeah", "hey", "hi", "airglide"
    ]

    /// A request does not end on one of these words.
    static let openEndings: Set<String> = [
        "and", "or", "but", "so", "then", "because", "if", "when", "while", "to",
        "the", "a", "an", "my", "your", "our", "their", "this", "these", "those",
        "with", "for", "of", "in", "on", "at", "from", "into", "about", "like",
        "um", "uh", "please", "also", "plus"
    ]

    /// An article or possessive leaves even a recognized command without its object.
    static let danglingArticles: Set<String> = ["the", "a", "an", "my", "your", "our", "their"]

    /// A request does not end on one of these lead-ins.
    static let leadIns: [[String]] = [
        "can you", "could you", "would you", "will you", "i want", "i want to", "i need", "i need to",
        "i'd like", "i'd like to", "let's", "go ahead and", "and then"
    ].map { $0.split(separator: " ").map(String.init) }

    /// Politeness and closers that end a request rather than leave it open. Words held back only because
    /// they end on one of these are judged by the words before it: "reply to this email please" is
    /// complete, "could you please" is not.
    static let closers: [[String]] = ["please", "thanks", "thank you", "now", "for me"]
        .map { $0.split(separator: " ").map(String.init) }

    /// - Parameter isCommand: true when the session would run the text as a command on its own.
    static func judge(_ text: String, minimumWords: Int = VoiceEndpoint.Timing().minimumWords,
                      isCommand: (String) -> Bool) -> TaskCompleteness {
        verdict(text, minimumWords: minimumWords, isCommand: isCommand).completeness
    }

    /// Judges the words and names the request to run when they are complete: the words as spoken, or a
    /// recognized command without the closers after it, so "stop please" runs "stop".
    static func verdict(_ text: String, minimumWords: Int = VoiceEndpoint.Timing().minimumWords,
                        isCommand: (String) -> Bool) -> (completeness: TaskCompleteness, request: String) {
        let spoken = text.trimmingCharacters(in: .whitespacesAndNewlines)
        let words = Self.words(spoken)
        guard let last = words.last, !words.allSatisfy({ fillers.contains($0) }) else { return (.filler, spoken) }
        if isCommand(spoken) && !danglingArticles.contains(last) { return (.complete, spoken) }
        // The words before closers at the end, when there are any besides fillers.
        var core = words
        while let closer = closers.first(where: { core.count >= $0.count && Array(core.suffix($0.count)) == $0 }) {
            core.removeLast(closer.count)
        }
        let polite = core.count < words.count && !core.allSatisfy({ fillers.contains($0) })
        if polite, let end = core.last, !danglingArticles.contains(end) {
            let command = dropping(words.count - core.count, from: spoken)
            if isCommand(command) { return (.complete, command) }
        }
        let count = words.reduce(0) { $0 + max(1, $1.unicodeScalars.filter(Self.isIdeograph).count) }
        if endsClosed(words) && count >= minimumWords { return (.complete, spoken) }
        // Closers only finish words that were held back, never hold back words that were finished.
        guard polite else { return (.incomplete, spoken) }
        return (endsClosed(core) && count >= minimumWords ? .complete : .incomplete, spoken)
    }

    /// True when the words end neither on an open word nor on a lead-in.
    private static func endsClosed(_ words: [String]) -> Bool {
        guard let last = words.last, !openEndings.contains(last) else { return false }
        return !leadIns.contains(where: { words.count >= $0.count && Array(words.suffix($0.count)) == $0 })
    }

    /// The spoken text without its last words, written as they were spoken.
    private static func dropping(_ count: Int, from text: String) -> String {
        var tokens = text.split(whereSeparator: \.isWhitespace)
        var left = count
        while left > 0, let token = tokens.popLast() {
            if !plain(token).isEmpty { left -= 1 }
        }
        return tokens.joined(separator: " ").trimmingCharacters(in: .punctuationCharacters.union(.whitespaces))
    }

    /// Lowercased words without surrounding punctuation, the same in every locale.
    static func words(_ text: String) -> [String] {
        text.split(whereSeparator: \.isWhitespace).map { plain($0) }.filter { !$0.isEmpty }
    }

    static func plain<S: StringProtocol>(_ word: S) -> String {
        word.replacingOccurrences(of: "\u{2019}", with: "'")
            .lowercased(with: Locale(identifier: "en_US_POSIX"))
            .trimmingCharacters(in: .punctuationCharacters.union(.symbols).union(.whitespaces))
    }

    /// Each Han character counts as a word, since Chinese is written without spaces.
    private static func isIdeograph(_ scalar: Unicode.Scalar) -> Bool {
        (0x4E00...0x9FFF).contains(scalar.value) || (0x3400...0x4DBF).contains(scalar.value)
    }
}

/// Judges sound against the room's own noise floor, so a quiet microphone still counts.
struct SoundFloor {
    /// Sound is this many times the floor, plus a margin.
    var ratio = 2.5
    var margin = 0.004
    /// Seconds for the floor to follow a louder room, and a quieter one.
    var rise = 30.0
    var fall = 0.15
    var startCeiling = 0.05
    private(set) var floor: Double?

    mutating func reset() {
        floor = nil
    }

    /// Takes one input level and the seconds since the previous one. Returns true for sound.
    mutating func hears(_ level: Double, after elapsed: Double) -> Bool {
        // A muted or gated input reports exact silence and says nothing about the room.
        guard level > 0 else { return false }
        guard let current = floor else {
            let first = min(level, startCeiling)
            floor = first
            return level > first * ratio + margin
        }
        let seconds = min(max(elapsed, 0), 0.5)
        let step = 1 - exp(-seconds / (level < current ? fall : rise))
        let next = current + (level - current) * step
        floor = next
        return level > next * ratio + margin
    }
}

extension Duration {
    var inSeconds: Double {
        Double(components.seconds) + Double(components.attoseconds) / 1e18
    }
}
