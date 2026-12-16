import Foundation
import XCTest
@testable import Airglide

final class Interruptions: XCTestCase {

    // MARK: - Parsing, Double Escape, Human Takeover, Late Model Result

    func testInterruptionParsingAndFalsePositiveGuards() {
        XCTAssertEqual(Interruption.parse("Can we hang up and end the call?"), .endVoice)
        XCTAssertEqual(Interruption.parse("hang up"), .endVoice)
        XCTAssertEqual(Interruption.parse("Stop listening"), .endVoice)
        XCTAssertEqual(Interruption.parse("disconnect"), .endVoice)
        XCTAssertEqual(Interruption.parse("Hey Airglide, stop!"), .stopTask(target: nil))
        XCTAssertEqual(Interruption.parse("stop drawing in Excalidraw"), .stopTask(target: "drawing in Excalidraw"))
        XCTAssertEqual(Interruption.parse("stop everything"), .stopAll)
        XCTAssertEqual(Interruption.parse("cancel all tasks"), .stopAll)
        XCTAssertEqual(Interruption.parse("emergency stop"), .emergencyStop)
        XCTAssertEqual(Interruption.parse("Hold on a second"), .pause)
        XCTAssertEqual(Interruption.parse("I'll take over"), .handBack)
        XCTAssertEqual(Interruption.parse("hand control back"), .handBack)
        XCTAssertEqual(Interruption.parse("Did you know what we were just talking about?"), .contextCheck)

        // Ensure normal commands and host-domain controls do not trigger assistant interruptions.
        XCTAssertNil(Interruption.parse("open StopWatch"))
        XCTAssertNil(Interruption.parse("stop the music"))
        XCTAssertNil(Interruption.parse("pause the video when he's on stage"))
        XCTAssertNil(Interruption.parse("cancel the meeting"))
        XCTAssertNil(Interruption.parse("write a note saying don't stop"))
        XCTAssertNil(Interruption.parse("   "))
    }

    func testInterruptionEffectsDistinguishHangUpStopAndEmergency() {
        let hangUp = Interruption.endVoice.effect
        XCTAssertTrue(hangUp.stopVoice)
        XCTAssertFalse(hangUp.cancelAllWorkers)
        XCTAssertTrue(hangUp.preserveOverlays)
        XCTAssertTrue(hangUp.leaveFieldAvailable)
        XCTAssertFalse(hangUp.undoesHostActions)
        XCTAssertEqual(hangUp.fieldLabel, "Control computer")

        let stopTask = Interruption.stopTask(target: nil).effect
        XCTAssertTrue(stopTask.cancelActiveWorker)
        XCTAssertFalse(stopTask.stopVoice)
        XCTAssertTrue(stopTask.preserveOverlays)
        XCTAssertTrue(stopTask.leaveFieldAvailable)
        XCTAssertFalse(stopTask.undoesHostActions)
        XCTAssertTrue(stopTask.durable)

        let emergency = Interruption.emergencyStop.effect
        XCTAssertTrue(emergency.cancelAllWorkers)
        XCTAssertTrue(emergency.stopVoice)
        XCTAssertTrue(emergency.dismissPendingApproval)
        XCTAssertFalse(emergency.undoesHostActions)
    }

