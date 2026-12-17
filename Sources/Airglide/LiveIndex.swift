import AppKit
import ApplicationServices

/// What made the live index read the front window again.
enum IndexTrigger: String, Sendable {
    case launch
    case attention
    case app
    case window
    case focus
    case windowCreated = "window created"
    case sheet
    case moved
    case resized
    case title
    case speech
    case request
}

/// A text field the index passed: its role, label and place. Its contents are never read.
struct IndexedField: Equatable, Sendable {
    var role: String
    var label: String?
    var frame: CGRect
    var enabled: Bool
}

/// One control the index holds: what it is and where, how it sits on the page, and the live handle that presses it.
/// Tests leave the handle out.
struct IndexEntry: @unchecked Sendable {
    var node: ControlNode
    var surface: ControlSurface
    var control: NativeControl?
}

/// What one index read asks for.
struct IndexReadRequest: Sendable {
    var pid: pid_t
    var display: CGRect
    var calculator: Bool
    /// The menu bar's titles are read only when the app changed.
    var menus: Bool
    /// How long the read may take.
    var time: Duration
}

/// One read of the front app's focused window, as the index keeps it.
struct IndexRead: @unchecked Sendable {
    /// The controls in the order the walk found them, which is the order a scan finds them.
    var entries: [IndexEntry] = []
    var nestedRegions: [NestedMediaRegion] = []
    var windowFrame: CGRect = .zero
    var windowTitle: String?
    var outerPageFrame: CGRect?
    var fields: [IndexedField] = []
    /// The menu bar's titles, such as File and Edit. No menu is opened or read.
    var menus: [String] = []
    var focusedRole: String?
    /// Whether the focused text field has text selected, told from the selection's length alone.
    var textSelected: Bool?
    var visited = 0
    var depth = 0
    /// The read went through every element in the window: nothing was cut by a limit, a depth or the time.
    var complete = false
    /// The first 48 controls are the ones a scan made for a request would find: the walk was not cut short before it
    /// had them, or it read the whole window.
    var listsLikeAScan = false
    var offMain = true
}

/// A read with when it began and ended, the app and display it was for, and its place in the order of reads.
struct IndexSnapshot: @unchecked Sendable {
    var generation: Int
    var trigger: IndexTrigger
    var pid: pid_t
    var display: CGRect
    var began: ContinuousClock.Instant
    var ended: ContinuousClock.Instant
    var read: IndexRead

    /// The tabs among the controls: tab roles, and radio buttons in a tab group.
    var tabs: [IndexEntry] {
        read.entries.filter {
            $0.node.role == "AXTab" || ($0.node.role == kAXRadioButtonRole && $0.node.ancestorRoles.contains(kAXTabGroupRole))
        }
    }

    /// The controls a model request lists, in the same order as a scan made for it: the first 48 the walk kept, without
    /// the copies inside a video or screen share. Nil when the read cannot promise that, so the request scans instead
    /// and its prompt starts the same as before.
    var modelEntries: [IndexEntry]? {
        guard read.listsLikeAScan else { return nil }
        return read.entries.prefix(48).filter { $0.surface == .liveOuter }
    }

    var modelControls: [NativeControl]? {
        modelEntries.map { $0.compactMap(\.control) }
    }

    /// The one control a click on this label means, found the way a scan finds it. Only a read of the whole window can
    /// tell that a label is unique, so an incomplete read, no match or more than one match is left to a scan.
    /// "The first one" and the like pick from the window's single visible list.
    func control(labelled label: String) -> IndexEntry? {
        guard read.complete else { return nil }
        let live = read.entries.filter { $0.surface == .liveOuter }
        if let ordinal = TargetQuery.parseOrdinalLabel(label) {
            return Self.item(ordinal, in: live)
        }
        let digit = NativeControl.digit(label)
        let matches = live.filter { entry in
            if label.caseInsensitiveCompare(entry.node.name) == .orderedSame { return true }
            return entry.node.isCalculatorDigit && digit != nil && digit == NativeControl.digit(entry.node.name)
        }
        return matches.count == 1 ? matches[0] : nil
    }

