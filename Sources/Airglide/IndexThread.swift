import AppKit
import ApplicationServices

/// The one thread that makes the live index's Accessibility reads and receives its notifications, so an app that is slow
/// to answer never holds up the main thread or the threads tasks share. Its run loop sleeps until there is work.
final class IndexThread: Thread {
    static let shared = IndexThread()

    private let lock = NSLock()
    private let ready = DispatchSemaphore(value: 0)
    private var loop: CFRunLoop?

    /// The thread's run loop. The thread starts on first use.
    var runLoop: CFRunLoop {
        lock.lock()
        defer { lock.unlock() }
        if let loop { return loop }
        name = "Airglide index"
        qualityOfService = .utility
        start()
        ready.wait()
        return loop!
    }

    override func main() {
        loop = CFRunLoopGetCurrent()
        // A port nothing is sent to keeps the run loop waiting for work instead of returning at once.
        RunLoop.current.add(NSMachPort(), forMode: .default)
        ready.signal()
        while !isCancelled {
            _ = RunLoop.current.run(mode: .default, before: .distantFuture)
        }
    }

    /// Runs work on this run loop, on the main one with `--index-on-main`, in any of the common modes so a menu being
    /// tracked on the main thread does not hold it back.
    static func perform(on loop: CFRunLoop, _ work: @escaping () -> Void) {
        CFRunLoopPerformBlock(loop, CFRunLoopMode.commonModes.rawValue, work)
        CFRunLoopWakeUp(loop)
    }
}

/// Reads Accessibility for the live index on the index thread's run loop, one read at a time.
final class LiveIndexReader: IndexReader, @unchecked Sendable {
    private let loop: CFRunLoop

    init(loop: CFRunLoop) {
        self.loop = loop
    }

    func read(_ request: IndexReadRequest, stop: @escaping @Sendable () -> Bool) async -> IndexRead? {
        await withCheckedContinuation { (done: CheckedContinuation<IndexRead?, Never>) in
            IndexThread.perform(on: loop) {
                done.resume(returning: NativeControl.indexRead(request, stop: stop))
            }
        }
    }

    func find(_ entry: IndexEntry, pid: pid_t) async -> IndexFound? {
        guard let control = entry.control else { return nil }
        return await withCheckedContinuation { (done: CheckedContinuation<IndexFound?, Never>) in
            IndexThread.perform(on: loop) {
                done.resume(returning: control.found(pid: pid))
            }
        }
    }
}

/// Turns the front app's Accessibility notifications into index triggers. The observer, its registrations and its
/// callbacks all live on the index thread's run loop; `watch`, `watchClosely` and `stop` hand their work to it.
final class IndexWatch: IndexWatching, @unchecked Sendable {
    /// On the app: notifications that call for a new read. Value changes, layout changes and elements added or removed
    /// are left out, since they come with every keystroke or tick and the index keeps no values.
    private static let appNotifications: [(name: String, trigger: IndexTrigger)] = [
        (kAXFocusedWindowChangedNotification, .window),
        (kAXMainWindowChangedNotification, .window),
        (kAXFocusedUIElementChangedNotification, .focus),
        (kAXWindowCreatedNotification, .windowCreated),
        (kAXSheetCreatedNotification, .sheet),
        (kAXWindowMovedNotification, .moved),
        (kAXWindowResizedNotification, .resized)
    ]
    /// On the app, only while a spoken request is under way: changes inside the window that only make the read old.
    private static let closeNotifications = [kAXLayoutChangedNotification, kAXCreatedNotification,
                                             kAXUIElementDestroyedNotification]

    var onChange: (@Sendable (IndexTrigger) -> Void)?
    var onStale: (@Sendable () -> Void)?

    private let loop: CFRunLoop
    // Used on the index thread only.
    private var observer: AXObserver?
    private var app: AXUIElement?
    private var pid: pid_t = 0
    private var window: AXUIElement?
    private var closely = false
    private var lastStale: ContinuousClock.Instant?

    init(loop: CFRunLoop) {
        self.loop = loop
    }

    func watch(_ pid: pid_t) {
        IndexThread.perform(on: loop) { self.attach(pid) }
    }

    func watchClosely(_ closely: Bool) {
        IndexThread.perform(on: loop) { self.setClose(closely) }
    }

    func stop() {
        IndexThread.perform(on: loop) { self.detach() }
    }

    private var refcon: UnsafeMutableRawPointer { Unmanaged.passUnretained(self).toOpaque() }

    private func attach(_ pid: pid_t) {
        guard pid != self.pid || observer == nil else { return }
        detach()
        guard pid > 0, pid != getpid() else { return }
        var made: AXObserver?
        guard AXObserverCreate(pid, indexNotified, &made) == .success, let observer = made else { return }
        let app = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(app, 0.1)
        var added = 0
        for item in Self.appNotifications {
            if AXObserverAddNotification(observer, app, item.name as CFString, refcon) == .success { added += 1 }
        }
        guard added > 0 else { return }
        CFRunLoopAddSource(loop, AXObserverGetRunLoopSource(observer), .commonModes)
        self.observer = observer
        self.app = app
        self.pid = pid
        watchWindow()
    }

    /// Title changes are watched on the focused window only: on the app they would come from every label that updates.
    private func watchWindow() {
        guard let observer else { return }
        if let window { AXObserverRemoveNotification(observer, window, kAXTitleChangedNotification as CFString) }
        window = NativeControl.focusedWindow(pid)
        if let window {
            AXUIElementSetMessagingTimeout(window, 0.1)
            AXObserverAddNotification(observer, window, kAXTitleChangedNotification as CFString, refcon)
        }
    }

    private func setClose(_ closely: Bool) {
        guard closely != self.closely, let observer, let app else {
            if observer == nil { self.closely = false }
            return
        }
        self.closely = closely
        for name in Self.closeNotifications {
            if closely {
                AXObserverAddNotification(observer, app, name as CFString, refcon)
            } else {
                AXObserverRemoveNotification(observer, app, name as CFString)
            }
        }
    }

    private func detach() {
        if let observer { CFRunLoopRemoveSource(loop, AXObserverGetRunLoopSource(observer), .commonModes) }
        observer = nil
        app = nil
        window = nil
        pid = 0
        closely = false
    }

    fileprivate func notified(_ name: String) {
        if Self.closeNotifications.contains(name) {
            // These come in bursts: one mark every 50 ms is enough to make the read old.
            let now = ContinuousClock.now
            if let lastStale, now - lastStale < .milliseconds(50) { return }
            lastStale = now
            onStale?()
            return
        }
        guard let trigger = Self.appNotifications.first(where: { $0.name == name })?.trigger
                ?? (name == kAXTitleChangedNotification ? .title : nil) else { return }
        if trigger == .window { watchWindow() }
        onChange?(trigger)
    }
}

/// The observer's callback, on the run loop its source was added to.
private func indexNotified(_ observer: AXObserver, _ element: AXUIElement, _ notification: CFString,
                           _ refcon: UnsafeMutableRawPointer?) {
    guard let refcon else { return }
    Unmanaged<IndexWatch>.fromOpaque(refcon).takeUnretainedValue().notified(notification as String)
}
