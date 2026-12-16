import Foundation

// MARK: - Connection loss and stalled feedback

enum ConnectionPlacement: Equatable, Sendable {
    case none
    case secondaryRowBelowTask
    case replacesPrimaryField
}

enum ConnectionState: Equatable, Sendable {
    case connected
    case slow(since: TimeInterval, elapsed: TimeInterval, taskLabel: String)
    case reconnecting(attempt: Int, since: TimeInterval, elapsed: TimeInterval)
    case offline(reason: String, since: TimeInterval)
}

struct ConnectionFeedback: Equatable, Sendable {
    let state: ConnectionState
    let placement: ConnectionPlacement
    let primaryLabel: String
    let secondaryAlert: String?
    let stopControlVisible: Bool
    let stalled: Bool
    let requiresHostStateInspection: Bool
}

struct LocalStopOutcome: Equatable, Sendable {
    let stoppedLocally: Bool
    let wasOffline: Bool
    let remoteCancellationUnverified: Bool
    let fieldLabel: String
}

@MainActor
final class ConnectionMonitor {
    let slowThreshold: TimeInterval
    let stallTimeout: TimeInterval

    private(set) var state: ConnectionState = .connected
    private(set) var activeTaskLabel = ""
    private var requestStartedAt: TimeInterval?
    private var lastActivityAt: TimeInterval?
    private var hadInterruptionSinceStart = false

    init(slowThreshold: TimeInterval = 4.0, stallTimeout: TimeInterval = 20.0) {
        self.slowThreshold = max(0.1, slowThreshold)
        self.stallTimeout = max(self.slowThreshold, stallTimeout)
    }

    @discardableResult
    func beginRequest(taskLabel: String, at now: TimeInterval) -> ConnectionFeedback {
        activeTaskLabel = taskLabel
        requestStartedAt = now
        lastActivityAt = now
        hadInterruptionSinceStart = false
        state = .connected
        return feedback(stalled: false, requiresHostInspection: false)
    }

    @discardableResult
    func tick(at now: TimeInterval) -> ConnectionFeedback {
        switch state {
        case .connected:
            guard let last = lastActivityAt else {
                return feedback(stalled: false, requiresHostInspection: false)
            }
            let elapsed = max(0, now - last)
            if elapsed >= slowThreshold {
                hadInterruptionSinceStart = true
                state = .slow(since: last + slowThreshold, elapsed: elapsed, taskLabel: activeTaskLabel)
                return feedback(stalled: elapsed >= stallTimeout, requiresHostInspection: true)
            }
            return feedback(stalled: false, requiresHostInspection: false)

        case .slow(let since, _, let taskLabel):
            let base = lastActivityAt ?? since
            let elapsed = max(0, now - base)
            state = .slow(since: since, elapsed: elapsed, taskLabel: taskLabel)
            return feedback(stalled: elapsed >= stallTimeout, requiresHostInspection: true)

        case .reconnecting(let attempt, let since, _):
            let elapsed = max(0, now - since)
            state = .reconnecting(attempt: attempt, since: since, elapsed: elapsed)
            return feedback(stalled: elapsed >= stallTimeout, requiresHostInspection: true)

        case .offline:
            return feedback(stalled: true, requiresHostInspection: true)
        }
    }

    @discardableResult
    func reportConnectionDrop(at now: TimeInterval, attempt: Int = 1) -> ConnectionFeedback {
        hadInterruptionSinceStart = true
        let since: TimeInterval
        if case .reconnecting(_, let existingSince, _) = state {
            since = existingSince
        } else {
            since = now
        }
        state = .reconnecting(attempt: max(1, attempt), since: since, elapsed: max(0, now - since))
        return feedback(stalled: false, requiresHostInspection: true)
    }

    @discardableResult
    func reportOffline(reason: String, at now: TimeInterval) -> ConnectionFeedback {
        hadInterruptionSinceStart = true
        state = .offline(reason: reason, since: now)
        return feedback(stalled: true, requiresHostInspection: true)
    }

