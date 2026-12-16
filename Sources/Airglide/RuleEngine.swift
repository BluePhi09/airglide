import Foundation

enum RuleConflictKind: String, Equatable {
    case domainPreference
    case polarity
    case duplicateTrigger
}

struct RuleConflict: Identifiable, Equatable {
    let id: String
    let kind: RuleConflictKind
    let winner: Rule
    let loser: Rule
    let domain: String?
    let reason: String

    init(kind: RuleConflictKind, winner: Rule, loser: Rule, domain: String? = nil, reason: String) {
        self.id = "\(kind.rawValue):\(winner.id.uuidString):\(loser.id.uuidString)"
        self.kind = kind
        self.winner = winner
        self.loser = loser
        self.domain = domain
        self.reason = reason
    }
}

struct DomainPreference: Equatable {
    let domain: String
    let value: String
}

struct ResolvedRuleSet: Equatable {
    let activeInstructions: [Rule]
    let conflicts: [RuleConflict]
    let domainPreferences: [String: DomainPreference]

    func preferredValue(for domain: String) -> String? {
        domainPreferences[RuleConflictDetector.canonicalDomain(domain)]?.value
    }
}

enum RuleConflictDetector {
    private static let domainRegex = try! NSRegularExpression(
        pattern: #"(?i)\b(?:always\s+)?(?:use|prefer|open|send\s+with|draft\s+in)\s+(.+?)\s+(?:for|as\s+(?:my\s+)?(?:default\s+)?)\s*(.+?)[.!?]*$"#
    )

    private static let polarityAlwaysRegex = try! NSRegularExpression(
        pattern: #"(?i)^(?:always|please\s+always)\s+(.+?)[.!?]*$"#
    )

    private static let polarityNeverRegex = try! NSRegularExpression(
        pattern: #"(?i)^(?:never|do\s+not|don't|dont)\s+(.+?)[.!?]*$"#
    )

    static func canonicalDomain(_ raw: String) -> String {
        let cleaned = RuleTrigger.normalized(raw)
            .replacingOccurrences(of: #"\b(my|the|all|default|app|client)\b"#, with: "", options: .regularExpression)
            .split(whereSeparator: \.isWhitespace).joined(separator: " ")
        switch cleaned {
        case "email", "emails", "mail", "e-mail", "drafting email", "email drafts":
            return "email"
        case "browser", "web", "web browsing", "links":
            return "browser"
        case "calendar", "events", "scheduling", "meetings":
            return "calendar"
        case "notes", "note taking", "writing notes":
            return "notes"
        case "music", "audio", "songs", "playlists":
            return "music"
        case "units", "measurements", "temperature":
            return "units"
        default:
            return cleaned
        }
    }

    static func extractDomainPreference(from task: String) -> DomainPreference? {
        let trimmed = task.trimmingCharacters(in: .whitespacesAndNewlines)
        let ns = trimmed as NSString
        let range = NSRange(location: 0, length: ns.length)
        guard let match = domainRegex.firstMatch(in: trimmed, range: range),
              match.numberOfRanges >= 3 else { return nil }
        let value = ns.substring(with: match.range(at: 1))
            .trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(CharacterSet(charactersIn: "“”\"")))
        let domainRaw = ns.substring(with: match.range(at: 2))
        let domain = canonicalDomain(domainRaw)
        guard !value.isEmpty, !domain.isEmpty else { return nil }
        return DomainPreference(domain: domain, value: value)
    }

    static func extractPolarity(from task: String) -> (positive: Bool, subject: String)? {
        let trimmed = task.trimmingCharacters(in: .whitespacesAndNewlines)
        let ns = trimmed as NSString
        let range = NSRange(location: 0, length: ns.length)
        if let match = polarityAlwaysRegex.firstMatch(in: trimmed, range: range) {
            let subject = RuleTrigger.normalized(ns.substring(with: match.range(at: 1)))
            return subject.isEmpty ? nil : (true, subject)
        }
        if let match = polarityNeverRegex.firstMatch(in: trimmed, range: range) {
            let subject = RuleTrigger.normalized(ns.substring(with: match.range(at: 1)))
            return subject.isEmpty ? nil : (false, subject)
        }
        return nil
    }

    static func detect(in rules: [Rule], activeApp: String? = nil) -> [RuleConflict] {
        RuleResolver.resolve(rules: rules, activeApp: activeApp, request: nil).conflicts
    }
}

