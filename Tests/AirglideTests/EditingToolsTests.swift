import AppKit
import AVFoundation
import XCTest
@testable import Airglide

private final class MockShortcutHost: ShortcutHostAdapter {
    var installed: [String] = []
    var outcome: ShortcutRunOutcome = .permissionRequired(prompt: "Allow Shortcuts to access macstories.net?")
    var lastRunName: String?

    func listInstalledShortcuts() async throws -> [String] {
        installed
    }

    func runShortcut(named name: String) async throws -> ShortcutRunOutcome {
        lastRunName = name
        return outcome
    }
}

final class EditingToolsTests: XCTestCase {
    private var tempDir: URL!

    override func setUpWithError() throws {
        tempDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("airglide-n19-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: tempDir, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        if let tempDir {
            try? FileManager.default.removeItem(at: tempDir)
        }
    }

    @MainActor
    private func testDesktop() throws -> Desktop {
        Desktop(screen: try XCTUnwrap(NSScreen.main))
    }

    private func makeSyntheticClip(name: String, durationSeconds: Double = 3.0) async throws -> URL {
        try XCTSkipUnless(LocalProcess.ffmpeg.isInstalled, "ffmpeg is not installed on this Mac.")
        let url = tempDir.appendingPathComponent(name)
        _ = try await LocalProcess.ffmpeg.run([
            "-v", "error", "-y",
            "-f", "lavfi", "-i", "testsrc=duration=\(durationSeconds):size=320x180:rate=24",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=\(durationSeconds)",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-shortest", url.path
        ])
        return url
    }

    private func makeUnderexposedPhoto(name: String) throws -> URL {
        let url = tempDir.appendingPathComponent(name)
        let width = 160
        let height = 120
        guard let space = CGColorSpace(name: CGColorSpace.sRGB),
              let ctx = CGContext(
                data: nil, width: width, height: height, bitsPerComponent: 8,
                bytesPerRow: width * 4, space: space,
                bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
              ) else {
            throw UserIssue("Could not create test image context.")
        }
        ctx.setFillColor(red: 0.14, green: 0.15, blue: 0.17, alpha: 1)
        ctx.fill(CGRect(x: 0, y: 0, width: width, height: height))
        ctx.setFillColor(red: 0.24, green: 0.22, blue: 0.20, alpha: 1)
        ctx.fillEllipse(in: CGRect(x: 40, y: 20, width: 80, height: 80))
        let cg = try XCTUnwrap(ctx.makeImage())
        let png = try XCTUnwrap(NSBitmapImageRep(cgImage: cg).representation(using: .png, properties: [:]))
        try png.write(to: url)
        return url
    }

    // MARK: - Contract: Strict accepts(_:)

    @MainActor
    func testAcceptsIsStrictAndActionable() {
        XCTAssertTrue(EditingTools.accepts("Open the shader tool"))
        XCTAssertTrue(EditingTools.accepts("have it rotate across different axes"))
        XCTAssertTrue(EditingTools.accepts("Make a two-by-two grid"))
        XCTAssertTrue(EditingTools.accepts("Make a new square document"))
        XCTAssertTrue(EditingTools.accepts("Could you draw a clock"))
        XCTAssertTrue(EditingTools.accepts("Make that the current time"))
        XCTAssertTrue(EditingTools.accepts("Can you move the seconds hand?"))
        XCTAssertTrue(EditingTools.accepts("Let's export this and title it I Love Me"))
        XCTAssertTrue(EditingTools.accepts("No, I don't like that. Go back."))
        XCTAssertTrue(EditingTools.accepts("I want you to create a shortcut to get the latest items from the MacStories RSS feed"))
        XCTAssertTrue(EditingTools.accepts("Go to an online editor and edit this photo /tmp/dog.png"))

        XCTAssertFalse(EditingTools.accepts("What is a shader?"))
        XCTAssertFalse(EditingTools.accepts("How do I create a shortcut?"))
        XCTAssertFalse(EditingTools.accepts("Don't raise the volume by two."))
        XCTAssertFalse(EditingTools.accepts("Never export this video."))
        XCTAssertFalse(EditingTools.accepts("What's the weather in Chicago?"))
    }

    // MARK: - Accessible editing, relative values, pauses and undo

