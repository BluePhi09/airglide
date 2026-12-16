import CoreGraphics
import Foundation

enum WorkerStatus: String, Codable, Equatable, Sendable {
    case idle
    case queued
    case running
    case waitingForApproval
    case waitingForInput
    case paused
    case completed
    case cancelled
    case failed

    var isActive: Bool {
        switch self {
        case .queued, .running, .waitingForApproval, .waitingForInput, .paused:
            return true
        case .idle, .completed, .cancelled, .failed:
            return false
        }
    }

    var isPending: Bool {
        switch self {
        case .queued, .waitingForApproval, .waitingForInput:
            return true
        case .idle, .running, .paused, .completed, .cancelled, .failed:
            return false
        }
    }

    var displayLabel: String {
        switch self {
        case .idle: return "Idle"
        case .queued: return "Queued"
        case .running: return "Running"
        case .waitingForApproval: return "Waiting for approval"
        case .waitingForInput: return "Waiting for input"
        case .paused: return "Paused"
        case .completed: return "Completed"
        case .cancelled: return "Cancelled"
        case .failed: return "Failed"
        }
    }
}

enum TaskEntryKind: String, Codable, Equatable, Sendable {
    case current
    case pending
    case historical
}

enum FocusMode: String, Codable, Equatable, Sendable {
    case automatic
    case keepFocusInAirglide
}

enum CorrectionSource: String, Codable, Equatable, Sendable {
    case typed
    case spoken
    case system
}

struct CorrectionTarget: Codable, Equatable, Sendable {
    var appName: String?
    var bundleIdentifier: String?
    var windowTitle: String?
    var displayID: UInt32?
    var objective: String
    var mode: String?
    var hostTaskActive: Bool
    var hostTaskStartedAt: Date?

    init(
        appName: String? = nil,
        bundleIdentifier: String? = nil,
        windowTitle: String? = nil,
        displayID: CGDirectDisplayID? = nil,
        objective: String = "",
        mode: String? = nil,
        hostTaskActive: Bool = false,
        hostTaskStartedAt: Date? = nil
    ) {
        self.appName = appName
        self.bundleIdentifier = bundleIdentifier
        self.windowTitle = windowTitle
        self.displayID = displayID
        self.objective = objective
        self.mode = mode
        self.hostTaskActive = hostTaskActive
        self.hostTaskStartedAt = hostTaskStartedAt
    }

    var label: String {
        var parts: [String] = []
        if let appName, !appName.isEmpty { parts.append(appName) }
        if let windowTitle, !windowTitle.isEmpty { parts.append(windowTitle) }
        if let mode, !mode.isEmpty { parts.append(mode) }
        return parts.isEmpty ? "Current workspace" : parts.joined(separator: " · ")
    }
}

struct WorkerCorrection: Identifiable, Codable, Equatable, Sendable {
    let id: UUID
    let text: String
    let source: CorrectionSource
    let targetWindow: String?
    let createdAt: Date

    init(
        id: UUID = UUID(),
        text: String,
        source: CorrectionSource = .typed,
        targetWindow: String? = nil,
        createdAt: Date = Date()
    ) {
        self.id = id
        self.text = text
        self.source = source
        self.targetWindow = targetWindow
        self.createdAt = createdAt
    }
}

struct FocusObservation: Identifiable, Codable, Equatable, Sendable {
    let id: UUID
    let timestamp: Date
    let mode: FocusMode
    let intendedTarget: String
    let activeWindowBefore: String?
    let activeWindowAfter: String?
    let charactersLandedIn: String?
    let foregroundChanged: Bool
    let interfered: Bool

    init(
        id: UUID = UUID(),
        timestamp: Date = Date(),
        mode: FocusMode,
        intendedTarget: String,
        activeWindowBefore: String?,
        activeWindowAfter: String?,
        charactersLandedIn: String?,
        foregroundChanged: Bool,
        interfered: Bool
    ) {
        self.id = id
        self.timestamp = timestamp
        self.mode = mode
        self.intendedTarget = intendedTarget
        self.activeWindowBefore = activeWindowBefore
        self.activeWindowAfter = activeWindowAfter
        self.charactersLandedIn = charactersLandedIn
        self.foregroundChanged = foregroundChanged
        self.interfered = interfered
    }
}

