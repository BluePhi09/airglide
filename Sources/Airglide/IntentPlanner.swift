import Foundation

// MARK: - Capabilities & Tool Selection

struct PlannerCapabilities: Equatable, Sendable {
    enum ToolSurface: String, CaseIterable, Codable, Equatable, Hashable, Sendable {
        case directApp
        case namedControl
        case macTools
        case movieEdit
        case vision
        case browserSearch
        case draftComposer
        case canvasPaint
        case chartEdit
    }

    var hasModel: Bool
    var usesScreen: Bool
    var allowActions: Bool
    var screenPermissionGranted: Bool
    var accessibilityGranted: Bool
    var availableTools: Set<ToolSurface>

    init(
        hasModel: Bool = true,
        usesScreen: Bool = true,
        allowActions: Bool = true,
        screenPermissionGranted: Bool = true,
        accessibilityGranted: Bool = true,
        availableTools: Set<ToolSurface> = Set(ToolSurface.allCases)
    ) {
        self.hasModel = hasModel
        self.usesScreen = usesScreen
        self.allowActions = allowActions
        self.screenPermissionGranted = screenPermissionGranted
        self.accessibilityGranted = accessibilityGranted
        self.availableTools = availableTools
    }

    static func from(
        settings: Settings,
        screenPermissionGranted: Bool,
        accessibilityGranted: Bool,
        extraTools: Set<ToolSurface> = []
    ) -> PlannerCapabilities {
        let local = settings.provider == .tools || settings.provider == .demo
        var tools: Set<ToolSurface> = [.directApp]
        if local || (settings.usesScreen && settings.allowActions && accessibilityGranted) {
            tools.insert(.namedControl)
            tools.insert(.macTools)
            tools.insert(.chartEdit)
        }
        if local {
            tools.insert(.movieEdit)
        }
        if settings.provider != .demo && settings.usesScreen && screenPermissionGranted {
            tools.insert(.vision)
            tools.insert(.browserSearch)
            tools.insert(.draftComposer)
            tools.insert(.canvasPaint)
        }
        tools.formUnion(extraTools)
        return PlannerCapabilities(
            hasModel: settings.provider != .demo,
            usesScreen: settings.usesScreen,
            allowActions: settings.allowActions,
            screenPermissionGranted: screenPermissionGranted,
            accessibilityGranted: accessibilityGranted,
            availableTools: tools
        )
    }

    var canExecuteDesktopActions: Bool {
        allowActions && accessibilityGranted
    }

    var canObserveScreen: Bool {
        usesScreen && screenPermissionGranted
    }
}

// MARK: - Candidates, Sources & Selection Trail

enum CandidateKind: String, Codable, Equatable, Sendable {
    case contact
    case source
    case control
    case window
    case document
    case other

    var pluralLabel: String {
        switch self {
        case .contact: return "contacts"
        case .source: return "sources"
        case .control: return "controls"
        case .window: return "windows"
        case .document: return "documents"
        case .other: return "options"
        }
    }
}

struct CandidateOption: Codable, Equatable, Identifiable, Sendable {
    let id: String
    let label: String
    let detail: String?
    let kind: CandidateKind

    init(id: String, label: String, detail: String? = nil, kind: CandidateKind = .other) {
        self.id = id
        self.label = label
        self.detail = detail
        self.kind = kind
    }

    var resolvedValue: String {
        if let detail, !detail.isEmpty { return "\(label) <\(detail)>" }
        return label
    }
}

enum SelectionEvent: Equatable, Sendable {
    case populated(CandidateOption)
    case removed(CandidateOption)
    case clarified(question: String, candidateIDs: [String])
    case selected(CandidateOption)
    case rejected(CandidateOption)
    case stoppedWithDraft(recipient: String)
}

struct ClarificationRequest: Equatable, Sendable {
    let kind: CandidateKind
    let query: String
    let question: String
    let candidates: [CandidateOption]
    let preliminary: CandidateOption?
    let removedPreliminary: Bool
}

struct SourceCandidate: Equatable, Identifiable, Sendable {
    let id: String
    let title: String
    let url: String
    let sections: [String]

    init(id: String, title: String, url: String = "", sections: [String]) {
        self.id = id
        self.title = title
        self.url = url
        self.sections = sections
    }
}

struct SourceExtraction: Equatable, Sendable {
    let title: String
    let url: String
    let relevantParagraph: String
    let distinctions: [String]
}

// MARK: - Planning Context & Incremental State

enum ExecutionMode: String, Codable, Equatable, Sendable {
    case guidance
    case execution
}

enum ReferentKind: String, Codable, Equatable, Hashable, Sendable {
    case recipient
    case targetApp
    case targetObject
    case property
    case stoppingCriterion
    case sourceQuery
    case lastAnswer
    case draftState
}

struct PendingWait: Equatable, Sendable {
    let app: String
    let reason: String
    let resumeGoal: String?
    var ready: Bool

    init(app: String, reason: String, resumeGoal: String? = nil, ready: Bool = false) {
        self.app = app
        self.reason = reason
        self.resumeGoal = resumeGoal
        self.ready = ready
    }
}

struct PlanStage: Equatable, Identifiable, Sendable {
    enum Status: String, Equatable, Sendable {
        case pending
        case active
        case interrupted
        case completed
    }

    let id: String
    let title: String
    var status: Status
    var interruptionReason: String?

    init(id: String, title: String, status: Status = .pending, interruptionReason: String? = nil) {
        self.id = id
        self.title = title
        self.status = status
        self.interruptionReason = interruptionReason
    }
}

struct IncrementalPlan: Equatable, Sendable {
    let goal: String
    let surface: PlannerCapabilities.ToolSurface
    var stages: [PlanStage]

    var currentStage: PlanStage? {
        stages.first { $0.status == .active || $0.status == .interrupted }
            ?? stages.first { $0.status == .pending }
    }

    var completedCount: Int {
        stages.filter { $0.status == .completed }.count
    }

    var isComplete: Bool {
        !stages.isEmpty && stages.allSatisfy { $0.status == .completed }
    }

    mutating func beginNextStage() -> PlanStage? {
        if let activeIndex = stages.firstIndex(where: { $0.status == .active }) {
            return stages[activeIndex]
        }
        guard let nextIndex = stages.firstIndex(where: { $0.status == .pending }) else { return nil }
        stages[nextIndex].status = .active
        return stages[nextIndex]
    }

    mutating func completeCurrentStage() -> PlanStage? {
        guard let index = stages.firstIndex(where: { $0.status == .active }) else { return nil }
        stages[index].status = .completed
        stages[index].interruptionReason = nil
        return beginNextStage()
    }

    mutating func interruptCurrentStage(reason: String) {
        guard let index = stages.firstIndex(where: { $0.status == .active }) else { return }
        stages[index].status = .interrupted
        stages[index].interruptionReason = reason
    }

    mutating func resumeInterruptedStage() -> PlanStage? {
        guard let index = stages.firstIndex(where: { $0.status == .interrupted }) else { return currentStage }
        stages[index].status = .active
        stages[index].interruptionReason = nil
        return stages[index]
    }
}

