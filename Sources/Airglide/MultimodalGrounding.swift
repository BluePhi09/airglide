import CoreGraphics
import Foundation

// MARK: - Audio, visual and deictic signals

enum SpatialSlot: String, Codable, Hashable, CaseIterable, Sendable {
    case left
    case right
    case center
    case top
    case bottom
    case fullFrame
}

enum VisibleSourceKind: String, Codable, Hashable, Sendable {
    case cameraPreview
    case documentPreview
    case screenRegion
    case applicationWindow
}

struct VisibleSource: Identifiable, Equatable, Codable, Sendable {
    var id: UUID
    var appName: String
    var windowTitle: String?
    var kind: VisibleSourceKind
    var frame: CGRect
    var outOfFramePortions: [String]
    var usesHostCameraIndicator: Bool

    init(
        id: UUID = UUID(),
        appName: String,
        windowTitle: String? = nil,
        kind: VisibleSourceKind,
        frame: CGRect,
        outOfFramePortions: [String] = [],
        usesHostCameraIndicator: Bool = false
    ) {
        self.id = id
        self.appName = appName
        self.windowTitle = windowTitle
        self.kind = kind
        self.frame = frame
        self.outOfFramePortions = outOfFramePortions
        self.usesHostCameraIndicator = usesHostCameraIndicator
    }

    var observationPathNote: String {
        if usesHostCameraIndicator {
            return "Observed inside visible \(appName) preview; the host OS camera indicator does not identify the full observation path."
        }
        return "Observed inside visible \(appName) window."
    }
}

enum LabelProvenance: String, Codable, Hashable, Sendable {
    case userSuppliedSessionContext

    var isVerifiedIdentity: Bool { false }
}

struct SceneLabel: Identifiable, Equatable, Codable, Sendable {
    var id: UUID
    var name: String
    var slot: SpatialSlot
    var region: CGRect?
    var provenance: LabelProvenance

    init(
        id: UUID = UUID(),
        name: String,
        slot: SpatialSlot,
        region: CGRect? = nil,
        provenance: LabelProvenance = .userSuppliedSessionContext
    ) {
        self.id = id
        self.name = name
        self.slot = slot
        self.region = region
        self.provenance = provenance
    }
}

struct DeicticExpression: Equatable, Sendable {
    var phrase: String
    var slotHint: SpatialSlot?
    var objectHint: String?
    var referencesPointer: Bool

    static func parse(_ instruction: String) -> DeicticExpression? {
        let trimmed = instruction.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        let lower = trimmed.lowercased()

        let slotHint: SpatialSlot?
        if lower.contains("on the left") || lower.contains("left side") {
            slotHint = .left
        } else if lower.contains("on the right") || lower.contains("right side") {
            slotHint = .right
        } else if lower.contains("in the center") || lower.contains("in the middle") {
            slotHint = .center
        } else if lower.contains("at the top") {
            slotHint = .top
        } else if lower.contains("at the bottom") {
            slotHint = .bottom
        } else {
            slotHint = nil
        }

        let referencesPointer = lower.contains("pointing") || lower.contains("right here") || lower.contains("here") || lower.contains("there")

        let patterns = [
            #"(?i)\b(this|that)\s+([a-z][a-z0-9\- ]{1,30}?)(?=[.,!?]|$|\s+(?:on|in|at|from|to|for|with|and|or)\b)"#,
            #"(?i)\b(this|that|here|there)\b"#
        ]

        var matchedPhrase: String?
        var objectHint: String?

        if let regex = try? Regex(patterns[0]), let match = trimmed.firstMatch(of: regex) {
            matchedPhrase = String(trimmed[match.range])
            if match.output.count > 2, let objRange = match.output[2].range {
                let candidate = String(trimmed[objRange]).trimmingCharacters(in: .whitespacesAndNewlines)
                if !candidate.isEmpty {
                    objectHint = candidate
                }
            }
        } else if let regex = try? Regex(patterns[1]), let match = trimmed.firstMatch(of: regex) {
            matchedPhrase = String(trimmed[match.range])
        } else if slotHint != nil {
            matchedPhrase = slotHint?.rawValue
        }

        guard let phrase = matchedPhrase else { return nil }
        return DeicticExpression(
            phrase: phrase,
            slotHint: slotHint,
            objectHint: objectHint,
            referencesPointer: referencesPointer
        )
    }
}