struct WorkerHistoryEntry: Identifiable, Codable, Equatable, Sendable {
    let id: UUID
    let workerID: UUID
    var prompt: String
    var status: WorkerStatus
    var kind: TaskEntryKind
    var target: CorrectionTarget?
    var lastConfirmedChange: String?
    var lastConfirmedAt: Date?
    let startedAt: Date
    var finishedAt: Date?
    var cancellationReason: String?
    var hostTaskNote: String?

    init(
        id: UUID = UUID(),
        workerID: UUID,
        prompt: String,
        status: WorkerStatus,
        kind: TaskEntryKind,
        target: CorrectionTarget? = nil,
        lastConfirmedChange: String? = nil,
        lastConfirmedAt: Date? = nil,
        startedAt: Date = Date(),
        finishedAt: Date? = nil,
        cancellationReason: String? = nil,
        hostTaskNote: String? = nil
    ) {
        self.id = id
        self.workerID = workerID
        self.prompt = prompt
        self.status = status
        self.kind = kind
        self.target = target
        self.lastConfirmedChange = lastConfirmedChange
        self.lastConfirmedAt = lastConfirmedAt
        self.startedAt = startedAt
        self.finishedAt = finishedAt
        self.cancellationReason = cancellationReason
        self.hostTaskNote = hostTaskNote
    }
}

enum TaskListQuery: Equatable, Sendable {
    case currentTasks
    case fullHistory

    static func parse(_ input: String) -> TaskListQuery? {
        let normalized = input
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .lowercased()
            .replacingOccurrences(of: #"[?!.]+$"#, with: "", options: .regularExpression)
        guard !normalized.isEmpty else { return nil }

        let historyPatterns = [
            #"\b(?:everything|all tasks|what have (?:we|you) done)\b.*\b(?:so far|today|this session)\b"#,
            #"\b(?:show|list|give me|reconstruct)\b.*\b(?:task history|history of tasks|everything so far|today on stream)\b"#,
            #"^(?:task history|history list|what did (?:we|you) do so far|today on stream)$"#
        ]
        for pattern in historyPatterns {
            if normalized.range(of: pattern, options: .regularExpression) != nil {
                return .fullHistory
            }
        }

        let currentPatterns = [
            #"\b(?:list|show|give me)\b.*\b(?:current|active|running|open|outstanding)\s+tasks?\b"#,
            #"\b(?:list|show)\s+(?:the\s+)?tasks\b"#,
            #"\bwhat\s+(?:are\s+you|is\s+airglide)\s+(?:currently\s+)?(?:working on|doing right now)\b"#,
            #"^(?:current tasks|active tasks|tasks)$"#
        ]
        for pattern in currentPatterns {
            if normalized.range(of: pattern, options: .regularExpression) != nil {
                return .currentTasks
            }
        }
        return nil
    }
}

struct TaskOverviewSnapshot: Equatable, Sendable {
    let generatedAt: Date
    let current: [WorkerHistoryEntry]
    let pending: [WorkerHistoryEntry]
    let historical: [WorkerHistoryEntry]
    let historyPending: Bool

    func formattedReport(includeHistory: Bool) -> String {
        var lines: [String] = []
        lines.append("CURRENT TASKS")
        if current.isEmpty {
            lines.append("- None")
        } else {
            for entry in current {
                lines.append(format(entry))
            }
        }

        if !pending.isEmpty || (includeHistory && historyPending) {
            lines.append("")
            lines.append("PENDING")
            for entry in pending {
                lines.append(format(entry))
            }
            if includeHistory && historyPending {
                lines.append("- History list pending")
            }
        }

        if includeHistory {
            lines.append("")
            lines.append("HISTORY")
            if historical.isEmpty {
                lines.append("- None")
            } else {
                for entry in historical {
                    lines.append(format(entry))
                }
            }
        }

        return lines.joined(separator: "\n")
    }