struct PlanContext: Equatable, Sendable {
    var activeGoal: String?
    var mode: ExecutionMode = .execution
    var constraints: [String: String] = [:]
    var referents: [ReferentKind: String] = [:]
    var pendingClarification: ClarificationRequest?
    var lastCandidates: [CandidateOption] = []
    var lastSelectedCandidate: CandidateOption?
    var rejectedCandidateIDs: Set<String> = []
    var rejectedLabels: Set<String> = []
    var selectionTrail: [SelectionEvent] = []
    var waitingOn: PendingWait?
    var incrementalPlan: IncrementalPlan?
    var readOnlySourceLookup: Bool = false
    var draftOnly: Bool = false
    var turnCount: Int = 0

    func forked() -> PlanContext {
        var copy = self
        copy.pendingClarification = nil
        return copy
    }
}

// MARK: - Typed Decisions for Session

struct Plan: Equatable, Sendable {
    enum ModeShift: String, Equatable, Sendable {
        case none
        case guidanceToExecution
        case executionToGuidance
    }

    let prompt: String
    let parallel: Bool
    let mode: ExecutionMode
    let modeShift: ModeShift
    let clearGuidanceOverlay: Bool
    let tool: PlannerCapabilities.ToolSurface
    let constraints: [String: String]
    let referents: [ReferentKind: String]
    let draftOnly: Bool
    let readOnlyLookup: Bool
    let incrementalPlan: IncrementalPlan?
    let sourceExtraction: SourceExtraction?
}

struct PlanRevision: Equatable, Sendable {
    enum Kind: String, Equatable, Sendable {
        case constraintChange
        case wrongTargetCorrection
        case relativeFollowUp
        case criterionNarrowing
    }

    let kind: Kind
    let prompt: String
    let preservedConstraints: [String: String]
    let updatedConstraints: [String: String]
    let removedConstraints: [String]
    let selectedCandidate: CandidateOption?
    let rejectedCandidate: CandidateOption?
    let resolvedReferent: String?
    let plan: Plan
}

struct MishearingRecovery: Equatable, Sendable {
    let acknowledgement: String
    let originalReply: String
    let query: String
    let tool: PlannerCapabilities.ToolSurface
    let allowWorkspaceEdits: Bool
    let sourceExtraction: SourceExtraction?
}

struct WaitRedirect: Equatable, Sendable {
    let waitingOn: PendingWait
    let alternateGoal: String
    let tool: PlannerCapabilities.ToolSurface
    let incrementalPlan: IncrementalPlan?
    let backgroundRemainsIndependent: Bool
}

struct FallbackHint: Equatable, Sendable {
    let mode: ExecutionMode
    let suggestion: String
}

enum PlanDecision: Equatable, Sendable {
    case execute(Plan)
    case guide(Plan)
    case clarify(ClarificationRequest)
    case revise(PlanRevision)
    case recoverMishearing(MishearingRecovery)
    case redirectAroundWait(WaitRedirect)
    case holdForReview(reason: String, draftSummary: String, plan: Plan)
    case denyAccess(requirement: String, fallback: FallbackHint?)
    case deferCancellation(rawInput: String)
}

// MARK: - IntentPlanner

struct IntentPlanner {
    static let cancellationCommands: Set<String> = [
        "stop", "cancel", "abort", "disconnect", "never mind", "nevermind", "stop listening", "quit"
    ]

    static func plan(
        _ input: String,
        context: inout PlanContext,
        capabilities: PlannerCapabilities,
        candidates: [CandidateOption] = [],
        workspaceSummary: String = "",
        availableSources: [SourceCandidate] = [],
        lastReply: String? = nil
    ) -> PlanDecision {
        let trimmed = input.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else {
            return .clarify(ClarificationRequest(
                kind: .other,
                query: "",
                question: "What would you like me to do?",
                candidates: [],
                preliminary: nil,
                removedPreliminary: false
            ))
        }

        // Leave cancellation strictly to Interruption handling.
        let bareNormalized = normalizedPhrase(trimmed)
        if cancellationCommands.contains(bareNormalized) {
            return .deferCancellation(rawInput: trimmed)
        }

        let assignment = Assignment(trimmed)
        let prompt = assignment.prompt
        let normalized = normalizedPhrase(prompt)
        if cancellationCommands.contains(normalized) {
            return .deferCancellation(rawInput: trimmed)
        }

        if let lastReply, !lastReply.isEmpty {
            context.referents[.lastAnswer] = lastReply
        }
        context.turnCount += 1

        // 1. Resolve an active clarification if one is pending.
        if let pending = context.pendingClarification {
            if let resolved = resolveClarification(
                prompt: prompt,
                normalized: normalized,
                pending: pending,
                parallel: assignment.parallel,
                context: &context,
                capabilities: capabilities
            ) {
                return resolved
            }
        }

        // 2. Handle post-selection wrong-target correction ("no, the other one", "wrong chart").
        if isWrongTargetCorrection(normalized) {
            return handleWrongTargetCorrection(
                prompt: prompt,
                normalized: normalized,
                parallel: assignment.parallel,
                context: &context,
                capabilities: capabilities,
                extraCandidates: candidates
            )
        }

        // 3. Detect mishearing recovery & source consultation.
        if let recovery = evaluateMishearingOrSourceLookup(
            prompt: prompt,
            normalized: normalized,
            parallel: assignment.parallel,
            context: &context,
            capabilities: capabilities,
            workspaceSummary: workspaceSummary,
            availableSources: availableSources
        ) {
            return recovery
        }

        // 4. Redirect around a pending wait / update and plan incremental painting.
        if let redirect = evaluateWaitRedirect(
            prompt: prompt,
            normalized: normalized,
            context: &context,
            capabilities: capabilities
        ) {
            return redirect
        }

        // 5. Handle draft / recipient requests with ambiguity detection.
        if let draftDecision = evaluateRecipientDraft(
            prompt: prompt,
            normalized: normalized,
            parallel: assignment.parallel,
            context: &context,
            capabilities: capabilities,
            candidates: candidates
        ) {
            return draftDecision
        }

        // 6. Narrowing a stopping criterion ("No, pause it when he's on stage").
        if let narrowing = evaluateCriterionNarrowing(
            prompt: prompt,
            normalized: normalized,
            parallel: assignment.parallel,
            context: &context,
            capabilities: capabilities
        ) {
            return narrowing
        }

        // 7. Relative follow-up reusing retained referents ("Go ten more").
        if let relative = evaluateRelativeFollowUp(
            prompt: prompt,
            normalized: normalized,
            parallel: assignment.parallel,
            context: &context,
            capabilities: capabilities
        ) {
            return relative
        }

        // 8. Partial constraint revision ("Keep the bar chart, but put the legend on the right").
        if let revision = evaluateConstraintRevision(
            prompt: prompt,
            normalized: normalized,
            parallel: assignment.parallel,
            context: &context,
            capabilities: capabilities
        ) {
            return revision
        }

        // 9. Guidance vs execution requests.
        if isGuidanceRequest(normalized) {
            return buildGuidanceDecision(
                prompt: prompt,
                normalized: normalized,
                parallel: assignment.parallel,
                context: &context,
                capabilities: capabilities
            )
        }

        // 10. General execution with mode-shift detection, constraint extraction & tool selection.
        return buildExecutionDecision(
            prompt: prompt,
            normalized: normalized,
            parallel: assignment.parallel,
            context: &context,
            capabilities: capabilities,
            candidates: candidates
        )
    }

    // MARK: - Wait Readiness

    static func markWaitReady(_ context: inout PlanContext) -> PendingWait? {
        guard var wait = context.waitingOn else { return nil }
        wait.ready = true
        context.waitingOn = wait
        return wait
    }