    func testEscapeKeyDoubleTapAndCaretBehavior() {
        var handler = EscapeKeyHandler(doubleTapWindow: 1.0)

        // Single Esc with blinking caret and non-empty draft clears draft and hints toward Stop / double Esc.
        let caretActive = EscapeKeyHandler.Context(
            compact: false,
            hasCaretFocus: true,
            draftIsEmpty: false,
            hasActiveTask: true,
            isListening: true
        )
        let first = handler.handleEscape(at: 10.0, context: caretActive)
        if case .clearDraft(let hint) = first {
            XCTAssertTrue(hint.contains("Stop"))
        } else {
            XCTFail("Expected clearDraft on first Esc with caret, got \(first)")
        }

        // Second Esc within 1.0s triggers emergencyStop.
        let second = handler.handleEscape(at: 10.6, context: EscapeKeyHandler.Context(
            compact: false,
            hasCaretFocus: true,
            draftIsEmpty: true,
            hasActiveTask: true,
            isListening: true
        ))
        XCTAssertEqual(second, .emergencyStop)

        // After emergencyStop resets state, a fresh Esc after > 1.0s does not immediately emergency-stop.
        let afterWindow = handler.handleEscape(at: 12.0, context: EscapeKeyHandler.Context(
            compact: false,
            hasCaretFocus: false,
            draftIsEmpty: true,
            hasActiveTask: false,
            isListening: false
        ))
        XCTAssertEqual(afterWindow, .foldField)

        // Compact + active -> stopActive; compact + idle (after window) -> hideOverlay.
        handler.reset()
        XCTAssertEqual(
            handler.handleEscape(at: 20.0, context: EscapeKeyHandler.Context(compact: true, hasActiveTask: true)),
            .stopActive
        )
        XCTAssertEqual(
            handler.handleEscape(at: 22.0, context: EscapeKeyHandler.Context(compact: true, hasActiveTask: false)),
            .hideOverlay
        )
    }

    @MainActor
    func testHumanTakeoverTemporaryYieldVsDurableStop() {
        let tracker = HumanTakeoverTracker(cooldown: 1.5)
        XCTAssertTrue(tracker.canAssistantAct(at: 0.0))

        // Pointer movement temporarily yields control and resumes after cooldown.
        tracker.recordUserInput(.pointerMove, at: 10.0)
        XCTAssertFalse(tracker.canAssistantAct(at: 10.5))
        XCTAssertFalse(tracker.canAssistantAct(at: 11.4))
        XCTAssertTrue(tracker.canAssistantAct(at: 11.5))
        XCTAssertEqual(tracker.owner, .assistant)

        // Explicit Stop is durable and does NOT resume after cooldown.
        tracker.recordExplicitStop()
        XCTAssertFalse(tracker.canAssistantAct(at: 12.0))
        XCTAssertFalse(tracker.canAssistantAct(at: 100.0))
        XCTAssertEqual(tracker.owner, .userDurable)

        // Only a new task restores assistant control.
        tracker.beginNewTask()
        XCTAssertTrue(tracker.canAssistantAct(at: 101.0))
    }

    @MainActor
    func testLateModelResultAfterStopIsDiscarded() async {
        let guarder = OperationGuard()
        let workerID = UUID()
        let token = guarder.begin(for: workerID)
        var appliedResult: String?

        let inFlight = Task<String, Never> {
            try? await Task.sleep(for: .milliseconds(30))
            return "Late model action: click Send"
        }

        // User hits Stop before the model returns.
        guarder.invalidate(workerID: workerID, reason: .stopped)
        XCTAssertFalse(guarder.isCurrent(token))

        let lateResponse = await inFlight.value
        let outcome = guarder.accept(lateResponse, for: token)
        switch outcome {
        case .success(let value):
            appliedResult = value
            XCTFail("Late model result must not be accepted after Stop")
        case .failure(let error):
            XCTAssertEqual(error.reason, .stopped)
        }

        XCTAssertNil(appliedResult)
        XCTAssertEqual(guarder.discardedLateResultCount, 1)

        // Global Stop All invalidates all workers' tokens too.
        let token2 = guarder.begin(for: workerID)
        XCTAssertTrue(guarder.isCurrent(token2))
        guarder.invalidateAll(reason: .emergencyStop)
        XCTAssertFalse(guarder.isCurrent(token2))
    }

    // MARK: - Connection Loss, Stalled Feedback, Offline Stop, Duplicate Suppression

