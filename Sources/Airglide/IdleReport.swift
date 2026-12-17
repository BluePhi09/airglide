import Darwin
import Foundation

/// `--idle-report`: every 10 seconds, lines on standard error saying how much processor time Airglide used in that
/// window, how often it woke, its memory footprint, and for each source of repeated work, such as a frame of the mark,
/// a buffer from the microphone or a pass of a polling loop, how many of it run and how many times it fired. A source
/// counts each firing with `fired` and says it started or stopped with `running`. Without the option nothing is
/// counted, read or written, and no timer runs.
enum IdleReport {
    static let enabled = CommandLine.arguments.contains("--idle-report")
    /// Seconds between two reports.
    static let interval: TimeInterval = 10
    static let counts = IdleCounts()
    private static let reporter = IdleReporter()

    /// Counts one firing of a source of repeated work, as one frame of the mark. Safe from any thread.
    static func fired(_ source: String, _ times: Int = 1) {
        guard enabled else { return }
        counts.fire(source, times)
    }

    /// Counts a source of repeated work as started, or as stopped. Safe from any thread.
    static func running(_ source: String, _ started: Bool) {
        guard enabled else { return }
        counts.run(source, started)
    }

    /// Starts the reports. Without the option it does nothing.
    static func start() {
        guard enabled else { return }
        reporter.start(counts: counts, every: interval)
    }

    /// The lines for one window: the process's use between two readings, then each source by name.
    static func lines(from start: ProcessUsage, to end: ProcessUsage, sources: [IdleCounts.Row]) -> [String] {
        let seconds = max(0.001, end.uptime - start.uptime)
        let user = max(0, end.user - start.user)
        let system = max(0, end.system - start.system)
        let wakeUps = end.wakeUps >= start.wakeUps ? end.wakeUps - start.wakeUps : 0
        let idleWakeUps = end.idleWakeUps >= start.idleWakeUps ? end.idleWakeUps - start.idleWakeUps : 0
        func decimals(_ value: Double, _ places: Int) -> String { String(format: "%.\(places)f", value) }
        var lines = ["idle report: \(decimals(seconds, 1)) s: processor \(decimals(user + system, 3)) s, "
            + "\(decimals((user + system) / seconds * 100, 1))% of one core (user \(decimals(user, 3)) s, "
            + "system \(decimals(system, 3)) s), \(wakeUps) wake-ups (\(idleWakeUps) from idle), "
            + "footprint \(decimals(Double(end.footprint) / 1_048_576, 1)) MB"]
        if sources.isEmpty {
            lines.append("idle report:   no repeated work counted")
        }
        for row in sources {
            lines.append("idle report:   \(row.source): \(row.running) running, fired \(row.fired) times, "
                + "\(decimals(Double(row.fired) / seconds, 1)) a second")
        }
        return lines
    }
}

/// What the process had used by a moment: processor time, wake-ups and memory.
struct ProcessUsage: Equatable, Sendable {
    /// Seconds since the Mac started.
    var uptime: Double
    /// Processor seconds in Airglide's own code and in the system on its behalf.
    var user: Double
    var system: Double
    /// Times the processor woke for Airglide, and those of them that woke it from idle.
    var wakeUps: UInt64
    var idleWakeUps: UInt64
    /// The memory Activity Monitor shows for Airglide, in bytes.
    var footprint: UInt64

    static func now() -> ProcessUsage {
        var usage = rusage()
        getrusage(RUSAGE_SELF, &usage)
        func seconds(_ time: timeval) -> Double { Double(time.tv_sec) + Double(time.tv_usec) / 1_000_000 }
        var power = task_power_info_data_t()
        var powerCount = mach_msg_type_number_t(MemoryLayout<task_power_info_data_t>.size / MemoryLayout<natural_t>.size)
        let powerRead = withUnsafeMutablePointer(to: &power) { pointer in
            pointer.withMemoryRebound(to: integer_t.self, capacity: Int(powerCount)) {
                task_info(mach_task_self_, task_flavor_t(TASK_POWER_INFO), $0, &powerCount)
            }
        }
        var memory = task_vm_info_data_t()
        var memoryCount = mach_msg_type_number_t(MemoryLayout<task_vm_info_data_t>.size / MemoryLayout<natural_t>.size)
        let memoryRead = withUnsafeMutablePointer(to: &memory) { pointer in
            pointer.withMemoryRebound(to: integer_t.self, capacity: Int(memoryCount)) {
                task_info(mach_task_self_, task_flavor_t(TASK_VM_INFO), $0, &memoryCount)
            }
        }
        return ProcessUsage(uptime: ProcessInfo.processInfo.systemUptime,
                            user: seconds(usage.ru_utime), system: seconds(usage.ru_stime),
                            wakeUps: powerRead == KERN_SUCCESS ? power.task_interrupt_wakeups : 0,
                            idleWakeUps: powerRead == KERN_SUCCESS ? power.task_platform_idle_wakeups : 0,
                            footprint: memoryRead == KERN_SUCCESS ? memory.phys_footprint : 0)
    }
}

/// The counts behind the idle report: how many times each source fired since the last report, and how many of it run.
final class IdleCounts: @unchecked Sendable {
    struct Row: Equatable, Sendable {
        let source: String
        let running: Int
        let fired: Int
    }

    private let lock = NSLock()
    private var fired: [String: Int] = [:]
    private var running: [String: Int] = [:]

    func fire(_ source: String, _ times: Int = 1) {
        lock.lock()
        fired[source, default: 0] += times
        lock.unlock()
    }

    /// A source that starts shows in the next report even before it fires; one that stops shows with none running.
    func run(_ source: String, _ started: Bool) {
        lock.lock()
        running[source] = max(0, running[source, default: 0] + (started ? 1 : -1))
        lock.unlock()
    }

    /// Every source seen so far, by name, with how many times it fired since the last call. The counts start again
    /// from zero; a source that went quiet stays listed, so a report shows it stopped.
    func take() -> [Row] {
        lock.lock()
        defer { lock.unlock() }
        let names = Set(fired.keys).union(running.keys).sorted()
        let rows = names.map { Row(source: $0, running: running[$0] ?? 0, fired: fired[$0] ?? 0) }
        for name in names { fired[name] = 0 }
        return rows
    }
}

/// Writes one report each interval from a queue of its own, so the report never waits for the main thread.
private final class IdleReporter: @unchecked Sendable {
    private let queue = DispatchQueue(label: "Airglide.idle-report", qos: .utility)
    private var timer: DispatchSourceTimer?
    private var last: ProcessUsage?

    func start(counts: IdleCounts, every interval: TimeInterval) {
        queue.async { [self] in
            guard timer == nil else { return }
            last = ProcessUsage.now()
            let source = DispatchSource.makeTimerSource(queue: queue)
            source.schedule(deadline: .now() + interval, repeating: interval, leeway: .milliseconds(100))
            source.setEventHandler { [weak self] in self?.write(counts) }
            timer = source
            source.resume()
            FileHandle.standardError.write(Data("idle report: on, every \(Int(interval)) s\n".utf8))
        }
    }

    private func write(_ counts: IdleCounts) {
        let now = ProcessUsage.now()
        let lines = IdleReport.lines(from: last ?? now, to: now, sources: counts.take())
        last = now
        FileHandle.standardError.write(Data((lines.joined(separator: "\n") + "\n").utf8))
    }
}