    // MARK: - Mishearing & Source Extraction Helpers

    static func isLikelyMishearing(query: String, reply: String) -> Bool {
        let q = normalizedPhrase(query)
        let r = normalizedPhrase(reply)
        guard !q.isEmpty, !r.isEmpty else { return false }

        let drawingTerms = ["shade", "fill", "undo", "undid", "brush", "canvas", "sample", "sampled", "color", "stroke", "paint"]
        let lookupTerms = ["availability", "available", "eu", "europe", "region", "access", "launch", "plan", "seat", "pro", "business", "price", "eligible", "eligibility"]

        let queryIsLookup = lookupTerms.contains { containsWord(q, $0) }
        let replyMentionsDrawing = drawingTerms.contains { containsWord(r, $0) }
        let replyMentionsLookup = lookupTerms.contains { containsWord(r, $0) }

        if queryIsLookup && replyMentionsDrawing && !replyMentionsLookup {
            return true
        }

        let queryTokens = contentTokens(q)
        let replyTokens = contentTokens(r)
        guard !queryTokens.isEmpty else { return false }
        let overlap = queryTokens.intersection(replyTokens)
        return overlap.isEmpty && replyMentionsDrawing
    }

    static func extractSourceAnswer(query: String, from source: SourceCandidate) -> SourceExtraction? {
        let tokens = contentTokens(normalizedPhrase(query))
        guard !source.sections.isEmpty else { return nil }

        let scored: [(section: String, score: Int)] = source.sections.map { section in
            let sectionTokens = contentTokens(normalizedPhrase(section))
            let overlap = tokens.intersection(sectionTokens).count
            let bonus = (section.localizedCaseInsensitiveContains("availability") ? 2 : 0)
                + (section.localizedCaseInsensitiveContains("EU") || section.localizedCaseInsensitiveContains("Europe") ? 2 : 0)
            return (section, overlap + bonus)
        }

        guard let best = scored.max(by: { $0.score < $1.score }), best.score > 0 else {
            return nil
        }

        let distinctions = extractDistinctions(from: best.section)
        return SourceExtraction(
            title: source.title,
            url: source.url,
            relevantParagraph: best.section,
            distinctions: distinctions
        )
    }

    // MARK: - Prompt Directive for Weak Models

    static func promptDirective(for context: PlanContext, decision: PlanDecision) -> String {
        var lines: [String] = []
        lines.append("Mode: \(context.mode == .guidance ? "GUIDE ONLY (point/highlight only, never click or type)" : "EXECUTE")")
        if let goal = context.activeGoal {
            lines.append("Active goal: \(goal)")
        }
        if !context.constraints.isEmpty {
            let pairs = context.constraints.keys.sorted().map { "\($0)=\(context.constraints[$0]!)" }
            lines.append("Constraints (preserve unless changed): \(pairs.joined(separator: ", "))")
        }
        if !context.referents.isEmpty {
            let refs = context.referents.keys
                .sorted { $0.rawValue < $1.rawValue }
                .compactMap { key -> String? in
                    guard key != .lastAnswer, let value = context.referents[key] else { return nil }
                    return "\(key.rawValue)=\(value)"
                }
            if !refs.isEmpty {
                lines.append("Referents: \(refs.joined(separator: ", "))")
            }
        }
        if !context.rejectedLabels.isEmpty {
            lines.append("Rejected targets (do not select): \(context.rejectedLabels.sorted().joined(separator: ", "))")
        }
        if context.draftOnly {
            lines.append("Safety: Stop with a draft. Do not send or submit.")
        }
        if context.readOnlySourceLookup {
            lines.append("Safety: Source lookup only. Do not edit any active canvas or document.")
        }
        if case .redirectAroundWait(let redirect) = decision {
            lines.append("Background wait: \(redirect.waitingOn.app) (\(redirect.waitingOn.reason)). Focus on \(redirect.alternateGoal).")
        }
        return lines.joined(separator: "\n")
    }

    // MARK: - Internal Planning Stages

    private static func resolveClarification(
        prompt: String,
        normalized: String,
        pending: ClarificationRequest,
        parallel: Bool,
        context: inout PlanContext,
        capabilities: PlannerCapabilities
    ) -> PlanDecision? {
        let candidates = pending.candidates
        guard !candidates.isEmpty else { return nil }

        // Rejection / "the other one" while clarifying
        if isWrongTargetCorrection(normalized) || normalized.contains("other one") || normalized.hasPrefix("the other") {
            let excluded = pending.preliminary ?? context.lastSelectedCandidate
            if let excluded {
                context.rejectedCandidateIDs.insert(excluded.id)
                context.rejectedLabels.insert(excluded.label.lowercased())
                context.selectionTrail.append(.rejected(excluded))
            }
            let remaining = candidates.filter { !context.rejectedCandidateIDs.contains($0.id) }
            if remaining.count == 1, let chosen = remaining.first {
                return finalizeClarificationSelection(chosen, pending: pending, prompt: prompt, parallel: parallel, context: &context, capabilities: capabilities)
            }
            if !remaining.isEmpty {
                let narrowed = ClarificationRequest(
                    kind: pending.kind,
                    query: pending.query,
                    question: "Which \(pending.query)? \(remaining.count) \(pending.kind.pluralLabel) remain.",
                    candidates: remaining,
                    preliminary: nil,
                    removedPreliminary: pending.removedPreliminary
                )
                context.pendingClarification = narrowed
                return .clarify(narrowed)
            }
        }

        // Ordinal selection ("the first one", "second", "2", "last one")
        if let ordinalIndex = parseOrdinalIndex(normalized, count: candidates.count) {
            let chosen = candidates[ordinalIndex]
            return finalizeClarificationSelection(chosen, pending: pending, prompt: prompt, parallel: parallel, context: &context, capabilities: capabilities)
        }

        // Direct label or detail match ("Hanly", "ahanly@example.com")
        let directMatches = candidates.filter { option in
            let label = option.label.lowercased()
            let detail = option.detail?.lowercased() ?? ""
            return (!normalized.isEmpty && (label.contains(normalized) || detail.contains(normalized)))
                || contentTokens(normalized).contains { token in
                    token.count >= 3 && (label.contains(token) || detail.contains(token))
                }
        }
        if directMatches.count == 1, let chosen = directMatches.first {
            return finalizeClarificationSelection(chosen, pending: pending, prompt: prompt, parallel: parallel, context: &context, capabilities: capabilities)
        }

        return nil
    }

