import CoreGraphics
import Foundation
import XCTest
@testable import Airglide

final class WorkerStateTests: XCTestCase {
    func testAssignmentParallelAndKeepGoingCues() {
        let parallelInputs = [
            ("On the side, open Calculator", "open Calculator"),
            ("Separately, check my notes", "check my notes"),
            ("In the background, export the clip", "export the clip"),
            ("Second task: open TextEdit", "open TextEdit"),
            ("Please keep drawing though. List the current tasks", "List the current tasks"),
            ("Don't stop drawing, and check my calendar", "check my calendar")
        ]
        for (input, expected) in parallelInputs {
            let assignment = Assignment(input)
            XCTAssertTrue(assignment.parallel, "Expected parallel for: \(input)")
            XCTAssertTrue(assignment.keepExistingRunning, "Expected keepExistingRunning for: \(input)")
            XCTAssertEqual(assignment.prompt, expected)
        }

        let keepOnly = Assignment("Please keep drawing though.")
        XCTAssertFalse(keepOnly.parallel)
        XCTAssertTrue(keepOnly.keepExistingRunning)
        XCTAssertEqual(keepOnly.prompt, "Please keep drawing though.")

        let single = Assignment("Open Notes")
        XCTAssertFalse(single.parallel)
        XCTAssertFalse(single.keepExistingRunning)
        XCTAssertEqual(single.prompt, "Open Notes")
    }

    @MainActor
    func testIndependentWorkersIsolateStateAndCorrectionTargets() {
        let coordinator = WorkerCoordinator()
        let firstRoute = coordinator.route("Draw a portrait")
        guard case let .runOnWorker(first, prompt1, spawned1) = firstRoute else {
            return XCTFail("Expected runOnWorker for first request")
        }
        XCTAssertTrue(spawned1)
        XCTAssertEqual(prompt1, "Draw a portrait")
        first.draft = "Portrait draft"
        first.previous = ["Turn 1"]
        first.beginTask(
            prompt: prompt1,
            target: CorrectionTarget(appName: "Excalidraw", objective: prompt1, mode: "Drawing")
        )

        let secondRoute = coordinator.route("While you're doing that, check weather")
        guard case let .runOnWorker(second, prompt2, spawned2) = secondRoute else {
            return XCTFail("Expected runOnWorker for parallel request")
        }
        XCTAssertTrue(spawned2)
        XCTAssertFalse(first === second)
        XCTAssertNotEqual(first.id, second.id)
        XCTAssertEqual(coordinator.workers.count, 2)
        XCTAssertEqual(second.previous, ["Turn 1"])

        second.draft = "Weather draft"
        second.previous.append("Turn 2")
        second.beginTask(
            prompt: prompt2,
            target: CorrectionTarget(appName: "Safari", objective: prompt2)
        )

        XCTAssertEqual(first.draft, "Portrait draft")
        XCTAssertEqual(second.draft, "Weather draft")
        XCTAssertEqual(first.previous, ["Turn 1"])
        XCTAssertEqual(first.correctionTarget?.appName, "Excalidraw")
        XCTAssertEqual(second.correctionTarget?.appName, "Safari")
    }

    @MainActor
    func testFocusModeAndForegroundChangeTracking() {
        let coordinator = WorkerCoordinator()
        coordinator.focusMode = .keepFocusInAirglide

        guard case let .runOnWorker(worker, prompt, _) = coordinator.route("Draft diagram") else {
            return XCTFail("Expected worker")
        }
        XCTAssertEqual(worker.focusMode, .keepFocusInAirglide)
        worker.beginTask(
            prompt: prompt,
            target: CorrectionTarget(appName: "Notes", windowTitle: "Scratch", objective: prompt)
        )

        let clean = worker.recordFocusObservation(
            intendedTarget: "Airglide",
            activeWindowBefore: "Airglide",
            activeWindowAfter: "Airglide",
            charactersLandedIn: "Airglide"
        )
        XCTAssertFalse(clean.foregroundChanged)
        XCTAssertFalse(clean.interfered)

        let stolen = worker.recordFocusObservation(
            intendedTarget: "Airglide",
            activeWindowBefore: "Airglide",
            activeWindowAfter: "Notes",
            charactersLandedIn: "Notes"
        )
        XCTAssertTrue(stolen.foregroundChanged)
        XCTAssertTrue(stolen.interfered)
        XCTAssertEqual(worker.focusObservations.count, 2)

        let routed = coordinator.route(
            "Make the boxes larger",
            targetWorkerID: worker.id,
            source: .typed,
            asCorrection: true,
            activeWindow: "Airglide"
        )
        guard case let .correctWorker(target, correction) = routed else {
            return XCTFail("Expected correction routed to running worker")
        }
        XCTAssertTrue(target === worker)
        XCTAssertEqual(correction.text, "Make the boxes larger")
        XCTAssertEqual(worker.pendingCorrections.count, 1)
        XCTAssertEqual(worker.consumeNextCorrection()?.text, "Make the boxes larger")
        XCTAssertTrue(worker.pendingCorrections.isEmpty)
    }

