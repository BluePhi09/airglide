import XCTest
@testable import Airglide

final class StyledRepliesCoachingTests: XCTestCase {
    func testOnScreenAnswersSizingRepositionAndDismissal() throws {
        let reply = Reply(text: "Yes, I can hear you")
        let redAction = try XCTUnwrap(reply.edit("Write that in red"))
        let red = reply.styled(try XCTUnwrap(redAction.style))
        XCTAssertEqual(red.text, "Yes, I can hear you")
        XCTAssertEqual(red.style.ink, 0xFF334F)
        XCTAssertNotEqual(red.reveal, reply.reveal)

        let screen = CGSize(width: 1440, height: 900)
        let beforeSize = ReplyBubble.estimatedSize(for: red, in: screen)

        let bigAction = try XCTUnwrap(red.edit("Can you make it way bigger?"))
        let big = red.styled(try XCTUnwrap(bigAction.style))
        XCTAssertEqual(big.text, "Yes, I can hear you")
        XCTAssertEqual(big.style.ink, 0xFF334F)
        XCTAssertEqual(big.style.size, 3.0, accuracy: 0.001)
        XCTAssertEqual(big.reveal, red.reveal)

        let afterSize = ReplyBubble.estimatedSize(for: big, in: screen)
        XCTAssertGreaterThan(afterSize.width, beforeSize.width)
        XCTAssertGreaterThan(afterSize.height, beforeSize.height)

        let moveAction = try XCTUnwrap(big.edit("Put the text on the bottom and bigger."))
        let moved = big.styled(try XCTUnwrap(moveAction.style))
        XCTAssertEqual(moved.style.placement, .bottom)
        XCTAssertEqual(moved.style.size, 4.0, accuracy: 0.001)
        XCTAssertEqual(moved.style.ink, 0xFF334F)
        XCTAssertEqual(moved.text, reply.text)

        let dismissAction = try XCTUnwrap(moved.edit("Get rid of that"))
        XCTAssertEqual(dismissAction.dismiss, true)

        XCTAssertNil(reply.edit("Don't make it bigger"))
        XCTAssertNil(reply.edit("Make the chart bigger"))
        XCTAssertNil(reply.edit("Write that in red and send the email"))
        XCTAssertNil(reply.edit("不要放大"))
    }

    @MainActor
    func testContextualCoachingAnchoredArrowAndGreenBackground() throws {
        let store = AnnotationStore()
        let display = CGRect(x: 0, y: 0, width: 1440, height: 900)
        let toolFrame = CGRect(x: 18, y: 210, width: 32, height: 32)
        let anchor = ControlAnchor(
            point: CGPoint(x: toolFrame.midX / display.width, y: toolFrame.midY / display.height),
            targetRect: CGRect(
                x: toolFrame.minX / display.width,
                y: toolFrame.minY / display.height,
                width: toolFrame.width / display.width,
                height: toolFrame.height / display.height
            ),
            controlName: "Quick Selection",
            controlRole: "AXButton",
            shortcut: "W",
            appBundleID: "com.adobe.Photoshop"
        )

        let coaching = store.showCoaching(
            text: "Quick Selection (W) is highlighted. Drag across the sharp blossoms to build the selection.",
            title: "Quick Selection",
            shortcut: "W",
            stepNumber: 1,
            anchor: anchor
        )
        XCTAssertEqual(coaching.stepNumber, 1)
        XCTAssertEqual(coaching.title, "Quick Selection")
        XCTAssertEqual(coaching.shortcut, "W")
        XCTAssertEqual(coaching.style.fill, 0xFFFFFF)

        let cardFrame = AnnotationLayout.calloutFrame(for: coaching, in: display.size)
        let targetPt = CGPoint(x: anchor.point.x * display.width, y: anchor.point.y * display.height)
        let arrow = AnnotationLayout.arrowGeometry(from: cardFrame, to: targetPt)
        XCTAssertLessThan(hypot(arrow.tip.x - targetPt.x, arrow.tip.y - targetPt.y), 15)
        XCTAssertTrue(cardFrame.minX >= toolFrame.maxX, "Callout should not cover the left toolbar icon")

        // Non-matching command should fall through without mutating the annotation, allowing retry.
        XCTAssertNil(store.applyLocalEdit("open the layers panel"))
        XCTAssertEqual(store.annotations.first?.style.fill, 0xFFFFFF)

        // Exact follow-up trigger
        let edit = try XCTUnwrap(store.applyLocalEdit("change the background of the text to green"))
        guard case let .restyled(id, updated) = edit else {
            return XCTFail("Expected restyled result, got \(edit)")
        }
        XCTAssertEqual(id, coaching.id)
        XCTAssertEqual(updated.style.fill, 0x38DB79)
        XCTAssertEqual(updated.resolvedArrowRGB, 0x38DB79)
        XCTAssertNotEqual(updated.reveal, coaching.reveal)
        XCTAssertEqual(updated.shortcut, "W")
        XCTAssertEqual(updated.title, "Quick Selection")
        let contrast = abs(ReplyStyle.brightness(updated.style.ink) - ReplyStyle.brightness(updated.style.fill))
        XCTAssertGreaterThanOrEqual(contrast, 55)
    }