enum RuleResolver {
    /// Resolves enabled instruction rules with deterministic precedence:
    /// 1. More specific scope (session > app > durable) wins.
    /// 2. Higher revision wins; if equal, later position in the list wins.
    static func resolve(
        rules: [Rule],
        activeApp: String? = nil,
        request: String? = nil
    ) -> ResolvedRuleSet {
        let indexed = rules.enumerated().filter { _, rule in
            rule.enabled && rule.scope.applies(activeApp: activeApp)
        }

        var conflicts: [RuleConflict] = []
        var losers = Set<UUID>()

        // 1. Domain preference conflicts among instruction rules (e.g. "Use Apple Mail for email" vs "Use Gmail for email").
        var byDomain: [String: [(index: Int, rule: Rule, pref: DomainPreference)]] = [:]
        // 2. Direct polarity conflicts ("Always X" vs "Never X").
        var bySubject: [String: [(index: Int, rule: Rule, positive: Bool)]] = [:]
        // 3. Duplicate non-instruction triggers (e.g. two enabled rules for the same phrase/app/sound).
        var nonInstruction: [(index: Int, rule: Rule)] = []

        for (idx, rule) in indexed {
            if rule.trigger == .instruction, !rule.isSpeechMarker {
                if let pref = RuleConflictDetector.extractDomainPreference(from: rule.task) {
                    byDomain[pref.domain, default: []].append((idx, rule, pref))
                }
                if let pol = RuleConflictDetector.extractPolarity(from: rule.task) {
                    bySubject[pol.subject, default: []].append((idx, rule, pol.positive))
                }
            } else if rule.trigger != .instruction {
                nonInstruction.append((idx, rule))
            }
        }

        var resolvedDomains: [String: DomainPreference] = [:]

        for (domain, group) in byDomain {
            let sorted = group.sorted { lhs, rhs in
                if lhs.rule.scope.specificity != rhs.rule.scope.specificity {
                    return lhs.rule.scope.specificity > rhs.rule.scope.specificity
                }
                if lhs.rule.revision != rhs.rule.revision {
                    return lhs.rule.revision > rhs.rule.revision
                }
                return lhs.index > rhs.index
            }
            guard let top = sorted.first else { continue }
            resolvedDomains[domain] = top.pref
            for challenger in sorted.dropFirst() {
                if RuleTrigger.normalized(challenger.pref.value) != RuleTrigger.normalized(top.pref.value) {
                    losers.insert(challenger.rule.id)
                    conflicts.append(RuleConflict(
                        kind: .domainPreference,
                        winner: top.rule,
                        loser: challenger.rule,
                        domain: domain,
                        reason: "“\(top.pref.value)” overrides “\(challenger.pref.value)” for \(domain)."
                    ))
                }
            }
        }

        for (subject, group) in bySubject {
            let hasPositive = group.contains { $0.positive }
            let hasNegative = group.contains { !$0.positive }
            guard hasPositive && hasNegative else { continue }
            let sorted = group.sorted { lhs, rhs in
                if lhs.rule.scope.specificity != rhs.rule.scope.specificity {
                    return lhs.rule.scope.specificity > rhs.rule.scope.specificity
                }
                if lhs.rule.revision != rhs.rule.revision {
                    return lhs.rule.revision > rhs.rule.revision
                }
                return lhs.index > rhs.index
            }
            guard let top = sorted.first else { continue }
            for challenger in sorted.dropFirst() where challenger.positive != top.positive {
                losers.insert(challenger.rule.id)
                conflicts.append(RuleConflict(
                    kind: .polarity,
                    winner: top.rule,
                    loser: challenger.rule,
                    domain: subject,
                    reason: "“\(top.rule.task)” contradicts and overrides “\(challenger.rule.task)”."
                ))
            }
        }

        for i in 0..<nonInstruction.count {
            for j in (i + 1)..<nonInstruction.count {
                let first = nonInstruction[i]
                let second = nonInstruction[j]
                if first.rule.trigger.matches(second.rule.trigger) {
                    let secondWins = (second.rule.scope.specificity, second.rule.revision, second.index) >
                        (first.rule.scope.specificity, first.rule.revision, first.index)
                    let winner = secondWins ? second.rule : first.rule
                    let loser = secondWins ? first.rule : second.rule
                    conflicts.append(RuleConflict(
                        kind: .duplicateTrigger,
                        winner: winner,
                        loser: loser,
                        domain: winner.trigger.label,
                        reason: "Multiple enabled rules share trigger “\(winner.trigger.label)”."
                    ))
                }
            }
        }

        // Single-turn request override for domain preferences (e.g. "Draft an email in Gmail").
        if let request, let explicit = extractExplicitRequestOverride(from: request) {
            resolvedDomains[explicit.domain] = explicit
        }

        let activeInstructions = indexed
            .map(\.element)
            .filter { $0.trigger == .instruction && !$0.isSpeechMarker && !losers.contains($0.id) }

        return ResolvedRuleSet(
            activeInstructions: activeInstructions,
            conflicts: conflicts,
            domainPreferences: resolvedDomains
        )
    }