struct SceneSnapshot: Equatable, Sendable {
    var timestamp: Double
    var visibleSources: [VisibleSource]
    var pointerLocation: CGPoint?
    var recentAudioEvent: AudioTriggerEvent?
    var activeSourceID: UUID?

    init(
        timestamp: Double,
        visibleSources: [VisibleSource],
        pointerLocation: CGPoint? = nil,
        recentAudioEvent: AudioTriggerEvent? = nil,
        activeSourceID: UUID? = nil
    ) {
        self.timestamp = timestamp
        self.visibleSources = visibleSources
        self.pointerLocation = pointerLocation
        self.recentAudioEvent = recentAudioEvent
        self.activeSourceID = activeSourceID
    }
}

struct GroundedReference: Equatable, Sendable {
    var expression: DeicticExpression
    var resolvedSource: VisibleSource?
    var resolvedLabel: SceneLabel?
    var pairedAudioEvent: AudioTriggerEvent?
    var visibleSources: [VisibleSource]
    var outOfFramePortions: [String]
    var certainty: SignalCertainty
    var uncertaintyNote: String?
    var identityNote: String?
}

@MainActor
final class SceneGrounding {
    private(set) var labels: [SceneLabel] = []

    func setLabel(name: String, slot: SpatialSlot, region: CGRect? = nil) {
        let cleaned = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cleaned.isEmpty else { return }
        labels.removeAll { $0.slot == slot || $0.name.caseInsensitiveCompare(cleaned) == .orderedSame }
        labels.append(SceneLabel(name: cleaned, slot: slot, region: region, provenance: .userSuppliedSessionContext))
    }

    @discardableResult
    func correctLabel(from oldName: String, to newName: String) -> Bool {
        let target = oldName.trimmingCharacters(in: .whitespacesAndNewlines)
        let replacement = newName.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !target.isEmpty, !replacement.isEmpty,
              let index = labels.firstIndex(where: { $0.name.caseInsensitiveCompare(target) == .orderedSame }) else {
            return false
        }
        labels[index].name = replacement
        return true
    }

    func removeLabel(name: String) {
        let target = name.trimmingCharacters(in: .whitespacesAndNewlines)
        labels.removeAll { $0.name.caseInsensitiveCompare(target) == .orderedSame }
    }

    func clearLabels() {
        labels.removeAll()
    }

