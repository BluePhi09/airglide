import AppKit
import XCTest
@testable import Airglide

/// Stands in for Accessibility: each read returns the next prepared read, after a wait the test sets, and stops early
/// when a newer change asks it to.
private final class FakeReader: IndexReader, @unchecked Sendable {
    private let lock = NSLock()
    private var prepared: [IndexRead] = []
    private var asked: [IndexReadRequest] = []
    private var stoppedCount = 0
    private var waitTime: Duration = .zero
    private var foundNow: IndexFound?

    var requests: [IndexReadRequest] { lock.withLock { asked } }
    var stopped: Int { lock.withLock { stoppedCount } }
    var hold: Duration {
        get { lock.withLock { waitTime } }
        set { lock.withLock { waitTime = newValue } }
    }
    var found: IndexFound? {
        get { lock.withLock { foundNow } }
        set { lock.withLock { foundNow = newValue } }
    }

    func prepare(_ read: IndexRead) {
        lock.withLock { prepared.append(read) }
    }

    func read(_ request: IndexReadRequest, stop: @escaping @Sendable () -> Bool) async -> IndexRead? {
        let wait = lock.withLock { () -> Duration in
            asked.append(request)
            return waitTime
        }
        let end = ContinuousClock.now + wait
        while ContinuousClock.now < end && !stop() {
            try? await Task.sleep(for: .milliseconds(5))
        }
        if stop() {
            lock.withLock { stoppedCount += 1 }
            return nil
        }
        return lock.withLock { prepared.isEmpty ? IndexRead(complete: true, listsLikeAScan: true) : prepared.removeFirst() }
    }

    func find(_ entry: IndexEntry, pid: pid_t) async -> IndexFound? {
        found
    }
}

/// Records what the index asks of the Accessibility watch.
private final class FakeWatch: IndexWatching {
    var onChange: (@Sendable (IndexTrigger) -> Void)?
    var onStale: (@Sendable () -> Void)?
    var watched: [pid_t] = []
    var closely: [Bool] = []
    var stops = 0

    func watch(_ pid: pid_t) { watched.append(pid) }
    func watchClosely(_ closely: Bool) { self.closely.append(closely) }
    func stop() { stops += 1 }
}

/// What the index asks of the session, set by each test on the main actor.
private final class Surroundings {
    var on = true
    var attentive = true
    var busy = false
    var pid: pid_t = 4242
    var bundle: String? = "com.example.editor"
}

/// A clock a test can move forward.
private final class MovableClock: @unchecked Sendable {
    private let lock = NSLock()
    private var offset: Duration = .zero

    var now: ContinuousClock.Instant { ContinuousClock.now + lock.withLock { offset } }

    func advance(_ by: Duration) {
        lock.withLock { offset += by }
    }
}

@MainActor
final class LiveIndexTests: XCTestCase {
    private let display = CGRect(x: 0, y: 0, width: 1440, height: 900)
    private let window = CGRect(x: 100, y: 80, width: 900, height: 600)
    private let pace = LiveIndex.Pace(debounce: .milliseconds(40), maxAge: .seconds(6), preparedAge: .seconds(1),
                                      closeWatch: .seconds(5))

    private func make(_ reader: FakeReader, watch: FakeWatch = FakeWatch(), clock: MovableClock = MovableClock(),
                      around: Surroundings = Surroundings()) -> LiveIndex {
        let index = LiveIndex(reader: reader, watch: watch, pace: pace, clock: { clock.now })
        index.isOn = { around.on }
        index.attentive = { around.attentive }
        index.busy = { around.busy }
        index.frontApp = { (pid: around.pid, bundle: around.bundle) }
        let display = self.display
        index.display = { display }
        index.report = nil
        return index
    }

    private func waitFor(_ seconds: Double = 2, until done: () -> Bool) async throws {
        let deadline = ContinuousClock.now + .seconds(seconds)
        while !done() && ContinuousClock.now < deadline {
            try await Task.sleep(for: .milliseconds(5))
        }
    }