    @MainActor
    func testSlowConnectionBelowTaskAndReconnectingReplacesPrimary() {
        let monitor = ConnectionMonitor(slowThreshold: 4.0, stallTimeout: 18.0)

        let start = monitor.beginRequest(taskLabel: "Paint Starry Night", at: 0.0)
        XCTAssertEqual(start.placement, .none)
        XCTAssertEqual(start.primaryLabel, "Paint Starry Night")
        XCTAssertTrue(start.stopControlVisible)

        // Slow connection sits on a second row below the task title while Stop stays visible.
        let slow = monitor.tick(at: 5.0)
        XCTAssertEqual(slow.placement, .secondaryRowBelowTask)
        XCTAssertEqual(slow.primaryLabel, "Paint Starry Night")
        XCTAssertEqual(slow.secondaryAlert, "Slow connection")
        XCTAssertTrue(slow.stopControlVisible)
        XCTAssertFalse(slow.stalled)
        XCTAssertTrue(slow.requiresHostStateInspection)

        // Extended gap triggers stalled flag.
        let stalled = monitor.tick(at: 18.5)
        XCTAssertTrue(stalled.stalled)
        XCTAssertEqual(stalled.secondaryAlert, "Slow connection")

        // Automatic recovery clears warning without a new command, still requiring host inspection.
        let recovered = monitor.reportActivity(at: 19.0)
        XCTAssertEqual(recovered.state, .connected)
        XCTAssertNil(recovered.secondaryAlert)
        XCTAssertTrue(recovered.requiresHostStateInspection)

        // Connection drop replaces the primary field with Reconnecting…
        let reconnecting = monitor.reportConnectionDrop(at: 25.0, attempt: 1)
        XCTAssertEqual(reconnecting.placement, .replacesPrimaryField)
        XCTAssertEqual(reconnecting.primaryLabel, "Reconnecting…")
        XCTAssertTrue(reconnecting.stopControlVisible)

        // Local Stop works immediately offline and reports remote cancellation as unverified.
        let stopOutcome = monitor.localStop(at: 26.0)
        XCTAssertTrue(stopOutcome.stoppedLocally)
        XCTAssertTrue(stopOutcome.wasOffline)
        XCTAssertTrue(stopOutcome.remoteCancellationUnverified)
        XCTAssertEqual(stopOutcome.fieldLabel, "Control computer")
    }

    @MainActor
    func testDuplicateActionGuardPreventsRepeatedEditsAfterReconnect() {
        let guarder = DuplicateActionGuard()
        let taskID = UUID()

        let stroke = HostEditFingerprint(
            taskID: taskID,
            appBundle: "com.apple.Paint",
            actionSummary: "draw dark sky fill",
            beforeDigest: "canvas-empty",
            afterDigest: "canvas-dark-fill"
        )
        guarder.recordCommitted(stroke)

        // Host already reflects the committed edit -> skip duplicate!
        let alreadyApplied = HostStateSnapshot(
            appBundle: "com.apple.Paint",
            windowTitle: "Starry Night",
            contentDigest: "canvas-dark-fill",
            capturedAt: 10.0
        )
        if case .skipAlreadyApplied = guarder.evaluateRetry(candidate: stroke, currentHost: alreadyApplied) {
            // Expected
        } else {
            XCTFail("Expected skipAlreadyApplied for already-committed edit")
        }

        // New edit on a canvas that changed unexpectedly -> inspect before acting.
        let swirl = HostEditFingerprint(
            taskID: taskID,
            appBundle: "com.apple.Paint",
            actionSummary: "draw first swirl",
            beforeDigest: "canvas-dark-fill",
            afterDigest: nil
        )
        let unexpectedHost = HostStateSnapshot(
            appBundle: "com.apple.Paint",
            windowTitle: "Starry Night",
            contentDigest: "canvas-user-modified",
            capturedAt: 12.0
        )
        if case .inspectBeforeActing = guarder.evaluateRetry(candidate: swirl, currentHost: unexpectedHost) {
            // Expected
        } else {
            XCTFail("Expected inspectBeforeActing when host state changed")
        }

        // Unchanged host with uncommitted action -> safe to execute.
        XCTAssertEqual(
            guarder.evaluateRetry(candidate: swirl, currentHost: alreadyApplied),
            .safeToExecute
        )
    }

    // MARK: - Reconnection and Context Repair