    @MainActor
    func testSteeringSecondTaskAndCancellationIsolation() {
        let coordinator = WorkerCoordinator()
        let lane = WorkLane()
        let t0 = Date(timeIntervalSince1970: 1_000)

        guard case let .runOnWorker(goalWorker, _, _) = coordinator.route("Click plus and turn on Goal") else {
            return XCTFail("Expected first worker")
        }
        let goalTarget = CorrectionTarget(
            appName: "ChatGPT",
            bundleIdentifier: "com.openai.chat",
            windowTitle: "Project",
            objective: "Run Goal mode",
            mode: "Goal"
        )
        goalWorker.beginTask(prompt: "Click plus and turn on Goal", target: goalTarget, at: t0)
        goalWorker.recordConfirmedChange("Selected Goal mode and submitted objective", at: t0.addingTimeInterval(5))
        goalWorker.markHostTaskActive(
            mode: "Goal",
            objective: "Run Goal mode",
            appName: "ChatGPT",
            bundleIdentifier: "com.openai.chat",
            at: t0.addingTimeInterval(6)
        )
        goalWorker.fly(Action(action: .point, x: 0.3, y: 0.4), in: CGSize(width: 1000, height: 800))

        guard case let .runOnWorker(musicWorker, _, _) = coordinator.route("Also, play relaxing music") else {
            return XCTFail("Expected second worker")
        }
        musicWorker.beginTask(
            prompt: "play relaxing music",
            target: CorrectionTarget(appName: "NetEase Music", objective: "Play relaxing music"),
            at: t0.addingTimeInterval(15)
        )

        // Withdraw only the music request.
        coordinator.cancelWorker(
            musicWorker.id,
            reason: "Withdrawn by user",
            inputLane: lane,
            at: t0.addingTimeInterval(20)
        )

        XCTAssertEqual(musicWorker.status, .cancelled)
        XCTAssertEqual(musicWorker.history.last?.cancellationReason, "Withdrawn by user")
        XCTAssertNil(musicWorker.flight)

        // ChatGPT Goal worker and its running host timer must persist untouched.
        XCTAssertEqual(goalWorker.status, .running)
        XCTAssertEqual(goalWorker.lastConfirmedChange, "Selected Goal mode and submitted objective")
        XCTAssertNotNil(goalWorker.flight)
        XCTAssertEqual(goalWorker.correctionTarget?.hostTaskActive, true)
        XCTAssertEqual(goalWorker.hostTaskElapsed(at: t0.addingTimeInterval(66)), 60)

        // If the controller for the host task is later stopped, record the truthful host-task note.
        coordinator.cancelWorker(goalWorker.id, reason: "Exited controller", at: t0.addingTimeInterval(70))
        XCTAssertEqual(goalWorker.status, .cancelled)
        XCTAssertTrue(goalWorker.history.last?.hostTaskNote?.contains("ChatGPT") == true)
    }

