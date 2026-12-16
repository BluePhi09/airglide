import AppKit
import SwiftUI
import XCTest
@testable import Airglide

final class MarkPointerProgressTests: XCTestCase {

    // MARK: - Position, drag, snap, multi-display, minimize, quit, conditional feedback

    func testPanelPlacementAnchorsAndMultiDisplayNegativeOrigin() {
        let primary = CGRect(x: 0, y: 25, width: 1440, height: 875)
        let center = PanelPlacement.anchor(for: .topCenter, in: primary)
        XCTAssertEqual(center, CGPoint(x: 720, y: 898))

        let left = PanelPlacement.anchor(for: .topLeft, in: primary, panelWidth: 90, margin: 14)
        XCTAssertEqual(left, CGPoint(x: 59, y: 898))

        let right = PanelPlacement.anchor(for: .topRight, in: primary, panelWidth: 90, margin: 14)
        XCTAssertEqual(right, CGPoint(x: 1381, y: 898))

        // Secondary display with negative x origin.
        let secondary = CGRect(x: -1920, y: 0, width: 1920, height: 1055)
        let secCenter = PanelPlacement.anchor(for: .topCenter, in: secondary)
        XCTAssertEqual(secCenter, CGPoint(x: -960, y: 1053))
        let secLeft = PanelPlacement.anchor(for: .topLeft, in: secondary, panelWidth: 90, margin: 14)
        XCTAssertEqual(secLeft, CGPoint(x: -1861, y: 1053))
    }

    func testPanelDragSnapsToCornersAndClampsToVisibleFrame() {
        let visible = CGRect(x: 0, y: 25, width: 1440, height: 875)
        let start = PanelPlacement.anchor(for: .topCenter, in: visible)

        // Drag far left along top edge -> snaps to topLeft and clamps inside frame.
        let draggedLeft = PanelPlacement.dragged(from: start, translation: CGSize(width: -900, height: -50), in: visible)
        XCTAssertEqual(draggedLeft.dock, .topLeft)
        XCTAssertEqual(draggedLeft.anchor.x, 59)
        XCTAssertEqual(draggedLeft.anchor.y, 898)

        // Drag far right along top edge -> snaps to topRight.
        let draggedRight = PanelPlacement.dragged(from: start, translation: CGSize(width: 900, height: 10), in: visible)
        XCTAssertEqual(draggedRight.dock, .topRight)
        XCTAssertEqual(draggedRight.anchor.x, 1381)
        XCTAssertEqual(draggedRight.anchor.y, 898)

        // Drag back near top center -> snaps to topCenter.
        let backToCenter = PanelPlacement.dragged(from: draggedLeft.anchor, translation: CGSize(width: 650, height: 0), in: visible)
        XCTAssertEqual(backToCenter.dock, .topCenter)
        XCTAssertEqual(backToCenter.anchor, start)

        // Drag down into workspace -> custom placement clamped above bottom edge.
        let custom = PanelPlacement.dragged(from: start, translation: CGSize(width: 200, height: 300), in: visible)
        if case .custom(let rx, let ry) = custom.dock {
            XCTAssertGreaterThan(rx, 0.5)
            XCTAssertLessThan(ry, 0.8)
        } else {
            XCTFail("Expected custom dock when dragged away from top edge")
        }
        XCTAssertEqual(custom.anchor.x, 920)
        XCTAssertEqual(custom.anchor.y, 598)

        // Cursor home tracks moved anchor cleanly.
        let screen = CGRect(x: 0, y: 0, width: 1440, height: 900)
        let home = PanelPlacement.cursorHome(for: draggedRight.anchor, in: screen)
        XCTAssertEqual(home, CGPoint(x: 1412, y: 51))
    }