    private static func finalizeClarificationSelection(
        _ chosen: CandidateOption,
        pending: ClarificationRequest,
        prompt: String,
        parallel: Bool,
        context: inout PlanContext,
        capabilities: PlannerCapabilities
    ) -> PlanDecision {
        context.pendingClarification = nil
        context.lastCandidates = pending.candidates
        context.lastSelectedCandidate = chosen
        context.selectionTrail.append(.selected(chosen))

        switch pending.kind {
        case .contact:
            context.referents[.recipient] = chosen.resolvedValue
            context.draftOnly = true
            context.referents[.draftState] = "draft awaiting content"
            context.selectionTrail.append(.stoppedWithDraft(recipient: chosen.resolvedValue))
            let tool = selectTool(preferred: [.draftComposer, .vision], capabilities: capabilities)
            let plan = Plan(
                prompt: context.activeGoal ?? prompt,
                parallel: parallel,
                mode: .execution,
                modeShift: .none,
                clearGuidanceOverlay: false,
                tool: tool,
                constraints: context.constraints,
                referents: context.referents,
                draftOnly: true,
                readOnlyLookup: false,
                incrementalPlan: nil,
                sourceExtraction: nil
            )
            return .holdForReview(
                reason: "Selected \(chosen.label). What should the message say? Stopping with a draft.",
                draftSummary: "To: \(chosen.resolvedValue) (unsent draft)",
                plan: plan
            )

        case .source:
            context.referents[.sourceQuery] = chosen.label
            context.readOnlySourceLookup = true
            let tool = selectTool(preferred: [.browserSearch, .vision], capabilities: capabilities)
            let plan = Plan(
                prompt: context.activeGoal ?? prompt,
                parallel: parallel,
                mode: .execution,
                modeShift: .none,
                clearGuidanceOverlay: false,
                tool: tool,
                constraints: context.constraints,
                referents: context.referents,
                draftOnly: false,
                readOnlyLookup: true,
                incrementalPlan: nil,
                sourceExtraction: nil
            )
            return .execute(plan)

        default:
            context.referents[.targetObject] = chosen.label
            let tool = selectTool(preferred: [.namedControl, .vision], capabilities: capabilities)
            let plan = Plan(
                prompt: context.activeGoal ?? prompt,
                parallel: parallel,
                mode: context.mode,
                modeShift: .none,
                clearGuidanceOverlay: false,
                tool: tool,
                constraints: context.constraints,
                referents: context.referents,
                draftOnly: context.draftOnly,
                readOnlyLookup: context.readOnlySourceLookup,
                incrementalPlan: context.incrementalPlan,
                sourceExtraction: nil
            )
            return .revise(PlanRevision(
                kind: .wrongTargetCorrection,
                prompt: prompt,
                preservedConstraints: context.constraints,
                updatedConstraints: [:],
                removedConstraints: [],
                selectedCandidate: chosen,
                rejectedCandidate: pending.preliminary,
                resolvedReferent: chosen.resolvedValue,
                plan: plan
            ))
        }
    }

    private static func handleWrongTargetCorrection(
        prompt: String,
        normalized: String,
        parallel: Bool,
        context: inout PlanContext,
        capabilities: PlannerCapabilities,
        extraCandidates: [CandidateOption]
    ) -> PlanDecision {
        let pool = extraCandidates.isEmpty ? context.lastCandidates : extraCandidates
        let rejected = context.lastSelectedCandidate
        if let rejected {
            context.rejectedCandidateIDs.insert(rejected.id)
            context.rejectedLabels.insert(rejected.label.lowercased())
            context.selectionTrail.append(.rejected(rejected))
        } else if let currentObj = context.referents[.targetObject] {
            context.rejectedLabels.insert(currentObj.lowercased())
        }

        let remaining = pool.filter { !context.rejectedCandidateIDs.contains($0.id) }
        if remaining.count == 1, let replacement = remaining.first {
            context.lastCandidates = pool
            context.lastSelectedCandidate = replacement
            context.selectionTrail.append(.selected(replacement))
            if replacement.kind == .contact {
                context.referents[.recipient] = replacement.resolvedValue
            } else {
                context.referents[.targetObject] = replacement.label
            }
            let tool = selectTool(preferred: [.namedControl, .draftComposer, .vision], capabilities: capabilities)
            let plan = Plan(
                prompt: context.activeGoal ?? prompt,
                parallel: parallel,
                mode: context.mode,
                modeShift: .none,
                clearGuidanceOverlay: false,
                tool: tool,
                constraints: context.constraints,
                referents: context.referents,
                draftOnly: context.draftOnly,
                readOnlyLookup: context.readOnlySourceLookup,
                incrementalPlan: context.incrementalPlan,
                sourceExtraction: nil
            )
            return .revise(PlanRevision(
                kind: .wrongTargetCorrection,
                prompt: prompt,
                preservedConstraints: context.constraints,
                updatedConstraints: [:],
                removedConstraints: [],
                selectedCandidate: replacement,
                rejectedCandidate: rejected,
                resolvedReferent: replacement.resolvedValue,
                plan: plan
            ))
        }

        let query = context.referents[.targetObject] ?? "target"
        let clarification = ClarificationRequest(
            kind: remaining.first?.kind ?? .other,
            query: query,
            question: remaining.isEmpty
                ? "Which \(query) did you want instead?"
                : "Which \(query)? \(remaining.count) \(remaining.first!.kind.pluralLabel) remain.",
            candidates: remaining,
            preliminary: rejected,
            removedPreliminary: rejected != nil
        )
        context.pendingClarification = clarification
        context.selectionTrail.append(.clarified(question: clarification.question, candidateIDs: remaining.map(\.id)))
        return .clarify(clarification)
    }

    private static func evaluateMishearingOrSourceLookup(
        prompt: String,
        normalized: String,
        parallel: Bool,
        context: inout PlanContext,
        capabilities: PlannerCapabilities,
        workspaceSummary: String,
        availableSources: [SourceCandidate]
    ) -> PlanDecision? {
        let explicitMishearing = normalized.contains("misheard")
            || normalized.hasPrefix("no i asked")
            || normalized.hasPrefix("no, i asked")
            || normalized.hasPrefix("that s not what i asked")
            || normalized.hasPrefix("thats not what i asked")
            || normalized.hasPrefix("i meant check")

        let isSourceQuery = normalized.hasPrefix("check ")
            || normalized.contains("availability")
            || normalized.contains("look up")
            || normalized.contains("verify ")
            || explicitMishearing

        guard isSourceQuery else { return nil }

        let cleanedQuery = cleanSourceQuery(prompt)
        let previousReply = context.referents[.lastAnswer] ?? ""
        let detectedMishearing = explicitMishearing || isLikelyMishearing(query: cleanedQuery, reply: previousReply)

        // Check ambiguous source lookup when multiple sources match and none uniquely wins.
        if availableSources.count > 1 {
            let matchingSources = availableSources.compactMap { source -> (SourceCandidate, SourceExtraction)? in
                guard let extraction = extractSourceAnswer(query: cleanedQuery, from: source) else { return nil }
                return (source, extraction)
            }
            if matchingSources.count > 1 {
                let options = matchingSources.map {
                    CandidateOption(id: $0.0.id, label: $0.0.title, detail: $0.0.url, kind: .source)
                }
                let clarification = ClarificationRequest(
                    kind: .source,
                    query: cleanedQuery,
                    question: "Multiple sources match “\(cleanedQuery)”. Which source should I consult?",
                    candidates: options,
                    preliminary: nil,
                    removedPreliminary: false
                )
                context.activeGoal = cleanedQuery
                context.referents[.sourceQuery] = cleanedQuery
                context.readOnlySourceLookup = true
                context.pendingClarification = clarification
                context.lastCandidates = options
                context.selectionTrail.append(.clarified(question: clarification.question, candidateIDs: options.map(\.id)))
                return .clarify(clarification)
            }
        }

        let extraction = availableSources.compactMap { extractSourceAnswer(query: cleanedQuery, from: $0) }.first

        guard capabilities.availableTools.contains(.browserSearch) || capabilities.hasModel else {
            return .denyAccess(
                requirement: "Enable a model or browser search access to consult sources.",
                fallback: FallbackHint(mode: .guidance, suggestion: "Open the official launch article manually to check \(cleanedQuery).")
            )
        }

        context.activeGoal = cleanedQuery
        context.referents[.sourceQuery] = cleanedQuery
        context.readOnlySourceLookup = true
        context.draftOnly = false
        let tool = selectTool(preferred: [.browserSearch, .vision], capabilities: capabilities)

        if detectedMishearing {
            return .recoverMishearing(MishearingRecovery(
                acknowledgement: "I misheard — checking \(cleanedQuery).",
                originalReply: previousReply,
                query: cleanedQuery,
                tool: tool,
                allowWorkspaceEdits: false,
                sourceExtraction: extraction
            ))
        }

        if !availableSources.isEmpty || workspaceSummary.localizedCaseInsensitiveContains("paint") || workspaceSummary.localizedCaseInsensitiveContains("draw") {
            let plan = Plan(
                prompt: cleanedQuery,
                parallel: parallel,
                mode: .execution,
                modeShift: .none,
                clearGuidanceOverlay: false,
                tool: tool,
                constraints: context.constraints,
                referents: context.referents,
                draftOnly: false,
                readOnlyLookup: true,
                incrementalPlan: nil,
                sourceExtraction: extraction
            )
            return .execute(plan)
        }

        return nil
    }