    @MainActor
    func testListingCurrentPendingAndHistoricalWork() {
        let coordinator = WorkerCoordinator()
        let t0 = Date(timeIntervalSince1970: 2_000)

        // Historical completed task (archived after closing worker).
        guard case let .runOnWorker(doneWorker, _, _) = coordinator.route("Play GeoGuessr") else {
            return XCTFail("Expected doneWorker")
        }
        let doneGen = doneWorker.beginTask(prompt: "Play GeoGuessr", at: t0)
        XCTAssertTrue(doneWorker.complete(
            result: Reply(text: "Finished round"),
            confirmedChange: "Completed GeoGuessr round",
            generation: doneGen,
            at: t0.addingTimeInterval(30)
        ))
        coordinator.removeWorker(doneWorker.id, at: t0.addingTimeInterval(35))

        // Active drawing worker.
        guard case let .runOnWorker(drawWorker, _, _) = coordinator.route("Draw portrait") else {
            return XCTFail("Expected drawWorker")
        }
        drawWorker.beginTask(prompt: "Draw portrait", at: t0.addingTimeInterval(40))
        drawWorker.recordConfirmedChange("Sketched portrait outline", at: t0.addingTimeInterval(50))

        // Queued second worker with a pending correction.
        guard case let .runOnWorker(queuedWorker, _, _) = coordinator.route("Meanwhile, organize notes") else {
            return XCTFail("Expected queuedWorker")
        }
        queuedWorker.beginTask(prompt: "organize notes", at: t0.addingTimeInterval(55))
        queuedWorker.setStatus(.queued, progress: "Waiting for desktop", at: t0.addingTimeInterval(56))
        queuedWorker.enqueueCorrection("Group by date", at: t0.addingTimeInterval(57))

        // Requesting the task list must not stop the drawing worker.
        let queryDecision = coordinator.route("Please keep drawing though. List the current tasks")
        guard case let .queryTasks(query, keepRunning) = queryDecision else {
            return XCTFail("Expected queryTasks decision")
        }
        XCTAssertEqual(query, .currentTasks)
        XCTAssertTrue(keepRunning)
        XCTAssertEqual(drawWorker.status, .running)

        XCTAssertEqual(TaskListQuery.parse("List everything so far"), .fullHistory)
        XCTAssertEqual(TaskListQuery.parse("What have we done today?"), .fullHistory)

        coordinator.setHistoryReconstructionPending(true)
        let snapshot = coordinator.snapshot(at: t0.addingTimeInterval(60))
        XCTAssertEqual(snapshot.current.count, 1)
        XCTAssertEqual(snapshot.current.first?.prompt, "Draw portrait")
        XCTAssertEqual(snapshot.current.first?.lastConfirmedChange, "Sketched portrait outline")

        XCTAssertEqual(snapshot.pending.count, 2) // queued worker + queued correction
        XCTAssertEqual(snapshot.historical.count, 1)
        XCTAssertEqual(snapshot.historical.first?.prompt, "Play GeoGuessr")

        let report = snapshot.formattedReport(includeHistory: true)
        XCTAssertTrue(report.contains("CURRENT TASKS"))
        XCTAssertTrue(report.contains("PENDING"))
        XCTAssertTrue(report.contains("History list pending"))
        XCTAssertTrue(report.contains("HISTORY"))
        XCTAssertTrue(report.contains("Sketched portrait outline"))
        XCTAssertTrue(report.contains("Completed GeoGuessr round"))

        // Clearing the overview note is separate from stopping work.
        coordinator.setOverviewNote(report)
        XCTAssertNotNil(coordinator.overviewNote)
        coordinator.clearOverviewNote()
        XCTAssertNil(coordinator.overviewNote)
        XCTAssertEqual(drawWorker.status, .running)
    }

    @MainActor
    func testStaleCompletionAfterCancelAndRedirectRejected() {
        let worker = Worker()
        let gen1 = worker.beginTask(prompt: "Scroll menu")
        worker.cancel(reason: "User stopped")

        XCTAssertFalse(worker.isCurrent(generation: gen1))
        XCTAssertFalse(worker.complete(result: Reply(text: "Stale"), generation: gen1))
        XCTAssertFalse(worker.fail(message: "Stale error", generation: gen1))
        XCTAssertEqual(worker.status, .cancelled)
        XCTAssertNil(worker.result)
        XCTAssertNil(worker.error)

        let gen2 = worker.beginTask(prompt: "Scroll down")
        let gen3 = worker.redirect(prompt: "Scroll less")
        XCTAssertNotEqual(gen2, gen3)
        XCTAssertFalse(worker.complete(result: Reply(text: "Old scroll"), generation: gen2))
        XCTAssertTrue(worker.complete(result: Reply(text: "Adjusted scroll"), generation: gen3))
        XCTAssertEqual(worker.result?.text, "Adjusted scroll")
        XCTAssertEqual(worker.history.count, 3)
        XCTAssertEqual(worker.history[1].cancellationReason, "Redirected")
    }