    @MainActor
    func testFoldAndMinimizePreserveIndependentMicAndTaskState() throws {
        let session = Session(desktop: Desktop(screen: try XCTUnwrap(NSScreen.main)))
        session.launchSettings = Settings()
        session.listening = true
        session.expand()
        session.draft = "Press New Game"
        let worker = session.current
        worker.title = "Play 2048 autonomously"
        worker.progress = "Clicking New Game"

        // Folding keeps draft, listening, and worker task metadata intact.
        session.fold()
        XCTAssertTrue(session.compact)
        XCTAssertTrue(session.listening)
        XCTAssertEqual(worker.draft, "Press New Game")
        XCTAssertEqual(worker.title, "Play 2048 autonomously")
        XCTAssertEqual(worker.progress, "Clicking New Game")

        // Conditional feedback and minimize hooks behave independently.
        let withoutFeedback = ControlActions()
        XCTAssertNil(withoutFeedback.onSendFeedback)

        var minimized = false
        var feedbackTriggered = false
        var quitTriggered = false
        let withHooks = ControlActions(
            onMinimize: { minimized = true },
            onSendFeedback: { feedbackTriggered = true },
            onQuit: { quitTriggered = true },
            dock: .topRight
        )
        XCTAssertNotNil(withHooks.onSendFeedback)
        withHooks.onMinimize?()
        withHooks.onSendFeedback?()
        withHooks.onQuit?()
        XCTAssertTrue(minimized)
        XCTAssertTrue(feedbackTriggered)
        XCTAssertTrue(quitTriggered)
        XCTAssertTrue(session.listening)
    }

    // MARK: - Status, progress, review, retries, error, cancellation

    func testStatusPresentationAcrossLifecycleStates() {
        // Idle folded: no badge.
        let idle = StatusPresentation.resolve(
            workerTitle: "", workerProgress: "", workerRunning: false, workerError: nil,
            sessionStatus: "", selected: true, team: false, folded: true, pending: nil,
            listening: false, speaking: false, synthesizing: false, previewing: false
        )
        XCTAssertEqual(idle.state, .idle)
        XCTAssertFalse(idle.showBadge)
        XCTAssertFalse(idle.showStop)

        // Listening folded: compact status strip with Stop.
        let listening = StatusPresentation.resolve(
            workerTitle: "", workerProgress: "", workerRunning: false, workerError: nil,
            sessionStatus: "", selected: true, team: false, folded: true, pending: nil,
            listening: true, speaking: false, synthesizing: false, previewing: false
        )
        XCTAssertEqual(listening.state, .listening)
        XCTAssertEqual(listening.caption, "Listening")
        XCTAssertTrue(listening.showBadge)
        XCTAssertTrue(listening.showStop)

        // Single-worker active task with title and progress (no dangling separators).
        let workingBoth = StatusPresentation.resolve(
            workerTitle: "Play 2048 autonomously", workerProgress: "Press New Game",
            workerRunning: true, workerError: nil, sessionStatus: "",
            selected: true, team: false, folded: true, pending: nil,
            listening: true, speaking: false, synthesizing: false, previewing: false
        )
        XCTAssertEqual(workingBoth.state, .working)
        XCTAssertEqual(workingBoth.caption, "Press New Game · Play 2048 autonomously")
        XCTAssertTrue(workingBoth.showBadge)
        XCTAssertTrue(workingBoth.showStop)

        // Single-worker active task with title only (no leading " · ").
        let workingTitleOnly = StatusPresentation.resolve(
            workerTitle: "Build the Swiss clock", workerProgress: "",
            workerRunning: true, workerError: nil, sessionStatus: "",
            selected: true, team: true, folded: true, pending: nil,
            listening: false, speaking: false, synthesizing: false, previewing: false
        )
        XCTAssertEqual(workingTitleOnly.caption, "Build the Swiss clock")

        // Expanded composer while worker is running still shows task progress badge.
        let workingExpanded = StatusPresentation.resolve(
            workerTitle: "Play 2048 autonomously", workerProgress: "",
            workerRunning: true, workerError: nil, sessionStatus: "",
            selected: true, team: false, folded: false, pending: nil,
            listening: false, speaking: false, synthesizing: false, previewing: false
        )
        XCTAssertTrue(workingExpanded.showBadge)
        XCTAssertTrue(workingExpanded.showStop)

        // Retrying / connection stall status.
        let retrying = StatusPresentation.resolve(
            workerTitle: "Paint Starry Night", workerProgress: "",
            workerRunning: true, workerError: nil, sessionStatus: "Reconnecting…",
            selected: true, team: false, folded: true, pending: nil,
            listening: false, speaking: false, synthesizing: false, previewing: false
        )
        XCTAssertEqual(retrying.state, .retrying)
        XCTAssertEqual(retrying.caption, "Reconnecting…")

        // Review / consequential action check takes priority over running.
        let pending = Action(action: .click, x: 0.42, y: 0.65, message: "Click Send")
        let review = StatusPresentation.resolve(
            workerTitle: "Draft email", workerProgress: "Confirming",
            workerRunning: true, workerError: nil, sessionStatus: "Working",
            selected: true, team: false, folded: true, pending: pending,
            listening: true, speaking: false, synthesizing: false, previewing: false
        )
        XCTAssertEqual(review.state, .review)
        XCTAssertTrue(review.showReview)
        XCTAssertTrue(review.showStop)
        XCTAssertFalse(review.showDismiss)
        XCTAssertEqual(review.reviewHeading, "Click Send")
        XCTAssertEqual(review.reviewTarget, "Target 42% across · 65% down")

        // Denied access / error state shows error and Dismiss button.
        let denied = StatusPresentation.resolve(
            workerTitle: "Open Notes", workerProgress: "",
            workerRunning: false, workerError: "Accessibility access is required.",
            sessionStatus: "", selected: true, team: false, folded: true, pending: nil,
            listening: false, speaking: false, synthesizing: false, previewing: false
        )
        XCTAssertEqual(denied.state, .error)
        XCTAssertEqual(denied.caption, "Accessibility access is required.")
        XCTAssertTrue(denied.showDismiss)
        XCTAssertFalse(denied.showStop)
    }