    private func format(_ entry: WorkerHistoryEntry) -> String {
        var parts = ["[\(entry.status.displayLabel)] \(entry.prompt)"]
        if let confirmed = entry.lastConfirmedChange, !confirmed.isEmpty {
            parts.append("confirmed: \(confirmed)")
        } else {
            parts.append("confirmed: none yet")
        }
        if let reason = entry.cancellationReason, !reason.isEmpty {
            parts.append("reason: \(reason)")
        }
        if let hostNote = entry.hostTaskNote, !hostNote.isEmpty {
            parts.append("note: \(hostNote)")
        }
        return "- " + parts.joined(separator: " | ")
    }
}

enum WorkerRouteDecision {
    case queryTasks(TaskListQuery, keepRunning: Bool)
    case correctWorker(Worker, correction: WorkerCorrection)
    case runOnWorker(Worker, prompt: String, spawned: Bool)
}

@MainActor
final class WorkerCoordinator: ObservableObject {
    @Published private(set) var workers: [Worker] = []
    @Published private(set) var selectedID: UUID?
    @Published var focusMode: FocusMode = .automatic
    @Published private(set) var archive: [WorkerHistoryEntry] = []
    @Published private(set) var overviewNote: String?
    @Published private(set) var historyReconstructionPending = false
    private(set) var standby = Worker()

    var selected: Worker? {
        guard let selectedID else { return nil }
        return workers.first { $0.id == selectedID }
    }

    var current: Worker {
        selected ?? standby
    }

    var assistants: [Worker] {
        workers.isEmpty ? [standby] : workers
    }

    var hasRunningWorkers: Bool {
        workers.contains { $0.running || $0.status.isActive }
    }

    func worker(id: UUID) -> Worker? {
        workers.first { $0.id == id }
    }

    @discardableResult
    func spawnWorker(forking source: Worker? = nil, select: Bool = true) -> Worker {
        let worker: Worker
        if workers.isEmpty {
            worker = standby
            standby = Worker()
        } else {
            worker = Worker()
        }
        worker.focusMode = focusMode
        if let source {
            worker.tools = source.tools.fork()
            worker.visual = source.visual.fork()
            worker.productivity = source.productivity.fork()
            worker.translation = source.translation
            worker.plan = source.plan.forked()
            worker.previous = source.previous
        }
        workers.append(worker)
        if select {
            selectedID = worker.id
        }
        return worker
    }

    func select(_ worker: Worker) {
        guard workers.contains(where: { $0.id == worker.id }) else { return }
        selectedID = worker.id
    }

    func route(
        _ input: String,
        targetWorkerID: UUID? = nil,
        source: CorrectionSource = .typed,
        asCorrection: Bool = false,
        activeWindow: String? = nil,
        at now: Date = Date()
    ) -> WorkerRouteDecision {
        let assignment = Assignment(input)

        if let query = TaskListQuery.parse(assignment.prompt) {
            return .queryTasks(query, keepRunning: assignment.keepExistingRunning || hasRunningWorkers)
        }

        if let targetWorkerID, let target = worker(id: targetWorkerID) {
            if asCorrection || target.running || target.status.isActive {
                if let correction = target.enqueueCorrection(assignment.prompt, source: source, targetWindow: activeWindow, at: now) {
                    return .correctWorker(target, correction: correction)
                }
            }
            selectedID = target.id
            return .runOnWorker(target, prompt: assignment.prompt, spawned: false)
        }

        if asCorrection, let active = selected, active.running || active.status.isActive {
            if let correction = active.enqueueCorrection(assignment.prompt, source: source, targetWindow: activeWindow, at: now) {
                return .correctWorker(active, correction: correction)
            }
        }

        if !assignment.parallel, let selected, !selected.running && !selected.status.isActive {
            return .runOnWorker(selected, prompt: assignment.prompt, spawned: false)
        }

        let spawned = spawnWorker(forking: selected, select: true)
        return .runOnWorker(spawned, prompt: assignment.prompt, spawned: true)
    }

