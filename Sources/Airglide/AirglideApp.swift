import AppKit
import Carbon.HIToolbox
import SwiftUI

extension Notification.Name {
    static let releaseCommand = Notification.Name("AirglideRelease")
    static let toggleBar = Notification.Name("AirglideToggle")
}

private final class CommandPanel: NSPanel {
    override var canBecomeKey: Bool { true }
    private var anchor = CGPoint.zero
    private var measured = CGSize(width: 90, height: 90)
    private var settle: Task<Void, Never>?
    private var dragOrigin: CGPoint?
    private var dragStart: CGPoint?
    private var dock: PanelDock?
    private weak var owner: Worker?

    init(session: Session, worker: Worker) {
        super.init(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel],
                   backing: .buffered, defer: false)
        level = .popUpMenu
        isOpaque = false
        hasShadow = false
        backgroundColor = .clear
        hidesOnDeactivate = false
        isReleasedWhenClosed = false
        collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary]
        owner = worker
        let actions = ControlActions(
            onDrag: { [weak self] translation, ended in self?.movePanel(translation, ended: ended) },
            onResetPosition: { [weak self, weak session] in
                self?.dock = nil
                session?.updatePanels()
            },
            onMinimize: { [weak self] in self?.orderOut(nil) },
            onDenyReview: { [weak session] in session?.denyReview() }
        )
        contentView = BorderlessHosting.view(Controls(session: session, worker: worker, actions: actions) { [weak self] size in
            self?.fit(size)
        })
    }

    // SwiftUI reports the drag in window coordinates, and the window moves with the drag.
    // Measure on the screen instead, so moving the panel never feeds back into the drag.
    private func movePanel(_ translation: CGSize, ended: Bool) {
        guard let screen else { return }
        let origin = dragOrigin ?? anchor
        let mouse = NSEvent.mouseLocation
        let start = dragStart ?? CGPoint(x: mouse.x - translation.width, y: mouse.y + translation.height)
        let moved = PanelPlacement.screenTranslation(from: start, to: mouse)
        let result = PanelPlacement.dragged(from: origin, translation: moved, in: screen.visibleFrame,
                                            panelWidth: measured.width, panelHeight: measured.height)
        dragOrigin = ended ? nil : origin
        dragStart = ended ? nil : start
        anchor = result.anchor
        dock = result.dock
        resize()
    }

    func place(at top: CGPoint, screen: NSScreen) {
        anchor = dock.map { PanelPlacement.anchor(for: $0, in: screen.visibleFrame, panelWidth: measured.width) } ?? top
        resize()
    }

    // Each panel keeps its outgoing views inside the window until they finish fading.
    private func fit(_ size: CGSize) {
        guard size.width > 0, size.height > 0 else { return }
        settle?.cancel()
        measured = CGSize(width: max(measured.width, size.width), height: max(measured.height, size.height))
        resize()
        guard measured != size else { return }
        settle = Task { [weak self] in
            do { try await Task.sleep(for: .milliseconds(400)) } catch { return }
            self?.measured = size
            self?.resize()
        }
    }

    private func resize() {
        if let screen, dock != nil {
            anchor = PanelPlacement.dragged(from: anchor, translation: .zero, in: screen.visibleFrame,
                                             panelWidth: measured.width, panelHeight: measured.height).anchor
            owner?.cursorHome = PanelPlacement.cursorHome(for: anchor, in: screen.frame)
        }
        let target = PanelPlacement.panelFrame(anchor: anchor, size: measured, scale: screen?.backingScaleFactor ?? 2)
        if frame != target { setFrame(target, display: false) }
    }
}

private struct WorkerCursor: View {
    @ObservedObject var worker: Worker

    var body: some View {
        if let flight = worker.flight {
            AnimatedFlight(flight: flight).id(flight.start)
                .transition(.asymmetric(insertion: .identity, removal: .opacity.animation(.easeOut(duration: 0.12))))
        }
    }
}

private struct Annotations: View {
    @ObservedObject var session: Session