    // MARK: - Independent pointers, changed targets, Flight geometry

    func testFlightBoundsDegenerateDurationAndLongSettledElapsed() {
        let shortFlight = Flight(origin: CGPoint(x: 100, y: 100), target: CGPoint(x: 500, y: 400), duration: 0)
        XCTAssertGreaterThan(shortFlight.safeDuration, 0)
        XCTAssertEqual(shortFlight.progress(at: 0.01, reduceMotion: false), 1)
        XCTAssertEqual(shortFlight.point(-0.5), shortFlight.origin)
        XCTAssertEqual(shortFlight.point(1.5), shortFlight.target)

        // Long duration flight still settles completely at settledElapsed.
        let longFlight = Flight(origin: CGPoint(x: 50, y: 50), target: CGPoint(x: 900, y: 700), duration: 1.4, click: true, callout: "New Game", workerLabel: "2048")
        XCTAssertEqual(longFlight.progress(at: longFlight.settledElapsed, reduceMotion: false), 1)
        XCTAssertEqual(longFlight.pulse(at: longFlight.settledElapsed, reduceMotion: false), 1)
        XCTAssertEqual(longFlight.reveal(at: longFlight.settledElapsed, reduceMotion: false), 1)
        XCTAssertEqual(longFlight.fade(at: longFlight.settledElapsed, reduceMotion: false), 1)
        XCTAssertEqual(longFlight.workerLabel, "2048")

        // Reduce motion snaps immediately even at elapsed == 0.
        XCTAssertEqual(longFlight.progress(at: 0, reduceMotion: true), 1)
        XCTAssertEqual(longFlight.pulse(at: 0, reduceMotion: true), 1)
        XCTAssertEqual(longFlight.reveal(at: 0, reduceMotion: true), 1)
        XCTAssertEqual(longFlight.fade(at: 0, reduceMotion: true), 1)
    }

    func testCalloutLayoutStaysInsideScreenBoundsAtAllCorners() {
        let bounds = CGSize(width: 1280, height: 800)
        let noteSize = CGSize(width: 268, height: 84)
        let corners = [
            CGPoint(x: 10, y: 10),
            CGPoint(x: 1270, y: 10),
            CGPoint(x: 10, y: 790),
            CGPoint(x: 1270, y: 790)
        ]
        for corner in corners {
            let layout = FlightGeometry.calloutLayout(for: corner, in: bounds, noteSize: noteSize)
            XCTAssertGreaterThanOrEqual(layout.noteCenter.x - noteSize.width / 2, 0)
            XCTAssertLessThanOrEqual(layout.noteCenter.x + noteSize.width / 2, bounds.width)
            XCTAssertGreaterThanOrEqual(layout.noteCenter.y - noteSize.height / 2, 0)
            XCTAssertLessThanOrEqual(layout.noteCenter.y + noteSize.height / 2, bounds.height)
        }
    }

