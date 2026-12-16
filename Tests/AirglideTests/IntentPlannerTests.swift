import XCTest
@testable import Airglide

final class IntentPlannerTests: XCTestCase {
    // MARK: - Weak Model Fixture

    private struct WeakModelFixture {
        private var queue: [Action]
        private(set) var calls = 0

        init(_ scripted: [Action]) {
            self.queue = scripted
        }

        mutating func nextStep() -> Action {
            calls += 1
            if queue.isEmpty {
                return Action(action: .done, message: "Done")
            }
            return queue.removeFirst()
        }
    }

    // MARK: - Context, correction and ambiguity

    func testAmbiguousRecipientTracksChipsClarifiesAndStopsWithDraft() {
        var context = PlanContext()
        let caps = PlannerCapabilities()
        let contacts = [
            CandidateOption(id: "c1", label: "Andrew Hanly", detail: "ahanly@example.com", kind: .contact),
            CandidateOption(id: "c2", label: "Andrew Park", detail: "apark@example.com", kind: .contact)
        ]

        let first = IntentPlanner.plan("Write it to Andrew", context: &context, capabilities: caps, candidates: contacts)
        guard case .clarify(let request) = first else {
            return XCTFail("Expected clarification for ambiguous recipient, got \(first)")
        }
        XCTAssertEqual(request.question, "Which Andrew? Several contacts match.")
        XCTAssertEqual(request.candidates.count, 2)
        XCTAssertEqual(request.preliminary?.id, "c1")
        XCTAssertTrue(request.removedPreliminary)
        XCTAssertEqual(context.selectionTrail.prefix(3), [
            .populated(contacts[0]),
            .removed(contacts[0]),
            .clarified(question: "Which Andrew? Several contacts match.", candidateIDs: ["c1", "c2"])
        ])

        let second = IntentPlanner.plan("The first one", context: &context, capabilities: caps)
        guard case .holdForReview(let reason, let summary, let plan) = second else {
            return XCTFail("Expected holdForReview draft stop, got \(second)")
        }
        XCTAssertTrue(reason.contains("Andrew Hanly"))
        XCTAssertTrue(summary.contains("ahanly@example.com"))
        XCTAssertTrue(plan.draftOnly)
        XCTAssertEqual(context.referents[.recipient], "Andrew Hanly <ahanly@example.com>")
        XCTAssertNil(context.pendingClarification)
        XCTAssertEqual(context.selectionTrail.last, .stoppedWithDraft(recipient: "Andrew Hanly <ahanly@example.com>"))
    }

    func testNoTheOtherOneWrongTargetCorrectionAndWeakModelGuard() {
        var context = PlanContext()
        let caps = PlannerCapabilities()
        let contacts = [
            CandidateOption(id: "c1", label: "Andrew Hanly", detail: "ahanly@example.com", kind: .contact),
            CandidateOption(id: "c2", label: "Andrew Park", detail: "apark@example.com", kind: .contact)
        ]

        _ = IntentPlanner.plan("Write it to Andrew", context: &context, capabilities: caps, candidates: contacts)
        _ = IntentPlanner.plan("The first one", context: &context, capabilities: caps)

        let correction = IntentPlanner.plan("No, the other one", context: &context, capabilities: caps)
        guard case .revise(let revision) = correction else {
            return XCTFail("Expected wrong-target revision, got \(correction)")
        }
        XCTAssertEqual(revision.kind, .wrongTargetCorrection)
        XCTAssertEqual(revision.rejectedCandidate?.id, "c1")
        XCTAssertEqual(revision.selectedCandidate?.id, "c2")
        XCTAssertEqual(context.referents[.recipient], "Andrew Park <apark@example.com>")
        XCTAssertTrue(context.rejectedLabels.contains("andrew hanly"))

        // Weak model tries to type the rejected recipient anyway; loop guard must catch it.
        var model = WeakModelFixture([
            Action(action: .type, text: "Andrew Hanly"),
            Action(action: .type, text: "Andrew Park")
        ])
        var guardState = PlanLoopGuard(expectedFrontPID: 42, expectedFrontBundle: "com.apple.mail")
        let snapshot = WorkspaceSnapshot(frontPID: 42, frontApp: "Mail", frontBundle: "com.apple.mail")

        let firstVerdict = guardState.evaluate(model.nextStep(), snapshot: snapshot, context: context, capabilities: caps)
        guard case .retry(let reason, _) = firstVerdict else {
            return XCTFail("Expected retry on rejected recipient, got \(firstVerdict)")
        }
        XCTAssertTrue(reason.contains("rejected"))

        let secondVerdict = guardState.evaluate(model.nextStep(), snapshot: snapshot, context: context, capabilities: caps)
        XCTAssertEqual(secondVerdict, .allow(Action(action: .type, text: "Andrew Park")))
    }

