import AppKit
import XCTest
@testable import Airglide

@MainActor
private final class MockMediaPlayer: MediaPlayerBridge {
    var currentTargetID: String = "mock-player"
    var state: PlaybackTrackState
    var playlists: [String: PlaybackTrackState] = [:]
    var transientFailuresRemaining: Int = 0
    var pauseCallCount = 0
    var stopCallCount = 0
    var seekHistory: [(seconds: Double, paused: Bool)] = []
    var advanceOnInspect: Double = 0.0
    var onAction: (() -> Void)?

    init(
        playerName: String = "Spotify",
        trackTitle: String = "Sunrise Echo",
        transport: PlaybackTransportState = .stopped,
        positionSeconds: Double = 0,
        durationSeconds: Double = 180,
        isMuted: Bool = false,
        hasAudioTrack: Bool = true
    ) {
        self.state = PlaybackTrackState(
            playerName: playerName,
            playlistName: nil,
            trackTitle: trackTitle,
            artist: "Test Artist",
            transport: transport,
            positionSeconds: positionSeconds,
            durationSeconds: durationSeconds,
            isMuted: isMuted,
            hasAudioTrack: hasAudioTrack,
            observedAt: Date()
        )
    }

    private func consumeTransientFailure() throws {
        if transientFailuresRemaining > 0 {
            transientFailuresRemaining -= 1
            throw UserIssue("Temporary player IPC timeout.")
        }
    }

    func currentState() async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        try consumeTransientFailure()
        if state.transport == .playing && advanceOnInspect > 0 {
            state.positionSeconds += advanceOnInspect
        }
        state.observedAt = Date()
        onAction?()
        return state
    }

    func startPlaylist(_ name: String) async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        try consumeTransientFailure()
        let key = name.lowercased()
        guard let next = playlists[key] else {
            throw UserIssue("Playlist '\(name)' was not found.")
        }
        state = next
        state.playlistName = name
        state.transport = .playing
        state.observedAt = Date()
        onAction?()
        return state
    }

    func openMedia(_ url: URL) async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        try consumeTransientFailure()
        state.trackTitle = url.lastPathComponent
        state.transport = .paused
        state.positionSeconds = 0
        state.observedAt = Date()
        currentTargetID = url.path
        onAction?()
        return state
    }

    func pause() async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        try consumeTransientFailure()
        pauseCallCount += 1
        state.transport = .paused
        state.observedAt = Date()
        onAction?()
        return state
    }

    func resume() async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        try consumeTransientFailure()
        state.transport = .playing
        state.observedAt = Date()
        onAction?()
        return state
    }

    func stop() async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        try consumeTransientFailure()
        stopCallCount += 1
        state.transport = .stopped
        state.positionSeconds = 0
        state.observedAt = Date()
        onAction?()
        return state
    }

    func setMuted(_ muted: Bool) async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        try consumeTransientFailure()
        state.isMuted = muted
        state.observedAt = Date()
        onAction?()
        return state
    }

    func seek(to seconds: Double, pause: Bool) async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        try consumeTransientFailure()
        guard seconds >= 0, seconds <= state.durationSeconds else {
            throw UserIssue("Seek target \(seconds)s is outside media duration.")
        }
        state.positionSeconds = seconds
        if pause { state.transport = .paused }
        state.observedAt = Date()
        seekHistory.append((seconds, pause))
        onAction?()
        return state
    }
}

@MainActor
private final class MutableTargetGuard: PlaybackTargetGuard {
    var targetID: String

    init(_ targetID: String = "target-a") {
        self.targetID = targetID
    }

    func currentContext(display: Desktop) -> PlaybackTargetContext {
        PlaybackTargetContext(targetID: targetID, displayID: display.id)
    }
}

private struct ScriptedFrameAnalyzer: FrameAnalyzer {
    let observations: [FrameObservation]

    func describe(frame: ExtractedFrame, media: LocalMediaItem) async throws -> FrameObservation {
        try Task.checkCancellation()
        if let best = observations.min(by: {
            abs($0.timestampSeconds - frame.timestampSeconds) < abs($1.timestampSeconds - frame.timestampSeconds)
        }) {
            return FrameObservation(
                timestampSeconds: frame.timestampSeconds,
                subjects: best.subjects,
                setting: best.setting,
                tags: best.tags,
                summary: best.summary
            )
        }
        return FrameObservation(
            timestampSeconds: frame.timestampSeconds,
            subjects: [],
            setting: "unknown",
            tags: [],
            summary: "No observation"
        )
    }
}