    private func node(_ id: Int, _ name: String, role: String = "AXButton", x: CGFloat = 0, container: String? = nil,
                      order: Int? = nil, digit: Bool = false, ancestors: [String] = []) -> ControlNode {
        ControlNode(id: id, pid: 4242, windowFrame: window, displayBounds: display, name: name, role: role,
                    frame: CGRect(x: 120 + x, y: 100 + CGFloat(id) * 30, width: 80, height: 24),
                    ancestorRoles: ancestors, containerID: container, containerRole: container == nil ? nil : "AXList",
                    orderIndex: order, isCalculatorDigit: digit)
    }

    private func snapshot(_ nodes: [ControlNode], nested: Set<Int> = [], complete: Bool = true,
                          listsLikeAScan: Bool = true, ended: ContinuousClock.Instant = .now) -> IndexSnapshot {
        let entries = nodes.map { node in
            IndexEntry(node: node, surface: nested.contains(node.id) ? .nestedCopy(regionID: "video") : .liveOuter,
                       control: nil)
        }
        return IndexSnapshot(generation: 1, trigger: .speech, pid: 4242, display: display, began: ended, ended: ended,
                             read: IndexRead(entries: entries, windowFrame: window, complete: complete,
                                             listsLikeAScan: listsLikeAScan))
    }

    // MARK: Finding a control in the index

    func testNamedClickFindsTheOneLiveControlWithThatLabel() throws {
        let index = snapshot([node(1, "Back"), node(2, "Reload"), node(3, "Save"), node(4, "Reload")], nested: [4])
        XCTAssertEqual(index.control(labelled: "reload")?.node.id, 2, "Case is ignored and a copy in a video is not counted.")
        XCTAssertEqual(index.control(labelled: "Save")?.node.id, 3)
        XCTAssertNil(index.control(labelled: "Sav"), "A label must match whole, as a scan matches it.")
        XCTAssertNil(index.control(labelled: "Forward"))
    }

    func testTwoControlsWithTheSameLabelAreLeftToAScan() {
        let index = snapshot([node(1, "Delete"), node(2, "Cancel"), node(3, "Delete")])
        XCTAssertNil(index.control(labelled: "Delete"))
    }

    func testAReadThatMissedPartOfTheWindowCannotTellThatALabelIsUnique() {
        let index = snapshot([node(1, "Save")], complete: false)
        XCTAssertNil(index.control(labelled: "Save"))
    }

    func testCalculatorDigitsMatchBySpokenNumber() {
        let index = snapshot([node(1, "7", digit: true), node(2, "8", digit: true), node(3, "Seven")])
        XCTAssertEqual(index.control(labelled: "7")?.node.id, 1)
        XCTAssertNil(index.control(labelled: "seven"), "The word matches the digit and the button named Seven.")
    }

    func testOrdinalPicksFromTheOneVisibleList() {
        let list = [node(1, "Back"), node(2, "Ada", role: "AXRow", container: "results", order: 0),
                    node(3, "Grace", role: "AXRow", container: "results", order: 1),
                    node(4, "Linus", role: "AXRow", container: "results", order: 2)]
        let index = snapshot(list)
        XCTAssertEqual(index.control(labelled: "first one")?.node.name, "Ada")
        XCTAssertEqual(index.control(labelled: "second")?.node.name, "Grace")
        XCTAssertEqual(index.control(labelled: "last")?.node.name, "Linus")
        XCTAssertNil(index.control(labelled: "fifth"))
        let two = snapshot(list + [node(5, "Inbox", role: "AXRow", container: "folders", order: 0)])
        XCTAssertNil(two.control(labelled: "first one"), "With two lists the first one is not clear.")
    }

    func testTabsAreTabRolesAndRadioButtonsInATabGroup() {
        let index = snapshot([node(1, "General", role: "AXRadioButton", ancestors: ["AXWindow", "AXTabGroup"]),
                              node(2, "Dark", role: "AXRadioButton", ancestors: ["AXWindow", "AXGroup"]),
                              node(3, "Docs", role: "AXTab")])
        XCTAssertEqual(index.tabs.map(\.node.id), [1, 3])
    }

    // MARK: The list a model request sends

