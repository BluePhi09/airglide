import AppKit
import ApplicationServices

// Drives the real pointer over the running app: a slow sweep across the display,
// repeated passes over the mark, a hover, a click and a drag of the mark.
// Exits 0 when the app is still running at the end, 1 when it died.
// Modes: idle, tasks, setup (the first-run window's checks, then the idle sweep),
// setup-only (the first-run window's checks alone), open-again (requests that open apps again)
// and keys-land (keys sent to Safari opened again and to Calculator, which must all land).

setvbuf(stdout, nil, _IOLBF, 0)

let arguments = CommandLine.arguments
guard arguments.count >= 2, let pid = pid_t(arguments[1]) else {
    print("usage: pointer-sweep <pid> [screenshot-directory] [idle|tasks|setup|setup-only|open-again|keys-land]")
    exit(2)
}
let shots = arguments.count >= 3 ? arguments[2] : nil
let mode = arguments.count >= 4 ? arguments[3] : "idle"
/// Problems that fail the sweep once every other check has run.
var failures: [String] = []
let application = AXUIElementCreateApplication(pid)
_ = AXUIElementSetMessagingTimeout(application, 3)

guard let screen = NSScreen.main else {
    print("sweep: no display attached")
    exit(3)
}

func alive() -> Bool { kill(pid, 0) == 0 }

func pointer() -> CGPoint { CGEvent(source: nil)?.location ?? .zero }

func post(_ type: CGEventType, _ point: CGPoint) {
    guard let event = CGEvent(mouseEventSource: nil, mouseType: type, mouseCursorPosition: point, mouseButton: .left) else {
        return
    }
    if type == .leftMouseDown || type == .leftMouseUp {
        event.setIntegerValueField(.mouseEventClickState, value: 1)
    }
    event.post(tap: .cghidEventTap)
}

func move(to point: CGPoint, type: CGEventType = .mouseMoved) {
    CGWarpMouseCursorPosition(point)
    post(type, point)
    usleep(8_000)
}

func glide(from start: CGPoint, to end: CGPoint, steps: Int = 40, type: CGEventType = .mouseMoved) {
    for step in 1...max(1, steps) {
        let t = CGFloat(step) / CGFloat(max(1, steps))
        move(to: CGPoint(x: start.x + (end.x - start.x) * t, y: start.y + (end.y - start.y) * t), type: type)
    }
}

func capture(_ name: String) {
    guard let shots else { return }
    let task = Process()
    task.executableURL = URL(fileURLWithPath: "/usr/sbin/screencapture")
    task.arguments = ["-x", "\(shots)/\(name).png"]
    try? task.run()
    task.waitUntilExit()
}

func check(_ stage: String) {
    guard alive() else {
        print("sweep: the app died during: \(stage)")
        exit(1)
    }
    print("sweep: alive after \(stage)")
}

// The app's command panels float at the pop-up menu level; Quartz bounds, top left origin.
func panels() -> [CGRect] {
    let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly], kCGNullWindowID) as? [[String: Any]] ?? []
    return list.compactMap { entry in
        guard entry[kCGWindowOwnerPID as String] as? pid_t == pid,
              entry[kCGWindowLayer as String] as? Int == Int(CGWindowLevelForKey(.popUpMenuWindow)),
              let dict = entry[kCGWindowBounds as String] as? NSDictionary,
              let bounds = CGRect(dictionaryRepresentation: dict) else { return nil }
        return bounds
    }.sorted { $0.minX < $1.minX }
}

func markCenters() -> [CGPoint] {
    panels().map { CGPoint(x: $0.midX, y: $0.minY + 14 + 31) }
}

func distance(_ a: CGPoint, _ b: CGPoint) -> CGFloat {
    hypot(a.x - b.x, a.y - b.y)
}

func describePanels(_ stage: String) {
    let list = panels().map { "\(Int($0.minX)),\(Int($0.minY)) \(Int($0.width))x\(Int($0.height))" }
    print("sweep: panels after \(stage): \(list.joined(separator: " | "))")
}

// Quartz measures from the top left of the primary display.
let frame = screen.frame
let visible = screen.visibleFrame
let top = frame.maxY - visible.maxY
let mark = CGPoint(x: visible.midX - frame.minX, y: top + 2 + 14 + 31)
print("sweep: display \(Int(frame.width))x\(Int(frame.height)), menu bar \(Int(top)), mark at \(Int(mark.x)),\(Int(mark.y))")
print("sweep: accessibility trusted: \(AXIsProcessTrusted())")

// The clips' requests and the requests that must land every time; see their section at the end.
if mode.hasPrefix("demo-script") || mode == "repeats" || mode.hasPrefix("repeats-fresh-") {
    runReliability(mode)
    check("the clips' requests and the repeated requests")
    finish()
}

if mode == "setup" || mode == "setup-only" {
    checkSetupWindow()
    if mode == "setup-only" {
        check("the first-run window")
        finish()
    }
}

if mode == "open-again" {
    runOpenAgain()
    check("the requests that open apps again")
    finish()
}

if mode == "keys-land" {
    runKeysLand()
    check("the keys sent to Safari opened again and to Calculator")
    finish()
}

let probe = CGPoint(x: 200, y: 300)
move(to: probe)
usleep(200_000)
let landed = pointer()
let moved = hypot(landed.x - probe.x, landed.y - probe.y) < 4
print("sweep: pointer follows posted events: \(moved) (at \(Int(landed.x)),\(Int(landed.y)))")
capture("1-start")
check("first move")

// Across the whole display, corner to corner and along every edge.
let inset: CGFloat = 3
let corners = [
    CGPoint(x: inset, y: inset), CGPoint(x: frame.width - inset, y: inset),
    CGPoint(x: frame.width - inset, y: frame.height - inset), CGPoint(x: inset, y: frame.height - inset)
]
for index in 0..<corners.count {
    glide(from: corners[index], to: corners[(index + 1) % corners.count], steps: 60)
}
glide(from: corners[0], to: corners[2], steps: 60)
glide(from: corners[1], to: corners[3], steps: 60)
check("display sweep")

// In and out of the mark from every side, fast and slow.
for pass in 0..<24 {
    let angle = CGFloat(pass) * .pi / 6
    let outside = CGPoint(x: mark.x + cos(angle) * 170, y: max(inset, mark.y + sin(angle) * 170))
    glide(from: outside, to: mark, steps: pass % 2 == 0 ? 6 : 30)
    usleep(pass % 3 == 0 ? 180_000 : 20_000)
    glide(from: mark, to: outside, steps: pass % 2 == 0 ? 30 : 6)
}
check("passes over the mark")

// Rest on the mark, then skim its edges where hover flips.
glide(from: pointer(), to: mark)
usleep(1_200_000)
capture("2-hover")
for _ in 0..<40 {
    for offset in [-58, -52, -33, -29, 0, 29, 33, 52, 58] as [CGFloat] {
        move(to: CGPoint(x: mark.x + offset, y: mark.y))
    }
}
usleep(600_000)
check("hover on the mark")

// Along the column under the mark, where the status and reply appear.
glide(from: mark, to: CGPoint(x: mark.x, y: mark.y + 320), steps: 80)
glide(from: CGPoint(x: mark.x - 240, y: mark.y + 90), to: CGPoint(x: mark.x + 240, y: mark.y + 90), steps: 80)
check("sweep under the mark")

// Open the command field, cross it, fold it again.
glide(from: pointer(), to: mark)
post(.leftMouseDown, mark)
usleep(60_000)
post(.leftMouseUp, mark)
usleep(900_000)
capture("3-open")
check("click on the mark")
glide(from: mark, to: CGPoint(x: mark.x - 190, y: mark.y + 60), steps: 30)
glide(from: pointer(), to: CGPoint(x: mark.x + 190, y: mark.y + 60), steps: 60)
glide(from: pointer(), to: mark, steps: 30)
check("sweep over the command field")
post(.leftMouseDown, mark)
usleep(60_000)
post(.leftMouseUp, mark)
usleep(900_000)
check("second click on the mark")

// Drag the mark around the display and drop it in each corner and back at the top.
var grip = mark
let stops = [
    CGPoint(x: frame.width / 2, y: frame.height / 2),
    CGPoint(x: 20, y: top + 30), CGPoint(x: frame.width - 20, y: top + 30),
    CGPoint(x: frame.width - 20, y: frame.height - 20), CGPoint(x: 20, y: frame.height - 20),
    CGPoint(x: frame.width / 2, y: top + 30)
]
for (index, stop) in stops.enumerated() {
    glide(from: pointer(), to: grip, steps: 20)
    usleep(150_000)
    post(.leftMouseDown, grip)
    usleep(80_000)
    glide(from: grip, to: stop, steps: 70, type: .leftMouseDragged)
    usleep(80_000)
    post(.leftMouseUp, stop)
    usleep(700_000)
    check("drag \(index + 1)")
    // The mark sits under the pointer unless the display edge held it back.
    let predicted = CGPoint(x: min(frame.width - 60, max(60, stop.x)),
                            y: min(frame.height - 60, max(top + 2 + 14 + 31, stop.y)))
    if let actual = markCenters().first {
        print("sweep: drag \(index + 1) dropped at \(Int(stop.x)),\(Int(stop.y)); mark at \(Int(actual.x)),\(Int(actual.y)), \(Int(hypot(actual.x - stop.x, actual.y - stop.y))) pt from the pointer")
        grip = actual
    } else {
        grip = predicted
    }
    glide(from: stop, to: CGPoint(x: frame.width / 2, y: frame.height / 2), steps: 20)
    glide(from: pointer(), to: grip, steps: 20)
    usleep(300_000)
}
capture("4-dragged")

if mode == "tasks" { runTasks() }

// Leave the pointer wandering for a while.
for step in 0..<300 {
    let t = CGFloat(step) / 12
    move(to: CGPoint(x: frame.width / 2 + cos(t) * frame.width * 0.4,
                     y: frame.height / 2 + sin(t * 1.3) * frame.height * 0.4))
}
usleep(1_500_000)
capture("5-end")
check("the whole sweep")
finish()

func finish() -> Never {
    for failure in failures {
        print("sweep: failed: \(failure)")
    }
    print(failures.isEmpty ? "sweep: finished" : "sweep: finished with \(failures.count) failed check(s)")
    exit(failures.isEmpty ? 0 : 1)
}

// MARK: - Work in progress while the pointer moves

func key(_ code: CGKeyCode, flags: CGEventFlags = []) {
    for down in [true, false] {
        guard let event = CGEvent(keyboardEventSource: nil, virtualKey: code, keyDown: down) else { continue }
        event.flags = flags
        event.post(tap: .cghidEventTap)
        usleep(12_000)
    }
}

func typeText(_ text: String) {
    for unit in text.utf16 {
        for down in [true, false] {
            guard let event = CGEvent(keyboardEventSource: nil, virtualKey: 0, keyDown: down) else { continue }
            var character = unit
            event.keyboardSetUnicodeString(stringLength: 1, unicodeString: &character)
            event.post(tap: .cghidEventTap)
            usleep(10_000)
        }
    }
}

func click(_ point: CGPoint) {
    glide(from: pointer(), to: point, steps: 16)
    post(.leftMouseDown, point)
    usleep(60_000)
    post(.leftMouseUp, point)
}

// Every command folds the field when it is sent, so a click on the mark opens it again.
// Escape on a folded, idle field hides the overlay; Option-Command-G brings it back open.
func openField() {
    guard let center = markCenters().first else {
        print("sweep: the overlay is hidden; showing it with the shortcut")
        key(5, flags: [.maskCommand, .maskAlternate])
        usleep(900_000)
        return
    }
    click(center)
    usleep(900_000)
}

func command(_ text: String) {
    openField()
    typeText(text)
    key(36)
    print("sweep: sent \"\(text)\"")
}

func wander(_ seconds: Double, around center: CGPoint? = nil, radius: CGFloat = 0) {
    let end = Date().addingTimeInterval(seconds)
    var step = 0.0
    while Date() < end {
        step += 1
        let t = CGFloat(step) / 9
        let point: CGPoint
        if let center {
            point = CGPoint(x: center.x + cos(t) * radius, y: max(inset, center.y + sin(t * 1.7) * radius * 0.6))
        } else {
            point = CGPoint(x: frame.width / 2 + cos(t) * frame.width * 0.45,
                            y: frame.height / 2 + sin(t * 1.3) * frame.height * 0.45)
        }
        move(to: CGPoint(x: min(frame.width - 2, max(2, point.x)), y: min(frame.height - 2, max(2, point.y))))
    }
}

func hoverMarks() {
    for center in markCenters() {
        glide(from: pointer(), to: center, steps: 12)
        usleep(400_000)
        for _ in 0..<15 {
            for offset in [-58, -52, -33, -29, 0, 29, 33, 52, 58] as [CGFloat] {
                move(to: CGPoint(x: center.x + offset, y: center.y))
            }
        }
    }
}

func dragMark(by offset: CGSize) {
    guard let grip = markCenters().first else { return }
    let drop = CGPoint(x: min(frame.width - 10, max(10, grip.x + offset.width)),
                       y: min(frame.height - 10, max(10, grip.y + offset.height)))
    glide(from: pointer(), to: grip, steps: 12)
    usleep(120_000)
    post(.leftMouseDown, grip)
    usleep(80_000)
    glide(from: grip, to: drop, steps: 50, type: .leftMouseDragged)
    post(.leftMouseUp, drop)
    usleep(400_000)
    if let landed = markCenters().first {
        print("sweep: dragged mark to \(Int(drop.x)),\(Int(drop.y)); it sits at \(Int(landed.x)),\(Int(landed.y))")
    }
}

