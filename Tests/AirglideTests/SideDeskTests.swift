import AppKit
import XCTest
@testable import Airglide

@MainActor
private final class MockTopologyProvider: DisplayTopologyProviding {
    var topology: DisplayTopology
    init(_ topology: DisplayTopology) { self.topology = topology }
    func currentTopology() -> DisplayTopology { topology }
}

@MainActor
private final class MockFocusProbe: PrimaryFocusProbing {
    var snapshot: PrimaryFocusSnapshot
    init(pid: pid_t, bundle: String = "com.apple.TextEdit", name: String = "TextEdit") {
        snapshot = PrimaryFocusSnapshot(pid: pid, bundleIdentifier: bundle, localizedName: name)
    }
    func frontmostApp() -> PrimaryFocusSnapshot { snapshot }
}

private final class VirtualClock {
    var now: ContinuousClock.Instant = .now
    func advance(by duration: Duration) {
        now = now.advanced(by: duration)
    }
}

final class SideDeskTests: XCTestCase {
    private let primaryDesc = DisplayDescriptor(
        id: 100,
        bounds: CGRect(x: 0, y: 0, width: 1440, height: 900),
        frame: CGRect(x: 0, y: 0, width: 1440, height: 900),
        isMain: true,
        isBuiltin: true,
        name: "Built-in Retina Display"
    )

    private let rightExternalDesc = DisplayDescriptor(
        id: 200,
        bounds: CGRect(x: 1440, y: 0, width: 1920, height: 1080),
        frame: CGRect(x: 1440, y: 0, width: 1920, height: 1080),
        isMain: false,
        isBuiltin: false,
        name: "Studio Display"
    )

    private let leftExternalDesc = DisplayDescriptor(
        id: 300,
        bounds: CGRect(x: -1920, y: 0, width: 1920, height: 1080),
        frame: CGRect(x: -1920, y: 0, width: 1920, height: 1080),
        isMain: false,
        isBuiltin: false,
        name: "Left Monitor"
    )

    func testDisplayRequestParsingAndTransferCommands() {
        let other = DisplayRequest("Open that on the other screen.")
        XCTAssertTrue(other.secondary)
        XCTAssertEqual(other.prompt, "Open that")
        XCTAssertEqual(other.preference, .anySecondary)
        XCTAssertFalse(other.handoffToPrimary)
        XCTAssertTrue(DisplayRequest.isTransferCommand(other.prompt))

        let external = DisplayRequest("Move it to my external monitor")
        XCTAssertTrue(external.secondary)
        XCTAssertEqual(external.prompt, "Move it")
        XCTAssertEqual(external.preference, .external)
        XCTAssertTrue(DisplayRequest.isTransferCommand(external.prompt))

        let left = DisplayRequest("Put that on the left display")
        XCTAssertTrue(left.secondary)
        XCTAssertEqual(left.prompt, "Put that")
        XCTAssertEqual(left.preference, .direction(.left))
        XCTAssertTrue(DisplayRequest.isTransferCommand(left.prompt))

        let right = DisplayRequest("Write a note saying Hi on the right screen")
        XCTAssertTrue(right.secondary)
        XCTAssertEqual(right.preference, .direction(.right))
        XCTAssertEqual(right.prompt, "Write a note saying Hi")

        let primary = DisplayRequest("Bring it back to the main screen")
        XCTAssertFalse(primary.secondary)
        XCTAssertTrue(primary.handoffToPrimary)
        XCTAssertEqual(primary.preference, .primary)
        XCTAssertEqual(primary.prompt, "Bring it")
        XCTAssertTrue(DisplayRequest.isTransferCommand(primary.prompt))

        let negative = DisplayRequest("Open screen settings")
        XCTAssertFalse(negative.secondary)
        XCTAssertFalse(negative.handoffToPrimary)
        XCTAssertFalse(DisplayRequest.isTransferCommand(negative.prompt))
    }

    @MainActor
    func testTopologyExtendedAndDirectionalSelection() throws {
        let topology = DisplayTopology(displays: [primaryDesc, rightExternalDesc, leftExternalDesc])
        let host = primaryDesc.desktop

        if case .extended(let primary, let secondaries) = topology.classify(host: host) {
            XCTAssertEqual(primary.id, primaryDesc.id)
            XCTAssertEqual(secondaries.count, 2)
        } else {
            XCTFail("Expected extended topology")
        }

        let leftRes = try DisplayRequest.resolveSecondary(than: host, topology: topology, preference: .direction(.left))
        XCTAssertEqual(leftRes.display.id, leftExternalDesc.id)
        XCTAssertFalse(leftRes.isFallback)

        let rightRes = try DisplayRequest.resolveSecondary(than: host, topology: topology, preference: .direction(.right))
        XCTAssertEqual(rightRes.display.id, rightExternalDesc.id)
        XCTAssertFalse(rightRes.isFallback)
    }

