import XCTest
@testable import Airglide

/// Work that runs while nothing happens: how often the mark draws, and the loop that keeps coaching on its controls.
final class IdleWorkTests: XCTestCase {
    func testTheMarkDrawsCalmlyWhileItWaitsAndAtEveryFrameWhileItWorks() {
        XCTAssertEqual(MarkPace.of(state: .idle, listening: false), .calm)
        XCTAssertEqual(MarkPace.of(state: .review, listening: false), .calm)
        XCTAssertEqual(MarkPace.of(state: .error, listening: false), .still)
        for state in [MarkState.listening, .working, .retrying, .speaking] {
            XCTAssertEqual(MarkPace.of(state: state, listening: false), .everyFrame, "\(state)")
        }
    }

    func testTheMarkDrawsCalmlyWhileListeningToAQuietRoomAndAtEveryFrameToAVoice() {
        for state in [MarkState.idle, .listening, .review, .error] {
            XCTAssertEqual(MarkPace.of(state: state, listening: true, level: 0.02), .calm, "\(state)")
            XCTAssertEqual(MarkPace.of(state: state, listening: true, level: 0.3), .everyFrame, "\(state)")
        }
        for state in [MarkState.working, .retrying, .speaking] {
            XCTAssertEqual(MarkPace.of(state: state, listening: true, level: 0), .everyFrame, "\(state)")
        }
    }

    func testAHeardChangeShowsAtOnceBetweenCalmFrames() {
        let start = Date(timeIntervalSinceReferenceDate: 1000)
        let heard = start.addingTimeInterval(0.010)
        XCTAssertEqual(MarkPace.frameDate(start, heardAt: heard, listening: true), heard)
        XCTAssertEqual(MarkPace.frameDate(start, heardAt: heard, listening: false), start)
        let next = start.addingTimeInterval(MarkPace.calmInterval)
        XCTAssertEqual(MarkPace.frameDate(next, heardAt: heard, listening: true), next)

        // Redrawn for the change, the mark bends from the moment the voice was heard; without that moment it would
        // repeat the last frame's time and wait for the next calm frame.
        var answered = MarkClock()
        var waiting = MarkClock()
        answered.advance(to: start, state: .listening, rawLevel: 0.02, reduceMotion: false)
        waiting.advance(to: start, state: .listening, rawLevel: 0.02, reduceMotion: false)
        answered.advance(to: MarkPace.frameDate(start, heardAt: heard, listening: true), state: .listening,
                         rawLevel: 0.4, reduceMotion: false)
        waiting.advance(to: start, state: .listening, rawLevel: 0.4, reduceMotion: false)
        XCTAssertGreaterThan(answered.smoothedLevel, 0.05)
        XCTAssertEqual(waiting.smoothedLevel, 0.02, accuracy: 1e-12)
    }

    @MainActor
    func testTheMeterRemembersWhenItsLevelChanged() {
        let meter = VoiceMeter()
        XCTAssertEqual(meter.changedAt, .distantPast)
        let before = Date()
        meter.level = 0.3
        XCTAssertGreaterThanOrEqual(meter.changedAt, before)
    }

    func testTheWaitingMarkBreathesAsFastAtTheCalmPaceAsAtEveryFrame() {
        let start = Date(timeIntervalSinceReferenceDate: 1000)
        var everyFrame = MarkClock(initialPhase: 0.3)
        var calm = MarkClock(initialPhase: 0.3)
        everyFrame.advance(to: start, state: .idle, rawLevel: 0, reduceMotion: false)
        calm.advance(to: start, state: .idle, rawLevel: 0, reduceMotion: false)
        // Three seconds at 120 frames a second.
        for frame in 1...360 {
            everyFrame.advance(to: start.addingTimeInterval(Double(frame) / 120), state: .idle, rawLevel: 0,
                               reduceMotion: false)
        }
        // The same three seconds in calm frames, with every fifth one skipped as a busy display may.
        var step = 0
        var shown = 0
        while step < 120 {
            step = min(120, step + (shown % 5 == 4 ? 2 : 1))
            shown += 1
            calm.advance(to: start.addingTimeInterval(Double(step) * MarkPace.calmInterval), state: .idle, rawLevel: 0,
                         reduceMotion: false)
        }
        XCTAssertEqual(everyFrame.phase, 0.3 + 3 * MarkState.idle.angularVelocity, accuracy: 1e-9)
        XCTAssertEqual(calm.phase, everyFrame.phase, accuracy: 1e-9)
        XCTAssertEqual(calm.smoothedActivity, everyFrame.smoothedActivity, accuracy: 1e-9)
        XCTAssertLessThanOrEqual(2 * MarkPace.calmInterval, MarkClock.maxStep)
    }

    func testAStillMarkSettlesBeforeItStopsDrawing() {
        // Sound bends the mark until the level has decayed, which takes well under the settle time.
        var clock = MarkClock()
        let start = Date(timeIntervalSinceReferenceDate: 1000)
        clock.advance(to: start, state: .error, rawLevel: 0.8, reduceMotion: false)
        let settle = Double(MarkPace.settleTime.components.seconds)
        var elapsed = 0.0
        while elapsed < settle {
            elapsed += MarkPace.calmInterval
            clock.advance(to: start.addingTimeInterval(elapsed), state: .error, rawLevel: 0, reduceMotion: false)
        }
        XCTAssertLessThan(clock.smoothedLevel, 0.001)
    }

    @MainActor
    func testCoachingIsFollowedOnlyWhileSomeIsOnScreen() async {
        let store = AnnotationStore()
        var waits: [Duration] = []
        var checks = 0
        await store.follow(sleep: { waits.append($0) }, check: { checks += 1 })
        XCTAssertEqual(waits, [])
        XCTAssertEqual(checks, 0)

        let coaching = store.showCoaching(text: "Click Save.")
        await store.follow(sleep: { waits.append($0) }, check: {
            checks += 1
            if checks == 3 { store.dismiss(id: coaching.id) }
        })
        XCTAssertEqual(waits, Array(repeating: AnnotationStore.followInterval, count: 3))
        XCTAssertEqual(checks, 3)
    }
}