    @MainActor
    func testChangedTargetMovedControlAndDeniedAccess() {
        let store = AnnotationStore()
        let display = CGRect(x: 0, y: 0, width: 1440, height: 900)
        let initial = ControlAnchor(
            point: CGPoint(x: 0.03, y: 0.25),
            controlName: "Quick Selection",
            controlRole: "AXButton",
            shortcut: "W",
            appBundleID: "com.adobe.Photoshop"
        )
        _ = store.showCoaching(text: "Use Quick Selection", title: "Quick Selection", anchor: initial)

        // 1. Control moves within the same app -> reanchored
        let movedControl = ControlSnapshot(
            name: "Quick Selection",
            role: "AXButton",
            frame: CGRect(x: 20, y: 360, width: 32, height: 32)
        )
        store.reconcileAnchors(
            snapshots: [movedControl],
            display: display,
            frontmostBundleID: "com.adobe.Photoshop",
            accessGranted: true
        )
        XCTAssertEqual(store.annotations.first?.anchor?.status, .reanchored)
        XCTAssertEqual(store.annotations.first?.anchor?.point.y ?? 0, 376.0 / 900.0, accuracy: 0.001)

        // 2. Frontmost app changes -> stale
        store.reconcileAnchors(
            snapshots: [movedControl],
            display: display,
            frontmostBundleID: "com.apple.TextEdit",
            accessGranted: true
        )
        XCTAssertEqual(store.annotations.first?.anchor?.status, .stale)

        // 3. Return to Photoshop with denied Accessibility access -> stale, no crash
        store.reconcileAnchors(
            controls: [],
            display: display,
            frontmostBundleID: "com.adobe.Photoshop",
            accessGranted: false
        )
        XCTAssertEqual(store.annotations.first?.anchor?.status, .stale)

        // 4. Ambiguous duplicate control names -> stale
        let duplicate = [
            ControlSnapshot(name: "Quick Selection", role: "AXButton", frame: CGRect(x: 20, y: 200, width: 32, height: 32)),
            ControlSnapshot(name: "Quick Selection", role: "AXButton", frame: CGRect(x: 20, y: 260, width: 32, height: 32))
        ]
        store.reconcileAnchors(
            snapshots: duplicate,
            display: display,
            frontmostBundleID: "com.adobe.Photoshop",
            accessGranted: true
        )
        XCTAssertEqual(store.annotations.first?.anchor?.status, .stale)
    }