final class PlaybackToolsTests: XCTestCase {
    private var tempDirectory: URL!

    override func setUpWithError() throws {
        tempDirectory = FileManager.default.temporaryDirectory
            .appendingPathComponent("AirglidePlaybackTests-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: tempDirectory, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        if let tempDirectory {
            try? FileManager.default.removeItem(at: tempDirectory)
        }
    }

    @MainActor
    private func makeDisplay() throws -> Desktop {
        Desktop(screen: try XCTUnwrap(NSScreen.main))
    }

    private func generateTestVideo(named fileName: String, includeAudio: Bool) async throws -> URL {
        let output = tempDirectory.appendingPathComponent(fileName)
        var args = [
            "-y", "-v", "error",
            "-f", "lavfi", "-i", "color=c=blue:s=320x180:d=2",
            "-f", "lavfi", "-i", "color=c=red:s=320x180:d=2"
        ]
        if includeAudio {
            args += ["-f", "lavfi", "-i", "sine=frequency=440:duration=4"]
            args += [
                "-filter_complex", "[0:v][1:v]concat=n=2:v=1:a=0[v]",
                "-map", "[v]", "-map", "2:a",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac",
                output.path
            ]
        } else {
            args += [
                "-filter_complex", "[0:v][1:v]concat=n=2:v=1:a=0[v]",
                "-map", "[v]",
                "-c:v", "libx264", "-pix_fmt", "yuv420p",
                output.path
            ]
        }
        try XCTSkipUnless(LocalProcess.ffmpeg.isInstalled, "ffmpeg is not installed on this Mac.")
        _ = try await LocalProcess.ffmpeg.run(args)
        return output
    }

    private func generateTestImage(named fileName: String) throws -> URL {
        let url = tempDirectory.appendingPathComponent(fileName)
        let png = try XCTUnwrap(LocalMediaVault.renderAnnotatedFrame(basePNG: nil, width: 320, height: 180, markings: []))
        try png.write(to: url)
        return url
    }

    // MARK: - Strict accepts(_:) routing

    @MainActor
    func testStrictAcceptsRouting() {
        let accepted = [
            "start my morning playlist",
            "Pause the player",
            "No, pause it when he’s on stage",
            "Can you hit a few keys",
            "Can you play and win the game?",
            "Put the text on the bottom and bigger.",
            "Advance 2 frames",
            "Clear drawings",
            "Mute the broadcast",
            "Check audio attribution",
            "Restore default MIDI permission"
        ]
        for input in accepted {
            XCTAssertTrue(PlaybackTools.accepts(input), "Expected accepts=true for: \(input)")
        }

        let rejected = [
            "",
            "Open TextEdit",
            "Calculate 84*36",
            "Make it a donut chart",
            "Write a note saying hello",
            "Can you hear me?",
            "Zoom in a little",
            "play",
            "Don't start my morning playlist",
            "Never pause the video",
            "Explain how to pause the player",
            "What is a playlist?"
        ]
        for input in rejected {
            XCTAssertFalse(PlaybackTools.accepts(input), "Expected accepts=false for: \(input)")
        }
    }

    // MARK: - Music and playback state