    /// The entry holding this control.
    func entry(for control: NativeControl) -> IndexEntry? {
        read.entries.first { $0.control.map { CFEqual($0.element, control.element) } ?? false }
    }

    private static func item(_ ordinal: TargetQuery.Ordinal, in live: [IndexEntry]) -> IndexEntry? {
        let lists = SnapshotSelector.orderedLists(in: live.map(\.node))
        let transient = lists.filter { $0.items.first?.isInTransientSuggestionContainer == true }
        let active = transient.isEmpty ? lists : transient
        guard active.count == 1, let items = active.first?.items, !items.isEmpty else { return nil }
        let chosen: ControlNode?
        switch ordinal {
        case .index(let oneBased): chosen = oneBased >= 1 && oneBased <= items.count ? items[oneBased - 1] : nil
        case .last: chosen = items.last
        }
        guard let chosen else { return nil }
        return live.first { $0.node.id == chosen.id }
    }
}

/// What one bounded read finds of an indexed control now.
struct IndexFound: Equatable, Sendable {
    var frontPID: pid_t
    /// The app's focused window is still the one the control was read in, and where it is now.
    var sameWindow: Bool
    var windowFrame: CGRect?
    /// The control still answers, and it belongs to that window.
    var exists = false
    var inWindow = false
    var role: String?
    var name: String?
    var enabled: Bool?
    var frame: CGRect?
}

/// Whether an indexed control may be acted on, or why not.
enum IndexVerdict: String, Equatable, Sendable {
    case current
    case expired
    case appSwitched = "app switched"
    case windowChanged = "window changed"
    case gone
    case disabled
    case changed
    case moved
}

enum IndexCheck {
    /// A control may be acted on only while the index is young enough, the same app is in front with the same window
    /// where it was, and the control is still there, enabled, with the same role and name, within two points of its place.
    static func verdict(_ entry: IndexEntry, in snapshot: IndexSnapshot, found: IndexFound,
                        now: ContinuousClock.Instant, maxAge: Duration, tolerance: CGFloat = 2) -> IndexVerdict {
        func close(_ a: CGRect, _ b: CGRect) -> Bool {
            abs(a.minX - b.minX) <= tolerance && abs(a.minY - b.minY) <= tolerance
                && abs(a.width - b.width) <= tolerance && abs(a.height - b.height) <= tolerance
        }
        if now - snapshot.ended > maxAge { return .expired }
        if found.frontPID != snapshot.pid { return .appSwitched }
        guard found.sameWindow else { return .windowChanged }
        if let frame = found.windowFrame, !snapshot.read.windowFrame.isEmpty, !close(frame, snapshot.read.windowFrame) {
            return .windowChanged
        }
        guard found.exists, found.inWindow else { return .gone }
        guard found.enabled == true else { return .disabled }
        guard found.role == entry.node.role, found.name == entry.node.name else { return .changed }
        guard let frame = found.frame, close(frame, entry.node.frame) else { return .moved }
        return .current
    }
}

/// The index's reads. The live reader reads Accessibility on the index thread; tests stand in for it.
protocol IndexReader: AnyObject, Sendable {
    /// Reads the app's focused window. `stop` turns true once a newer change makes the read pointless.
    func read(_ request: IndexReadRequest, stop: @escaping @Sendable () -> Bool) async -> IndexRead?
    /// One bounded read of a control the index holds. The front app is filled in by the index.
    func find(_ entry: IndexEntry, pid: pid_t) async -> IndexFound?
}

/// Tells the index when the front app's window may have changed.
protocol IndexWatching: AnyObject {
    /// A change that calls for a new read.
    var onChange: (@Sendable (IndexTrigger) -> Void)? { get set }
    /// A change inside the window, such as an element added or a layout redone, that only makes the read old.
    var onStale: (@Sendable () -> Void)? { get set }
    func watch(_ pid: pid_t)
    /// Also listens for changes inside the window, which come often, for the few seconds a spoken request takes.
    func watchClosely(_ closely: Bool)
    func stop()
}

/// A count a newer change moves on. A read in flight on another thread compares it with the count it started at.
final class IndexStop: @unchecked Sendable {
    private let lock = NSLock()
    private var count = 0

    var value: Int { lock.withLock { count } }

    func bump() {
        lock.withLock { count += 1 }
    }
}