    func testModelListFromTheIndexIsTheListAScanGivesInTheSameOrder() {
        // The walk found 60 controls; a scan stops at 48 and then leaves out the copies inside a video.
        let walk = (1...60).map { node($0, "Control \($0)") }
        let nested: Set<Int> = [5, 47, 50]
        let index = snapshot(walk, nested: nested)
        let scan = walk.prefix(48).filter { !nested.contains($0.id) }.map(\.id)
        XCTAssertEqual(index.modelEntries?.map(\.node.id), scan)
        XCTAssertEqual(index.modelEntries?.count, 46)
    }

    func testModelListIsLeftToAScanWhenTheReadCannotPromiseTheSameList() {
        let index = snapshot((1...10).map { node($0, "Control \($0)") }, listsLikeAScan: false)
        XCTAssertNil(index.modelEntries)
        XCTAssertNil(index.modelControls)
    }

    // MARK: Never acting on an old index

    private func found(_ entry: IndexEntry, front: pid_t = 4242) -> IndexFound {
        IndexFound(frontPID: front, sameWindow: true, windowFrame: window, exists: true, inWindow: true,
                   role: entry.node.role, name: entry.node.name, enabled: true, frame: entry.node.frame)
    }

    func testAControlStillWhereTheIndexSaysIsCurrent() throws {
        let index = snapshot([node(1, "Save")])
        let entry = try XCTUnwrap(index.read.entries.first)
        var seen = found(entry)
        XCTAssertEqual(IndexCheck.verdict(entry, in: index, found: seen, now: index.ended, maxAge: .seconds(6)), .current)
        seen.frame = entry.node.frame.offsetBy(dx: 1.5, dy: -2)
        XCTAssertEqual(IndexCheck.verdict(entry, in: index, found: seen, now: index.ended, maxAge: .seconds(6)), .current,
                       "Two points is within the tolerance.")
    }

    func testWindowChangedBetweenTheIndexAndTheAction() throws {
        let index = snapshot([node(1, "Save")])
        let entry = try XCTUnwrap(index.read.entries.first)
        var other = found(entry)
        other.sameWindow = false
        XCTAssertEqual(IndexCheck.verdict(entry, in: index, found: other, now: index.ended, maxAge: .seconds(6)),
                       .windowChanged)
        var moved = found(entry)
        moved.windowFrame = window.offsetBy(dx: 40, dy: 0)
        XCTAssertEqual(IndexCheck.verdict(entry, in: index, found: moved, now: index.ended, maxAge: .seconds(6)),
                       .windowChanged)
    }

    func testControlMoved() throws {
        let index = snapshot([node(1, "Save")])
        let entry = try XCTUnwrap(index.read.entries.first)
        var seen = found(entry)
        seen.frame = entry.node.frame.offsetBy(dx: 0, dy: 30)
        XCTAssertEqual(IndexCheck.verdict(entry, in: index, found: seen, now: index.ended, maxAge: .seconds(6)), .moved)
        seen.frame = nil
        XCTAssertEqual(IndexCheck.verdict(entry, in: index, found: seen, now: index.ended, maxAge: .seconds(6)), .moved)
    }

    func testControlGone() throws {
        let index = snapshot([node(1, "Save")])
        let entry = try XCTUnwrap(index.read.entries.first)
        var seen = found(entry)
        seen.exists = false
        XCTAssertEqual(IndexCheck.verdict(entry, in: index, found: seen, now: index.ended, maxAge: .seconds(6)), .gone)
        var elsewhere = found(entry)
        elsewhere.inWindow = false
        XCTAssertEqual(IndexCheck.verdict(entry, in: index, found: elsewhere, now: index.ended, maxAge: .seconds(6)),
                       .gone)
    }

    func testAppSwitched() throws {
        let index = snapshot([node(1, "Save")])
        let entry = try XCTUnwrap(index.read.entries.first)
        XCTAssertEqual(IndexCheck.verdict(entry, in: index, found: found(entry, front: 999), now: index.ended,
                                          maxAge: .seconds(6)), .appSwitched)
    }