func runTasks() {
    // An offline preview flies the worker pointer; move the real one and drag the mark meanwhile.
    command("/demo")
    usleep(1_000_000)
    wander(1.2)
    dragMark(by: CGSize(width: 220, height: 160))
    hoverMarks()
    dragMark(by: CGSize(width: -220, height: -160))
    wander(1.5)
    capture("t1-demo")
    check("pointer moves during the offline preview")
    describePanels("the offline preview")

    // A reply under the mark: hover it, skim its edges, rest on the dismiss corner.
    command("can you hear me")
    usleep(1_200_000)
    describePanels("a reply")
    if panels().isEmpty { print("sweep: no panel on screen after the reply") }
    let reply = markCenters().first ?? mark
    for row in stride(from: CGFloat(40), through: 220, by: 12) {
        glide(from: CGPoint(x: reply.x - 260, y: reply.y + row), to: CGPoint(x: reply.x + 260, y: reply.y + row), steps: 30)
    }
    wander(2, around: CGPoint(x: reply.x, y: reply.y + 90), radius: 200)
    capture("t2-reply")
    check("hovering a reply")

    // Two assistants at once. A finished extra assistant closes by itself a few seconds later,
    // but never under the pointer: skim both marks and the second panel, rest on the second
    // one past the delay, then leave it.
    let before = markCenters().first ?? mark
    command("in parallel can you hear me")
    usleep(1_500_000)
    describePanels("a second assistant")
    hoverMarks()
    let team = markCenters()
    if team.count > 1,
       let second = team.max(by: { distance($0, before) < distance($1, before) }),
       let first = team.min(by: { distance($0, before) < distance($1, before) }) {
        glide(from: pointer(), to: second, steps: 12)
        // Skim the whole second panel, its reply included, without leaving it.
        let near = { (rect: CGRect) in distance(CGPoint(x: rect.midX, y: rect.minY + 14 + 31), second) }
        if let panel = panels().min(by: { near($0) < near($1) }) {
            let radius = max(20, min(panel.width / 2, panel.height / 2 / 0.6) - 12)
            wander(3, around: CGPoint(x: panel.midX, y: panel.midY), radius: radius)
        }
        wander(10, around: CGPoint(x: second.x, y: second.y + 30), radius: 40)
        capture("t3-team")
        describePanels("ten seconds on the second assistant")
        check("two assistants")
        glide(from: pointer(), to: first, steps: 20)
        wander(6, around: CGPoint(x: first.x, y: first.y + 80), radius: 160)
        describePanels("leaving the second assistant")
    } else {
        print("sweep: no second assistant to rest on")
    }
    check("the second assistant closing by itself")

    // A native task that opens an app while the pointer moves.
    command("Open Calculator")
    wander(3)
    check("pointer moves while an app opens")
    command("where is the 7 button")
    wander(3)
    capture("t4-coaching")
    check("a coaching overlay")
    command("click 7")
    usleep(1_200_000)
    describePanels("a click that may need review")
    hoverMarks()
    if let center = markCenters().first {
        wander(2, around: CGPoint(x: center.x, y: center.y + 70), radius: 220)
    }
    capture("t5-review")
    check("a pending review")
    // The field folded when the command was sent, so the panel is no longer the key window.
    // A click on the review text under the mark makes it key without pressing anything.
    if let center = markCenters().first {
        click(CGPoint(x: center.x, y: center.y + 62))
        usleep(300_000)
    }
    key(53)  // Stops the task waiting for review.
    usleep(400_000)
    describePanels("stopping the review")

    // Listening without a microphone.
    openField()
    key(2, flags: .maskCommand)
    usleep(800_000)
    wander(2)
    hoverMarks()
    capture("t6-listening")
    check("listening switched on")
    openField()
    key(2, flags: .maskCommand)
    usleep(400_000)
    check("listening switched off")

    // A second preview, stopped while the pointer moves.
    command("/demo")
    usleep(1_400_000)
    wander(0.8)
    key(53)  // Stops the preview while the pointer moves.
    wander(1.5)
    describePanels("the task scenes")
    check("the task scenes")
}

// MARK: - The first-run window

func fail(_ message: String) {
    print("sweep: FAILED: \(message)")
    failures.append(message)
}

/// A window on screen as the window server lists it, front to back; Quartz bounds, top left origin.
struct ListedWindow {
    let id: Int
    let pid: pid_t
    let owner: String
    let name: String
    let layer: Int
    let alpha: Double
    let bounds: CGRect

    var text: String {
        "#\(id) \(owner) (pid \(pid)) \"\(name)\" layer \(layer) alpha \(alpha) at \(describe(bounds))"
    }
}

func listedWindows() -> [ListedWindow] {
    let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly], kCGNullWindowID) as? [[String: Any]] ?? []
    return list.compactMap { entry in
        guard let dict = entry[kCGWindowBounds as String] as? NSDictionary,
              let bounds = CGRect(dictionaryRepresentation: dict) else { return nil }
        return ListedWindow(id: entry[kCGWindowNumber as String] as? Int ?? 0,
                            pid: entry[kCGWindowOwnerPID as String] as? pid_t ?? 0,
                            owner: entry[kCGWindowOwnerName as String] as? String ?? "?",
                            name: entry[kCGWindowName as String] as? String ?? "",
                            layer: entry[kCGWindowLayer as String] as? Int ?? 0,
                            alpha: entry[kCGWindowAlpha as String] as? Double ?? 1,
                            bounds: bounds)
    }
}

func describe(_ rect: CGRect) -> String {
    "\(Int(rect.minX.rounded())),\(Int(rect.minY.rounded())) \(Int(rect.width.rounded()))x\(Int(rect.height.rounded()))"
}

/// The app's largest normal window: the first-run window when setup has not been finished.
func setupWindow() -> ListedWindow? {
    listedWindows().filter { $0.pid == pid && $0.layer == 0 && $0.bounds.width > 100 }
        .max { $0.bounds.width * $0.bounds.height < $1.bounds.width * $1.bounds.height }
}

/// The first-run window's frame and its display's visible area as the app last reported them (Cocoa coordinates).
/// The app reads the visible area when it changes, as when the Dock resizes for an app that opened; the sweep's
/// own copy is read once when it starts.
func reportedFrames() -> (frame: CGRect, visible: CGRect)? {
    guard let shots else { return nil }
    let text = ["app-errors.log", "app.log"].compactMap { try? String(contentsOfFile: "\(shots)/\($0)", encoding: .utf8) }
        .joined(separator: "\n")
    let pattern = #"window "Airglide Permissions".*frame (-?\d+),(-?\d+) (\d+)x(\d+), visible area (-?\d+),(-?\d+) (\d+)x(\d+)"#
    guard let regex = try? NSRegularExpression(pattern: pattern) else { return nil }
    var last: (CGRect, CGRect)?
    for line in text.split(separator: "\n") {
        let line = String(line)
        guard let match = regex.firstMatch(in: line, range: NSRange(line.startIndex..., in: line)), match.numberOfRanges == 9 else { continue }
        let numbers = (1...8).compactMap { Range(match.range(at: $0), in: line).flatMap { Double(line[$0]) } }
        guard numbers.count == 8 else { continue }
        last = (CGRect(x: numbers[0], y: numbers[1], width: numbers[2], height: numbers[3]),
                CGRect(x: numbers[4], y: numbers[5], width: numbers[6], height: numbers[7]))
    }
    return last
}

/// Whether the first-run window lies inside the visible area: by the app's latest report when there is one,
/// otherwise by the window server's bounds against the sweep's own copy of the visible area.
func windowInside(_ listed: ListedWindow) -> Bool {
    if let reported = reportedFrames() {
        print("sweep: the app reports the window at \(describe(reported.frame)) in a visible area of \(describe(reported.visible)) (Cocoa)")
        return reported.visible.insetBy(dx: -0.5, dy: -0.5).contains(reported.frame)
    }
    return visibleQuartz.insetBy(dx: -0.5, dy: -0.5).contains(listed.bounds)
}

/// The display's visible area (without menu bar and Dock) in Quartz coordinates.
var visibleQuartz: CGRect {
    CGRect(x: visible.minX - frame.minX, y: frame.maxY - visible.maxY, width: visible.width, height: visible.height)
}

func axValue(_ element: AXUIElement, _ attribute: String) -> CFTypeRef? {
    var value: CFTypeRef?
    return AXUIElementCopyAttributeValue(element, attribute as CFString, &value) == .success ? value : nil
}

func axElement(_ value: CFTypeRef?) -> AXUIElement? {
    guard let value, CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
    return (value as! AXUIElement)
}

func axString(_ element: AXUIElement, _ attribute: String) -> String? {
    axValue(element, attribute) as? String
}

func axBool(_ element: AXUIElement, _ attribute: String) -> String {
    guard let value = axValue(element, attribute) else { return "unknown" }
    return (value as? Bool).map { $0 ? "true" : "false" } ?? "unknown"
}

func axFrame(_ element: AXUIElement) -> CGRect? {
    guard let position = axValue(element, kAXPositionAttribute), let size = axValue(element, kAXSizeAttribute),
          CFGetTypeID(position) == AXValueGetTypeID(), CFGetTypeID(size) == AXValueGetTypeID() else { return nil }
    var point = CGPoint.zero
    var extent = CGSize.zero
    _ = AXValueGetValue(position as! AXValue, .cgPoint, &point)
    _ = AXValueGetValue(size as! AXValue, .cgSize, &extent)
    return CGRect(origin: point, size: extent)
}

func axChildren(_ element: AXUIElement) -> [AXUIElement] {
    (axValue(element, kAXChildrenAttribute) as? [AXUIElement]) ?? []
}

/// Everything an element says about itself in words.
func axText(_ element: AXUIElement) -> String {
    [kAXTitleAttribute, kAXDescriptionAttribute, kAXValueAttribute].compactMap { axString(element, $0) }
        .joined(separator: " ")
}

/// The first element under `root`, breadth first, that matches; its ancestors come with it, nearest last.
func axFind(_ root: AXUIElement, _ match: (AXUIElement) -> Bool) -> (element: AXUIElement, ancestors: [AXUIElement])? {
    var queue: [(AXUIElement, [AXUIElement])] = [(root, [])]
    var index = 0
    while index < queue.count && index < 4000 {
        let (element, ancestors) = queue[index]
        index += 1
        if match(element) { return (element, ancestors) }
        for child in axChildren(element) { queue.append((child, ancestors + [element])) }
    }
    return nil
}

func axSetupWindow(_ listed: ListedWindow) -> AXUIElement? {
    let windows = (axValue(application, kAXWindowsAttribute) as? [AXUIElement]) ?? []
    return windows.first { window in
        guard let frame = axFrame(window) else { return false }
        return abs(frame.minX - listed.bounds.minX) < 2 && abs(frame.minY - listed.bounds.minY) < 2
    } ?? windows.first
}

/// Whether the app is in front and the first-run window has the keyboard, as its traffic lights show it.
func isKey(_ window: AXUIElement?) -> Bool {
    guard let window, axBool(application, kAXFrontmostAttribute) == "true",
          let focused = axElement(axValue(application, kAXFocusedWindowAttribute)) else { return false }
    return CFEqual(focused, window)
}

func reportKeyState(_ stage: String, _ window: AXUIElement?) {
    RunLoop.current.run(until: Date(timeIntervalSinceNow: 0.05))
    let running = NSRunningApplication(processIdentifier: pid)
    let front = NSWorkspace.shared.frontmostApplication
    let started = Date()
    let windows = (axValue(application, kAXWindowsAttribute) as? [AXUIElement])?.count
    let latency = Int(Date().timeIntervalSince(started) * 1000)
    let focused = axElement(axValue(application, kAXFocusedWindowAttribute)).flatMap { axString($0, kAXTitleAttribute) }
    let main = axElement(axValue(application, kAXMainWindowAttribute)).flatMap { axString($0, kAXTitleAttribute) }
    let frontName = front?.localizedName ?? "?"
    let frontPid = front?.processIdentifier ?? 0
    let windowMain = window.map { axBool($0, kAXMainAttribute) } ?? "unknown"
    let windowFocused = window.map { axBool($0, kAXFocusedAttribute) } ?? "unknown"
    let count = windows.map { String($0) } ?? "no"
    let parts: [String] = [
        "sweep: first-run window \(stage): app frontmost (AX) \(axBool(application, kAXFrontmostAttribute))",
        "app active (Workspace) \(running?.isActive ?? false)",
        "front app \(frontName) (pid \(frontPid))",
        "focused window \"\(focused ?? "none")\"",
        "main window \"\(main ?? "none")\"",
        "window main \(windowMain)",
        "window focused \(windowFocused)",
        "the app answered AX in \(latency) ms with \(count) window(s)"
    ]
    print(parts.joined(separator: ", "))
}

/// What the window server and the accessibility hit test put under a point.
func reportHits(_ point: CGPoint) {
    let stack = listedWindows().filter { $0.bounds.contains(point) }
    print("sweep: windows under \(Int(point.x)),\(Int(point.y)), front first: "
          + (stack.prefix(4).map(\.text).joined(separator: " | ")))
    var hit: AXUIElement?
    let result = AXUIElementCopyElementAtPosition(AXUIElementCreateSystemWide(), Float(point.x), Float(point.y), &hit)
    if let hit {
        var owner: pid_t = 0
        _ = AXUIElementGetPid(hit, &owner)
        print("sweep: accessibility hit at \(Int(point.x)),\(Int(point.y)): pid \(owner)\(owner == pid ? " (the app)" : ""), "
              + "role \(axString(hit, kAXRoleAttribute) ?? "?"), \"\(axText(hit).prefix(80))\"")
    } else {
        print("sweep: accessibility hit at \(Int(point.x)),\(Int(point.y)): none (error \(result.rawValue))")
    }
}

func captureWindow(_ id: Int, _ name: String) -> Data? {
    guard let shots else { return nil }
    let path = "\(shots)/\(name).png"
    let task = Process()
    task.executableURL = URL(fileURLWithPath: "/usr/sbin/screencapture")
    task.arguments = ["-x", "-o", "-l\(id)", path]
    try? task.run()
    task.waitUntilExit()
    return FileManager.default.contents(atPath: path)
}

/// The walkthrough's lines are on screen only while it is open.
func walkthroughOpen(_ window: AXUIElement) -> Bool {
    axFind(window) { axText($0).contains("⌥⌘G") } != nil
}

func walkthroughControl(_ window: AXUIElement) -> (element: AXUIElement, ancestors: [AXUIElement])? {
    axFind(window) { axText($0).contains("Quick walkthrough") }
}

/// Where to click the walkthrough control: the middle of the element the accessibility tree gives for it.
/// Its left part can lie in the window's padding, outside what is drawn.
func walkthroughPoint(_ control: (element: AXUIElement, ancestors: [AXUIElement])) -> CGPoint? {
    guard let box = axFrame(control.element), box.width > 0, box.height > 0 else { return nil }
    return CGPoint(x: box.midX, y: box.midY)
}

/// The part of the window where the control can be seen: inside its scroll area if it sits in one, and on the display.
func shownArea(_ ancestors: [AXUIElement], window: ListedWindow) -> CGRect {
    var area = window.bounds.intersection(CGRect(origin: .zero, size: frame.size))
    if let scroll = ancestors.last(where: { axString($0, kAXRoleAttribute) == kAXScrollAreaRole }),
       let box = axFrame(scroll) {
        area = area.intersection(box)
    }
    return area
}