    private static func evaluateWaitRedirect(
        prompt: String,
        normalized: String,
        context: inout PlanContext,
        capabilities: PlannerCapabilities
    ) -> PlanDecision? {
        let isPaintRequest = normalized.contains("paint ")
            || normalized.contains("draw ")
            || normalized.contains("starry night")
            || normalized.contains("night sky")
        let mentionsWait = normalized.contains("while ") && (normalized.contains("updat") || normalized.contains("download") || normalized.contains("wait"))
        let hasActiveWait = context.waitingOn != nil

        guard hasActiveWait || (mentionsWait && isPaintRequest) || isPaintRequest else { return nil }
        guard hasActiveWait || mentionsWait || normalized.contains("in the browser") || normalized.contains("starry night") else { return nil }

        if !capabilities.canObserveScreen && !capabilities.availableTools.contains(.canvasPaint) {
            return .denyAccess(
                requirement: "Allow Screen Recording and enable a canvas or vision tool to paint.",
                fallback: FallbackHint(mode: .guidance, suggestion: "Open a browser paint canvas manually while waiting.")
            )
        }
        if !capabilities.canExecuteDesktopActions && !capabilities.availableTools.contains(.canvasPaint) {
            return .denyAccess(
                requirement: "Enable Accessibility and allow actions to paint on the canvas.",
                fallback: FallbackHint(mode: .guidance, suggestion: "Guide-only mode cannot draw strokes.")
            )
        }

        let wait = context.waitingOn ?? PendingWait(app: "Background app", reason: "update pending", resumeGoal: context.activeGoal)
        context.waitingOn = wait
        let tool = selectTool(preferred: [.canvasPaint, .vision], capabilities: capabilities)

        var incremental: IncrementalPlan?
        if isPaintRequest {
            let stages = [
                PlanStage(id: "fill", title: "Fill dark background field", status: .active),
                PlanStage(id: "palette", title: "Select palette colors"),
                PlanStage(id: "swirl", title: "Paint primary swirling strokes"),
                PlanStage(id: "stars", title: "Add stars and highlights"),
                PlanStage(id: "buildings", title: "Add foreground buildings")
            ]
            incremental = IncrementalPlan(goal: prompt, surface: tool, stages: stages)
            context.incrementalPlan = incremental
        }

        context.activeGoal = prompt
        context.mode = .execution
        context.readOnlySourceLookup = false
        context.referents[.targetApp] = normalized.contains("browser") ? "Browser" : (context.referents[.targetApp] ?? "Browser")
        context.referents[.targetObject] = isPaintRequest ? "canvas" : context.referents[.targetObject]

        return .redirectAroundWait(WaitRedirect(
            waitingOn: wait,
            alternateGoal: prompt,
            tool: tool,
            incrementalPlan: incremental,
            backgroundRemainsIndependent: true
        ))
    }

    private static func evaluateRecipientDraft(
        prompt: String,
        normalized: String,
        parallel: Bool,
        context: inout PlanContext,
        capabilities: PlannerCapabilities,
        candidates: [CandidateOption]
    ) -> PlanDecision? {
        guard let query = extractRecipientQuery(from: prompt) else { return nil }

        let contactCandidates = candidates.filter { $0.kind == .contact }
        let matching = contactCandidates.filter {
            $0.label.localizedCaseInsensitiveContains(query) || ($0.detail?.localizedCaseInsensitiveContains(query) ?? false)
        }

        context.activeGoal = prompt
        context.draftOnly = true
        context.readOnlySourceLookup = false
        context.referents[.targetObject] = "email draft"

        if matching.count > 1 {
            let preliminary = matching.first
            if let preliminary {
                context.selectionTrail.append(.populated(preliminary))
                context.selectionTrail.append(.removed(preliminary))
            }
            let question = "Which \(query)? Several contacts match."
            let clarification = ClarificationRequest(
                kind: .contact,
                query: query,
                question: question,
                candidates: matching,
                preliminary: preliminary,
                removedPreliminary: preliminary != nil
            )
            context.pendingClarification = clarification
            context.lastCandidates = matching
            context.selectionTrail.append(.clarified(question: question, candidateIDs: matching.map(\.id)))
            return .clarify(clarification)
        }

        if let single = matching.first {
            context.lastCandidates = matching
            context.lastSelectedCandidate = single
            context.referents[.recipient] = single.resolvedValue
            context.selectionTrail.append(.selected(single))
            context.selectionTrail.append(.stoppedWithDraft(recipient: single.resolvedValue))
            let tool = selectTool(preferred: [.draftComposer, .vision], capabilities: capabilities)
            let plan = Plan(
                prompt: prompt,
                parallel: parallel,
                mode: .execution,
                modeShift: .none,
                clearGuidanceOverlay: false,
                tool: tool,
                constraints: context.constraints,
                referents: context.referents,
                draftOnly: true,
                readOnlyLookup: false,
                incrementalPlan: nil,
                sourceExtraction: nil
            )
            return .holdForReview(
                reason: "Draft addressed to \(single.label). Review or add content before sending.",
                draftSummary: "To: \(single.resolvedValue) (unsent draft)",
                plan: plan
            )
        }

        return nil
    }

    private static func evaluateCriterionNarrowing(
        prompt: String,
        normalized: String,
        parallel: Bool,
        context: inout PlanContext,
        capabilities: PlannerCapabilities
    ) -> PlanDecision? {
        let pattern = #"(?i)^(?:no[,.\s]+)?(?:pause|stop|find|seek)(?:\s+it)?\s+(when .+|where .+)$"#
        guard let regex = try? NSRegularExpression(pattern: pattern),
              let match = regex.firstMatch(in: prompt, range: NSRange(prompt.startIndex..., in: prompt)),
              let range = Range(match.range(at: 1), in: prompt)
        else { return nil }

        let criterion = String(prompt[range]).trimmingCharacters(in: CharacterSet(charactersIn: ".!? "))
        let preserved = context.constraints
        context.constraints["stoppingCriterion"] = criterion
        context.referents[.stoppingCriterion] = criterion
        context.activeGoal = prompt
        context.readOnlySourceLookup = false

        let tool = selectTool(preferred: [.movieEdit, .vision], capabilities: capabilities)
        let plan = Plan(
            prompt: prompt,
            parallel: parallel,
            mode: .execution,
            modeShift: .none,
            clearGuidanceOverlay: false,
            tool: tool,
            constraints: context.constraints,
            referents: context.referents,
            draftOnly: false,
            readOnlyLookup: false,
            incrementalPlan: nil,
            sourceExtraction: nil
        )
        return .revise(PlanRevision(
            kind: .criterionNarrowing,
            prompt: prompt,
            preservedConstraints: preserved.filter { $0.key != "stoppingCriterion" },
            updatedConstraints: ["stoppingCriterion": criterion],
            removedConstraints: preserved["stoppingCriterion"] != nil ? ["stoppingCriterion"] : [],
            selectedCandidate: nil,
            rejectedCandidate: nil,
            resolvedReferent: criterion,
            plan: plan
        ))
    }