    @discardableResult
    func reportActivity(at now: TimeInterval) -> ConnectionFeedback {
        let needsInspection = hadInterruptionSinceStart || state != .connected
        lastActivityAt = now
        state = .connected
        return feedback(stalled: false, requiresHostInspection: needsInspection)
    }

    func localStop(at now: TimeInterval) -> LocalStopOutcome {
        let offline: Bool
        switch state {
        case .offline, .reconnecting:
            offline = true
        case .connected, .slow:
            offline = false
        }
        activeTaskLabel = ""
        requestStartedAt = nil
        lastActivityAt = now
        hadInterruptionSinceStart = false
        if !offline { state = .connected }
        return LocalStopOutcome(
            stoppedLocally: true,
            wasOffline: offline,
            remoteCancellationUnverified: offline,
            fieldLabel: "Control computer"
        )
    }

    private func feedback(stalled: Bool, requiresHostInspection: Bool) -> ConnectionFeedback {
        switch state {
        case .connected:
            return ConnectionFeedback(
                state: state,
                placement: .none,
                primaryLabel: activeTaskLabel,
                secondaryAlert: nil,
                stopControlVisible: !activeTaskLabel.isEmpty,
                stalled: stalled,
                requiresHostStateInspection: requiresHostInspection
            )
        case .slow(_, _, let taskLabel):
            return ConnectionFeedback(
                state: state,
                placement: .secondaryRowBelowTask,
                primaryLabel: taskLabel,
                secondaryAlert: "Slow connection",
                stopControlVisible: true,
                stalled: stalled,
                requiresHostStateInspection: requiresHostInspection
            )
        case .reconnecting:
            return ConnectionFeedback(
                state: state,
                placement: .replacesPrimaryField,
                primaryLabel: "Reconnecting…",
                secondaryAlert: nil,
                stopControlVisible: true,
                stalled: stalled,
                requiresHostStateInspection: requiresHostInspection
            )
        case .offline(let reason, _):
            return ConnectionFeedback(
                state: state,
                placement: .replacesPrimaryField,
                primaryLabel: reason.isEmpty ? "Offline" : "Offline · \(reason)",
                secondaryAlert: nil,
                stopControlVisible: true,
                stalled: stalled,
                requiresHostStateInspection: requiresHostInspection
            )
        }
    }
}

// MARK: - Host state inspection and duplicate-edit suppression

struct HostStateSnapshot: Equatable, Sendable {
    let appBundle: String?
    let windowTitle: String
    let contentDigest: String
    let capturedAt: TimeInterval
}

struct HostEditFingerprint: Equatable, Hashable, Sendable {
    let taskID: UUID
    let appBundle: String?
    let actionSummary: String
    let beforeDigest: String
    let afterDigest: String?
}

enum RetryHostDecision: Equatable, Sendable {
    case safeToExecute
    case skipAlreadyApplied(reason: String)
    case inspectBeforeActing(reason: String)
}

@MainActor
final class DuplicateActionGuard {
    private var committed: [HostEditFingerprint] = []

    func recordCommitted(_ fingerprint: HostEditFingerprint) {
        committed.append(fingerprint)
        if committed.count > 128 {
            committed.removeFirst(committed.count - 128)
        }
    }

    func clear(for taskID: UUID) {
        committed.removeAll { $0.taskID == taskID }
    }

    func clearAll() {
        committed.removeAll()
    }

    func evaluateRetry(
        candidate: HostEditFingerprint,
        currentHost: HostStateSnapshot
    ) -> RetryHostDecision {
        if let prior = committed.last(where: {
            $0.appBundle == candidate.appBundle &&
            $0.actionSummary == candidate.actionSummary
        }) {
            if let after = prior.afterDigest, after == currentHost.contentDigest {
                return .skipAlreadyApplied(
                    reason: "Host already reflects “\(candidate.actionSummary)”; skipping duplicate edit."
                )
            }
            if prior.beforeDigest == candidate.beforeDigest && currentHost.contentDigest != candidate.beforeDigest {
                return .skipAlreadyApplied(
                    reason: "Host changed after “\(candidate.actionSummary)” was sent; skipping duplicate edit."
                )
            }
        }

        if currentHost.appBundle != candidate.appBundle {
            return .inspectBeforeActing(
                reason: "Active host app changed before retry; inspect foreground app first."
            )
        }

        if currentHost.contentDigest != candidate.beforeDigest {
            return .inspectBeforeActing(
                reason: "Host state changed since last observation; inspect partial edits before retrying."
            )
        }

        return .safeToExecute
    }
}