    @MainActor
    func testTopologySingleDisplayAndFallback() throws {
        let single = DisplayTopology(displays: [primaryDesc])
        let host = primaryDesc.desktop

        XCTAssertEqual(single.classify(host: host), .singleDisplay(primary: primaryDesc))
        XCTAssertThrowsError(try DisplayRequest.resolveSecondary(than: host, topology: single, allowSingleDisplayFallback: false)) { error in
            XCTAssertTrue(error.localizedDescription.contains("extended desktop"))
        }

        let fallback = try DisplayRequest.resolveSecondary(than: host, topology: single, allowSingleDisplayFallback: true)
        XCTAssertEqual(fallback, .fallbackToPrimary(host, reason: .singleDisplay))
        XCTAssertTrue(fallback.isFallback)
    }

    @MainActor
    func testTopologyMirroredAndOverlappingDisplays() throws {
        let mirroredDesc = DisplayDescriptor(
            id: 201,
            bounds: primaryDesc.bounds,
            frame: primaryDesc.frame,
            isMain: false,
            isBuiltin: false,
            isMirrored: true,
            mirrorMasterID: primaryDesc.id,
            name: "Mirrored External"
        )
        let mirroredTopology = DisplayTopology(displays: [primaryDesc, mirroredDesc])
        let host = primaryDesc.desktop

        if case .mirrored(let primary, let mirrored) = mirroredTopology.classify(host: host) {
            XCTAssertEqual(primary.id, primaryDesc.id)
            XCTAssertEqual(mirrored.map(\.id), [201])
        } else {
            XCTFail("Expected mirrored topology")
        }

        XCTAssertEqual(
            mirroredTopology.validateSecondary(mirroredDesc.desktop, against: host),
            .mirrored(displayID: 201, mirrorMasterID: primaryDesc.id)
        )

        XCTAssertThrowsError(try DisplayRequest.resolveSecondary(than: host, topology: mirroredTopology, allowSingleDisplayFallback: false)) { error in
            XCTAssertTrue(error.localizedDescription.lowercased().contains("mirrored"))
        }

        let fallback = try DisplayRequest.resolveSecondary(than: host, topology: mirroredTopology, allowSingleDisplayFallback: true)
        XCTAssertEqual(fallback, .fallbackToPrimary(host, reason: .mirrored))

        let overlappingDesc = DisplayDescriptor(
            id: 202,
            bounds: CGRect(x: 700, y: 0, width: 1440, height: 900),
            frame: CGRect(x: 700, y: 0, width: 1440, height: 900),
            isMirrored: false
        )
        let overlappingTopology = DisplayTopology(displays: [primaryDesc, overlappingDesc])
        XCTAssertEqual(
            overlappingTopology.validateSecondary(overlappingDesc.desktop, against: host),
            .overlapsPrimary(displayID: 202)
        )
    }

    @MainActor
    func testDisconnectedDisplayPreservesContentAndAllowsRetryAfterReconnect() throws {
        let provider = MockTopologyProvider(DisplayTopology(displays: [primaryDesc, rightExternalDesc]))
        let focus = MockFocusProbe(pid: 4242)
        let side = SideDesk(rightExternalDesc.desktop, topologyProvider: provider, focusProbe: focus, renderPanel: false)
        let note = MacCommand(action: .document, title: "Notes", text: "Launch at noon")

        try side.show(note, host: primaryDesc.desktop)
        XCTAssertTrue(side.isOpen)
        XCTAssertFalse(side.displayDisconnected)
        XCTAssertEqual(side.lastContent?.text, "Launch at noon")
        XCTAssertEqual(side.lastFocusCheck?.preserved, true)

        // Disconnect secondary display.
        provider.topology = DisplayTopology(displays: [primaryDesc])
        let event = side.handleTopologyChange(provider.topology, host: primaryDesc.desktop)
        XCTAssertEqual(event, .disconnected(expectedID: rightExternalDesc.id, fallbackDisplay: nil, preservedContent: true))
        XCTAssertFalse(side.isOpen)
        XCTAssertTrue(side.displayDisconnected)
        XCTAssertEqual(side.lastContent?.text, "Launch at noon")

        // Showing while disconnected fails with explicit error.
        XCTAssertThrowsError(try side.show(note, host: primaryDesc.desktop)) { error in
            XCTAssertTrue(error.localizedDescription.lowercased().contains("disconnected"))
        }

        // Reconnect secondary display and retry.
        provider.topology = DisplayTopology(displays: [primaryDesc, rightExternalDesc])
        try side.show(note, host: primaryDesc.desktop)
        XCTAssertTrue(side.isOpen)
        XCTAssertFalse(side.displayDisconnected)
    }