    @MainActor
    func testVisualDesignProposalLiveChecklistAndRecovery() {
        let store = AnnotationStore()
        let sketch: [AnnotationShape] = [
            AnnotationShape(geometry: .circle(center: CGPoint(x: 0.78, y: 0.35), radius: 0.08), stroke: "black", lineWidth: 3, stage: 0),
            AnnotationShape(geometry: .line(from: CGPoint(x: 0.78, y: 0.35), to: CGPoint(x: 0.83, y: 0.31)), stroke: "red", lineWidth: 2, stage: 1)
        ]
        let items = [
            ChecklistItem(title: "Bold bars, not numerals"),
            ChecklistItem(title: "Broad black hands"),
            ChecklistItem(title: "Red seconds paddle")
        ]

        let proposal = store.showProposal(
            title: "Swiss Railway Clock",
            items: items,
            shapes: sketch,
            anchor: ControlAnchor(point: CGPoint(x: 0.55, y: 0.45), status: .anchored)
        )
        XCTAssertEqual(proposal.verifiedCount, 0)
        XCTAssertFalse(proposal.isComplete)
        XCTAssertFalse(proposal.hasFailures)

        // Record misplaced numerals failure before recovery
        XCTAssertTrue(store.updateChecklist(
            annotationID: proposal.id,
            matchingTitle: "Bold bars, not numerals",
            status: .failed("Numerals scattered outside the dial")
        ))
        XCTAssertTrue(store.annotations[0].hasFailures)
        XCTAssertFalse(store.annotations[0].isComplete)

        // Recover and verify each item against artboard objects
        XCTAssertTrue(store.updateChecklist(
            annotationID: proposal.id,
            matchingTitle: "Bold bars, not numerals",
            status: .verified,
            evidence: "12 bar markers verified on dial; 0 numerals remaining"
        ))
        XCTAssertTrue(store.updateChecklist(
            annotationID: proposal.id,
            matchingTitle: "Broad black hands",
            status: .verified,
            evidence: "Hour and minute paths thickened"
        ))
        XCTAssertTrue(store.updateChecklist(
            annotationID: proposal.id,
            matchingTitle: "Red seconds paddle",
            status: .verified,
            evidence: "Red seconds hand and paddle added"
        ))

        XCTAssertEqual(store.annotations[0].verifiedCount, 3)
        XCTAssertTrue(store.annotations[0].isComplete)
        XCTAssertFalse(store.annotations[0].hasFailures)

        // Final disappearance
        XCTAssertEqual(store.applyLocalEdit("clear the screen"), .clearedAll(1))
        XCTAssertTrue(store.annotations.isEmpty)
    }

    @MainActor
    func testMandarinAnnotationsStagedDrawingResizeOcclusionAndClearScreen() throws {
        let store = AnnotationStore()
        let screen = CGSize(width: 1440, height: 900)

        // Staged drawing (bicycle-like / face marks)
        let stagedShapes: [AnnotationShape] = [
            AnnotationShape(geometry: .circle(center: CGPoint(x: 0.35, y: 0.60), radius: 0.05), stroke: "cyan", stage: 0),
            AnnotationShape(geometry: .circle(center: CGPoint(x: 0.52, y: 0.60), radius: 0.05), stroke: "cyan", stage: 1),
            AnnotationShape(geometry: .polyline(points: [CGPoint(x: 0.35, y: 0.60), CGPoint(x: 0.44, y: 0.50), CGPoint(x: 0.52, y: 0.60)], closed: false), stroke: "white", stage: 2),
            AnnotationShape(geometry: .label(text: "面部区域", at: CGPoint(x: 0.44, y: 0.35), language: "zh-Hans"), stroke: "white", stage: 2)
        ]
        let drawing = store.showDrawing(
            title: "面部与草图",
            shapes: stagedShapes,
            language: "zh-Hans",
            staged: true
        )
        XCTAssertEqual(store.annotations.first(where: { $0.id == drawing.id })?.visibleShapes.count, 1)
        XCTAssertTrue(store.advanceStage(id: drawing.id))
        XCTAssertEqual(store.annotations.first(where: { $0.id == drawing.id })?.visibleShapes.count, 2)
        XCTAssertTrue(store.advanceStage(id: drawing.id))
        XCTAssertEqual(store.annotations.first(where: { $0.id == drawing.id })?.visibleShapes.count, 4)
        XCTAssertFalse(store.advanceStage(id: drawing.id))

        // Settings explanation in Mandarin keeping English UI row separate
        let previewRect = CGRect(x: 420, y: 220, width: 600, height: 420)
        let explanation = store.showCoaching(
            text: "模型速度用于控制回复延迟与质量；当选项显示不可用时，请先核对原始设置行。",
            title: "模型速度说明",
            anchor: ControlAnchor(point: CGPoint(x: 0.45, y: 0.45), status: .anchored),
            style: ReplyStyle(color: "white", background: "black", scale: 2.0, placement: .center),
            sourceLabel: "Model speed",
            language: "zh-Hans"
        )
        XCTAssertEqual(explanation.sourceLabel, "Model speed")
        let beforeFrame = AnnotationLayout.calloutFrame(for: explanation, in: screen)
        let beforeOcclusion = AnnotationLayout.occlusionRatio(of: beforeFrame, over: previewRect)

        // Apply Mandarin "小一点儿" -> smaller size & lower occlusion
        let shrunkResult = try XCTUnwrap(store.applyLocalEdit("小一点儿", targetID: explanation.id))
        guard case let .restyled(_, shrunk) = shrunkResult else {
            return XCTFail("Expected restyled result for 小一点儿")
        }
        XCTAssertEqual(shrunk.style.size, 2.0 / 1.5, accuracy: 0.001)
        let afterFrame = AnnotationLayout.calloutFrame(for: shrunk, in: screen)
        let afterOcclusion = AnnotationLayout.occlusionRatio(of: afterFrame, over: previewRect)
        XCTAssertLessThan(afterFrame.width * afterFrame.height, beforeFrame.width * beforeFrame.height)
        XCTAssertLessThan(afterOcclusion, beforeOcclusion)

        // Mandarin background restyle
        let greenResult = try XCTUnwrap(store.applyLocalEdit("把背景改成绿色", targetID: explanation.id))
        guard case let .restyled(_, green) = greenResult else {
            return XCTFail("Expected restyled result for 把背景改成绿色")
        }
        XCTAssertEqual(green.style.fill, 0x38DB79)
        XCTAssertEqual(green.resolvedArrowRGB, 0x38DB79)

        // Mandarin clear screen
        XCTAssertEqual(store.applyLocalEdit("清屏就可以了"), .clearedAll(2))
        XCTAssertTrue(store.annotations.isEmpty)
    }