// MARK: - Reconnection and context repair

struct ContextCheckReply: Equatable, Sendable {
    let text: String
    let isUncertain: Bool
    let preservedTaskList: [String]
    let preservedOverlays: [String]
    let needsRestatement: Bool
}

struct StopVerification: Equatable, Sendable {
    let fieldCleared: Bool
    let hostOperationActive: Bool
    let fullyStopped: Bool
    let summary: String
}

@MainActor
final class ContextRepairTracker {
    enum ContinuityState: Equatable, Sendable {
        case intact
        case uncertain(reason: String, preservedTaskList: [String], preservedOverlays: [String])
        case repaired(suppliedContext: String, restoredTasks: [String], duplicateCheckRequired: Bool)
    }

    nonisolated static let uncertaintyPrefix = "I missed the context—I’m not sure"

    private(set) var state: ContinuityState = .intact
    private(set) var activeTaskSummaries: [String] = []
    private(set) var lastRecordedUncertainty: String?

    func recordActiveTasks(_ tasks: [String]) {
        activeTaskSummaries = tasks
    }

    func markContextLost(
        reason: String,
        visibleTaskList: [String],
        visibleOverlays: [String] = []
    ) {
        let tasks = visibleTaskList.isEmpty ? activeTaskSummaries : visibleTaskList
        state = .uncertain(
            reason: reason,
            preservedTaskList: tasks,
            preservedOverlays: visibleOverlays
        )
    }

    func answerContextCheck() -> ContextCheckReply {
        switch state {
        case .intact:
            let summary = activeTaskSummaries.isEmpty
                ? "No prior tasks are active."
                : "Active context: \(activeTaskSummaries.joined(separator: ", "))."
            return ContextCheckReply(
                text: summary,
                isUncertain: false,
                preservedTaskList: activeTaskSummaries,
                preservedOverlays: [],
                needsRestatement: false
            )

        case .uncertain(_, let preservedTasks, let preservedOverlays):
            let text = "\(Self.uncertaintyPrefix) what we were just talking about."
            lastRecordedUncertainty = text
            return ContextCheckReply(
                text: text,
                isUncertain: true,
                preservedTaskList: preservedTasks,
                preservedOverlays: preservedOverlays,
                needsRestatement: true
            )

        case .repaired(let supplied, let restoredTasks, _):
            return ContextCheckReply(
                text: "Context updated: \(supplied)",
                isUncertain: false,
                preservedTaskList: restoredTasks,
                preservedOverlays: [],
                needsRestatement: false
            )
        }
    }

    @discardableResult
    func applyRestatement(
        _ restatement: String,
        tasks: [String] = []
    ) -> ContinuityState {
        let trimmed = restatement.trimmingCharacters(in: .whitespacesAndNewlines)
        var merged: [String]
        if case .uncertain(_, let preserved, _) = state {
            merged = preserved
        } else {
            merged = activeTaskSummaries
        }
        for task in tasks where !merged.contains(task) {
            merged.append(task)
        }
        activeTaskSummaries = merged
        state = .repaired(
            suppliedContext: trimmed,
            restoredTasks: merged,
            duplicateCheckRequired: true
        )
        return state
    }

    func acknowledgeDuplicateCheckComplete() {
        if case .repaired(let supplied, let restored, _) = state {
            state = .repaired(
                suppliedContext: supplied,
                restoredTasks: restored,
                duplicateCheckRequired: false
            )
        }
    }