    var body: some View {
        ZStack {
            Color.clear
            CoachingOverlayView(store: session.annotations, screen: session.desktop.bounds.size)
                .allowsHitTesting(false)
                .task {
                    while !Task.isCancelled {
                        do { try await Task.sleep(for: .milliseconds(700)) } catch { return }
                        guard !session.annotations.annotations.isEmpty else { continue }
                        let display = session.desktop
                        let state = Workspace(display)
                        let controls = await NativeControl.scan(pid: state.front, display: display.bounds)
                        guard !Task.isCancelled, session.desktop.id == display.id else { continue }
                        session.annotations.reconcileAnchors(controls: controls, display: display.bounds,
                                                             frontmostBundleID: state.frontBundle,
                                                             accessGranted: AXIsProcessTrusted())
                    }
                }
            ForEach(session.assistants) { worker in
                WorkerCursor(worker: worker)
            }
        }
    }
}

@main
@MainActor
struct AirglideApp: App {
    @NSApplicationDelegateAdaptor(Delegate.self) private var delegate

    var body: some Scene {
        SwiftUI.Settings { EmptyView() }
    }
}

@MainActor
final class Delegate: NSObject, NSApplicationDelegate, NSMenuDelegate, NSWindowDelegate {
    private var item: NSStatusItem!
    private var session: Session!
    private var panels: [UUID: CommandPanel] = [:]
    private var hiddenForInput = false
    private var canvas: NSPanel!
    private var preferences: NSWindow?
    private var rulesWindow: NSWindow?
    private var hotKey: EventHotKeyRef?
    private var sideDeskPreview: SideDesk?
    func applicationDidFinishLaunching(_ notification: Notification) {
        if CommandLine.arguments.contains("--check-setup") {
            let chosen = ModelLibrary.load().active?.settings ?? Settings()
            SetupCheck.printReportAndExit(settings: CommandLine.arguments.contains("--local") ? Settings.localLaunch : chosen,
                                          testConnection: CommandLine.arguments.contains("--test-connection"))
            return
        }
        NSApp.setActivationPolicy(.accessory)
        guard let screen = NSScreen.main else { return }
        session = Session(desktop: Desktop(screen: screen), speech: Bench.dictation)
        Timings.announce()
        if CommandLine.arguments.contains("--local") {
            session.launchSettings = .localLaunch
        }
        let launchIssue = session.applyLaunchOptions()
        Bench.attach(session)
        canvas = NSPanel(contentRect: screen.frame, styleMask: [.borderless, .nonactivatingPanel],
                         backing: .buffered, defer: false)
        canvas.isOpaque = false
        canvas.hasShadow = false
        canvas.backgroundColor = .clear
        canvas.hidesOnDeactivate = false
        canvas.isReleasedWhenClosed = false
        canvas.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary]
        canvas.ignoresMouseEvents = true
        canvas.level = .statusBar
        session.openSettings = { [weak self] in self?.configure() }
        session.openRules = { [weak self] in self?.showRules() }
        NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(appActivated(_:)),
            name: NSWorkspace.didActivateApplicationNotification, object: nil)
        session.openVoice = { [weak self] in self?.openPreferences(voice: true) }
        session.releaseBar = { [weak self] in
            guard let self, let bar = panels.values.first(where: { $0.isKeyWindow }) else { return }
            NotificationCenter.default.post(name: .releaseCommand, object: nil)
            bar.makeFirstResponder(nil)
            bar.orderOut(nil)
            if canvas.isVisible && !hiddenForInput { bar.orderFrontRegardless() }
        }
        session.focusBar = { [weak self] in
            guard let self, !hiddenForInput else { return }
            panels[session.current.id]?.makeKeyAndOrderFront(nil)
        }
        session.setBarVisible = { [weak self] visible in
            guard let self else { return }
            hiddenForInput = !visible
            for panel in panels.values {
                if visible && canvas.isVisible { panel.orderFrontRegardless() }
                else { panel.orderOut(nil) }
            }
        }
        session.updatePanels = { [weak self] in self?.layoutPanels() }
        session.pointerOver = { [weak self] worker in
            guard let panel = self?.panels[worker.id], panel.isVisible else { return nil }
            return panel.frame.contains(NSEvent.mouseLocation)
        }
        // Keep the window full size even when SwiftUI has no annotation to draw.
        let container = NSView(frame: NSRect(origin: .zero, size: screen.frame.size))
        let overlay = BorderlessHosting.view(Annotations(session: session))
        overlay.frame = container.bounds
        overlay.autoresizingMask = [.width, .height]
        container.addSubview(overlay)
        canvas.contentView = container
        menu()
        shortcuts()
        NotificationCenter.default.addObserver(self, selector: #selector(updateScreen),
            name: NSApplication.didChangeScreenParametersNotification, object: nil)
        NotificationCenter.default.addObserver(self, selector: #selector(checkSetup), name: .openSetupCheck, object: nil)
        if CommandLine.arguments.contains("--side-desk-preview") {
            // Puts a side desk panel on the main screen so the pointer sweep can reach it.
            let desk = SideDesk(session.desktop)
            desk.showPreview(MacCommand(action: .document, title: "Notes",
                                        text: "A side desk preview for the pointer sweep."), on: screen)
            sideDeskPreview = desk
        }
        let preview = CommandLine.arguments.contains("--demo")
        if !preview && session.launchSettings == nil && !UserDefaults.standard.bool(forKey: AccessSetup.completedKey) {
            permissions()
        } else {
            show()
            if preview { session.demo() }
        }
        if let launchIssue { session.status = launchIssue }
    }

    private func layoutPanels() {
        let assistants = session.assistants
        let live = Set(assistants.map(\.id))
        for id in panels.keys where !live.contains(id) {
            panels.removeValue(forKey: id)?.orderOut(nil)
        }
        guard canvas.isVisible,
              let screen = NSScreen.screens.first(where: { Desktop(screen: $0).id == session.desktop.id }) else { return }
        let area = screen.visibleFrame
        let capacity = max(1, Int(area.width / 400))
        let columns = min(assistants.count, capacity)
        let rows = (assistants.count + columns - 1) / columns
        let centerFirst = capacity >= 3 && (2...3).contains(assistants.count)
        let width = min(area.width / CGFloat(centerFirst ? 3 : columns), columns == 1 ? area.width : 510)
        let height = area.height / CGFloat(rows)
        for (index, worker) in assistants.enumerated() {
            let panel = panels[worker.id] ?? CommandPanel(session: session, worker: worker)
            panels[worker.id] = panel
            let row = index / columns
            let count = min(columns, assistants.count - row * columns)
            let offset = centerFirst ? [CGFloat(0), 1, -1][index] : CGFloat(index % columns) - CGFloat(count - 1) / 2
            let top = CGPoint(x: area.midX + offset * width, y: area.maxY - 2 - CGFloat(row) * height)
            worker.cursorHome = CGPoint(x: top.x - screen.frame.minX + 31, y: screen.frame.maxY - top.y + 49)
            let size = CGSize(width: width, height: height)
            if worker.availableSize != size { worker.availableSize = size }
            panel.place(at: top, screen: screen)
            if !hiddenForInput && !panel.isVisible { panel.orderFrontRegardless() }
        }
    }

    @objc private func updateScreen() {
        for worker in session.workers {
            if let side = worker.side, CGDisplayBounds(side.display.id) != side.display.bounds {
                side.close()
            }
        }
        guard canvas.isVisible else { return }
        // Launching an app can resize the Dock without changing the captured display.
        let current = session.desktop
        guard let screen = NSScreen.screens.first(where: { Desktop(screen: $0).id == current.id }),
              CGDisplayBounds(current.id) == current.bounds, screen.frame == current.frame else {
            hide()
            return
        }
        layoutPanels()
    }

    @objc private func show() {
        if NSApp.isHidden { NSApp.unhideWithoutActivation() }
        if let preferences, preferences.isVisible {
            preferences.makeKeyAndOrderFront(nil)
            return
        }
        guard let screen = NSScreen.screens.first(where: { $0.frame.contains(NSEvent.mouseLocation) }) ?? NSScreen.main else { return }
        session.desktop = Desktop(screen: screen)
        canvas.setFrame(screen.frame, display: false)
        canvas.orderFrontRegardless()
        layoutPanels()
    }

    @objc private func hide() {
        session.resetContext()
        canvas.orderOut(nil)
        for panel in panels.values { panel.orderOut(nil) }
    }

    @objc private func toggle() {
        if canvas.isVisible { hide() } else { show() }
    }

    @objc private func toggleCommand() {
        if !canvas.isVisible { show() }
        guard canvas.isVisible else { return }
        if session.compact { session.expand() } else { session.fold() }
    }

    @objc private func stopAll() { session.stop() }

    @objc private func preview() {
        preferences?.close()
        show()
        session.demo()
    }

    @objc private func configure() { openPreferences(voice: false) }

    @objc private func appActivated(_ notification: Notification) {
        guard canvas.isVisible, rulesWindow?.isVisible != true, !hiddenForInput,
              let app = notification.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication,
              app.processIdentifier != getpid(), app.activationPolicy == .regular, app.isActive,
              let name = app.localizedName else { return }
        session.activatedApp(name, bundle: app.bundleIdentifier)
    }

    @objc private func showRules() {
        if rulesWindow == nil {
            let view = RulesView(session: session, memory: session.ruleStore.memory, markers: session.ruleStore.markers)
            let window = NSWindow(contentViewController: NSHostingController(rootView: view))
            window.title = "Airglide Rules"
            window.styleMask = [.titled, .closable]
            window.isReleasedWhenClosed = false
            window.delegate = self
            window.center()
            rulesWindow = window
        }
        NSApp.activate(ignoringOtherApps: true)
        rulesWindow?.makeKeyAndOrderFront(nil)
    }

    @objc private func permissions() {
        openPreferences(voice: false, setup: true)
    }

    @objc private func checkSetup() {
        openPreferences(voice: false, setup: true, check: true)
    }

    private func openPreferences(voice: Bool, setup: Bool = false, check: Bool = false) {
        let draft = session.draft
        // The setup check leaves the session running, so the reply that answered it is read to the end
        // and is back on screen when the setup view closes.
        if !check { session.stop() }
        canvas.orderOut(nil)
        for panel in panels.values { panel.orderOut(nil) }
        session.draft = draft
        if let preferences, preferences.isVisible {
            preferences.makeKeyAndOrderFront(nil)
            NSApp.activate(ignoringOtherApps: true)
            return
        }
        let controller: NSViewController
        if setup {
            let connect = !UserDefaults.standard.bool(forKey: AccessSetup.completedKey)
                && session.models.profiles.isEmpty && session.launchSettings == nil
            let manageModels: () -> Void = { [weak self] in
                self?.preferences?.close()
                DispatchQueue.main.async { self?.configure() }
            }
            controller = NSHostingController(rootView: AccessSetup(settings: { [weak self] in
                self?.session?.settings ?? Settings()
            }, manageModels: manageModels) { [weak self] in
                self?.preferences?.close()
                if connect {
                    DispatchQueue.main.async { self?.configure() }
                }
            })
        } else {
            let view = Preferences(session: session, voice: voice) { [weak self] updated in
                guard let self else { return }
                if let updated { self.session.applyModels(updated) }
                self.preferences?.close()
            }
            controller = NSHostingController(rootView: view)
        }
        let window = NSWindow(contentViewController: controller)
        window.styleMask = [.titled, .closable]
        window.isReleasedWhenClosed = false
        window.title = setup ? (check ? "Airglide Setup" : "Airglide Permissions") : "Airglide Settings"
        window.delegate = self
        window.center()
        preferences = window
        NSApp.activate(ignoringOtherApps: true)
        window.makeKeyAndOrderFront(nil)
    }

    func windowWillClose(_ notification: Notification) {
        if let window = notification.object as? NSWindow, window === rulesWindow {
            rulesWindow = nil
            return
        }
        guard let window = notification.object as? NSWindow, window === preferences else { return }
        preferences = nil
        NSApp.hide(nil)
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.2) { [weak self] in
            guard let self, !canvas.isVisible, preferences == nil else { return }
            show()
        }
    }

    private func menu() {
        item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        item.button?.image = GlideMark.menuImage()
        let menu = NSMenu()
        menu.delegate = self
        menu.addItem(withTitle: "Show or Hide Airglide", action: #selector(toggle), keyEquivalent: "")
        let toggleItem = menu.addItem(withTitle: "Toggle Command Field", action: #selector(toggleCommand), keyEquivalent: "g")
        toggleItem.keyEquivalentModifierMask = [.option, .command]
        menu.addItem(withTitle: "Stop All", action: #selector(stopAll), keyEquivalent: "")
        let pace = NSMenu(title: "Action pace")
        for option in ActionPace.allCases {
            let choice = pace.addItem(withTitle: option.rawValue, action: #selector(changePace(_:)), keyEquivalent: "")
            choice.target = self
            choice.state = option == ActionPace.current ? .on : .off
            choice.toolTip = "Applies to the next desktop input. Model response time depends on the provider."
        }
        menu.addItem(withTitle: pace.title, action: nil, keyEquivalent: "").submenu = pace
        menu.addItem(withTitle: "Play Offline Preview", action: #selector(preview), keyEquivalent: "")
        menu.addItem(.separator())
        menu.addItem(withTitle: "Speak Replies", action: #selector(toggleOutput), keyEquivalent: "")
        menu.addItem(withTitle: "Rules…", action: #selector(showRules), keyEquivalent: "")
        menu.addItem(withTitle: "Check Setup…", action: #selector(checkSetup), keyEquivalent: "")
        menu.addItem(withTitle: "Permissions…", action: #selector(permissions), keyEquivalent: "")
        menu.addItem(withTitle: "Settings…", action: #selector(configure), keyEquivalent: ",")
        menu.addItem(.separator())
        menu.addItem(withTitle: "Quit Airglide", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        for entry in menu.items where !entry.isSeparatorItem { entry.target = self }
        menu.items.last?.target = NSApp
        item.menu = menu
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.item(withTitle: "Speak Replies")?.state = session.output.enabled ? .on : .off
        for entry in menu.items where entry.action == #selector(selectModel(_:)) {
            menu.removeItem(entry)
        }
        let models: [ModelProfile?] = session.models.profiles + [nil]
        for (index, model) in models.enumerated() {
            let entry = menu.insertItem(withTitle: model?.title ?? Provider.demo.rawValue,
                                        action: #selector(selectModel(_:)), keyEquivalent: "", at: index + 3)
            entry.target = self
            entry.representedObject = model
            entry.state = session.launchSettings == nil && session.models.selected == model?.id ? .on : .off
        }
    }

    @objc private func changePace(_ choice: NSMenuItem) {
        guard let option = ActionPace(rawValue: choice.title) else { return }
        ActionPace.current = option
        for entry in choice.menu?.items ?? [] {
            entry.state = entry === choice ? .on : .off
        }
    }

    @objc private func toggleOutput() {
        if preferences?.isVisible != true { session.toggleOutput() }
    }

    @objc private func selectModel(_ sender: NSMenuItem) {
        guard preferences?.isVisible != true else { configure(); return }
        session.switchModel(sender.representedObject as? ModelProfile)
        show()
    }

    private func shortcuts() {
        NotificationCenter.default.addObserver(self, selector: #selector(toggleCommand), name: .toggleBar, object: nil)
        var spec = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        InstallEventHandler(GetApplicationEventTarget(), { _, _, _ in
            NotificationCenter.default.post(name: .toggleBar, object: nil)
            return noErr
        }, 1, &spec, nil, nil)
        let id = EventHotKeyID(signature: 0x41474C44, id: 1)
        RegisterEventHotKey(UInt32(kVK_ANSI_G), UInt32(cmdKey | optionKey), id,
                            GetApplicationEventTarget(), 0, &hotKey)
        NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard let self, event.window is CommandPanel else { return event }
            if event.keyCode == kVK_Escape {
                if !self.session.compact { self.session.fold() }
                else if self.session.active { self.session.stop() }
                else { self.hide() }
                return nil
            }
            if event.modifierFlags.contains(.command), event.charactersIgnoringModifiers == "d" {
                self.session.toggleMic()
                return nil
            }
            return event
        }
    }
}
