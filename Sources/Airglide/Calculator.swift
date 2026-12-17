import AppKit

@MainActor
enum Calculator {
    private static let keys: [Character: CGKeyCode] = [
        "0": 82, "1": 83, "2": 84, "3": 85, "4": 86, "5": 87,
        "6": 88, "7": 89, "8": 91, "9": 92, "+": 69, "-": 78,
        "*": 67, "/": 75, "=": 76, "C": 53
    ]

    nonisolated static func evaluate(_ input: String) throws -> String {
        let expression = try MacTools.expression(input)
        let values = try expression.split(whereSeparator: { !$0.isNumber }).map { digits in
            guard let number = Decimal(string: String(digits)) else { throw UserIssue("Invalid number.") }
            return number
        }
        guard var term = values.first else { throw UserIssue("Enter a calculation.") }
        var total = Decimal.zero
        for (op, value) in zip(expression.filter({ !$0.isNumber }), values.dropFirst()) {
            switch op {
            case "*": term *= value
            case "/":
                guard value != 0 else { throw UserIssue("Cannot divide by zero.") }
                term /= value
            default:
                total += term
                term = op == "-" ? -value : value
            }
        }
        return "\(expression) = \(total + term)"
    }

    static func enter(_ expression: String, display: Desktop, point: (Action) -> Void) async throws {
        let app = try await AppTarget(name: "Calculator", bundle: "com.apple.calculator").open(display: display)
        for _ in 0..<40 {
            if app.isActive && app.isFinishedLaunching && Workspace(display).windows.contains(where: { $0.pid == app.processIdentifier }) { break }
            try await Task.sleep(for: .milliseconds(30))
        }
        let pid = app.processIdentifier
        let buttons = findButtons(AXUIElementCreateApplication(pid))
        for key in "C" + expression + "=" {
            try Task.checkCancellation()
            let label = String(key)
            let target = buttons[label] ?? buttons[["*": "×", "/": "÷", "-": "−"][label] ?? label]
            if let target, display.bounds.contains(target) {
                point(Action(action: .point, x: (target.x - display.bounds.minX) / display.bounds.width,
                             y: (target.y - display.bounds.minY) / display.bounds.height))
                try await Task.sleep(for: .milliseconds(95))
            }
            guard NSWorkspace.shared.frontmostApplication?.processIdentifier == pid,
                  let code = keys[key],
                  let down = CGEvent(keyboardEventSource: nil, virtualKey: code, keyDown: true),
                  let up = CGEvent(keyboardEventSource: nil, virtualKey: code, keyDown: false)
            else { throw UserIssue("Keep Calculator in front while entering a calculation.") }
            Bench.input(kind: "key", value: label, pid: pid)
            for event in [down, up] {
                event.flags = key == "C" ? [] : .maskNumericPad
                event.postToPid(pid)
            }
            try await Task.sleep(for: .milliseconds(55))
        }
    }

    private static func findButtons(_ app: AXUIElement) -> [String: CGPoint] {
        guard AXIsProcessTrusted() else { return [:] }
        func get(_ element: AXUIElement, _ name: String) -> CFTypeRef? {
            var value: CFTypeRef?
            AXUIElementCopyAttributeValue(element, name as CFString, &value)
            return value
        }
        guard let windows = get(app, kAXWindowsAttribute) as? [AXUIElement] else { return [:] }
        var queue = windows
        var buttons: [String: CGPoint] = [:]
        for _ in 0..<240 {
            guard let node = queue.popLast() else { break }
            queue.append(contentsOf: get(node, kAXChildrenAttribute) as? [AXUIElement] ?? [])
            guard get(node, kAXRoleAttribute) as? String == kAXButtonRole,
                  let value = get(node, "AXFrame"), CFGetTypeID(value) == AXValueGetTypeID() else { continue }
            var frame = CGRect.zero
            guard AXValueGetValue(value as! AXValue, .cgRect, &frame) else { continue }
            for name in [kAXTitleAttribute, kAXDescriptionAttribute, kAXValueAttribute] {
                if let title = get(node, name) as? String {
                    buttons[title] = CGPoint(x: frame.midX, y: frame.midY)
                }
            }
        }
        return buttons
    }
}