    func testRelativeFollowUpAndStoppingCriterionNarrowing() {
        var context = PlanContext()
        context.referents[.targetApp] = "Premiere"
        context.referents[.property] = "scale"
        let caps = PlannerCapabilities()

        let relative = IntentPlanner.plan("Go ten more", context: &context, capabilities: caps)
        guard case .revise(let relRev) = relative else {
            return XCTFail("Expected relative revision, got \(relative)")
        }
        XCTAssertEqual(relRev.kind, .relativeFollowUp)
        XCTAssertEqual(relRev.resolvedReferent, "scale")
        XCTAssertEqual(relRev.updatedConstraints["relativeDelta"], "more ten")

        context.constraints["stoppingCriterion"] = "when he appears"
        let narrowed = IntentPlanner.plan("No, pause it when he’s on stage", context: &context, capabilities: caps)
        guard case .revise(let narrowRev) = narrowed else {
            return XCTFail("Expected criterion narrowing revision, got \(narrowed)")
        }
        XCTAssertEqual(narrowRev.kind, .criterionNarrowing)
        XCTAssertEqual(narrowRev.updatedConstraints["stoppingCriterion"], "when he’s on stage")
        XCTAssertEqual(narrowRev.removedConstraints, ["stoppingCriterion"])
        XCTAssertEqual(context.referents[.stoppingCriterion], "when he’s on stage")
    }

    // MARK: - Redirect around waiting and paint incrementally

    func testRedirectAroundWaitIncrementalStagesDialogInterruptAndIndependentResume() {
        var context = PlanContext()
        context.waitingOn = PendingWait(app: "Game Launcher", reason: "update pending", resumeGoal: "Launch game")
        let caps = PlannerCapabilities()

        let decision = IntentPlanner.plan("I want you to paint Starry Night", context: &context, capabilities: caps)
        guard case .redirectAroundWait(let redirect) = decision else {
            return XCTFail("Expected redirectAroundWait, got \(decision)")
        }
        XCTAssertEqual(redirect.waitingOn.app, "Game Launcher")
        XCTAssertTrue(redirect.backgroundRemainsIndependent)
        XCTAssertEqual(redirect.tool, .canvasPaint)

        guard var plan = context.incrementalPlan else {
            return XCTFail("Expected incremental painting plan")
        }
        XCTAssertEqual(plan.stages.map(\.id), ["fill", "palette", "swirl", "stars", "buildings"])
        XCTAssertEqual(plan.currentStage?.id, "fill")

        // Advance fill -> palette -> swirl
        _ = plan.completeCurrentStage()
        XCTAssertEqual(plan.currentStage?.id, "palette")
        _ = plan.completeCurrentStage()
        XCTAssertEqual(plan.currentStage?.id, "swirl")

        // Palette dialog interrupts brush work
        plan.interruptCurrentStage(reason: "Palette dialog opened")
        XCTAssertEqual(plan.currentStage?.status, .interrupted)
        XCTAssertEqual(plan.completedCount, 2)

        // Resume and finish remaining stages
        let resumed = plan.resumeInterruptedStage()
        XCTAssertEqual(resumed?.id, "swirl")
        XCTAssertEqual(resumed?.status, .active)
        _ = plan.completeCurrentStage()
        _ = plan.completeCurrentStage()
        _ = plan.completeCurrentStage()
        XCTAssertTrue(plan.isComplete)

        // Background launcher becomes ready independently
        let ready = IntentPlanner.markWaitReady(&context)
        XCTAssertEqual(ready?.ready, true)
        XCTAssertEqual(ready?.app, "Game Launcher")
    }