    @MainActor
    func testDeniedAccessFailureAndRetry() {
        let worker = Worker()
        let gen1 = worker.beginTask(prompt: "Click Save")
        XCTAssertTrue(worker.fail(message: "Enable Accessibility in Airglide → Permissions.", generation: gen1))
        XCTAssertEqual(worker.status, .failed)
        XCTAssertEqual(worker.error, "Enable Accessibility in Airglide → Permissions.")

        guard let gen2 = worker.retry(generation: gen1) else {
            return XCTFail("Expected retry to advance generation")
        }
        XCTAssertEqual(worker.retryCount, 1)
        XCTAssertEqual(worker.status, .running)
        XCTAssertNil(worker.error)
        XCTAssertTrue(worker.complete(result: Reply(text: "Pressed Save"), generation: gen2))
        XCTAssertEqual(worker.status, .completed)
        XCTAssertEqual(worker.lastConfirmedChange, "Pressed Save")
    }

    @MainActor
    func testWorkLaneSecondTaskProgressDuringWaitingAndTargetedCancel() async throws {
        let lane = WorkLane()
        let w1 = Worker()
        let w2 = Worker()
        let w3 = Worker()

        let initialRevision = lane.revision
        var events: [String] = []
        var w2BackgroundProgressed = false

        let t1 = Task {
            try await lane.run(workerID: w1.id) {
                events.append("w1:start")
                try await Task.sleep(for: .milliseconds(90))
                lane.didChangeDesktop(by: w1.id)
                events.append("w1:end")
            }
        }
        while !lane.occupied { await Task.yield() }
        XCTAssertEqual(lane.activeWorkerID, w1.id)

        // Worker 2 does non-lane progress while Worker 1 occupies the shared input lane.
        w2.beginTask(prompt: "Second task")
        w2.recordConfirmedChange("Prepared second task while lane occupied")
        w2BackgroundProgressed = (w2.lastConfirmedChange != nil)
        XCTAssertTrue(w2BackgroundProgressed)

        let t2 = Task {
            try await lane.run(workerID: w2.id) {
                events.append("w2:start")
            }
        }
        let t3 = Task {
            try await lane.run(workerID: w3.id) {
                XCTAssertFalse(lane.isCurrent(revision: initialRevision))
                XCTAssertEqual(lane.lastChangedByWorkerID, w1.id)
                events.append("w3:start")
            }
        }
        while lane.waiterCount < 2 { await Task.yield() }
        XCTAssertEqual(lane.waitingWorkerIDs, [w2.id, w3.id])

        // Cancel only w2's queued wait; w1 and w3 must finish cleanly.
        let cancelled = lane.cancelWaiters(for: w2.id)
        XCTAssertEqual(cancelled, 1)

        do {
            try await t2.value
            XCTFail("Cancelled worker 2 should not enter lane")
        } catch is CancellationError {}

        try await t1.value
        try await t3.value

        XCTAssertEqual(events, ["w1:start", "w1:end", "w3:start"])
        XCTAssertFalse(lane.occupied)
        XCTAssertNil(lane.activeWorkerID)
        XCTAssertEqual(lane.revision, initialRevision + 1)
    }

    @MainActor
    func testWorkLanePreCancelledWaiterDoesNotHang() async throws {
        let lane = WorkLane()
        let owner = Worker()
        let cancelled = Worker()
        let survivor = Worker()

        let ownerTask = Task {
            try await lane.run(workerID: owner.id) {
                try await Task.sleep(for: .milliseconds(50))
            }
        }
        while !lane.occupied { await Task.yield() }

        let cancelledTask = Task {
            try await lane.run(workerID: cancelled.id) {
                XCTFail("Pre-cancelled waiter should never run")
            }
        }
        cancelledTask.cancel()

        let survivorTask = Task {
            try await lane.run(workerID: survivor.id) {
                return "ok"
            }
        }

        do {
            try await cancelledTask.value
            XCTFail("Expected CancellationError")
        } catch is CancellationError {}

        try await ownerTask.value
        let result = try await survivorTask.value
        XCTAssertEqual(result, "ok")
        XCTAssertFalse(lane.occupied)
    }
}