    func testAccessibleMovieEditParsing() throws {
        XCTAssertEqual(MovieEdit.parse("15:50", last: nil), .seek(950))
        XCTAssertEqual(MovieEdit.parse("Um... go to 1:40", last: nil), .seek(100))
        XCTAssertEqual(MovieEdit.parse("Zoom on Danny", last: nil), .adjust(.zoom, 15, relative: true))
        XCTAssertEqual(MovieEdit.parse("Go ten more", last: .zoom), .adjust(.zoom, 10, relative: true))
        XCTAssertEqual(MovieEdit.parse("No, I don't like that. Go back.", last: .saturation), .undo)
        XCTAssertEqual(MovieEdit.parse("Raise Steve's audio by two", last: nil), .adjust(.volume, 2, relative: true))
        XCTAssertNil(MovieEdit.parse("Don't raise the volume by two", last: .volume))

        let sequence = MovieEdit.parseSequence("saturation 130 and exposure one", last: nil)
        XCTAssertEqual(sequence, [
            .adjust(.saturation, 130, relative: false),
            .adjust(.exposure, 1, relative: false)
        ])
    }

    @MainActor
    func testMovieEditingExportCancelRetryAndVerify() async throws {
        let display = try testDesktop()
        let clipA = try await makeSyntheticClip(name: "ClipA.mp4", durationSeconds: 3.0)
        let clipB = try await makeSyntheticClip(name: "ClipB.mp4", durationSeconds: 2.0)

        let tools = EditingTools(outputDirectory: tempDir, headlessMovie: true)
        defer { tools.close() }

        let opened = try await tools.perform("open clip \(clipA.path)", display: display)
        XCTAssertTrue(opened.contains("ClipA"))

        _ = try await tools.perform("go to 0:01", display: display)
        XCTAssertEqual(tools.studio.state.position, 1.0, accuracy: 0.01)

        _ = try await tools.perform("Cut there", display: display)
        XCTAssertEqual(tools.studio.state.start, 1.0, accuracy: 0.01)

        _ = try await tools.perform("Zoom on Danny", display: display)
        _ = try await tools.perform("Go ten more", display: display)
        XCTAssertEqual(tools.studio.state.zoom, 125.0, accuracy: 0.01)
        XCTAssertEqual(tools.studio.state.last, .zoom)

        _ = try await tools.perform("saturation 130 and exposure one", display: display)
        XCTAssertEqual(tools.studio.state.saturation, 130.0, accuracy: 0.01)
        XCTAssertEqual(tools.studio.state.exposure, 1.0, accuracy: 0.01)

        _ = try await tools.perform("No, I don't like that. Go back.", display: display)
        XCTAssertEqual(tools.studio.state.exposure, 0.0, accuracy: 0.01)
        XCTAssertEqual(tools.studio.state.saturation, 130.0, accuracy: 0.01)

        // Premature export -> cancel -> retry with corrected title "I Love Me"
        let prematureTask = Task { @MainActor in
            try await tools.perform("Export as Premature Draft", display: display)
        }
        try await Task.sleep(for: .milliseconds(25))
        let canceledTitle = tools.studio.cancelExport()
        do {
            _ = try await prematureTask.value
        } catch is CancellationError {
            // Expected when canceled mid-flight
        }
        if canceledTitle != nil {
            XCTAssertEqual(tools.studio.exportStatus, .canceled(title: "Premature Draft"))
        }

        let exportReply = try await tools.perform("Let's export this and title it I Love Me", display: display)
        XCTAssertTrue(exportReply.contains("I Love Me.mp4"))
        let report = try XCTUnwrap(tools.studio.lastExportReport)
        XCTAssertTrue(report.isPlayable)
        XCTAssertTrue(report.hasVideo)
        XCTAssertTrue(report.hasAudio)
        XCTAssertEqual(report.duration, 2.0, accuracy: 0.35)
        XCTAssertTrue(FileManager.default.fileExists(atPath: report.url.path))

        let verifiedReply = try await tools.perform("verify export", display: display)
        XCTAssertTrue(verifiedReply.contains("I Love Me.mp4"))
        XCTAssertTrue(verifiedReply.contains("audio ok"))

        let playReply = try await tools.perform("Play it", display: display)
        XCTAssertTrue(playReply.contains("Playing I Love Me.mp4"))
        XCTAssertNotNil(tools.studio.player)

        // Changed target resets clip state cleanly
        let switched = try await tools.perform("open clip \(clipB.path)", display: display)
        XCTAssertTrue(switched.contains("ClipB"))
        XCTAssertEqual(tools.studio.state.zoom, 100.0)
        XCTAssertNil(tools.studio.exported)
    }

    // MARK: - Shader code and live visual iteration