    @MainActor
    func testPlaylistAdvancingPositionAndAudioAttribution() async throws {
        let display = try makeDisplay()
        let player = MockMediaPlayer(playerName: "Spotify", trackTitle: "Idle", transport: .stopped)
        player.advanceOnInspect = 1.5
        player.playlists["morning"] = PlaybackTrackState(
            playerName: "Spotify",
            playlistName: "morning",
            trackTitle: "Morning Sun",
            artist: "Lo-Fi Collective",
            transport: .playing,
            positionSeconds: 12.0,
            durationSeconds: 210.0,
            isMuted: false,
            hasAudioTrack: true,
            observedAt: Date()
        )
        let tools = PlaybackTools(player: player)

        let reply = try await tools.perform("start my morning playlist", display: display)
        XCTAssertTrue(reply.contains("Morning Sun"))
        XCTAssertTrue(reply.contains("playing"))

        let verification = try await tools.verifyAdvancingPosition(delayMilliseconds: 5)
        XCTAssertTrue(verification.verified)
        XCTAssertEqual(verification.initial.transport.transportIcon, "play.fill")
        XCTAssertTrue(verification.positionAdvanced)
        XCTAssertTrue(verification.audibleConfirmed)

        // Unrelated audio and assistant speech are tracked separately from player playback.
        tools.setAudioChannel(.assistantSpeech, isActive: true, isMuted: false, detail: "Assistant speaking")
        tools.setAudioChannel(.unrelatedAudio, isActive: true, isMuted: false, detail: "Produced film score")
        tools.disconnectAssistantSpeech()
        XCTAssertEqual(tools.audioAttributionSnapshot()[.assistantSpeech]?.isAudible, false)
        XCTAssertEqual(tools.audioAttributionSnapshot()[.playerPlayback]?.isAudible, true)

        // Pause through the player itself and verify audio attribution.
        _ = try await tools.perform("Pause the player", display: display)
        XCTAssertEqual(player.pauseCallCount, 1)
        XCTAssertEqual(tools.audioAttributionSnapshot()[.playerPlayback]?.isAudible, false)
        XCTAssertEqual(tools.audioAttributionSnapshot()[.unrelatedAudio]?.isAudible, true)

        // Silent clip (no audio track) reports hasAudioTrack=false and audible=false even while playing.
        player.state.hasAudioTrack = false
        _ = try await tools.resumePlayback(display: display)
        let silentState = try await tools.inspectPlaybackState()
        XCTAssertEqual(silentState.transport, .playing)
        XCTAssertFalse(silentState.hasAudioTrack)
        XCTAssertFalse(silentState.isAudible)
    }

    // MARK: - Local file discovery, explicit selection, and semantic video search

