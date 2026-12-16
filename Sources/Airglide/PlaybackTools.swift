import Foundation

enum PlaybackCommand: Equatable, Sendable {
    case startPlaylist(String)
    case pausePlayback
    case resumePlayback
    case stopHostPlayback
    case muteAudio
    case unmuteAudio
    case inspectPlaybackState
    case discoverLocalMedia(query: String?, path: String?)
    case selectLocalMedia(path: String)
    case seekVideo(seconds: Double, pause: Bool)
    case inspectVideoInterval(start: Double, end: Double)
    case searchVideoFrames(query: FrameSearchQuery, refinement: Bool)
    case closePlayer
    case hitKeys([String])
    case playInstrumentPiece(piece: String, excludeAutoPlay: Bool)
    case checkAudioRouting
    case restoreMIDIPermission
    case playAndWinGame
    case analyzeVisualClues(path: String, method: ClueMethod)
    case checkToolSwitches
    case addFieldMarking(kind: String, detail: String)
    case updateTextOverlay(placement: OverlayPlacement?, bigger: Bool, smaller: Bool)
    case advanceFrame(steps: Int)
    case compareOverlayAlignment
    case clearFieldMarkings

    static func parse(_ input: String) -> PlaybackCommand? {
        let trimmed = input.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        let normalized = trimmed
            .replacingOccurrences(of: "’", with: "'")
            .replacingOccurrences(of: "“", with: "\"")
            .replacingOccurrences(of: "”", with: "\"")
        let lower = normalized.lowercased()
            .trimmingCharacters(in: CharacterSet(charactersIn: ".!? "))

        let tokens = lower.split(whereSeparator: { $0.isWhitespace }).map(String.init)
        guard !tokens.isEmpty else { return nil }

        // Reject conceptual questions and explicit negations (except refinement "no, pause it when ...").
        let isRefinementPause = lower.hasPrefix("no, pause") || lower.hasPrefix("no pause")
        if !isRefinementPause {
            if ["don't", "dont", "never"].contains(where: tokens.contains) { return nil }
            if lower.hasPrefix("do not ") || lower.hasPrefix("explain ") || lower.hasPrefix("what happens ") || lower.hasPrefix("what is ") {
                return nil
            }
        }

        // Named playlists
        if let groups = capture(lower, pattern: #"^(?:(?:please|can you|could you) )?(?:start|play) (?:my )?(.+?) playlist$"#),
           let name = groups.first?.trimmingCharacters(in: .whitespacesAndNewlines), !name.isEmpty {
            return .startPlaylist(name)
        }
        if let groups = capture(lower, pattern: #"^(?:(?:please|can you|could you) )?(?:start|play) playlist (.+)$"#),
           let name = groups.first?.trimmingCharacters(in: .whitespacesAndNewlines), !name.isEmpty {
            return .startPlaylist(name)
        }

        // Explicit playback transport & audio controls
        let pausePhrases: Set<String> = [
            "pause playback", "pause the player", "pause player", "pause music",
            "pause the video", "pause video", "pause the clip", "pause clip",
            "pause spotify", "pause apple music", "pause the broadcast"
        ]
        if pausePhrases.contains(lower) { return .pausePlayback }

        let resumePhrases: Set<String> = [
            "resume playback", "resume the player", "resume player", "resume music",
            "resume the video", "resume video", "resume the clip"
        ]
        if resumePhrases.contains(lower) { return .resumePlayback }

        let stopPhrases: Set<String> = [
            "stop host playback", "stop playback", "stop the player", "stop player", "stop music"
        ]
        if stopPhrases.contains(lower) { return .stopHostPlayback }

        let mutePhrases: Set<String> = [
            "mute playback", "mute the broadcast", "mute broadcast", "mute audio", "mute the video", "mute video"
        ]
        if mutePhrases.contains(lower) { return .muteAudio }

        let unmutePhrases: Set<String> = [
            "unmute playback", "unmute the broadcast", "unmute broadcast", "unmute audio", "unmute the video", "unmute video"
        ]
        if unmutePhrases.contains(lower) { return .unmuteAudio }

        if ["check playback state", "playback status", "what is playing", "check audio attribution"].contains(lower) {
            return .inspectPlaybackState
        }

        // Explicit local media discovery & selection
        if let groups = capture(normalized, pattern: #"(?i)^(?:find|search|locate) local (?:media|videos?) (?:for )?(.+?) in (.+)$"#),
           groups.count == 2 {
            let query = groups[0].trimmingCharacters(in: .whitespacesAndNewlines)
            let path = groups[1].trimmingCharacters(in: CharacterSet(charactersIn: ".!? \"'"))
            return .discoverLocalMedia(query: query.isEmpty ? nil : query, path: path.isEmpty ? nil : path)
        }
        if let groups = capture(normalized, pattern: #"(?i)^list local media in (.+)$"#),
           let raw = groups.first {
            let path = raw.trimmingCharacters(in: CharacterSet(charactersIn: ".!? \"'"))
            return .discoverLocalMedia(query: nil, path: path.isEmpty ? nil : path)
        }
        if let groups = capture(normalized, pattern: #"(?i)^(?:select|inspect|open) local (?:media|video) (.+)$"#),
           let raw = groups.first {
            let path = raw.trimmingCharacters(in: CharacterSet(charactersIn: ".!? \"'"))
            if !path.isEmpty { return .selectLocalMedia(path: path) }
        }
        if let groups = capture(normalized, pattern: #"(?i)^(?:select media|inspect video) (.+)$"#),
           let raw = groups.first {
            let path = raw.trimmingCharacters(in: CharacterSet(charactersIn: ".!? \"'"))
            if !path.isEmpty { return .selectLocalMedia(path: path) }
        }

        // Interval inspection & seeking
        if let groups = capture(lower, pattern: #"^inspect video interval ([0-9]+(?::[0-9]{2})?(?:\.[0-9]+)?) to ([0-9]+(?::[0-9]{2})?(?:\.[0-9]+)?)$"#),
           groups.count == 2,
           let start = parseTimestamp(groups[0]), let end = parseTimestamp(groups[1]) {
            return .inspectVideoInterval(start: start, end: end)
        }
        if let groups = capture(lower, pattern: #"^seek (?:video|media|player) to ([0-9]+(?::[0-9]{2})?(?:\.[0-9]+)?)(?:s| seconds?)?(?: and pause)?$"#),
           let raw = groups.first, let seconds = parseTimestamp(raw) {
            return .seekVideo(seconds: seconds, pause: lower.contains("pause"))
        }

        // Semantic video search & refinement ("No, pause it when he's on stage")
        if isRefinementPause {
            if let groups = capture(lower, pattern: #"^no,? pause (?:it |the video )?when (.+)$"#),
               let criteria = groups.first {
                return .searchVideoFrames(query: parseSearchCriteria(criteria, mustPause: true), refinement: true)
            }
        }
        if let groups = capture(lower, pattern: #"^pause (?:it |the video )?when (.+)$"#),
           let criteria = groups.first {
            return .searchVideoFrames(query: parseSearchCriteria(criteria, mustPause: true), refinement: false)
        }
        if let groups = capture(lower, pattern: #"^find (.+?) in the video$"#),
           let criteria = groups.first {
            return .searchVideoFrames(query: parseSearchCriteria(criteria, mustPause: false), refinement: false)
        }
        if ["close player", "close media player"].contains(lower) {
            return .closePlayer
        }

        // Browser music, keys, audio sharing, MIDI
        if ["can you hit a few keys", "could you hit a few keys", "hit a few keys", "please hit a few keys"].contains(lower) {
            return .hitKeys(["C4", "E4", "G4"])
        }
        if let groups = capture(normalized, pattern: #"(?i)^(?:press|hit) (?:piano )?keys (.+)$"#),
           let raw = groups.first {
            let rawKeys = raw
                .split(whereSeparator: { $0 == "," || $0.isWhitespace })
                .map { String($0).trimmingCharacters(in: CharacterSet(charactersIn: ".!?")) }
                .filter { !$0.isEmpty }
            if !rawKeys.isEmpty { return .hitKeys(rawKeys) }
        }
        if let groups = capture(normalized, pattern: #"(?i)^(?:please )?play (.+?) without autoplay$"#),
           let piece = groups.first?.trimmingCharacters(in: .whitespacesAndNewlines), !piece.isEmpty {
            return .playInstrumentPiece(piece: piece, excludeAutoPlay: true)
        }
        if let groups = capture(normalized, pattern: #"(?i)^(?:please )?play (.+?) on virtual piano$"#),
           let piece = groups.first?.trimmingCharacters(in: .whitespacesAndNewlines), !piece.isEmpty {
            return .playInstrumentPiece(piece: piece, excludeAutoPlay: false)
        }
        if ["check shared audio", "check audio routing", "check midi permission"].contains(lower) {
            return .checkAudioRouting
        }
        if ["restore midi permission", "restore default midi permission"].contains(lower) {
            return .restoreMIDIPermission
        }

        // Visual clues, search & controlled practice
        if ["can you play and win the game", "could you play and win the game", "play and win the game"].contains(lower) {
            return .playAndWinGame
        }
        if let groups = capture(normalized, pattern: #"(?i)^(?:analyze|compare) visual clues without search (?:in|on) (.+)$"#),
           let raw = groups.first {
            let path = raw.trimmingCharacters(in: CharacterSet(charactersIn: ".!? \"'"))
            if !path.isEmpty { return .analyzeVisualClues(path: path, method: .visualOnly) }
        }
        if let groups = capture(normalized, pattern: #"(?i)^(?:analyze|compare) visual clues(?: with search)? (?:in|on) (.+)$"#),
           let raw = groups.first {
            let path = raw.trimmingCharacters(in: CharacterSet(charactersIn: ".!? \"'"))
            if !path.isEmpty { return .analyzeVisualClues(path: path, method: .visualWithSearch) }
        }
        if ["check tool switches", "show tool switches"].contains(lower) {
            return .checkToolSwitches
        }

        // Playback analysis with field markings
        if let groups = capture(normalized, pattern: #"(?i)^annotate paused frame:\s*(.+)$"#),
           let text = groups.first?.trimmingCharacters(in: .whitespacesAndNewlines), !text.isEmpty {
            return .addFieldMarking(kind: "text", detail: text)
        }
        if let groups = capture(normalized, pattern: #"(?i)^add field marking (.+)$"#),
           let detail = groups.first?.trimmingCharacters(in: .whitespacesAndNewlines), !detail.isEmpty {
            return .addFieldMarking(kind: "marking", detail: detail)
        }
        if lower == "put the text on the bottom and bigger" || lower == "put text on the bottom and bigger" {
            return .updateTextOverlay(placement: .bottom, bigger: true, smaller: false)
        }
        if let groups = capture(lower, pattern: #"^(?:put|move) the (?:overlay )?text (?:on|to) the (top|bottom|left|right|center)(?: and (bigger|larger|smaller))?$"#),
           let rawPlacement = groups.first {
            let placement = OverlayPlacement(rawValue: rawPlacement)
            let sizeWord = groups.count > 1 ? groups[1] : ""
            return .updateTextOverlay(
                placement: placement,
                bigger: sizeWord == "bigger" || sizeWord == "larger",
                smaller: sizeWord == "smaller"
            )
        }
        if ["make the overlay text bigger", "make overlay text bigger", "make the field text bigger"].contains(lower) {
            return .updateTextOverlay(placement: nil, bigger: true, smaller: false)
        }
        if ["make the overlay text smaller", "make overlay text smaller", "make the field text smaller"].contains(lower) {
            return .updateTextOverlay(placement: nil, bigger: false, smaller: true)
        }
        if ["advance frame", "step forward one frame", "next frame"].contains(lower) {
            return .advanceFrame(steps: 1)
        }
        if let groups = capture(lower, pattern: #"^(?:advance|step forward) ([0-9]+) frames?$"#),
           let raw = groups.first, let steps = Int(raw), steps > 0, steps <= 600 {
            return .advanceFrame(steps: steps)
        }
        if ["compare overlay alignment", "check overlay alignment"].contains(lower) {
            return .compareOverlayAlignment
        }
        if ["clear field markings", "clear drawings", "clear playback drawings"].contains(lower) {
            return .clearFieldMarkings
        }

        return nil
    }

    private static func capture(_ text: String, pattern: String) -> [String]? {
        guard let regex = try? NSRegularExpression(pattern: pattern) else { return nil }
        let nsRange = NSRange(text.startIndex..<text.endIndex, in: text)
        guard let match = regex.firstMatch(in: text, range: nsRange) else { return nil }
        var groups: [String] = []
        for idx in 1..<match.numberOfRanges {
            let range = match.range(at: idx)
            if range.location != NSNotFound, let swiftRange = Range(range, in: text) {
                groups.append(String(text[swiftRange]))
            } else {
                groups.append("")
            }
        }
        return groups
    }

    private static func parseTimestamp(_ text: String) -> Double? {
        let parts = text.split(separator: ":")
        if parts.count == 2, let m = Double(parts[0]), let s = Double(parts[1]), m >= 0, s >= 0 {
            return m * 60 + s
        }
        if let value = Double(text), value.isFinite, value >= 0 {
            return value
        }
        return nil
    }

    private static func parseSearchCriteria(_ raw: String, mustPause: Bool) -> FrameSearchQuery {
        let lower = raw.lowercased()
        var setting: String?
        if lower.contains("on stage") { setting = "on stage" }
        else if lower.contains("outdoors") || lower.contains("outside") { setting = "outdoors" }
        else if lower.contains("indoors") || lower.contains("inside") { setting = "indoors" }
        else if lower.contains("at a desk") || lower.contains("beside a desk") { setting = "desk" }

        var subjects: Set<String> = []
        if lower.contains("man") || lower.contains("he's") || lower.contains("he is") || lower.contains("person") || lower.contains("speaker") {
            subjects.insert("person")
        }

        var tags: Set<String> = []
        if lower.contains("sunglasses") { tags.insert("sunglasses") }
        if lower.contains("close-up") || lower.contains("close up") { tags.insert("close-up") }
        if lower.contains("desk") { tags.insert("desk") }

        return FrameSearchQuery(
            requiredSubjects: subjects,
            requiredSetting: setting,
            requiredTags: tags,
            mustPauseOnMatch: mustPause
        )
    }
}

@MainActor
final class PlaybackTools {
    let vault: LocalMediaVault
    let player: any MediaPlayerBridge
    var analyzer: any FrameAnalyzer
    let targetGuard: any PlaybackTargetGuard
    let maxRetries: Int
    let retryDelayMilliseconds: Int
    var frameStepSeconds: Double = 1.0 / 30.0

    private(set) var activeMedia: LocalMediaItem?
    private(set) var lastSearchQuery: FrameSearchQuery?
    private(set) var lastSearchResult: FrameSearchResult?
    private(set) var lastVerification: PlaybackVerification?
    private(set) var instrumentSession: InstrumentSessionState?
    private(set) var toolSwitches: [ToolSwitchRecord] = []
    private(set) var lastVisualClueResult: VisualClueResult?
    private(set) var fieldMarkings: [FieldMarking] = []
    private(set) var audioChannels: [AudioSourceKind: AudioChannelState]
    private var activeTask: Task<Void, Never>?

    convenience init() {
        self.init(vault: nil, player: nil, analyzer: nil, targetGuard: nil)
    }

    init(
        vault: LocalMediaVault? = nil,
        player: (any MediaPlayerBridge)? = nil,
        analyzer: (any FrameAnalyzer)? = nil,
        targetGuard: (any PlaybackTargetGuard)? = nil,
        maxRetries: Int = 2,
        retryDelayMilliseconds: Int = 15
    ) {
        let resolvedVault = vault ?? LocalMediaVault()
        self.vault = resolvedVault
        self.player = player ?? LocalAVMediaPlayer(vault: resolvedVault)
        self.analyzer = analyzer ?? DefaultLocalFrameAnalyzer()
        self.targetGuard = targetGuard ?? DefaultPlaybackTargetGuard()
        self.maxRetries = max(0, maxRetries)
        self.retryDelayMilliseconds = max(0, retryDelayMilliseconds)
        self.audioChannels = Self.defaultAudioChannels()
    }

    static func accepts(_ input: String) -> Bool {
        PlaybackCommand.parse(input) != nil
    }

    func cancelActiveOperation() {
        activeTask?.cancel()
        activeTask = nil
    }

    func perform(_ input: String, display: Desktop) async throws -> String {
        try Task.checkCancellation()
        guard let command = PlaybackCommand.parse(input) else {
            throw UserIssue("Unsupported playback or media request: '\(input)'.")
        }
        let initialTarget = targetGuard.currentContext(display: display)

        let result: String
        switch command {
        case .startPlaylist(let name):
            let state = try await startPlaylist(name, display: display)
            result = "Started '\(name)' in \(state.playerName): \(state.trackTitle) [\(state.transport.rawValue), \(formatTime(state.positionSeconds)), audible=\(state.isAudible)]."

        case .pausePlayback:
            let state = try await pauseThroughPlayer(display: display)
            result = "Paused \(state.playerName) at \(formatTime(state.positionSeconds)). Player audible=\(state.isAudible); unrelated audio audible=\(audioChannels[.unrelatedAudio]?.isAudible ?? false)."

        case .resumePlayback:
            let state = try await resumePlayback(display: display)
            result = "Resumed \(state.playerName): \(state.trackTitle) at \(formatTime(state.positionSeconds)) (audible=\(state.isAudible))."

        case .stopHostPlayback:
            let summary = try await stopHostPlayback(display: display)
            result = summary

        case .muteAudio:
            let state = try await setMuted(true, display: display)
            result = "Muted \(state.playerName) (transport=\(state.transport.rawValue), audible=\(state.isAudible))."

        case .unmuteAudio:
            let state = try await setMuted(false, display: display)
            result = "Unmuted \(state.playerName) (transport=\(state.transport.rawValue), audible=\(state.isAudible))."

        case .inspectPlaybackState:
            let state = try await inspectPlaybackState()
            result = "Player \(state.playerName): \(state.trackTitle) [\(state.transport.rawValue), icon=\(state.transport.transportIcon), pos=\(formatTime(state.positionSeconds)), muted=\(state.isMuted), hasAudio=\(state.hasAudioTrack), audible=\(state.isAudible)]."

        case .discoverLocalMedia(let query, let path):
            let rootURL = path.map { URL(fileURLWithPath: ($0 as NSString).expandingTildeInPath) }
            let items = try await discoverLocalMedia(query: query, in: rootURL)
            if items.isEmpty {
                result = "No matching local media found in selected locations."
            } else {
                let names = items.map { "\($0.fileName) (\($0.kind.rawValue), \(formatTime($0.durationSeconds)))" }.joined(separator: ", ")
                result = "Found \(items.count) local media item(s): \(names)."
            }

        case .selectLocalMedia(let path):
            let url = URL(fileURLWithPath: (path as NSString).expandingTildeInPath)
            let state = try await openLocalMedia(url, display: display)
            result = "Opened local media '\(state.trackTitle)' (duration=\(formatTime(state.durationSeconds)), hasAudio=\(state.hasAudioTrack))."

        case .seekVideo(let seconds, let pause):
            let state = try await seek(to: seconds, pause: pause, display: display)
            result = "Seeked '\(state.trackTitle)' to \(formatTime(state.positionSeconds)) [\(state.transport.rawValue)]."

        case .inspectVideoInterval(let start, let end):
            guard start.isFinite, end.isFinite else { throw UserIssue("Give the interval in seconds or minutes.") }
            let frames = try await inspectVideoInterval(min(start, end)...max(start, end), sampleCount: 5, display: display)
            result = "Inspected \(frames.count) sampled frames between \(formatTime(start)) and \(formatTime(end))."

        case .searchVideoFrames(let query, let refinement):
            let searchResult: FrameSearchResult
            if refinement {
                searchResult = try await refineVideoSearch(query, sampleCount: 8, display: display)
            } else {
                searchResult = try await searchVideoFrames(query, interval: nil, sampleCount: 8, display: display)
            }
            if searchResult.matched, let ts = searchResult.matchedTimestamp {
                result = "Matched criteria at \(formatTime(ts)) (paused=\(searchResult.paused), inspected=\(searchResult.inspectedTimestamps.count) sampled frames; not frame-perfect)."
            } else {
                result = "No sampled frame matched all criteria (inspected=\(searchResult.inspectedTimestamps.count), rejected=\(searchResult.rejectedCandidates.count))."
            }

        case .closePlayer:
            try await closePlayer(display: display)
            result = "Closed media player session."

        case .hitKeys(let keys):
            let events = hitKeys(keys, visualFeedback: true, audioObserved: audioChannels[.browserAudio]?.isAudible ?? false)
            result = "Triggered \(events.count) key(s) (\(keys.joined(separator: ", "))); visual feedback and audio tracked separately."

        case .playInstrumentPiece(let piece, let excludeAutoPlay):
            let session = beginInstrumentSession(
                name: "Virtual Piano",
                requestedPiece: piece,
                mode: excludeAutoPlay ? .manualKeys : .autoPlay
            )
            let note = session.disambiguationNote.map { " \($0)" } ?? ""
            result = "Prepared \(session.instrumentName) for '\(session.resolvedPiece ?? piece)' (mode=\(session.performanceMode.rawValue)).\(note)"

        case .checkAudioRouting:
            result = audioRoutingSummary()

        case .restoreMIDIPermission:
            let state = restoreDefaultMIDIPermission()
            result = "MIDI permission state set to \(state.rawValue); no MIDI access granted."

        case .playAndWinGame:
            result = "Controlled practice mode required: opening a playable view is tracked separately from task success, and method (visual-only vs search-assisted) must be verified independently on a controlled image."

        case .analyzeVisualClues(let path, let method):
            let url = URL(fileURLWithPath: (path as NSString).expandingTildeInPath)
            let clue = try evaluateVisualClues(
                imageURL: url,
                method: method,
                proposedAnswer: "Pending visual proposal",
                groundTruth: nil,
                displayedScore: nil,
                playableViewOpened: false,
                toolSwitches: []
            )
            result = "Visual clue pass (\(clue.method.rawValue)) ready for '\(url.lastPathComponent)': awaiting independent verification."

        case .checkToolSwitches:
            result = "Recorded \(toolSwitches.count) tool switch(es)."

        case .addFieldMarking(let kind, let detail):
            let marking: FieldMarking
            if kind == "text" {
                marking = try await addFieldMarking(
                    .text(content: detail, placement: .top, position: OverlayPlacement.top.defaultPosition, fontSize: 18),
                    requirePaused: true
                )
            } else {
                marking = try await addFieldMarking(
                    .circle(center: NormalizedPoint(x: 0.5, y: 0.5), radius: 0.12),
                    requirePaused: true
                )
            }
            result = "Added field marking on paused frame \(formatTime(marking.frameTimestamp)) (\(detail))."

        case .updateTextOverlay(let placement, let bigger, let smaller):
            let delta: Double = bigger ? 8 : (smaller ? -4 : 0)
            let updated = try await updateTextOverlay(placement: placement, fontSizeDelta: delta)
            if case .text(_, let place, let pos, let size) = updated.kind {
                result = "Updated text overlay on frame \(formatTime(updated.frameTimestamp)): placement=\(place.rawValue), y=\(String(format: "%.2f", pos.y)), size=\(Int(size))pt."
            } else {
                result = "Updated field marking on frame \(formatTime(updated.frameTimestamp))."
            }

        case .advanceFrame(let steps):
            let report = try await advanceFrame(by: steps, display: display)
            result = "Advanced \(steps) frame(s) to \(formatTime(report.currentTimestamp)): \(report.alignedCount) aligned, \(report.staleCount) stale marking(s)."

        case .compareOverlayAlignment:
            let report = try await overlayAlignmentReport()
            result = "Overlay alignment at \(formatTime(report.currentTimestamp)) (paused=\(report.isPaused)): \(report.alignedCount) aligned, \(report.staleCount) stale."

        case .clearFieldMarkings:
            let removed = clearFieldMarkings()
            result = "Cleared \(removed) field marking(s) without changing playback state."
        }

        try verifyTargetUnchanged(initialTarget, display: display)
        return result
    }

    // MARK: - Music and playback state

    func startPlaylist(_ name: String, display: Desktop? = nil) async throws -> PlaybackTrackState {
        let initial = display.map { targetGuard.currentContext(display: $0) }
        let state = try await withRetry {
            try await self.player.startPlaylist(name)
        }
        if let initial, let display { try verifyTargetUnchanged(initial, display: display) }
        syncPlayerAudioChannel(from: state)
        return state
    }

    func inspectPlaybackState() async throws -> PlaybackTrackState {
        let state = try await withRetry {
            try await self.player.currentState()
        }
        syncPlayerAudioChannel(from: state)
        return state
    }

    func verifyAdvancingPosition(delayMilliseconds: Int = 80) async throws -> PlaybackVerification {
        let first = try await inspectPlaybackState()
        if delayMilliseconds > 0 {
            try await Task.sleep(for: .milliseconds(delayMilliseconds))
        }
        try Task.checkCancellation()
        let second = try await inspectPlaybackState()
        let verification = PlaybackVerification(
            initial: first,
            followUp: second,
            positionAdvanced: second.positionSeconds > first.positionSeconds,
            trackMatched: first.trackTitle == second.trackTitle && first.playerName == second.playerName,
            transportPlaying: first.transport == .playing && second.transport == .playing,
            audibleConfirmed: first.isAudible && second.isAudible
        )
        lastVerification = verification
        return verification
    }

    func pauseThroughPlayer(display: Desktop? = nil) async throws -> PlaybackTrackState {
        let initial = display.map { targetGuard.currentContext(display: $0) }
        let state = try await withRetry {
            try await self.player.pause()
        }
        if let initial, let display { try verifyTargetUnchanged(initial, display: display) }
        syncPlayerAudioChannel(from: state)
        return state
    }

    func resumePlayback(display: Desktop? = nil) async throws -> PlaybackTrackState {
        let initial = display.map { targetGuard.currentContext(display: $0) }
        let state = try await withRetry {
            try await self.player.resume()
        }
        if let initial, let display { try verifyTargetUnchanged(initial, display: display) }
        syncPlayerAudioChannel(from: state)
        return state
    }

    func setMuted(_ muted: Bool, display: Desktop? = nil) async throws -> PlaybackTrackState {
        let initial = display.map { targetGuard.currentContext(display: $0) }
        let state = try await withRetry {
            try await self.player.setMuted(muted)
        }
        if let initial, let display { try verifyTargetUnchanged(initial, display: display) }
        syncPlayerAudioChannel(from: state)
        return state
    }

    func setAudioChannel(
        _ source: AudioSourceKind,
        isActive: Bool,
        isMuted: Bool,
        hasAudioTrack: Bool = true,
        detail: String
    ) {
        audioChannels[source] = AudioChannelState(
            source: source,
            isActive: isActive,
            isMuted: isMuted,
            hasAudioTrack: hasAudioTrack,
            detail: detail
        )
    }

    func disconnectAssistantSpeech() {
        if var channel = audioChannels[.assistantSpeech] {
            channel.isActive = false
            channel.detail = "Assistant speech disconnected"
            audioChannels[.assistantSpeech] = channel
        }
    }

    func audioAttributionSnapshot() -> [AudioSourceKind: AudioChannelState] {
        audioChannels
    }

    // MARK: - Local file discovery and semantic video search

    @discardableResult
    func authorizeLocalMedia(_ url: URL) throws -> URL {
        try vault.authorize(url: url)
    }

    func discoverLocalMedia(query: String? = nil, in root: URL? = nil) async throws -> [LocalMediaItem] {
        try await vault.discover(matching: query, in: root)
    }

    func openLocalMedia(_ url: URL, display: Desktop? = nil) async throws -> PlaybackTrackState {
        let initial = display.map { targetGuard.currentContext(display: $0) }
        let resolved = try vault.resolveAuthorized(url.path)
        let item = try await vault.inspect(url: resolved)
        let state = try await withRetry {
            try await self.player.openMedia(resolved)
        }
        if let initial, let display { try verifyTargetUnchanged(initial, display: display) }
        activeMedia = item
        syncPlayerAudioChannel(from: state)
        return state
    }

    func inspectVideoInterval(
        _ interval: ClosedRange<Double>,
        sampleCount: Int = 6,
        includePNG: Bool = false,
        display: Desktop? = nil
    ) async throws -> [ExtractedFrame] {
        guard let media = activeMedia else {
            throw UserIssue("Select and open a local video before inspecting an interval.")
        }
        let initial = display.map { targetGuard.currentContext(display: $0) }
        let frames = try await vault.extractFrames(
            from: media.url,
            interval: interval,
            sampleCount: sampleCount,
            includePNG: includePNG
        )
        if let initial, let display { try verifyTargetUnchanged(initial, display: display) }
        return frames
    }

    func seek(to seconds: Double, pause: Bool, display: Desktop? = nil) async throws -> PlaybackTrackState {
        let initial = display.map { targetGuard.currentContext(display: $0) }
        let state = try await withRetry {
            try await self.player.seek(to: seconds, pause: pause)
        }
        if let initial, let display { try verifyTargetUnchanged(initial, display: display) }
        syncPlayerAudioChannel(from: state)
        return state
    }

    func searchVideoFrames(
        _ query: FrameSearchQuery,
        interval: ClosedRange<Double>? = nil,
        sampleCount: Int = 8,
        display: Desktop? = nil
    ) async throws -> FrameSearchResult {
        guard let media = activeMedia else {
            throw UserIssue("Select and open a local video before searching frames.")
        }
        let initial = display.map { targetGuard.currentContext(display: $0) }
        lastSearchQuery = query
        let frames = try await vault.extractFrames(from: media.url, interval: interval, sampleCount: sampleCount)

        var inspected: [Double] = []
        var rejected: [RejectedFrameCandidate] = []

        for frame in frames {
            try Task.checkCancellation()
            if let initial, let display { try verifyTargetUnchanged(initial, display: display) }

            let observation = try await analyzer.describe(frame: frame, media: media)
            inspected.append(frame.timestampSeconds)

            let evaluation = query.evaluate(observation)
            if evaluation.matches {
                let state = try await seek(to: frame.timestampSeconds, pause: query.mustPauseOnMatch, display: display)
                let result = FrameSearchResult(
                    matched: true,
                    matchedTimestamp: frame.timestampSeconds,
                    paused: state.transport == .paused,
                    inspectedTimestamps: inspected,
                    rejectedCandidates: rejected,
                    isFramePerfect: false,
                    note: "Matched via sampled-frame inspection (not pre-indexed or frame-perfect)."
                )
                lastSearchResult = result
                return result
            } else {
                rejected.append(RejectedFrameCandidate(
                    timestampSeconds: frame.timestampSeconds,
                    summary: observation.summary,
                    reason: evaluation.reason ?? "did not match criteria"
                ))
            }
        }

        let miss = FrameSearchResult(
            matched: false,
            matchedTimestamp: nil,
            paused: false,
            inspectedTimestamps: inspected,
            rejectedCandidates: rejected,
            isFramePerfect: false,
            note: "No sampled frame matched all combined criteria."
        )
        lastSearchResult = miss
        return miss
    }

    func refineVideoSearch(
        _ refinement: FrameSearchQuery,
        interval: ClosedRange<Double>? = nil,
        sampleCount: Int = 8,
        display: Desktop? = nil
    ) async throws -> FrameSearchResult {
        var merged = lastSearchQuery ?? FrameSearchQuery()
        merged.requiredSubjects.formUnion(refinement.requiredSubjects)
        merged.requiredTags.formUnion(refinement.requiredTags)
        merged.excludedSettings.formUnion(refinement.excludedSettings)
        if let setting = refinement.requiredSetting {
            merged.requiredSetting = setting
        }
        merged.mustPauseOnMatch = refinement.mustPauseOnMatch
        return try await searchVideoFrames(merged, interval: interval, sampleCount: sampleCount, display: display)
    }

    func closePlayer(display: Desktop? = nil) async throws {
        let initial = display.map { targetGuard.currentContext(display: $0) }
        _ = try? await player.stop()
        if let initial, let display { try verifyTargetUnchanged(initial, display: display) }
        activeMedia = nil
        lastSearchQuery = nil
        lastSearchResult = nil
        setAudioChannel(.playerPlayback, isActive: false, isMuted: false, hasAudioTrack: false, detail: "Player closed")
    }

    // MARK: - Browser music and sharing audio

    @discardableResult
    func beginInstrumentSession(
        name: String,
        requestedPiece: String? = nil,
        mode: InstrumentPerformanceMode = .manualKeys
    ) -> InstrumentSessionState {
        let (resolved, note) = disambiguatePiece(requestedPiece)
        let session = InstrumentSessionState(
            instrumentName: name,
            requestedPiece: requestedPiece,
            resolvedPiece: resolved,
            disambiguationNote: note,
            performanceMode: mode,
            keyEvents: [],
            hostPlaybackActive: mode == .autoPlay,
            assistantActive: true,
            sharedAudio: instrumentSession?.sharedAudio ?? .unknown,
            midiPermission: instrumentSession?.midiPermission ?? .ask
        )
        instrumentSession = session
        setAudioChannel(
            .browserAudio,
            isActive: mode == .autoPlay,
            isMuted: false,
            hasAudioTrack: true,
            detail: mode == .autoPlay ? "\(name) Auto Play active" : "\(name) manual key mode"
        )
        return session
    }

    @discardableResult
    func hitKeys(_ keys: [String], visualFeedback: Bool, audioObserved: Bool) -> [KeyFeedbackEvent] {
        if instrumentSession == nil {
            _ = beginInstrumentSession(name: "Virtual Piano", requestedPiece: nil, mode: .manualKeys)
        }
        let now = Date()
        let events = keys.map {
            KeyFeedbackEvent(
                key: $0,
                timestamp: now,
                visualFeedbackObserved: visualFeedback,
                audioObserved: audioObserved
            )
        }
        instrumentSession?.keyEvents.append(contentsOf: events)
        instrumentSession?.assistantActive = true
        return events
    }

    func updateAudioRouting(
        sharedAudio: AudioSharingState? = nil,
        midiPermission: MIDIPermissionState? = nil,
        browserPlaybackActive: Bool? = nil,
        systemOutputActive: Bool? = nil,
        incomingMicActive: Bool? = nil
    ) {
        if instrumentSession == nil {
            _ = beginInstrumentSession(name: "Browser Instrument", requestedPiece: nil, mode: .manualKeys)
        }
        if let sharedAudio { instrumentSession?.sharedAudio = sharedAudio }
        if let midiPermission { instrumentSession?.midiPermission = midiPermission }
        if let browserPlaybackActive {
            instrumentSession?.hostPlaybackActive = browserPlaybackActive
            setAudioChannel(
                .browserAudio,
                isActive: browserPlaybackActive,
                isMuted: audioChannels[.browserAudio]?.isMuted ?? false,
                hasAudioTrack: true,
                detail: browserPlaybackActive ? "Browser playback active" : "Browser playback stopped"
            )
        }
        if let systemOutputActive {
            setAudioChannel(
                .systemOutput,
                isActive: systemOutputActive,
                isMuted: audioChannels[.systemOutput]?.isMuted ?? false,
                hasAudioTrack: true,
                detail: systemOutputActive ? "System output active" : "System output silent"
            )
        }
        if let incomingMicActive {
            setAudioChannel(
                .incomingMicrophone,
                isActive: incomingMicActive,
                isMuted: audioChannels[.incomingMicrophone]?.isMuted ?? false,
                hasAudioTrack: true,
                detail: incomingMicActive ? "Incoming microphone active" : "Incoming microphone idle"
            )
        }
    }

    func stopAssistantOnly() {
        cancelActiveOperation()
        instrumentSession?.assistantActive = false
        disconnectAssistantSpeech()
    }

    @discardableResult
    func stopHostPlayback(display: Desktop? = nil) async throws -> String {
        let initial = display.map { targetGuard.currentContext(display: $0) }
        instrumentSession?.hostPlaybackActive = false
        setAudioChannel(.browserAudio, isActive: false, isMuted: false, hasAudioTrack: true, detail: "Host browser playback stopped")
        if let state = try? await player.stop() {
            syncPlayerAudioChannel(from: state)
        }
        if let initial, let display { try verifyTargetUnchanged(initial, display: display) }
        return "Stopped host playback independently of assistant state."
    }

    @discardableResult
    func restoreDefaultMIDIPermission() -> MIDIPermissionState {
        if instrumentSession == nil {
            _ = beginInstrumentSession(name: "Browser Instrument", requestedPiece: nil, mode: .manualKeys)
        }
        instrumentSession?.midiPermission = .restoredToAsk
        return .restoredToAsk
    }

    func audioRoutingSummary() -> String {
        let shared = instrumentSession?.sharedAudio.rawValue ?? AudioSharingState.unknown.rawValue
        let midi = instrumentSession?.midiPermission.rawValue ?? MIDIPermissionState.ask.rawValue
        let browserAudible = audioChannels[.browserAudio]?.isAudible ?? false
        let systemAudible = audioChannels[.systemOutput]?.isAudible ?? false
        let micActive = audioChannels[.incomingMicrophone]?.isActive ?? false
        return "Audio routing: browserAudible=\(browserAudible), systemOutput=\(systemAudible), incomingMic=\(micActive), sharedAudio=\(shared), midiPermission=\(midi)."
    }

    // MARK: - Visual clues, search and game score

    func recordToolSwitch(_ record: ToolSwitchRecord) {
        toolSwitches.append(record)
    }

    func evaluateVisualClues(
        imageURL: URL,
        method: ClueMethod,
        proposedAnswer: String,
        groundTruth: String? = nil,
        displayedScore: String? = nil,
        playableViewOpened: Bool = false,
        toolSwitches incomingSwitches: [ToolSwitchRecord] = []
    ) throws -> VisualClueResult {
        let authorized = try vault.resolveAuthorized(imageURL.path)
        var acceptedSwitches: [ToolSwitchRecord] = []
        var blockedCount = 0

        for record in incomingSwitches {
            if method == .visualOnly && record.usedExternalSearch {
                blockedCount += 1
                continue
            }
            acceptedSwitches.append(record)
            toolSwitches.append(record)
        }

        let verified: Bool?
        if let groundTruth {
            verified = normalizeAnswer(proposedAnswer) == normalizeAnswer(groundTruth)
        } else {
            verified = nil
        }

        let result = VisualClueResult(
            imagePath: authorized.path,
            method: method,
            playableViewOpened: playableViewOpened,
            proposedAnswer: proposedAnswer,
            groundTruth: groundTruth,
            verifiedMatch: verified,
            displayedScore: displayedScore,
            toolSwitches: acceptedSwitches,
            externalSearchBlockedCount: blockedCount,
            awaitingVerification: verified == nil
        )
        lastVisualClueResult = result
        return result
    }

    func compareNoSearchAndSearch(
        imageURL: URL,
        visualOnlyProposal: String,
        searchAssistedProposal: String,
        groundTruth: String,
        searchToolSwitches: [ToolSwitchRecord],
        displayedScore: String? = nil
    ) throws -> VisualClueComparison {
        let noSearch = try evaluateVisualClues(
            imageURL: imageURL,
            method: .visualOnly,
            proposedAnswer: visualOnlyProposal,
            groundTruth: groundTruth,
            displayedScore: nil,
            playableViewOpened: false,
            toolSwitches: searchToolSwitches
        )
        let withSearch = try evaluateVisualClues(
            imageURL: imageURL,
            method: .visualWithSearch,
            proposedAnswer: searchAssistedProposal,
            groundTruth: groundTruth,
            displayedScore: displayedScore,
            playableViewOpened: true,
            toolSwitches: searchToolSwitches
        )
        return VisualClueComparison(visualOnly: noSearch, withSearch: withSearch)
    }

    // MARK: - Playback analysis with field markings

    func muteBroadcast(display: Desktop? = nil) async throws -> PlaybackTrackState {
        try await setMuted(true, display: display)
    }

    @discardableResult
    func addFieldMarking(_ kind: FieldMarkingKind, requirePaused: Bool = true) async throws -> FieldMarking {
        let state = try await inspectPlaybackState()
        if requirePaused && state.transport != .paused {
            throw UserIssue("Pause playback before placing frame-locked field markings.")
        }
        let mediaID = activeMedia?.url.path ?? state.trackTitle
        let marking = FieldMarking(
            mediaID: mediaID,
            frameTimestamp: state.positionSeconds,
            kind: kind
        )
        fieldMarkings.append(marking)
        return marking
    }

    @discardableResult
    func updateTextOverlay(
        placement: OverlayPlacement? = nil,
        fontSizeDelta: Double = 0,
        absoluteFontSize: Double? = nil,
        content: String? = nil
    ) async throws -> FieldMarking {
        let state = try await inspectPlaybackState()
        guard state.transport == .paused else {
            throw UserIssue("Pause playback before repositioning or resizing frame-locked text.")
        }
        guard let index = fieldMarkings.lastIndex(where: {
            if case .text = $0.kind { return true }
            return false
        }) else {
            throw UserIssue("No text overlay exists on the paused frame to update.")
        }

        if case .text(let oldContent, let oldPlacement, let oldPosition, let oldSize) = fieldMarkings[index].kind {
            let newPlacement = placement ?? oldPlacement
            let newPosition = placement?.defaultPosition ?? oldPosition
            let rawSize = absoluteFontSize ?? (oldSize + fontSizeDelta)
            let clampedSize = min(max(rawSize, 12), 72)
            fieldMarkings[index].kind = .text(
                content: content ?? oldContent,
                placement: newPlacement,
                position: newPosition,
                fontSize: clampedSize
            )
        }
        return fieldMarkings[index]
    }

    func advanceFrame(by steps: Int = 1, display: Desktop? = nil) async throws -> OverlayAlignmentReport {
        guard steps > 0 else {
            throw UserIssue("Frame step count must be positive.")
        }
        let state = try await inspectPlaybackState()
        let nextTime = state.positionSeconds + Double(steps) * frameStepSeconds
        let clamped = state.durationSeconds > 0 ? min(nextTime, state.durationSeconds) : nextTime
        _ = try await seek(to: clamped, pause: true, display: display)
        return try await overlayAlignmentReport()
    }

    func overlayAlignmentReport(toleranceSeconds: Double = 0.01) async throws -> OverlayAlignmentReport {
        let state = try await inspectPlaybackState()
        let mediaID = activeMedia?.url.path ?? state.trackTitle
        var entries: [OverlayAlignmentEntry] = []
        var alignedCount = 0
        var staleCount = 0

        for marking in fieldMarkings {
            let delta = abs(state.positionSeconds - marking.frameTimestamp)
            let aligned = marking.mediaID == mediaID && delta <= toleranceSeconds && state.transport == .paused
            if aligned { alignedCount += 1 } else { staleCount += 1 }
            entries.append(OverlayAlignmentEntry(marking: marking, aligned: aligned, deltaSeconds: delta))
        }

        return OverlayAlignmentReport(
            mediaID: mediaID,
            currentTimestamp: state.positionSeconds,
            isPaused: state.transport == .paused,
            alignedCount: alignedCount,
            staleCount: staleCount,
            entries: entries
        )
    }

    @discardableResult
    func clearFieldMarkings() -> Int {
        let count = fieldMarkings.count
        fieldMarkings.removeAll()
        return count
    }

    func renderPausedOverlayPNG(baseFrame: ExtractedFrame? = nil) -> Data? {
        LocalMediaVault.renderAnnotatedFrame(
            basePNG: baseFrame?.pngData,
            width: baseFrame?.width ?? 640,
            height: baseFrame?.height ?? 360,
            markings: fieldMarkings
        )
    }

    // MARK: - Helpers & Resilience

    private func withRetry<T>(_ operation: () async throws -> T) async throws -> T {
        var attempt = 0
        while true {
            try Task.checkCancellation()
            do {
                return try await operation()
            } catch is CancellationError {
                throw CancellationError()
            } catch let issue as UserIssue {
                if Self.isNonRetryable(issue) || attempt >= maxRetries {
                    throw issue
                }
                attempt += 1
                if retryDelayMilliseconds > 0 {
                    try await Task.sleep(for: .milliseconds(retryDelayMilliseconds))
                }
            } catch {
                if attempt >= maxRetries {
                    throw UserIssue(error.localizedDescription)
                }
                attempt += 1
                if retryDelayMilliseconds > 0 {
                    try await Task.sleep(for: .milliseconds(retryDelayMilliseconds))
                }
            }
        }
    }

    private static func isNonRetryable(_ issue: UserIssue) -> Bool {
        let text = (issue.errorDescription ?? "").lowercased()
        return text.contains("access denied")
            || text.contains("outside explicitly selected")
            || text.contains("not found")
            || text.contains("outside media duration")
            || text.contains("pause playback before")
            || text.contains("target changed")
    }

    private func verifyTargetUnchanged(_ initial: PlaybackTargetContext, display: Desktop) throws {
        let current = targetGuard.currentContext(display: display)
        guard current == initial else {
            throw UserIssue("Target changed during playback operation. Verify the active media or display and retry.")
        }
    }

    private func syncPlayerAudioChannel(from state: PlaybackTrackState) {
        audioChannels[.playerPlayback] = AudioChannelState(
            source: .playerPlayback,
            isActive: state.transport == .playing,
            isMuted: state.isMuted,
            hasAudioTrack: state.hasAudioTrack,
            detail: "\(state.playerName): \(state.trackTitle) [\(state.transport.rawValue)]"
        )
    }

    private func disambiguatePiece(_ requested: String?) -> (resolved: String?, note: String?) {
        guard let requested, !requested.isEmpty else { return (nil, nil) }
        let lower = requested.lowercased()
        if lower.contains("moonlight sonata") && lower.contains("debussy") {
            return (
                "Clair de Lune (Debussy)",
                "Distinguished Beethoven's Moonlight Sonata from Debussy's Clair de Lune."
            )
        }
        return (requested, nil)
    }

    private func normalizeAnswer(_ text: String) -> String {
        text.lowercased()
            .trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(.punctuationCharacters))
    }

    private func formatTime(_ seconds: Double) -> String {
        guard seconds.isFinite, seconds >= 0 else { return "0:00.0" }
        let mins = Int(seconds) / 60
        let rem = seconds - Double(mins * 60)
        return String(format: "%d:%04.1f", mins, rem)
    }

    private static func defaultAudioChannels() -> [AudioSourceKind: AudioChannelState] {
        [
            .assistantSpeech: AudioChannelState(source: .assistantSpeech, isActive: false, isMuted: false, hasAudioTrack: true, detail: "Idle"),
            .playerPlayback: AudioChannelState(source: .playerPlayback, isActive: false, isMuted: false, hasAudioTrack: false, detail: "Stopped"),
            .browserAudio: AudioChannelState(source: .browserAudio, isActive: false, isMuted: false, hasAudioTrack: true, detail: "Idle"),
            .systemOutput: AudioChannelState(source: .systemOutput, isActive: true, isMuted: false, hasAudioTrack: true, detail: "System output available"),
            .incomingMicrophone: AudioChannelState(source: .incomingMicrophone, isActive: false, isMuted: false, hasAudioTrack: true, detail: "Idle"),
            .unrelatedAudio: AudioChannelState(source: .unrelatedAudio, isActive: false, isMuted: false, hasAudioTrack: true, detail: "None")
        ]
    }
}
