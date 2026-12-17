import XCTest
import os
@testable import Airglide

@MainActor
private final class MockHumanInputProbe: HumanInputProbe, @unchecked Sendable {
    var pointer: CGPoint? = CGPoint(x: 100, y: 100)
    var idleSeconds: Double? = 10.0

    func currentPointerLocation() -> CGPoint? { pointer }
    func secondsSinceLastHardwareInput() -> Double? { idleSeconds }
}

@MainActor
private final class MockDesktopDriver: DesktopDriver, @unchecked Sendable {
    enum RecordedEvent: Equatable {
        case move(CGPoint)
        case click(CGPoint, MouseButton, Int, KeyModifiers)
        case mouseDown(CGPoint, MouseButton, KeyModifiers)
        case mouseDrag(CGPoint, MouseButton)
        case mouseUp(CGPoint, MouseButton, KeyModifiers)
        case scroll(CGPoint, Int, Int)
        case keyDown(CGKeyCode, KeyModifiers, [UniChar])
        case keyUp(CGKeyCode, KeyModifiers, [UniChar])
        case axInsert(String, pid_t)
    }

    var accessibilityTrusted = true
    private let screenCaptureLock = OSAllocatedUnfairLock(initialState: true)
    var screenCaptureAuthorized: Bool {
        get { screenCaptureLock.withLock { $0 } }
        set { screenCaptureLock.withLock { $0 = newValue } }
    }
    var bounds = CGRect(x: 0, y: 0, width: 1280, height: 800)
    var frontPID: pid_t? = 4242
    var pointer: CGPoint? = CGPoint(x: 640, y: 400)
    var visibleWindowPIDs: Set<pid_t> = [4242]
    var visibleWindowIDs: Set<CGWindowID> = [101]
    var allowHit = true
    var axWritable = true
    var frames: [[UInt8]] = [Array(repeating: 40, count: 128 * 80)]
    var frameIndex = 0
    /// Whole captures, each with a picture encoded, and thumbnail-only observation samples.
    var fullCaptures = 0
    var thumbnailSamples = 0
    private let samplerLock = OSAllocatedUnfairLock(initialState: 0)
    /// How many observations asked for a sampler.
    nonisolated var samplerRequests: Int { samplerLock.withLock { $0 } }
    var events: [RecordedEvent] = []
    var onEvent: ((RecordedEvent) -> Void)?
    /// The app with the keyboard, which a panel of another app can hold while the front app stays in front.
    var keyboardPID: pid_t? = 4242
    /// Whether the app takes the keyboard when asked to come to the front.
    var takesKeyboard = true
    var broughtToFront: [pid_t] = []
    /// What Accessibility tells of the app's windows, one entry per read; the last one stays.
    var shapes: [WindowShape?] = []
    var shapeReads = 0

    func keyboardFocusPID() -> pid_t? { keyboardPID }
    func bringToFront(pid: pid_t) {
        broughtToFront.append(pid)
        if takesKeyboard {
            keyboardPID = pid
            frontPID = pid
        }
    }
    func appName(pid: pid_t) -> String? { "Safari" }
    func windowShape(pid: pid_t) -> WindowShape? {
        defer { shapeReads += 1 }
        guard !shapes.isEmpty else { return nil }
        return shapes[min(shapeReads, shapes.count - 1)]
    }

    func isAccessibilityTrusted() -> Bool { accessibilityTrusted }
    nonisolated func isScreenCaptureAuthorized() -> Bool {
        screenCaptureLock.withLock { $0 }
    }
    func displayBounds(for id: CGDirectDisplayID) -> CGRect { bounds }
    func frontmostPID() -> pid_t? { frontPID }
    func currentPointerLocation() -> CGPoint? { pointer }

    func hasVisibleWindow(pid: pid_t, windowID: CGWindowID?, in bounds: CGRect) -> Bool {
        guard visibleWindowPIDs.contains(pid) else { return false }
        if let windowID { return visibleWindowIDs.contains(windowID) }
        return true
    }

    func verifyHit(_ point: CGPoint, pid: pid_t) throws {
        guard allowHit else {
            throw UserIssue("The pointer is outside the focused window. Bring the intended app forward.")
        }
    }

    nonisolated func captureScreen(displayID: CGDirectDisplayID, expectedBounds: CGRect) async throws -> (jpeg: Data, pixels: [UInt8]) {
        try await MainActor.run {
            guard screenCaptureAuthorized else {
                throw UserIssue("Allow Screen Recording in System Settings, then reopen Airglide.")
            }
            guard bounds == expectedBounds else {
                throw UserIssue("Display changed. Reopen Airglide.")
            }
            fullCaptures += 1
            return (Data([0xFF, 0xD8, 0xFF, 0xD9]), nextFrame())
        }
    }

    nonisolated func observationSampler(displayID: CGDirectDisplayID, expectedBounds: CGRect) -> ObservationSampler {
        samplerLock.withLock { $0 += 1 }
        return { [self] in
            try await MainActor.run {
                guard bounds == expectedBounds else {
                    throw UserIssue("Display changed. Reopen Airglide.")
                }
                thumbnailSamples += 1
                return nextFrame()
            }
        }
    }

    private func nextFrame() -> [UInt8] {
        let pixels = frames[min(frameIndex, frames.count - 1)]
        if frameIndex + 1 < frames.count {
            frameIndex += 1
        }
        return pixels
    }

    private func record(_ event: RecordedEvent) {
        events.append(event)
        onEvent?(event)
    }

    func postMouseMove(to point: CGPoint) throws {
        pointer = point
        record(.move(point))
    }

    func postMouseClick(at point: CGPoint, button: MouseButton, clicks: Int, modifiers: KeyModifiers) throws {
        pointer = point
        record(.click(point, button, clicks, modifiers))
    }

    func postMouseDown(at point: CGPoint, button: MouseButton, modifiers: KeyModifiers) throws {
        pointer = point
        record(.mouseDown(point, button, modifiers))
    }

    func postMouseDrag(to point: CGPoint, button: MouseButton) throws {
        pointer = point
        record(.mouseDrag(point, button))
    }

    func postMouseUp(at point: CGPoint, button: MouseButton, modifiers: KeyModifiers) throws {
        pointer = point
        record(.mouseUp(point, button, modifiers))
    }

    func postScroll(at point: CGPoint, deltaY: Int, deltaX: Int) throws {
        record(.scroll(point, deltaY, deltaX))
    }

    func postKeyDown(code: CGKeyCode, modifiers: KeyModifiers, units: [UniChar]) throws {
        record(.keyDown(code, modifiers, units))
    }

    func postKeyUp(code: CGKeyCode, modifiers: KeyModifiers, units: [UniChar]) throws {
        record(.keyUp(code, modifiers, units))
    }

    func insertAXText(_ text: String, into pid: pid_t) throws -> Bool {
        if axWritable {
            record(.axInsert(text, pid))
            return true
        }
        return false
    }
}

final class ActionExecutionTests: XCTestCase {
    private let testBounds = CGRect(x: 0, y: 0, width: 1280, height: 800)

    private func blankFrame(_ value: UInt8 = 40) -> [UInt8] {
        [UInt8](repeating: value, count: 128 * 80)
    }

    private func paintRect(in frame: inout [UInt8], x: Int, y: Int, w: Int, h: Int, value: UInt8) {
        for py in max(0, y)..<min(80, y + h) {
            for px in max(0, x)..<min(128, x + w) {
                frame[py * 128 + px] = value
            }
        }
    }

