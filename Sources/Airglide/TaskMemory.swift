import Foundation

enum TaskMemoryKind: String, Codable, CaseIterable, Equatable {
    case score
    case draft
    case fact
    case sessionContext

    var label: String {
        switch self {
        case .score: return "Score"
        case .draft: return "Draft"
        case .fact: return "Task fact"
        case .sessionContext: return "Session context"
        }
    }
}

struct TaskMemoryItem: Identifiable, Codable, Equatable {
    var id: UUID
    var taskID: String
    var key: String
    var value: String
    var numericValue: Int?
    var kind: TaskMemoryKind
    var scope: RuleScope
    var round: Int
    var revision: Int

    init(
        id: UUID = UUID(),
        taskID: String = "default",
        key: String,
        value: String,
        numericValue: Int? = nil,
        kind: TaskMemoryKind = .fact,
        scope: RuleScope = .session,
        round: Int = 1,
        revision: Int = 0
    ) {
        self.id = id
        self.taskID = taskID
        self.key = key
        self.value = value
        self.numericValue = numericValue
        self.kind = kind
        self.scope = scope
        self.round = round
        self.revision = revision
    }
}

struct ScoreRoundSnapshot: Codable, Equatable {
    let round: Int
    let scores: [String: Int]
}

enum TaskMemoryCommand: Equatable {
    case setScore(participants: [String], value: Int, taskID: String)
    case adjustScore(participant: String, delta: Int, taskID: String)
    case advanceRound(taskID: String)
    case saveDraft(key: String, text: String, taskID: String)
    case setFact(key: String, value: String, taskID: String)
    case inspectMemory
    case resetMemory

