import XCTest
@testable import Airglide

/// The idle report: the counts each source of repeated work keeps, and the lines written for one window.
final class IdleReportTests: XCTestCase {
    private typealias Row = IdleCounts.Row

    func testCountsSayHowOftenEachSourceFiredSinceTheLastReportAndHowManyRun() {
        let counts = IdleCounts()
        counts.run("mark", true)
        counts.fire("mark", 3)
        counts.fire("microphone buffers")
        XCTAssertEqual(counts.take(), [Row(source: "mark", running: 1, fired: 3),
                                       Row(source: "microphone buffers", running: 0, fired: 1)])
        // The next report starts from zero, and a source that went quiet stays listed.
        counts.run("mark", false)
        XCTAssertEqual(counts.take(), [Row(source: "mark", running: 0, fired: 0),
                                       Row(source: "microphone buffers", running: 0, fired: 0)])
    }

    func testASourceThatStartsShowsBeforeItFiresAndNeverRunsBelowZero() {
        let counts = IdleCounts()
        counts.run("coaching anchor loop", true)
        XCTAssertEqual(counts.take(), [Row(source: "coaching anchor loop", running: 1, fired: 0)])
        counts.run("coaching anchor loop", false)
        counts.run("coaching anchor loop", false)
        XCTAssertEqual(counts.take(), [Row(source: "coaching anchor loop", running: 0, fired: 0)])
    }

    func testCountsFromManyThreadsAddUp() {
        let counts = IdleCounts()
        DispatchQueue.concurrentPerform(iterations: 1000) { _ in counts.fire("microphone buffers") }
        XCTAssertEqual(counts.take(), [Row(source: "microphone buffers", running: 0, fired: 1000)])
    }

    func testLinesGiveProcessorTimeAndShareWakeUpsFootprintAndEachSource() {
        let start = ProcessUsage(uptime: 100, user: 1, system: 0.5, wakeUps: 1000, idleWakeUps: 400, footprint: 0)
        let end = ProcessUsage(uptime: 110, user: 1.7, system: 0.64, wakeUps: 1231, idleWakeUps: 520,
                               footprint: 111_149_056)
        let lines = IdleReport.lines(from: start, to: end, sources: [Row(source: "mark", running: 1, fired: 1201),
                                                                      Row(source: "screen changes", running: 0, fired: 0)])
        XCTAssertEqual(lines, [
            "idle report: 10.0 s: processor 0.840 s, 8.4% of one core (user 0.700 s, system 0.140 s), "
                + "231 wake-ups (120 from idle), footprint 106.0 MB",
            "idle report:   mark: 1 running, fired 1201 times, 120.1 a second",
            "idle report:   screen changes: 0 running, fired 0 times, 0.0 a second"
        ])
    }

    func testLinesSaySoWhenNothingWasCounted() {
        let usage = ProcessUsage(uptime: 5, user: 0.2, system: 0.1, wakeUps: 10, idleWakeUps: 4, footprint: 52_428_800)
        var later = usage
        later.uptime = 15
        XCTAssertEqual(IdleReport.lines(from: usage, to: later, sources: []), [
            "idle report: 10.0 s: processor 0.000 s, 0.0% of one core (user 0.000 s, system 0.000 s), "
                + "0 wake-ups (0 from idle), footprint 50.0 MB",
            "idle report:   no repeated work counted"
        ])
    }

    func testTheProcessReadsItsOwnUse() {
        let first = ProcessUsage.now()
        var sum = 0.0
        for index in 0..<200_000 { sum += sqrt(Double(index)) }
        XCTAssertGreaterThan(sum, 0)
        let second = ProcessUsage.now()
        XCTAssertGreaterThan(second.footprint, 0)
        XCTAssertGreaterThanOrEqual(second.user + second.system, first.user + first.system)
        XCTAssertGreaterThan(second.uptime, first.uptime)
    }

    func testWithoutTheOptionNothingIsCounted() {
        XCTAssertFalse(IdleReport.enabled)
        let before = IdleReport.counts.take()
        IdleReport.fired("a source the tests made up")
        IdleReport.running("a source the tests made up", true)
        XCTAssertFalse(IdleReport.counts.take().contains { $0.source == "a source the tests made up" })
        XCTAssertTrue(before.allSatisfy { $0.fired == 0 })
    }
}