func scroll(at point: CGPoint, lines: Int32) {
    move(to: point)
    for _ in 0..<6 {
        guard let event = CGEvent(scrollWheelEvent2Source: nil, units: .line, wheelCount: 1,
                                  wheel1: lines, wheel2: 0, wheel3: 0) else { return }
        event.location = point
        event.post(tap: .cghidEventTap)
        usleep(40_000)
    }
    usleep(400_000)
}

/// The first-run window: where it opened, whether it has the keyboard, what is under its controls,
/// and whether one posted click on the walkthrough opens it.
func checkSetupWindow() {
    var listed = setupWindow()
    for _ in 0..<20 where listed == nil {
        usleep(250_000)
        listed = setupWindow()
    }
    capture("setup-1-opened")
    guard let window = listed else {
        fail("the first-run window did not open")
        return
    }
    print("sweep: first-run window \(window.text)")
    print("sweep: visible area \(describe(visibleQuartz)) (Quartz), \(describe(visible)) (Cocoa); display \(describe(frame))")
    let inside = windowInside(window)
    print("sweep: first-run window inside the visible area: \(inside)")
    if !inside { fail("the first-run window at \(describe(window.bounds)) is not inside the visible area \(describe(visibleQuartz))") }
    _ = captureWindow(window.id, "setup-1-window")

    guard AXIsProcessTrusted() else {
        fail("the sweep is not trusted for accessibility, so it can't find the first-run window's controls")
        return
    }
    let element = axSetupWindow(window)
    var key = isKey(element)
    for _ in 0..<8 where !key {
        usleep(250_000)
        key = isKey(element)
    }
    reportKeyState("when it opened", element)
    if !key && mode == "setup-only" {
        fail("the first-run window is not the key window of the front app after it opened")
    } else if !key {
        // macOS may take the keyboard back from an app started straight from a shell, which a person never does.
        print("sweep: the first-run window is not key; the app was started from the shell, not through Launch Services")
    }
    guard let element else {
        fail("the first-run window is not in the accessibility tree")
        return
    }
    var buttons: [String] = []
    _ = axFind(element) { node in
        if axString(node, kAXRoleAttribute) == kAXButtonRole {
            buttons.append("\"\(axText(node).prefix(40))\" at \(axFrame(node).map(describe) ?? "?")")
        }
        return false
    }
    print("sweep: buttons in the first-run window: \(buttons.prefix(16).joined(separator: ", "))")

    var found = walkthroughControl(element)
    if found == nil, let area = axFind(element, { axString($0, kAXRoleAttribute) == kAXScrollAreaRole })?.element,
       let box = axFrame(area) {
        print("sweep: the walkthrough control is not in the accessibility tree; scrolling the window's scroll area")
        for lines in [Int32(-10), 10] where found == nil {
            scroll(at: CGPoint(x: box.midX, y: box.midY), lines: lines)
            found = walkthroughControl(element)
        }
    }
    guard var control = found else {
        fail("the walkthrough control is not in the first-run window's accessibility tree")
        return
    }
    let role = axString(control.element, kAXRoleAttribute) ?? "?"
    let place = axFrame(control.element).map(describe) ?? "?"
    let inScroll = control.ancestors.contains { axString($0, kAXRoleAttribute) == kAXScrollAreaRole }
    print("sweep: walkthrough control: role \(role), at \(place), in a scroll area: \(inScroll)")
    if walkthroughOpen(element) { fail("the walkthrough was open before the click") }

    // Bring the control into view first if it sits below the fold of a scroll area. Scrolling is not a click.
    for lines in [Int32(-10), 10] {
        guard let point = walkthroughPoint(control),
              !shownArea(control.ancestors, window: window).insetBy(dx: 2, dy: 2).contains(point) else { break }
        print("sweep: the walkthrough control at \(Int(point.x)),\(Int(point.y)) is out of view; scrolling \(lines < 0 ? "down" : "up")")
        let over = shownArea(control.ancestors, window: window)
        scroll(at: CGPoint(x: over.midX, y: over.midY), lines: lines)
        if let again = walkthroughControl(element) { control = again }
    }
    guard let point = walkthroughPoint(control),
          shownArea(control.ancestors, window: window).insetBy(dx: 1, dy: 1).contains(point) else {
        fail("the walkthrough control can't be brought into view")
        return
    }
    // As on a Mac where another app is in front: the click below is the one that brings the window forward.
    if !bringAnotherAppForward(element) {
        fail("another app could not be put in front before the first click on the walkthrough")
    }
    reportHits(point)
    let before = captureWindow(window.id, "setup-2-window-before-click")
    glide(from: pointer(), to: point, steps: 16)
    usleep(150_000)
    post(.leftMouseDown, point)
    usleep(60_000)
    post(.leftMouseUp, point)
    print("sweep: one click on the walkthrough control at \(Int(point.x)),\(Int(point.y))")
    usleep(1_000_000)
    move(to: CGPoint(x: point.x, y: max(2, point.y - 40)))
    usleep(300_000)
    capture("setup-3-after-one-click")
    let after = setupWindow()
    let changed = after.flatMap { captureWindow($0.id, "setup-3-window") } != before
    let opened = walkthroughOpen(element)
    let now = after.map { describe($0.bounds) } ?? "gone"
    print("sweep: after one click: walkthrough open \(opened), window image changed \(changed), window \(now) (was \(describe(window.bounds)))")
    reportKeyState("after one click", element)
    if let after, !windowInside(after) {
        fail("after the click the first-run window at \(describe(after.bounds)) is not inside the visible area")
    }
    if !opened {
        fail("one click on the walkthrough control did not open it")
        // A second click tells a first click that only brought the window forward from clicks that never arrive.
        post(.leftMouseDown, point)
        usleep(60_000)
        post(.leftMouseUp, point)
        usleep(1_000_000)
        capture("setup-3b-after-a-second-click")
        print("sweep: after a second click: walkthrough open \(walkthroughOpen(element))")
        reportKeyState("after a second click", element)
    }
    checkSwitchIgnoresActivatingClick(element, window: window)
    if mode == "setup-only" { checkButtonClick(element) }
}

/// Puts another app in front, as when the person switches to it: Calculator, opened through Launch Services with
/// its window minimised so nothing covers the first-run window. A click on the wallpaper would not do: macOS can
/// move every window aside to show the desktop. Waits until the first-run window has lost the keyboard, then
/// watches that Airglide leaves the front to the other app for 2.5 seconds.
/// True when the next click on the window is the one that brings it forward.
func bringAnotherAppForward(_ window: AXUIElement) -> Bool {
    guard let listed = setupWindow() else { return false }
    let task = Process()
    task.executableURL = URL(fileURLWithPath: "/usr/bin/open")
    task.arguments = ["-a", "Calculator"]
    try? task.run()
    task.waitUntilExit()
    var lost = false
    for _ in 0..<15 where !lost {
        usleep(200_000)
        lost = !isKey(window)
    }
    if let calculator = NSRunningApplication.runningApplications(withBundleIdentifier: "com.apple.calculator").first {
        let app = AXUIElementCreateApplication(calculator.processIdentifier)
        for other in (axValue(app, kAXWindowsAttribute) as? [AXUIElement]) ?? [] {
            _ = AXUIElementSetAttributeValue(other, kAXMinimizedAttribute as CFString, kCFBooleanTrue)
        }
    }
    usleep(800_000)
    var kept = lost
    for _ in 0..<10 where kept {
        usleep(250_000)
        kept = !isKey(window) && axBool(application, kAXFrontmostAttribute) != "true"
    }
    // Still on screen where it was: listed by the window server, at the same left edge and width. Its height may
    // follow a visible area that changed when the Dock resized; macOS moving windows aside removes it from the list.
    let now = setupWindow()
    let shown = now.map { abs($0.bounds.minX - listed.bounds.minX) < 2 && abs($0.bounds.width - listed.bounds.width) < 2
        && $0.bounds.intersection(listed.bounds).height >= listed.bounds.height * 0.9 } ?? false
    if let now, now.bounds != listed.bounds {
        print("sweep: the window resized itself from \(describe(listed.bounds)) to \(describe(now.bounds))")
    }
    RunLoop.current.run(until: Date(timeIntervalSinceNow: 0.05))
    let front = NSWorkspace.shared.frontmostApplication?.localizedName ?? "?"
    print("sweep: Calculator opened and minimised: front app \(front), the window lost the keyboard \(lost), "
          + "Airglide left the front to it for 2.5 s \(kept), the window still on screen where it was \(shown)")
    if lost && !kept { fail("Airglide took the front back after another app was brought forward") }
    if !shown { fail("the first-run window is no longer on screen where it was after another app came forward") }
    return lost && kept && shown
}

/// One click on "Run desktop actions without asking each time" while another app is in front must not change it:
/// that click only brings the window forward.
func checkSwitchIgnoresActivatingClick(_ window: AXUIElement, window listed: ListedWindow) {
    guard let found = axFind(window, { axString($0, kAXRoleAttribute) == kAXCheckBoxRole && axText($0).contains("without asking") }),
          let box = axFrame(found.element) else {
        fail("the Run desktop actions without asking each time checkbox is not in the first-run window")
        return
    }
    let shown = shownArea(found.ancestors, window: listed).intersection(box)
    guard !shown.isNull, shown.width >= 4, shown.height >= 4 else {
        fail("the checkbox at \(describe(box)) is out of view")
        return
    }
    let before = (axValue(found.element, kAXValueAttribute) as? NSNumber)?.intValue
    guard bringAnotherAppForward(window) else {
        fail("another app could not be put in front, so the checkbox was not clicked")
        return
    }
    // The box itself, at the start of the control, where a person aims.
    let point = CGPoint(x: shown.minX + min(8, shown.width / 2), y: shown.midY)
    reportHits(point)
    glide(from: pointer(), to: point, steps: 16)
    usleep(150_000)
    post(.leftMouseDown, point)
    usleep(60_000)
    post(.leftMouseUp, point)
    usleep(1_000_000)
    capture("setup-4-after-one-click-on-the-checkbox")
    let after = (axValue(found.element, kAXValueAttribute) as? NSNumber)?.intValue
    print("sweep: checkbox before \(before.map(String.init) ?? "?"), after one click while another app was in front \(after.map(String.init) ?? "?")")
    reportKeyState("after the click on the checkbox", window)
    if before == nil || before != after {
        fail("one click on Run desktop actions without asking each time, while another app was in front, changed it")
    }
}

/// One click on the findings' Manage Models… button, a plain button of the same kind as the Enable buttons, whose
/// effect can't be missed and raises no system prompt: the first-run window closes and Settings opens.
func checkButtonClick(_ window: AXUIElement) {
    let title = "Manage Models"
    let find = { axFind(window, { axString($0, kAXRoleAttribute) == kAXButtonRole && axText($0).hasPrefix(title) }) }
    guard var found = find(), var box = axFrame(found.element) else {
        fail("there is no \(title)… button in the first-run window")
        return
    }
    // The findings sit at the top of the region the walkthrough check scrolled down: scroll back up first.
    if let listed = setupWindow(), !shownArea(found.ancestors, window: listed).insetBy(dx: 2, dy: 2).intersects(box) {
        let over = shownArea(found.ancestors, window: listed)
        print("sweep: \(title)… at \(describe(box)) is out of view; scrolling up")
        scroll(at: CGPoint(x: over.midX, y: over.midY), lines: 10)
        scroll(at: CGPoint(x: over.midX, y: over.midY), lines: 10)
        if let again = find(), let frame = axFrame(again.element) {
            found = again
            box = frame
        }
    }
    let shown = box.intersection(visibleQuartz)
    guard !shown.isNull, shown.width >= 4, shown.height >= 4 else {
        fail("\(title)… at \(describe(box)) is not on screen")
        return
    }
    let point = CGPoint(x: shown.midX, y: shown.midY)
    print("sweep: \(title)… at \(describe(box)); clicking \(Int(point.x)),\(Int(point.y))")
    if !bringAnotherAppForward(window) {
        fail("another app could not be put in front before the click on \(title)…")
    }
    reportHits(point)
    glide(from: pointer(), to: point, steps: 16)
    usleep(150_000)
    post(.leftMouseDown, point)
    usleep(60_000)
    post(.leftMouseUp, point)
    usleep(1_500_000)
    capture("setup-5-after-one-click-on-manage-models")
    let names = listedWindows().filter { $0.pid == pid && $0.layer == 0 }.map { "\"\($0.name)\"" }
    print("sweep: after one click on \(title)…, the app's windows: \(names.joined(separator: ", "))")
    if names.contains("\"Airglide Permissions\"") || !names.contains("\"Airglide Settings\"") {
        fail("one click on \(title)… on a window without the keyboard did not close setup and open Settings")
    }
}

// MARK: - Opening apps again in one session

/// A request typed in the command field as a person types it: one key down and up for each character, from the
/// hardware state, 30 ms apart. The field is read back before Return; when the keys did not land, its value is set
/// through accessibility. False when the request could not be typed.
func typeRequest(_ text: String) -> Bool {
    openField()
    let source = CGEventSource(stateID: .hidSystemState)
    for unit in text.utf16 {
        for down in [true, false] {
            guard let event = CGEvent(keyboardEventSource: source, virtualKey: 0, keyDown: down) else { continue }
            var character = unit
            event.keyboardSetUnicodeString(stringLength: 1, unicodeString: &character)
            event.post(tap: .cghidEventTap)
            usleep(30_000)
        }
    }
    usleep(300_000)
    let field = axFind(application) { axString($0, kAXRoleAttribute) == kAXTextFieldRole }?.element
    var typed = field.flatMap { axString($0, kAXValueAttribute) } ?? ""
    if !typed.contains(text), let field {
        _ = AXUIElementSetAttributeValue(field, kAXValueAttribute as CFString, text as CFString)
        usleep(300_000)
        typed = axString(field, kAXValueAttribute) ?? ""
    }
    print("sweep: the command field holds \"\(typed)\"\(field == nil ? " (no text field found)" : "")")
    guard typed.contains(text) else { return false }
    key(36)
    return true
}

/// Waits, checking every quarter second that the app is still running. False as soon as it is gone.
func staysAlive(for seconds: Double, until done: () -> Bool = { false }) -> Bool {
    let end = Date().addingTimeInterval(seconds)
    while Date() < end {
        guard alive() else { return false }
        if done() { return true }
        usleep(250_000)
    }
    return alive()
}