    @MainActor
    func testGeometryChangeRepositionsSideDesk() throws {
        let provider = MockTopologyProvider(DisplayTopology(displays: [primaryDesc, rightExternalDesc]))
        let side = SideDesk(rightExternalDesc.desktop, topologyProvider: provider, focusProbe: MockFocusProbe(pid: 4242), renderPanel: false)
        try side.show(MacCommand(action: .answer, text: "Hello"), host: primaryDesc.desktop)

        let shifted = DisplayDescriptor(
            id: rightExternalDesc.id,
            bounds: CGRect(x: 1440, y: 120, width: 1920, height: 1080),
            frame: CGRect(x: 1440, y: 120, width: 1920, height: 1080),
            isMain: false,
            isBuiltin: false,
            name: "Studio Display"
        )
        provider.topology = DisplayTopology(displays: [primaryDesc, shifted])
        let event = side.handleTopologyChange(provider.topology, host: primaryDesc.desktop)
        XCTAssertEqual(event, .repositioned(shifted))
        XCTAssertEqual(side.display, shifted.desktop)
    }

    @MainActor
    func testCrossDisplayHandoffAndPrimaryHandoff() throws {
        let provider = MockTopologyProvider(DisplayTopology(displays: [primaryDesc, rightExternalDesc, leftExternalDesc]))
        let focus = MockFocusProbe(pid: 5150)
        let side = SideDesk(rightExternalDesc.desktop, topologyProvider: provider, focusProbe: focus, renderPanel: false)
        let note = MacCommand(action: .document, title: "Plan", text: "Step 1")
        try side.show(note, host: primaryDesc.desktop)

        // Right display disconnects, left display remains as fallback.
        provider.topology = DisplayTopology(displays: [primaryDesc, leftExternalDesc])
        let disconnectEvent = side.handleTopologyChange(provider.topology, host: primaryDesc.desktop)
        XCTAssertEqual(
            disconnectEvent,
            .disconnected(expectedID: rightExternalDesc.id, fallbackDisplay: leftExternalDesc.desktop, preservedContent: true)
        )

        // Hand off preserved content to left external display.
        let handoff = try side.handoff(to: leftExternalDesc.desktop, topology: provider.topology, host: primaryDesc.desktop)
        XCTAssertEqual(handoff.fromDisplayID, rightExternalDesc.id)
        XCTAssertEqual(handoff.toDisplayID, leftExternalDesc.id)
        XCTAssertEqual(handoff.preservedTitle, "Plan")
        XCTAssertTrue(handoff.focusPreserved)
        XCTAssertEqual(side.display.id, leftExternalDesc.id)
        XCTAssertTrue(side.isOpen)
        XCTAssertEqual(side.lastContent?.text, "Step 1")

        // Hand off back to primary display.
        let primaryPayload = side.handoffToPrimary()
        XCTAssertFalse(side.isOpen)
        XCTAssertEqual(primaryPayload?.content.text, "Step 1")
    }

    @MainActor
    func testCancellationAndControlGatingBeforeSideDeskShow() async throws {
        let provider = MockTopologyProvider(DisplayTopology(displays: [primaryDesc, rightExternalDesc]))
        let side = SideDesk(rightExternalDesc.desktop, topologyProvider: provider, focusProbe: MockFocusProbe(pid: 700), renderPanel: false)
        let control = HumanControlCoordinator(secureInputCheck: { false })
        let note = MacCommand(action: .document, title: "Notes", text: "Draft")

        // Cancellation before effect.
        let cancelledTask = Task { @MainActor in
            try await Task.sleep(for: .milliseconds(5))
            try side.show(note, host: primaryDesc.desktop, control: control)
        }
        cancelledTask.cancel()
        do {
            try await cancelledTask.value
            XCTFail("Expected cancellation error")
        } catch is CancellationError {}
        XCTAssertFalse(side.isOpen)

        // Privacy pause blocks rendering until resumed.
        control.pauseForPrivacy(.signInPrompt("Please sign in privately"))
        XCTAssertThrowsError(try side.show(note, host: primaryDesc.desktop, control: control)) { error in
            XCTAssertTrue(error.localizedDescription.lowercased().contains("sign-in"))
        }
        control.resumeAfterPrivacyPause()
        try side.show(note, host: primaryDesc.desktop, control: control)
        XCTAssertTrue(side.isOpen)

        // Dedicated Stop blocks rendering until reset.
        control.pressDedicatedStop { side.close() }
        XCTAssertFalse(side.isOpen)
        XCTAssertThrowsError(try side.show(note, host: primaryDesc.desktop, control: control))
        control.resetAfterStop()
        try side.show(note, host: primaryDesc.desktop, control: control)
        XCTAssertTrue(side.isOpen)
    }