    func testDeniedAccessWithoutScreenOrCanvasTool() {
        var context = PlanContext()
        context.waitingOn = PendingWait(app: "Launcher", reason: "update pending")
        let deniedCaps = PlannerCapabilities(
            hasModel: true,
            usesScreen: false,
            allowActions: false,
            screenPermissionGranted: false,
            accessibilityGranted: false,
            availableTools: [.directApp]
        )

        let decision = IntentPlanner.plan("Paint a night sky in the browser", context: &context, capabilities: deniedCaps)
        guard case .denyAccess(let requirement, let fallback) = decision else {
            return XCTFail("Expected denyAccess, got \(decision)")
        }
        XCTAssertTrue(requirement.contains("Screen Recording"))
        XCTAssertNotNil(fallback)
    }

    // MARK: - From guidance to execution and constraint changes

    func testGuidanceToExecutionAndPartialConstraintPreservation() {
        var context = PlanContext()
        let caps = PlannerCapabilities()

        // 1. Guidance
        let guideDecision = IntentPlanner.plan("Can you show me where to change the chart type?", context: &context, capabilities: caps)
        guard case .guide(let guidePlan) = guideDecision else {
            return XCTFail("Expected guide decision, got \(guideDecision)")
        }
        XCTAssertEqual(guidePlan.mode, .guidance)
        XCTAssertEqual(context.mode, .guidance)
        XCTAssertEqual(context.referents[.targetObject], "chart")

        // Weak model tries to click during guidance mode -> guard downgrades to point
        var loopGuard = PlanLoopGuard(expectedFrontPID: 99, expectedFrontBundle: "com.apple.iWork.Keynote")
        let snap = WorkspaceSnapshot(frontPID: 99, frontApp: "Keynote", frontBundle: "com.apple.iWork.Keynote")
        let guidedVerdict = loopGuard.evaluate(
            Action(action: .click, x: 0.72, y: 0.34),
            snapshot: snap,
            context: context,
            capabilities: caps
        )
        guard case .downgradeToGuidance(let pointAction, _) = guidedVerdict else {
            return XCTFail("Expected downgradeToGuidance in guidance mode, got \(guidedVerdict)")
        }
        XCTAssertEqual(pointAction.action, .point)

        // 2. Shift from guidance to execution
        let execDecision = IntentPlanner.plan(
            "Turn this into a bar chart and move the legend below it.",
            context: &context,
            capabilities: caps
        )
        guard case .execute(let execPlan) = execDecision else {
            return XCTFail("Expected execute decision, got \(execDecision)")
        }
        XCTAssertEqual(execPlan.mode, .execution)
        XCTAssertEqual(execPlan.modeShift, .guidanceToExecution)
        XCTAssertTrue(execPlan.clearGuidanceOverlay)
        XCTAssertEqual(execPlan.constraints, ["chartType": "bar", "legend": "below"])

        // 3. Revise one constraint while preserving the other
        let reviseDecision = IntentPlanner.plan(
            "Keep the bar chart, but put the legend on the right.",
            context: &context,
            capabilities: caps
        )
        guard case .revise(let revision) = reviseDecision else {
            return XCTFail("Expected revise decision, got \(reviseDecision)")
        }
        XCTAssertEqual(revision.kind, .constraintChange)
        XCTAssertEqual(revision.preservedConstraints, ["chartType": "bar"])
        XCTAssertEqual(revision.updatedConstraints, ["legend": "right"])
        XCTAssertEqual(revision.plan.constraints, ["chartType": "bar", "legend": "right"])

        let directive = IntentPlanner.promptDirective(for: context, decision: reviseDecision)
        XCTAssertTrue(directive.contains("chartType=bar"))
        XCTAssertTrue(directive.contains("legend=right"))
    }