    @MainActor
    func testScreenshotTakenWhileSpeakingIsSentWhenTheScreenStillLooksTheSame() async throws {
        let driver = MockDesktopDriver()
        driver.frames = [blankFrame(40), blankFrame(40)]
        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)
        let ahead = try await desktop.screenshotAhead()
        XCTAssertEqual(driver.fullCaptures, 1)
        let shot = try await desktop.screenshot(since: ahead)
        XCTAssertTrue(shot.reused)
        XCTAssertEqual(shot.jpeg, ahead.jpeg)
        XCTAssertEqual(driver.fullCaptures, 2, "One capture tells whether the screen changed.")
    }

    @MainActor
    func testScreenshotTakenWhileSpeakingIsReplacedWhenTheScreenChanged() async throws {
        let driver = MockDesktopDriver()
        var changed = blankFrame(40)
        paintRect(in: &changed, x: 10, y: 10, w: 4, h: 2, value: 200)
        driver.frames = [blankFrame(40), changed]
        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)
        let ahead = try await desktop.screenshotAhead()
        let shot = try await desktop.screenshot(since: ahead)
        XCTAssertFalse(shot.reused, "Eight changed pixels of the thumbnail are a changed screen.")
        XCTAssertEqual(shot.pixels, changed)
        XCTAssertEqual(driver.fullCaptures, 2, "The capture that told them apart is the one sent.")
    }

    @MainActor
    func testScreenshotTakenForAnotherDisplayIsNeverSent() async throws {
        let driver = MockDesktopDriver()
        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)
        let elsewhere = ScreenAhead(jpeg: Data([0xFF, 0xD8, 0x00]), pixels: blankFrame(40), display: 2, bounds: testBounds)
        let shot = try await desktop.screenshot(since: elsewhere)
        XCTAssertFalse(shot.reused)
        XCTAssertNotEqual(shot.jpeg, elsewhere.jpeg)
        let none = try await desktop.screenshot(since: nil)
        XCTAssertFalse(none.reused)
    }

    func testOnlyAnUnchangedThumbnailLooksTheSame() {
        let ahead = ScreenAhead(jpeg: Data([1]), pixels: blankFrame(40), display: 1, bounds: testBounds)
        XCTAssertTrue(ahead.looksTheSame(as: blankFrame(40)))
        XCTAssertTrue(ahead.looksTheSame(as: blankFrame(52)), "A change within the threshold of 12 is noise.")
        var one = blankFrame(40)
        one[500] = 53
        XCTAssertFalse(ahead.looksTheSame(as: one), "One pixel past the threshold is a change.")
        XCTAssertFalse(ahead.looksTheSame(as: []))
        XCTAssertFalse(ScreenAhead(jpeg: Data([1]), pixels: [], display: 1, bounds: testBounds).looksTheSame(as: []))
    }

    func testInputValidationAndKeyMapping() throws {
        XCTAssertEqual(DesktopKeyCode.code(for: "left"), 123)
        XCTAssertEqual(DesktopKeyCode.code(for: "W"), 13)
        XCTAssertEqual(DesktopKeyCode.code(for: " q "), 12)
        XCTAssertNil(DesktopKeyCode.code(for: "command"))

        _ = try DesktopInput.move(to: CGPoint(x: 0.5, y: 0.5), steps: 4).validated()
        _ = try DesktopInput.click(at: CGPoint(x: 0.25, y: 0.75), button: .right, clicks: 2, modifiers: [.command]).validated()
        _ = try DesktopInput.scroll(at: CGPoint(x: 0.5, y: 0.5), deltaY: -120, deltaX: 20, steps: 3).validated()
        _ = try DesktopInput.drag(path: [CGPoint(x: 0.1, y: 0.1), CGPoint(x: 0.8, y: 0.8)]).validated()
        _ = try DesktopInput.key(name: "w", modifiers: [.command]).validated()
        _ = try DesktopInput.keyHold(name: "w", duration: .milliseconds(50)).validated()
        _ = try DesktopInput.type(text: "hello").validated()

        let bridged = try DesktopInput(action: Action(action: .click, x: 0.3, y: 0.4))
        XCTAssertEqual(bridged, .click(at: CGPoint(x: 0.3, y: 0.4)))

        XCTAssertThrowsError(try DesktopInput.move(to: CGPoint(x: -0.1, y: 0.5)).validated())
        XCTAssertThrowsError(try DesktopInput.move(to: CGPoint(x: 0.5, y: 0.5), steps: 0).validated())
        XCTAssertThrowsError(try DesktopInput.click(at: CGPoint(x: 0.5, y: 0.5), clicks: 4).validated())
        XCTAssertThrowsError(try DesktopInput.scroll(at: CGPoint(x: 0.5, y: 0.5), deltaY: 0, deltaX: 0).validated())
        XCTAssertThrowsError(try DesktopInput.scroll(at: CGPoint(x: 0.5, y: 0.5), deltaY: 3000).validated())
        XCTAssertThrowsError(try DesktopInput.drag(path: [CGPoint(x: 0.2, y: 0.2)]).validated())
        XCTAssertThrowsError(try DesktopInput.key(name: "unknown_key").validated())
        XCTAssertThrowsError(try DesktopInput.keyHold(name: "w", duration: .milliseconds(5)).validated())
        XCTAssertThrowsError(try DesktopInput.keyHold(name: "w", duration: .seconds(5)).validated())
        XCTAssertThrowsError(try DesktopInput.type(text: "").validated())
        XCTAssertThrowsError(try DesktopInput.type(text: "line1\nline2").validated())
        XCTAssertThrowsError(try DesktopInput(action: Action(action: .click, control: 1)))
    }

    @MainActor
    func testDeniedAccessAccessibilityAndScreenCapture() async throws {
        let driver = MockDesktopDriver()
        driver.accessibilityTrusted = false
        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)

        XCTAssertThrowsError(try desktop.perform(Action(action: .key, text: "left"), for: 4242))
        do {
            try await desktop.perform(.click(at: CGPoint(x: 0.5, y: 0.5)), for: 4242)
            XCTFail("Expected Accessibility denial error")
        } catch {
            XCTAssertTrue(error.localizedDescription.contains("Accessibility"))
        }
        XCTAssertTrue(driver.events.isEmpty)

        driver.accessibilityTrusted = true
        driver.screenCaptureAuthorized = false
        do {
            _ = try await desktop.screenshot()
            XCTFail("Expected Screen Recording denial error")
        } catch {
            XCTAssertTrue(error.localizedDescription.contains("Screen Recording"))
        }
    }

    @MainActor
    func testChangedTargetDisplayAndFrontmostApp() async throws {
        let driver = MockDesktopDriver()
        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)

        driver.frontPID = 9999
        XCTAssertThrowsError(try desktop.perform(Action(action: .key, text: "return"), for: 4242))
        XCTAssertTrue(driver.events.isEmpty)

        driver.frontPID = 4242
        driver.bounds = CGRect(x: 0, y: 0, width: 1920, height: 1080)
        XCTAssertThrowsError(try desktop.perform(Action(action: .key, text: "return"), for: 4242))

        driver.bounds = testBounds
        driver.allowHit = false
        do {
            try await desktop.perform(.click(at: CGPoint(x: 0.5, y: 0.5)), for: 4242)
            XCTFail("Expected verifyHit failure")
        } catch {
            XCTAssertTrue(error.localizedDescription.contains("outside the focused window"))
        }

        // Frontmost PID switches mid-character typing fallback
        driver.allowHit = true
        driver.axWritable = false
        var keyCount = 0
        driver.onEvent = { event in
            if case .keyUp = event {
                keyCount += 1
                if keyCount == 2 {
                    driver.frontPID = 7777
                }
            }
        }
        do {
            try await desktop.perform(.type(text: "abcdef"), for: 4242)
            XCTFail("Expected typing to abort when active app changed")
        } catch {
            XCTAssertTrue(error.localizedDescription.contains("active app changed"))
            XCTAssertEqual(keyCount, 2)
        }
    }

    @MainActor
    func testPreciseMovementScrollDragAndKeyHold() async throws {
        let driver = MockDesktopDriver()
        driver.pointer = CGPoint(x: 0, y: 0)
        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)

        try await desktop.perform(.move(to: CGPoint(x: 0.5, y: 0.5), steps: 4), for: 4242)
        let movePoints = driver.events.compactMap { event -> CGPoint? in
            if case .move(let p) = event { return p }
            return nil
        }
        XCTAssertEqual(movePoints.count, 4)
        XCTAssertEqual(movePoints.last, CGPoint(x: 640, y: 400))

        driver.events.removeAll()
        try await desktop.perform(.scroll(at: CGPoint(x: 0.5, y: 0.5), deltaY: -103, deltaX: 11, steps: 3), for: 4242)
        let scrollEvents = driver.events.compactMap { event -> (Int, Int)? in
            if case .scroll(_, let dy, let dx) = event { return (dy, dx) }
            return nil
        }
        XCTAssertEqual(scrollEvents.count, 3)
        XCTAssertEqual(scrollEvents.reduce(0) { $0 + $1.0 }, -103)
        XCTAssertEqual(scrollEvents.reduce(0) { $0 + $1.1 }, 11)

        driver.events.removeAll()
        let path = [CGPoint(x: 0.1, y: 0.2), CGPoint(x: 0.4, y: 0.5), CGPoint(x: 0.7, y: 0.8)]
        try await desktop.perform(.drag(path: path, button: .left, stepInterval: .milliseconds(2)), for: 4242)
        XCTAssertEqual(driver.events.count, 4)
        if case .mouseDown(let p0, .left, []) = driver.events[0] {
            XCTAssertEqual(p0, desktop.globalPoint(for: path[0]))
        } else { XCTFail("Expected mouseDown") }
        if case .mouseDrag(let p1, .left) = driver.events[1] {
            XCTAssertEqual(p1, desktop.globalPoint(for: path[1]))
        } else { XCTFail("Expected mouseDrag 1") }
        if case .mouseDrag(let p2, .left) = driver.events[2] {
            XCTAssertEqual(p2, desktop.globalPoint(for: path[2]))
        } else { XCTFail("Expected mouseDrag 2") }
        if case .mouseUp(let pEnd, .left, []) = driver.events[3] {
            XCTAssertEqual(pEnd, desktop.globalPoint(for: path[2]))
        } else { XCTFail("Expected mouseUp") }

        driver.events.removeAll()
        try await desktop.perform(.keyHold(name: "w", modifiers: [.shift], duration: .milliseconds(35)), for: 4242)
        XCTAssertEqual(driver.events, [
            .keyDown(13, [.shift], []),
            .keyUp(13, [.shift], [])
        ])
    }

    @MainActor
    func testCancellationMidDragAndKeyHoldReleasesInput() async throws {
        let driver = MockDesktopDriver()
        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)

        let dragPath = (0..<10).map { CGPoint(x: 0.1 + Double($0) * 0.08, y: 0.5) }
        let dragTask = Task { @MainActor in
            try await desktop.perform(.drag(path: dragPath, stepInterval: .milliseconds(25)), for: 4242)
        }
        try await Task.sleep(for: .milliseconds(40))
        dragTask.cancel()
        do {
            try await dragTask.value
            XCTFail("Expected drag cancellation")
        } catch is CancellationError {}
        XCTAssertTrue(driver.events.contains(where: { if case .mouseDown = $0 { return true }; return false }))
        if case .mouseUp = driver.events.last {
            // Released cleanly
        } else {
            XCTFail("Expected mouseUp to be posted on drag cancellation")
        }

        driver.events.removeAll()
        let holdTask = Task { @MainActor in
            try await desktop.perform(.keyHold(name: "w", duration: .milliseconds(400)), for: 4242)
        }
        try await Task.sleep(for: .milliseconds(40))
        holdTask.cancel()
        do {
            try await holdTask.value
            XCTFail("Expected keyHold cancellation")
        } catch is CancellationError {}
        XCTAssertEqual(driver.events, [.keyDown(13, [], []), .keyUp(13, [], [])])
    }

    @MainActor
    func testRetriesAndConsequentialSafety() async throws {
        let driver = MockDesktopDriver()
        let base = blankFrame(40)
        var changed = base
        paintRect(in: &changed, x: 20, y: 20, w: 30, h: 30, value: 200)
        driver.frames = [base, base, changed]
        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)

        let fastPolicy = ObservationPolicy(
            timeout: .milliseconds(30),
            pollInterval: .milliseconds(15),
            pixelThreshold: 12,
            minChangedFraction: 0.01,
            focusRegion: nil,
            minRegionChangedFraction: 0.05,
            expectWindowDisappearance: false,
            targetWindowID: nil
        )

        // Consequential click must NOT retry by default even when maxAttempts = 3
        driver.frames = [base, base, base, base]
        driver.frameIndex = 0
        let clickResult = try await desktop.executeAndObserve(
            .click(at: CGPoint(x: 0.5, y: 0.5)),
            for: 4242,
            baseline: base,
            policy: fastPolicy,
            retry: .safe(maxAttempts: 3, retryDelay: .milliseconds(5))
        )
        XCTAssertEqual(clickResult.attempts, 1)
        XCTAssertEqual(clickResult.observation.outcome, .stalled)

        // Non-consequential move retries and succeeds when screen changes on attempt 2
        driver.events.removeAll()
        driver.frames = [base, base, base, changed]
        driver.frameIndex = 0
        var moveCount = 0
        driver.onEvent = { event in
            if case .move = event {
                moveCount += 1
                if moveCount == 2 {
                    driver.frames = [changed]
                    driver.frameIndex = 0
                }
            }
        }
        let moveResult = try await desktop.executeAndObserve(
            .move(to: CGPoint(x: 0.25, y: 0.3)),
            for: 4242,
            baseline: base,
            policy: fastPolicy,
            retry: .safe(maxAttempts: 3, retryDelay: .milliseconds(5))
        )
        XCTAssertEqual(moveResult.attempts, 2)
        XCTAssertEqual(moveResult.observation.outcome, .changed)
        XCTAssertTrue(moveResult.observation.changed)
    }

    func testPixelDiffWholeFrameAndLocalizedRegion() {
        let before = blankFrame(50)
        var after = before
        // Change a tiny 6x6 block (36 pixels out of 10,240 = 0.35% < 0.5% whole-frame threshold)
        paintRect(in: &after, x: 60, y: 36, w: 6, h: 6, value: 210)
        let region = CGRect(x: 0.45, y: 0.42, width: 0.10, height: 0.12)
        let diff = Desktop.pixelDiff(before: before, after: after, region: region)
        XCTAssertEqual(diff.changedPixels, 36)
        XCTAssertLessThan(diff.ratio, 0.005)
        XCTAssertGreaterThan(diff.regionRatio ?? 0, 0.20)
    }

    @MainActor
    func testHumanTakeoverAndHandoff() async throws {
        let probe = MockHumanInputProbe()
        var clock = ContinuousClock.now
        let monitor = HumanTakeoverMonitor(
            probe: probe,
            pointerTolerance: 16,
            syntheticGraceWindow: .milliseconds(45),
            yieldCooldown: .milliseconds(500),
            now: { clock }
        )

        // Synthetic pointer movement does not trigger takeover
        monitor.recordSyntheticPointer(at: CGPoint(x: 200, y: 200))
        probe.pointer = CGPoint(x: 205, y: 204)
        probe.idleSeconds = 0.01 // inside synthetic grace window
        XCTAssertNil(monitor.checkTakeover(expectedFrontPID: 4242, currentFrontPID: 4242))

        // Human moves pointer far away
        clock += .milliseconds(100)
        probe.idleSeconds = 5.0
        probe.pointer = CGPoint(x: 450, y: 200)
        let moveEvent = monitor.checkTakeover(expectedFrontPID: 4242, currentFrontPID: 4242)
        XCTAssertEqual(moveEvent?.kind, .pointerMoved)
        XCTAssertTrue(monitor.isHumanInControl)
        XCTAssertThrowsError(try monitor.ensureAssistantControl(expectedFrontPID: 4242, currentFrontPID: 4242))

        // After cooldown expires and pointer is re-synced, hardware input triggers takeover
        clock += .milliseconds(600)
        monitor.resumeAssistantControl()
        clock += .milliseconds(100)
        probe.idleSeconds = 0.02
        let hwEvent = monitor.checkTakeover(expectedFrontPID: 4242, currentFrontPID: 4242)
        XCTAssertEqual(hwEvent?.kind, .hardwareInput)

        // Explicit handoff ("I'm controlling it right now" -> "go ahead and take control")
        monitor.markHumanControl(reason: "I'm controlling it right now")
        XCTAssertTrue(monitor.isHumanInControl)
        clock += .seconds(10) // explicit control does not auto-expire
        XCTAssertTrue(monitor.isHumanInControl)
        monitor.resumeAssistantControl()
        XCTAssertFalse(monitor.isHumanInControl)
    }

    func testLatencyTrackerStages() {
        var clock = ContinuousClock.now
        let tracker = ActionLatencyTracker(requestStart: clock, now: { clock })

        clock += .milliseconds(120)
        tracker.markFirstFeedback()

        clock += .milliseconds(80)
        tracker.markActionDispatched()
        clock += .milliseconds(150)
        tracker.markVerifiedAction()

        clock += .milliseconds(50)
        tracker.markActionDispatched()
        clock += .milliseconds(110)
        tracker.markVerifiedAction()

        clock += .milliseconds(40)
        tracker.markCompleted()

        let snapshot = tracker.snapshot()
        XCTAssertEqual(snapshot.requestToFirstFeedback, .milliseconds(120))
        XCTAssertEqual(snapshot.requestToFirstVerifiedAction, .milliseconds(350))
        XCTAssertEqual(snapshot.firstFeedbackToFirstVerifiedAction, .milliseconds(230))
        XCTAssertEqual(snapshot.requestToCompletion, .milliseconds(550))
        XCTAssertEqual(snapshot.dispatchedActionCount, 2)
        XCTAssertEqual(snapshot.verifiedActionCount, 2)
        XCTAssertEqual(snapshot.averageVerifiedActionLatency, .milliseconds(130))
        XCTAssertTrue(snapshot.summary.contains("verified=2/2"))
    }

    // MARK: - SD-21 · Manual directions to delegated play + close window verification

    @MainActor
    func testSD21ManualDirectionsToDelegatedPlayAndWindowClose() async throws {
        // Benign 4x4 grid fixture simulating 2048 tile state rendered into 128x80 grayscale frames
        var board: [[Int]] = [
            [2, 0, 0, 0],
            [0, 2, 0, 0],
            [0, 0, 0, 0],
            [0, 0, 0, 0]
        ]
        var spawnStep = 0

        func renderBoard(_ grid: [[Int]]) -> [UInt8] {
            var frame = blankFrame(20)
            for r in 0..<4 {
                for c in 0..<4 where grid[r][c] > 0 {
                    let shade = UInt8(min(240, 80 + grid[r][c] * 12))
                    paintRect(in: &frame, x: 16 + c * 24, y: 8 + r * 16, w: 20, h: 12, value: shade)
                }
            }
            return frame
        }

        func slideLeft(_ line: [Int]) -> [Int] {
            let compact = line.filter { $0 != 0 }
            var merged: [Int] = []
            var i = 0
            while i < compact.count {
                if i + 1 < compact.count && compact[i] == compact[i + 1] {
                    merged.append(compact[i] * 2)
                    i += 2
                } else {
                    merged.append(compact[i])
                    i += 1
                }
            }
            while merged.count < 4 { merged.append(0) }
            return merged
        }

        func applyDirection(_ code: CGKeyCode) -> Bool {
            let before = board
            switch code {
            case 123: // left
                board = board.map(slideLeft)
            case 124: // right
                board = board.map { slideLeft($0.reversed()).reversed() }
            case 126: // up
                for c in 0..<4 {
                    let col = slideLeft((0..<4).map { board[$0][c] })
                    for r in 0..<4 { board[r][c] = col[r] }
                }
            case 125: // down
                for c in 0..<4 {
                    let col = Array(slideLeft((0..<4).reversed().map { board[$0][c] }).reversed())
                    for r in 0..<4 { board[r][c] = col[r] }
                }
            default:
                return false
            }
            guard board != before else { return false }
            // Deterministic spawn in first empty cell
            outer: for r in 0..<4 {
                for c in 0..<4 where board[r][c] == 0 {
                    board[r][c] = (spawnStep % 3 == 0) ? 2 : 4
                    spawnStep += 1
                    break outer
                }
            }
            return true
        }

        let driver = MockDesktopDriver()
        driver.frames = [renderBoard(board)]
        driver.onEvent = { event in
            if case .keyDown(let code, let mods, _) = event {
                if code == 13 && mods.contains(.command) {
                    // Cmd+W closes the game window
                    driver.visibleWindowPIDs.remove(4242)
                    driver.frontPID = 1000
                } else if mods.isEmpty {
                    _ = applyDirection(code)
                    driver.frames = [renderBoard(board)]
                    driver.frameIndex = 0
                }
            }
        }

        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)
        let policy = ObservationPolicy(
            timeout: .milliseconds(60),
            pollInterval: .milliseconds(10),
            pixelThreshold: 12,
            minChangedFraction: 0.005,
            focusRegion: nil,
            minRegionChangedFraction: 0.02,
            expectWindowDisappearance: false,
            targetWindowID: nil
        )
        let tracker = ActionLatencyTracker()

        // Manual directions: "left", "down", then an intentionally blocked "down" or "right"
        let manualMoves = ["left", "down", "right", "up"]
        var legalManualChanges = 0
        var baseline = try await desktop.screenshot().pixels
        for move in manualMoves {
            let result = try await desktop.executeAndObserve(
                .key(name: move),
                for: 4242,
                baseline: baseline,
                policy: policy,
                tracker: tracker
            )
            if result.observation.changed {
                legalManualChanges += 1
                baseline = result.observation.pixels
            }
        }
        XCTAssertGreaterThanOrEqual(legalManualChanges, 3)

        // Delegated autonomous play ("play the game yourself")
        let autonomousPlan = ["left", "down", "left", "right", "up"]
        var autonomousChanges = 0
        for move in autonomousPlan {
            let result = try await desktop.executeAndObserve(
                .key(name: move),
                for: 4242,
                baseline: baseline,
                policy: policy,
                tracker: tracker
            )
            if result.observation.changed {
                autonomousChanges += 1
                baseline = result.observation.pixels
            }
        }
        XCTAssertGreaterThanOrEqual(autonomousChanges, 3)

        // Close window ("close the window") and verify it disappears before further inputs
        let closeResult = try await desktop.executeAndObserve(
            .key(name: "w", modifiers: [.command]),
            for: 4242,
            baseline: [],
            policy: .windowClose(windowID: 101, timeout: .milliseconds(200), pollInterval: .milliseconds(10)),
            tracker: tracker
        )
        XCTAssertEqual(closeResult.observation.outcome, .windowClosed)
        XCTAssertFalse(closeResult.observation.targetWindowPresent)

        let disappeared = try await desktop.waitForWindowDisappearance(pid: 4242, windowID: 101, timeout: .milliseconds(100))
        XCTAssertTrue(disappeared)

        // Any further input to the closed game window must be rejected
        do {
            try await desktop.perform(.key(name: "left"), for: 4242)
            XCTFail("Expected closed window to reject further input")
        } catch {
            XCTAssertTrue(error.localizedDescription.contains("active app or display changed"))
        }
    }

    // MARK: - SD-38 · Target tracking and comparative speed (rate vs total + stall)

    @MainActor
    func testSD38TargetTrackingComparativeSpeedAndRateVsTotal() async throws {
        // Benign 4x4 target-tracking grid: clicking the active cell clears it and lights the next cell
        let targets: [CGPoint] = [
            CGPoint(x: 0.2, y: 0.2),
            CGPoint(x: 0.7, y: 0.2),
            CGPoint(x: 0.2, y: 0.7),
            CGPoint(x: 0.7, y: 0.7),
            CGPoint(x: 0.5, y: 0.5)
        ]

        func renderTarget(_ point: CGPoint) -> [UInt8] {
            var frame = blankFrame(30)
            let cx = Int(point.x * 128)
            let cy = Int(point.y * 80)
            paintRect(in: &frame, x: cx - 5, y: cy - 5, w: 10, h: 10, value: 230)
            return frame
        }

        let driver = MockDesktopDriver()
        var currentIndex = 0
        driver.frames = [renderTarget(targets[currentIndex])]
        driver.onEvent = { event in
            if case .click(let pt, .left, 1, []) = event {
                let expected = CGPoint(x: targets[currentIndex].x * 1280, y: targets[currentIndex].y * 800)
                if hypot(pt.x - expected.x, pt.y - expected.y) < 20 {
                    currentIndex = (currentIndex + 1) % targets.count
                    driver.frames = [renderTarget(targets[currentIndex])]
                    driver.frameIndex = 0
                }
            }
        }

        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)
        let fastPolicy = ObservationPolicy.fast
        var baseline = try await desktop.screenshot().pixels
        var verifiedHits = 0
        var latenciesMs: [Double] = []

        for _ in 0..<5 {
            let target = targets[currentIndex]
            let stepStart = ContinuousClock.now
            let result = try await desktop.executeAndObserve(
                .click(at: target),
                for: 4242,
                baseline: baseline,
                policy: fastPolicy
            )
            if result.observation.changed {
                verifiedHits += 1
                baseline = result.observation.pixels
                let c = (ContinuousClock.now - stepStart).components
                latenciesMs.append(Double(c.seconds) * 1000 + Double(c.attoseconds) / 1e15)
            }
        }
        XCTAssertEqual(verifiedHits, 5)

        // Compare full 60s window (G) vs truncated 8s window (S at 52s remaining)
        let gDefault = TargetLaneMetrics(name: "Default (60s)", hits: 210, elapsed: .seconds(60), maxStallDuration: .milliseconds(1370))
        let gFastest = TargetLaneMetrics(name: "Fastest (60s)", hits: 322, elapsed: .seconds(60))
        let sDefault = TargetLaneMetrics(name: "Default (8s excerpt)", hits: 30, elapsed: .seconds(8))
        let sFastest = TargetLaneMetrics(name: "Fastest (8s excerpt)", hits: 47, elapsed: .seconds(8))

        // Distinguish total hits in 8s from normalized hits/min rate
        XCTAssertEqual(sDefault.hits, 30)
        XCTAssertEqual(sDefault.hitsPerMinute, 225.0, accuracy: 0.1)
        XCTAssertEqual(sFastest.hits, 47)
        XCTAssertEqual(sFastest.hitsPerMinute, 352.5, accuracy: 0.1)
        XCTAssertGreaterThan(gFastest.hits, gDefault.hits)
        XCTAssertEqual(gDefault.maxStallDuration, .milliseconds(1370))
        XCTAssertEqual(TargetLaneMetrics(name: "Local fixture", hits: verifiedHits, elapsed: .seconds(1), hitLatenciesMs: latenciesMs).hits, 5)
    }

    // MARK: - SD-43 · Interruption, human takeover, stalled navigation, and verified quit

    @MainActor
    func testSD43InterruptionTakeoverStalledDestinationAndQuit() async throws {
        let driver = MockDesktopDriver()
        let probe = MockHumanInputProbe()
        let monitor = HumanTakeoverMonitor(probe: probe)
        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)

        let base = blankFrame(40)
        var moved = base
        paintRect(in: &moved, x: 40, y: 20, w: 40, h: 40, value: 180)
        driver.frames = [base]
        driver.onEvent = { event in
            if case .keyDown(let code, let mods, _) = event {
                if code == 12 && mods.contains(.command) {
                    // Cmd+Q quits the game
                    driver.visibleWindowPIDs.remove(4242)
                    driver.frontPID = 100
                } else if code == 13 {
                    // 'w' moves forward once
                    driver.frames = [moved]
                    driver.frameIndex = 0
                }
            }
        }

        // 1. Human says "I'm controlling it right now" -> assistant must pause immediately
        monitor.markHumanControl(reason: "I'm controlling it right now")
        do {
            _ = try await desktop.executeAndObserve(.keyHold(name: "w", duration: .milliseconds(30)), for: 4242, baseline: base, takeover: monitor)
            XCTFail("Expected assistant to yield while human has control")
        } catch {
            XCTAssertTrue(error.localizedDescription.contains("Paused because you took control"))
        }
        XCTAssertTrue(driver.events.isEmpty)

        // 2. Human says "go ahead and take control" -> assistant resumes and verifies movement
        monitor.resumeAssistantControl()
        let resumeResult = try await desktop.executeAndObserve(
            .keyHold(name: "w", duration: .milliseconds(25)),
            for: 4242,
            baseline: base,
            policy: .fast,
            takeover: monitor
        )
        XCTAssertEqual(resumeResult.observation.outcome, .changed)

        // 3. Driving stall check: actual position fails to progress toward requested destination
        var stall = StallDetector(maxConsecutiveStalls: 2)
        let destination = CGPoint(x: 500, y: 500)
        XCTAssertFalse(stall.recordProgress(current: CGPoint(x: 100, y: 100), destination: destination))
        XCTAssertFalse(stall.recordProgress(current: CGPoint(x: 99.5, y: 100), destination: destination))
        XCTAssertTrue(stall.recordProgress(current: CGPoint(x: 99.2, y: 100), destination: destination))
        XCTAssertTrue(stall.isStalled)

        // 4. User declares driving test failed and asks to quit -> verify Cmd+Q closes the app window
        let quitResult = try await desktop.executeAndObserve(
            .key(name: "q", modifiers: [.command]),
            for: 4242,
            baseline: [],
            policy: .windowClose(windowID: 101, timeout: .milliseconds(200), pollInterval: .milliseconds(10)),
            takeover: monitor
        )
        XCTAssertEqual(quitResult.observation.outcome, .windowClosed)
        XCTAssertFalse(quitResult.observation.targetWindowPresent)
    }

    @MainActor
    func testListedShortcutsPressTheirKeyWithTheModifiersHeld() async throws {
        let driver = MockDesktopDriver()
        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)
        XCTAssertEqual(try DesktopInput(action: Action(action: .key, text: "cmd+w")), .key(name: "w", modifiers: [.command]))
        XCTAssertEqual(try DesktopInput(action: Action(action: .key, text: "Command-Shift-Z")),
                       .key(name: "z", modifiers: [.command, .shift]))
        XCTAssertEqual(try DesktopInput(action: Action(action: .key, text: "return")), .key(name: "return", modifiers: []))
        XCTAssertThrowsError(try DesktopInput(action: Action(action: .key, text: "cmd+option+escape")))
        try await desktop.perform(try DesktopInput(action: Action(action: .key, text: "cmd+w")), for: 4242)
        XCTAssertEqual(driver.events, [.keyDown(13, [.command], []), .keyUp(13, [.command], [])])
        driver.events.removeAll()
        try desktop.perform(Action(action: .key, text: "cmd+["), for: 4242)
        XCTAssertEqual(driver.events, [.keyDown(33, [.command], []), .keyUp(33, [.command], [])])
        driver.accessibilityTrusted = false
        do {
            try await desktop.perform(KeyShortcut.named("cmd+q")!.input, for: 4242)
            XCTFail("A shortcut ran without Accessibility")
        } catch {}
    }

    // MARK: Observation samples take only the thumbnail

    @MainActor
    func testObservationSamplesTakeOnlyTheThumbnail() async throws {
        let driver = MockDesktopDriver()
        let base = blankFrame(40)
        var changed = base
        paintRect(in: &changed, x: 54, y: 30, w: 20, h: 20, value: 200)
        driver.frames = [base]
        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)
        let baseline = try await desktop.screenshot().pixels
        XCTAssertEqual(driver.fullCaptures, 1)
        let policy = ObservationPolicy(timeout: .milliseconds(400), pollInterval: .milliseconds(5), pixelThreshold: 12,
                                       minChangedFraction: 0.005, focusRegion: nil, minRegionChangedFraction: 0.02,
                                       expectWindowDisappearance: false, targetWindowID: nil)

        // The screen changes at the third sample, as it did when every sample was a whole capture.
        driver.frames = [base, base, changed]
        driver.frameIndex = 0
        let click = try await desktop.executeAndObserve(.click(at: CGPoint(x: 0.5, y: 0.5)), for: 4242,
                                                        baseline: baseline, policy: policy)
        XCTAssertEqual(click.observation.outcome, .changed)
        XCTAssertTrue(click.observation.changed)
        XCTAssertEqual(click.observation.samples, 3)
        XCTAssertEqual(click.observation.pixels, changed)
        XCTAssertNil(click.observation.jpeg)
        XCTAssertEqual(driver.thumbnailSamples, 3)
        XCTAssertEqual(driver.samplerRequests, 1)
        XCTAssertEqual(driver.fullCaptures, 1, "An observation sample encoded a picture")

        // Nothing changes before the timeout.
        driver.frames = [base]
        driver.frameIndex = 0
        let short = ObservationPolicy(timeout: .milliseconds(40), pollInterval: .milliseconds(5), pixelThreshold: 12,
                                      minChangedFraction: 0.005, focusRegion: nil, minRegionChangedFraction: 0.02,
                                      expectWindowDisappearance: false, targetWindowID: nil)
        let key = try await desktop.executeAndObserve(.key(name: "return"), for: 4242, baseline: baseline, policy: short)
        XCTAssertEqual(key.observation.outcome, .stalled)
        XCTAssertFalse(key.observation.changed)
        XCTAssertGreaterThan(key.observation.samples, 1)
        XCTAssertEqual(key.observation.pixels, base)
        XCTAssertEqual(driver.samplerRequests, 2)
        XCTAssertEqual(driver.fullCaptures, 1, "An observation sample encoded a picture")

        // The person takes control: no sample is taken.
        let monitor = HumanTakeoverMonitor(probe: MockHumanInputProbe())
        monitor.markHumanControl(reason: "I'm controlling it right now")
        let samplesBefore = driver.thumbnailSamples
        let taken = try await desktop.observeChange(from: baseline, pid: 4242, policy: short, takeover: monitor)
        XCTAssertEqual(taken.outcome, .humanTakeover)
        XCTAssertEqual(taken.samples, 0)

        // Another app comes to the front.
        driver.frontPID = 9999
        let switched = try await desktop.observeChange(from: baseline, pid: 4242, policy: short)
        XCTAssertEqual(switched.outcome, .frontAppChanged)
        XCTAssertTrue(switched.changed)
        XCTAssertEqual(driver.thumbnailSamples, samplesBefore)
        XCTAssertEqual(driver.fullCaptures, 1)
        driver.frontPID = 4242

        // Samples still stop at a changed display and at a missing Screen Recording permission.
        driver.bounds = CGRect(x: 0, y: 0, width: 1920, height: 1080)
        do {
            _ = try await desktop.observeChange(from: baseline, pid: 4242, policy: short)
            XCTFail("A sample of a changed display was compared")
        } catch {
            XCTAssertEqual(error.localizedDescription, "Display changed. Reopen Airglide.")
        }
        driver.bounds = testBounds
        driver.screenCaptureAuthorized = false
        do {
            _ = try await desktop.observeChange(from: baseline, pid: 4242, policy: short)
            XCTFail("A sample was taken without Screen Recording")
        } catch {
            XCTAssertEqual(error.localizedDescription, "Allow Screen Recording in System Settings, then reopen Airglide.")
        }
    }

    func testAnObservationLooksUpItsCaptureFilterOnce() async throws {
        final class Count: @unchecked Sendable {
            private let lock = NSLock()
            private var value = 0
            var current: Int { lock.withLock { value } }
            func add() -> Int { lock.withLock { value += 1; return value } }
        }
        let lookups = Count()
        let kept = KeptLookup<Int>()
        struct Unavailable: Error {}
        do {
            _ = try await kept.value { _ = lookups.add(); throw Unavailable() }
            XCTFail("A failed lookup returned a value")
        } catch is Unavailable {}
        for _ in 0..<3 {
            let value = try await kept.value { lookups.add() }
            XCTAssertEqual(value, 2)
        }
        XCTAssertEqual(lookups.current, 2)
    }

    // MARK: Keys reach only the app that has the keyboard

    @MainActor
    func testNoKeyIsPostedUntilTheAppHasTheKeyboard() async throws {
        let driver = MockDesktopDriver()
        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)
        let newTab = DesktopInput.key(name: "t", modifiers: [.command])

        // One of Airglide's own panels holds the keyboard and never lets go: nothing is pressed, and the reply says so.
        driver.keyboardPID = getpid()
        let started = ContinuousClock.now
        do {
            try await desktop.perform(newTab, for: 4242)
            XCTFail("A key was posted while Airglide's own panel had the keyboard")
        } catch {
            XCTAssertEqual(error.localizedDescription, "Couldn’t bring Safari to the front, so nothing was pressed.")
        }
        XCTAssertTrue(driver.events.isEmpty)
        XCTAssertGreaterThanOrEqual(ContinuousClock.now - started, Desktop.keyboardWait)
        XCTAssertLessThan(ContinuousClock.now - started, Desktop.keyboardWait + .seconds(1))
        // The app in front is never asked to come forward: that can move the keyboard elsewhere.
        XCTAssertTrue(driver.broughtToFront.isEmpty)
        // Typing that falls back to keys waits the same way.
        driver.axWritable = false
        do {
            try await desktop.perform(.type(text: "hello"), for: 4242)
            XCTFail("Keys were typed while Airglide's own panel had the keyboard")
        } catch {}
        XCTAssertTrue(driver.events.isEmpty)

        // The panel lets go a moment later: the key follows.
        driver.keyboardPID = getpid()
        Task { @MainActor in
            try? await Task.sleep(for: .milliseconds(100))
            driver.keyboardPID = 4242
        }
        try await desktop.perform(newTab, for: 4242)
        XCTAssertEqual(driver.events, [.keyDown(17, [.command], []), .keyUp(17, [.command], [])])
        XCTAssertTrue(driver.broughtToFront.isEmpty)

        // Accessibility names some other app while Safari is in front, or cannot tell: the key goes at once and the
        // check after it decides what is said.
        for owner in [pid_t(1), nil] {
            driver.events.removeAll()
            driver.keyboardPID = owner
            let sent = ContinuousClock.now
            try await desktop.perform(newTab, for: 4242)
            XCTAssertEqual(driver.events.count, 2)
            XCTAssertLessThan(ContinuousClock.now - sent, .milliseconds(300))
        }
        XCTAssertTrue(driver.broughtToFront.isEmpty)

        // A click goes where the pointer is, so it needs no keyboard.
        driver.events.removeAll()
        driver.keyboardPID = getpid()
        try await desktop.perform(.click(at: CGPoint(x: 0.5, y: 0.5)), for: 4242)
        XCTAssertEqual(driver.events.count, 1)

        // Only an app that is not in front is asked to come forward, and then it gets the same short while.
        driver.frontPID = 9999
        driver.keyboardPID = 9999
        try await desktop.giveKeyboard(to: 4242)
        XCTAssertEqual(driver.broughtToFront, [4242])
        driver.frontPID = 9999
        driver.keyboardPID = 9999
        driver.takesKeyboard = false
        do {
            try await desktop.giveKeyboard(to: 4242)
            XCTFail("An app that never came forward was given keys")
        } catch {
            XCTAssertEqual(error.localizedDescription, "Couldn’t bring Safari to the front, so nothing was pressed.")
        }
    }

    @MainActor
    func testAShortcutCountsAsPressedOnlyWhenItsEffectIsSeen() async throws {
        let driver = MockDesktopDriver()
        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)
        let newTab = try XCTUnwrap(KeyShortcut.named("cmd+t"))
        let apple = WindowShape(windows: 1, title: "Apple", tabs: nil)

        // A second tab shows Safari's hidden tab bar with two tabs.
        driver.shapes = [apple, apple, WindowShape(windows: 1, title: "Start Page", tabs: 2)]
        let opened = try await desktop.press(newTab, for: 4242)
        XCTAssertEqual(opened, .confirmed)
        XCTAssertEqual(try newTab.reply(in: "Safari", outcome: opened), "Pressed ⌘T in Safari")

        // The keys went out, but the window stayed as it was.
        driver.shapes = [apple]
        driver.shapeReads = 0
        let started = ContinuousClock.now
        let unseen = try await desktop.press(newTab, for: 4242)
        XCTAssertEqual(unseen, .unseen)
        XCTAssertGreaterThanOrEqual(ContinuousClock.now - started, Desktop.keyboardWait)
        XCTAssertThrowsError(try newTab.reply(in: "Safari", outcome: unseen)) { error in
            XCTAssertEqual(error.localizedDescription, "Sent ⌘T to Safari, but no new tab opened.")
        }

        // Nothing can read Safari's windows: the reply claims only what was done.
        driver.shapes = []
        driver.shapeReads = 0
        let unread = try await desktop.press(newTab, for: 4242)
        XCTAssertEqual(unread, .unchecked)
        // Copy has no check at all.
        let copied = try await desktop.press(try XCTUnwrap(KeyShortcut.named("cmd+c")), for: 4242)
        XCTAssertEqual(copied, .unchecked)
        XCTAssertEqual(driver.shapeReads, 1, "Copy read the windows although nothing checks it")

        // Page down: the screen moves, or it does not, or it cannot be seen without Screen Recording.
        let pageDown = try XCTUnwrap(KeyShortcut.named("pagedown"))
        let base = blankFrame(40)
        var moved = base
        paintRect(in: &moved, x: 10, y: 10, w: 100, h: 50, value: 200)
        driver.frames = [base, moved]
        driver.frameIndex = 0
        let scrolled = try await desktop.press(pageDown, for: 4242)
        XCTAssertEqual(scrolled, .confirmed)
        driver.frames = [base]
        driver.frameIndex = 0
        let still = try await desktop.press(pageDown, for: 4242)
        XCTAssertEqual(still, .unseen)
        XCTAssertThrowsError(try pageDown.reply(in: "Safari", outcome: still)) { error in
            XCTAssertEqual(error.localizedDescription, "Sent page down to Safari, but the page didn’t move.")
        }
        driver.screenCaptureAuthorized = false
        let unseenScreen = try await desktop.press(pageDown, for: 4242)
        XCTAssertEqual(unseenScreen, .unchecked)
        XCTAssertEqual(try pageDown.reply(in: "Safari", outcome: .unchecked), "Sent page down to Safari")
        XCTAssertEqual(try pageDown.reply(in: "Safari", outcome: .confirmed), "Pressed page down in Safari")

        // No key is pressed at all while Airglide's own panel keeps the keyboard.
        driver.keyboardPID = getpid()
        driver.events.removeAll()
        do {
            _ = try await desktop.press(newTab, for: 4242)
            XCTFail("A shortcut was pressed while another app had the keyboard")
        } catch {
            XCTAssertEqual(error.localizedDescription, "Couldn’t bring Safari to the front, so nothing was pressed.")
        }
        XCTAssertTrue(driver.events.isEmpty)
    }

    func testWhatEachShortcutShouldVisiblyChange() throws {
        func effect(_ text: String) throws -> ShortcutEffect? { try XCTUnwrap(KeyShortcut.named(text)).effect }
        XCTAssertEqual(try effect("cmd+t"), .newTab)
        XCTAssertEqual(try effect("cmd+w"), .closed)
        XCTAssertEqual(try effect("cmd+shift+w"), .closed)
        XCTAssertEqual(try effect("cmd+n"), .newWindow)
        XCTAssertEqual(try effect("ctrl+tab"), .otherTab)
        XCTAssertEqual(try effect("pagedown"), .pageMoved)
        XCTAssertNil(try effect("cmd+c"))
        XCTAssertNil(try effect("cmd+z"))

        let one = WindowShape(windows: 1, title: "Apple", tabs: nil)
        XCTAssertTrue(ShortcutEffect.newTab.seen(from: one, to: WindowShape(windows: 1, title: "Apple", tabs: 2)))
        XCTAssertTrue(ShortcutEffect.newTab.seen(from: one, to: WindowShape(windows: 2, title: "Apple", tabs: nil)))
        XCTAssertFalse(ShortcutEffect.newTab.seen(from: one, to: one))
        XCTAssertFalse(ShortcutEffect.newTab.seen(from: one, to: nil))
        let two = WindowShape(windows: 1, title: "News", tabs: 2)
        XCTAssertTrue(ShortcutEffect.closed.seen(from: two, to: WindowShape(windows: 1, title: "News", tabs: nil)))
        XCTAssertTrue(ShortcutEffect.closed.seen(from: two, to: WindowShape(windows: 1, title: "Apple", tabs: 2)))
        XCTAssertTrue(ShortcutEffect.closed.seen(from: one, to: nil))
        XCTAssertFalse(ShortcutEffect.closed.seen(from: two, to: two))
        XCTAssertTrue(ShortcutEffect.otherTab.seen(from: two, to: WindowShape(windows: 1, title: "Apple", tabs: 2)))
        XCTAssertFalse(ShortcutEffect.otherTab.seen(from: two, to: two))

        let close = try XCTUnwrap(KeyShortcut.named("cmd+w"))
        XCTAssertEqual(try close.reply(in: "Safari", outcome: .confirmed), "Pressed ⌘W in Safari")
        XCTAssertThrowsError(try close.reply(in: "Safari", outcome: .unseen)) { error in
            XCTAssertEqual(error.localizedDescription, "Sent ⌘W to Safari, but nothing closed.")
        }
        XCTAssertEqual(try XCTUnwrap(KeyShortcut.named("cmd+c")).reply(in: "Safari", outcome: .unchecked), "Sent ⌘C to Safari")
    }

    // MARK: Keys as a keyboard presses them

    @MainActor
    func testEachKeyIsOneDownAndOneUpWithItsFlagsHeldThirtyMilliseconds() async throws {
        let driver = MockDesktopDriver()
        let desktop = Desktop(id: 1, bounds: testBounds, driver: driver)
        var times: [ContinuousClock.Instant] = []
        driver.onEvent = { _ in times.append(.now) }
        // One key-down and one key-up, both with the modifier flags, and no events for the modifier keys themselves.
        try await desktop.perform(try DesktopInput(action: Action(action: .key, text: "cmd+shift+z")), for: 4242)
        XCTAssertEqual(driver.events, [.keyDown(6, [.shift, .command], []), .keyUp(6, [.shift, .command], [])])
        XCTAssertEqual(times.count, 2)
        XCTAssertGreaterThanOrEqual(times[1] - times[0], KeyStroke.hold)
        XCTAssertEqual(KeyStroke.hold, .milliseconds(30))

        // Page down goes out with no flags at all.
        driver.events.removeAll()
        try await desktop.perform(try DesktopInput(action: Action(action: .key, text: "pagedown")), for: 4242)
        XCTAssertEqual(driver.events, [.keyDown(121, [], []), .keyUp(121, [], [])])
        XCTAssertEqual(KeyStroke.flags(121, []), [])
        XCTAssertEqual(KeyStroke.flags(125, []), [])
        XCTAssertEqual(KeyStroke.flags(17, [.command]), .maskCommand)

        // Typed characters sent as keys are held the same way.
        driver.events.removeAll()
        times.removeAll()
        driver.axWritable = false
        try await desktop.perform(.type(text: "hi"), for: 4242)
        XCTAssertEqual(driver.events, [.keyDown(0, [], [104]), .keyUp(0, [], [104]), .keyDown(0, [], [105]), .keyUp(0, [], [105])])
        XCTAssertGreaterThanOrEqual(times[1] - times[0], KeyStroke.hold)

        // A key that went down comes up even when the press is stopped during the hold.
        driver.events.removeAll()
        let stopped = Task { @MainActor in
            try await desktop.perform(.key(name: "t", modifiers: [.command]), for: 4242)
        }
        try await Task.sleep(for: .milliseconds(10))
        stopped.cancel()
        _ = try? await stopped.value
        XCTAssertEqual(driver.events.filter { if case .keyDown = $0 { return true }; return false }.count,
                       driver.events.filter { if case .keyUp = $0 { return true }; return false }.count)

        XCTAssertEqual(KeyStroke.name(17, [.command]), "⌘ key 17")
        XCTAssertEqual(KeyStroke.name(121, []), "key 121")
        // The report is off unless the app is launched with --key-report.
        XCTAssertFalse(KeyReport.enabled)
    }

    func testCalculatorsDisplaySaysWhetherItsKeysTook() {
        XCTAssertEqual(Calculator.outcome(after: "7", before: ["0"], now: ["7"]), .confirmed)
        XCTAssertEqual(Calculator.outcome(after: "7", before: ["12"], now: ["127"]), .confirmed)
        XCTAssertEqual(Calculator.outcome(after: "789", before: nil, now: ["789"]), .confirmed)
        XCTAssertEqual(Calculator.outcome(after: "7", before: ["0"], now: ["0"]), .unseen)
        XCTAssertEqual(Calculator.outcome(after: "7", before: ["0"], now: nil), .unchecked)
        // Pressing 0 on a 0 leaves the display as it was, so it cannot tell.
        XCTAssertEqual(Calculator.outcome(after: "0", before: ["0"], now: ["0"]), .unchecked)
        // A sum ends on its result, grouping and the minus sign read as Calculator writes them.
        XCTAssertEqual(Calculator.outcome(after: "C2+2=", before: ["12"], now: ["4"]), .confirmed)
        XCTAssertEqual(Calculator.outcome(after: "C999+1=", before: ["0"], now: ["1,000"]), .confirmed)
        XCTAssertEqual(Calculator.outcome(after: "C2-5=", before: ["0"], now: ["−3"]), .confirmed)
        XCTAssertEqual(Calculator.outcome(after: "C2+2=", before: ["12"], now: ["12"]), .unseen)
        XCTAssertEqual(Calculator.outcome(after: "C1/3=", before: ["0"], now: ["0.3333333333"]), .confirmed)
        // A display that changed some other way cannot tell, so it is never called a failure.
        XCTAssertEqual(Calculator.outcome(after: "C2+2=", before: ["0"], now: ["5"]), .unchecked)
    }

    @MainActor
    func testTheCalculatorDisplayCheckEndsInBoundedTime() async {
        // A display that cannot be read ends the check at once: it says nothing either way.
        var started = ContinuousClock.now
        var seen = await Calculator.displayCheck(after: "7", before: nil) { nil }
        XCTAssertEqual(seen, .unchecked)
        XCTAssertLessThan(ContinuousClock.now - started, .milliseconds(200))

        // A display that reads but never shows the key ends at the wait, even when each read is slow.
        started = ContinuousClock.now
        seen = await Calculator.displayCheck(after: "7", before: ["0"], wait: .milliseconds(300)) {
            Thread.sleep(forTimeInterval: 0.1)
            return ["0"]
        }
        XCTAssertEqual(seen, .unseen)
        XCTAssertLessThan(ContinuousClock.now - started, .milliseconds(700))

        // A display that shows the key ends the check as soon as it is read.
        started = ContinuousClock.now
        seen = await Calculator.displayCheck(after: "7", before: ["0"]) { ["7"] }
        XCTAssertEqual(seen, .confirmed)
        XCTAssertLessThan(ContinuousClock.now - started, .milliseconds(200))
        XCTAssertEqual(Calculator.searchBudget, .milliseconds(250))
    }
}