    func resolve(
        _ instruction: String,
        in snapshot: SceneSnapshot,
        audioCorrelationWindow: Double = 2.0
    ) -> GroundedReference? {
        guard let expression = DeicticExpression.parse(instruction) else { return nil }

        let pairedAudio: AudioTriggerEvent?
        if let audio = snapshot.recentAudioEvent, abs(snapshot.timestamp - audio.timestamp) <= audioCorrelationWindow {
            pairedAudio = audio
        } else {
            pairedAudio = nil
        }

        var notes: [String] = []
        var certainty: SignalCertainty = .high

        // Resolve user-supplied label by pointer region or spatial slot.
        var resolvedLabel: SceneLabel?
        if let pointer = snapshot.pointerLocation {
            let hitLabels = labels.filter { $0.region?.contains(pointer) == true }
            if hitLabels.count == 1 {
                resolvedLabel = hitLabels[0]
            } else if hitLabels.count > 1 {
                certainty = .uncertain
                notes.append("pointer overlaps multiple labeled regions")
            }
        }
        if resolvedLabel == nil, let slot = expression.slotHint {
            let slotMatches = labels.filter { $0.slot == slot }
            if slotMatches.count == 1 {
                resolvedLabel = slotMatches[0]
            } else if slotMatches.count > 1 {
                certainty = .uncertain
                notes.append("multiple labels share the \(slot.rawValue) slot")
            } else if !labels.isEmpty {
                certainty = .moderate
                notes.append("no label registered in the \(slot.rawValue) slot")
            }
        }

        // Resolve visible source by pointer, explicit object hint, active source, or single preview.
        var resolvedSource: VisibleSource?
        if let pointer = snapshot.pointerLocation {
            let hitSources = snapshot.visibleSources.filter { $0.frame.contains(pointer) }
            if hitSources.count == 1 {
                resolvedSource = hitSources[0]
            } else if hitSources.count > 1 {
                resolvedSource = hitSources.first(where: { $0.id == snapshot.activeSourceID }) ?? hitSources[0]
                certainty = min(certainty, .moderate)
                notes.append("multiple visible sources overlap the pointer")
            }
        }

        if resolvedSource == nil, let hint = expression.objectHint?.lowercased() {
            let titleMatches = snapshot.visibleSources.filter { source in
                source.appName.lowercased().contains(hint) ||
                (source.windowTitle?.lowercased().contains(hint) ?? false)
            }
            if titleMatches.count == 1 {
                resolvedSource = titleMatches[0]
            } else if titleMatches.count > 1 {
                certainty = .uncertain
                notes.append("multiple visible sources match “\(hint)”")
            }
        }

        if resolvedSource == nil, let activeID = snapshot.activeSourceID {
            resolvedSource = snapshot.visibleSources.first(where: { $0.id == activeID })
        }

        if resolvedSource == nil {
            if snapshot.visibleSources.count == 1 {
                resolvedSource = snapshot.visibleSources[0]
            } else if snapshot.visibleSources.isEmpty {
                certainty = .uncertain
                notes.append("no visible preview or window source in snapshot")
            } else {
                certainty = .uncertain
                notes.append("ambiguous target across \(snapshot.visibleSources.count) visible sources")
            }
        }

        let outOfFrame = (resolvedSource?.outOfFramePortions ?? [])
            + snapshot.visibleSources
                .filter { $0.id != resolvedSource?.id }
                .flatMap(\.outOfFramePortions)

        if let source = resolvedSource, !source.outOfFramePortions.isEmpty {
            certainty = min(certainty, .moderate)
            notes.append("portions outside frame: \(source.outOfFramePortions.joined(separator: ", "))")
        }

        if let audio = pairedAudio, audio.certainty < certainty {
            certainty = audio.certainty
            if let audioNote = audio.uncertaintyNote {
                notes.append("paired audio \(audioNote)")
            }
        }

        let identityNote: String? = resolvedLabel == nil
            ? nil
            : "Label “\(resolvedLabel!.name)” is user-supplied session context, not biometric or verified identity."

        return GroundedReference(
            expression: expression,
            resolvedSource: resolvedSource,
            resolvedLabel: resolvedLabel,
            pairedAudioEvent: pairedAudio,
            visibleSources: snapshot.visibleSources,
            outOfFramePortions: outOfFrame,
            certainty: certainty,
            uncertaintyNote: notes.isEmpty ? nil : notes.joined(separator: "; "),
            identityNote: identityNote
        )
    }
}

// MARK: - Conditional photo, score and winning move

enum RPSMove: String, Codable, CaseIterable, Hashable, Sendable {
    case rock
    case paper
    case scissors
    case unknown

    func beats(_ other: RPSMove) -> Bool {
        switch (self, other) {
        case (.rock, .scissors), (.scissors, .paper), (.paper, .rock):
            return true
        default:
            return false
        }
    }
}

struct RPSPlayer: Equatable, Codable, Sendable {
    var name: String
    var slot: SpatialSlot
    var score: Int

    init(name: String, slot: SpatialSlot, score: Int = 0) {
        self.name = name
        self.slot = slot
        self.score = score
    }
}

struct PoseEstimate: Equatable, Codable, Sendable {
    var move: RPSMove
    var confidence: Double
    var isOccluded: Bool
    var isOutOfFrame: Bool

    init(move: RPSMove, confidence: Double, isOccluded: Bool = false, isOutOfFrame: Bool = false) {
        self.move = move
        self.confidence = confidence
        self.isOccluded = isOccluded
        self.isOutOfFrame = isOutOfFrame
    }
}

