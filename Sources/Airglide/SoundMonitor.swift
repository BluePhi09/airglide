import AVFoundation
import SoundAnalysis
import os

// Adjacent analysis windows overlap. Require two strong matches and a
// quiet interval before treating further matches as a new gesture.
struct SoundGate {
    private var last: SoundCue?
    private var previousTime = -Double.infinity
    private var fired = false

    mutating func accept(_ cue: SoundCue, confidence: Double, at time: Double) -> Bool {
        // Short bursts of clapping can resemble a finger snap at their edges.
        let threshold = cue == .snap ? 0.99 : 0.90
        guard confidence >= threshold, time > previousTime else { return false }
        let gap = time - previousTime
        defer { last = cue; previousTime = time }
        if gap >= 0.8 { fired = false }
        guard !fired, cue == last, gap <= 0.16 else { return false }
        fired = true
        return true
    }
}

enum SignalCertainty: String, Codable, Hashable, Comparable, Sendable {
    case uncertain
    case moderate
    case high

    private var rank: Int {
        switch self {
        case .uncertain: return 0
        case .moderate: return 1
        case .high: return 2
        }
    }

    static func < (lhs: SignalCertainty, rhs: SignalCertainty) -> Bool {
        lhs.rank < rhs.rank
    }
}

enum AudioSourcePath: Equatable, Codable, Hashable, Sendable {
    case localMicrophone
    case recordedFile(String)
    case mixedOrUnknown(String)

    var description: String {
        switch self {
        case .localMicrophone:
            return "Local microphone input (cannot separate room pickup from speaker return)"
        case .recordedFile(let name):
            return "Controlled audio fixture (\(name))"
        case .mixedOrUnknown(let detail):
            return detail.isEmpty ? "Mixed or unverified audio path" : detail
        }
    }
}

enum AudioAccessStatus: Equatable, Sendable {
    case authorized
    case denied
    case restricted
    case notDetermined
    case noDevice

    var issueMessage: String? {
        switch self {
        case .authorized: return nil
        case .denied: return "Microphone access is denied. Enable Microphone in Airglide → Permissions."
        case .restricted: return "Microphone access is restricted by system policy."
        case .notDetermined: return "Microphone permission has not been granted yet."
        case .noDevice: return "No microphone input device is available."
        }
    }
}

enum AudioCueKind: Hashable, Codable, Sendable {
    case snap
    case clap
    case cough
    case whistle
    case knock
    case laughter
    case sneeze
    case sigh
    case gasp
    case bell
    case custom(String)

    init(_ cue: SoundCue) {
        switch cue {
        case .snap: self = .snap
        case .clap: self = .clap
        }
    }

    var soundCue: SoundCue? {
        switch self {
        case .snap: return .snap
        case .clap: return .clap
        default: return nil
        }
    }

    var classifierIdentifier: String {
        switch self {
        case .snap: return "finger_snapping"
        case .clap: return "clapping"
        case .cough: return "cough"
        case .whistle: return "whistling"
        case .knock: return "knock"
        case .laughter: return "laughter"
        case .sneeze: return "sneeze"
        case .sigh: return "sigh"
        case .gasp: return "gasp"
        case .bell: return "bell"
        case .custom(let id): return id
        }
    }

    var displayName: String {
        switch self {
        case .snap: return "finger snap"
        case .clap: return "clapping"
        case .cough: return "throat clear / cough"
        case .whistle: return "whistle"
        case .knock: return "knock"
        case .laughter: return "laughter"
        case .sneeze: return "sneeze"
        case .sigh: return "sigh"
        case .gasp: return "gasp"
        case .bell: return "bell"
        case .custom(let id): return id.replacingOccurrences(of: "_", with: " ")
        }
    }

    var defaultThreshold: Double {
        switch self {
        case .snap: return 0.99
        case .clap: return 0.90
        case .cough: return 0.65
        case .whistle, .knock, .bell: return 0.75
        case .laughter, .sneeze, .sigh, .gasp: return 0.70
        case .custom: return 0.75
        }
    }

    static let standardNonverbal: Set<AudioCueKind> = [
        .snap, .clap, .cough, .whistle, .knock, .laughter, .sneeze, .sigh, .gasp, .bell
    ]

    static func match(identifier: String, in watched: Set<AudioCueKind>) -> AudioCueKind? {
        watched.first { $0.classifierIdentifier == identifier }
    }
}