func frontApp() -> String {
    RunLoop.current.run(until: Date(timeIntervalSinceNow: 0.05))
    return NSWorkspace.shared.frontmostApplication?.localizedName ?? "?"
}

/// The words an app shows, as its accessibility elements give them.
func shownTexts(of element: AXUIElement, limit: Int = 8) -> [String] {
    var found: [String] = []
    _ = axFind(element) { node in
        if found.count < limit, axString(node, kAXRoleAttribute) == kAXStaticTextRole,
           let value = axString(node, kAXValueAttribute), !value.isEmpty {
            found.append("\"\(value.prefix(80))\"")
        }
        return false
    }
    return found
}

func calculatorDisplay() -> String {
    guard let calculator = NSRunningApplication.runningApplications(withBundleIdentifier: "com.apple.calculator").first else {
        return "Calculator is not running"
    }
    let texts = shownTexts(of: AXUIElementCreateApplication(calculator.processIdentifier), limit: 4)
    return texts.isEmpty ? "nothing readable" : texts.joined(separator: " ")
}

/// Copies the app's new crash reports into the sweep record and prints the start of each.
func keepCrashReports(since start: Date) {
    let folder = URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Logs/DiagnosticReports")
    for _ in 0..<20 {
        let files = (try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: [.contentModificationDateKey])) ?? []
        let reports = files.filter { file in
            let changed = (try? file.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast
            return file.lastPathComponent.hasPrefix("Airglide") && changed >= start
        }
        if !reports.isEmpty {
            for report in reports {
                if let shots {
                    try? FileManager.default.copyItem(at: report, to: URL(fileURLWithPath: shots).appendingPathComponent(report.lastPathComponent))
                }
                print("sweep: crash report \(report.lastPathComponent), first 40 lines:")
                let text = (try? String(contentsOf: report, encoding: .utf8)) ?? ""
                for line in text.split(separator: "\n", omittingEmptySubsequences: false).prefix(40) {
                    print("    \(line)")
                }
            }
            return
        }
        usleep(500_000)
    }
    print("sweep: no crash report from Airglide appeared within 10 seconds")
}

func died(after request: String, since start: Date) -> Never {
    fail("Airglide died after \u{201C}\(request)\u{201D}")
    keepCrashReports(since: start)
    finish()
}

/// The requests that crashed builds made with the Command Line Tools on a Mac: opening an app that is already
/// running, or opening apps again in the same session. Each is typed in the command field; the app must stay up.
/// Last, with Calculator quit, a sum after its launch must show in Calculator and in Airglide.
func runOpenAgain() {
    let start = Date()
    let steps: [(request: String, seconds: Double)] = [
        ("open calculator", 6), ("press 7", 3), ("can you hear me", 3),
        ("open safari and mail", 8), ("open calculator", 6), ("can you hear me", 3)
    ]
    var previous = "launch"
    for step in steps {
        guard alive() else { died(after: previous, since: start) }
        guard typeRequest(step.request) else {
            fail("could not type the request \u{201C}\(step.request)\u{201D}")
            previous = step.request
            continue
        }
        print("sweep: sent \"\(step.request)\"")
        let calculatorInFront = { frontApp() == "Calculator" }
        let up = step.request == "open calculator"
            ? staysAlive(for: step.seconds, until: calculatorInFront) && staysAlive(for: 1)
            : staysAlive(for: step.seconds)
        let texts = up ? shownTexts(of: application).joined(separator: " ") : "none"
        var line = "sweep: after \"\(step.request)\": Airglide running \(alive()), front app \(frontApp()), Airglide shows \(texts)"
        if step.request == "press 7" { line += ", Calculator shows \(calculatorDisplay())" }
        if step.request == "can you hear me" { line += ", reply read \(texts.contains("I can read your message"))" }
        print(line)
        guard up else { died(after: step.request, since: start) }
        previous = step.request
    }

    // Two steps in one request, the first launching Calculator: the sum waits for that launch and must finish with it.
    let sum = "open calculator and add 2 and 2"
    guard alive() else { died(after: previous, since: start) }
    quitCalculator()
    guard typeRequest(sum) else { return fail("could not type the request \u{201C}\(sum)\u{201D}") }
    print("sweep: sent \"\(sum)\"")
    let answer = "2 plus 2 is 4"
    let answered = { shownTexts(of: application, limit: 20).joined(separator: " ").contains(answer) }
    let up = staysAlive(for: 12, until: { answered() && calculatorShows("4") }) && staysAlive(for: 1)
    let texts = up ? shownTexts(of: application, limit: 20).joined(separator: " ") : "none"
    let display = calculatorDisplay()
    print("sweep: after \"\(sum)\": Airglide running \(alive()), front app \(frontApp()), Airglide shows \(texts), " +
          "Calculator shows \(display)")
    guard up else { died(after: sum, since: start) }
    if !texts.contains(answer) || !calculatorShows("4") {
        fail("after \u{201C}\(sum)\u{201D} Airglide showed \(texts.isEmpty ? "nothing readable" : texts) and Calculator showed \(display)")
    }
}

/// Quits Calculator and waits up to five seconds for it to go, so the next request launches it afresh.
func quitCalculator() {
    func running() -> [NSRunningApplication] {
        NSRunningApplication.runningApplications(withBundleIdentifier: "com.apple.calculator").filter { !$0.isTerminated }
    }
    running().forEach { $0.terminate() }
    let end = Date().addingTimeInterval(5)
    while Date() < end, !running().isEmpty {
        RunLoop.current.run(until: Date(timeIntervalSinceNow: 0.25))
    }
    running().forEach { $0.forceTerminate() }
    RunLoop.current.run(until: Date(timeIntervalSinceNow: 0.5))
    print("sweep: Calculator quit: \(running().isEmpty)")
}

/// True when one of the texts Calculator shows is the value, leaving out spaces and the direction marks it adds.
func calculatorShows(_ value: String) -> Bool {
    guard let calculator = NSRunningApplication.runningApplications(withBundleIdentifier: "com.apple.calculator").first else {
        return false
    }
    return axFind(AXUIElementCreateApplication(calculator.processIdentifier)) { node in
        guard axString(node, kAXRoleAttribute) == kAXStaticTextRole, let text = axString(node, kAXValueAttribute) else { return false }
        let bare = text.unicodeScalars.filter {
            !CharacterSet.whitespacesAndNewlines.contains($0) && $0.properties.generalCategory != .format
        }
        return String(String.UnicodeScalarView(bare)) == value
    } != nil
}

// MARK: - Keys that land in an app opened again, in one session

/// Airglide's own words on screen, as Accessibility gives them.
func airglideTexts() -> [String] {
    var found: [String] = []
    _ = axFind(application) { node in
        if axString(node, kAXRoleAttribute) == kAXStaticTextRole, let value = axString(node, kAXValueAttribute), !value.isEmpty {
            found.append(value)
        }
        return false
    }
    return found
}

/// Waits until Airglide shows one of the texts, for no longer than `seconds`. Returns what it shows then.
func waitForReply(_ endings: [String], seconds: Double = 12) -> String {
    let end = Date().addingTimeInterval(seconds)
    var shown: [String] = []
    while Date() < end, alive() {
        shown = airglideTexts()
        if shown.contains(where: { text in endings.contains { text.contains($0) } }) { break }
        usleep(250_000)
    }
    return shown.map { "\"\($0.prefix(100))\"" }.joined(separator: " ")
}

/// What a reply that is not a press says, for a failed step: a reply that could not tell fails as surely as one that
/// saw nothing happen.
func notPressed(_ shown: String) -> String {
    if shown.contains("Couldn’t check") || shown.contains("Couldn’t tell") { return "Airglide could not tell whether it landed" }
    if shown.contains(", but ") { return "Airglide saw it not land" }
    return "Airglide did not say it pressed it"
}

/// How much of the app's output the sweep has printed. Top-level values here are set only when the sweep reaches
/// them, after the scenarios run, so this one lives in a type.
enum AppLog {
    static var offset = 0
}

/// The app's key report lines written since the last call, printed under the step that caused them.
func printKeyReport() {
    guard let shots, let data = FileManager.default.contents(atPath: "\(shots)/app.log"), data.count > AppLog.offset else { return }
    let text = String(decoding: data.subdata(in: AppLog.offset..<data.count), as: UTF8.self)
    AppLog.offset = data.count
    for line in text.split(separator: "\n") where line.contains("key report:") {
        print("    \(line.prefix(1400))")
    }
}

/// The first element under `root`, depth first in the order the app gives its children, that matches, looking no
/// deeper than `depth` and inside no element that `skip` rejects.
func axFirst(_ root: AXUIElement, depth: Int = 12, skip: (AXUIElement) -> Bool = { _ in false },
             _ match: (AXUIElement) -> Bool) -> (element: AXUIElement, ancestors: [AXUIElement])? {
    var stack: [(AXUIElement, [AXUIElement])] = [(root, [])]
    var visited = 0
    while let entry = stack.popLast(), visited < 3000 {
        let (element, ancestors) = entry
        visited += 1
        if match(element) { return (element, ancestors) }
        guard ancestors.count < depth, !skip(element) else { continue }
        // The first child comes off the stack first.
        for child in axChildren(element).reversed() { stack.append((child, ancestors + [element])) }
    }
    return nil
}

var safariBundle: String { "com.apple.Safari" }

func running(_ bundle: String) -> NSRunningApplication? {
    NSRunningApplication.runningApplications(withBundleIdentifier: bundle).first
}

/// Quits the app and waits until it is gone, forcing it after ten seconds.
func quit(_ bundle: String) {
    guard let app = running(bundle) else { return }
    let appPid = app.processIdentifier
    app.terminate()
    let end = Date().addingTimeInterval(10)
    while kill(appPid, 0) == 0 && Date() < end { RunLoop.current.run(until: Date(timeIntervalSinceNow: 0.2)) }
    if kill(appPid, 0) == 0 {
        app.forceTerminate()
        RunLoop.current.run(until: Date(timeIntervalSinceNow: 1))
    }
}

func openFile(_ path: String, in appName: String) {
    let task = Process()
    task.executableURL = URL(fileURLWithPath: "/usr/bin/open")
    task.arguments = ["-a", appName] + (path.isEmpty ? [] : [path])
    try? task.run()
    task.waitUntilExit()
}

/// A page of a few hundred lines, so a page down always has somewhere to go.
func writeLongPage() -> String {
    let path = (NSTemporaryDirectory() as NSString).appendingPathComponent("airglide-long-page.html")
    var lines = ["<!doctype html>", "<html><head><meta charset=\"utf-8\"><title>Long page</title></head><body>",
                 "<h1>Long page</h1>"]
    for number in 1...400 {
        lines.append("<p>Line \(number): a long page for the keys Airglide sends, so that a page down always has somewhere to go.</p>")
    }
    lines.append("</body></html>")
    try? lines.joined(separator: "\n").write(toFile: path, atomically: true, encoding: .utf8)
    return path
}

/// What Safari's focused window shows over Accessibility: its windows, title and tabs, and where its page is scrolled.
struct SafariState {
    var windows = 0
    var title = ""
    var tabs: Int?
    var scrollBar: Double?
    var firstLineY: CGFloat?

    var tabsText: String { tabs.map(String.init) ?? "none shown" }
}

func safariState() -> SafariState? {
    guard let safari = running(safariBundle) else { return nil }
    let app = AXUIElementCreateApplication(safari.processIdentifier)
    _ = AXUIElementSetMessagingTimeout(app, 3)
    let windows = (axValue(app, kAXWindowsAttribute) as? [AXUIElement]) ?? []
    guard let window = axElement(axValue(app, kAXFocusedWindowAttribute)) ?? windows.first else { return nil }
    var state = SafariState(windows: windows.count, title: axString(window, kAXTitleAttribute) ?? "")
    // The tab bar is among the window's own controls, never inside the page.
    let isPage = { (element: AXUIElement) in axString(element, kAXRoleAttribute) == "AXWebArea" }
    if let bar = axFirst(window, depth: 6, skip: isPage, { axString($0, kAXRoleAttribute) == kAXTabGroupRole })?.element {
        state.tabs = axChildren(bar).filter { axString($0, kAXRoleAttribute) == kAXRadioButtonRole }.count
    }
    if let page = axFirst(window, skip: isPage, isPage) {
        if let area = page.ancestors.last(where: { axString($0, kAXRoleAttribute) == kAXScrollAreaRole }),
           let scrollBar = axElement(axValue(area, kAXVerticalScrollBarAttribute)) {
            state.scrollBar = (axValue(scrollBar, kAXValueAttribute) as? NSNumber)?.doubleValue
        }
        if let line = axFirst(page.element, { axString($0, kAXValueAttribute)?.hasPrefix("Line 1:") == true })?.element {
            state.firstLineY = axFrame(line)?.minY
        }
    }
    return state
}

func describe(_ state: SafariState?) -> String {
    guard let state else { return "Safari could not be read" }
    return "\(state.windows) window(s), title \"\(state.title)\", tabs \(state.tabsText), scroll bar "
        + (state.scrollBar.map { String(format: "%.3f", $0) } ?? "unread") + ", first line at y "
        + (state.firstLineY.map { String(Int($0)) } ?? "unread")
}

/// Whether the page moved between two readings: the scroll bar went down, or the first line went up.
func pageMoved(from before: SafariState?, to after: SafariState?) -> Bool? {
    guard let before, let after else { return nil }
    var signals: [Bool] = []
    if let start = before.scrollBar, let end = after.scrollBar { signals.append(end > start + 0.001) }
    if let start = before.firstLineY, let end = after.firstLineY { signals.append(end < start - 40) }
    return signals.isEmpty ? nil : signals.contains(true)
}

/// Safari's front window as the window server draws it, saved in the sweep record.
func safariWindowImage(_ name: String) -> Data? {
    guard let safari = running(safariBundle),
          let window = listedWindows().filter({ $0.pid == safari.processIdentifier && $0.layer == 0 })
            .max(by: { $0.bounds.width * $0.bounds.height < $1.bounds.width * $1.bounds.height }) else { return nil }
    return captureWindow(window.id, name)
}

/// Whether a tab or window opened between two readings, or the window's title changed as it does for a new tab.
func tabOpened(from before: SafariState?, to after: SafariState?) -> Bool {
    guard let before, let after else { return false }
    return after.windows > before.windows || (after.tabs ?? 1) > (before.tabs ?? 1) || after.title != before.title
}