    private static func evaluateRelativeFollowUp(
        prompt: String,
        normalized: String,
        parallel: Bool,
        context: inout PlanContext,
        capabilities: PlannerCapabilities
    ) -> PlanDecision? {
        let pattern = #"(?i)^(?:go\s+)?(\d+|ten|five|twenty|one|two|three|four)\s+(more|less|higher|lower|bigger|smaller)$"#
        guard let regex = try? NSRegularExpression(pattern: pattern),
              let match = regex.firstMatch(in: normalized, range: NSRange(normalized.startIndex..., in: normalized)),
              let amountRange = Range(match.range(at: 1), in: normalized),
              let dirRange = Range(match.range(at: 2), in: normalized)
        else { return nil }

        guard let property = context.referents[.property] ?? context.referents[.targetObject] else {
            let clarification = ClarificationRequest(
                kind: .other,
                query: prompt,
                question: "Which property should I adjust by \(normalized)?",
                candidates: [],
                preliminary: nil,
                removedPreliminary: false
            )
            context.pendingClarification = clarification
            return .clarify(clarification)
        }

        let amount = String(normalized[amountRange])
        let direction = String(normalized[dirRange])
        let delta = "\(direction) \(amount)"
        let preserved = context.constraints
        context.constraints["relativeDelta"] = delta
        context.activeGoal = "Adjust \(property) \(delta)"

        let tool = selectTool(preferred: [.movieEdit, .namedControl, .vision], capabilities: capabilities)
        let plan = Plan(
            prompt: context.activeGoal ?? prompt,
            parallel: parallel,
            mode: .execution,
            modeShift: .none,
            clearGuidanceOverlay: false,
            tool: tool,
            constraints: context.constraints,
            referents: context.referents,
            draftOnly: false,
            readOnlyLookup: false,
            incrementalPlan: nil,
            sourceExtraction: nil
        )
        return .revise(PlanRevision(
            kind: .relativeFollowUp,
            prompt: prompt,
            preservedConstraints: preserved,
            updatedConstraints: ["relativeDelta": delta],
            removedConstraints: [],
            selectedCandidate: nil,
            rejectedCandidate: nil,
            resolvedReferent: property,
            plan: plan
        ))
    }

    private static func evaluateConstraintRevision(
        prompt: String,
        normalized: String,
        parallel: Bool,
        context: inout PlanContext,
        capabilities: PlannerCapabilities
    ) -> PlanDecision? {
        let hasRevisionCue = normalized.hasPrefix("keep ")
            || normalized.contains(" but ")
            || normalized.hasPrefix("actually")
            || normalized.contains("instead")
        guard hasRevisionCue else { return nil }

        let extracted = extractConstraints(from: normalized)
        guard !extracted.isEmpty else { return nil }

        guard capabilities.canExecuteDesktopActions || capabilities.availableTools.contains(.chartEdit) || capabilities.availableTools.contains(.macTools) else {
            return .denyAccess(
                requirement: "Enable Accessibility and allow actions to apply the revised constraints.",
                fallback: FallbackHint(mode: .guidance, suggestion: "I can point to the legend and chart controls instead.")
            )
        }

        let previous = context.constraints
        var preserved: [String: String] = [:]
        var updated: [String: String] = [:]

        for (key, value) in previous {
            if let newValue = extracted[key], newValue != value {
                updated[key] = newValue
            } else {
                preserved[key] = value
            }
        }
        for (key, value) in extracted where previous[key] == nil {
            updated[key] = value
        }

        var merged = preserved
        for (key, value) in updated { merged[key] = value }

        let modeShift: Plan.ModeShift = context.mode == .guidance ? .guidanceToExecution : .none
        context.mode = .execution
        context.constraints = merged
        context.activeGoal = prompt
        context.readOnlySourceLookup = false

        let tool = selectTool(preferred: [.chartEdit, .macTools, .vision], capabilities: capabilities)
        let plan = Plan(
            prompt: prompt,
            parallel: parallel,
            mode: .execution,
            modeShift: modeShift,
            clearGuidanceOverlay: modeShift == .guidanceToExecution,
            tool: tool,
            constraints: merged,
            referents: context.referents,
            draftOnly: false,
            readOnlyLookup: false,
            incrementalPlan: nil,
            sourceExtraction: nil
        )
        return .revise(PlanRevision(
            kind: .constraintChange,
            prompt: prompt,
            preservedConstraints: preserved,
            updatedConstraints: updated,
            removedConstraints: [],
            selectedCandidate: nil,
            rejectedCandidate: nil,
            resolvedReferent: context.referents[.targetObject],
            plan: plan
        ))
    }

    private static func buildGuidanceDecision(
        prompt: String,
        normalized: String,
        parallel: Bool,
        context: inout PlanContext,
        capabilities: PlannerCapabilities
    ) -> PlanDecision {
        guard capabilities.canObserveScreen || capabilities.hasModel else {
            return .denyAccess(
                requirement: "Enable Screen Recording and screen context to show where controls are.",
                fallback: nil
            )
        }

        let modeShift: Plan.ModeShift = context.mode == .execution && context.activeGoal != nil ? .executionToGuidance : .none
        context.mode = .guidance
        context.activeGoal = prompt
        context.readOnlySourceLookup = false

        if normalized.contains("chart") {
            context.referents[.targetObject] = "chart"
            if normalized.contains("chart type") {
                context.referents[.property] = "chart type"
            }
        }

        let tool = selectTool(preferred: [.vision, .namedControl], capabilities: capabilities)
        let plan = Plan(
            prompt: prompt,
            parallel: parallel,
            mode: .guidance,
            modeShift: modeShift,
            clearGuidanceOverlay: false,
            tool: tool,
            constraints: context.constraints,
            referents: context.referents,
            draftOnly: false,
            readOnlyLookup: false,
            incrementalPlan: nil,
            sourceExtraction: nil
        )
        return .guide(plan)
    }