    @MainActor
    func testIndependentWorkerPointersAndChangedTarget() {
        let first = Worker()
        let second = Worker()
        let size = CGSize(width: 1440, height: 900)

        first.fly(Action(action: .click, x: 0.25, y: 0.30, message: "New Game"), in: size)
        second.fly(Action(action: .point, x: 0.75, y: 0.60, message: "Clock hand"), in: size)

        XCTAssertEqual(first.flight?.target, CGPoint(x: 360, y: 270))
        XCTAssertEqual(second.flight?.target, CGPoint(x: 1080, y: 540))
        XCTAssertEqual(first.flight?.click, true)
        XCTAssertEqual(second.flight?.callout, "Clock hand")

        // Changed target on first worker starts from previous target and leaves second untouched.
        first.fly(Action(action: .click, x: 0.50, y: 0.50), in: size)
        XCTAssertEqual(first.flight?.origin, CGPoint(x: 360, y: 270))
        XCTAssertEqual(first.flight?.target, CGPoint(x: 720, y: 450))
        XCTAssertEqual(second.flight?.target, CGPoint(x: 1080, y: 540))

        // Cancelling first worker clears only its cursor.
        first.cancel()
        XCTAssertNil(first.flight)
        XCTAssertNotNil(second.flight)
    }

    // MARK: - Frame pacing, smooth state transitions & Reduce Motion

    func testMarkClockMonotonicPhaseStallClampingAndReduceMotion() {
        var clock = MarkClock(initialPhase: 1.0)
        var t = Date(timeIntervalSinceReferenceDate: 1000)
        clock.advance(to: t, state: .idle, rawLevel: 0, reduceMotion: false)

        // 60 fps steady pacing with active mic level and state transitions.
        let states: [MarkState] = [.idle, .listening, .working, .review, .retrying, .speaking, .idle]
        var previousPhase = clock.phase
        for (idx, state) in states.enumerated() {
            for frame in 0..<15 {
                t = t.addingTimeInterval(1.0 / 60.0)
                let mic = state == .listening ? Double(frame % 5) * 0.2 : 0.0
                clock.advance(to: t, state: state, rawLevel: mic, reduceMotion: false)
                XCTAssertGreaterThanOrEqual(clock.phase, previousPhase, "Phase must remain monotonic across state \(idx)")
                previousPhase = clock.phase
            }
        }
        XCTAssertEqual(clock.metrics.droppedFrames, 0)
        XCTAssertLessThan(clock.metrics.averageDelta, 0.02)

        // Simulate a 450 ms main-thread stall during model/mic work: step must be clamped to maxStep (50 ms).
        let beforeStall = clock.phase
        t = t.addingTimeInterval(0.45)
        clock.advance(to: t, state: .working, rawLevel: 0.9, reduceMotion: false)
        let maxPhaseJump = MarkClock.maxStep * MarkState.working.angularVelocity + 1e-9
        XCTAssertLessThanOrEqual(clock.phase - beforeStall, maxPhaseJump)
        XCTAssertEqual(clock.metrics.droppedFrames, 1)

        // Reduce motion freezes phase and snaps to static state activity.
        let frozenPhase = clock.phase
        t = t.addingTimeInterval(0.5)
        clock.advance(to: t, state: .working, rawLevel: 1.0, reduceMotion: true)
        XCTAssertEqual(clock.phase, frozenPhase)
        XCTAssertEqual(clock.smoothedLevel, 0)
        XCTAssertEqual(clock.smoothedActivity, MarkState.working.reduceMotionActivity)
    }

    // MARK: - Baseline SwiftUI signatures & rendering

    @MainActor
    func testControlsAndMotionBaselineSignaturesRenderCleanly() throws {
        let session = Session(desktop: Desktop(screen: try XCTUnwrap(NSScreen.main)))
        let worker = session.current

        // Baseline 3-argument trailing-closure signature must compile and host cleanly.
        let baselineControls = Controls(session: session, worker: worker) { _ in }
        let host1 = NSHostingView(rootView: baselineControls)
        host1.layoutSubtreeIfNeeded()

        // Extended actions signature must compile and host cleanly.
        let extendedControls = Controls(session: session, worker: worker, actions: ControlActions(dock: .topLeft)) { _ in }
        let host2 = NSHostingView(rootView: extendedControls)
        host2.layoutSubtreeIfNeeded()

        // Menu image renders as a template NSImage.
        let menuIcon = try XCTUnwrap(GlideMark.menuImage())
        XCTAssertTrue(menuIcon.isTemplate)
        XCTAssertGreaterThan(menuIcon.size.width, 0)

        // Flight views host cleanly.
        let flight = Flight(origin: .zero, target: CGPoint(x: 200, y: 150), click: true, callout: "Target", workerLabel: "W1")
        let host3 = NSHostingView(rootView: AnimatedFlight(flight: flight).frame(width: 400, height: 300))
        host3.layoutSubtreeIfNeeded()
    }
}
