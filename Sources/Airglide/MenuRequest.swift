import AppKit
import ApplicationServices

/// "Open the History menu", "show me the View menu" or "open View": a menu on the front app's menu bar, named by its
/// title and opened with no model. Only the menu bar's own titles are read to find it; nothing inside a menu is read
/// or chosen.
struct MenuRequest: Equatable, Sendable {
    /// The title as the menu bar shows it, such as "History".
    let title: String

    // Built once: every request is checked against them.
    private static let named = try! Regex(
        #"(?i)^(?:(?:please|can you|could you) )?(?:open up|open|show me|show|pull down|drop down|click on|click|go to) (?:the )?(.+?) menu[.!?]*$"#)
    private static let bare = try! Regex(#"(?i)^(?:(?:please|can you|could you) )?open (?:the )?(\S+(?: \S+){0,2}?)[.!?]*$"#)

    /// The words that may name a menu, and whether the word "menu" was said. Said with it, as in "open the History
    /// menu", the words mean a menu. Said without it, as in "open View", only up to three words after "open" can,
    /// and only when they are no app's name.
    static func spokenTitle(_ prompt: String) -> (words: String, named: Bool)? {
        let said = CommandPhrase.droppingClosers(prompt.trimmingCharacters(in: .whitespacesAndNewlines))
        if let match = said.wholeMatch(of: named), let words = match[1].substring {
            return (String(words), true)
        }
        if let match = said.wholeMatch(of: bare), let words = match[1].substring {
            return (String(words), false)
        }
        return nil
    }

    /// The menu the words ask for among the titles of the front app's menu bar: the one title that is those words.
    init?(_ prompt: String, titles: [String]) {
        guard let spoken = Self.spokenTitle(prompt) else { return nil }
        let wanted = NamedControlMatch.words(spoken.words)
        guard !wanted.isEmpty else { return nil }
        let found = titles.filter { NamedControlMatch.words($0) == wanted }
        guard found.count == 1 else { return nil }
        title = found[0]
    }
}

/// One title on an app's menu bar, with the element that opens its menu.
struct MenuBarItem: @unchecked Sendable {
    let element: AXUIElement
    let title: String
}

/// What opening a menu came to.
enum MenuOpening: Equatable {
    case opened
    /// The press went, but the menu was not seen open.
    case unseen
    case failed
}

/// The front app's menu bar, read by its top-level titles only.
enum MenuBar {
    /// The titles of the app's menu bar after the Apple menu, such as File and Edit. No menu is opened or read.
    static func titles(pid: pid_t) -> [String] {
        items(pid: pid).map(\.title)
    }

    static func items(pid: pid_t) -> [MenuBarItem] {
        guard pid > 0, pid != getpid(), AXIsProcessTrusted() else { return [] }
        let app = AXUIElementCreateApplication(pid)
        guard let bar = element(app, kAXMenuBarAttribute) else { return [] }
        AXUIElementSetMessagingTimeout(bar, 0.15)
        var children: CFArray?
        guard AXUIElementCopyAttributeValues(bar, kAXChildrenAttribute as CFString, 0, 24, &children) == .success,
              let list = children as? [AnyObject] else { return [] }
        // The first item is the Apple menu.
        return list.dropFirst().compactMap { value in
            guard CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
            let item = value as! AXUIElement
            AXUIElementSetMessagingTimeout(item, 0.15)
            var title: CFTypeRef?
            guard AXUIElementCopyAttributeValue(item, kAXTitleAttribute as CFString, &title) == .success,
                  let text = (title as? String)?.trimmingCharacters(in: .whitespacesAndNewlines), !text.isEmpty else {
                return nil
            }
            return MenuBarItem(element: item, title: text)
        }
    }

    /// Opens the item's menu with Accessibility's press, away from the main thread: an app can hold the press until its
    /// menu closes, so the press waits half a second at most, and then the menu is looked for: the item says it is
    /// selected, or a menu window of the app appears.
    static func open(_ item: MenuBarItem, pid: pid_t) async -> MenuOpening {
        let before = menuWindows(pid)
        let pressed = await Task.detached(priority: .userInitiated) { () -> AXError in
            AXUIElementSetMessagingTimeout(item.element, 0.5)
            return AXUIElementPerformAction(item.element, kAXPressAction as CFString)
        }.value
        guard pressed == .success || pressed == .cannotComplete else { return .failed }
        for _ in 0..<12 {
            if isOpen(item, pid: pid, before: before) { return .opened }
            try? await Task.sleep(for: .milliseconds(80))
        }
        return .unseen
    }

    /// The window list is looked at first: it needs nothing from an app that may still be holding the press.
    static func isOpen(_ item: MenuBarItem, pid: pid_t, before: Int) -> Bool {
        if menuWindows(pid) > before { return true }
        AXUIElementSetMessagingTimeout(item.element, 0.15)
        var selected: CFTypeRef?
        return AXUIElementCopyAttributeValue(item.element, kAXSelectedAttribute as CFString, &selected) == .success
            && selected as? Bool == true
    }

    /// How many windows of the app are on screen at the level menus open at.
    static func menuWindows(_ pid: pid_t) -> Int {
        let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly], kCGNullWindowID) as? [[String: Any]] ?? []
        let level = Int(CGWindowLevelForKey(.popUpMenuWindow))
        return list.filter { $0[kCGWindowOwnerPID as String] as? pid_t == pid && $0[kCGWindowLayer as String] as? Int == level }
            .count
    }

    private static func element(_ node: AXUIElement, _ attribute: String) -> AXUIElement? {
        AXUIElementSetMessagingTimeout(node, 0.15)
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(node, attribute as CFString, &value) == .success, let value,
              CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
        return (value as! AXUIElement)
    }
}
