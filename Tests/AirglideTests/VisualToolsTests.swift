import AppKit
import XCTest
@testable import Airglide

private final class StubCaptureProvider: ScreenCaptureProvider, @unchecked Sendable {
    var permitted: Bool
    var failCountBeforeSuccess: Int
    var failureMessage: String
    var pngData: Data
    var pixelSize: CGSize
    var delay: Duration?
    private(set) var attempts = 0

    init(permitted: Bool = true,
         failCountBeforeSuccess: Int = 0,
         failureMessage: String = "Transient capture error",
         pngData: Data = Data([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4]),
         pixelSize: CGSize = CGSize(width: 640, height: 420),
         delay: Duration? = nil) {
        self.permitted = permitted
        self.failCountBeforeSuccess = failCountBeforeSuccess
        self.failureMessage = failureMessage
        self.pngData = pngData
        self.pixelSize = pixelSize
        self.delay = delay
    }

    func hasPermission() -> Bool { permitted }

    func captureRegion(_ normalizedRect: CGRect, on display: Desktop) async throws -> (pngData: Data, pixelSize: CGSize) {
        try Task.checkCancellation()
        attempts += 1
        if let delay {
            try await Task.sleep(for: delay)
            try Task.checkCancellation()
        }
        guard permitted else {
            throw UserIssue("Allow Screen Recording in System Settings before capturing a screen region.")
        }
        if attempts <= failCountBeforeSuccess {
            throw UserIssue(failureMessage)
        }
        let width = max(1, (normalizedRect.width * pixelSize.width).rounded())
        let height = max(1, (normalizedRect.height * pixelSize.height).rounded())
        return (pngData, CGSize(width: width, height: height))
    }
}

private final class StubVideoRecorder: RegionVideoRecorder, @unchecked Sendable {
    var measuredDuration: TimeInterval
    var delay: Duration?
    private(set) var recordedDestinations: [URL] = []

    init(measuredDuration: TimeInterval = 3.0, delay: Duration? = nil) {
        self.measuredDuration = measuredDuration
        self.delay = delay
    }

    func recordRegion(_ normalizedRect: CGRect,
                      duration: TimeInterval,
                      on display: Desktop,
                      destination: URL) async throws -> RecordedClip {
        try Task.checkCancellation()
        if let delay {
            try await Task.sleep(for: delay)
            try Task.checkCancellation()
        }
        let bytes = Data("FAKE-MOV-\(UUID().uuidString)".utf8)
        try bytes.write(to: destination, options: .atomic)
        recordedDestinations.append(destination)
        return RecordedClip(
            url: destination,
            normalizedRect: normalizedRect,
            requestedDuration: duration,
            measuredDuration: measuredDuration,
            fileSizeBytes: bytes.count,
            frameCount: max(1, Int(measuredDuration * 10)),
            sha256Hex: VisualGeometry.sha256Hex(bytes),
            isNewFile: true
        )
    }
}

@MainActor
final class VisualToolsTests: XCTestCase {
    private var tempDir: URL!