/// Quits Safari, opens it again on the long page and waits until that page is in front.
func openSafariAgain(on page: String) -> Bool {
    quit(safariBundle)
    openFile(page, in: "Safari")
    let end = Date().addingTimeInterval(25)
    while Date() < end {
        if frontApp() == "Safari", let state = safariState(), state.title.contains("Long page") {
            usleep(800_000)
            return true
        }
        usleep(300_000)
    }
    print("sweep: Safari did not show the long page in front: front app \(frontApp()), \(describe(safariState()))")
    return false
}

/// The digits Calculator's display shows, as Accessibility gives its texts.
func calculatorNumbers() -> [String] {
    guard let calculator = running("com.apple.calculator") else { return [] }
    let app = AXUIElementCreateApplication(calculator.processIdentifier)
    _ = AXUIElementSetMessagingTimeout(app, 3)
    var found: [String] = []
    _ = axFind(app) { node in
        if axString(node, kAXRoleAttribute) == kAXStaticTextRole, let value = axString(node, kAXValueAttribute) {
            let number = value.filter { $0.isNumber || $0 == "." }
            if !number.isEmpty { found.append(number) }
        }
        return false
    }
    return found
}

/// Types a request to Calculator and checks both the reply and what the display then shows.
func calculatorStep(_ request: String, reply expected: String, display number: String) {
    guard typeRequest(request) else {
        fail("could not type the request \u{201C}\(request)\u{201D}")
        return
    }
    let shown = waitForReply([expected, "to Calculator", "Calculator to the front", "stayed with Airglide"])
    usleep(400_000)
    let display = calculatorNumbers()
    let landed = shown.contains(expected) && display.contains(number)
    print("sweep: \"\(request)\": Airglide says \(shown); Calculator shows \(display); "
          + (landed ? "landed" : "did not land (expected \u{201C}\(expected)\u{201D} and \(number) on the display)"))
    printKeyReport()
    if !landed {
        fail("\u{201C}\(request)\u{201D} did not land in Calculator (\(notPressed(shown))): Airglide says \(shown), the display shows \(display)")
    }
}

/// In one session, three times: Safari quit and opened again on a long page, then "scroll down" and "open a new tab"
/// typed as requests. Each key must reach Safari, as its page and its tabs show, and Airglide must say it pressed it.
/// Then Calculator: "press 7" on a cleared display, a sum, and "press 7" again, each checked on the display.
/// A reply that says Airglide could not check the key fails the step like one that saw the key not land.
/// Requests are typed, so Airglide's bar has the keyboard while one is typed and lets go when it is sent; a spoken
/// request never gives the bar the keyboard. Scrolling comes first, so the page it scrolls is the long page.
func runKeysLand() {
    let start = Date()
    let page = writeLongPage()
    for round in 1...3 {
        guard alive() else { died(after: "round \(round)", since: start) }
        guard openSafariAgain(on: page) else {
            fail("round \(round): Safari did not open again on the long page")
            continue
        }
        printKeyReport()

        let beforeScroll = safariState()
        let imageBefore = safariWindowImage("round-\(round)-before-scroll")
        if typeRequest("scroll down") {
            let shown = waitForReply(["Pressed page down in Safari", "Sent page down to Safari", "Safari to the front",
                                      "stayed with Airglide"])
            var afterScroll = safariState()
            for _ in 0..<8 where pageMoved(from: beforeScroll, to: afterScroll) != true {
                usleep(250_000)
                afterScroll = safariState()
            }
            // Without a scroll bar or a line to read, the window's picture tells.
            var moved = pageMoved(from: beforeScroll, to: afterScroll)
            if moved == nil, let imageBefore, let imageAfter = safariWindowImage("round-\(round)-after-scroll") {
                moved = imageAfter != imageBefore
                print("sweep: round \(round): the page's position could not be read, so its window pictures were compared")
            }
            let landed = moved == true && shown.contains("Pressed page down in Safari")
            print("sweep: round \(round) \"scroll down\": Airglide says \(shown); the page moved "
                  + (moved.map { $0 ? "yes" : "no" } ?? "unknown") + " (before: \(describe(beforeScroll)); after: \(describe(afterScroll)))")
            printKeyReport()
            if !landed {
                fail("round \(round): \u{201C}scroll down\u{201D} did not land (\(notPressed(shown))): Airglide says \(shown), "
                     + "page moved \(moved.map { "\($0)" } ?? "unknown")")
            }
        } else {
            fail("round \(round): could not type the request \u{201C}scroll down\u{201D}")
        }

        let beforeTab = safariState()
        if typeRequest("open a new tab") {
            let shown = waitForReply(["Pressed ⌘T in Safari", "Sent ⌘T to Safari", "Safari to the front", "stayed with Airglide"])
            var afterTab = safariState()
            for _ in 0..<8 where !tabOpened(from: beforeTab, to: afterTab) {
                usleep(250_000)
                afterTab = safariState()
            }
            let opened = tabOpened(from: beforeTab, to: afterTab)
            let landed = opened && shown.contains("Pressed ⌘T in Safari")
            print("sweep: round \(round) \"open a new tab\": Airglide says \(shown); a tab opened \(opened ? "yes" : "no") "
                  + "(before: \(describe(beforeTab)); after: \(describe(afterTab)))")
            printKeyReport()
            if !landed {
                fail("round \(round): \u{201C}open a new tab\u{201D} did not land (\(notPressed(shown))): Airglide says \(shown), tab opened \(opened)")
            }
        } else {
            fail("round \(round): could not type the request \u{201C}open a new tab\u{201D}")
        }
    }
    quit(safariBundle)

    // Calculator, opened afresh, starts on a cleared display; Escape clears it if it does not.
    quit("com.apple.calculator")
    openFile("", in: "Calculator")
    let end = Date().addingTimeInterval(15)
    while Date() < end && !(frontApp() == "Calculator" && !calculatorNumbers().isEmpty) { usleep(300_000) }
    if calculatorNumbers() != ["0"] {
        key(53)
        usleep(400_000)
    }
    print("sweep: Calculator in front \(frontApp() == "Calculator"), its display shows \(calculatorNumbers())")
    guard alive() else { died(after: "opening Calculator", since: start) }
    calculatorStep("press 7", reply: "Pressed 7 in Calculator", display: "7")
    calculatorStep("add 2 and 2", reply: "2 plus 2 is 4", display: "4")
    calculatorStep("press 7", reply: "Pressed 7 in Calculator", display: "7")
}

// MARK: - The clips' requests, and the requests that must land every time

// Modes: demo-script (every request the README clips show, in order, three times in one session), demo-script-fresh
// (the same once after a fresh start), repeats (ten tries in one session of keys sent to Safari, an app launch and a
// switch, the Calculator sum and Calculator keys) and repeats-fresh-N (try N of each, the first requests after a
// fresh start). Requests are typed. Each try lands only when the request ends within its limit, Airglide replies as
// expected and the effect shows in the other app. Each try is written to rows.tsv in the record for the table at the end.

/// What one try of a request did, once its reply was in.
enum TryEffect {
    case seen(String)
    case missing(String)
    /// The effect could not be read on this Mac, so only the reply was checked.
    case unread(String)
}

/// A typed request's run, as the request report and Airglide's own words show it.
struct RequestRun {
    var typed = false
    var ended = false
    var sent = Date()
    var limit = 0.0
    var seconds = 0.0
    var shown: [String] = []
    var report: [String] = []
    var keys: [String] = []
    var reviews: [String] = []
    var reviewProblems: [String] = []

    func says(_ text: String) -> Bool { shown.contains { $0.contains(text) } }

    var reply: String {
        shown.isEmpty ? "nothing readable" : shown.prefix(6).map { "“\($0.prefix(140))”" }.joined(separator: " ")
    }
}

/// The tries of this run, for the table at its end. Top-level values are set only when the sweep reaches them, after
/// the scenarios run, so these live in a type.
enum TryLog {
    static var rows: [(group: String, label: String, outcome: String, seconds: Double)] = []
    static var started = Date()
}

/// The app's output from a byte offset on, as whole lines.
func appLines(from offset: Int) -> [String] {
    guard let shots, let handle = FileHandle(forReadingAtPath: "\(shots)/app.log") else { return [] }
    defer { try? handle.close() }
    guard (try? handle.seek(toOffset: UInt64(offset))) != nil else { return [] }
    var lines = String(decoding: handle.readDataToEndOfFile(), as: UTF8.self).components(separatedBy: "\n")
    // The last piece is empty after the last newline, or a line still being written.
    lines.removeLast()
    return lines
}

func appLogSize() -> Int {
    guard let shots, let size = (try? FileManager.default.attributesOfItem(atPath: "\(shots)/app.log"))?[.size] as? NSNumber
    else { return 0 }
    return size.intValue
}

/// One line of the request report: when the app wrote it, in seconds since it started, and what it says.
struct ReportEvent {
    let time: Double
    let text: String
}

func reportEvents(_ lines: [String]) -> [ReportEvent] {
    lines.compactMap { line in
        guard let lead = line.range(of: "request report: ") else { return nil }
        let rest = line[lead.upperBound...]
        guard let space = rest.firstIndex(of: " "), let time = Double(rest[..<space]) else { return nil }
        return ReportEvent(time: time, text: String(rest[rest.index(after: space)...]))
    }
}

/// True for a line that ends a request's task, or a request that started none.
func endsTask(_ text: String) -> Bool {
    ["task finished", "task failed", "task ended", "return before a task"].contains { text.hasPrefix($0) }
}

/// True once every request the report shows since the send has ended and nothing waits: each task that began
/// finished, failed or ended, and the rest of a split request, such as the sum after "open calculator and", ran.
func requestEnded(_ events: [ReportEvent]) -> Bool {
    func count(_ prefix: String) -> Int { events.filter { $0.text.hasPrefix(prefix) }.count }
    let requests = count("request “")
    let begun = count("task begun")
    let ended = count("task finished") + count("task failed") + count("task ended")
    let early = count("return before a task")
    let behind = count("queue enqueued “")
    let waiting = count("queue enqueued") - count("queue dequeued") - count("queue dropped")
    return requests > 0 && ended >= begun && begun + early + behind >= requests && (waiting <= 0 || count("queue cleared") > 0)
}

/// The "Allow once" button of a review Airglide shows now, with the words on screen around it.
func pendingReview() -> (button: AXUIElement, words: String)? {
    guard let found = axFind(application, {
        axString($0, kAXRoleAttribute) == kAXButtonRole && axText($0).contains("Allow once")
    }) else { return nil }
    return (found.element, airglideTexts().joined(separator: " · "))
}

/// One click on "Allow once", as a person gives it. When the review is still there two seconds later, the click did
/// not approve it: the button is then pressed through Accessibility so the request can go on, and the problem is
/// returned for the try's record.
func approve(_ button: AXUIElement) -> String? {
    guard let box = axFrame(button), box.width > 0, box.height > 0 else {
        _ = AXUIElementPerformAction(button, kAXPressAction as CFString)
        return "the Allow once button had no frame to click, so it was pressed through Accessibility"
    }
    click(CGPoint(x: box.midX, y: box.midY))
    let end = Date().addingTimeInterval(2)
    while Date() < end {
        usleep(200_000)
        if pendingReview() == nil { return nil }
    }
    _ = AXUIElementPerformAction(button, kAXPressAction as CFString)
    usleep(500_000)
    return "one click on Allow once did not approve the review"
}

/// Types a request and waits for its end in the request report, for no longer than `limit` seconds after Return: a
/// review is approved with one click as it appears, and the time it waited for that click is not counted. The request
/// has ended when every task it began has ended and the report has been quiet for half a second. Its seconds are the
/// app's own, from the request's first report line to its last.
func send(_ request: String, limit: Double) -> RequestRun {
    var run = RequestRun()
    run.limit = limit
    let offset = appLogSize()
    guard alive(), typeRequest(request) else { return run }
    run.typed = true
    run.sent = Date()
    var deadline = run.sent.addingTimeInterval(limit)
    var quiet: (count: Int, since: Date)?
    var nextLook = Date()
    var waited = 0.0
    while Date() < deadline, alive() {
        let events = reportEvents(appLines(from: offset))
        if requestEnded(events) {
            if let quiet, quiet.count == events.count {
                if Date().timeIntervalSince(quiet.since) >= 0.5 {
                    run.ended = true
                    break
                }
            } else {
                quiet = (events.count, Date())
            }
        } else {
            quiet = nil
        }
        if Date() >= nextLook {
            nextLook = Date().addingTimeInterval(0.5)
            if let review = pendingReview() {
                let start = Date()
                run.reviews.append(review.words)
                if let problem = approve(review.button) { run.reviewProblems.append(problem) }
                let spent = Date().timeIntervalSince(start)
                waited += spent
                deadline = deadline.addingTimeInterval(spent)
            }
        }
        usleep(150_000)
    }
    usleep(400_000)
    let lines = appLines(from: offset)
    let events = reportEvents(lines)
    run.report = events.map { String(format: "%.3f ", $0.time) + $0.text }
    run.keys = lines.filter { $0.contains("key report:") }
    run.shown = airglideTexts()
    if run.ended, let first = events.first(where: { $0.text.hasPrefix("request “") }),
       let last = events.last(where: { endsTask($0.text) }) {
        run.seconds = max(0, last.time - first.time - waited)
    } else {
        run.seconds = max(0, Date().timeIntervalSince(run.sent) - waited)
    }
    return run
}

/// Appends one try to rows.tsv in the record: group, request, outcome, seconds and evidence, one line each.
func writeRow(_ fields: [String]) {
    guard let shots else { return }
    let line = fields.map { $0.replacingOccurrences(of: "\t", with: " ").replacingOccurrences(of: "\n", with: " ") }
        .joined(separator: "\t") + "\n"
    let path = "\(shots)/rows.tsv"
    if let handle = FileHandle(forWritingAtPath: path) {
        handle.seekToEndOfFile()
        handle.write(Data(line.utf8))
        handle.closeFile()
    } else {
        try? line.write(toFile: path, atomically: true, encoding: .utf8)
    }
}