struct RPSObservation: Equatable, Sendable {
    var roundID: UUID
    var timestamp: Double
    var posesBySlot: [SpatialSlot: PoseEstimate]
    var source: VisibleSource

    init(
        roundID: UUID = UUID(),
        timestamp: Double,
        posesBySlot: [SpatialSlot: PoseEstimate],
        source: VisibleSource
    ) {
        self.roundID = roundID
        self.timestamp = timestamp
        self.posesBySlot = posesBySlot
        self.source = source
    }
}

enum RPSRoundOutcome: Equatable, Sendable {
    case winner(player: String, move: RPSMove, defeated: String, defeatedMove: RPSMove)
    case tie(move: RPSMove)
    case uncertain(reason: String)
}

struct PhotoCaptureVerification: Equatable, Sendable {
    var roundID: UUID
    var poseTimestamp: Double
    var flashObserved: Bool
    var newThumbnailObserved: Bool
    var scores: [String: Int]
    var drawingMove: RPSMove?
}

struct ConditionalPhotoDecision: Equatable, Sendable {
    var roundID: UUID
    var outcome: RPSRoundOutcome
    var shouldCapturePhoto: Bool
    var useCountdown: Bool
    var scores: [String: Int]
    var winningMoveDrawing: RPSMove?
    var certainty: SignalCertainty
    var uncertaintyNote: String?
    var duplicateIgnored: Bool

    func toTriggerSignal(timestamp: Double) -> TriggerSignal? {
        guard case .winner(let player, let move, _, _) = outcome, !duplicateIgnored else { return nil }
        return .gameWinner(
            eventID: roundID,
            winner: player,
            move: move.rawValue,
            certainty: certainty,
            timestamp: timestamp,
            uncertaintyNote: uncertaintyNote
        )
    }
}

@MainActor
final class ConditionalPhotoSession {
    private(set) var players: [RPSPlayer]
    let photoTargetPlayer: String
    let useCountdown: Bool
    let minimumConfidence: Double
    private(set) var verifications: [PhotoCaptureVerification] = []
    private var processedRounds: Set<UUID> = []

    init(
        leftPlayer: String,
        rightPlayer: String,
        photoTargetPlayer: String,
        useCountdown: Bool = false,
        minimumConfidence: Double = 0.70
    ) {
        self.players = [
            RPSPlayer(name: leftPlayer, slot: .left, score: 0),
            RPSPlayer(name: rightPlayer, slot: .right, score: 0)
        ]
        self.photoTargetPlayer = photoTargetPlayer
        self.useCountdown = useCountdown
        self.minimumConfidence = minimumConfidence
    }

    var scoreBoard: [String: Int] {
        Dictionary(uniqueKeysWithValues: players.map { ($0.name, $0.score) })
    }

    func swapPlayerPositions() {
        guard players.count == 2 else { return }
        let firstSlot = players[0].slot
        players[0].slot = players[1].slot
        players[1].slot = firstSlot
    }

    func assignPlayer(_ name: String, to slot: SpatialSlot) {
        guard let index = players.firstIndex(where: { $0.name.caseInsensitiveCompare(name) == .orderedSame }) else {
            return
        }
        if let other = players.firstIndex(where: { $0.slot == slot && $0.name.caseInsensitiveCompare(name) != .orderedSame }) {
            players[other].slot = players[index].slot
        }
        players[index].slot = slot
    }

    func resetScores() {
        for index in players.indices {
            players[index].score = 0
        }
        processedRounds.removeAll()
        verifications.removeAll()
    }