    func verifyStopSeparately(fieldCleared: Bool, hostOperationActive: Bool) -> StopVerification {
        let fullyStopped = fieldCleared && !hostOperationActive
        let summary: String
        if fullyStopped {
            summary = "Controller field cleared and host operation is no longer active."
        } else if fieldCleared && hostOperationActive {
            summary = "Controller field cleared, but host operation is still running."
        } else if !fieldCleared && !hostOperationActive {
            summary = "Host operation ended, but controller field is still active."
        } else {
            summary = "Both controller field and host operation remain active."
        }
        return StopVerification(
            fieldCleared: fieldCleared,
            hostOperationActive: hostOperationActive,
            fullyStopped: fullyStopped,
            summary: summary
        )
    }
}

// MARK: - Distinguishing aborted, blocked and timed-out outcomes

enum OutcomeSource: String, Equatable, Sendable {
    case user
    case controller
    case host
    case system
    case network
}

enum OperationOutcome: Equatable, Sendable {
    case succeeded(verifiedHostState: String)
    case aborted(source: OutcomeSource, reason: String, committedHostChanges: Bool)
    case blocked(source: OutcomeSource, reason: String, dismissible: Bool)
    case timedOut(source: OutcomeSource, elapsed: TimeInterval, remaining: TimeInterval?, hostClockExpired: Bool)
    case targetChanged(expected: String, observed: String)
    case failed(source: OutcomeSource, reason: String, retryable: Bool)

    var categoryLabel: String {
        switch self {
        case .succeeded: return "Succeeded"
        case .aborted: return "Aborted"
        case .blocked: return "Blocked"
        case .timedOut: return "Timed out"
        case .targetChanged: return "Target changed"
        case .failed: return "Failed"
        }
    }
}

struct FeedbackNotice: Identifiable, Equatable, Sendable {
    enum Layer: String, Equatable, Sendable {
        case hostAbort
        case autoReviewBlock
        case hostDialog
        case safetyCheck
        case connectionBanner
        case timeout
    }

    let id: UUID
    let layer: Layer
    let message: String
    let dismissible: Bool
    var dismissed: Bool
    let verifiesHostStateOnDismiss: Bool

    init(
        id: UUID = UUID(),
        layer: Layer,
        message: String,
        dismissible: Bool = true,
        dismissed: Bool = false
    ) {
        self.id = id
        self.layer = layer
        self.message = message
        self.dismissible = dismissible
        self.dismissed = dismissed
        self.verifiesHostStateOnDismiss = false
    }
}

struct DismissResult: Equatable, Sendable {
    let noticeDismissed: Bool
    let hostStateVerified: Bool
}

struct LayeredFeedbackState: Equatable, Sendable {
    private(set) var notices: [FeedbackNotice] = []

    var activeNotices: [FeedbackNotice] {
        notices.filter { !$0.dismissed }
    }

    mutating func add(_ notice: FeedbackNotice) {
        notices.append(notice)
    }

    @discardableResult
    mutating func dismiss(id: UUID) -> DismissResult {
        guard let index = notices.firstIndex(where: { $0.id == id && $0.dismissible }) else {
            return DismissResult(noticeDismissed: false, hostStateVerified: false)
        }
        notices[index].dismissed = true
        return DismissResult(
            noticeDismissed: true,
            hostStateVerified: notices[index].verifiesHostStateOnDismiss
        )
    }

    mutating func clearAll() {
        notices.removeAll()
    }
}

struct OutcomeReport: Equatable, Sendable {
    let hostAbort: String?
    let blockMessage: String?
    let hostStateDetail: String?
    let timeRemaining: String?
    let finalResult: String

    var lines: [String] {
        var result: [String] = []
        if let hostAbort { result.append("Host abort: \(hostAbort)") }
        if let blockMessage { result.append("Block message: \(blockMessage)") }
        if let hostStateDetail { result.append("Host state: \(hostStateDetail)") }
        if let timeRemaining { result.append("Time remaining: \(timeRemaining)") }
        result.append("Final result: \(finalResult)")
        return result
    }

    var formatted: String {
        lines.joined(separator: "\n")
    }
}

// MARK: - Explicit Recovery Policy

struct RecoveryPolicy: Equatable, Sendable {
    struct ClassificationContext: Equatable, Sendable {
        let elapsed: TimeInterval
        let remaining: TimeInterval?
        let committedHostChanges: Bool
        let expectedTarget: String?
        let observedTarget: String?