    func testDisabledRenamedAndExpiredControlsAreNotActedOn() throws {
        let index = snapshot([node(1, "Save")])
        let entry = try XCTUnwrap(index.read.entries.first)
        var off = found(entry)
        off.enabled = false
        XCTAssertEqual(IndexCheck.verdict(entry, in: index, found: off, now: index.ended, maxAge: .seconds(6)), .disabled)
        var renamed = found(entry)
        renamed.name = "Save As…"
        XCTAssertEqual(IndexCheck.verdict(entry, in: index, found: renamed, now: index.ended, maxAge: .seconds(6)),
                       .changed)
        XCTAssertEqual(IndexCheck.verdict(entry, in: index, found: found(entry), now: index.ended + .seconds(7),
                                          maxAge: .seconds(6)), .expired)
    }

    func testRecheckSaysGoneWhenTheControlCannotBeRead() async throws {
        let reader = FakeReader()
        let index = make(reader)
        index.start()
        let shot = snapshot([node(1, "Save")])
        let entry = try XCTUnwrap(shot.read.entries.first)
        reader.found = nil
        let unread = await index.recheck(entry, in: shot)
        XCTAssertEqual(unread, .gone)
        reader.found = found(entry)
        let current = await index.recheck(entry, in: shot)
        XCTAssertEqual(current, .current)
    }

    // MARK: When the index reads

    /// Starts the index with spoken words under way and waits for their read.
    private func spoken(_ index: LiveIndex) async throws {
        index.start()
        index.speechStarted()
        try await waitFor { index.current != nil }
    }

    func testListeningWithNothingSaidReadsNothing() async throws {
        let reader = FakeReader()
        let watch = FakeWatch()
        let index = make(reader, watch: watch)
        index.start()
        XCTAssertEqual(watch.watched, [4242], "Listening watches the front app.")
        index.changed(.focus)
        index.changed(.window)
        try await Task.sleep(for: .milliseconds(200))
        XCTAssertEqual(reader.requests.count, 0, "Changes while nothing is said only mark the index old.")
        XCTAssertEqual(index.refreshes, 0)
        XCTAssertNil(index.current)
    }

    func testNothingChangingAfterTheWordsReadsNothingMore() async throws {
        let reader = FakeReader()
        let index = make(reader)
        try await spoken(index)
        try await Task.sleep(for: .milliseconds(300))
        XCTAssertEqual(reader.requests.count, 1)
        XCTAssertEqual(index.refreshes, 1)
        XCTAssertEqual(index.current?.trigger, .speech)
    }

    func testChangesInsideThePauseMakeOneRead() async throws {
        let reader = FakeReader()
        let index = make(reader)
        try await spoken(index)
        XCTAssertEqual(reader.requests.count, 1)
        for _ in 0..<5 {
            index.changed(.focus)
            try await Task.sleep(for: .milliseconds(5))
        }
        try await waitFor { reader.requests.count >= 2 }
        try await Task.sleep(for: .milliseconds(200))
        XCTAssertEqual(reader.requests.count, 2, "Five changes 5 ms apart make one read after the pause.")
        XCTAssertEqual(index.current?.trigger, .focus)
    }

    func testANewerChangeStopsTheReadInFlight() async throws {
        let reader = FakeReader()
        reader.hold = .milliseconds(400)
        let index = make(reader)
        index.start()
        index.speechStarted()
        try await waitFor { reader.requests.count == 1 }
        index.changed(.window)
        try await waitFor { reader.stopped == 1 }
        XCTAssertEqual(reader.stopped, 1)
        reader.hold = .zero
        try await waitFor { index.current != nil }
        XCTAssertEqual(reader.requests.count, 2)
        XCTAssertEqual(index.current?.trigger, .window, "The stopped read left nothing behind.")
    }

    func testChangesAfterTheRequestLookedOnlyMakeTheIndexOld() async throws {
        let reader = FakeReader()
        let index = make(reader)
        try await spoken(index)
        index.lookedFor()
        index.changed(.focus)
        try await Task.sleep(for: .milliseconds(150))
        XCTAssertEqual(reader.requests.count, 1)
        XCTAssertNil(index.fresh(for: 4242, display: display))
    }