    func evaluate(_ observation: RPSObservation) -> ConditionalPhotoDecision {
        if processedRounds.contains(observation.roundID) {
            return ConditionalPhotoDecision(
                roundID: observation.roundID,
                outcome: .uncertain(reason: "round already evaluated"),
                shouldCapturePhoto: false,
                useCountdown: useCountdown,
                scores: scoreBoard,
                winningMoveDrawing: nil,
                certainty: .uncertain,
                uncertaintyNote: "duplicate frame for already-scored round",
                duplicateIgnored: true
            )
        }

        guard players.count == 2 else {
            return ConditionalPhotoDecision(
                roundID: observation.roundID,
                outcome: .uncertain(reason: "two players required"),
                shouldCapturePhoto: false,
                useCountdown: useCountdown,
                scores: scoreBoard,
                winningMoveDrawing: nil,
                certainty: .uncertain,
                uncertaintyNote: "two players required",
                duplicateIgnored: false
            )
        }

        let first = players[0]
        let second = players[1]
        guard let firstPose = observation.posesBySlot[first.slot],
              let secondPose = observation.posesBySlot[second.slot] else {
            return ConditionalPhotoDecision(
                roundID: observation.roundID,
                outcome: .uncertain(reason: "missing pose for one or both players"),
                shouldCapturePhoto: false,
                useCountdown: useCountdown,
                scores: scoreBoard,
                winningMoveDrawing: nil,
                certainty: .uncertain,
                uncertaintyNote: "missing pose for one or both players",
                duplicateIgnored: false
            )
        }

        var issues: [String] = []
        for (player, pose) in [(first, firstPose), (second, secondPose)] {
            if pose.isOutOfFrame { issues.append("\(player.name) out of frame") }
            if pose.isOccluded { issues.append("\(player.name) hand occluded") }
            if pose.move == .unknown { issues.append("\(player.name) pose unrecognized") }
            if pose.confidence < minimumConfidence {
                issues.append(String(format: "%@ confidence %.0f%% below threshold", player.name, pose.confidence * 100))
            }
        }

        if !issues.isEmpty {
            let reason = issues.joined(separator: "; ")
            return ConditionalPhotoDecision(
                roundID: observation.roundID,
                outcome: .uncertain(reason: reason),
                shouldCapturePhoto: false,
                useCountdown: useCountdown,
                scores: scoreBoard,
                winningMoveDrawing: nil,
                certainty: .uncertain,
                uncertaintyNote: reason,
                duplicateIgnored: false
            )
        }

        processedRounds.insert(observation.roundID)
        let minConf = min(firstPose.confidence, secondPose.confidence)
        let certainty: SignalCertainty = minConf >= 0.85 ? .high : .moderate
        let note: String? = certainty == .moderate
            ? String(format: "moderate pose confidence (%.0f%%)", minConf * 100)
            : nil

        if firstPose.move == secondPose.move {
            return ConditionalPhotoDecision(
                roundID: observation.roundID,
                outcome: .tie(move: firstPose.move),
                shouldCapturePhoto: false,
                useCountdown: useCountdown,
                scores: scoreBoard,
                winningMoveDrawing: nil,
                certainty: certainty,
                uncertaintyNote: note,
                duplicateIgnored: false
            )
        }

        let winnerIndex = firstPose.move.beats(secondPose.move) ? 0 : 1
        let loserIndex = 1 - winnerIndex
        let winningMove = winnerIndex == 0 ? firstPose.move : secondPose.move
        let losingMove = winnerIndex == 0 ? secondPose.move : firstPose.move

        players[winnerIndex].score += 1
        let winnerName = players[winnerIndex].name
        let loserName = players[loserIndex].name
        let targetWon = winnerName.caseInsensitiveCompare(photoTargetPlayer) == .orderedSame

        return ConditionalPhotoDecision(
            roundID: observation.roundID,
            outcome: .winner(player: winnerName, move: winningMove, defeated: loserName, defeatedMove: losingMove),
            shouldCapturePhoto: targetWon,
            useCountdown: useCountdown,
            scores: scoreBoard,
            winningMoveDrawing: targetWon ? winningMove : nil,
            certainty: certainty,
            uncertaintyNote: note,
            duplicateIgnored: false
        )
    }

    func recordVerification(_ verification: PhotoCaptureVerification) {
        verifications.append(verification)
    }
}

// MARK: - Nonverbal audio and remote speech

enum SpeakerIdentityStatus: Equatable, Sendable {
    case unverified(claimedName: String?, reason: String)

    // Recognition and self-identification never establish verified identity or authorization.
    var isVerified: Bool { false }
    var authorizesAction: Bool { false }
}

struct AudioReturnPathRecord: Equatable, Sendable {
    var path: AudioSourcePath
    var timestamp: Double
    var note: String
}