    @MainActor
    func testIndependentWorkerOverlaysCancellationAndDocumentNonMutation() async throws {
        // Controlled scratch document fixture to verify editing annotations never mutates it
        let scratchURL = FileManager.default.temporaryDirectory
            .appendingPathComponent("airglide-n13-doc-\(UUID().uuidString).txt")
        let originalData = Data("Controlled scratch document content\nLine 2\n".utf8)
        try originalData.write(to: scratchURL)
        defer { try? FileManager.default.removeItem(at: scratchURL) }
        let originalAttributes = try FileManager.default.attributesOfItem(atPath: scratchURL.path)
        let originalModDate = originalAttributes[.modificationDate] as? Date

        let store = AnnotationStore()
        let workerA = UUID()
        let workerB = UUID()

        let a = store.showCoaching(text: "Worker A note", workerID: workerA)
        let b = store.showCoaching(text: "Worker B note", workerID: workerB)
        XCTAssertEqual(store.annotations.count, 2)

        _ = store.applyLocalEdit("make it bigger and red", workerID: workerA)
        XCTAssertEqual(store.annotations.first(where: { $0.id == a.id })?.style.ink, 0xFF334F)
        XCTAssertEqual(store.annotations.first(where: { $0.id == b.id })?.style.ink, 0x000000)

        // Selective dismissal of workerA leaves workerB intact
        XCTAssertEqual(store.dismiss(workerID: workerA), 1)
        XCTAssertEqual(store.annotations.map(\.id), [b.id])

        // Staged animation cancellation
        let staged = store.showDrawing(
            shapes: [
                AnnotationShape(geometry: .line(from: .zero, to: CGPoint(x: 0.2, y: 0.2)), stage: 0),
                AnnotationShape(geometry: .line(from: CGPoint(x: 0.2, y: 0.2), to: CGPoint(x: 0.4, y: 0.4)), stage: 1),
                AnnotationShape(geometry: .line(from: CGPoint(x: 0.4, y: 0.4), to: CGPoint(x: 0.6, y: 0.6)), stage: 2)
            ],
            staged: true
        )
        store.playStages(id: staged.id, interval: .milliseconds(500))
        store.cancelStaging(id: staged.id)
        try await Task.sleep(for: .milliseconds(50))
        XCTAssertEqual(store.annotations.first(where: { $0.id == staged.id })?.visibleStage, 0)

        _ = store.dismissAll()
        XCTAssertTrue(store.annotations.isEmpty)

        // Verify scratch document is completely untouched
        let finalData = try Data(contentsOf: scratchURL)
        let finalAttributes = try FileManager.default.attributesOfItem(atPath: scratchURL.path)
        let finalModDate = finalAttributes[.modificationDate] as? Date
        XCTAssertEqual(finalData, originalData)
        XCTAssertEqual(finalModDate, originalModDate)
    }
}