/// The front app's focused window, read ahead of time and kept in memory only, so a request that names a control or
/// needs the control list finds it ready. While Airglide listens or its command field is open, it reads again after
/// Accessibility says the window changed and a short pause; spoken words always start a read. Nothing runs while nothing
/// changes, nothing is watched while Airglide is neither listening nor open, and a read older than its limit is never
/// used. Nothing in it leaves the Mac except what a request would have read and sent anyway.
@MainActor
final class LiveIndex {
    /// Settings: Keep the front window ready. Stored as off so that a missing value means on.
    nonisolated static let offKey = "liveIndexOff"
    /// `--no-live-index`: the index stays off for this launch, whatever the setting says.
    nonisolated static let launchOff = CommandLine.arguments.contains("--no-live-index")
    /// `--index-on-main`: the index reads on the main thread, each read cut to a short slice, for a Mac where reading
    /// on its own thread gives trouble.
    nonisolated static let onMainAtLaunch = CommandLine.arguments.contains("--index-on-main")
    nonisolated static var switchedOn: Bool { !launchOff && !UserDefaults.standard.bool(forKey: offKey) }
    private static let calculator = "com.apple.calculator"

    struct Pace: Sendable {
        /// The quiet a change needs before the window is read.
        var debounce: Duration = .milliseconds(250)
        /// The least time between reads that notifications start.
        var spacing: Duration = .milliseconds(1500)
        /// The oldest read a request may use.
        var maxAge: Duration = .seconds(6)
        /// How long a check made while the words were said stays good.
        var preparedAge: Duration = .milliseconds(1500)
        /// How long changes inside the window are watched after spoken words begin, at most.
        var closeWatch: Duration = .seconds(10)
        /// How long one read may take.
        var time: Duration = LiveIndex.onMainAtLaunch ? .milliseconds(100) : .milliseconds(700)
    }

    private var reader: (any IndexReader)?
    private var watch: (any IndexWatching)?
    private let pace: Pace
    private let clock: @Sendable () -> ContinuousClock.Instant
    private let sleep: @Sendable (Duration) async throws -> Void
    private let stopper = IndexStop()

    /// Whether the index is switched on. Tests replace it.
    var isOn: @MainActor () -> Bool = { LiveIndex.switchedOn }
    /// Whether Airglide is listening or its command field is open. Only then does the index watch the front app.
    var attentive: @MainActor () -> Bool = { false }
    /// The app in front and its bundle.
    var frontApp: @MainActor () -> (pid: pid_t, bundle: String?) = {
        let app = NSWorkspace.shared.frontmostApplication
        return (pid: app?.processIdentifier ?? -1, bundle: app?.bundleIdentifier)
    }
    /// The display Airglide works on.
    var display: @MainActor () -> CGRect = { .zero }
    /// True while a request's task runs: changes then only mark the index old, and nothing is read for them.
    var busy: @MainActor () -> Bool = { false }
    /// `--index-report` lines. Nil without the option, so no line is even built.
    var report: ((String) -> Void)? = IndexReport.enabled ? { IndexReport.write($0) } : nil

    private(set) var current: IndexSnapshot?
    private(set) var started = false
    private var watching = false
    private var pending: Task<Void, Never>?
    private var reading: (task: Task<IndexSnapshot?, Never>, id: Int, token: Int, began: ContinuousClock.Instant)?
    private var readCount = 0
    private var lastChange: ContinuousClock.Instant?
    private var lastRead: ContinuousClock.Instant?
    private var prepared: (label: String, generation: Int, verdict: IndexVerdict, at: ContinuousClock.Instant)?
    private var closeWatchEnd: Task<Void, Never>?
    /// When changes inside the window began to be watched, for as long as they are.
    private var closeSince: ContinuousClock.Instant?
    private var observers: [NSObjectProtocol] = []
    private var ticker: Task<Void, Never>?
    /// Reads, notifications and marks so far, for the report's count line.
    private(set) var refreshes = 0
    private(set) var notifications = 0
    private(set) var staleMarks = 0