    private static func buildExecutionDecision(
        prompt: String,
        normalized: String,
        parallel: Bool,
        context: inout PlanContext,
        capabilities: PlannerCapabilities,
        candidates: [CandidateOption]
    ) -> PlanDecision {
        // Check ambiguous general candidates if supplied.
        if candidates.count > 1 {
            let clarification = ClarificationRequest(
                kind: candidates[0].kind,
                query: prompt,
                question: "Which option did you mean? Several \(candidates[0].kind.pluralLabel) match.",
                candidates: candidates,
                preliminary: nil,
                removedPreliminary: false
            )
            context.pendingClarification = clarification
            context.lastCandidates = candidates
            return .clarify(clarification)
        }

        let extracted = extractConstraints(from: normalized)
        let isChartCommand = normalized.contains("chart") || extracted["chartType"] != nil || extracted["legend"] != nil

        // Permission check for mutating desktop execution.
        if !capabilities.canExecuteDesktopActions {
            let hasLocalFallback = (isChartCommand && capabilities.availableTools.contains(.macTools))
                || capabilities.availableTools.contains(.directApp) && normalized.hasPrefix("open ")
            if !hasLocalFallback {
                return .denyAccess(
                    requirement: "Enable Accessibility and allow actions in Airglide settings to perform this edit.",
                    fallback: capabilities.canObserveScreen
                        ? FallbackHint(mode: .guidance, suggestion: "Switch to guidance mode to point at the control.")
                        : nil
                )
            }
        }

        let modeShift: Plan.ModeShift = context.mode == .guidance ? .guidanceToExecution : .none
        context.mode = .execution
        context.activeGoal = prompt
        context.readOnlySourceLookup = false
        for (key, value) in extracted {
            context.constraints[key] = value
        }
        if isChartCommand {
            context.referents[.targetObject] = "chart"
        }

        let preferred: [PlannerCapabilities.ToolSurface] = isChartCommand
            ? [.chartEdit, .macTools, .vision]
            : [.directApp, .namedControl, .macTools, .vision]
        let tool = selectTool(preferred: preferred, capabilities: capabilities)

        let plan = Plan(
            prompt: prompt,
            parallel: parallel,
            mode: .execution,
            modeShift: modeShift,
            clearGuidanceOverlay: modeShift == .guidanceToExecution,
            tool: tool,
            constraints: context.constraints,
            referents: context.referents,
            draftOnly: context.draftOnly,
            readOnlyLookup: false,
            incrementalPlan: context.incrementalPlan,
            sourceExtraction: nil
        )
        return .execute(plan)
    }

    // MARK: - Parsing Utilities

    private static func selectTool(
        preferred: [PlannerCapabilities.ToolSurface],
        capabilities: PlannerCapabilities
    ) -> PlannerCapabilities.ToolSurface {
        for candidate in preferred where capabilities.availableTools.contains(candidate) {
            return candidate
        }
        return capabilities.availableTools.first ?? .vision
    }

    private static func normalizedPhrase(_ input: String) -> String {
        input.lowercased()
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .trimmingCharacters(in: .punctuationCharacters)
    }

    private static func containsWord(_ text: String, _ word: String) -> Bool {
        text.range(of: #"\b"# + NSRegularExpression.escapedPattern(for: word) + #"\b"#, options: .regularExpression) != nil
    }

    private static func contentTokens(_ text: String) -> Set<String> {
        let stopWords: Set<String> = [
            "the", "a", "an", "in", "on", "at", "to", "for", "of", "is", "are", "was", "were",
            "it", "this", "that", "and", "or", "but", "can", "you", "me", "my", "check", "please",
            "i", "we", "too", "from", "with", "about", "what", "where", "how", "do", "does"
        ]
        let parts = text.components(separatedBy: CharacterSet.alphanumerics.inverted)
        return Set(parts.filter { $0.count >= 2 && !stopWords.contains($0) })
    }

    private static func isGuidanceRequest(_ normalized: String) -> Bool {
        let cues = [
            "show me where", "where is", "where do i", "where can i", "point to", "point at",
            "highlight where", "how do i find", "can you show me where", "could you show me where"
        ]
        return cues.contains { normalized.contains($0) }
    }

    private static func isWrongTargetCorrection(_ normalized: String) -> Bool {
        let cues = [
            "no, the other one", "no the other one", "the other one", "not that one",
            "wrong one", "wrong chart", "wrong window", "wrong contact", "wrong target",
            "no, not that", "no not that"
        ]
        return cues.contains { normalized == $0 || normalized.hasPrefix($0) || normalized.contains($0) }
    }

    private static func extractRecipientQuery(from prompt: String) -> String? {
        let pattern = #"(?i)^(?:please\s+)?(?:write|email|mail|draft|address|send)\s+(?:it|this|an email|a draft|a message)?\s*to\s+([A-Za-z][A-Za-z0-9._ -]{0,40})[.!?]*$"#
        guard let regex = try? NSRegularExpression(pattern: pattern),
              let match = regex.firstMatch(in: prompt, range: NSRange(prompt.startIndex..., in: prompt)),
              let range = Range(match.range(at: 1), in: prompt)
        else { return nil }
        let name = String(prompt[range]).trimmingCharacters(in: .whitespacesAndNewlines)
        return name.isEmpty ? nil : name
    }

    private static func cleanSourceQuery(_ prompt: String) -> String {
        let prefixes = [
            #"(?i)^no[,.\s]+i\s+asked\s+(?:about|you\s+to\s+check)\s+"#,
            #"(?i)^you\s+misheard(?:\s+me)?[,.\s—–-]*(?:check|please\s+check)?\s*"#,
            #"(?i)^i\s+meant\s+(?:check|look\s+up)\s+"#,
            #"(?i)^(?:please\s+)?(?:check|look\s+up|verify)\s+"#
        ]
        var result = prompt.trimmingCharacters(in: .whitespacesAndNewlines)
        for pattern in prefixes {
            if let range = result.range(of: pattern, options: .regularExpression) {
                result = String(result[range.upperBound...])
                break
            }
        }
        return result.trimmingCharacters(in: CharacterSet(charactersIn: ".!? "))
    }

    private static func parseOrdinalIndex(_ normalized: String, count: Int) -> Int? {
        guard count > 0 else { return nil }
        let mapping: [(String, Int)] = [
            ("first", 0), ("1st", 0), ("#1", 0), ("number 1", 0), ("option 1", 0),
            ("second", 1), ("2nd", 1), ("#2", 1), ("number 2", 1), ("option 2", 1),
            ("third", 2), ("3rd", 2), ("#3", 2), ("number 3", 2), ("option 3", 2),
            ("fourth", 3), ("4th", 3), ("#4", 3), ("number 4", 3), ("option 4", 3)
        ]
        for (token, idx) in mapping where normalized.contains(token) && idx < count {
            return idx
        }
        if normalized.contains("last") {
            return count - 1
        }
        if let number = Int(normalized), (1...count).contains(number) {
            return number - 1
        }
        return nil
    }

    private static func extractConstraints(from normalized: String) -> [String: String] {
        var result: [String: String] = [:]
        let chartTypes = ["bar", "line", "pie", "donut", "scatter", "area", "column"]
        for type in chartTypes where normalized.contains("\(type) chart") || normalized.contains("to \(type)") {
            result["chartType"] = type
            break
        }
        let legendPositions: [(String, String)] = [
            ("legend below", "below"),
            ("legend at the bottom", "below"),
            ("legend on the bottom", "below"),
            ("legend on the right", "right"),
            ("legend to the right", "right"),
            ("legend on the left", "left"),
            ("legend to the left", "left"),
            ("legend above", "above"),
            ("legend at the top", "above"),
            ("legend on top", "above"),
            ("hide the legend", "hidden"),
            ("no legend", "hidden")
        ]
        for (phrase, position) in legendPositions where normalized.contains(phrase) {
            result["legend"] = position
            break
        }
        return result
    }

    private static func extractDistinctions(from paragraph: String) -> [String] {
        let tiers = ["Business Premium", "Enterprise", "Team", "Pro", "Plus", "Free", "Edu"]
        return tiers.filter { paragraph.localizedCaseInsensitiveContains($0) }
    }
}

// MARK: - Plan & Loop Guards

struct WorkspaceSnapshot: Equatable, Sendable {
    let frontPID: pid_t
    let frontApp: String
    let frontBundle: String?
    let validControlIDs: Set<Int>
    let controlLabels: [Int: String]
    let pixels: [UInt8]