    @MainActor
    func testPrimaryTypingPreservedDuringSecondarySideDeskWork() throws {
        let provider = MockTopologyProvider(DisplayTopology(displays: [primaryDesc, rightExternalDesc]))
        let focus = MockFocusProbe(pid: 8888, bundle: "com.apple.Notes", name: "Notes")
        let side = SideDesk(rightExternalDesc.desktop, topologyProvider: provider, focusProbe: focus, renderPanel: false)
        let control = HumanControlCoordinator(secureInputCheck: { false })
        let workerID = UUID()

        let start = control.beginAssistantControl(
            workerID: workerID,
            targetPID: nil,
            displayID: rightExternalDesc.id,
            usesSharedInput: false
        )
        XCTAssertEqual(start, .allowed)

        // Human types and moves mouse on primary display — must not trigger contention.
        XCTAssertNil(control.observeHumanTyping(on: primaryDesc.id, activePID: 8888))
        XCTAssertNil(control.observeHumanPointer(at: CGPoint(x: 400, y: 300), on: primaryDesc.id, buttonDown: true))

        try side.show(MacCommand(action: .document, title: "Side Note", text: "No focus theft"),
                      host: primaryDesc.desktop, control: control, workerID: workerID)
        XCTAssertTrue(side.isOpen)
        XCTAssertEqual(side.lastFocusCheck?.preserved, true)
    }

    @MainActor
    func testSharedPointerContentionAndSingleOwnerInvariant() {
        let clock = VirtualClock()
        let control = HumanControlCoordinator(
            pointerMoveThreshold: 20,
            humanCooldown: .seconds(1),
            clock: { clock.now },
            secureInputCheck: { false }
        )
        let workerA = UUID()
        let workerB = UUID()

        XCTAssertEqual(
            control.beginAssistantControl(
                workerID: workerA,
                targetPID: 1001,
                displayID: primaryDesc.id,
                usesSharedInput: true,
                initialPoint: CGPoint(x: 100, y: 100)
            ),
            .allowed
        )

        // Second assistant cannot simultaneously own shared pointer.
        XCTAssertEqual(
            control.canAssistantAct(workerID: workerB, expectedPID: 1001, currentFrontPID: 1001, displayID: primaryDesc.id, usesSharedInput: true),
            .busyWithAnotherAssistant(ownerWorkerID: workerA)
        )

        // Small jitter below threshold does not cause contention.
        XCTAssertNil(control.observeHumanPointer(at: CGPoint(x: 105, y: 105), on: primaryDesc.id))

        // Deliberate human move triggers contention and yields control.
        let contention = control.observeHumanPointer(at: CGPoint(x: 260, y: 260), on: primaryDesc.id)
        XCTAssertNotNil(contention)
        XCTAssertEqual(control.owner, .human(displayID: primaryDesc.id))

        // Assistant blocked during cooldown.
        let blocked = control.canAssistantAct(workerID: workerA, expectedPID: 1001, currentFrontPID: 1001, displayID: primaryDesc.id, usesSharedInput: true)
        XCTAssertFalse(blocked.isAllowed)

        // After cooldown expires, assistant can resume if frontmost app still matches.
        clock.advance(by: .seconds(2))
        XCTAssertEqual(
            control.canAssistantAct(workerID: workerA, expectedPID: 1001, currentFrontPID: 1001, displayID: primaryDesc.id, usesSharedInput: true),
            .allowed
        )

        // Frontmost app change immediately yields.
        let appChanged = control.canAssistantAct(workerID: workerA, expectedPID: 1001, currentFrontPID: 2002, displayID: primaryDesc.id, usesSharedInput: true)
        XCTAssertEqual(appChanged, .yieldToHuman(.frontmostAppChanged(expectedPID: 1001, actualPID: 2002)))
    }