    func testChangesWhileARequestRunsOnlyMakeTheIndexOld() async throws {
        let reader = FakeReader()
        let around = Surroundings()
        let index = make(reader, around: around)
        try await spoken(index)
        XCTAssertNotNil(index.fresh(for: 4242, display: display))
        around.busy = true
        index.changed(.focus)
        try await Task.sleep(for: .milliseconds(150))
        XCTAssertEqual(reader.requests.count, 1)
        XCTAssertNil(index.fresh(for: 4242, display: display))
    }

    func testOnlyAFreshReadOfTheSameAppAndDisplayIsUsed() async throws {
        let reader = FakeReader()
        let clock = MovableClock()
        let index = make(reader, clock: clock)
        try await spoken(index)
        XCTAssertNotNil(index.fresh(for: 4242, display: display))
        XCTAssertNil(index.fresh(for: 999, display: display))
        XCTAssertNil(index.fresh(for: 4242, display: CGRect(x: 1440, y: 0, width: 1440, height: 900)))
        clock.advance(.seconds(7))
        XCTAssertNil(index.fresh(for: 4242, display: display), "A read older than six seconds is never used.")
    }

    func testReadsCarryTheirBoundsAndReadTheMenuBarOnlyForANewApp() async throws {
        let reader = FakeReader()
        let around = Surroundings()
        around.bundle = "com.apple.calculator"
        let index = make(reader, around: around)
        try await spoken(index)
        index.changed(.title)
        try await waitFor { reader.requests.count == 2 }
        let requests = reader.requests
        XCTAssertEqual(requests.map(\.pid), [4242, 4242])
        XCTAssertEqual(requests.map(\.time), [pace.time, pace.time])
        XCTAssertEqual(requests.map(\.menus), [true, false])
        XCTAssertEqual(requests.map(\.calculator), [true, true])
        XCTAssertEqual(requests.first?.display, display)
    }

    func testSpokenWordsStartAReadWatchedCloselyAndOnlyThatReadServesAClick() async throws {
        let reader = FakeReader()
        let watch = FakeWatch()
        let index = make(reader, watch: watch)
        index.start()
        let typed = await index.ready(for: 4242, display: display)
        XCTAssertNil(typed, "With no words said there is no read for a click: a typed click scans.")
        index.speechStarted()
        XCTAssertEqual(watch.closely, [true])
        try await waitFor { index.current?.trigger == .speech }
        XCTAssertEqual(reader.requests.count, 1)
        let spoken = await index.ready(for: 4242, display: display)
        XCTAssertEqual(spoken?.trigger, .speech)
        index.lookedFor()
        XCTAssertEqual(watch.closely, [true, false])
        let after = await index.ready(for: 4242, display: display)
        XCTAssertNil(after, "Once the request has looked, the read no longer serves a click.")
        XCTAssertNotNil(index.fresh(for: 4242, display: display), "It may still list controls for a model request.")
    }

    func testAChangeInsideTheWindowWhileSpeakingOnlyMakesTheReadOld() async throws {
        let reader = FakeReader()
        let watch = FakeWatch()
        let index = make(reader, watch: watch)
        try await spoken(index)
        XCTAssertNotNil(index.fresh(for: 4242, display: display))
        watch.onStale?()
        try await waitFor { index.fresh(for: 4242, display: display) == nil }
        XCTAssertNil(index.fresh(for: 4242, display: display))
        let ready = await index.ready(for: 4242, display: display)
        XCTAssertNil(ready, "The click scans the window instead.")
        try await Task.sleep(for: .milliseconds(150))
        XCTAssertEqual(reader.requests.count, 1, "Nothing is read for a change inside the window.")
    }

    func testRequestWaitsForTheReadUnderWayInsteadOfScanning() async throws {
        let reader = FakeReader()
        reader.hold = .milliseconds(150)
        let index = make(reader)
        index.start()
        index.speechStarted()
        try await waitFor { reader.requests.count == 1 }
        let ready = await index.ready(for: 4242, display: display)
        XCTAssertEqual(ready?.trigger, .speech)
        XCTAssertEqual(reader.requests.count, 1)
    }

