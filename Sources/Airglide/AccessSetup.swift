import AppKit
import SwiftUI

struct AccessSetup: View {
    static let completedKey = "finishedAccessSetup"
    static let automaticKey = "automaticDesktopActions"

    static func needsSetup(defaults: UserDefaults = .standard) -> Bool {
        !defaults.bool(forKey: completedKey)
    }

    let close: () -> Void
    private let manageModels: () -> Void
    @AppStorage(AccessSetup.automaticKey) private var automatic = false
    @StateObject private var coordinator = PermissionsCoordinator()
    @StateObject private var check: SetupCheckModel
    @State private var showWalkthrough = false

    /// The setup check reads the chosen model from settings. Manage Models leaves this view for the model editor.
    init(settings: @escaping @MainActor () -> Settings = { Settings() },
         manageModels: @escaping () -> Void = {},
         close: @escaping () -> Void) {
        self.close = close
        self.manageModels = manageModels
        _check = StateObject(wrappedValue: SetupCheckModel(settings: settings))
    }

    private var findings: [SetupFinding] {
        SetupCheck.findings(check.facts(permissions: coordinator.snapshot))
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            header
            checkBanner
            Divider()
            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    sectionHeader("Desktop visibility and control",
                                  subtitle: "Granted separately in macOS Privacy & Security.")
                    permissionRow(.screenRecording)
                    permissionRow(.accessibility)
                    Divider()
                    sectionHeader("Voice input (optional)",
                                  subtitle: "Skip voice to use typed prompts immediately.")
                    permissionRow(.microphone)
                    permissionRow(.speechRecognition)
                }
                .disabled(coordinator.setupAll)
            }
            // The findings above already name what to fix, so a long list leaves less room here.
            .frame(maxHeight: findings.count > 2 ? 230 : 330)

            if coordinator.setupAll && coordinator.waitingForSettings {
                HStack(spacing: 10) {
                    Text("Enable Airglide in System Settings, then return here.")
                        .font(.callout)
                    Spacer()
                    Button("Reveal App") { coordinator.revealAppInFinder() }
                    Button("Next") { coordinator.advanceFromSettingsWait() }
                }
                .padding(10)
                .background(.quaternary.opacity(0.6), in: RoundedRectangle(cornerRadius: 8))
            }

            if !coordinator.statusMessage.isEmpty {
                Text(coordinator.statusMessage)
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            if coordinator.snapshot.needsRelaunchHint {
                HStack(spacing: 10) {
                    Image(systemName: "arrow.clockwise.circle")
                        .foregroundStyle(.orange)
                    Text("Screen Recording changes on macOS may require relaunching Airglide to take effect.")
                        .font(.callout)
                        .fixedSize(horizontal: false, vertical: true)
                    Spacer()
                    Button("Relaunch") { coordinator.relaunchApp() }
                }
                .padding(10)
                .background(Color.orange.opacity(0.1), in: RoundedRectangle(cornerRadius: 8))
            }

            Divider()
            VStack(alignment: .leading, spacing: 5) {
                Toggle("Run desktop actions without asking each time", isOn: $automatic)
                Text("Applies to every model with desktop actions enabled. It can open apps, click, scroll and type in your active window. Use Stop to cancel.")
                    .foregroundStyle(.secondary).font(.callout).fixedSize(horizontal: false, vertical: true)
            }

            DisclosureGroup("Quick walkthrough & shortcuts", isExpanded: $showWalkthrough) {
                VStack(alignment: .leading, spacing: 6) {
                    Text("• Press ⌥⌘G from any app to show or fold the compact mark; press ⌘D to toggle the mic.")
                    Text("• Start with a typed prompt (for example, \"Open TextEdit\" or \"Design a prop plane\"), switch to voice for follow-ups, or use Stop anytime.")
                    Text("• Choose \"Play Offline Preview\" in the menu bar to watch the silent visual walkthrough without an API key or microphone.")
                    Text("• Say or type \"check my setup\" anytime to see what’s missing.")
                }
                .font(.callout)
                .foregroundStyle(.secondary)
                .padding(.top, 4)
            }

            Divider()
            HStack {
                Text("Revisit from Airglide → Check Setup…").foregroundStyle(.secondary)
                Spacer()
                Button("Refresh") {
                    coordinator.refresh()
                    check.refresh()
                }
                if !coordinator.snapshot.allGranted {
                    Button("Skip for now") { finish() }
                }
                Button("Continue") { finish() }
                    .keyboardShortcut(.defaultAction)
                    .controlSize(.large)
            }
        }
        .padding(24)
        .frame(width: 640)
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            coordinator.refresh()
            check.refresh()
        }
        .onDisappear {
            coordinator.cancelSetupAll()
            check.cancelTest()
        }
    }

    private var header: some View {
        HStack(spacing: 14) {
            Image(nsImage: NSApp.applicationIconImage)
                .resizable()
                .frame(width: 56, height: 56)
            VStack(alignment: .leading, spacing: 4) {
                Text("Set up Airglide").font(.title.bold())
                Text("Grant only what you need now, or skip and continue with typed commands.")
                    .foregroundStyle(.secondary)
            }
            Spacer()
            if !coordinator.setupAll && !coordinator.snapshot.allGranted {
                Button("Set up all") { coordinator.startSetupAll() }
                    .buttonStyle(.borderedProminent)
            } else if coordinator.setupAll {
                Button("Stop setup") { coordinator.cancelSetupAll() }
            }
        }
    }

    /// What the setup check found, most important first, each with the one thing that fixes it.
    private var checkBanner: some View {
        let facts = check.facts(permissions: coordinator.snapshot)
        let findings = SetupCheck.findings(facts)
        let showsTest = check.test == .testing
            || (SetupCheck.canTest(facts) && !findings.contains(where: { $0.fix == .testAgain }))
        return VStack(alignment: .leading, spacing: 10) {
            if findings.isEmpty {
                HStack(alignment: .top, spacing: 10) {
                    Image(systemName: "checkmark.shield.fill")
                        .foregroundStyle(Color.green)
                        .padding(.top, 2)
                    Text(SetupCheck.allGood)
                        .font(.callout)
                    Spacer()
                }
            }
            ForEach(findings) { finding in
                findingRow(finding)
            }
            if showsTest {
                testRow
            }
        }
        .padding(10)
        .background(.quaternary.opacity(0.45), in: RoundedRectangle(cornerRadius: 8))
        .disabled(coordinator.setupAll)
    }

    private func findingRow(_ finding: SetupFinding) -> some View {
        HStack(alignment: .top, spacing: 10) {
            Image(systemName: icon(for: finding.kind))
                .foregroundStyle(finding.isSwitch ? Color.secondary : Color.orange)
                .frame(width: 18)
                .padding(.top, 2)
            VStack(alignment: .leading, spacing: 2) {
                Text(finding.title)
                    .font(.callout.weight(.semibold))
                Text(finding.effect)
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            Spacer()
            Button(finding.fix.button) { apply(finding.fix) }
                .disabled(check.test == .testing && finding.fix == .testAgain)
                .accessibilityLabel(finding.fix.button + " · " + finding.title)
        }
    }

    /// Tests the chosen model only when clicked, with the same request as Manage Models.
    private var testRow: some View {
        HStack(spacing: 8) {
            if check.test == .testing {
                ProgressView().controlSize(.small)
            } else {
                Button("Test Connection") { check.startTest() }
            }
            Text(check.note)
                .font(.caption)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            Spacer()
            if check.test == .testing {
                Button("Cancel") { check.cancelTest() }
            }
        }
    }

    private func icon(for kind: SetupFinding.Kind) -> String {
        switch kind {
        case .accessibility: return PermissionKind.accessibility.icon
        case .screenRecording: return PermissionKind.screenRecording.icon
        case .microphone: return PermissionKind.microphone.icon
        case .speechRecognition: return PermissionKind.speechRecognition.icon
        case .noModel: return "square.stack.3d.up"
        case .key, .keyRefused: return "key"
        case .screenContext: return "eye.slash"
        case .actions: return "hand.tap"
        default: return "exclamationmark.triangle"
        }
    }

    private func apply(_ fix: SetupFix) {
        switch fix {
        case .enable(let kind):
            Task { await coordinator.request(kind) }
        case .openSettings(let kind):
            coordinator.openSettings(for: kind)
        case .manageModels:
            coordinator.cancelSetupAll()
            UserDefaults.standard.set(true, forKey: Self.completedKey)
            manageModels()
        case .testAgain:
            check.startTest()
        }
    }

    private func sectionHeader(_ title: String, subtitle: String) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(title).font(.subheadline.weight(.semibold))
            Text(subtitle).font(.caption).foregroundStyle(.secondary)
        }
    }

    private func permissionRow(_ kind: PermissionKind) -> some View {
        let status = coordinator.snapshot.status(for: kind)
        return VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 14) {
                Image(systemName: kind.icon).font(.title2).frame(width: 30)
                VStack(alignment: .leading, spacing: 3) {
                    Text(kind.title).font(.headline)
                    Text(kind.detail)
                        .font(.callout)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                Spacer()
                switch status.grant {
                case .granted:
                    Label("Enabled", systemImage: "checkmark.circle.fill")
                        .foregroundStyle(.green)
                case .notDetermined:
                    Button("Enable") {
                        Task { await coordinator.request(kind) }
                    }
                    .accessibilityLabel("Enable \(kind.title)")
                case .needsSettings, .denied:
                    HStack(spacing: 6) {
                        if status.canRevealApp {
                            Button("Reveal App") { coordinator.revealAppInFinder() }
                                .help("Show Airglide.app in Finder to drag into System Settings")
                        }
                        Button("Open Settings") { coordinator.openSettings(for: kind) }
                    }
                case .restricted:
                    Label("Restricted", systemImage: "lock.fill")
                        .foregroundStyle(.secondary)
                }
            }
            if let hint = status.recoveryHint {
                Text(hint)
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .padding(.leading, 44)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    private func finish() {
        coordinator.cancelSetupAll()
        UserDefaults.standard.set(true, forKey: Self.completedKey)
        close()
    }
}