    @MainActor
    func testPrivateSignInSecureInputAndReleaseIntents() {
        var secureInput = true
        let control = HumanControlCoordinator(secureInputCheck: { secureInput })
        let workerID = UUID()

        let blocked = control.canAssistantAct(workerID: workerID, displayID: primaryDesc.id, usesSharedInput: true)
        XCTAssertEqual(blocked, .pausedForPrivacy(.secureInputActive))

        secureInput = false
        // Still paused until explicit user resume.
        XCTAssertEqual(
            control.canAssistantAct(workerID: workerID, displayID: primaryDesc.id, usesSharedInput: true),
            .pausedForPrivacy(.secureInputActive)
        )
        control.resumeAfterPrivacyPause()
        XCTAssertEqual(
            control.canAssistantAct(workerID: workerID, displayID: primaryDesc.id, usesSharedInput: true),
            .allowed
        )

        XCTAssertNotNil(HumanControlCoordinator.detectPrivacyCue(in: "Sign-in required to play. Please sign in privately."))
        XCTAssertNil(HumanControlCoordinator.detectPrivacyCue(in: "Click New Game to begin."))

        XCTAssertEqual(
            HumanControlCoordinator.detectReleaseIntent("Stop playing the game."),
            .stopTask(phrase: "Stop playing the game.")
        )
        XCTAssertEqual(
            HumanControlCoordinator.detectReleaseIntent("Please let go of the mouse so I can play"),
            .releasePointer(phrase: "Please let go of the mouse so I can play")
        )
        XCTAssertEqual(
            HumanControlCoordinator.detectReleaseIntent("Pause for sign-in"),
            .privateSignIn(phrase: "Pause for sign-in")
        )
    }

    @MainActor
    func testDelayedSpokenHandoffComparedWithDedicatedStop() {
        let clock = VirtualClock()
        let control = HumanControlCoordinator(clock: { clock.now }, secureInputCheck: { false })
        let workerID = UUID()

        _ = control.beginAssistantControl(workerID: workerID, targetPID: 3003, displayID: primaryDesc.id, usesSharedInput: true)
        control.recordHostChange(workerID: workerID, displayID: primaryDesc.id, detail: "Game move")

        // Spoken stop request arrives 1s later.
        clock.advance(by: .seconds(1))
        control.requestRelease(phrase: "Stop playing the game.", displayID: primaryDesc.id)

        // Assistant cannot commit any further host change after release request.
        XCTAssertFalse(control.canAssistantAct(workerID: workerID, expectedPID: 3003, currentFrontPID: 3003, displayID: primaryDesc.id, usesSharedInput: true).isAllowed)

        // Target switches 2.5s after spoken request (delayed handoff).
        clock.advance(by: .milliseconds(2500))
        control.recordTargetChange(detail: "Left game for another app", displayID: primaryDesc.id)

        // Compare with pressing dedicated Stop.
        clock.advance(by: .seconds(1))
        var halted = false
        control.pressDedicatedStop {
            clock.advance(by: .milliseconds(5))
            halted = true
        }
        XCTAssertTrue(halted)

        let metrics = control.handoffComparison()
        XCTAssertEqual(metrics.spokenHandoffDelay, .milliseconds(2500))
        XCTAssertEqual(metrics.postRequestHostDrift, .zero)
        XCTAssertEqual(metrics.postStopHostDrift, .zero)
        XCTAssertEqual(metrics.dedicatedStopLatency, .milliseconds(5))
        XCTAssertEqual(metrics.dedicatedStopWasFaster, true)
    }

    @MainActor
    func testSidePanelFrameUsesWholePointsInsideTheVisibleArea() {
        let areas = [CGRect(x: 0, y: 25, width: 1440, height: 875),
                     CGRect(x: 1440.5, y: 0, width: 1511.3, height: 944.7),
                     CGRect(x: -1920, y: 23, width: 1920, height: 1057),
                     CGRect(x: 0, y: 0, width: 1000.4, height: 700.6)]
        for area in areas {
            let frame = SideDesk.panelFrame(in: area)
            for value in [frame.minX, frame.minY, frame.width, frame.height] {
                XCTAssertEqual(value, value.rounded(), "\(frame) on \(area)")
            }
            XCTAssertLessThanOrEqual(frame.width, 960)
            XCTAssertLessThanOrEqual(frame.height, 680)
            XCTAssertTrue(area.insetBy(dx: -1, dy: -1).contains(frame), "\(frame) on \(area)")
            XCTAssertLessThanOrEqual(abs(frame.midX - area.midX), 1)
            XCTAssertLessThanOrEqual(abs(frame.midY - area.midY), 1)
        }
    }
}