    func cancelWorker(
        _ workerID: UUID,
        reason: String? = nil,
        inputLane: WorkLane? = nil,
        editorLane: WorkLane? = nil,
        at now: Date = Date()
    ) {
        _ = inputLane?.cancelWaiters(for: workerID)
        _ = editorLane?.cancelWaiters(for: workerID)
        guard let target = worker(id: workerID) else { return }
        if let reason {
            target.cancel(reason: reason, at: now)
        } else {
            target.cancel()
        }
    }

    func removeWorker(
        _ workerID: UUID,
        reason: String? = nil,
        inputLane: WorkLane? = nil,
        editorLane: WorkLane? = nil,
        at now: Date = Date()
    ) {
        cancelWorker(workerID, reason: reason, inputLane: inputLane, editorLane: editorLane, at: now)
        if let target = worker(id: workerID) {
            archiveEntries(from: target)
        }
        workers.removeAll { $0.id == workerID }
        if selectedID == workerID {
            selectedID = workers.last?.id
        }
    }

    func stopAll(
        reason: String? = nil,
        inputLane: WorkLane? = nil,
        editorLane: WorkLane? = nil,
        at now: Date = Date()
    ) {
        for worker in workers {
            _ = inputLane?.cancelWaiters(for: worker.id)
            _ = editorLane?.cancelWaiters(for: worker.id)
            if let reason {
                worker.cancel(reason: reason, at: now)
            } else {
                worker.cancel()
            }
            archiveEntries(from: worker)
        }
        workers.removeAll()
        selectedID = nil
    }

    func setHistoryReconstructionPending(_ pending: Bool) {
        historyReconstructionPending = pending
    }

    func setOverviewNote(_ note: String?) {
        overviewNote = note
    }

    // Clearing the on-screen overview note never cancels or stops active workers.
    func clearOverviewNote() {
        overviewNote = nil
    }

    func snapshot(at now: Date = Date()) -> TaskOverviewSnapshot {
        var currentEntries: [WorkerHistoryEntry] = []
        var pendingEntries: [WorkerHistoryEntry] = []
        var historicalEntries: [WorkerHistoryEntry] = archive

        for worker in workers {
            for entry in worker.history {
                switch entry.kind {
                case .current:
                    if entry.status.isPending {
                        pendingEntries.append(entry)
                    } else {
                        currentEntries.append(entry)
                    }
                case .pending:
                    pendingEntries.append(entry)
                case .historical:
                    historicalEntries.append(entry)
                }
            }
            for correction in worker.pendingCorrections {
                pendingEntries.append(
                    WorkerHistoryEntry(
                        id: correction.id,
                        workerID: worker.id,
                        prompt: "Correction: \(correction.text)",
                        status: .queued,
                        kind: .pending,
                        target: worker.correctionTarget,
                        lastConfirmedChange: worker.lastConfirmedChange,
                        lastConfirmedAt: worker.lastConfirmedAt,
                        startedAt: correction.createdAt
                    )
                )
            }
            for followUp in worker.followUps {
                pendingEntries.append(
                    WorkerHistoryEntry(
                        workerID: worker.id,
                        prompt: "Follow-up: \(followUp)",
                        status: .queued,
                        kind: .pending,
                        target: worker.correctionTarget,
                        lastConfirmedChange: worker.lastConfirmedChange,
                        lastConfirmedAt: worker.lastConfirmedAt,
                        startedAt: worker.updatedAt ?? now
                    )
                )
            }
        }

        currentEntries.sort { $0.startedAt < $1.startedAt }
        pendingEntries.sort { $0.startedAt < $1.startedAt }
        historicalEntries.sort { ($0.finishedAt ?? $0.startedAt) < ($1.finishedAt ?? $1.startedAt) }

        return TaskOverviewSnapshot(
            generatedAt: now,
            current: currentEntries,
            pending: pendingEntries,
            historical: historicalEntries,
            historyPending: historyReconstructionPending
        )
    }

    private func archiveEntries(from worker: Worker) {
        let existingIDs = Set(archive.map(\.id))
        for var entry in worker.history where !existingIDs.contains(entry.id) {
            if entry.kind != .historical {
                entry.kind = .historical
            }
            archive.append(entry)
        }
    }
}