    override func setUpWithError() throws {
        tempDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("AirglideVisualTests-\(UUID().uuidString.prefix(8))", isDirectory: true)
        try FileManager.default.createDirectory(at: tempDir, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        if let tempDir {
            try? FileManager.default.removeItem(at: tempDir)
        }
    }

    private func testDesktop() throws -> Desktop {
        Desktop(screen: try XCTUnwrap(NSScreen.main))
    }

    private func makeTools(capture: StubCaptureProvider = StubCaptureProvider(),
                           recorder: StubVideoRecorder = StubVideoRecorder(),
                           sleep: @escaping @Sendable (Duration) async throws -> Void = { _ in try Task.checkCancellation() }) -> VisualTools {
        VisualTools(capture: capture, recorder: recorder, outputDirectory: tempDir, sleep: sleep)
    }

    // MARK: - Contract & Strict Intent Parsing

    func testContractDefaultInitAndStrictAccepts() {
        let defaultInstance = VisualTools()
        XCTAssertNil(defaultInstance.lastArtifactURL)

        let accepted = [
            "Can you overlay this on top of that elevation map?",
            "clear elevation overlay",
            "validate elevation overlay",
            "take a screenshot of this chart",
            "take a screenshot of this chart and reply to Leah saying six or seven days",
            "capture region 0.1,0.1,0.5,0.5",
            "record a 3-second video of the animation for Kate",
            "draw what we talk about in a graphical way, live",
            "add to diagram: Model under Speed",
            "revise diagram node Model to Model latency",
            "stop drawing in Excalidraw",
            "export diagram",
            "Give Peter a countdown",
            "draw a freehand portrait of Peter",
            "add a moustache and dark glasses to the portrait",
            "add canvas task: Check export file",
            "stop portrait transcription"
        ]
        for input in accepted {
            XCTAssertTrue(VisualTools.accepts(input), "Expected accepts=true for: \(input)")
        }

        let rejected = [
            "open Notes",
            "write a note saying Hello",
            "calculate 45*9",
            "make it a bar chart",
            "click 7 in Calculator",
            "can you hear me?",
            "stop",
            "stop listening",
            "start my morning playlist",
            "zoom in 10 percent"
        ]
        for input in rejected {
            XCTAssertFalse(VisualTools.accepts(input), "Expected accepts=false for: \(input)")
        }
    }

    // MARK: - Route, Terrain & Derived Chart Overlay

    func testRouteOverlayValidationRecordsMismatchesAndRendersWithoutAccumulation() throws {
        let tools = makeTools()
        let profile = [
            ElevationPoint(distance: 0.0, elevation: 120),
            ElevationPoint(distance: 10.0, elevation: 540),
            ElevationPoint(distance: 22.5, elevation: 1160),
            ElevationPoint(distance: 35.0, elevation: 720),
            ElevationPoint(distance: 46.9, elevation: 180)
        ]
        let bands = [
            OverlayBand(label: "Day 1", detail: "4h 30m", start: 0.0, end: 8.5),
            OverlayBand(label: "Day 2", detail: "5h 10m", start: 8.5, end: 17.0),
            OverlayBand(label: "Day 3", detail: "6h 00m", start: 17.0, end: 26.5),
            OverlayBand(label: "Day 4", detail: "5h 20m", start: 26.5, end: 35.0),
            OverlayBand(label: "Day 5", detail: "4h 05m", start: 35.0, end: 42.0)
        ]
        let overlay = try RouteOverlayData(
            title: "Coastal Trail 5-Day Itinerary",
            distanceUnit: .miles,
            elevationUnit: .feet,
            declaredTotalDistance: 68.3,
            declaredHighPoint: 1160,
            profile: profile,
            bands: bands
        )

        let (url, validation) = try tools.applyRouteOverlay(overlay)
        XCTAssertTrue(FileManager.default.fileExists(atPath: url.path))
        XCTAssertGreaterThan(try Data(contentsOf: url).count, 1000)
        XCTAssertFalse(validation.isConsistent)
        XCTAssertEqual(validation.bandCount, 5)
        XCTAssertEqual(validation.profileDistance, 46.9, accuracy: 0.01)
        XCTAssertEqual(validation.profileHighPoint, 1160, accuracy: 0.01)
        XCTAssertEqual(try XCTUnwrap(validation.mileageMismatch), 21.4, accuracy: 0.05)
        XCTAssertTrue(validation.warnings.contains { $0.contains("68.3 mi") && $0.contains("46.9 mi") })
        XCTAssertTrue(validation.warnings.contains { $0.contains("ends early") })

        // Revising with corrected mapping replaces overlay cleanly (no band accumulation).
        let correctedBands = [
            OverlayBand(label: "Day 1", detail: "4h 30m", start: 0.0, end: 9.4),
            OverlayBand(label: "Day 2", detail: "5h 10m", start: 9.4, end: 18.8),
            OverlayBand(label: "Day 3", detail: "6h 00m", start: 18.8, end: 28.2),
            OverlayBand(label: "Day 4", detail: "5h 20m", start: 28.2, end: 37.6),
            OverlayBand(label: "Day 5", detail: "4h 05m", start: 37.6, end: 46.9)
        ]
        let corrected = try RouteOverlayData(
            title: "Coastal Trail Corrected",
            distanceUnit: .miles,
            elevationUnit: .feet,
            declaredTotalDistance: 46.9,
            declaredHighPoint: 1160,
            profile: profile,
            bands: correctedBands
        )
        let (_, cleanValidation) = try tools.applyRouteOverlay(corrected)
        XCTAssertTrue(cleanValidation.isConsistent)
        XCTAssertEqual(tools.routeOverlay?.bands.count, 5)
        XCTAssertEqual(tools.routeOverlay?.title, "Coastal Trail Corrected")

        // Clearing removes active overlay.
        _ = tools.clearRouteOverlay()
        XCTAssertNil(tools.routeOverlay)

        // Unit conversion sanity check + baseline ChartArt compatibility.
        XCTAssertEqual(try XCTUnwrap(RouteUnit.miles.convert(10, to: .kilometers)), 16.09344, accuracy: 0.001)
        XCTAssertNil(RouteUnit.miles.convert(10, to: .feet))
        let baselineChart = try ChartData(MacCommand(action: .bar, title: "Trips", labels: ["A", "B"], values: [12, 24]), previous: nil)
        let rendered = try ChartArtRenderer.renderPNG(ChartArt(data: baselineChart))
        XCTAssertGreaterThan(rendered.data.count, 500)
    }

    func testDetectsUnitMismatchAndOverlappingBands() throws {
        let profile = [ElevationPoint(distance: 0, elevation: 100), ElevationPoint(distance: 20, elevation: 500)]
        let bands = [
            OverlayBand(label: "Leg 1", start: 0, end: 12, unit: .kilometers),
            OverlayBand(label: "Leg 2", start: 10, end: 20)
        ]
        let overlay = try RouteOverlayData(title: "Mixed", distanceUnit: .miles, elevationUnit: .feet, profile: profile, bands: bands)
        let validation = overlay.validate()
        XCTAssertFalse(validation.isConsistent)
        XCTAssertTrue(validation.warnings.contains { $0.contains("km instead of mi") })
        XCTAssertTrue(validation.warnings.contains { $0.contains("overlaps") })
    }

    // MARK: - Capture Region, Transfer to Mail Draft & Region Video

    func testCaptureRegionAndTransferToUnsentMailDraft() async throws {
        let chart = try ChartData(MacCommand(action: .bar, title: "Route", labels: ["D1", "D2"], values: [10, 14]), previous: nil)
        let chartPNG = try ChartArtRenderer.renderPNG(ChartArt(data: chart)).data
        let captureStub = StubCaptureProvider(pngData: chartPNG, pixelSize: CGSize(width: 1000, height: 600))
        let tools = makeTools(capture: captureStub)
        let display = try testDesktop()

        let reply = try await tools.perform(
            "take a screenshot of this chart 0.1,0.1,0.8,0.7 and reply to Leah saying Let's plan six or seven days",
            display: display
        )
        XCTAssertTrue(reply.contains("Leah"))
        let captured = try XCTUnwrap(tools.lastCapture)
        XCTAssertEqual(captured.pixelSize.width, 800, accuracy: 1)
        XCTAssertEqual(captured.pixelSize.height, 420, accuracy: 1)

        let draft = try XCTUnwrap(tools.lastDraft)
        XCTAssertEqual(draft.recipient, "Leah")
        XCTAssertFalse(draft.isSent)
        XCTAssertTrue(draft.isNewAttachment)
        XCTAssertEqual(draft.attachmentContentType, "image/png")

        let eml = try String(contentsOf: draft.draftURL, encoding: .utf8)
        XCTAssertTrue(eml.contains("To: Leah"))
        XCTAssertTrue(eml.contains("X-Unsent: 1"))
        XCTAssertTrue(eml.contains("Content-Disposition: inline;"))
        XCTAssertTrue(eml.contains("six or seven days"))

        // If the same hash already existed in a quoted thread, transfer flags isNewAttachment == false.
        tools.registerQuotedAttachmentHash(captured.sha256Hex)
        let duplicateDraft = try tools.transferCaptureToDraft(captured, recipient: "Leah", subject: "Re: Route", body: "Retry")
        XCTAssertFalse(duplicateDraft.isNewAttachment)
        XCTAssertFalse(duplicateDraft.isSent)
    }

    func testDeniedAccessInvalidCropChangedTargetRetriesAndCancellation() async throws {
        let display = try testDesktop()

        // Denied Screen Recording access
        let deniedTools = makeTools(capture: StubCaptureProvider(permitted: false))
        do {
            _ = try await deniedTools.captureRegion(CGRect(x: 0.1, y: 0.1, width: 0.5, height: 0.5), display: display)
            XCTFail("Expected Screen Recording permission error")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("Screen Recording"))
        }

        // Invalid crop boundaries
        let validTools = makeTools()
        do {
            _ = try await validTools.captureRegion(CGRect(x: 0.8, y: 0.8, width: 0.5, height: 0.5), display: display)
            XCTFail("Expected out-of-bounds crop error")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("0...1"))
        }