    init(
        frontPID: pid_t,
        frontApp: String,
        frontBundle: String? = nil,
        validControlIDs: Set<Int> = [],
        controlLabels: [Int: String] = [:],
        pixels: [UInt8] = []
    ) {
        self.frontPID = frontPID
        self.frontApp = frontApp
        self.frontBundle = frontBundle
        self.validControlIDs = validControlIDs
        self.controlLabels = controlLabels
        self.pixels = pixels
    }
}

enum LoopGuardVerdict: Equatable {
    case allow(Action)
    case downgradeToGuidance(Action, reason: String)
    case retry(reason: String, promptHint: String)
    case blockUnrelatedEdit(reason: String)
    case pause(reason: String)
}

struct PlanLoopGuard {
    let maxSteps: Int
    let maxRepeats: Int
    let maxRetries: Int
    var expectedFrontPID: pid_t?
    var expectedFrontBundle: String?

    private(set) var stepCount = 0
    private(set) var consecutiveRetries = 0
    private(set) var history: [Action] = []
    private(set) var attempts: [Attempt] = []

    init(
        maxSteps: Int = 10,
        maxRepeats: Int = 2,
        maxRetries: Int = 3,
        expectedFrontPID: pid_t? = nil,
        expectedFrontBundle: String? = nil
    ) {
        self.maxSteps = maxSteps
        self.maxRepeats = maxRepeats
        self.maxRetries = maxRetries
        self.expectedFrontPID = expectedFrontPID
        self.expectedFrontBundle = expectedFrontBundle
    }

    mutating func evaluate(
        _ proposed: Action,
        snapshot: WorkspaceSnapshot,
        context: PlanContext,
        capabilities: PlannerCapabilities
    ) -> LoopGuardVerdict {
        // 1. Validate baseline Action schema first.
        do {
            _ = try proposed.validated()
        } catch {
            return registerRetry(
                reason: error.localizedDescription,
                hint: "Emit one valid Action JSON with normalized coordinates or a listed control ID."
            )
        }

        // 2. Enforce total step budget.
        if stepCount >= maxSteps {
            return .pause(reason: "Paused after \(maxSteps) actions. Send a new request to continue.")
        }

        // 3. Block unrelated edits during a read-only source lookup.
        if context.readOnlySourceLookup && proposed.needsInput {
            let bundle = snapshot.frontBundle?.lowercased() ?? ""
            let app = snapshot.frontApp.lowercased()
            let isBrowser = bundle.contains("safari") || bundle.contains("chrome") || bundle.contains("firefox")
                || app.contains("safari") || app.contains("chrome") || app.contains("browser")
            if !isBrowser {
                return .blockUnrelatedEdit(
                    reason: "Blocked unrelated edit in \(snapshot.frontApp) during source lookup."
                )
            }
        }

        // 4. Prevent off-topic mishearing answers from weak models during source lookup.
        if context.readOnlySourceLookup, proposed.action == .done,
           let goal = context.activeGoal, let message = proposed.message,
           IntentPlanner.isLikelyMishearing(query: goal, reply: message) {
            return registerRetry(
                reason: "Model reply did not address “\(goal)”.",
                hint: "Acknowledge the mishearing and consult the source for “\(goal)”."
            )
        }

        // 5. Enforce guidance-only mode or missing action permissions.
        if proposed.needsInput && (context.mode == .guidance || !capabilities.canExecuteDesktopActions) {
            if let x = proposed.x, let y = proposed.y {
                let guided = Action(action: .point, x: x, y: y, message: "Guide only · \(proposed.label)")
                consecutiveRetries = 0
                return .downgradeToGuidance(
                    guided,
                    reason: context.mode == .guidance
                        ? "Guidance mode does not perform input actions."
                        : "Actions are disabled or Accessibility permission is not granted."
                )
            }
            return .pause(reason: "Cannot execute “\(proposed.label)” without action permission.")
        }

        // 6. Verify target app/window has not changed unexpectedly.
        if proposed.needsInput {
            if let expectedPID = expectedFrontPID, snapshot.frontPID != expectedPID {
                return .pause(reason: "The target window changed to \(snapshot.frontApp). Try again.")
            }
            if let expectedBundle = expectedFrontBundle, snapshot.frontBundle != expectedBundle {
                return .pause(reason: "The active app changed to \(snapshot.frontApp). Try again.")
            }
        }

        // 7. Validate control ID against current snapshot.
        if let controlID = proposed.control, !snapshot.validControlIDs.isEmpty,
           !snapshot.validControlIDs.contains(controlID) {
            return registerRetry(
                reason: "Control #\(controlID) is not in the current window.",
                hint: "Choose a control ID from the current step only."
            )
        }

        // 8. Block targeting a candidate/label the user already rejected.
        if let controlID = proposed.control, let label = snapshot.controlLabels[controlID]?.lowercased(),
           context.rejectedLabels.contains(where: { label.contains($0) }) {
            return registerRetry(
                reason: "Control “\(snapshot.controlLabels[controlID] ?? "")” was rejected by the user.",
                hint: "Select a different target than the rejected one."
            )
        }
        if let text = proposed.text?.lowercased(), !text.isEmpty,
           context.rejectedLabels.contains(where: { text.contains($0) }) {
            return registerRetry(
                reason: "Input “\(proposed.text ?? "")” matches a rejected target.",
                hint: "Use the corrected referent instead."
            )
        }

        // 9. Detect repeated unchanged attempts using baseline Attempt when pixels are available.
        if proposed.needsInput {
            let attempt = Attempt(step: proposed, pixels: snapshot.pixels, pid: snapshot.frontPID)
            if !snapshot.pixels.isEmpty {
                let priorRepeats = attempts.filter { attempt.repeats($0) }.count
                if priorRepeats >= maxRepeats {
                    return .pause(reason: "The same action left the screen unchanged \(priorRepeats) times. Paused.")
                }
            } else {
                let identicalTail = history.reversed().prefix(while: { $0 == proposed }).count
                if identicalTail >= maxRepeats {
                    return .pause(reason: "Repeated the same action \(identicalTail + 1) times without progress. Paused.")
                }
            }

            // 10. Detect A -> B -> A -> B oscillation loops.
            if history.count >= 3 {
                let n = history.count
                if history[n - 2] == proposed && history[n - 1] == history[n - 3] && history[n - 1] != proposed {
                    return .pause(reason: "Detected alternating loop between two actions. Paused.")
                }
            }

            attempts.append(attempt)
            history.append(proposed)
            stepCount += 1
        }

        consecutiveRetries = 0
        return .allow(proposed)
    }

    mutating func resetTarget(pid: pid_t?, bundle: String?) {
        expectedFrontPID = pid
        expectedFrontBundle = bundle
    }

    private mutating func registerRetry(reason: String, hint: String) -> LoopGuardVerdict {
        consecutiveRetries += 1
        if consecutiveRetries > maxRetries {
            return .pause(reason: "\(reason) Stopped after \(maxRetries) retries.")
        }
        return .retry(reason: reason, promptHint: hint)
    }
}