    private static let explicitInAppRegex = try! NSRegularExpression(
        pattern: #"(?i)\b(?:draft|send|write|compose|open)\s+(?:an?\s+)?(email|mail|message|note|event|link)\b.*?\b(?:in|using|with|via)\s+([A-Za-z][A-Za-z0-9 .+-]{1,30})(?:[.!?]|$)"#
    )

    private static func extractExplicitRequestOverride(from request: String) -> DomainPreference? {
        let trimmed = request.trimmingCharacters(in: .whitespacesAndNewlines)
        let ns = trimmed as NSString
        let range = NSRange(location: 0, length: ns.length)
        guard let match = explicitInAppRegex.firstMatch(in: trimmed, range: range),
              match.numberOfRanges >= 3 else { return nil }
        let domain = RuleConflictDetector.canonicalDomain(ns.substring(with: match.range(at: 1)))
        let app = ns.substring(with: match.range(at: 2)).trimmingCharacters(in: .whitespacesAndNewlines)
        guard !domain.isEmpty, !app.isEmpty else { return nil }
        return DomainPreference(domain: domain, value: app)
    }
}

enum RuleDirective: Equatable {
    case save(Rule)
    case saveSpeechMarker(SpeechMarkerRule)
    case repositionMarker(target: String?, placement: MarkerPlacement)
    case pause(String)
    case resume(String)
    case replace(target: String, newTask: String)
    case delete(String)
    case stopMarkers(scope: RuleScope?)
    case clearSessionRules
    case memory(TaskMemoryCommand)
    case list