    /// Without a reader the index reads Accessibility on its own thread once started, and watches the front app.
    init(reader: (any IndexReader)? = nil, watch: (any IndexWatching)? = nil, pace: Pace = Pace(),
         clock: @escaping @Sendable () -> ContinuousClock.Instant = { ContinuousClock.now },
         sleep: @escaping @Sendable (Duration) async throws -> Void = { try await Task.sleep(for: $0) }) {
        self.reader = reader
        self.watch = watch
        self.pace = pace
        self.clock = clock
        self.sleep = sleep
    }

    /// Starts keeping the index. The app calls this once; tests call it with stand-ins.
    func start() {
        guard !started else { return }
        started = true
        if reader == nil {
            let loop: CFRunLoop
            if Self.onMainAtLaunch {
                loop = CFRunLoopGetMain()
            } else {
                loop = IndexThread.shared.runLoop
            }
            reader = LiveIndexReader(loop: loop)
            watch = IndexWatch(loop: loop)
            listen()
        }
        watch?.onChange = { [weak self] trigger in
            guard let index = self else { return }
            Task { @MainActor in index.changed(trigger) }
        }
        watch?.onStale = { [weak self] in
            guard let index = self else { return }
            Task { @MainActor in index.markStale() }
        }
        report?("started, switched \(isOn() ? "on" : "off"), reading on \(Self.onMainAtLaunch ? "the main thread" : "its own thread")")
        attentionChanged()
        if report != nil { tick() }
    }

    /// Whether requests may look for the index at all.
    var active: Bool { started && isOn() }

    /// Listening began or ended, the command field opened or closed, or the setting changed: the index starts or stops
    /// watching the front app.
    func attentionChanged() {
        guard started else { return }
        let wanted = isOn() && attentive()
        guard wanted != watching else { return }
        watching = wanted
        report?(wanted ? "watching the front app" : "not watching: Airglide is not listening and its field is closed, or the switch is off")
        if wanted {
            watch?.watch(frontApp().pid)
            changed(.attention)
        } else {
            watch?.stop()
            stopper.bump()
            pending?.cancel()
            pending = nil
            closeWatchEnd?.cancel()
            closeWatchEnd = nil
            closeSince = nil
            prepared = nil
            if !isOn() { current = nil }
        }
    }

    /// A change to the front window: the read in flight stops, and a new one follows the pause.
    func changed(_ trigger: IndexTrigger) {
        guard started, isOn() else { return }
        notifications += 1
        lastChange = clock()
        stopper.bump()
        pending?.cancel()
        pending = nil
        guard watching, !busy() else { return }
        var wait = pace.debounce
        if let lastRead {
            let spaced = lastRead + pace.spacing - clock()
            if spaced > wait { wait = spaced }
        }
        let sleep = self.sleep
        pending = Task { [weak self] in
            do { try await sleep(wait) } catch { return }
            guard let self, !Task.isCancelled else { return }
            self.pending = nil
            _ = await self.refresh(trigger)
        }
    }

    /// A change inside the window while a spoken request is under way. The read it makes old is not used; nothing is read
    /// for it.
    func markStale() {
        guard started else { return }
        staleMarks += 1
        lastChange = clock()
    }

    /// Spoken words began: changes inside the window are watched until the request has used the read, and the window is
    /// read now, unless a read that began under that watch is under way. A read from before the words is not used for a
    /// click, since a control could have appeared in it with no notice.
    func speechStarted() {
        guard started, isOn() else { return }
        watchClosely()
        if let reading, reading.token == stopper.value, let closeSince, reading.began >= closeSince { return }
        pending?.cancel()
        pending = Task { [weak self] in
            guard let self, !Task.isCancelled else { return }
            self.pending = nil
            _ = await self.refresh(.speech)
        }
    }

    /// The request has looked, or the words came to nothing: changes inside the window are no longer watched.
    func lookedFor() {
        guard closeWatchEnd != nil else { return }
        closeWatchEnd?.cancel()
        closeWatchEnd = nil
        closeSince = nil
        watch?.watchClosely(false)
    }

    private func watchClosely() {
        if closeWatchEnd == nil {
            watch?.watchClosely(true)
            closeSince = clock()
        }
        closeWatchEnd?.cancel()
        let sleep = self.sleep
        let limit = pace.closeWatch
        closeWatchEnd = Task { [weak self] in
            do { try await sleep(limit) } catch { return }
            guard let self, !Task.isCancelled else { return }
            self.closeWatchEnd = nil
            self.closeSince = nil
            self.watch?.watchClosely(false)
        }
    }