    @MainActor
    func testContextRepairRecordsUncertaintyAndRequiresDuplicateCheck() {
        let repair = ContextRepairTracker()
        repair.recordActiveTasks(["Chess", "Drawing", "Music"])

        repair.markContextLost(
            reason: "Reconnected after unresponsive session",
            visibleTaskList: ["Chess", "Drawing", "Music"],
            visibleOverlays: ["Task checklist"]
        )

        let reply = repair.answerContextCheck()
        XCTAssertTrue(reply.isUncertain)
        XCTAssertTrue(reply.needsRestatement)
        XCTAssertTrue(reply.text.hasPrefix("I missed the context—I’m not sure"))
        XCTAssertEqual(reply.preservedTaskList, ["Chess", "Drawing", "Music"])
        XCTAssertEqual(reply.preservedOverlays, ["Task checklist"])
        XCTAssertEqual(repair.lastRecordedUncertainty, reply.text)

        let repairedState = repair.applyRestatement(
            "Alex and Peter: we finished chess, drawing, and music; now generate a greeting.",
            tasks: ["Speech greeting"]
        )
        XCTAssertEqual(
            repairedState,
            .repaired(
                suppliedContext: "Alex and Peter: we finished chess, drawing, and music; now generate a greeting.",
                restoredTasks: ["Chess", "Drawing", "Music", "Speech greeting"],
                duplicateCheckRequired: true
            )
        )

        repair.acknowledgeDuplicateCheckComplete()
        if case .repaired(_, _, let duplicateRequired) = repair.state {
            XCTAssertFalse(duplicateRequired)
        } else {
            XCTFail("Expected repaired state")
        }

        // Verify field and host operation separately on Stop.
        let partialStop = repair.verifyStopSeparately(fieldCleared: true, hostOperationActive: true)
        XCTAssertFalse(partialStop.fullyStopped)
        XCTAssertTrue(partialStop.fieldCleared)
        XCTAssertTrue(partialStop.hostOperationActive)

        let fullStop = repair.verifyStopSeparately(fieldCleared: true, hostOperationActive: false)
        XCTAssertTrue(fullStop.fullyStopped)
    }

    // MARK: - Distinguishing Aborted, Blocked, Timed Out, Changed Target, Retries

    func testRecoveryPolicyClassifiesAndDecidesAcrossOutcomes() {
        let policy = RecoveryPolicy(maxRetries: 2, baseBackoff: 0.5, maxBackoff: 4.0)

        // 1. Denied access (Accessibility / Screen Recording) -> Blocked, never retried.
        let denied = policy.classify(UserIssue("Enable Accessibility in Airglide → Permissions."))
        XCTAssertEqual(denied.categoryLabel, "Blocked")
        if case .surfaceNotice(let notice, let outcome) = policy.decide(for: denied, attempt: 0) {
            XCTAssertEqual(notice.layer, .autoReviewBlock)
            XCTAssertEqual(outcome, denied)
        } else {
            XCTFail("Denied access should surface notice without retrying")
        }

        // 2. Auto-review block -> Blocked, never retried.
        let autoReview = policy.classify(UserIssue("Action blocked by auto-review"))
        XCTAssertEqual(autoReview, .blocked(source: .controller, reason: "Action blocked by auto-review", dismissible: true))
        if case .surfaceNotice = policy.decide(for: autoReview, attempt: 0) {
            // Expected
        } else {
            XCTFail("Auto-review block should surface notice without retrying")
        }

        // 3. Host abort -> Aborted (source: .host), never retried.
        let hostAbort = policy.classify(UserIssue("White aborted the game"))
        XCTAssertEqual(hostAbort, .aborted(source: .host, reason: "White aborted the game", committedHostChanges: false))
        if case .surfaceNotice(let notice, _) = policy.decide(for: hostAbort, attempt: 0) {
            XCTAssertEqual(notice.layer, .hostAbort)
        } else {
            XCTFail("Host abort should surface hostAbort notice")
        }

        // 4. User cancellation -> Aborted (source: .user), never retried.
        let cancelled = policy.classify(CancellationError())
        XCTAssertEqual(cancelled.categoryLabel, "Aborted")
        if case .stop = policy.decide(for: cancelled, attempt: 0, cancelled: true) {
            // Expected
        } else {
            XCTFail("Cancellation must stop immediately")
        }

        // 5. Network timeout -> retries with exponential backoff and inspectHostFirst, then stops.
        let netTimeout = policy.classify(URLError(.timedOut), context: .init(elapsed: 30.0))
        XCTAssertEqual(netTimeout.categoryLabel, "Timed out")
        XCTAssertEqual(
            policy.decide(for: netTimeout, attempt: 0),
            .retry(delay: 0.5, attempt: 1, inspectHostFirst: true)
        )
        XCTAssertEqual(
            policy.decide(for: netTimeout, attempt: 1),
            .retry(delay: 1.0, attempt: 2, inspectHostFirst: true)
        )
        if case .stop = policy.decide(for: netTimeout, attempt: 2) {
            // Expected after maxRetries
        } else {
            XCTFail("Should stop after exhausting retries")
        }

        // 6. Host clock expired -> Timed out (hostClockExpired: true), never retried.
        let hostClock = policy.classify(
            UserIssue("White lost on time"),
            context: .init(elapsed: 60.0, remaining: 0.0)
        )
        XCTAssertEqual(hostClock, .timedOut(source: .host, elapsed: 60.0, remaining: 0.0, hostClockExpired: true))
        if case .surfaceNotice(let notice, _) = policy.decide(for: hostClock, attempt: 0) {
            XCTAssertEqual(notice.layer, .timeout)
        } else {
            XCTFail("Host clock expiration must surface timeout notice, not retry")
        }

        // 7. Changed target -> replan on fresh snapshot up to maxRetries.
        let targetChanged = policy.classify(
            UserIssue("The target window changed. Try again."),
            context: .init(expectedTarget: "Safari", observedTarget: "Notes")
        )
        XCTAssertEqual(targetChanged, .targetChanged(expected: "Safari", observed: "Notes"))
        XCTAssertEqual(
            policy.decide(for: targetChanged, attempt: 0),
            .replanOnFreshSnapshot(reason: "Target changed from Safari to Notes; re-reading screen.", attempt: 1)
        )

        // 8. Success -> stop with verified host state.
        let success = OperationOutcome.succeeded(verifiedHostState: "TextEdit is in front")
        XCTAssertEqual(
            policy.decide(for: success, attempt: 0),
            .stop(outcome: success, userMessage: "TextEdit is in front", preserveOverlays: true)
        )
    }