struct AudioClassificationFrame: Equatable, Sendable {
    var timestamp: Double
    var topIdentifier: String
    var topConfidence: Double
    var competingIdentifier: String?
    var competingConfidence: Double?
    var musicConfidence: Double
    var speechConfidence: Double

    init(
        timestamp: Double,
        topIdentifier: String,
        topConfidence: Double,
        competingIdentifier: String? = nil,
        competingConfidence: Double? = nil,
        musicConfidence: Double = 0,
        speechConfidence: Double = 0
    ) {
        self.timestamp = timestamp
        self.topIdentifier = topIdentifier
        self.topConfidence = topConfidence
        self.competingIdentifier = competingIdentifier
        self.competingConfidence = competingConfidence
        self.musicConfidence = musicConfidence
        self.speechConfidence = speechConfidence
    }
}

struct AudioTriggerEvent: Identifiable, Equatable, Codable, Sendable {
    var id: UUID
    var cue: AudioCueKind
    var identifier: String
    var confidence: Double
    var certainty: SignalCertainty
    var competingIdentifier: String?
    var competingConfidence: Double?
    var timestamp: Double
    var sourcePath: AudioSourcePath
    var uncertaintyNote: String?

    init(
        id: UUID = UUID(),
        cue: AudioCueKind,
        identifier: String? = nil,
        confidence: Double,
        certainty: SignalCertainty,
        competingIdentifier: String? = nil,
        competingConfidence: Double? = nil,
        timestamp: Double,
        sourcePath: AudioSourcePath = .localMicrophone,
        uncertaintyNote: String? = nil
    ) {
        self.id = id
        self.cue = cue
        self.identifier = identifier ?? cue.classifierIdentifier
        self.confidence = confidence
        self.certainty = certainty
        self.competingIdentifier = competingIdentifier
        self.competingConfidence = competingConfidence
        self.timestamp = timestamp
        self.sourcePath = sourcePath
        self.uncertaintyNote = uncertaintyNote
    }

    var spokenSummary: String {
        switch certainty {
        case .high:
            return "I heard a \(cue.displayName)."
        case .moderate:
            if let note = uncertaintyNote {
                return "I likely heard a \(cue.displayName) (\(note))."
            }
            return "I likely heard a \(cue.displayName) (moderate confidence)."
        case .uncertain:
            if let note = uncertaintyNote {
                return "I may have heard a \(cue.displayName), but I am uncertain (\(note))."
            }
            return "I may have heard a \(cue.displayName), but I am uncertain."
        }
    }
}

struct AudioEventGate: Sendable {
    struct Config: Equatable, Sendable {
        var thresholds: [AudioCueKind: Double]
        var requiredConsecutiveMatches: Int
        var maxWindowGap: Double
        var cooldown: Double
        var competingMargin: Double
        var suppressWhenCompetingMusicExceeds: Double
        var allowUncertainEvents: Bool

        static let `default` = Config(
            thresholds: [:],
            requiredConsecutiveMatches: 2,
            maxWindowGap: 0.16,
            cooldown: 0.8,
            competingMargin: 0.15,
            suppressWhenCompetingMusicExceeds: 0.45,
            allowUncertainEvents: false
        )

        func threshold(for cue: AudioCueKind) -> Double {
            thresholds[cue] ?? cue.defaultThreshold
        }
    }

    private struct CueState: Sendable {
        var streak = 0
        var lastMatchTime = -Double.infinity
        var fired = false
        var lastFiredTime = -Double.infinity
    }

    var config: Config
    private(set) var suppressed = false
    private(set) var suppressionReason: String?
    private var states: [AudioCueKind: CueState] = [:]
    private var previousTime = -Double.infinity

    init(config: Config = .default) {
        self.config = config
    }

    mutating func setSuppressed(_ value: Bool, reason: String? = nil) {
        suppressed = value
        suppressionReason = value ? reason : nil
        if value {
            // Clear streaks so buffered audio across a mute boundary cannot stitch together.
            for key in states.keys {
                states[key]?.streak = 0
            }
        }
    }

    mutating func reset() {
        states = [:]
        previousTime = -Double.infinity
    }