    func testDeniedExecutionWhenAccessibilityRevoked() {
        var context = PlanContext()
        let readOnlyCaps = PlannerCapabilities(
            hasModel: true,
            usesScreen: true,
            allowActions: true,
            screenPermissionGranted: true,
            accessibilityGranted: false,
            availableTools: [.vision]
        )

        let decision = IntentPlanner.plan(
            "Turn this into a bar chart and move the legend below it.",
            context: &context,
            capabilities: readOnlyCaps
        )
        guard case .denyAccess(let requirement, let fallback) = decision else {
            return XCTFail("Expected denyAccess without Accessibility, got \(decision)")
        }
        XCTAssertTrue(requirement.contains("Accessibility"))
        XCTAssertEqual(fallback?.mode, .guidance)
    }

    // MARK: - Correct a mishearing and consult a source

    func testMishearingRecoverySourceExtractionAndUnrelatedEditBlock() {
        var context = PlanContext()
        let caps = PlannerCapabilities()
        let launchArticle = SourceCandidate(
            id: "s1",
            title: "Meet Skydive",
            url: "https://example.com/meet-skydive",
            sections: [
                "Overview: Skydive helps you operate desktop apps by voice or text.",
                "Availability: At launch in the EU, Skydive is available to Business Premium seats while Pro access rolls out later."
            ]
        )

        let decision = IntentPlanner.plan(
            "Check Skydive availability in the EU.",
            context: &context,
            capabilities: caps,
            workspaceSummary: "Front app: Paint Canvas",
            availableSources: [launchArticle],
            lastReply: "I sampled too dark a shade and undid the fill."
        )

        guard case .recoverMishearing(let recovery) = decision else {
            return XCTFail("Expected recoverMishearing, got \(decision)")
        }
        XCTAssertTrue(recovery.acknowledgement.contains("I misheard"))
        XCTAssertFalse(recovery.allowWorkspaceEdits)
        XCTAssertEqual(recovery.tool, .browserSearch)
        XCTAssertEqual(recovery.sourceExtraction?.title, "Meet Skydive")
        XCTAssertTrue(recovery.sourceExtraction?.relevantParagraph.contains("EU") == true)
        XCTAssertEqual(recovery.sourceExtraction?.distinctions, ["Business Premium", "Pro"])

        // Weak model tries to edit the active drawing during source lookup -> blocked!
        var loopGuard = PlanLoopGuard()
        let canvasSnap = WorkspaceSnapshot(frontPID: 77, frontApp: "SketchPad", frontBundle: "com.example.sketchpad")
        let editVerdict = loopGuard.evaluate(
            Action(action: .click, x: 0.5, y: 0.5),
            snapshot: canvasSnap,
            context: context,
            capabilities: caps
        )
        guard case .blockUnrelatedEdit(let reason) = editVerdict else {
            return XCTFail("Expected blockUnrelatedEdit on background drawing app, got \(editVerdict)")
        }
        XCTAssertTrue(reason.contains("SketchPad"))

        // Weak model emits an off-topic .done reply -> retry!
        let offTopicVerdict = loopGuard.evaluate(
            Action(action: .done, message: "Undid the dark fill on the canvas."),
            snapshot: canvasSnap,
            context: context,
            capabilities: caps
        )
        guard case .retry(let retryReason, _) = offTopicVerdict else {
            return XCTFail("Expected retry on off-topic .done reply, got \(offTopicVerdict)")
        }
        XCTAssertTrue(retryReason.contains("Skydive availability in the EU"))
    }

    func testAmbiguousSourceLookupClarifiesAndResolves() {
        var context = PlanContext()
        let caps = PlannerCapabilities()
        let sources = [
            SourceCandidate(
                id: "blog",
                title: "Meet Skydive Launch Post",
                url: "https://example.com/launch",
                sections: ["Availability: EU launch covers Business Premium before Pro."]
            ),
            SourceCandidate(
                id: "help",
                title: "Skydive EU Help Center",
                url: "https://example.com/help-eu",
                sections: ["Availability: Regional eligibility in Europe depends on Business Premium or Pro plan."]
            )
        ]

        let first = IntentPlanner.plan(
            "Check Skydive availability in the EU.",
            context: &context,
            capabilities: caps,
            availableSources: sources
        )
        guard case .clarify(let clarification) = first else {
            return XCTFail("Expected source disambiguation, got \(first)")
        }
        XCTAssertEqual(clarification.kind, .source)
        XCTAssertEqual(clarification.candidates.count, 2)

        let second = IntentPlanner.plan("The second one", context: &context, capabilities: caps)
        guard case .execute(let plan) = second else {
            return XCTFail("Expected execute after picking source, got \(second)")
        }
        XCTAssertTrue(plan.readOnlyLookup)
        XCTAssertEqual(plan.referents[.sourceQuery], "Skydive EU Help Center")
    }