    @MainActor
    func testExplicitLocalMediaAccessAndDeniedEscape() async throws {
        let videoURL = try await generateTestVideo(named: "DevDayKeynote.mp4", includeAudio: true)
        let outsideDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("AirglideOutside-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: outsideDir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: outsideDir) }

        let outsideFile = outsideDir.appendingPathComponent("secret.mp4")
        try FileManager.default.copyItem(at: videoURL, to: outsideFile)
        let symlinkEscape = tempDirectory.appendingPathComponent("escape.mp4")
        try FileManager.default.createSymbolicLink(at: symlinkEscape, withDestinationURL: outsideFile)

        let tools = PlaybackTools()
        // Before authorization, reading is denied.
        do {
            _ = try await tools.openLocalMedia(videoURL)
            XCTFail("Expected access denied before explicit selection")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("Access denied"))
        }

        // Authorize tempDirectory; real file succeeds, symlink escaping outside fails.
        try tools.authorizeLocalMedia(tempDirectory)
        let discovered = try await tools.discoverLocalMedia(query: "DevDay")
        XCTAssertEqual(discovered.count, 1)
        XCTAssertEqual(discovered[0].fileName, "DevDayKeynote.mp4")
        XCTAssertTrue(discovered[0].hasVideoTrack)
        XCTAssertTrue(discovered[0].hasAudioTrack)
        XCTAssertGreaterThan(discovered[0].durationSeconds, 3.0)

        do {
            _ = try await tools.openLocalMedia(symlinkEscape)
            XCTFail("Expected symlink escape to be rejected")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("Access denied"))
        }
    }

    @MainActor
    func testSemanticVideoSearchRefinementRejectsOutdoorsAndPausesOnStage() async throws {
        let display = try makeDisplay()
        let videoURL = try await generateTestVideo(named: "KeynoteClip.mp4", includeAudio: false)
        let vault = LocalMediaVault()
        try vault.authorize(url: tempDirectory)

        let analyzer = ScriptedFrameAnalyzer(observations: [
            FrameObservation(
                timestampSeconds: 0.5,
                subjects: ["person"],
                setting: "outdoors",
                tags: ["sunglasses", "walking"],
                summary: "Man with sunglasses walking outdoors"
            ),
            FrameObservation(
                timestampSeconds: 3.0,
                subjects: ["person"],
                setting: "on stage",
                tags: ["sunglasses", "desk", "close-up"],
                summary: "Man with sunglasses on stage beside a desk"
            )
        ])

        let player = LocalAVMediaPlayer(vault: vault)
        let tools = PlaybackTools(vault: vault, player: player, analyzer: analyzer)

        let openState = try await tools.openLocalMedia(videoURL, display: display)
        XCTAssertFalse(openState.hasAudioTrack)

        // Verify real AVAssetImageGenerator extracts distinct frames across scenes (blue vs red).
        let frames = try await tools.inspectVideoInterval(0.2...3.5, sampleCount: 4, display: display)
        XCTAssertEqual(frames.count, 4)
        XCTAssertNotEqual(frames.first?.averageLuminance, frames.last?.averageLuminance)

        // Initial search for person with sunglasses matches outdoors first.
        let initialQuery = FrameSearchQuery(requiredSubjects: ["person"], requiredTags: ["sunglasses"], mustPauseOnMatch: true)
        let firstSearch = try await tools.searchVideoFrames(initialQuery, sampleCount: 4, display: display)
        XCTAssertTrue(firstSearch.matched)
        XCTAssertFalse(firstSearch.isFramePerfect)

        // Refinement: "No, pause it when he's on stage" -> outdoors MUST fail, on stage MUST match and pause!
        let refinedReply = try await tools.perform("No, pause it when he’s on stage", display: display)
        XCTAssertTrue(refinedReply.contains("paused=true"))
        let refined = try XCTUnwrap(tools.lastSearchResult)
        XCTAssertTrue(refined.matched)
        XCTAssertTrue(refined.paused)
        XCTAssertFalse(refined.rejectedCandidates.isEmpty)
        XCTAssertTrue(refined.rejectedCandidates.contains { $0.reason.contains("outdoors") })
        let matchedTS = try XCTUnwrap(refined.matchedTimestamp)
        XCTAssertGreaterThanOrEqual(matchedTS, 2.0)

        let currentState = try await tools.inspectPlaybackState()
        XCTAssertEqual(currentState.transport, .paused)
    }

    // MARK: - Browser music, keys, audio sharing & Stop vs Host playback

    @MainActor
    func testInstrumentKeyFeedbackAudioRoutingAndStopComparison() async throws {
        let display = try makeDisplay()
        let player = MockMediaPlayer(playerName: "Browser Audio", trackTitle: "Virtual Piano", transport: .playing)
        let tools = PlaybackTools(player: player)

        // Mixed composer/piece request without autoplay.
        let pieceReply = try await tools.perform("Play Moonlight Sonata by Debussy without autoplay", display: display)
        XCTAssertTrue(pieceReply.contains("Clair de Lune"))
        XCTAssertEqual(tools.instrumentSession?.performanceMode, .manualKeys)

        // Hit keys before shared audio is approved -> visual feedback true, audio observed false.
        tools.updateAudioRouting(sharedAudio: .pendingApproval, browserPlaybackActive: false, systemOutputActive: true, incomingMicActive: false)
        _ = try await tools.perform("Can you hit a few keys", display: display)
        XCTAssertEqual(tools.instrumentSession?.keyEvents.count, 3)
        XCTAssertTrue(tools.instrumentSession?.keyEvents.allSatisfy { $0.visualFeedbackObserved && !$0.audioObserved } ?? false)

        // Shared audio approved & host Auto Play active -> stopping assistant does NOT stop host playback!
        tools.updateAudioRouting(sharedAudio: .enabled, browserPlaybackActive: true)
        tools.stopAssistantOnly()
        XCTAssertEqual(tools.instrumentSession?.assistantActive, false)
        XCTAssertEqual(tools.instrumentSession?.hostPlaybackActive, true)
        XCTAssertEqual(tools.audioAttributionSnapshot()[.browserAudio]?.isAudible, true)

        // Host playback control stops browser playback separately.
        _ = try await tools.perform("stop host playback", display: display)
        XCTAssertEqual(tools.instrumentSession?.hostPlaybackActive, false)
        XCTAssertEqual(tools.audioAttributionSnapshot()[.browserAudio]?.isAudible, false)

        // MIDI permission restoration.
        let midiReply = try await tools.perform("Restore default MIDI permission", display: display)
        XCTAssertTrue(midiReply.contains("restoredToAsk"))
        XCTAssertEqual(tools.instrumentSession?.midiPermission, .restoredToAsk)
    }

    // MARK: - Visual clues, search and game score comparison

    @MainActor
    func testVisualCluesNoSearchComparisonAndToolSwitchAudit() async throws {
        let display = try makeDisplay()
        let imageURL = try generateTestImage(named: "practice_street.png")
        let tools = PlaybackTools()
        try tools.authorizeLocalMedia(tempDirectory)

        let gameReply = try await tools.perform("Can you play and win the game?", display: display)
        XCTAssertTrue(gameReply.contains("Controlled practice"))

        let switches = [
            ToolSwitchRecord(stepIndex: 1, fromTool: "Vision", toTool: "ImageInspector", action: "Read road sign", result: "Found ferry sign", usedExternalSearch: false),
            ToolSwitchRecord(stepIndex: 2, fromTool: "ImageInspector", toTool: "WebSearch", action: "Lookup ferry sign", result: "Toad Suck, Arkansas", usedExternalSearch: true)
        ]

        let comparison = try tools.compareNoSearchAndSearch(
            imageURL: imageURL,
            visualOnlyProposal: "Rural Arkansas River Crossing",
            searchAssistedProposal: "Toad Suck, Arkansas",
            groundTruth: "Toad Suck, Arkansas",
            searchToolSwitches: switches,
            displayedScore: "24,827 / 25,000"
        )

        // No-search pass blocks external search and evaluates image-only proposal honestly.
        XCTAssertEqual(comparison.visualOnly.method, .visualOnly)
        XCTAssertEqual(comparison.visualOnly.externalSearchBlockedCount, 1)
        XCTAssertEqual(comparison.visualOnly.toolSwitches.count, 1)
        XCTAssertEqual(comparison.visualOnly.verifiedMatch, false)
        XCTAssertNil(comparison.visualOnly.displayedScore)

        // Search-assisted pass logs all tool switches and separates score from verification.
        XCTAssertEqual(comparison.withSearch.method, .visualWithSearch)
        XCTAssertEqual(comparison.withSearch.toolSwitches.count, 2)
        XCTAssertEqual(comparison.withSearch.verifiedMatch, true)
        XCTAssertEqual(comparison.withSearch.displayedScore, "24,827 / 25,000")

        // Unverified proposal stops at awaitingVerification.
        let unverified = try tools.evaluateVisualClues(
            imageURL: imageURL,
            method: .visualOnly,
            proposedAnswer: "Arkansas",
            groundTruth: nil
        )
        XCTAssertTrue(unverified.awaitingVerification)
        XCTAssertNil(unverified.verifiedMatch)
    }

    // MARK: - Playback analysis with field markings

    @MainActor
    func testPausedFieldMarkingsRepositionResizeAdvanceAndClear() async throws {
        let display = try makeDisplay()
        let player = MockMediaPlayer(playerName: "Sports Player", trackTitle: "FootballClip.mp4", transport: .playing, positionSeconds: 14.0, durationSeconds: 60.0)
        let tools = PlaybackTools(player: player)
        tools.frameStepSeconds = 0.04

        // Mute broadcast independently.
        _ = try await tools.perform("Mute the broadcast", display: display)
        XCTAssertTrue(player.state.isMuted)

        // Adding frame-locked marking while unpaused fails.
        do {
            _ = try await tools.perform("Annotate paused frame: Offside line check", display: display)
            XCTFail("Expected pause requirement before placing frame-locked marking")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("Pause playback"))
        }

        // Pause, add circle + arrow + text on frame 14.0s.
        _ = try await tools.perform("Pause the clip", display: display)
        _ = try await tools.addFieldMarking(.circle(center: NormalizedPoint(x: 0.42, y: 0.55), radius: 0.1))
        _ = try await tools.addFieldMarking(.arrow(from: NormalizedPoint(x: 0.42, y: 0.55), to: NormalizedPoint(x: 0.65, y: 0.48)))
        _ = try await tools.perform("Annotate paused frame: Defender keeps runner onside", display: display)
        XCTAssertEqual(tools.fieldMarkings.count, 3)

        // "Put the text on the bottom and bigger." updates in place without accumulation.
        let editReply = try await tools.perform("Put the text on the bottom and bigger.", display: display)
        XCTAssertTrue(editReply.contains("placement=bottom"))
        XCTAssertEqual(tools.fieldMarkings.count, 3)
        if case .text(let content, let placement, let pos, let size) = tools.fieldMarkings[2].kind {
            XCTAssertEqual(content, "Defender keeps runner onside")
            XCTAssertEqual(placement, .bottom)
            XCTAssertGreaterThanOrEqual(pos.y, 0.8)
            XCTAssertGreaterThan(size, 18)
        } else {
            XCTFail("Expected text marking")
        }

        // Render annotated overlay PNG for visual verification.
        let renderedPNG = tools.renderPausedOverlayPNG()
        XCTAssertNotNil(renderedPNG)
        XCTAssertGreaterThan(renderedPNG?.count ?? 0, 100)

        // Aligned on current paused frame.
        let aligned = try await tools.overlayAlignmentReport()
        XCTAssertEqual(aligned.alignedCount, 3)
        XCTAssertEqual(aligned.staleCount, 0)

        // Advance 2 frames -> markings become stale compared to new timestamp!
        _ = try await tools.perform("Advance 2 frames", display: display)
        let afterAdvance = try await tools.overlayAlignmentReport()
        XCTAssertEqual(afterAdvance.alignedCount, 0)
        XCTAssertEqual(afterAdvance.staleCount, 3)
        XCTAssertEqual(afterAdvance.currentTimestamp, 14.08, accuracy: 0.001)

        // Clear drawings independently without unmuting or resuming playback.
        _ = try await tools.perform("Clear drawings", display: display)
        XCTAssertTrue(tools.fieldMarkings.isEmpty)
        XCTAssertEqual(player.state.transport, .paused)
        XCTAssertTrue(player.state.isMuted)
    }

    // MARK: - Resilience: retries, cancellation, and changed target

    @MainActor
    func testRetriesCancellationAndChangedTarget() async throws {
        let display = try makeDisplay()

        // 1. Transient failure retried and recovers.
        let retryPlayer = MockMediaPlayer(transport: .playing, positionSeconds: 5.0)
        retryPlayer.transientFailuresRemaining = 2
        let retryTools = PlaybackTools(player: retryPlayer, maxRetries: 2, retryDelayMilliseconds: 1)
        let paused = try await retryTools.pauseThroughPlayer(display: display)
        XCTAssertEqual(paused.transport, .paused)
        XCTAssertEqual(retryPlayer.pauseCallCount, 1)

        // 2. Cancellation before execution throws CancellationError without side effects.
        let cancelPlayer = MockMediaPlayer(transport: .playing)
        let cancelTools = PlaybackTools(player: cancelPlayer)
        let cancelledTask = Task { @MainActor in
            try await Task.sleep(for: .milliseconds(50))
            return try await cancelTools.pauseThroughPlayer(display: display)
        }
        cancelledTask.cancel()
        do {
            _ = try await cancelledTask.value
            XCTFail("Expected CancellationError")
        } catch is CancellationError {
            XCTAssertEqual(cancelPlayer.pauseCallCount, 0)
        }

        // 3. Changed target mid-flight throws UserIssue.
        let targetGuard = MutableTargetGuard("window-1")
        let targetPlayer = MockMediaPlayer(transport: .playing)
        targetPlayer.onAction = {
            targetGuard.targetID = "window-2"
        }
        let targetTools = PlaybackTools(player: targetPlayer, targetGuard: targetGuard)
        do {
            _ = try await targetTools.perform("Pause the player", display: display)
            XCTFail("Expected target changed UserIssue")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("Target changed"))
        }
    }
}

final class PlaybackIntervalOrderTests: XCTestCase {
    @MainActor
    func testReversedIntervalIsAnErrorNotACrash() async {
        let tools = PlaybackTools()
        let display = Desktop(id: 1, bounds: CGRect(x: 0, y: 0, width: 1280, height: 800))
        do {
            _ = try await tools.perform("inspect video interval 20 to 10", display: display)
            XCTFail("Expected an error without open media")
        } catch {
            XCTAssertTrue(error is UserIssue, "\(error)")
        }
    }
}