    func testNothingIsWatchedWhileAirglideIsNotListeningAndItsFieldIsClosed() async throws {
        let reader = FakeReader()
        let watch = FakeWatch()
        let around = Surroundings()
        around.attentive = false
        let index = make(reader, watch: watch, around: around)
        index.start()
        index.changed(.focus)
        try await Task.sleep(for: .milliseconds(150))
        XCTAssertEqual(watch.watched, [])
        XCTAssertEqual(reader.requests.count, 0)
        let none = await index.ready(for: 4242, display: display)
        XCTAssertNil(none, "With nothing read or under way, the request scans as before.")
        around.attentive = true
        index.attentionChanged()
        XCTAssertEqual(watch.watched, [4242])
        XCTAssertEqual(reader.requests.count, 0, "Starting to listen reads nothing; the first words do.")
        around.attentive = false
        index.attentionChanged()
        XCTAssertEqual(watch.stops, 1)
    }

    func testSwitchedOffTheIndexDoesNothing() async throws {
        let reader = FakeReader()
        let watch = FakeWatch()
        let around = Surroundings()
        around.on = false
        let index = make(reader, watch: watch, around: around)
        index.start()
        index.speechStarted()
        index.changed(.window)
        try await Task.sleep(for: .milliseconds(150))
        XCTAssertFalse(index.active)
        XCTAssertEqual(watch.watched, [])
        XCTAssertEqual(watch.closely, [])
        XCTAssertEqual(reader.requests.count, 0)
        XCTAssertNil(index.fresh(for: 4242, display: display))
        let none = await index.ready(for: 4242, display: display)
        XCTAssertNil(none)
        around.on = true
        index.attentionChanged()
        index.speechStarted()
        try await waitFor { index.current != nil }
        XCTAssertEqual(reader.requests.count, 1)
        around.on = false
        index.attentionChanged()
        XCTAssertNil(index.current, "Switching off drops what the index held.")
    }

    func testIndexMadeByASessionNeverStartsByItself() async throws {
        let session = Session(desktop: Desktop(screen: try XCTUnwrap(NSScreen.main)))
        XCTAssertFalse(session.liveIndex.started)
        XCTAssertFalse(session.liveIndex.active)
    }

    func testSwitchIsStoredAsOffSoAMissingValueMeansOn() {
        let defaults = UserDefaults.standard
        let saved = defaults.object(forKey: LiveIndex.offKey)
        defer {
            if let saved { defaults.set(saved, forKey: LiveIndex.offKey) } else { defaults.removeObject(forKey: LiveIndex.offKey) }
        }
        defaults.removeObject(forKey: LiveIndex.offKey)
        XCTAssertEqual(LiveIndex.switchedOn, !LiveIndex.launchOff)
        defaults.set(true, forKey: LiveIndex.offKey)
        XCTAssertFalse(LiveIndex.switchedOn)
    }

    // MARK: The picture taken while speaking

    func testPictureTakenWhileSpeakingIsDroppedWhenNoModelRequestFollows() async throws {
        let session = Session(desktop: Desktop(screen: try XCTUnwrap(NSScreen.main)))
        session.launchSettings = Settings()
        session.standIn = { _ in Action(action: .done, message: "Done") }
        weak var afterClick: NSObject?
        weak var afterUnanswered: NSObject?
        do {
            let marker = NSObject()
            afterClick = marker
            session.submit("click the Save button", spoken: true,
                           picture: ScreenAhead(jpeg: Data([1]), pixels: [], display: 1, bounds: .zero, filter: marker))
        }
        XCTAssertNil(afterClick, "A built-in click lets the picture go as soon as it is routed.")
        do {
            let marker = NSObject()
            afterUnanswered = marker
            session.submit("what is on this page", spoken: true,
                           picture: ScreenAhead(jpeg: Data([1]), pixels: [], display: 1, bounds: .zero, filter: marker))
        }
        XCTAssertNil(afterUnanswered, "A request with no model to send it to lets the picture go at once.")
        session.stop()
    }
}