        init(
            elapsed: TimeInterval = 0,
            remaining: TimeInterval? = nil,
            committedHostChanges: Bool = false,
            expectedTarget: String? = nil,
            observedTarget: String? = nil
        ) {
            self.elapsed = elapsed
            self.remaining = remaining
            self.committedHostChanges = committedHostChanges
            self.expectedTarget = expectedTarget
            self.observedTarget = observedTarget
        }
    }

    enum Decision: Equatable, Sendable {
        case stop(outcome: OperationOutcome, userMessage: String, preserveOverlays: Bool)
        case retry(delay: TimeInterval, attempt: Int, inspectHostFirst: Bool)
        case replanOnFreshSnapshot(reason: String, attempt: Int)
        case surfaceNotice(notice: FeedbackNotice, outcome: OperationOutcome)
        case requestContextRepair(prompt: String)
    }

    let maxRetries: Int
    let baseBackoff: TimeInterval
    let maxBackoff: TimeInterval
    let requestTimeout: TimeInterval
    let slowConnectionThreshold: TimeInterval

    init(
        maxRetries: Int = 2,
        baseBackoff: TimeInterval = 0.5,
        maxBackoff: TimeInterval = 4.0,
        requestTimeout: TimeInterval = 30.0,
        slowConnectionThreshold: TimeInterval = 4.0
    ) {
        self.maxRetries = max(0, maxRetries)
        self.baseBackoff = max(0.05, baseBackoff)
        self.maxBackoff = max(self.baseBackoff, maxBackoff)
        self.requestTimeout = max(1.0, requestTimeout)
        self.slowConnectionThreshold = max(0.5, slowConnectionThreshold)
    }

    func backoffDelay(forAttempt attempt: Int) -> TimeInterval {
        let exponent = max(0, attempt - 1)
        let raw = baseBackoff * pow(2.0, Double(exponent))
        return min(maxBackoff, raw)
    }

    func classify(
        _ error: Error,
        context: ClassificationContext = ClassificationContext()
    ) -> OperationOutcome {
        if let stale = error as? StaleResultError {
            return .aborted(
                source: stale.reason == .timedOut ? .controller : .user,
                reason: stale.localizedDescription,
                committedHostChanges: context.committedHostChanges
            )
        }

        if error is CancellationError {
            return .aborted(
                source: .user,
                reason: "Operation cancelled.",
                committedHostChanges: context.committedHostChanges
            )
        }

        if let urlError = error as? URLError {
            switch urlError.code {
            case .cancelled:
                return .aborted(
                    source: .user,
                    reason: "Request cancelled.",
                    committedHostChanges: context.committedHostChanges
                )
            case .timedOut:
                return .timedOut(
                    source: .network,
                    elapsed: context.elapsed,
                    remaining: context.remaining,
                    hostClockExpired: false
                )
            case .notConnectedToInternet, .networkConnectionLost, .cannotConnectToHost, .cannotFindHost, .dnsLookupFailed:
                return .failed(
                    source: .network,
                    reason: urlError.localizedDescription,
                    retryable: true
                )
            default:
                return .failed(
                    source: .network,
                    reason: urlError.localizedDescription,
                    retryable: false
                )
            }
        }

        let message = error.localizedDescription
        let lowered = message.lowercased()

        if lowered.contains("accessibility")
            || lowered.contains("screen recording")
            || lowered.contains("microphone")
            || lowered.contains("permissions")
            || lowered.contains("permission denied") {
            return .blocked(source: .system, reason: message, dismissible: true)
        }

        if lowered.contains("auto-review")
            || lowered.contains("action blocked")
            || lowered.contains("blocked by")
            || lowered.contains("safety check")
            || lowered.contains("http 401")
            || lowered.contains("http 403") {
            return .blocked(source: .controller, reason: message, dismissible: true)
        }

        if lowered.contains("aborted") {
            let source: OutcomeSource = lowered.contains("white aborted") || lowered.contains("black aborted") || lowered.contains("host aborted")
                ? .host
                : .user
            return .aborted(
                source: source,
                reason: message,
                committedHostChanges: context.committedHostChanges
            )
        }

        if lowered.contains("timed out") || lowered.contains("timeout") || lowered.contains("lost on time") || lowered.contains("clock expired") {
            let hostClock = lowered.contains("lost on time") || lowered.contains("clock expired") || lowered.contains("host clock")
            return .timedOut(
                source: hostClock ? .host : .controller,
                elapsed: context.elapsed,
                remaining: context.remaining,
                hostClockExpired: hostClock
            )
        }

        if lowered.contains("target window changed")
            || lowered.contains("active app or display changed")
            || lowered.contains("display changed")
            || lowered.contains("bring the intended window forward") {
            return .targetChanged(
                expected: context.expectedTarget ?? "Expected target",
                observed: context.observedTarget ?? message
            )
        }

        if lowered.contains("http 429")
            || lowered.contains("http 500")
            || lowered.contains("http 502")
            || lowered.contains("http 503")
            || lowered.contains("http 504")
            || lowered.contains("no http response") {
            return .failed(source: .network, reason: message, retryable: true)
        }

        return .failed(source: .controller, reason: message, retryable: false)
    }