/// Judges one try and records it. It landed when the request ended within its limit with one of the replies and its
/// effect was seen. A stall, a wrong reply, a missing effect or a click on Allow once that did not approve it is a
/// miss, and fails the sweep. Empty `replies` checks the effect alone, for a request that takes its reply away.
func judge(_ group: String, _ label: String, _ run: RequestRun, replies: [String], effect: TryEffect, state: String = "") {
    let effectWords: String
    switch effect {
    case .seen(let words), .missing(let words), .unread(let words): effectWords = words
    }
    var outcome = "landed"
    var reason = effectWords
    if !run.typed {
        outcome = "missed"
        reason = "the request could not be typed"
    } else if !run.ended {
        outcome = "missed"
        reason = "the request did not end within \(Int(run.limit)) s"
    } else if !replies.isEmpty && !replies.contains(where: run.says) {
        outcome = "missed"
        reason = "the reply is not “" + replies.joined(separator: "” or “") + "”"
    } else if case .missing = effect {
        outcome = "missed"
    } else if let problem = run.reviewProblems.first {
        outcome = "missed"
        reason = problem
    } else if case .unread = effect {
        outcome = "unverified"
    }
    var evidence: [String] = []
    if !state.isEmpty { evidence.append("before: \(state)") }
    evidence.append("reply: \(run.reply)")
    evidence.append("effect: \(effectWords)")
    if !run.reviews.isEmpty { evidence.append("review: " + run.reviews.map { "“\($0.prefix(160))”" }.joined(separator: ", ")) }
    if outcome != "landed" {
        evidence.append("request report: " + (run.report.isEmpty ? "none" : run.report.suffix(10).joined(separator: " | ")))
        evidence.append("key report: " + (run.keys.isEmpty ? "none" : run.keys.suffix(4).map { String($0.prefix(500)) }
            .joined(separator: " | ")))
    }
    let time = String(format: "%.1f", run.seconds)
    print("sweep: [\(group)] “\(label)”: \(outcome) in \(time) s: \(reason)")
    for line in evidence { print("    \(line)") }
    if outcome != "landed" {
        for line in run.keys.suffix(12) { print("    \(line.prefix(1400))") }
    }
    TryLog.rows.append((group, label, outcome, run.seconds))
    writeRow([group, label, outcome, time, reason + " · " + evidence.joined(separator: " · ")])
    if outcome == "missed" { fail("[\(group)] “\(label)”: \(reason); \(evidence.prefix(3).joined(separator: "; "))") }
}

/// Records a try that could not be made because what it needs could not be set up. It fails the sweep too.
func notTried(_ group: String, _ label: String, _ problem: String) {
    print("sweep: [\(group)] “\(label)”: not tried: \(problem)")
    TryLog.rows.append((group, label, "not tried", 0))
    writeRow([group, label, "not tried", "0.0", "set-up failed: \(problem)"])
    fail("[\(group)] “\(label)” was not tried: \(problem)")
}

/// The tries of this run, one row per request: tries, landed, unverified, missed, not tried, mean and slowest time.
func printTries() {
    var order: [String] = []
    var rows: [String: [(outcome: String, seconds: Double)]] = [:]
    for row in TryLog.rows {
        let key = row.group + " · " + row.label
        if rows[key] == nil { order.append(key) }
        rows[key, default: []].append((row.outcome, row.seconds))
    }
    func pad(_ text: String, _ width: Int) -> String {
        text.count >= width ? text + " " : text.padding(toLength: width, withPad: " ", startingAt: 0)
    }
    print("sweep: this run took \(Int(Date().timeIntervalSince(TryLog.started))) s. Seconds are from Return to the "
          + "request's end in the request report, typed, on this Mac.")
    print("sweep: " + pad("request", 76) + pad("tries", 7) + pad("landed", 8) + pad("unverified", 12) + pad("missed", 8)
          + pad("not tried", 11) + pad("mean s", 8) + "max s")
    for key in order {
        let tries = rows[key] ?? []
        let made = tries.filter { $0.outcome != "not tried" }
        let seconds = made.map(\.seconds)
        let mean = seconds.isEmpty ? 0 : seconds.reduce(0, +) / Double(seconds.count)
        print("sweep: " + pad(key, 76) + pad("\(made.count)", 7)
              + pad("\(tries.filter { $0.outcome == "landed" }.count)", 8)
              + pad("\(tries.filter { $0.outcome == "unverified" }.count)", 12)
              + pad("\(tries.filter { $0.outcome == "missed" }.count)", 8)
              + pad("\(tries.count - made.count)", 11) + pad(String(format: "%.1f", mean), 8)
              + String(format: "%.1f", seconds.max() ?? 0))
    }
}

func runReliability(_ mode: String) {
    TryLog.started = Date()
    print("sweep: \(mode) started")
    switch mode {
    case "demo-script": runDemoScript(rounds: 3, group: "demo script, one session")
    case "demo-script-fresh": runDemoScript(rounds: 1, group: "demo script, fresh start")
    case "repeats": runRepeats(1...10, group: "repeats, one session", rotate: false)
    default:
        guard let index = Int(mode.dropFirst("repeats-fresh-".count)) else {
            fail("unknown mode \(mode)")
            return
        }
        runRepeats(index...index, group: "repeats, fresh starts", rotate: true)
    }
    printTries()
}

// MARK: Reading what the other apps show

func frontBundle() -> String {
    RunLoop.current.run(until: Date(timeIntervalSinceNow: 0.05))
    return NSWorkspace.shared.frontmostApplication?.bundleIdentifier ?? "none"
}

/// Opens an app through Launch Services, as a double click in the Finder does, and waits up to `seconds` for it to
/// be in front.
func bringForward(_ name: String, bundle: String, seconds: Double = 10) -> Bool {
    openFile("", in: name)
    let end = Date().addingTimeInterval(seconds)
    while Date() < end {
        if frontBundle() == bundle { return true }
        usleep(250_000)
    }
    return frontBundle() == bundle
}

func appElement(_ bundle: String) -> AXUIElement? {
    guard let app = running(bundle) else { return nil }
    let element = AXUIElementCreateApplication(app.processIdentifier)
    _ = AXUIElementSetMessagingTimeout(element, 3)
    return element
}

func focusedWindow(_ bundle: String) -> AXUIElement? {
    guard let app = appElement(bundle) else { return nil }
    return axElement(axValue(app, kAXFocusedWindowAttribute)) ?? (axValue(app, kAXWindowsAttribute) as? [AXUIElement])?.first
}

func focusedWindowTitle(_ bundle: String) -> String {
    focusedWindow(bundle).flatMap { axString($0, kAXTitleAttribute) } ?? ""
}

/// Whether the app is in front with a window on the display, waiting up to three seconds for it.
func appInFront(_ bundle: String) -> TryEffect {
    let display = CGRect(origin: .zero, size: frame.size)
    let end = Date().addingTimeInterval(3)
    var windows = 0
    repeat {
        if frontBundle() == bundle, let app = running(bundle) {
            windows = listedWindows().filter {
                $0.pid == app.processIdentifier && $0.layer == 0 && $0.bounds.width > 60 && $0.bounds.intersects(display)
            }.count
            if windows > 0 { return .seen("\(app.localizedName ?? bundle) in front with \(windows) window(s) on the display") }
        }
        usleep(250_000)
    } while Date() < end
    return .missing("the front app is \(frontApp()), with \(windows) window(s) of \(bundle) on the display")
}

/// Calculator's display once it shows the number, waiting up to two and a half seconds.
func calculatorEffect(_ number: String) -> TryEffect {
    let end = Date().addingTimeInterval(2.5)
    repeat {
        if calculatorShows(number) { return .seen("Calculator shows \(number)") }
        usleep(200_000)
    } while Date() < end
    return .missing("Calculator shows \(calculatorNumbers()) (\(calculatorDisplay())), not \(number)")
}

/// Sends a key to one app only, whatever has the keyboard, so Airglide's own bar never takes it.
func pressKey(_ code: CGKeyCode, in bundle: String) {
    guard let app = running(bundle) else { return }
    for down in [true, false] {
        guard let event = CGEvent(keyboardEventSource: nil, virtualKey: code, keyDown: down) else { continue }
        event.postToPid(app.processIdentifier)
        usleep(12_000)
    }
}

/// Calculator in front with a cleared display: opened if needed, Escape sent to it, and opened afresh when that does
/// not clear it. Nil when it is ready, otherwise what it shows.
func calculatorCleared() -> String? {
    let bundle = "com.apple.calculator"
    if frontBundle() != bundle { _ = bringForward("Calculator", bundle: bundle) }
    let end = Date().addingTimeInterval(8)
    while Date() < end && calculatorNumbers().isEmpty { usleep(250_000) }
    for _ in 0..<2 where !calculatorShows("0") {
        pressKey(53, in: bundle)
        usleep(400_000)
    }
    if !calculatorShows("0") {
        quit(bundle)
        _ = bringForward("Calculator", bundle: bundle)
        let again = Date().addingTimeInterval(8)
        while Date() < again && !calculatorShows("0") { usleep(250_000) }
    }
    if frontBundle() == bundle && calculatorShows("0") { return nil }
    return "Calculator could not be put in front with a cleared display: front app \(frontApp()), display \(calculatorNumbers())"
}

/// The first capture group of the pattern in any of the texts, or the whole match when it has none.
func firstMatch(_ pattern: String, in texts: [String]) -> String? {
    guard let regex = try? NSRegularExpression(pattern: pattern) else { return nil }
    for text in texts {
        guard let match = regex.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)) else { continue }
        let range = match.numberOfRanges > 1 ? match.range(at: 1) : match.range
        if let found = Range(range, in: text) { return String(text[found]) }
    }
    return nil
}