        // Changed display target must NOT retry
        let changedStub = StubCaptureProvider(failCountBeforeSuccess: 2, failureMessage: "Display target changed before capture.")
        let changedTools = makeTools(capture: changedStub)
        do {
            _ = try await changedTools.captureRegion(CGRect(x: 0.1, y: 0.1, width: 0.5, height: 0.5), display: display, retries: 2)
            XCTFail("Expected changed display target error")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("Display target changed"))
            XCTAssertEqual(changedStub.attempts, 1)
        }

        // Transient capture failure succeeds on retry
        let flakyStub = StubCaptureProvider(failCountBeforeSuccess: 1, failureMessage: "Temporary frame drop")
        let retryTools = makeTools(capture: flakyStub)
        let recovered = try await retryTools.captureRegion(CGRect(x: 0.1, y: 0.1, width: 0.5, height: 0.5), display: display, retries: 1)
        XCTAssertEqual(flakyStub.attempts, 2)
        XCTAssertTrue(FileManager.default.fileExists(atPath: recovered.url.path))

        // Cancellation mid-capture
        let slowStub = StubCaptureProvider(delay: .seconds(5))
        let cancelTools = makeTools(capture: slowStub)
        let task = Task {
            try await cancelTools.captureRegion(CGRect(x: 0.1, y: 0.1, width: 0.5, height: 0.5), display: display)
        }
        try await Task.sleep(for: .milliseconds(30))
        task.cancel()
        do {
            _ = try await task.value
            XCTFail("Expected CancellationError")
        } catch is CancellationError {
            XCTAssertNil(cancelTools.lastCapture)
        }
    }

    func testRegionVideoRecordingVerifiesNewFileAndDurationForKate() async throws {
        let display = try testDesktop()
        let recorder = StubVideoRecorder(measuredDuration: 3.12)
        let tools = makeTools(recorder: recorder)

        let result = try await tools.perform("record a 3-second video of the animation for Kate", display: display)
        XCTAssertTrue(result.contains("3.12s"))
        XCTAssertTrue(result.contains("Kate"))

        let clip = try XCTUnwrap(tools.lastClip)
        XCTAssertTrue(clip.isNewFile)
        XCTAssertEqual(clip.requestedDuration, 3.0, accuracy: 0.01)
        XCTAssertEqual(clip.measuredDuration, 3.12, accuracy: 0.01)
        XCTAssertTrue(FileManager.default.fileExists(atPath: clip.url.path))

        let draft = try XCTUnwrap(tools.lastDraft)
        XCTAssertEqual(draft.recipient, "Kate")
        XCTAssertFalse(draft.isSent)
        XCTAssertEqual(draft.attachmentContentType, "video/quicktime")
    }

    // MARK: - Live Discussion Diagramming & Stop Control

    func testLiveDiagramTracksTopicsRevisesWithoutDuplicationStopsAndExportsExcalidraw() async throws {
        let display = try testDesktop()
        let tools = makeTools()

        _ = try await tools.perform("draw what we talk about in a graphical way, live", display: display)
        XCTAssertTrue(tools.diagram.isDrawing)

        _ = try await tools.perform("add to diagram: Model under Speed", display: display)
        _ = try await tools.perform("add to diagram: Network under Speed", display: display)
        _ = try await tools.perform("add to diagram: Client under Speed", display: display)
        _ = try await tools.perform("add red summary to diagram: Latency budget", display: display)

        XCTAssertEqual(tools.diagram.topicOrder, ["Speed", "Model", "Network", "Client", "Latency budget"])
        XCTAssertEqual(tools.diagram.nodes.count, 5)
        XCTAssertEqual(tools.diagram.edges.count, 3)

        // Revise wording in place without duplicating node.
        _ = try await tools.perform("revise diagram node Model to Model inference", display: display)
        XCTAssertEqual(tools.diagram.nodes.count, 5)
        XCTAssertTrue(tools.diagram.nodes.contains { $0.label == "Model inference" })

        // Export valid Excalidraw v2 JSON and PNG.
        let excalidrawURL = try tools.exportDiagram(format: .excalidraw)
        let jsonObject = try XCTUnwrap(JSONSerialization.jsonObject(with: try Data(contentsOf: excalidrawURL)) as? [String: Any])
        XCTAssertEqual(jsonObject["type"] as? String, "excalidraw")
        XCTAssertEqual(jsonObject["version"] as? Int, 2)
        let elements = try XCTUnwrap(jsonObject["elements"] as? [[String: Any]])
        XCTAssertTrue(elements.contains { $0["type"] as? String == "rectangle" })
        XCTAssertTrue(elements.contains { $0["type"] as? String == "arrow" })

        let pngURL = try tools.exportDiagram(format: .png)
        XCTAssertGreaterThan(try Data(contentsOf: pngURL).count, 1000)

        // "stop drawing in Excalidraw" must strictly end new additions.
        _ = try await tools.perform("stop drawing in Excalidraw", display: display)
        XCTAssertFalse(tools.diagram.isDrawing)
        do {
            _ = try await tools.perform("add to diagram: After stop under Speed", display: display)
            XCTFail("Expected additions after stop drawing to fail")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("stopped"))
            XCTAssertEqual(tools.diagram.nodes.count, 5)
        }
    }

    // MARK: - Countdown Reference, Portrait & Persistent Annotations

    func testCountdownReferencePortraitRevisionWithoutAccumulationAndPersistentAnnotations() async throws {
        let display = try testDesktop()
        let tools = makeTools()
        var ticks: [Int] = []

        let ref1 = try await tools.runCountdownAndCaptureReference(
            subject: "Peter",
            seconds: 3,
            region: CGRect(x: 0.05, y: 0.1, width: 0.3, height: 0.4),
            display: display,
            onTick: { ticks.append($0) }
        )
        XCTAssertEqual(ticks, [3, 2, 1])
        XCTAssertEqual(ref1.subject, "Peter")
        XCTAssertTrue(tools.portrait.regions.areDisjoint)

        // Add separate persistent annotations (task list + note + transcript).
        _ = try await tools.perform("add canvas task: Keep task list visible", display: display)
        _ = try await tools.perform("add canvas note: Answers stay on right panel", display: display)
        _ = try await tools.perform("transcribe to canvas: Initial pose approved", display: display)
        XCTAssertEqual(tools.portrait.annotations.count, 3)

        // Draw freehand portrait.
        _ = try await tools.perform("draw a freehand portrait of Peter", display: display)
        let initialCount = tools.portrait.features.count
        XCTAssertEqual(initialCount, 7)
        XCTAssertTrue(tools.portrait.features.contains { $0.kind == .glasses })

        // Revise portrait: add moustache + dark glasses (replaces glasses layer without eyewear accumulation!).
        _ = try await tools.perform("add a moustache and dark glasses to the portrait", display: display)
        XCTAssertEqual(tools.portrait.features.count, initialCount + 1)
        XCTAssertTrue(tools.portrait.features.contains { $0.kind == .moustache })
        XCTAssertTrue(tools.portrait.features.contains { $0.kind == .darkGlasses })
        XCTAssertFalse(tools.portrait.features.contains { $0.kind == .glasses })

        // Separate annotations must remain completely untouched after portrait revisions & reference replacement!
        XCTAssertEqual(tools.portrait.annotations.count, 3)

        // Export editable SVG separately from rendered PNG.
        let svgURL = try tools.exportPortraitSVG()
        let svg = try String(contentsOf: svgURL, encoding: .utf8)
        XCTAssertTrue(svg.contains("<svg"))
        XCTAssertTrue(svg.contains(#"id="moustache""#))
        XCTAssertTrue(svg.contains(#"id="eyewear""#))

        // Undo restores earlier portrait revision while keeping annotations.
        _ = try await tools.perform("undo portrait", display: display)
        XCTAssertFalse(tools.portrait.features.contains { $0.kind == .moustache })
        XCTAssertEqual(tools.portrait.annotations.count, 3)

        // Stopping transcript annotation capture blocks new transcript items while preserving earlier ones.
        _ = try await tools.perform("stop portrait transcription", display: display)
        XCTAssertFalse(tools.portrait.annotationCaptureEnabled)
        XCTAssertEqual(tools.portrait.annotations.count, 3)
        do {
            _ = try await tools.perform("transcribe to canvas: Should be blocked", display: display)
            XCTFail("Expected blocked transcript annotation")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("stopped"))
            XCTAssertEqual(tools.portrait.annotations.count, 3)
        }
    }

    func testCountdownCancellationStopsBeforeCapture() async throws {
        let display = try testDesktop()
        let captureStub = StubCaptureProvider()
        let tools = makeTools(capture: captureStub, sleep: { _ in try await Task.sleep(for: .seconds(5)) })

        let task = Task {
            try await tools.runCountdownAndCaptureReference(
                subject: "Peter",
                seconds: 3,
                region: CGRect(x: 0.05, y: 0.1, width: 0.3, height: 0.4),
                display: display
            )
        }
        try await Task.sleep(for: .milliseconds(30))
        task.cancel()
        do {
            _ = try await task.value
            XCTFail("Expected CancellationError")
        } catch is CancellationError {
            XCTAssertEqual(captureStub.attempts, 0)
            XCTAssertNil(tools.portrait.reference)
        }
    }

    // MARK: - Worker Fork Isolation

    func testForkIsolatesParallelWorkerState() throws {
        let workerA = makeTools()
        _ = workerA.startLiveDiagram(title: "Worker A")
        _ = try workerA.ingestDiscussionTopic("Audio")

        let workerB = workerA.fork()
        _ = try workerB.ingestDiscussionTopic("Video")
        _ = workerB.stopLiveDiagram()

        XCTAssertTrue(workerA.diagram.isDrawing)
        XCTAssertEqual(workerA.diagram.nodes.count, 1)
        XCTAssertFalse(workerB.diagram.isDrawing)
        XCTAssertEqual(workerB.diagram.nodes.count, 2)
    }

    func testLiveRegionVideoRecorderEncodesAndInspectsActualDuration() async throws {
        let display = try testDesktop()
        let chart = try ChartData(MacCommand(action: .donut, title: "Frames", labels: ["A", "B"], values: [3, 7]), previous: nil)
        let rendered = try ChartArtRenderer.renderPNG(ChartArt(data: chart), scale: 0.5)
        let frameStub = StubCaptureProvider(pngData: rendered.data, pixelSize: rendered.size)
        let realRecorder = LiveRegionVideoRecorder(capture: frameStub, fps: 5)
        let tools = VisualTools(capture: frameStub, recorder: realRecorder, outputDirectory: tempDir)

        let (clip, draft) = try await tools.recordRegionVideo(
            CGRect(x: 0.1, y: 0.1, width: 0.5, height: 0.5),
            duration: 0.6,
            display: display,
            recipient: "Kate",
            subject: "Animation clip"
        )
        XCTAssertTrue(FileManager.default.fileExists(atPath: clip.url.path))
        XCTAssertGreaterThan(clip.fileSizeBytes, 500)
        XCTAssertGreaterThan(clip.measuredDuration, 0.2)
        XCTAssertGreaterThanOrEqual(clip.frameCount, 2)
        XCTAssertTrue(clip.isNewFile)
        XCTAssertEqual(draft?.recipient, "Kate")
        XCTAssertEqual(draft?.isSent, false)
    }
}
