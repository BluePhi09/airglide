import AppKit
import XCTest
@testable import Airglide

/// An app asked to come to the front is seen there as soon as the system says an app became active or the launch
/// reports back, not at the next regular check, and the reply still waits for the check that it is in front.
final class FrontWakeTests: XCTestCase {
    @MainActor
    private final class Desk {
        var front = ""
    }

    @MainActor
    private func waitUntil(_ condition: () -> Bool) async {
        let deadline = ContinuousClock.now + .seconds(3)
        while !condition() && ContinuousClock.now < deadline {
            try? await Task.sleep(for: .milliseconds(5))
        }
    }

    /// A session whose regular check of the front app comes only every 30 seconds, so a request that ends sooner was
    /// woken by something else.
    @MainActor
    private func log(_ desk: Desk, launch: @escaping @MainActor (AppTarget) async throws -> Void) throws -> PlannedStepLog {
        let log = try PlannedStepLog()
        log.passes = { step in
            if case .open = step { return true }
            return false
        }
        log.session.frontCheckInterval = .seconds(30)
        log.session.appInFront = { target in desk.front == target.name }
        log.session.appLaunch = launch
        return log
    }

    private func activate() {
        NSWorkspace.shared.notificationCenter.post(name: NSWorkspace.didActivateApplicationNotification,
                                                   object: NSWorkspace.shared)
    }

    @MainActor
    func testAnAppThatBecomesActiveIsSeenInFrontAtOnce() async throws {
        let desk = Desk()
        // Launch Services never reports back, so only the app coming forward can end the wait.
        let log = try log(desk) { _ in try await Task.sleep(for: .seconds(60)) }
        defer { log.close() }
        let session = log.session
        session.submit("Switch to Safari", spoken: true)
        let worker = session.current
        await waitUntil { worker.progress == "Opening Safari" }
        XCTAssertTrue(session.running)
        // Another app becoming active wakes the check, which finds Safari still behind.
        activate()
        try await Task.sleep(for: .milliseconds(50))
        XCTAssertTrue(session.running, "Safari is not in front yet")
        desk.front = "Safari"
        let activated = ContinuousClock.now
        activate()
        await waitUntil { !session.running }
        XCTAssertLessThan(ContinuousClock.now - activated, .seconds(2), "The check ran when the app became active")
        XCTAssertEqual(session.reply?.text, "Safari is in front")
        XCTAssertNil(worker.error)
    }

    @MainActor
    func testALaunchThatReportsBackEndsTheWaitAtOnce() async throws {
        let desk = Desk()
        let log = try log(desk) { _ in try await Task.sleep(for: .milliseconds(100)) }
        defer { log.close() }
        let started = ContinuousClock.now
        _ = await log.run("Open Safari")
        XCTAssertLessThan(ContinuousClock.now - started, .seconds(2), "The launch reporting back woke the wait")
        XCTAssertEqual(log.session.reply?.text, "Safari is in front")
    }

    @MainActor
    func testWithNothingToWakeItTheRegularCheckStillFindsTheApp() async throws {
        let desk = Desk()
        let log = try log(desk) { _ in try await Task.sleep(for: .seconds(60)) }
        defer { log.close() }
        log.session.frontCheckInterval = .milliseconds(50)
        let session = log.session
        session.submit("Switch to Safari", spoken: true)
        let worker = session.current
        await waitUntil { worker.progress == "Opening Safari" }
        desk.front = "Safari"
        await waitUntil { !session.running }
        XCTAssertEqual(session.reply?.text, "Safari is in front")
    }

    @MainActor
    func testAnAppAlreadyInFrontIsNotOpened() async throws {
        let desk = Desk()
        desk.front = "Safari"
        var launches = 0
        let log = try log(desk) { _ in launches += 1 }
        defer { log.close() }
        _ = await log.run("Switch to Safari")
        XCTAssertEqual(log.session.reply?.text, "Safari is already in front")
        XCTAssertEqual(launches, 0)
    }

    @MainActor
    func testAWaitEndsWhenAnAppBecomesActiveOrWhenWoken() async {
        Task { @MainActor in self.activate() }
        let activated = await FrontWake.wait(upTo: .seconds(30))
        XCTAssertTrue(activated)
        let started = ContinuousClock.now
        Task { @MainActor in FrontWake.wake() }
        let woken = await FrontWake.wait(upTo: .seconds(30))
        XCTAssertFalse(woken)
        XCTAssertLessThan(ContinuousClock.now - started, .seconds(2))
        // With nothing to end it sooner, the wait ends at its interval.
        let quiet = ContinuousClock.now
        _ = await FrontWake.wait(upTo: .milliseconds(40))
        XCTAssertLessThan(ContinuousClock.now - quiet, .seconds(2))
    }
}