    /// The index for this app and display, if it may be used now: no change since it was read, nothing waiting to be
    /// read, and not older than its limit.
    func fresh(for pid: pid_t, display: CGRect) -> IndexSnapshot? {
        guard started, isOn(), let current, current.pid == pid, current.display == display, pending == nil,
              reading == nil, isFresh(current, within: pace.maxAge) else { return nil }
        return current
    }

    /// The index for a click or a "where is" request: fresh, and read while changes inside the window were watched, so a
    /// control that appeared since would have made it old. It is the one at hand, or the read under way or waiting out its
    /// pause, read now. Nil otherwise, as for a typed request, so the request reads the window itself.
    func ready(for pid: pid_t, display: CGRect) async -> IndexSnapshot? {
        guard started, isOn(), reader != nil, closeSince != nil else { return nil }
        if let snapshot = watchedClosely(fresh(for: pid, display: display)) { return snapshot }
        guard reading != nil || pending != nil else { return nil }
        pending?.cancel()
        pending = nil
        _ = await refresh(.request)
        return watchedClosely(fresh(for: pid, display: display))
    }

    /// The read, if changes inside the window were watched for the whole time since it began.
    private func watchedClosely(_ snapshot: IndexSnapshot?) -> IndexSnapshot? {
        guard let snapshot, let closeSince, closeSince <= snapshot.began else { return nil }
        return snapshot
    }

    /// Reads the window, or waits for the read under way when nothing has changed since it began.
    @discardableResult
    func refresh(_ trigger: IndexTrigger) async -> IndexSnapshot? {
        guard started, isOn(), reader != nil else { return nil }
        if let reading {
            let result = await reading.task.value
            if reading.token == stopper.value { return result }
        }
        // One read at a time: another caller may have started the next one while this one waited.
        if let reading { return await reading.task.value }
        return await read(trigger)
    }

    /// One bounded read of an indexed control, to tell whether it may still be acted on.
    func recheck(_ entry: IndexEntry, in snapshot: IndexSnapshot) async -> IndexVerdict {
        guard let reader else { return .gone }
        let verdict: IndexVerdict
        if var found = await reader.find(entry, pid: snapshot.pid) {
            found.frontPID = frontApp().pid
            verdict = IndexCheck.verdict(entry, in: snapshot, found: found, now: clock(), maxAge: pace.maxAge)
        } else {
            verdict = .gone
        }
        report?("recheck of a \(entry.node.role) from read \(snapshot.generation): \(verdict.rawValue)")
        return verdict
    }

    /// While the words are still being said, finds and rechecks the control a complete click command names, so the
    /// request can act without the recheck. It is kept only for the read it came from.
    func prepare(labelled label: String, pid: pid_t, display: CGRect) {
        guard let snapshot = watchedClosely(fresh(for: pid, display: display)), let entry = snapshot.control(labelled: label),
              prepared?.label != label || prepared?.generation != snapshot.generation else { return }
        Task { [weak self] in
            guard let self else { return }
            let verdict = await self.recheck(entry, in: snapshot)
            self.prepared = (label, snapshot.generation, verdict, self.clock())
        }
    }

    /// The recheck made while the words were said, if it is for this label and read, recent, and nothing changed since.
    func preparedVerdict(labelled label: String, in snapshot: IndexSnapshot) -> IndexVerdict? {
        guard let prepared, prepared.label == label, prepared.generation == snapshot.generation,
              clock() - prepared.at <= pace.preparedAge, isFresh(snapshot, within: pace.maxAge) else { return nil }
        return prepared.verdict
    }

    private func isFresh(_ snapshot: IndexSnapshot, within limit: Duration) -> Bool {
        if let lastChange, lastChange >= snapshot.began { return false }
        return clock() - snapshot.ended <= limit
    }