    func testLayeredFeedbackDismissDoesNotVerifyHostAndReportUsesSeparateLines() {
        var feedback = LayeredFeedbackState()
        let abortNotice = FeedbackNotice(layer: .hostAbort, message: "White aborted the game")
        let blockNotice = FeedbackNotice(layer: .autoReviewBlock, message: "Action blocked by auto-review")
        let saveSheet = FeedbackNotice(layer: .hostDialog, message: "Photopea save sheet open", dismissible: false)

        feedback.add(abortNotice)
        feedback.add(blockNotice)
        feedback.add(saveSheet)
        XCTAssertEqual(feedback.activeNotices.count, 3)

        // Dismissing auto-review notice only closes the notice; host state remains unverified.
        let dismissed = feedback.dismiss(id: blockNotice.id)
        XCTAssertTrue(dismissed.noticeDismissed)
        XCTAssertFalse(dismissed.hostStateVerified)
        XCTAssertEqual(feedback.activeNotices.count, 2)

        // Non-dismissible host dialog cannot be dismissed by controller notice dismissal.
        let sheetDismiss = feedback.dismiss(id: saveSheet.id)
        XCTAssertFalse(sheetDismiss.noticeDismissed)

        let report = OutcomeReport(
            hostAbort: "White aborted the game",
            blockMessage: "Action blocked by auto-review",
            hostStateDetail: "Board orientation: White at bottom",
            timeRemaining: "0:00 (host clock expired)",
            finalResult: "White lost on time"
        )
        XCTAssertEqual(report.lines.count, 5)
        XCTAssertEqual(report.lines[0], "Host abort: White aborted the game")
        XCTAssertEqual(report.lines[1], "Block message: Action blocked by auto-review")
        XCTAssertEqual(report.lines[2], "Host state: Board orientation: White at bottom")
        XCTAssertEqual(report.lines[3], "Time remaining: 0:00 (host clock expired)")
        XCTAssertEqual(report.lines[4], "Final result: White lost on time")
    }
}
