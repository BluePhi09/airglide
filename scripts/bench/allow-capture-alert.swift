import AppKit
import ApplicationServices

// On a CI runner only: presses Allow on the alert macOS shows when the benchmark app first captures the screen,
// so the alert does not stay in front of every request. Gives up after the given number of seconds.

setvbuf(stdout, nil, _IOLBF, 0)
let seconds = Double(CommandLine.arguments.dropFirst().first ?? "") ?? 20
let deadline = Date().addingTimeInterval(seconds)

func attribute(_ element: AXUIElement, _ name: String) -> CFTypeRef? {
    var value: CFTypeRef?
    AXUIElementCopyAttributeValue(element, name as CFString, &value)
    return value
}

func elements(_ element: AXUIElement, _ name: String) -> [AXUIElement] {
    attribute(element, name) as? [AXUIElement] ?? []
}

while Date() < deadline {
    for app in NSWorkspace.shared.runningApplications where app.bundleIdentifier == "com.apple.UserNotificationCenter" {
        for window in elements(AXUIElementCreateApplication(app.processIdentifier), kAXWindowsAttribute) {
            var queue = [window]
            var texts: [String] = []
            var allow: AXUIElement?
            while let node = queue.popLast() {
                queue += elements(node, kAXChildrenAttribute)
                let role = attribute(node, kAXRoleAttribute) as? String
                if role == kAXStaticTextRole, let text = attribute(node, kAXValueAttribute) as? String { texts.append(text) }
                if role == kAXButtonRole, attribute(node, kAXTitleAttribute) as? String == "Allow" { allow = node }
            }
            let text = texts.joined(separator: " ")
            guard let allow, text.contains("Airglide"), text.contains("screen") else { continue }
            print("alert: \(text)")
            let result = AXUIElementPerformAction(allow, kAXPressAction as CFString)
            print("pressed Allow: \(result == .success ? "ok" : "error \(result.rawValue)")")
            exit(0)
        }
    }
    Thread.sleep(forTimeInterval: 0.5)
}
print("no screen capture alert for the app within \(Int(seconds)) seconds")