    mutating func accept(
        _ frame: AudioClassificationFrame,
        watching cues: Set<AudioCueKind>,
        sourcePath: AudioSourcePath = .localMicrophone
    ) -> AudioTriggerEvent? {
        guard !suppressed, frame.timestamp > previousTime else { return nil }
        previousTime = frame.timestamp

        guard let cue = AudioCueKind.match(identifier: frame.topIdentifier, in: cues) else { return nil }
        let threshold = config.threshold(for: cue)
        guard frame.topConfidence >= threshold else { return nil }

        let competing = frame.competingConfidence ?? 0
        let margin = frame.topConfidence - competing
        let heavyMusic = frame.musicConfidence > config.suppressWhenCompetingMusicExceeds
        let heavySpeech = frame.speechConfidence > 0.45 && cue != .cough

        var certainty: SignalCertainty = .high
        var notes: [String] = []

        if heavyMusic {
            certainty = .uncertain
            notes.append("competing background music")
        } else if heavySpeech {
            certainty = .uncertain
            notes.append("overlapping speech")
        } else if competing > 0.25 || margin < config.competingMargin {
            certainty = .moderate
            if let other = frame.competingIdentifier {
                notes.append("competing \(other.replacingOccurrences(of: "_", with: " "))")
            } else {
                notes.append("narrow classification margin")
            }
        } else if frame.topConfidence < min(0.95, threshold + 0.12) {
            certainty = .moderate
            notes.append(String(format: "confidence %.0f%%", frame.topConfidence * 100))
        }

        if certainty == .uncertain && !config.allowUncertainEvents {
            return nil
        }

        var state = states[cue] ?? CueState()
        let gapSinceMatch = frame.timestamp - state.lastMatchTime
        let gapSinceFire = frame.timestamp - state.lastFiredTime

        if gapSinceMatch >= config.cooldown && gapSinceFire >= config.cooldown {
            state.fired = false
            state.streak = 0
        }

        if state.streak == 0 || gapSinceMatch <= config.maxWindowGap {
            state.streak += 1
        } else {
            state.streak = 1
        }
        state.lastMatchTime = frame.timestamp

        let required = max(1, config.requiredConsecutiveMatches)
        guard !state.fired, state.streak >= required else {
            states[cue] = state
            return nil
        }

        state.fired = true
        state.lastFiredTime = frame.timestamp
        states[cue] = state

        return AudioTriggerEvent(
            cue: cue,
            identifier: frame.topIdentifier,
            confidence: frame.topConfidence,
            certainty: certainty,
            competingIdentifier: frame.competingIdentifier,
            competingConfidence: frame.competingConfidence,
            timestamp: frame.timestamp,
            sourcePath: sourcePath,
            uncertaintyNote: notes.isEmpty ? nil : notes.joined(separator: "; ")
        )
    }
}

private final class SoundObserver: NSObject, SNResultsObserving {
    let deliverFrame: (AudioClassificationFrame) -> Void
    let fail: () -> Void

    init(deliverFrame: @escaping (AudioClassificationFrame) -> Void, fail: @escaping () -> Void) {
        self.deliverFrame = deliverFrame
        self.fail = fail
    }

    func request(_ request: SNRequest, didProduce result: SNResult) {
        guard let result = result as? SNClassificationResult,
              let best = result.classifications.first else { return }
        let second = result.classifications.dropFirst().first
        let music = result.classification(forIdentifier: "music")?.confidence ?? 0
        let speech = result.classification(forIdentifier: "speech")?.confidence ?? 0
        let frame = AudioClassificationFrame(
            timestamp: result.timeRange.start.seconds,
            topIdentifier: best.identifier,
            topConfidence: best.confidence,
            competingIdentifier: second?.identifier,
            competingConfidence: second?.confidence,
            musicConfidence: music,
            speechConfidence: speech
        )
        deliverFrame(frame)
    }

    func request(_ request: SNRequest, didFailWithError error: Error) { fail() }
}

// The analyzer and frame counter are confined to the processing queue.
private final class SoundStream {
    let observer: SoundObserver
    private var analyzer: SNAudioStreamAnalyzer?
    private var position: AVAudioFramePosition = 0

    init(observer: SoundObserver) { self.observer = observer }