    static func parse(_ input: String) -> RuleDirective? {
        let raw = input.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !raw.isEmpty else { return nil }
        let stripped = raw.replacingOccurrences(of: #"(?i)^please\s+"#, with: "", options: .regularExpression)
        let normalized = RuleTrigger.normalized(stripped)

        // 1. Memory commands
        if let memoryCmd = TaskMemoryCommand.parse(stripped) {
            return .memory(memoryCmd)
        }

        // 2. Clear session rules
        if ["clear session rules", "forget session rules", "forget all session rules",
            "remove session rules"].contains(normalized) {
            return .clearSessionRules
        }

        // 3. Stop speech markers
        if let _ = normalized.wholeMatch(of: #/stop (?:marking |the )?(?:speech markers?|filler words?|false starts?)(?: and (?:filler words?|false starts?))?/#) {
            return .stopMarkers(scope: nil)
        }

        // 4. Reposition live speech marker
        if let match = stripped.wholeMatch(of: #/(?i)(?:move|put|place|reposition) (?:the )?(?:speech )?(?:mark|marker|label)(?:s)? (?:above|on top of|over) (?:the )?(.+?)[.!?]*$/#) {
            let dest = String(match.1).trimmingCharacters(in: .whitespacesAndNewlines)
            if !dest.isEmpty {
                let placement: MarkerPlacement = dest.lowercased().contains("tile")
                    ? .aboveTile(dest)
                    : .aboveSpeaker(dest)
                return .repositionMarker(target: nil, placement: placement)
            }
        }

        // 5. Conditional speech marker creation
        if let markerRule = parseSpeechMarkerRule(stripped) {
            return .saveSpeechMarker(markerRule)
        }

        // 6. Pause / disable rule
        if let match = normalized.wholeMatch(of: #/(?:pause|disable|mute|suspend) (?:the |my )?(?:rule (.+)|(.+) rule|(.+) preference|(.+))/#),
           let target = match.1 ?? match.2 ?? match.3 ?? match.4 {
            let name = String(target).trimmingCharacters(in: .whitespacesAndNewlines)
            if !name.isEmpty, ["rule", "preference", "marker", "markers"].contains(where: { normalized.contains($0) }) ||
                ["snap", "clap"].contains(name) {
                return .pause(name)
            }
        }

        // 7. Resume / enable rule
        if let match = normalized.wholeMatch(of: #/(?:resume|enable|unmute|reactivate) (?:the |my )?(?:rule (.+)|(.+) rule|(.+) preference|(.+))/#),
           let target = match.1 ?? match.2 ?? match.3 ?? match.4 {
            let name = String(target).trimmingCharacters(in: .whitespacesAndNewlines)
            if !name.isEmpty, ["rule", "preference", "marker", "markers"].contains(where: { normalized.contains($0) }) ||
                ["snap", "clap"].contains(name) {
                return .resume(name)
            }
        }

        // 8. Replace / update rule
        if let match = stripped.wholeMatch(of: #/(?i)(?:change|replace|update) (?:the |my )?(.+?) (?:rule|preference) (?:to|with) (.+?)[.!?]*$/#) {
            let target = RuleTrigger.normalized(String(match.1))
            let newTask = String(match.2).trimmingCharacters(in: .whitespacesAndNewlines)
            if !target.isEmpty, !newTask.isEmpty {
                return .replace(target: target, newTask: newTask)
            }
        }

        // 9. Session-scoped rule prefix ("For this session, ..." / "Just for now, ...")
        let sessionRegex = #/(?i)^(?:for this session|just for now|temporarily|this session only)(?:\s*[:,]\s*|\s+)(.+)/#
        if let match = stripped.wholeMatch(of: sessionRegex) {
            let inner = String(match.1).trimmingCharacters(in: .whitespacesAndNewlines)
            if let marker = parseSpeechMarkerRule(inner, defaultScope: .session) {
                return .saveSpeechMarker(marker)
            }
            if let cmd = RuleCommand(inner), case .save(let trigger, let task) = cmd {
                return .save(Rule(trigger: trigger, task: task, scope: .session))
            }
            if !inner.isEmpty, !inner.hasSuffix("?") {
                return .save(Rule(trigger: .instruction, task: inner, scope: .session))
            }
        }

        // 10. Fall back to existing RuleCommand
        if let cmd = RuleCommand(stripped) {
            switch cmd {
            case .save(let trigger, let task):
                return .save(Rule(trigger: trigger, task: task, scope: .durable))
            case .forget(let name):
                return .delete(name)
            case .list:
                return .list
            }
        }

        return nil
    }

    private static func parseSpeechMarkerRule(_ text: String, defaultScope: RuleScope = .session) -> SpeechMarkerRule? {
        let lower = text.lowercased()
        let isConditional = lower.contains("every time") || lower.contains("whenever") ||
            lower.contains("when i say") || lower.contains("each time")
        let mentionsMark = lower.contains("mark it") || lower.contains("mark them") ||
            lower.contains("put a mark") || lower.contains("show a marker") || lower.contains("speech marker")
        guard isConditional && mentionsMark else { return nil }

        let hasFalseStart = lower.contains("false start")
        let hasFiller = lower.contains("filler")
        let condition: SpeechMarkerCondition
        if hasFalseStart && hasFiller {
            condition = .fillerOrFalseStart
        } else if hasFalseStart {
            condition = .falseStarts
        } else if hasFiller {
            condition = .fillerWords
        } else if let kwMatch = text.firstMatch(of: #/(?i)say\s+[“"]([^”"]+)[”"]/#) {
            condition = .keywords([String(kwMatch.1)])
        } else {
            return nil
        }

        var placement: MarkerPlacement = .topOverlay
        if let placeMatch = text.firstMatch(of: #/(?i)(?:on top of|above|over)\s+(?:the\s+)?([^?.!]+)/#) {
            let target = String(placeMatch.1).trimmingCharacters(in: .whitespacesAndNewlines)
            if !target.isEmpty {
                placement = target.lowercased().contains("tile")
                    ? .aboveTile(target)
                    : .aboveSpeaker(target)
            }
        }

        let targetSpeaker: String? = lower.contains("that i say") || lower.contains("when i say") || lower.contains("my head")
            ? "me"
            : nil

        let scope: RuleScope = (lower.contains("always") || lower.contains("from now on") || lower.contains("remember"))
            ? .durable
            : defaultScope

        return SpeechMarkerRule(
            label: "Speech markers",
            condition: condition,
            targetSpeaker: targetSpeaker,
            placement: placement,
            scope: scope,
            enabled: true
        )
    }
}

enum RuleDirectiveResult: Equatable {
    case saved(Rule)
    case savedSpeechMarker(SpeechMarkerRule)
    case repositionedMarker(MarkerPlacement)
    case paused([Rule])
    case resumed([Rule])
    case replaced(Rule)
    case deleted([Rule])
    case stoppedMarkers
    case clearedSessionRules(Int)
    case memoryUpdated(String)
    case openRules
    case notFound(String)
}

/// Complete callable store for rules, preferences, conflict resolution, speech markers, and session memory.
/// Lead can wire this directly into Session while preserving existing `Rule.load` / `Rule.storageKey`.
@MainActor
final class RuleStore: ObservableObject {
    @Published private(set) var rules: [Rule]
    @Published private(set) var conflicts: [RuleConflict] = []

    let defaults: UserDefaults
    let markers: SpeechMarkerEngine
    let memory: TaskMemoryStore

    private var nextRevision: Int
    private var activeTriggerGuard = Set<UUID>()

    init(
        defaults: UserDefaults = .standard,
        markers: SpeechMarkerEngine? = nil,
        memory: TaskMemoryStore? = nil
    ) {
        self.defaults = defaults
        let resolvedMarkers = markers ?? SpeechMarkerEngine()
        let resolvedMemory = memory ?? TaskMemoryStore()
        self.markers = resolvedMarkers
        self.memory = resolvedMemory
        let loaded = Rule.load(defaults)
        self.rules = loaded
        self.nextRevision = (loaded.map(\.revision).max() ?? 0) + 1
        for rule in loaded {
            if let markerRule = SpeechMarkerRule(from: rule) {
                resolvedMarkers.addRule(markerRule)
            }
        }
        recomputeConflicts()
    }

    var durableRules: [Rule] { rules.filter { $0.scope.isPersistent } }
    var sessionRules: [Rule] { rules.filter { !$0.scope.isPersistent } }

    @discardableResult
    func save(_ rule: Rule) -> Rule {
        var incoming = rule
        incoming.task = incoming.task.trimmingCharacters(in: .whitespacesAndNewlines)
        incoming.revision = nextRevision
        nextRevision += 1

        var updated = rules
        let duplicate = updated.firstIndex {
            $0.id != incoming.id &&
            $0.scope == incoming.scope &&
            $0.trigger.matches(incoming.trigger) &&
            (incoming.trigger != .instruction || RuleTrigger.normalized($0.task) == RuleTrigger.normalized(incoming.task))
        }

        if let index = updated.firstIndex(where: { $0.id == incoming.id }) {
            updated[index] = incoming
            if let duplicate, duplicate != index { updated.remove(at: duplicate) }
        } else if let duplicate {
            updated[duplicate].task = incoming.task
            updated[duplicate].enabled = incoming.enabled
            updated[duplicate].revision = incoming.revision
            updated[duplicate].speechCondition = incoming.speechCondition
            updated[duplicate].markerPlacement = incoming.markerPlacement
            incoming = updated[duplicate]
        } else {
            updated.append(incoming)
        }

        if let markerRule = SpeechMarkerRule(from: incoming) {
            markers.addRule(markerRule)
        }
        commit(updated)
        return incoming
    }

    func setEnabled(_ enabled: Bool, for id: UUID) {
        guard let index = rules.firstIndex(where: { $0.id == id }) else { return }
        var updated = rules
        updated[index].enabled = enabled
        updated[index].revision = nextRevision
        nextRevision += 1
        markers.setEnabled(enabled, for: id)
        commit(updated)
    }

    func pause(id: UUID) { setEnabled(false, for: id) }
    func resume(id: UUID) { setEnabled(true, for: id) }

    func remove(id: UUID) {
        markers.remove(id: id)
        commit(rules.filter { $0.id != id })
    }

    @discardableResult
    func clearSessionRules() -> Int {
        let removedCount = sessionRules.count
        markers.stopAll(scope: .session)
        commit(durableRules)
        return removedCount
    }

    func matchingRules(forQuery query: String) -> [Rule] {
        let needle = RuleTrigger.normalized(query)
        guard !needle.isEmpty else { return [] }
        return rules.filter { rule in
            switch rule.trigger {
            case .phrase(let text), .application(let text):
                return RuleTrigger.normalized(text) == needle || RuleTrigger.normalized(rule.task).contains(needle)
            case .sound(let cue):
                return cue.name == needle || RuleTrigger.normalized(rule.task).contains(needle)
            case .instruction:
                let taskNorm = RuleTrigger.normalized(rule.task)
                if taskNorm == needle || taskNorm.contains(needle) { return true }
                if let pref = RuleConflictDetector.extractDomainPreference(from: rule.task),
                   pref.domain == RuleConflictDetector.canonicalDomain(needle) {
                    return true
                }
                return false
            }
        }
    }

    /// Returns all enabled rules matching `event` (supports simultaneous triggers) while preventing reentrant loops.
    func matchingTriggers(for event: RuleTrigger, activeApp: String? = nil) -> [Rule] {
        rules.filter { rule in
            rule.enabled &&
            !activeTriggerGuard.contains(rule.id) &&
            rule.scope.applies(activeApp: activeApp) &&
            rule.trigger.matches(event)
        }
    }

    /// Executes a callback for every simultaneously matching rule while guarding against reentrant self-triggering.
    @discardableResult
    func fireSimultaneousTriggers(
        for event: RuleTrigger,
        activeApp: String? = nil,
        handler: (Rule) -> Void
    ) -> [Rule] {
        let matched = matchingTriggers(for: event, activeApp: activeApp)
        for rule in matched {
            activeTriggerGuard.insert(rule.id)
        }
        defer {
            for rule in matched {
                activeTriggerGuard.remove(rule.id)
            }
        }
        for rule in matched {
            handler(rule)
        }
        return matched
    }

    func preferredApp(for domain: String, activeApp: String? = nil, request: String? = nil) -> String? {
        RuleResolver.resolve(rules: rules, activeApp: activeApp, request: request)
            .preferredValue(for: domain)
    }

    func modelRequest(_ request: String, activeApp: String? = nil, taskID: String? = nil) -> String {
        let context = taskID.map { memory.items(for: $0) } ?? memory.items
        return Rule.modelRequest(request, rules: rules, activeApp: activeApp, taskContext: context)
    }

    @discardableResult
    func apply(_ directive: RuleDirective) -> RuleDirectiveResult {
        switch directive {
        case .save(let rule):
            return .saved(save(rule))
        case .saveSpeechMarker(let markerRule):
            let savedMarker = markers.addRule(markerRule)
            _ = save(savedMarker.toRule())
            return .savedSpeechMarker(savedMarker)
        case .repositionMarker(let target, let placement):
            let id = target.flatMap { name in
                markers.rules.first { RuleTrigger.normalized($0.label).contains(RuleTrigger.normalized(name)) }?.id
            }
            if markers.reposition(ruleID: id, placement: placement) {
                if let targetID = id ?? markers.rules.last?.id,
                   let idx = rules.firstIndex(where: { $0.id == targetID }) {
                    var updated = rules
                    updated[idx].markerPlacement = placement
                    commit(updated)
                }
                return .repositionedMarker(placement)
            }
            return .notFound("speech marker")
        case .pause(let query):
            let targets = matchingRules(forQuery: query)
            guard !targets.isEmpty else { return .notFound(query) }
            for rule in targets { pause(id: rule.id) }
            return .paused(targets)
        case .resume(let query):
            let targets = matchingRules(forQuery: query)
            guard !targets.isEmpty else { return .notFound(query) }
            for rule in targets { resume(id: rule.id) }
            return .resumed(targets)
        case .replace(let query, let newTask):
            let targets = matchingRules(forQuery: query)
            guard let first = targets.first else { return .notFound(query) }
            var replacement = first
            replacement.task = newTask
            return .replaced(save(replacement))
        case .delete(let query):
            let targets = matchingRules(forQuery: query)
            guard !targets.isEmpty else { return .notFound(query) }
            for rule in targets { remove(id: rule.id) }
            return .deleted(targets)
        case .stopMarkers(let scope):
            markers.stopAll(scope: scope)
            let updated = rules.filter { rule in
                guard rule.isSpeechMarker else { return true }
                if let scope { return rule.scope != scope }
                return false
            }
            commit(updated)
            return .stoppedMarkers
        case .clearSessionRules:
            return .clearedSessionRules(clearSessionRules())
        case .memory(let cmd):
            return .memoryUpdated(memory.apply(cmd))
        case .list:
            return .openRules
        }
    }

    private func commit(_ updated: [Rule]) {
        rules = updated
        _ = try? Rule.save(updated, to: defaults)
        recomputeConflicts()
    }

    private func recomputeConflicts() {
        conflicts = RuleConflictDetector.detect(in: rules)
    }
}