    static func parse(_ input: String, defaultTaskID: String = "default") -> TaskMemoryCommand? {
        let trimmed = input.trimmingCharacters(in: .whitespacesAndNewlines)
            .replacingOccurrences(of: #"(?i)^please\s+"#, with: "", options: .regularExpression)
        let normalized = RuleTrigger.normalized(trimmed)
        guard !normalized.isEmpty else { return nil }

        if ["reset memory", "reset airglide memory", "reset airglide's memory", "reset skydive memory",
            "reset skydive's memory", "clear memory", "clear session memory", "forget task state"].contains(normalized) {
            return .resetMemory
        }
        if ["show memory", "inspect memory", "what is in memory", "what's in memory",
            "show task memory", "show session memory"].contains(normalized) {
            return .inspectMemory
        }
        if ["next round", "start round 2", "start next round", "new round"].contains(normalized) {
            return .advanceRound(taskID: defaultTaskID)
        }

        // "give us a score of zero", "set our scores to 0", "give us scores of 0"
        if let match = normalized.wholeMatch(of: #/(?:give us|set (?:us|our|both|everyone)) (?:a )?scores? (?:of|to) ([a-z0-9-]+)$/#),
           let value = parseIntToken(String(match.1)) {
            return .setScore(participants: ["Player 1", "Player 2"], value: value, taskID: defaultTaskID)
        }

        // "give Alex a score of 2" / "set Alex's score to 3"
        if let match = normalized.wholeMatch(of: #/(?:give|set) ([a-z0-9 ]+?)(?:'s)? (?:a )?score (?:of|to) ([a-z0-9-]+)$/#),
           let value = parseIntToken(String(match.2)) {
            let participant = String(match.1).trimmingCharacters(in: .whitespacesAndNewlines)
            if !participant.isEmpty {
                return .setScore(participants: [participant.capitalized], value: value, taskID: defaultTaskID)
            }
        }

        // "add 1 to Alex's score" / "give Alex 1 point"
        if let match = normalized.wholeMatch(of: #/add ([a-z0-9-]+)(?: points?)? to ([a-z0-9 ]+?)(?:'s)? score$/#),
           let delta = parseIntToken(String(match.1)) {
            let participant = String(match.2).trimmingCharacters(in: .whitespacesAndNewlines)
            if !participant.isEmpty {
                return .adjustScore(participant: participant.capitalized, delta: delta, taskID: defaultTaskID)
            }
        }
        if let match = normalized.wholeMatch(of: #/give ([a-z0-9 ]+?) ([a-z0-9-]+) points?$/#),
           let delta = parseIntToken(String(match.2)) {
            let participant = String(match.1).trimmingCharacters(in: .whitespacesAndNewlines)
            if !participant.isEmpty {
                return .adjustScore(participant: participant.capitalized, delta: delta, taskID: defaultTaskID)
            }
        }

        return nil
    }

    private static func parseIntToken(_ token: String) -> Int? {
        if let number = Int(token) { return number }
        switch token.lowercased() {
        case "zero": return 0
        case "one": return 1
        case "two": return 2
        case "three": return 3
        case "four": return 4
        case "five": return 5
        case "six": return 6
        case "seven": return 7
        case "eight": return 8
        case "nine": return 9
        case "ten": return 10
        default: return nil
        }
    }
}

/// Session-scoped retained task state, intentionally separate from durable standing rules.
/// A fresh launch creates a fresh store so temporary task context never silently leaks across restarts.
@MainActor
final class TaskMemoryStore: ObservableObject {
    static let shared = TaskMemoryStore()

    @Published private(set) var items: [TaskMemoryItem] = []
    @Published private(set) var roundHistory: [String: [ScoreRoundSnapshot]] = [:]
    @Published private(set) var currentRound: [String: Int] = [:]
    @Published private(set) var pausedDrafts: [String: String] = [:]

    private var nextRevision = 1

    var isEmpty: Bool {
        items.isEmpty && roundHistory.isEmpty && pausedDrafts.isEmpty
    }

    func setScore(participant: String, value: Int, taskID: String = "default", round: Int? = nil) {
        let activeRound = round ?? currentRound[taskID] ?? 1
        currentRound[taskID] = activeRound
        upsertItem(
            taskID: taskID,
            key: participant,
            value: "\(value)",
            numericValue: value,
            kind: .score,
            round: activeRound
        )
        recordRoundSnapshot(taskID: taskID, round: activeRound)
    }

    func adjustScore(participant: String, delta: Int, taskID: String = "default", round: Int? = nil) {
        let current = score(for: participant, taskID: taskID) ?? 0
        setScore(participant: participant, value: current + delta, taskID: taskID, round: round)
    }

    func score(for participant: String, taskID: String = "default") -> Int? {
        let target = RuleTrigger.normalized(participant)
        return items.first {
            $0.taskID == taskID && $0.kind == .score && RuleTrigger.normalized($0.key) == target
        }?.numericValue
    }

    func scores(taskID: String = "default") -> [String: Int] {
        var map: [String: Int] = [:]
        for item in items where item.taskID == taskID && item.kind == .score {
            if let numeric = item.numericValue {
                map[item.key] = numeric
            }
        }
        return map
    }

    @discardableResult
    func advanceRound(taskID: String = "default") -> Int {
        let next = (currentRound[taskID] ?? 1) + 1
        currentRound[taskID] = next
        recordRoundSnapshot(taskID: taskID, round: next)
        return next
    }

    func scoreHistory(taskID: String = "default") -> [ScoreRoundSnapshot] {
        roundHistory[taskID] ?? []
    }

    func saveDraft(_ text: String, key: String = "draft", taskID: String = "default") {
        let compositeKey = "\(taskID)::\(key)"
        pausedDrafts[compositeKey] = text
        upsertItem(
            taskID: taskID,
            key: key,
            value: text,
            numericValue: nil,
            kind: .draft,
            round: currentRound[taskID] ?? 1
        )
    }

    func draft(key: String = "draft", taskID: String = "default") -> String? {
        pausedDrafts["\(taskID)::\(key)"]
    }

    func setFact(key: String, value: String, taskID: String = "default") {
        upsertItem(
            taskID: taskID,
            key: key,
            value: value,
            numericValue: nil,
            kind: .fact,
            round: currentRound[taskID] ?? 1
        )
    }

    func fact(key: String, taskID: String = "default") -> String? {
        let target = RuleTrigger.normalized(key)
        return items.first {
            $0.taskID == taskID && $0.kind == .fact && RuleTrigger.normalized($0.key) == target
        }?.value
    }

    func items(for taskID: String) -> [TaskMemoryItem] {
        items.filter { $0.taskID == taskID }
    }

    @discardableResult
    func apply(_ command: TaskMemoryCommand) -> String {
        switch command {
        case .setScore(let participants, let value, let taskID):
            for participant in participants {
                setScore(participant: participant, value: value, taskID: taskID)
            }
            return "Score set to \(value) for \(participants.joined(separator: ", "))."
        case .adjustScore(let participant, let delta, let taskID):
            adjustScore(participant: participant, delta: delta, taskID: taskID)
            let updated = score(for: participant, taskID: taskID) ?? delta
            return "\(participant) score is now \(updated)."
        case .advanceRound(let taskID):
            let round = advanceRound(taskID: taskID)
            return "Advanced to round \(round)."
        case .saveDraft(let key, let text, let taskID):
            saveDraft(text, key: key, taskID: taskID)
            return "Saved draft “\(key)”."
        case .setFact(let key, let value, let taskID):
            setFact(key: key, value: value, taskID: taskID)
            return "Noted \(key): \(value)."
        case .inspectMemory:
            return items.isEmpty ? "Memory is empty." : "\(items.count) retained task item(s)."
        case .resetMemory:
            resetMemory()
            return "Session memory cleared."
        }
    }

    func clearTask(_ taskID: String) {
        items.removeAll { $0.taskID == taskID }
        roundHistory.removeValue(forKey: taskID)
        currentRound.removeValue(forKey: taskID)
        let prefix = "\(taskID)::"
        pausedDrafts = pausedDrafts.filter { !$0.key.hasPrefix(prefix) }
    }

    /// Resets retained session task state without modifying durable standing rules.
    func resetMemory() {
        items.removeAll()
        roundHistory.removeAll()
        currentRound.removeAll()
        pausedDrafts.removeAll()
    }

    private func upsertItem(
        taskID: String,
        key: String,
        value: String,
        numericValue: Int?,
        kind: TaskMemoryKind,
        round: Int
    ) {
        let rev = nextRevision
        nextRevision += 1
        let target = RuleTrigger.normalized(key)
        if let index = items.firstIndex(where: {
            $0.taskID == taskID && $0.kind == kind && RuleTrigger.normalized($0.key) == target
        }) {
            items[index].value = value
            items[index].numericValue = numericValue
            items[index].round = round
            items[index].revision = rev
        } else {
            items.append(TaskMemoryItem(
                taskID: taskID,
                key: key,
                value: value,
                numericValue: numericValue,
                kind: kind,
                scope: .session,
                round: round,
                revision: rev
            ))
        }
    }

    private func recordRoundSnapshot(taskID: String, round: Int) {
        let snapshot = ScoreRoundSnapshot(round: round, scores: scores(taskID: taskID))
        var history = roundHistory[taskID] ?? []
        if let index = history.firstIndex(where: { $0.round == round }) {
            history[index] = snapshot
        } else {
            history.append(snapshot)
        }
        roundHistory[taskID] = history
    }
}