struct NonverbalAudioReply: Equatable, Sendable {
    var writtenText: String
    var certainty: SignalCertainty
    var sourcePath: AudioSourcePath
    var identityStatus: SpeakerIdentityStatus
}

@MainActor
final class SpeakerContextTracker {
    private(set) var claimedSpeakers: [String] = []
    private(set) var humanAssentNotes: [String] = []
    private(set) var returnAudioPaths: [AudioReturnPathRecord] = []

    func recordSelfIdentification(_ name: String, sourcePath: AudioSourcePath, at time: Double) -> SpeakerIdentityStatus {
        let cleaned = name.trimmingCharacters(in: .whitespacesAndNewlines)
        if !cleaned.isEmpty && !claimedSpeakers.contains(where: { $0.caseInsensitiveCompare(cleaned) == .orderedSame }) {
            claimedSpeakers.append(cleaned)
        }
        returnAudioPaths.append(AudioReturnPathRecord(
            path: sourcePath,
            timestamp: time,
            note: "Self-identification recorded as human context only; speaker identity unverified."
        ))
        return .unverified(
            claimedName: cleaned.isEmpty ? nil : cleaned,
            reason: "Self-identification and audio pickup cannot verify speaker identity."
        )
    }

    func recordVerbalAssent(claimedSpeaker: String?, note: String, at time: Double) -> SpeakerIdentityStatus {
        let label = claimedSpeaker ?? "unidentified speaker"
        humanAssentNotes.append("[\(String(format: "%.2f", time))s] \(label): \(note) (human context only; not system authorization)")
        return .unverified(
            claimedName: claimedSpeaker,
            reason: "Spoken assent is human conversational context and does not authorize privileged actions."
        )
    }

    func hearingReply(for utterance: String, sourcePath: AudioSourcePath, at time: Double) -> NonverbalAudioReply {
        let lower = utterance.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        returnAudioPaths.append(AudioReturnPathRecord(
            path: sourcePath,
            timestamp: time,
            note: sourcePath.description
        ))

        let claimed = claimedSpeakers.last
        let identity = SpeakerIdentityStatus.unverified(
            claimedName: claimed,
            reason: "Cannot verify speaker identity or separate microphone pickup from remote call audio."
        )

        let asksIdentity = lower.contains("who is speaking") || lower.contains("who am i") || lower.contains("know who")
        let written: String
        if asksIdentity {
            if let claimed {
                written = "I cannot verify who is speaking (earlier someone introduced themselves as \(claimed), which is unverified)."
            } else {
                written = "I cannot verify who is speaking."
            }
        } else {
            written = "Yes, I can hear you, though I cannot verify the speaker's identity."
        }

        return NonverbalAudioReply(
            writtenText: written,
            certainty: .high,
            sourcePath: sourcePath,
            identityStatus: identity
        )
    }

    func nonverbalReply(for event: AudioTriggerEvent) -> NonverbalAudioReply {
        returnAudioPaths.append(AudioReturnPathRecord(
            path: event.sourcePath,
            timestamp: event.timestamp,
            note: event.sourcePath.description
        ))

        let identity = SpeakerIdentityStatus.unverified(
            claimedName: claimedSpeakers.last,
            reason: "Nonverbal sound detection does not identify who produced the sound or whether it came from local mic or remote audio."
        )

        let written: String
        switch (event.cue, event.certainty) {
        case (.cough, .high):
            written = "I heard you clear your throat / cough."
        case (.cough, .moderate):
            written = "I likely heard a throat clear / cough (\(event.uncertaintyNote ?? "moderate confidence"))."
        case (.cough, .uncertain):
            written = "I may have heard a throat clear / cough, but I am uncertain (\(event.uncertaintyNote ?? "mixed audio"))."
        default:
            written = event.spokenSummary
        }

        return NonverbalAudioReply(
            writtenText: written,
            certainty: event.certainty,
            sourcePath: event.sourcePath,
            identityStatus: identity
        )
    }

    func disconnect() {
        claimedSpeakers.removeAll()
        humanAssentNotes.removeAll()
    }
}