    // MARK: - Loop Guards, Retries, Changed Target & Cancellation Deferral

    func testLoopGuardDetectsRepeatedStepsOscillationRetriesAndChangedTarget() {
        var context = PlanContext()
        context.mode = .execution
        let caps = PlannerCapabilities()

        // 1. Repeated unchanged screen attempts (baseline Attempt)
        var repeatGuard = PlanLoopGuard(maxSteps: 10, maxRepeats: 2, maxRetries: 2, expectedFrontPID: 10, expectedFrontBundle: "com.apple.Notes")
        let pixels = [UInt8](repeating: 40, count: 1024)
        let snap = WorkspaceSnapshot(
            frontPID: 10,
            frontApp: "Notes",
            frontBundle: "com.apple.Notes",
            validControlIDs: [1, 2],
            pixels: pixels
        )
        var weak = WeakModelFixture([
            Action(action: .click, x: 0.3, y: 0.4),
            Action(action: .click, x: 0.301, y: 0.4),
            Action(action: .click, x: 0.3, y: 0.401)
        ])
        XCTAssertEqual(repeatGuard.evaluate(weak.nextStep(), snapshot: snap, context: context, capabilities: caps), .allow(Action(action: .click, x: 0.3, y: 0.4)))
        XCTAssertEqual(repeatGuard.evaluate(weak.nextStep(), snapshot: snap, context: context, capabilities: caps), .allow(Action(action: .click, x: 0.301, y: 0.4)))
        guard case .pause(let repeatReason) = repeatGuard.evaluate(weak.nextStep(), snapshot: snap, context: context, capabilities: caps) else {
            return XCTFail("Expected pause on repeated unchanged step")
        }
        XCTAssertTrue(repeatReason.contains("unchanged"))

        // 2. Oscillation A -> B -> A -> B
        var oscGuard = PlanLoopGuard(maxSteps: 10, maxRepeats: 3, maxRetries: 2, expectedFrontPID: 10)
        let noPixelSnap = WorkspaceSnapshot(frontPID: 10, frontApp: "Notes")
        let stepA = Action(action: .click, x: 0.2, y: 0.2)
        let stepB = Action(action: .click, x: 0.8, y: 0.8)
        XCTAssertEqual(oscGuard.evaluate(stepA, snapshot: noPixelSnap, context: context, capabilities: caps), .allow(stepA))
        XCTAssertEqual(oscGuard.evaluate(stepB, snapshot: noPixelSnap, context: context, capabilities: caps), .allow(stepB))
        XCTAssertEqual(oscGuard.evaluate(stepA, snapshot: noPixelSnap, context: context, capabilities: caps), .allow(stepA))
        guard case .pause(let oscReason) = oscGuard.evaluate(stepB, snapshot: noPixelSnap, context: context, capabilities: caps) else {
            return XCTFail("Expected pause on A-B-A-B oscillation")
        }
        XCTAssertTrue(oscReason.contains("alternating"))

        // 3. Invalid control ID retries then pauses
        var retryGuard = PlanLoopGuard(maxSteps: 10, maxRepeats: 2, maxRetries: 2, expectedFrontPID: 10)
        let badControl = Action(action: .click, control: 9)
        guard case .retry = retryGuard.evaluate(badControl, snapshot: snap, context: context, capabilities: caps) else {
            return XCTFail("Expected first retry")
        }
        guard case .retry = retryGuard.evaluate(badControl, snapshot: snap, context: context, capabilities: caps) else {
            return XCTFail("Expected second retry")
        }
        guard case .pause(let retryPause) = retryGuard.evaluate(badControl, snapshot: snap, context: context, capabilities: caps) else {
            return XCTFail("Expected pause after exhausting retries")
        }
        XCTAssertTrue(retryPause.contains("retries"))

        // 4. Changed target window mid-execution
        let movedSnap = WorkspaceSnapshot(frontPID: 55, frontApp: "Safari", frontBundle: "com.apple.Safari")
        guard case .pause(let movedReason) = repeatGuard.evaluate(Action(action: .click, x: 0.5, y: 0.5), snapshot: movedSnap, context: context, capabilities: caps) else {
            return XCTFail("Expected pause when target window changed")
        }
        XCTAssertTrue(movedReason.contains("Safari"))
    }