var airglideFolder: URL { URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Airglide") }

func modified(_ url: URL) -> Date? {
    try? url.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate
}

/// The files in Airglide's output folders whose folder and name start as given, newest first, written since `since`.
func savedFiles(folder: String, named prefix: String, since: Date) -> [URL] {
    let manager = FileManager.default
    let folders = (try? manager.contentsOfDirectory(at: airglideFolder, includingPropertiesForKeys: nil)) ?? []
    var found: [(URL, Date)] = []
    for directory in folders where directory.lastPathComponent.hasPrefix(folder) {
        for file in (try? manager.contentsOfDirectory(at: directory, includingPropertiesForKeys: [.contentModificationDateKey])) ?? [] {
            guard file.lastPathComponent.hasPrefix(prefix), let date = modified(file), date >= since.addingTimeInterval(-1)
            else { continue }
            found.append((file, date))
        }
    }
    return found.sorted { $0.1 > $1.1 }.map(\.0)
}

/// A picture's pixels as red, green, blue and alpha bytes, with its size.
func pixels(of data: Data) -> (bytes: [UInt8], width: Int, height: Int)? {
    guard let image = NSBitmapImageRep(data: data)?.cgImage else { return nil }
    let width = image.width, height = image.height
    guard width > 0, height > 0 else { return nil }
    var bytes = [UInt8](repeating: 0, count: width * height * 4)
    let drawn = bytes.withUnsafeMutableBytes { buffer -> Bool in
        guard let context = CGContext(data: buffer.baseAddress, width: width, height: height, bitsPerComponent: 8,
                                      bytesPerRow: width * 4, space: CGColorSpaceCreateDeviceRGB(),
                                      bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return false }
        context.draw(image, in: CGRect(x: 0, y: 0, width: width, height: height))
        return true
    }
    return drawn ? (bytes, width, height) : nil
}

/// What a chart picture shows, read from its pixels. Bars stand side by side, so some row crosses four or more of
/// them. A round chart sits on the left: a pie is coloured to its centre, a donut has a hole with only white words in
/// it. Slices and bars are saturated colours; the background and the words are not.
func chartDrawing(_ url: URL) -> (kind: String, note: String) {
    guard let data = FileManager.default.contents(atPath: url.path), let picture = pixels(of: data) else {
        return ("unreadable", "the picture could not be read")
    }
    let (bytes, width, height) = picture
    func colored(_ x: Int, _ y: Int) -> Bool {
        let index = (y * width + x) * 4
        let red = Int(bytes[index]), green = Int(bytes[index + 1]), blue = Int(bytes[index + 2])
        let high = max(red, green, blue), low = min(red, green, blue)
        return high > 110 && high - low > 70
    }
    // Runs of colour along a row, joined across the thin gaps between slices; bars stand much further apart.
    var most = 0
    for y in stride(from: 0, to: height, by: 2) {
        var runs = 0, length = 0, gap = 0
        for x in 0...width {
            if x < width && colored(x, y) {
                length += gap + 1
                gap = 0
            } else if length > 0 {
                gap += 1
                if gap >= 20 || x == width {
                    if length >= 12 { runs += 1 }
                    length = 0
                    gap = 0
                }
            }
        }
        most = max(most, runs)
    }
    if most >= 4 { return ("bar", "a row crosses \(most) coloured bars") }
    var minX = width, maxX = -1, minY = height, maxY = -1
    for y in 0..<height {
        for x in 0..<(width * 47 / 100) where colored(x, y) {
            minX = min(minX, x); maxX = max(maxX, x); minY = min(minY, y); maxY = max(maxY, y)
        }
    }
    guard maxX > minX, maxY > minY else { return ("blank", "no coloured pixels on the left, at most \(most) runs in a row") }
    let boxWidth = Double(maxX - minX + 1), boxHeight = Double(maxY - minY + 1)
    let centerX = Double(minX + maxX) / 2, centerY = Double(minY + maxY) / 2, radius = (boxWidth + boxHeight) / 4
    func share(_ from: Double, _ to: Double) -> Double {
        var hits = 0, all = 0
        for step in 0..<360 {
            let angle = Double(step) * .pi / 180
            for part in 0..<4 {
                let distance = radius * (from + (to - from) * Double(part) / 3)
                let x = Int(centerX + cos(angle) * distance), y = Int(centerY + sin(angle) * distance)
                guard x >= 0, x < width, y >= 0, y < height else { continue }
                all += 1
                if colored(x, y) { hits += 1 }
            }
        }
        return all == 0 ? 0 : Double(hits) / Double(all)
    }
    let ring = share(0.8, 0.93), middle = share(0.1, 0.5)
    let note = String(format: "round shape %dx%d px, ring %.2f coloured, middle %.2f coloured, at most %d runs in a row",
                      Int(boxWidth), Int(boxHeight), ring, middle, most)
    let square = abs(boxWidth - boxHeight) <= 0.1 * max(boxWidth, boxHeight)
    guard square, ring > 0.85 else { return ("unclear", note) }
    if middle > 0.8 { return ("pie", note) }
    if middle < 0.15 { return ("donut", note) }
    return ("unclear", note)
}

/// A chart request's effect: a new picture of that kind of chart in ~/Airglide, drawn as that kind, and Preview in
/// front with its window showing that file.
func chartEffect(_ kind: String, since sent: Date) -> TryEffect {
    let name = kind.prefix(1).uppercased() + String(kind.dropFirst()) + " chart "
    guard let file = savedFiles(folder: "Airglide ", named: name, since: sent).first(where: { $0.pathExtension == "png" }) else {
        return .missing("no new “\(name)….png” in ~/Airglide since the request")
    }
    DemoState.chart = file
    let drawn = chartDrawing(file)
    let stem = file.deletingPathExtension().lastPathComponent
    var title = ""
    let end = Date().addingTimeInterval(6)
    repeat {
        title = focusedWindowTitle("com.apple.Preview")
        if frontBundle() == "com.apple.Preview" && title.contains(stem) { break }
        usleep(250_000)
    } while Date() < end
    let shown = frontBundle() == "com.apple.Preview" && title.contains(stem)
    let words = "\(file.lastPathComponent) saved and drawn as \(drawn.kind) (\(drawn.note)); front app \(frontApp()), "
        + "Preview's window “\(title)”"
    return drawn.kind == kind && shown ? .seen(words) : .missing(words)
}

/// The drafted file the reply names, in the folder of the chart it attaches: addressed, unsent and holding that chart,
/// with the Finder in front showing its folder.
func draftEffect(_ run: RequestRun, shownOnly: Bool) -> TryEffect {
    guard let chart = DemoState.chart else { return .missing("no chart was made before the draft") }
    let folder = chart.deletingLastPathComponent()
    let name = firstMatch(#"(Draft-[A-Za-z0-9]+\.eml)"#, in: run.shown) ?? DemoState.draft?.lastPathComponent
    guard let name else { return .missing("no draft file is named in the reply") }
    let draft = folder.appendingPathComponent(name)
    DemoState.draft = draft
    guard let text = try? String(contentsOf: draft, encoding: .utf8) else {
        return .missing("\(name) is not in \(folder.lastPathComponent)")
    }
    var problems: [String] = []
    if !text.contains("To: alex@example.com") { problems.append("it is not addressed to alex@example.com") }
    if !text.contains("X-Unsent: 1") { problems.append("it is not marked unsent") }
    if !shownOnly && !text.contains(chart.lastPathComponent) { problems.append("it does not hold \(chart.lastPathComponent)") }
    var title = ""
    let end = Date().addingTimeInterval(4)
    repeat {
        title = focusedWindowTitle("com.apple.finder")
        if frontBundle() == "com.apple.finder" && title == folder.lastPathComponent { break }
        usleep(250_000)
    } while Date() < end
    if frontBundle() != "com.apple.finder" { problems.append("the Finder is not in front (\(frontApp()) is)") }
    let words = "\(name) in \(folder.lastPathComponent); Finder window “\(title)”"
    return problems.isEmpty ? .seen(words) : .missing(words + "; " + problems.joined(separator: ", "))
}

/// What one of Airglide's drawing windows says about its drawing over Accessibility, with the window's title.
func drawingText(_ marker: String) -> (title: String, text: String)? {
    for window in (axValue(application, kAXWindowsAttribute) as? [AXUIElement]) ?? [] {
        if let canvas = axFind(window, { axText($0).contains(marker) }) {
            return (axString(window, kAXTitleAttribute) ?? "", axText(canvas.element))
        }
    }
    return nil
}

/// A drawing window whose words hold every one of `needs`, waiting up to three seconds for it.
func drawingEffect(_ marker: String, needs: [String], absent: [String] = []) -> TryEffect {
    let end = Date().addingTimeInterval(3)
    var found: (title: String, text: String)?
    repeat {
        found = drawingText(marker)
        if let found, needs.allSatisfy({ found.text.contains($0) }), !absent.contains(where: { found.text.contains($0) }) {
            return .seen("window “\(found.title)” says “\(found.text.prefix(220))”")
        }
        usleep(250_000)
    } while Date() < end
    guard let found else { return .missing("no window of Airglide's shows “\(marker)”") }
    return .missing("window “\(found.title)” says “\(found.text.prefix(260))”, without “\(needs.joined(separator: "”, “"))”")
}

/// The diagram picture the reply names, saved since the request and at least as wide as the diagram's canvas.
func exportEffect(_ run: RequestRun) -> TryEffect {
    guard let name = firstMatch(#"(Live-Diagram-[A-Za-z0-9]+\.png)"#, in: run.shown) else {
        return .missing("no picture is named in the reply")
    }
    guard let file = savedFiles(folder: "Visual-", named: name, since: run.sent).first else {
        return .missing("\(name) was not written to ~/Airglide since the request")
    }
    guard let data = FileManager.default.contents(atPath: file.path), let image = NSBitmapImageRep(data: data),
          image.pixelsWide >= 960 else { return .missing("\(name) is not a picture of the diagram") }
    return .seen("\(file.deletingLastPathComponent().lastPathComponent)/\(name), \(image.pixelsWide)x\(image.pixelsHigh)")
}

/// The clock saved as Meridian.svg since the request: sixty ticks and the hands at 10:10.
func savedClockEffect(since sent: Date) -> TryEffect {
    let file = airglideFolder.appendingPathComponent("Meridian.svg")
    guard let date = modified(file), date >= sent.addingTimeInterval(-1),
          let svg = try? String(contentsOf: file, encoding: .utf8) else {
        return .missing("~/Airglide/Meridian.svg was not written since the request")
    }
    let ticks = svg.components(separatedBy: "id=\"tick-").count - 1
    func angle(_ id: String) -> Double? {
        firstMatch("id=\"\(id)\"[^>]*data-rotation=\"(-?[0-9.]+)\"", in: [svg]).flatMap(Double.init)
    }
    let hour = angle("hour-hand"), minute = angle("minute-hand")
    let hourWords = hour.map { String($0) } ?? "unread"
    let minuteWords = minute.map { String($0) } ?? "unread"
    let words = "~/Airglide/Meridian.svg with \(ticks) ticks, hour hand at \(hourWords)°, minute hand at \(minuteWords)°"
    guard ticks == 60, let hour, let minute, abs(hour - 305) < 0.01, abs(minute - 60) < 0.01 else { return .missing(words) }
    if case .missing(let window) = drawingEffect("clock showing", needs: ["clock showing 10:10", "60 fine ticks"],
                                                 absent: ["not saved"]) {
        return .missing(words + "; " + window)
    }
    return .seen(words)
}

/// The tabs of the browser's front window, as its tab bar gives them over Accessibility, or nil when it gives none.
func browserTabs(_ bundle: String) -> Int? {
    guard let window = focusedWindow(bundle) else { return nil }
    let isPage = { (element: AXUIElement) in axString(element, kAXRoleAttribute) == "AXWebArea" }
    guard let bar = axFirst(window, depth: 12, skip: isPage, { axString($0, kAXRoleAttribute) == kAXTabGroupRole })?.element
    else { return nil }
    var tabs = 0
    _ = axFirst(bar, depth: 3, skip: isPage) { element in
        if axString(element, kAXRoleAttribute) == kAXRadioButtonRole { tabs += 1 }
        return false
    }
    return tabs > 0 ? tabs : nil
}

/// The pixels of Airglide's panels in the red a reply is written in, as the window server draws them.
func redPixels(_ name: String) -> Int? {
    let level = Int(CGWindowLevelForKey(.popUpMenuWindow))
    var total: Int?
    for (index, window) in listedWindows().filter({ $0.pid == pid && $0.layer == level }).enumerated() {
        guard let data = captureWindow(window.id, "\(name)-\(index)"), let picture = pixels(of: data) else { continue }
        var count = 0
        for start in stride(from: 0, to: picture.bytes.count, by: 4) {
            let red = Int(picture.bytes[start]), green = Int(picture.bytes[start + 1]), blue = Int(picture.bytes[start + 2])
            if red >= 170 && green <= 120 && blue <= 150 && red - green >= 80 { count += 1 }
        }
        total = (total ?? 0) + count
    }
    return total
}

/// The frame of the first of Airglide's words that holds the text.
func airglideTextFrame(_ text: String) -> CGRect? {
    axFind(application) {
        axString($0, kAXRoleAttribute) == kAXStaticTextRole && (axString($0, kAXValueAttribute) ?? "").contains(text)
    }.flatMap { axFrame($0.element) }
}

func panelsArea() -> CGFloat {
    panels().reduce(0) { $0 + $1.width * $1.height }
}

// MARK: The clips' requests in order

/// What the clips' requests leave for the ones after them to check against.
enum DemoState {
    static var redBefore: Int?
    static var replyHeight: CGFloat?
    static var panelArea: CGFloat = 0
    static var chart: URL?
    static var draft: URL?
    static var chromeTabs: Int?
}

/// One request a clip shows: what to set up before it, what to read just before it is sent, the replies that count
/// and the effect that must follow.
struct DemoStep {
    let label: String
    let request: String
    let replies: [String]
    var limit: Double = 15
    var setup: (() -> String?)? = nil
    var before: (() -> Void)? = nil
    let effect: (RequestRun) -> TryEffect
}

/// The five rows clip 2 charts, in a TextEdit document with every row selected and TextEdit in front.
func prepareTable() -> String? {
    let rows = "Live\t2\nFixture\t44\nPartial\t20\nReference\t3\nBlocked\t1"
    let path = (NSTemporaryDirectory() as NSString).appendingPathComponent("Airglide table.txt")
    guard (try? rows.write(toFile: path, atomically: true, encoding: .utf8)) != nil else {
        return "the table could not be written to \(path)"
    }
    quit("com.apple.TextEdit")
    openFile(path, in: "TextEdit")
    let end = Date().addingTimeInterval(15)
    var seen = "nothing"
    while Date() < end {
        if frontBundle() == "com.apple.TextEdit", let window = focusedWindow("com.apple.TextEdit"),
           let area = axFind(window, { axString($0, kAXRoleAttribute) == kAXTextAreaRole })?.element,
           let value = axString(area, kAXValueAttribute), value.contains("Fixture\t44") {
            var range = CFRange(location: 0, length: (value as NSString).length)
            if let selection = AXValueCreate(.cfRange, &range) {
                _ = AXUIElementSetAttributeValue(area, kAXSelectedTextRangeAttribute as CFString, selection)
            }
            usleep(300_000)
            seen = "the selection “\(axString(area, kAXSelectedTextAttribute)?.prefix(60) ?? "")”"
            if axString(area, kAXSelectedTextAttribute) == value { return nil }
        }
        usleep(300_000)
    }
    return "TextEdit did not show the table with every row selected: front app \(frontApp()), \(seen)"
}

/// The reply the clip starts from, on screen under the mark: its size is kept for the requests that change it.
func replyShownEffect(_ reply: String) -> TryEffect {
    guard let box = airglideTextFrame(reply) else { return .missing("the reply is not on screen") }
    DemoState.replyHeight = box.height
    DemoState.panelArea = panelsArea()
    return .seen("the reply is on screen, \(Int(box.width))x\(Int(box.height)) pt")
}

/// The reply drawn again in red: more red pixels in Airglide's panels than just before the request.
func redEffect(_ name: String) -> TryEffect {
    usleep(1_200_000)
    guard let before = DemoState.redBefore, let after = redPixels(name) else {
        return .unread("Airglide's panels could not be captured")
    }
    let words = "\(after) red pixels in Airglide's panels, \(before) before"
    return after >= before + 40 ? .seen(words) : .missing(words)
}

/// The reply drawn again larger: its words or Airglide's panels nearly twice as tall or as large as before.
func biggerEffect(_ reply: String) -> TryEffect {
    usleep(1_000_000)
    let height = airglideTextFrame(reply)?.height
    let area = panelsArea()
    let heightWords = height.map { String(Int($0)) } ?? "unread"
    let beforeWords = DemoState.replyHeight.map { String(Int($0)) } ?? "unread"
    let words = "reply \(heightWords) pt tall, \(beforeWords) before; panels \(Int(area)) pt², \(Int(DemoState.panelArea)) before"
    if let before = DemoState.replyHeight, let height, height >= before * 1.8 { return .seen(words) }
    if DemoState.panelArea > 0 && area >= DemoState.panelArea * 1.8 { return .seen(words) }
    return .missing(words)
}

/// The reply taken off screen, waiting up to two seconds.
func goneEffect(_ reply: String) -> TryEffect {
    let end = Date().addingTimeInterval(2)
    while Date() < end && airglideTexts().contains(where: { $0.contains(reply) }) { usleep(200_000) }
    return airglideTexts().contains(where: { $0.contains(reply) }) ? .missing("the reply is still on screen") : .seen("the reply is gone")
}

/// One more tab in Chrome's front window than just before the click, waiting up to three seconds.
func newTabEffect() -> TryEffect {
    let chrome = "com.google.Chrome"
    guard let before = DemoState.chromeTabs else { return .unread("Chrome's tab bar gave no tabs over Accessibility before the click") }
    var after = browserTabs(chrome)
    let end = Date().addingTimeInterval(3)
    while Date() < end && (after ?? 0) <= before {
        usleep(250_000)
        after = browserTabs(chrome)
    }
    guard let after else { return .unread("Chrome's tab bar gave no tabs over Accessibility after the click") }
    let words = "Chrome's front window has \(after) tab(s), \(before) before"
    return after > before ? .seen(words) : .missing(words)
}

/// Calculator in front, opened afresh, with its display at 0.
func freshCalculatorEffect() -> TryEffect {
    let front = appInFront("com.apple.calculator")
    if case .missing = front { return front }
    return calculatorEffect("0")
}

/// The clock's drawing window once the clock is drawn, showing the time the reply names.
func drawnClockEffect(_ run: RequestRun) -> TryEffect {
    let time = firstMatch(#"Drew a clock showing (\d{1,2}:\d{2})"#, in: run.shown) ?? "the time in the reply"
    return drawingEffect("clock showing", needs: ["clock showing \(time)", "12 numerals"])
}

/// Every request the six README clips show, in order, with the set-up each clip assumes. The live diagram stays with
/// the session, so after the first pass in a session its topics are already there and the replies say so.
func demoSteps(round: Int) -> [DemoStep] {
    let reply = "I can read your message"
    let first = round == 1
    let diagram = ", diagram, ", clock = "clock showing", calculator = "com.apple.calculator", chrome = "com.google.Chrome"
    func topic(_ label: String, added: String) -> [String] {
        [first ? added : "Already in the diagram: \(label)."]
    }
    func topics(_ count: Int) -> String {
        "\(first ? count : 5) topics"
    }
    var steps: [DemoStep] = []
    // Clip 1: talk to it and it answers. Calculator is quit, so opening it brings it up afresh.
    steps.append(DemoStep(label: "01 Can you hear me?", request: "Can you hear me?", replies: [reply],
                          setup: { quit(calculator); return nil }, effect: { _ in replyShownEffect(reply) }))
    steps.append(DemoStep(label: "02 Write that in red.", request: "Write that in red.", replies: [reply],
                          before: { DemoState.redBefore = redPixels("pass-\(round)-red-before") },
                          effect: { _ in redEffect("pass-\(round)-red-after") }))
    steps.append(DemoStep(label: "03 Make it way bigger.", request: "Make it way bigger.", replies: [reply],
                          before: {
                              DemoState.replyHeight = airglideTextFrame(reply)?.height
                              DemoState.panelArea = panelsArea()
                          },
                          effect: { _ in biggerEffect(reply) }))
    steps.append(DemoStep(label: "04 Get rid of that.", request: "Get rid of that.", replies: [],
                          effect: { _ in goneEffect(reply) }))
    steps.append(DemoStep(label: "05 Open calculator.", request: "Open calculator.",
                          replies: ["Calculator is in front", "Calculator is already in front"], limit: 30,
                          effect: { _ in appInFront(calculator) }))
    // Clip 2: a TextEdit document with a five-row table selected.
    steps.append(DemoStep(label: "06 Chart selected table", request: "Chart selected table",
                          replies: ["Opened a bar chart of Selected table in Preview"], limit: 25,
                          setup: { quit("com.apple.Preview"); return prepareTable() },
                          effect: { chartEffect("bar", since: $0.sent) }))
    steps.append(DemoStep(label: "07 Make it a pie chart", request: "Make it a pie chart",
                          replies: ["Opened a pie chart of Selected table in Preview"], limit: 20,
                          effect: { chartEffect("pie", since: $0.sent) }))
    steps.append(DemoStep(label: "08 Make it a bar chart", request: "Make it a bar chart",
                          replies: ["Opened a bar chart of Selected table in Preview"], limit: 20,
                          effect: { chartEffect("bar", since: $0.sent) }))
    // Clip 3: the chart drafted in an email that is never sent.
    steps.append(DemoStep(label: "09 Make it a donut chart.", request: "Make it a donut chart.",
                          replies: ["Opened a donut chart of Selected table in Preview"], limit: 20,
                          effect: { chartEffect("donut", since: $0.sent) }))
    steps.append(DemoStep(label: "10 Draft the chart to alex at example.com.", request: "Draft the chart to alex at example.com.",
                          replies: ["Saved unsent chart draft for alex@example.com in Draft-"], limit: 20,
                          effect: { draftEffect($0, shownOnly: false) }))
    steps.append(DemoStep(label: "11 Preview the email draft.", request: "Preview the email draft.",
                          replies: ["The unsent draft for alex@example.com is selected in Finder. Press Space to preview it."],
                          effect: { draftEffect($0, shownOnly: true) }))
    // Clip 4: a live diagram.
    steps.append(DemoStep(label: "12 Start a live diagram.", request: "Start a live diagram.",
                          replies: ["Started the live diagram Live Discussion."],
                          effect: { _ in drawingEffect(diagram, needs: ["Live Discussion, diagram"]) }))
    steps.append(DemoStep(label: "13 Add speech under voice control.", request: "Add speech under voice control.",
                          replies: topic("speech", added: "Added voice control, with speech under it."),
                          effect: { _ in drawingEffect(diagram, needs: ["speech", "under voice control", topics(2)]) }))
    steps.append(DemoStep(label: "14 Add actions under voice control.", request: "Add actions under voice control.",
                          replies: topic("actions", added: "Added actions under voice control."),
                          effect: { _ in drawingEffect(diagram, needs: ["speech and actions under voice control", topics(3)]) }))
    steps.append(DemoStep(label: "15 Add audio under speech.", request: "Add audio under speech.",
                          replies: topic("audio", added: "Added audio under speech."),
                          effect: { _ in drawingEffect(diagram, needs: ["audio under speech", topics(4)]) }))
    steps.append(DemoStep(label: "16 Add review under actions.", request: "Add review under actions.",
                          replies: topic("review", added: "Added review under actions."),
                          effect: { _ in drawingEffect(diagram, needs: ["review under actions", topics(5)]) }))
    steps.append(DemoStep(label: "17 Export the diagram as a PNG.", request: "Export the diagram as a PNG.",
                          replies: ["Saved the diagram with 5 topics as Live-Diagram-"], effect: { exportEffect($0) }))
    // Clip 5: a vector clock.
    steps.append(DemoStep(label: "18 Please draw an analog clock.", request: "Please draw an analog clock.",
                          replies: ["Drew a clock showing "], effect: { drawnClockEffect($0) }))
    steps.append(DemoStep(label: "19 Set the clock to 1010.", request: "Set the clock to 1010.",
                          replies: ["Set the clock to 10:10."],
                          effect: { _ in drawingEffect(clock, needs: ["clock showing 10:10"]) }))
    steps.append(DemoStep(label: "20 Add fine ticks around the clock.", request: "Add fine ticks around the clock.",
                          replies: ["Added 60 fine ticks around the clock."],
                          effect: { _ in drawingEffect(clock, needs: ["60 fine ticks"]) }))
    steps.append(DemoStep(label: "21 Save the clock as meridian.", request: "Save the clock as meridian.",
                          replies: ["Saved Meridian.svg."], effect: { savedClockEffect(since: $0.sent) }))
    // Clip 6: app control. Calculator is quit so its display starts cleared. Chrome is quit on odd passes and left
    // running on even ones.
    steps.append(DemoStep(label: "22 Open Google Chrome.", request: "Open Google Chrome.",
                          replies: ["Google Chrome is in front", "Google Chrome is already in front"], limit: 40,
                          setup: {
                              quit(calculator)
                              if round % 2 == 1 { quit(chrome) }
                              return nil
                          },
                          effect: { _ in appInFront(chrome) }))
    steps.append(DemoStep(label: "23 Click the New Tab button.", request: "Click the New Tab button.",
                          replies: ["Pressed New Tab · Google Chrome changed"],
                          before: { DemoState.chromeTabs = browserTabs(chrome) }, effect: { _ in newTabEffect() }))
    steps.append(DemoStep(label: "24 Open Calculator.", request: "Open Calculator.",
                          replies: ["Calculator is in front", "Calculator is already in front"], limit: 30,
                          effect: { _ in freshCalculatorEffect() }))
    steps.append(DemoStep(label: "25 Click 7.", request: "Click 7.", replies: ["Pressed 7 · Calculator changed"],
                          effect: { _ in calculatorEffect("7") }))
    steps.append(DemoStep(label: "26 Click 8.", request: "Click 8.", replies: ["Pressed 8 · Calculator changed"],
                          effect: { _ in calculatorEffect("78") }))
    steps.append(DemoStep(label: "27 Click 9.", request: "Click 9.", replies: ["Pressed 9 · Calculator changed"],
                          effect: { _ in calculatorEffect("789") }))
    return steps
}

func runDemoScript(rounds: Int, group: String) {
    for round in 1...rounds {
        print("sweep: [\(group)] pass \(round) of \(rounds)")
        for step in demoSteps(round: round) {
            guard alive() else { died(after: step.request, since: TryLog.started) }
            if let problem = step.setup?() {
                notTried(group, step.label, problem)
                continue
            }
            step.before?()
            let run = send(step.request, limit: step.limit)
            judge(group, step.label, run, replies: step.replies, effect: run.typed ? step.effect(run) : .missing("not sent"))
        }
    }
}

// MARK: The requests that must land every time

/// Opens a copy of the long page in the running Safari, which shows it in a new tab or window, and waits until it is
/// in front.
func showPageAgain(_ page: String, attempt index: Int) -> Bool {
    let copy = (NSTemporaryDirectory() as NSString).appendingPathComponent("airglide-long-page-\(index)-\(UUID().uuidString.prefix(6)).html")
    guard (try? FileManager.default.copyItem(atPath: page, toPath: copy)) != nil else { return false }
    openFile(copy, in: "Safari")
    let end = Date().addingTimeInterval(20)
    while Date() < end {
        if frontApp() == "Safari", let state = safariState(), state.title.contains("Long page") {
            usleep(800_000)
            return true
        }
        usleep(300_000)
    }
    print("sweep: Safari did not show the long page in front: front app \(frontApp()), \(describe(safariState()))")
    return false
}

/// Keys sent to Safari: "scroll down" on a long page, then "open a new tab". On odd tries Safari is quit and opened
/// again on the page; on even ones the page opens in the Safari that is running.
func repeatSafariKeys(_ index: Int, page: String, group: String) {
    let reopen = index % 2 == 1 || running(safariBundle) == nil
    let state = reopen ? "Safari quit, then opened again on a long page" : "a long page opened in the running Safari"
    guard reopen ? openSafariAgain(on: page) : showPageAgain(page, attempt: index) else {
        notTried(group, "scroll down", "Safari did not show the long page in front (\(state))")
        notTried(group, "open a new tab", "Safari did not show the long page in front (\(state))")
        return
    }
    let beforeScroll = safariState()
    let imageBefore = safariWindowImage("try-\(index)-before-scroll")
    let scroll = send("scroll down", limit: 15)
    var afterScroll = safariState()
    for _ in 0..<8 where pageMoved(from: beforeScroll, to: afterScroll) != true {
        usleep(250_000)
        afterScroll = safariState()
    }
    var moved = pageMoved(from: beforeScroll, to: afterScroll)
    var how = "its position"
    if moved == nil, let imageBefore, let imageAfter = safariWindowImage("try-\(index)-after-scroll") {
        moved = imageAfter != imageBefore
        how = "its window pictures"
    }
    let readings = "before: \(describe(beforeScroll)); after: \(describe(afterScroll))"
    let scrolled: TryEffect = moved == true ? .seen("the page moved, by \(how) (\(readings))")
        : moved == nil ? .unread("the page's position could not be read (\(readings))")
        : .missing("the page did not move, by \(how) (\(readings))")
    judge(group, "scroll down", scroll, replies: ["Pressed page down in Safari"], effect: scrolled, state: state)

    let beforeTab = safariState()
    let tab = send("open a new tab", limit: 15)
    var afterTab = safariState()
    for _ in 0..<8 where !tabOpened(from: beforeTab, to: afterTab) {
        usleep(250_000)
        afterTab = safariState()
    }
    let tabReadings = "before: \(describe(beforeTab)); after: \(describe(afterTab))"
    let opened: TryEffect = beforeTab == nil || afterTab == nil ? .unread("Safari could not be read (\(tabReadings))")
        : tabOpened(from: beforeTab, to: afterTab) ? .seen("a tab opened (\(tabReadings))")
        : .missing("no tab opened (\(tabReadings))")
    judge(group, "open a new tab", tab, replies: ["Pressed ⌘T in Safari"], effect: opened, state: state)
}

/// An app launch and a switch: "open calculator", then "switch to Safari". On odd tries each app is quit first; on even
/// ones it is running behind another app.
func repeatLaunchAndSwitch(_ index: Int, group: String) {
    let calculator = "com.apple.calculator"
    if index % 2 == 1 { quit(calculator) }
    if frontBundle() == calculator { _ = bringForward("Finder", bundle: "com.apple.finder") }
    let calculatorState = running(calculator) == nil ? "Calculator quit" : "Calculator running behind \(frontApp())"
    let open = send("open calculator", limit: 30)
    judge(group, "open calculator", open, replies: ["Calculator is in front"], effect: appInFront(calculator),
          state: calculatorState)

    if index % 2 == 1 { quit(safariBundle) }
    if frontBundle() == safariBundle { _ = bringForward("Finder", bundle: "com.apple.finder") }
    let safariWords = running(safariBundle) == nil ? "Safari quit" : "Safari running behind \(frontApp())"
    let switched = send("switch to Safari", limit: 30)
    judge(group, "switch to Safari", switched, replies: ["Safari is in front"], effect: appInFront(safariBundle),
          state: safariWords)
}

/// The sum after a launch: "open calculator and add 2 and 2" with Calculator quit.
func repeatSum(_ index: Int, group: String) {
    quit("com.apple.calculator")
    let run = send("open calculator and add 2 and 2", limit: 30)
    judge(group, "open calculator and add 2 and 2", run, replies: ["2 plus 2 is 4"], effect: calculatorEffect("4"),
          state: "Calculator quit")
}

/// Calculator's keys: "press 7" on a cleared display.
func repeatPressSeven(_ index: Int, group: String) {
    let label = "press 7 (display cleared)"
    if let problem = calculatorCleared() { return notTried(group, label, problem) }
    let run = send("press 7", limit: 15)
    judge(group, label, run, replies: ["Pressed 7 in Calculator"], effect: calculatorEffect("7"),
          state: "Calculator in front showing 0")
}

/// Calculator's keys after a sum: "add 2 and 2" on a cleared display, then "press 7" with "2+2 = 4" showing.
func repeatPressSevenAfterSum(_ index: Int, group: String) {
    let sumLabel = "add 2 and 2 (Calculator in front)", label = "press 7 (display showing 2+2 = 4)"
    if let problem = calculatorCleared() {
        notTried(group, sumLabel, problem)
        return notTried(group, label, problem)
    }
    let sum = send("add 2 and 2", limit: 15)
    judge(group, sumLabel, sum, replies: ["2 plus 2 is 4"], effect: calculatorEffect("4"), state: "Calculator in front showing 0")
    guard calculatorShows("4") else {
        return notTried(group, label, "Calculator does not show 4 after “add 2 and 2”: \(calculatorNumbers())")
    }
    let run = send("press 7", limit: 15)
    judge(group, label, run, replies: ["Pressed 7 in Calculator"], effect: calculatorEffect("7"),
          state: "Calculator in front showing 4 after 2+2")
}

/// Tries of each kind in turn. After a fresh start the order turns by one for each try, so each kind is the first
/// request of some fresh start.
func runRepeats(_ tries: ClosedRange<Int>, group: String, rotate: Bool) {
    let page = writeLongPage()
    let kinds: [(Int) -> Void] = [
        { repeatSafariKeys($0, page: page, group: group) },
        { repeatLaunchAndSwitch($0, group: group) },
        { repeatSum($0, group: group) },
        { repeatPressSeven($0, group: group) },
        { repeatPressSevenAfterSum($0, group: group) }
    ]
    for index in tries {
        print("sweep: [\(group)] try \(index)")
        let shift = rotate ? (index - 1) % kinds.count : 0
        for offset in 0..<kinds.count {
            guard alive() else { died(after: "try \(index)", since: TryLog.started) }
            kinds[(offset + shift) % kinds.count](index)
        }
    }
}