    @MainActor
    func testShaderIterationGridCountAndSeparateSave() async throws {
        let display = try testDesktop()
        let tools = EditingTools(outputDirectory: tempDir)

        _ = try await tools.perform("Open the shader tool", display: display)
        _ = try await tools.perform("Use reds and blues for the shader", display: display)
        _ = try await tools.perform("Have it rotate across different axes", display: display)
        let gridReply = try await tools.perform("Make a two-by-two grid", display: display)

        let verification = try tools.shader.verify()
        XCTAssertEqual(verification.gridColumns, 2)
        XCTAssertEqual(verification.gridRows, 2)
        XCTAssertEqual(verification.expectedFormCount, 4)
        XCTAssertEqual(verification.renderedFormCount, 4)
        XCTAssertEqual(verification.rotationAxes, [.x, .y, .z])
        XCTAssertTrue(verification.codeMatchesState)
        XCTAssertFalse(verification.isSaved)
        XCTAssertTrue(gridReply.contains("4/4 forms"))

        // Undo reverts grid back to 1x1
        _ = try await tools.perform("Go back", display: display)
        XCTAssertEqual(tools.shader.state.expectedFormCount, 1)

        // Re-apply 2x2 and save separately
        _ = try await tools.perform("Make a 2x2 grid", display: display)
        let saveReply = try await tools.perform("Save shader as StageGrid", display: display)
        XCTAssertTrue(saveReply.contains("StageGrid.glsl"))
        let savedVerification = try tools.shader.verify()
        XCTAssertTrue(savedVerification.isSaved)
        XCTAssertTrue(FileManager.default.fileExists(atPath: try XCTUnwrap(savedVerification.savedURL).path))
    }

    // MARK: - Vector clock, timed repeated edits, cancellation & reopen

    @MainActor
    func testVectorClockTimedEditsCancelAndReopen() async throws {
        let display = try testDesktop()
        let tools = EditingTools(outputDirectory: tempDir)
        tools.secondsHandStepInterval = .milliseconds(10)

        let squareReply = try await tools.perform("Make a new square document 675", display: display)
        XCTAssertTrue(squareReply.contains("675x675"))

        let drawReply = try await tools.perform("Could you draw a clock", display: display)
        XCTAssertTrue(drawReply.contains("12 numerals"))

        _ = try await tools.perform("Set clock to 11:08", display: display)
        let inspection = tools.vector.inspectClock()
        XCTAssertTrue(inspection.isSquare)
        XCTAssertEqual(inspection.numeralCount, 12)
        XCTAssertEqual(inspection.hourAngleDegrees ?? -1, 334.0, accuracy: 0.1)
        XCTAssertEqual(inspection.minuteAngleDegrees ?? -1, 48.0, accuracy: 0.1)
        XCTAssertTrue(inspection.isModified)

        // Save and verify reopened SVG
        let saveReply = try await tools.perform("Save clock as Swiss Railway Clock", display: display)
        XCTAssertTrue(saveReply.contains("Swiss Railway Clock.svg"))
        XCTAssertFalse(tools.vector.isModified)

        // Add fine ticks and run 9 timed seconds-hand edits
        _ = try await tools.perform("Add fine ticks", display: display)
        XCTAssertEqual(tools.vector.inspectClock().fineTickCount, 60)

        let moveReply = try await tools.perform("Can you move the seconds hand?", display: display)
        XCTAssertTrue(moveReply.contains("9 steps"))
        XCTAssertTrue(tools.vector.isModified)
        XCTAssertTrue(tools.vector.displayTitle.hasSuffix("*"))
        XCTAssertEqual(tools.vector.state.selectedID, "second-hand")
        XCTAssertEqual(tools.vector.timedRecords.count, 9)

        // Reopen saved file separately -> reports unsaved local edits honestly
        let verifyReply = try await tools.perform("Reopen clock", display: display)
        XCTAssertTrue(verifyReply.contains("local document has newer unsaved edits"))

        // Cancellation during timed movement stops promptly and preserves modified marker & selection
        tools.secondsHandStepInterval = .milliseconds(80)
        let timedTask = Task { @MainActor in
            try await tools.perform("Move the seconds hand 20", display: display)
        }
        try await Task.sleep(for: .milliseconds(30))
        timedTask.cancel()
        do {
            _ = try await timedTask.value
            XCTFail("Expected cancellation")
        } catch is CancellationError {
            XCTAssertTrue(tools.vector.isModified)
            XCTAssertEqual(tools.vector.state.selectedID, "second-hand")
        }
    }

    // MARK: - Shortcuts workflow creation & permission separation