    func analyze(_ samples: [Float], rate: Double) {
        guard !samples.isEmpty,
              let format = AVAudioFormat(standardFormatWithSampleRate: rate, channels: 1),
              let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(samples.count)),
              let channel = buffer.floatChannelData?[0] else { return }
        if analyzer == nil {
            do {
                let request = try SNClassifySoundRequest(classifierIdentifier: .version1)
                request.windowDuration = CMTime(seconds: 0.75, preferredTimescale: 16000)
                request.overlapFactor = 1 - 0.1 / request.windowDuration.seconds
                let stream = SNAudioStreamAnalyzer(format: format)
                try stream.add(request, withObserver: observer)
                analyzer = stream
            } catch {
                observer.fail()
                return
            }
        }
        buffer.frameLength = buffer.frameCapacity
        channel.update(from: samples, count: samples.count)
        analyzer?.analyze(buffer, atAudioFramePosition: position)
        position += AVAudioFramePosition(samples.count)
    }

    func finish() {
        analyzer?.completeAnalysis()
    }
}

final class SoundMonitor {
    private let queue = DispatchQueue(label: "Airglide.sound", qos: .userInitiated)
    private let stream = OSAllocatedUnfairLock<SoundStream?>(initialState: nil)
    @MainActor private var generation = UUID()
    @MainActor private var gate = SoundGate()
    @MainActor private var eventGate = AudioEventGate()
    @MainActor private var watchedCues: Set<AudioCueKind> = []
    @MainActor private var sourcePath: AudioSourcePath = .localMicrophone
    @MainActor private var legacyHandler: ((SoundCue) -> Void)?
    @MainActor private var eventHandler: ((AudioTriggerEvent) -> Void)?
    @MainActor private var failureHandler: (() -> Void)?
    @MainActor private(set) var isMonitoring = false
    @MainActor var isSuppressed: Bool { eventGate.suppressed }
    @MainActor var suppressionReason: String? { eventGate.suppressionReason }

    static func checkMicrophoneAccess() -> AudioAccessStatus {
        switch AVCaptureDevice.authorizationStatus(for: .audio) {
        case .authorized:
            return AVCaptureDevice.default(for: .audio) == nil ? .noDevice : .authorized
        case .denied:
            return .denied
        case .restricted:
            return .restricted
        case .notDetermined:
            return .notDetermined
        @unknown default:
            return .denied
        }
    }

    @MainActor
    func setSuppressed(_ suppressed: Bool, reason: String? = nil) {
        eventGate.setSuppressed(suppressed, reason: reason)
    }

    @MainActor
    func start(onCue: @escaping (SoundCue) -> Void, onFailure: @escaping () -> Void) {
        stop()
        let token = generation
        isMonitoring = true
        legacyHandler = onCue
        failureHandler = onFailure
        let observer = SoundObserver { [weak self] frame in
            Task { @MainActor in
                guard let self, self.generation == token else { return }
                self.handleFrame(frame)
            }
        } fail: { [weak self] in
            Task { @MainActor in
                guard let self, self.generation == token else { return }
                self.stop()
                onFailure()
            }
        }
        stream.withLock { $0 = SoundStream(observer: observer) }
    }

    @MainActor
    func start(
        watching cues: Set<AudioCueKind>,
        sourcePath: AudioSourcePath = .localMicrophone,
        config: AudioEventGate.Config = .default,
        onEvent: @escaping (AudioTriggerEvent) -> Void,
        onFailure: @escaping () -> Void
    ) {
        stop()
        let token = generation
        isMonitoring = true
        watchedCues = cues
        self.sourcePath = sourcePath
        eventGate = AudioEventGate(config: config)
        eventHandler = onEvent
        failureHandler = onFailure
        let observer = SoundObserver { [weak self] frame in
            Task { @MainActor in
                guard let self, self.generation == token else { return }
                self.handleFrame(frame)
            }
        } fail: { [weak self] in
            Task { @MainActor in
                guard let self, self.generation == token else { return }
                self.stop()
                onFailure()
            }
        }
        stream.withLock { $0 = SoundStream(observer: observer) }
    }

    @MainActor
    func stop() {
        generation = UUID()
        isMonitoring = false
        gate = SoundGate()
        eventGate = AudioEventGate(config: eventGate.config)
        watchedCues = []
        legacyHandler = nil
        eventHandler = nil
        failureHandler = nil
        stream.withLock { $0 = nil }
    }

    @MainActor
    func feedClassification(_ frame: AudioClassificationFrame) {
        guard isMonitoring else { return }
        handleFrame(frame)
    }

    @MainActor
    func simulateFailure() {
        guard isMonitoring else { return }
        let fail = failureHandler
        stop()
        fail?()
    }