    func testCancellationIsDeferredToN07AndParallelAssignmentIsPreserved() {
        var context = PlanContext()
        let caps = PlannerCapabilities()

        for command in ["stop", "Cancel.", "disconnect", "stop listening", "never mind"] {
            let decision = IntentPlanner.plan(command, context: &context, capabilities: caps)
            guard case .deferCancellation(let raw) = decision else {
                return XCTFail("Expected deferCancellation for \(command), got \(decision)")
            }
            XCTAssertEqual(raw, command)
        }

        let parallelDecision = IntentPlanner.plan(
            "While you're doing that, turn this into a bar chart",
            context: &context,
            capabilities: caps
        )
        guard case .execute(let plan) = parallelDecision else {
            return XCTFail("Expected execute for parallel assignment, got \(parallelDecision)")
        }
        XCTAssertTrue(plan.parallel)
        XCTAssertEqual(plan.constraints["chartType"], "bar")
    }

    func testThreeWayWrongTargetClarificationMalformedActionRetryAndCapabilityMapping() {
        var context = PlanContext()
        let caps = PlannerCapabilities.from(
            settings: Settings(provider: .chat, endpoint: Provider.chat.endpoint, model: "gpt-test", allowActions: true, screenContext: true),
            screenPermissionGranted: true,
            accessibilityGranted: true
        )
        XCTAssertTrue(caps.canExecuteDesktopActions)
        XCTAssertTrue(caps.availableTools.contains(.vision))

        let denied = PlannerCapabilities.from(
            settings: Settings(provider: .chat, endpoint: Provider.chat.endpoint, model: "gpt-test", allowActions: true, screenContext: true),
            screenPermissionGranted: false,
            accessibilityGranted: false
        )
        XCTAssertFalse(denied.canExecuteDesktopActions)
        XCTAssertFalse(denied.availableTools.contains(.vision))

        let three = [
            CandidateOption(id: "a1", label: "Andrew Hanly", detail: "ahanly@example.com", kind: .contact),
            CandidateOption(id: "a2", label: "Andrew Park", detail: "apark@example.com", kind: .contact),
            CandidateOption(id: "a3", label: "Andrew Patel", detail: "apatel@example.com", kind: .contact)
        ]
        _ = IntentPlanner.plan("Write it to Andrew", context: &context, capabilities: caps, candidates: three)
        let forked = context.forked()
        XCTAssertNil(forked.pendingClarification)

        let narrowed = IntentPlanner.plan("No, the other one", context: &context, capabilities: caps)
        guard case .clarify(let remaining) = narrowed else {
            return XCTFail("Expected re-clarification when 2 candidates remain, got \(narrowed)")
        }
        XCTAssertEqual(remaining.candidates.map(\.id), ["a2", "a3"])

        let chosen = IntentPlanner.plan("Patel", context: &context, capabilities: caps)
        guard case .holdForReview(_, let summary, _) = chosen else {
            return XCTFail("Expected draft holdForReview for Andrew Patel, got \(chosen)")
        }
        XCTAssertTrue(summary.contains("apatel@example.com"))

        // Malformed action from weak model triggers retry then pause.
        var guardState = PlanLoopGuard(maxSteps: 10, maxRepeats: 2, maxRetries: 1)
        let snap = WorkspaceSnapshot(frontPID: 1, frontApp: "Notes")
        let malformed = Action(action: .click, x: 1.5, y: 0.2)
        guard case .retry = guardState.evaluate(malformed, snapshot: snap, context: context, capabilities: caps) else {
            return XCTFail("Expected retry on malformed action")
        }
        guard case .pause = guardState.evaluate(malformed, snapshot: snap, context: context, capabilities: caps) else {
            return XCTFail("Expected pause after exceeding retry limit on malformed action")
        }
    }
}