    private func read(_ trigger: IndexTrigger) async -> IndexSnapshot? {
        guard let reader else { return nil }
        let front = frontApp()
        let display = self.display()
        guard front.pid > 0, front.pid != getpid(), !display.isEmpty else {
            current = nil
            return nil
        }
        readCount += 1
        let id = readCount
        let token = stopper.value
        let stopper = self.stopper
        let request = IndexReadRequest(pid: front.pid, display: display, calculator: front.bundle == Self.calculator,
                                       menus: current?.pid != front.pid, time: pace.time)
        let began = clock()
        let task = Task { [weak self] () -> IndexSnapshot? in
            let read = await reader.read(request, stop: { stopper.value != token })
            return self?.finish(read, id: id, token: token, request: request, trigger: trigger, began: began)
        }
        reading = (task, id, token, began)
        return await task.value
    }

    private func finish(_ read: IndexRead?, id: Int, token: Int, request: IndexReadRequest, trigger: IndexTrigger,
                        began: ContinuousClock.Instant) -> IndexSnapshot? {
        if reading?.id == id { reading = nil }
        let ended = clock()
        lastRead = ended
        refreshes += 1
        let ms = TimingRecord.milliseconds(ended - began)
        guard stopper.value == token else {
            report?("read stopped trigger=\(trigger.rawValue) after \(ms) ms: a newer change came")
            return nil
        }
        guard var kept = read else {
            current = nil
            report?("read found nothing trigger=\(trigger.rawValue) after \(ms) ms: no focused window to read")
            return nil
        }
        if !request.menus, let previous = current, previous.pid == request.pid { kept.menus = previous.read.menus }
        let snapshot = IndexSnapshot(generation: id, trigger: trigger, pid: request.pid, display: request.display,
                                     began: began, ended: ended, read: kept)
        current = snapshot
        report?("refresh trigger=\(trigger.rawValue) elements=\(kept.visited) controls=\(kept.entries.count) "
                + "fields=\(kept.fields.count) depth=\(kept.depth) ms=\(ms) off_main=\(kept.offMain ? "yes" : "no") "
                + "complete=\(kept.complete ? "yes" : "no")")
        return snapshot
    }

    private func activated(_ pid: pid_t) {
        guard started, watching else { return }
        watch?.watch(pid)
        changed(.app)
    }

    /// App switches and the setting, for the live index only.
    private func listen() {
        let workspace = NSWorkspace.shared.notificationCenter
        observers.append(workspace.addObserver(forName: NSWorkspace.didActivateApplicationNotification, object: nil,
                                               queue: .main) { [weak self] note in
            let app = note.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication
            let pid = app?.processIdentifier ?? -1
            MainActor.assumeIsolated { self?.activated(pid) }
        })
        observers.append(NotificationCenter.default.addObserver(forName: UserDefaults.didChangeNotification, object: nil,
                                                                queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.attentionChanged() }
        })
    }

    /// With `--index-report`, a line every 30 seconds with the reads, notifications and marks since the last one, so the
    /// cost of an idle Mac can be read.
    private func tick() {
        let sleep = self.sleep
        ticker = Task { [weak self] in
            var reads = 0
            var changes = 0
            var marks = 0
            while !Task.isCancelled {
                do { try await sleep(.seconds(30)) } catch { return }
                guard let self else { return }
                self.report?("last 30 s: \(self.refreshes - reads) refreshes, \(self.notifications - changes) notifications, "
                             + "\(self.staleMarks - marks) changes inside the window")
                reads = self.refreshes
                changes = self.notifications
                marks = self.staleMarks
            }
        }
    }
}

/// `--index-report`: a line on standard error for each index read, with what started it, the elements it looked at,
/// the controls it kept, the depth it reached, its milliseconds and whether it ran off the main thread; a line for each
/// recheck; and every 30 seconds the reads and notifications since the last line. Labels are never written.
/// Without the option nothing is written.
enum IndexReport {
    static let enabled = CommandLine.arguments.contains("--index-report")
    private static let start = ContinuousClock.now

    static func write(_ text: String) {
        let elapsed = ContinuousClock.now - start
        let seconds = Double(elapsed.components.seconds) + Double(elapsed.components.attoseconds) / 1e18
        FileHandle.standardError.write(Data("index report: \(String(format: "%.3f", seconds)) \(text)\n".utf8))
    }
}