    func decide(
        for outcome: OperationOutcome,
        attempt: Int,
        cancelled: Bool = false,
        contextLost: Bool = false
    ) -> Decision {
        if cancelled {
            let aborted = OperationOutcome.aborted(
                source: .user,
                reason: "Stopped by user.",
                committedHostChanges: false
            )
            return .stop(outcome: aborted, userMessage: "Stopped.", preserveOverlays: true)
        }

        if contextLost {
            return .requestContextRepair(
                prompt: "\(ContextRepairTracker.uncertaintyPrefix) what we were just talking about."
            )
        }

        switch outcome {
        case .succeeded(let verified):
            return .stop(outcome: outcome, userMessage: verified, preserveOverlays: true)

        case .aborted(let source, let reason, _):
            if source == .host {
                let notice = FeedbackNotice(layer: .hostAbort, message: reason, dismissible: true)
                return .surfaceNotice(notice: notice, outcome: outcome)
            }
            return .stop(outcome: outcome, userMessage: reason, preserveOverlays: true)

        case .blocked(_, let reason, let dismissible):
            let notice = FeedbackNotice(layer: .autoReviewBlock, message: reason, dismissible: dismissible)
            return .surfaceNotice(notice: notice, outcome: outcome)

        case .timedOut(let source, _, _, let hostClockExpired):
            if hostClockExpired || source == .host {
                let notice = FeedbackNotice(
                    layer: .timeout,
                    message: "Host clock expired independently of controller state.",
                    dismissible: true
                )
                return .surfaceNotice(notice: notice, outcome: outcome)
            }
            let nextAttempt = attempt + 1
            if nextAttempt <= maxRetries {
                return .retry(
                    delay: backoffDelay(forAttempt: nextAttempt),
                    attempt: nextAttempt,
                    inspectHostFirst: true
                )
            }
            return .stop(
                outcome: outcome,
                userMessage: "Request timed out after \(attempt) retries. Inspect host state before retrying.",
                preserveOverlays: true
            )

        case .targetChanged(let expected, let observed):
            let nextAttempt = attempt + 1
            if nextAttempt <= maxRetries {
                return .replanOnFreshSnapshot(
                    reason: "Target changed from \(expected) to \(observed); re-reading screen.",
                    attempt: nextAttempt
                )
            }
            return .stop(
                outcome: outcome,
                userMessage: "Target window changed repeatedly (\(observed)). Paused.",
                preserveOverlays: true
            )

        case .failed(_, let reason, let retryable):
            let nextAttempt = attempt + 1
            if retryable && nextAttempt <= maxRetries {
                return .retry(
                    delay: backoffDelay(forAttempt: nextAttempt),
                    attempt: nextAttempt,
                    inspectHostFirst: true
                )
            }
            return .stop(outcome: outcome, userMessage: reason, preserveOverlays: true)
        }
    }
}