    @MainActor
    func testShortcutsCreationPermissionAndDenial() async throws {
        let display = try testDesktop()
        let mock = MockShortcutHost()
        mock.installed = ["Morning Brief"]
        let tools = EditingTools(outputDirectory: tempDir, shortcutHost: mock)

        let created = try await tools.perform(
            "I want you to create a shortcut to get the latest items from the MacStories RSS feed",
            display: display
        )
        XCTAssertTrue(created.contains("MacStories RSS"))
        XCTAssertTrue(created.contains("https://www.macstories.net/feed/"))
        let savedURL = try XCTUnwrap(tools.shortcut?.savedURL)
        let verified = try ShortcutWorkflow.verifyExportedPlist(at: savedURL)
        XCTAssertEqual(verified.actionIdentifiers, [
            "is.workflow.actions.downloadurl",
            "is.workflow.actions.rss",
            "is.workflow.actions.showresult"
        ])

        // Permission prompt separated from feed items
        mock.outcome = .permissionRequired(prompt: "Allow MacStories RSS to connect to macstories.net?")
        let permReply = try await tools.perform("Run shortcut MacStories RSS", display: display)
        XCTAssertTrue(permReply.contains("paused for system permission"))
        XCTAssertEqual(tools.lastShortcutOutcome, mock.outcome)

        // Denied access throws UserIssue
        mock.outcome = .denied(reason: "User declined privacy prompt.")
        do {
            _ = try await tools.perform("Run shortcut MacStories RSS", display: display)
            XCTFail("Expected denied UserIssue")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("denied"))
        }

        // Approved run returns items truthfully
        mock.outcome = .completed(items: ["Item 1", "Item 2", "Item 3"], rawOutput: "Item 1\nItem 2\nItem 3")
        let okReply = try await tools.perform("Run shortcut MacStories RSS", display: display)
        XCTAssertTrue(okReply.contains("returned 3 items"))

        // Live read-only macOS CLI check
        let liveAdapter = MacShortcutsAdapter()
        _ = try await liveAdapter.listInstalledShortcuts()
    }

    // MARK: - Non-destructive photo editing, overexposure refinement & save verification

    @MainActor
    func testPhotoEditingLayersRefinementAndReopenVerification() async throws {
        let display = try testDesktop()
        let photoURL = try makeUnderexposedPhoto(name: "underexposed-dog.png")
        let tools = EditingTools(outputDirectory: tempDir)

        let edited = try await tools.perform("Go to an online editor and edit this photo \(photoURL.path)", display: display)
        XCTAssertTrue(edited.contains("photopea.com"))
        let doc = try XCTUnwrap(tools.photo)
        let (_, initialInspection) = try doc.render()
        XCTAssertGreaterThan(initialInspection.editedMeanLuminance, initialInspection.originalMeanLuminance)
        XCTAssertTrue(doc.isModified)

        // Push exposure too far -> detect overexposure -> refine
        doc.addLayer(AdjustmentLayer(name: "Excessive Boost", kind: .exposure(4.2)))
        let (_, overInspection) = try doc.render()
        XCTAssertTrue(overInspection.isOverexposed)

        let refined = try await tools.perform("It is overexposed, darken the photo", display: display)
        let (_, refinedInspection) = try doc.render()
        XCTAssertLessThan(refinedInspection.editedMeanLuminance, overInspection.editedMeanLuminance)
        XCTAssertTrue(refined.contains("luminance"))

        // Layer visibility toggle
        _ = try await tools.perform("Hide layer Curves Brighten", display: display)
        XCTAssertFalse(try XCTUnwrap(doc.layers.first(where: { $0.name == "Curves Brighten" })?.visible))
        _ = try await tools.perform("Show layer Curves Brighten", display: display)
        XCTAssertTrue(try XCTUnwrap(doc.layers.first(where: { $0.name == "Curves Brighten" })?.visible))

        // Separate save and independent reopen verification
        let savedReply = try await tools.perform("Save photo as Dog Corrected", display: display)
        XCTAssertTrue(savedReply.contains("Dog Corrected.png"))
        XCTAssertFalse(doc.isModified)
        let reopened = try PhotoDocument.reopenAndVerify(from: try XCTUnwrap(doc.savedURL))
        XCTAssertEqual(reopened.width, 160)
        XCTAssertEqual(reopened.height, 120)

        // Missing file fails truthfully with UserIssue
        do {
            _ = try await tools.perform("Edit photo /nonexistent/path/missing.png", display: display)
            XCTFail("Expected missing file error")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("Could not read image"))
        }
    }
}