    @MainActor
    private func handleFrame(_ frame: AudioClassificationFrame) {
        if let legacyHandler {
            guard !eventGate.suppressed,
                  let cue = SoundCue(rawValue: frame.topIdentifier),
                  gate.accept(cue, confidence: frame.topConfidence, at: frame.timestamp) else { return }
            legacyHandler(cue)
            return
        }
        if let eventHandler,
           let event = eventGate.accept(frame, watching: watchedCues, sourcePath: sourcePath) {
            eventHandler(event)
        }
    }

    func append(rate: Double, samples: () -> [Float]) {
        guard let active = stream.withLock({ $0 }) else { return }
        IdleReport.fired("sound analysis buffers")
        let chunk = samples()
        queue.async { [weak active] in active?.analyze(chunk, rate: rate) }
    }

    static func classifySamples(
        _ samples: [Float],
        rate: Double,
        cues: Set<AudioCueKind>,
        sourcePath: AudioSourcePath = .recordedFile("memory"),
        config: AudioEventGate.Config = .default
    ) async throws -> [AudioTriggerEvent] {
        try Task.checkCancellation()
        guard rate > 0, !samples.isEmpty else { return [] }
        guard let format = AVAudioFormat(standardFormatWithSampleRate: rate, channels: 1) else {
            throw UserIssue("Unsupported audio sample rate (\(rate) Hz).")
        }

        return try await withCheckedThrowingContinuation { continuation in
            let queue = DispatchQueue(label: "Airglide.sound.offline", qos: .userInitiated)
            queue.async {
                if Task.isCancelled {
                    continuation.resume(throwing: CancellationError())
                    return
                }
                var localGate = AudioEventGate(config: config)
                var events: [AudioTriggerEvent] = []
                var failed = false
                let observer = SoundObserver { frame in
                    if let event = localGate.accept(frame, watching: cues, sourcePath: sourcePath) {
                        events.append(event)
                    }
                } fail: {
                    failed = true
                }
                do {
                    let request = try SNClassifySoundRequest(classifierIdentifier: .version1)
                    request.windowDuration = CMTime(seconds: 0.75, preferredTimescale: 16000)
                    request.overlapFactor = 1 - 0.1 / request.windowDuration.seconds
                    let analyzer = SNAudioStreamAnalyzer(format: format)
                    try analyzer.add(request, withObserver: observer)

                    let chunkSize = max(1024, Int(rate * 0.1))
                    var offset = 0
                    while offset < samples.count {
                        if Task.isCancelled {
                            continuation.resume(throwing: CancellationError())
                            return
                        }
                        let end = min(samples.count, offset + chunkSize)
                        let count = end - offset
                        guard let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(count)),
                              let channel = buffer.floatChannelData?[0] else {
                            throw UserIssue("Could not allocate audio analysis buffer.")
                        }
                        buffer.frameLength = buffer.frameCapacity
                        samples.withUnsafeBufferPointer { ptr in
                            guard let base = ptr.baseAddress else { return }
                            channel.update(from: base + offset, count: count)
                        }
                        analyzer.analyze(buffer, atAudioFramePosition: AVAudioFramePosition(offset))
                        offset = end
                    }
                    analyzer.completeAnalysis()
                    if failed {
                        continuation.resume(throwing: UserIssue("Sound classification failed on the supplied audio."))
                    } else {
                        continuation.resume(returning: events)
                    }
                } catch {
                    continuation.resume(throwing: error)
                }
            }
        }
    }

    static func classifyFile(
        at url: URL,
        cues: Set<AudioCueKind>,
        config: AudioEventGate.Config = .default
    ) async throws -> [AudioTriggerEvent] {
        try Task.checkCancellation()
        guard FileManager.default.fileExists(atPath: url.path) else {
            throw UserIssue("Audio file not found: \(url.lastPathComponent)")
        }
        let audio = try AVAudioFile(forReading: url)
        let format = audio.processingFormat
        guard format.sampleRate > 0, audio.length > 0 else { return [] }
        let capacity = AVAudioFrameCount(audio.length)
        guard let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: capacity) else {
            throw UserIssue("Could not read audio file: \(url.lastPathComponent)")
        }
        try audio.read(into: buffer, frameCount: capacity)
        guard let channel = buffer.floatChannelData?[0], buffer.frameLength > 0 else { return [] }
        let samples = Array(UnsafeBufferPointer(start: channel, count: Int(buffer.frameLength)))
        return try await classifySamples(
            samples,
            rate: format.sampleRate,
            cues: cues,
            sourcePath: .recordedFile(url.lastPathComponent),
            config: config
        )
    }
}
