import XCTest
@testable import Airglide

@MainActor
private final class MockWorkspaceDriver: WorkspaceDriver {
    struct Step {
        var running: [RunningAppHandle]
        var workspace: Workspace
        var contentOverride: WindowContentState?
    }

    var steps: [Step]
    var urls: [String: URL]
    var axTrusted = true
    var minimizedPids: Set<pid_t> = []
    var unhideCalls: [pid_t] = []
    var activateCalls: [pid_t] = []
    var openCalls: [URL] = []
    var restoreCalls: [pid_t] = []
    var sleepCalls = 0
    var onSleep: ((Int) -> Void)?
    var openDelay: Duration = .zero

    private var stepIndex = 0
    private var virtualNow = ContinuousClock().now

    init(steps: [Step], urls: [String: URL] = [:]) {
        self.steps = steps
        self.urls = urls
    }

    private var current: Step {
        steps[min(stepIndex, max(0, steps.count - 1))]
    }

    func runningApps(bundle: String) -> [RunningAppHandle] {
        current.running.filter { $0.bundle.caseInsensitiveCompare(bundle) == .orderedSame }
    }

    func unhide(pid: pid_t) -> Bool {
        unhideCalls.append(pid)
        return true
    }

    func restoreMinimized(pid: pid_t) -> (restored: Bool, accessibilityAvailable: Bool) {
        restoreCalls.append(pid)
        guard axTrusted else { return (false, false) }
        if minimizedPids.remove(pid) != nil {
            return (true, true)
        }
        return (false, true)
    }

    func activate(pid: pid_t) -> Bool {
        activateCalls.append(pid)
        return true
    }

    func applicationURL(bundle: String, preferredURL: URL?) -> URL? {
        preferredURL ?? urls[bundle]
    }

    func openApplication(at url: URL) async throws -> RunningAppHandle {
        openCalls.append(url)
        if openDelay > .zero {
            try await Task.sleep(for: openDelay)
        }
        if stepIndex + 1 < steps.count {
            stepIndex += 1
        }
        if let match = current.running.first {
            return match
        }
        return RunningAppHandle(pid: 999, bundle: "", localizedName: url.deletingPathExtension().lastPathComponent,
                                isActive: false, isHidden: false, isFinishedLaunching: false)
    }

    func snapshot(bounds: CGRect) -> Workspace {
        current.workspace
    }

    func inspectContent(target: AppTarget, handle: RunningAppHandle, workspace: Workspace,
                        minimumWindowSize: CGFloat, expectedTitle: String?) -> WindowContentState {
        if let override = current.contentOverride {
            return override
        }
        guard workspace.isFrontmost(bundle: target.bundle) else {
            let wrongTitle = workspace.primaryWindow(for: workspace.front)?.title
            return .wrongApp(actualName: workspace.frontName, actualBundle: workspace.frontBundle,
                             actualWindowTitle: wrongTitle?.isEmpty == true ? nil : wrongTitle)
        }
        guard let window = workspace.visibleWindows(for: handle.pid, minimumSize: minimumWindowSize).first else {
            return .noVisibleWindow
        }
        guard handle.isFinishedLaunching else {
            return .loading(reason: "launching")
        }
        if window.title.lowercased().contains("loading") {
            return .loading(reason: window.title)
        }
        if let expectedTitle, !expectedTitle.isEmpty {
            if window.title.isEmpty {
                return .loading(reason: "waiting for \(expectedTitle)")
            }
            if !window.title.lowercased().contains(expectedTitle.lowercased()) {
                return .existingTabMismatch(actualTitle: window.title, expectedTitle: expectedTitle)
            }
        }
        return .usable(window: window, menuTitle: axTrusted ? target.name : nil,
                       controlCount: axTrusted ? 6 : 0, accessibilityVerified: axTrusted)
    }

    func sleep(_ duration: Duration) async throws {
        try Task.checkCancellation()
        sleepCalls += 1
        virtualNow = virtualNow.advanced(by: duration)
        if stepIndex + 1 < steps.count {
            stepIndex += 1
        }
        onSleep?(sleepCalls)
        await Task.yield()
    }

    func now() -> ContinuousClock.Instant {
        virtualNow
    }
}

final class WorkspaceTargetingTests: XCTestCase {
    private let screenBounds = CGRect(x: 0, y: 0, width: 1440, height: 900)

    private func fixtureCatalog() -> AppCatalog {
        let installed: [AppEntry] = [
            AppEntry(name: "Photo Booth", bundle: "com.apple.PhotoBooth",
                     url: URL(fileURLWithPath: "/System/Applications/Photo Booth.app"),
                     aliases: ["photobooth"], isInstalled: true),
            AppEntry(name: "Photos", bundle: "com.apple.Photos",
                     url: URL(fileURLWithPath: "/System/Applications/Photos.app"),
                     isInstalled: true, isRunning: true, pid: 101),
            AppEntry(name: "Google Chrome", bundle: "com.google.Chrome",
                     url: URL(fileURLWithPath: "/Applications/Google Chrome.app"),
                     aliases: ["chrome"], isInstalled: true, isRunning: true, pid: 202),
            AppEntry(name: "TextEdit", bundle: "com.apple.TextEdit",
                     url: URL(fileURLWithPath: "/System/Applications/TextEdit.app"),
                     aliases: ["text edit"], isInstalled: true),
            AppEntry(name: "Adobe Premiere Pro 2025", bundle: "com.adobe.PremierePro.25",
                     url: URL(fileURLWithPath: "/Applications/Adobe Premiere Pro 2025/Adobe Premiere Pro 2025.app"),
                     aliases: ["premiere", "premiere pro"], isInstalled: true),
            AppEntry(name: "Shader Tool", bundle: "dev.example.ShaderTool",
                     url: URL(fileURLWithPath: "/Applications/Shader Tool.app"),
                     isInstalled: true)
        ]
        return AppCatalog.merged(installed: installed, running: [], known: AppCatalog.builtInKnown)
    }

    @MainActor
    func testResolutionAliasesBundleIdentityMultilingualAndConservativeRejection() {
        let catalog = fixtureCatalog()

        // Exact name, alias, normalized name, bundle ID, multilingual CJK, and article stripping
        XCTAssertEqual(AppTarget.resolveResult("打开 Photo Booth", catalog: catalog).target?.bundle, "com.apple.PhotoBooth")
        XCTAssertEqual(AppTarget.resolveResult("Could you please open photobooth?", catalog: catalog).target?.bundle, "com.apple.PhotoBooth")
        XCTAssertEqual(AppTarget.resolveResult("open com.apple.PhotoBooth", catalog: catalog).target?.bundle, "com.apple.PhotoBooth")
        XCTAssertEqual(AppTarget.resolveResult("switch to chrome", catalog: catalog).target?.bundle, "com.google.Chrome")
        XCTAssertEqual(AppTarget.resolveResult("Open the shader tool", catalog: catalog).target?.bundle, "dev.example.ShaderTool")
        XCTAssertEqual(AppTarget.resolveResult("Hey Airglide, open Text Edit app please", catalog: catalog).target?.bundle, "com.apple.TextEdit")

        // Web destination
        if case let .webDestination(web) = AppTarget.resolveResult("Can you go to 2048?", catalog: catalog) {
            XCTAssertEqual(web.host, "play2048.co")
            XCTAssertEqual(web.expectedTitle, "2048")
        } else {
            XCTFail("Expected webDestination for 'Can you go to 2048?'")
        }

        // Conservative rejections
        XCTAssertEqual(AppTarget.resolveResult("Don't open Safari", catalog: catalog), .notAnAppRequest)
        XCTAssertEqual(AppTarget.resolveResult("Open Safari and search", catalog: catalog), .notAnAppRequest)
        XCTAssertEqual(AppTarget.resolveResult("Open that", catalog: catalog), .notAnAppRequest)
        XCTAssertEqual(AppTarget.resolveResult("Open the photo", catalog: catalog), .notAnAppRequest)
        XCTAssertEqual(AppTarget.resolveResult("不要打开 Photo Booth", catalog: catalog), .notAnAppRequest)
    }

    @MainActor
    func testPhotosVersusPhotoBoothDisambiguationAndExactNameFailures() {
        let catalog = fixtureCatalog()

        // Photo Booth never resolves to Photos, and Photos never resolves to Photo Booth
        XCTAssertEqual(AppTarget.resolveResult("open Photo Booth", catalog: catalog).target?.bundle, "com.apple.PhotoBooth")
        XCTAssertEqual(AppTarget.resolveResult("open Photos", catalog: catalog).target?.bundle, "com.apple.Photos")

        // Ambiguous prefix returns structured ambiguity + offline UserIssue
        let ambiguous = AppTarget.resolveResult("open Photo", catalog: catalog)
        if case let .ambiguous(query, candidates) = ambiguous {
            XCTAssertEqual(query, "Photo")
            let bundles = Set(candidates.map(\.bundle))
            XCTAssertTrue(bundles.contains("com.apple.PhotoBooth"))
            XCTAssertTrue(bundles.contains("com.apple.Photos"))
            XCTAssertNotNil(ambiguous.failureIssue?.localizedDescription)
        } else {
            XCTFail("Expected ambiguous resolution for 'open Photo', got \(ambiguous)")
        }
        XCTAssertThrowsError(try AppTarget.resolveOrFail("open Photo", catalog: catalog))

        // Missing host returns exact-name failure suitable for local offline route
        let missing = AppTarget.resolveResult("open Balatro", catalog: catalog)
        if case let .missing(query, _) = missing {
            XCTAssertEqual(query, "Balatro")
            XCTAssertTrue(missing.failureIssue?.localizedDescription.contains("Balatro") == true)
        } else {
            XCTFail("Expected missing resolution for 'open Balatro', got \(missing)")
        }
        XCTAssertThrowsError(try AppTarget.resolveOrFail("open Balatro", catalog: catalog))
    }

    @MainActor
    func testReuseAlreadyOpenHiddenMinimizedAndInactiveRunningTarget() async throws {
        let target = AppTarget(name: "TextEdit", bundle: "com.apple.TextEdit",
                               url: URL(fileURLWithPath: "/System/Applications/TextEdit.app"))
        let win = WindowState(pid: 50, id: 1, bounds: CGRect(x: 100, y: 100, width: 800, height: 600), title: "Notes.rtf")

        // 1. Hidden running process -> unhide + activate without calling openApplication
        let hiddenHandle = RunningAppHandle(pid: 50, bundle: target.bundle, localizedName: "TextEdit",
                                            isActive: false, isHidden: true, isFinishedLaunching: true)
        let visibleHandle = RunningAppHandle(pid: 50, bundle: target.bundle, localizedName: "TextEdit",
                                             isActive: true, isHidden: false, isFinishedLaunching: true)
        let hiddenDriver = MockWorkspaceDriver(steps: [
            .init(running: [hiddenHandle], workspace: Workspace(front: 10, frontName: "Finder", frontBundle: "com.apple.finder", windows: [])),
            .init(running: [visibleHandle], workspace: Workspace(front: 50, frontName: "TextEdit", frontBundle: target.bundle, windows: [win]))
        ])
        let hiddenOutcome = try await target.openWithOutcome(bounds: screenBounds, driver: hiddenDriver)
        XCTAssertTrue(hiddenOutcome.reusedProcess)
        XCTAssertEqual(hiddenDriver.unhideCalls, [50])
        XCTAssertEqual(hiddenDriver.openCalls.count, 0)
        XCTAssertTrue(hiddenOutcome.content.isUsable)

        // 2. Minimized running process -> restoreMinimized without spawning a second process
        let bgHandle = RunningAppHandle(pid: 50, bundle: target.bundle, localizedName: "TextEdit",
                                        isActive: false, isHidden: false, isFinishedLaunching: true)
        let minDriver = MockWorkspaceDriver(steps: [
            .init(running: [bgHandle], workspace: Workspace(front: 10, frontName: "Finder", frontBundle: "com.apple.finder", windows: [])),
            .init(running: [visibleHandle], workspace: Workspace(front: 50, frontName: "TextEdit", frontBundle: target.bundle, windows: [win]))
        ])
        minDriver.minimizedPids = [50]
        let minOutcome = try await target.openWithOutcome(bounds: screenBounds, driver: minDriver)
        XCTAssertTrue(minOutcome.reusedProcess)
        XCTAssertEqual(minDriver.restoreCalls, [50])
        XCTAssertEqual(minDriver.openCalls.count, 0)

        // 3. Inactive running target with 0 windows -> reopen via LaunchServices (no second process)
        let reopenDriver = MockWorkspaceDriver(steps: [
            .init(running: [bgHandle], workspace: Workspace(front: 10, frontName: "Finder", frontBundle: "com.apple.finder", windows: [])),
            .init(running: [visibleHandle], workspace: Workspace(front: 50, frontName: "TextEdit", frontBundle: target.bundle, windows: [win]))
        ])
        let reopenOutcome = try await target.openWithOutcome(bounds: screenBounds, driver: reopenDriver)
        XCTAssertTrue(reopenOutcome.reusedProcess)
        XCTAssertEqual(reopenDriver.openCalls.count, 1)
        XCTAssertTrue(reopenOutcome.content.isUsable)
    }

    @MainActor
    func testSlowLaunchAndLoadingToUsableVerification() async throws {
        // Photo Booth cold launch -> launching -> dark camera preview -> live usable preview
        let target = AppTarget(name: "Photo Booth", bundle: "com.apple.PhotoBooth",
                               url: URL(fileURLWithPath: "/System/Applications/Photo Booth.app"))
        let launching = RunningAppHandle(pid: 77, bundle: target.bundle, localizedName: "Photo Booth",
                                         isActive: true, isHidden: false, isFinishedLaunching: false)
        let launched = RunningAppHandle(pid: 77, bundle: target.bundle, localizedName: "Photo Booth",
                                        isActive: true, isHidden: false, isFinishedLaunching: true)
        let win = WindowState(pid: 77, id: 9, bounds: CGRect(x: 200, y: 120, width: 900, height: 640), title: "Photo Booth")
        let frontWS = Workspace(front: 77, frontName: "Photo Booth", frontBundle: target.bundle, windows: [win])

        let driver = MockWorkspaceDriver(steps: [
            .init(running: [], workspace: Workspace(front: 10, frontName: "Finder", frontBundle: "com.apple.finder", windows: [])),
            .init(running: [launching], workspace: frontWS),
            .init(running: [launched], workspace: frontWS, contentOverride: .loading(reason: "camera preview initializing")),
            .init(running: [launched], workspace: frontWS, contentOverride: .usable(window: win, menuTitle: "Photo Booth", controlCount: 4, accessibilityVerified: true))
        ])

        var policy = AppLaunchPolicy.default
        policy.pollInterval = .milliseconds(20)
        let outcome = try await target.openWithOutcome(bounds: screenBounds, prompt: "打开 Photo Booth",
                                                       policy: policy, driver: driver)
        XCTAssertTrue(outcome.content.isUsable)
        XCTAssertEqual(driver.openCalls.count, 1)
        XCTAssertTrue(outcome.events.contains(.contentStateObserved(.loading(reason: "launching"))))
        XCTAssertTrue(outcome.events.contains(.contentStateObserved(.loading(reason: "camera preview initializing"))))
    }

    @MainActor
    func testBrowserExistingTabMismatchVersusMatchingTab() async throws {
        // Distinguish existing unrelated tab, loading screen, and playable 2048 board
        let chrome = AppTarget(name: "Google Chrome", bundle: "com.google.Chrome",
                               url: URL(fileURLWithPath: "/Applications/Google Chrome.app"))
        let handle = RunningAppHandle(pid: 202, bundle: chrome.bundle, localizedName: "Google Chrome",
                                      isActive: true, isHidden: false, isFinishedLaunching: true)
        let wrongTabWin = WindowState(pid: 202, id: 11, bounds: CGRect(x: 0, y: 25, width: 1440, height: 875), title: "New Tab")
        let loadingWin = WindowState(pid: 202, id: 11, bounds: CGRect(x: 0, y: 25, width: 1440, height: 875), title: "Loading...")
        let boardWin = WindowState(pid: 202, id: 11, bounds: CGRect(x: 0, y: 25, width: 1440, height: 875), title: "2048")

        var policy = AppLaunchPolicy.default
        policy.expectedTitle = "2048"

        // Existing tab mismatch is detected cleanly without falsely claiming usable board
        let mismatchDriver = MockWorkspaceDriver(steps: [
            .init(running: [handle], workspace: Workspace(front: 202, frontName: "Google Chrome", frontBundle: chrome.bundle, windows: [wrongTabWin]))
        ])
        let mismatchOutcome = try await chrome.openWithOutcome(bounds: screenBounds, policy: policy, driver: mismatchDriver)
        XCTAssertEqual(mismatchOutcome.content, .existingTabMismatch(actualTitle: "New Tab", expectedTitle: "2048"))

        // Loading screen transitions to playable 2048 board
        let loadingDriver = MockWorkspaceDriver(steps: [
            .init(running: [handle], workspace: Workspace(front: 202, frontName: "Google Chrome", frontBundle: chrome.bundle, windows: [loadingWin])),
            .init(running: [handle], workspace: Workspace(front: 202, frontName: "Google Chrome", frontBundle: chrome.bundle, windows: [boardWin]))
        ])
        let readyOutcome = try await chrome.openWithOutcome(bounds: screenBounds, policy: policy, driver: loadingDriver)
        XCTAssertTrue(readyOutcome.content.isUsable)
        XCTAssertTrue(readyOutcome.events.contains(.contentStateObserved(.loading(reason: "Loading..."))))
    }

    @MainActor
    func testWrongAppRecoveryAndSeparateEvidenceWithInFlightRepeat() async throws {
        // Photos is in front when user asks for Photo Booth, user repeats "Photo Booth" while launching.
        let photoBooth = AppTarget(name: "Photo Booth", bundle: "com.apple.PhotoBooth",
                                   url: URL(fileURLWithPath: "/System/Applications/Photo Booth.app"))
        let photosWin = WindowState(pid: 101, id: 5, bounds: CGRect(x: 40, y: 40, width: 1000, height: 700), title: "Library")
        let boothWin = WindowState(pid: 303, id: 8, bounds: CGRect(x: 120, y: 80, width: 900, height: 620), title: "Photo Booth")
        let boothHandle = RunningAppHandle(pid: 303, bundle: photoBooth.bundle, localizedName: "Photo Booth",
                                           isActive: true, isHidden: false, isFinishedLaunching: true)

        let photosFront = Workspace(front: 101, frontName: "Photos", frontBundle: "com.apple.Photos", windows: [photosWin])
        let boothFront = Workspace(front: 303, frontName: "Photo Booth", frontBundle: photoBooth.bundle, windows: [boothWin, photosWin])

        let driver = MockWorkspaceDriver(steps: [
            .init(running: [], workspace: photosFront),
            .init(running: [boothHandle], workspace: photosFront), // Photos still in front right after launch
            .init(running: [boothHandle], workspace: boothFront)   // Recovered to Photo Booth
        ])
        driver.openDelay = .milliseconds(40)

        var policy = AppLaunchPolicy.default
        policy.pollInterval = .milliseconds(150)
        policy.recoveryCooldown = .milliseconds(100)

        let launchPolicy = policy
        let coordinator = AppLaunchCoordinator()
        async let first = photoBooth.openWithOutcome(bounds: screenBounds, prompt: "打开 Photo Booth",
                                                     policy: launchPolicy, driver: driver, coordinator: coordinator)
        try await Task.sleep(for: .milliseconds(10))
        async let second = photoBooth.openWithOutcome(bounds: screenBounds, prompt: "Photo Booth",
                                                      policy: launchPolicy, driver: driver, coordinator: coordinator)

        let (outcome1, outcome2) = try await (first, second)
        XCTAssertTrue(outcome1.recoveredFromWrongApp)
        XCTAssertTrue(outcome1.content.isUsable)
        XCTAssertEqual(driver.openCalls.count, 1, "Repeat request must coalesce instead of spawning a second launch")
        XCTAssertTrue(outcome1.events.contains(.wrongAppObserved(name: "Photos", bundle: "com.apple.Photos", pid: 101, windowTitle: "Library")))
        XCTAssertTrue(outcome1.events.contains(.repeatRequestObserved(prompt: "Photo Booth", whileInFlight: true)))
        XCTAssertTrue(outcome1.events.contains(.recovered(fromBundle: "com.apple.Photos", toBundle: "com.apple.PhotoBooth", pid: 303)))
        XCTAssertTrue(outcome2.events.contains(.repeatRequestObserved(prompt: "Photo Booth", whileInFlight: true)))
    }

    @MainActor
    func testDeniedAccessibilityStillVerifiesFrontmostWindow() async throws {
        let notes = AppTarget(name: "Notes", bundle: "com.apple.Notes",
                              url: URL(fileURLWithPath: "/System/Applications/Notes.app"))
        let handle = RunningAppHandle(pid: 88, bundle: notes.bundle, localizedName: "Notes",
                                      isActive: true, isHidden: false, isFinishedLaunching: true)
        let win = WindowState(pid: 88, id: 12, bounds: CGRect(x: 60, y: 60, width: 700, height: 500), title: "All iCloud")

        let driver = MockWorkspaceDriver(steps: [
            .init(running: [handle], workspace: Workspace(front: 88, frontName: "Notes", frontBundle: notes.bundle, windows: [win]))
        ])
        driver.axTrusted = false

        let outcome = try await notes.openWithOutcome(bounds: screenBounds, driver: driver)
        if case let .usable(window, menuTitle, controlCount, axVerified) = outcome.content {
            XCTAssertEqual(window.pid, 88)
            XCTAssertNil(menuTitle)
            XCTAssertEqual(controlCount, 0)
            XCTAssertFalse(axVerified)
        } else {
            XCTFail("Expected usable outcome with accessibilityVerified=false, got \(outcome.content)")
        }
    }

    @MainActor
    func testCancellationStopsLaunchAndPreventsExtraSideEffects() async throws {
        let target = AppTarget(name: "Photo Booth", bundle: "com.apple.PhotoBooth",
                               url: URL(fileURLWithPath: "/System/Applications/Photo Booth.app"))
        let launching = RunningAppHandle(pid: 77, bundle: target.bundle, localizedName: "Photo Booth",
                                         isActive: true, isHidden: false, isFinishedLaunching: false)
        let win = WindowState(pid: 77, id: 9, bounds: CGRect(x: 200, y: 120, width: 900, height: 640), title: "Photo Booth")
        let ws = Workspace(front: 77, frontName: "Photo Booth", frontBundle: target.bundle, windows: [win])

        let driver = MockWorkspaceDriver(steps: [
            .init(running: [], workspace: Workspace(front: 10, frontName: "Finder", frontBundle: "com.apple.finder", windows: [])),
            .init(running: [launching], workspace: ws)
        ])

        var policy = AppLaunchPolicy.default
        policy.timeout = .seconds(10)
        policy.pollInterval = .milliseconds(25)

        let task = Task { @MainActor in
            try await target.openWithOutcome(bounds: screenBounds, policy: policy, driver: driver)
        }
        driver.onSleep = { count in
            if count == 2 { task.cancel() }
        }

        do {
            _ = try await task.value
            XCTFail("Expected CancellationError")
        } catch is CancellationError {
            XCTAssertLessThanOrEqual(driver.sleepCalls, 3)
        }
    }

    @MainActor
    func testMissingHostThrowsActionableError() async {
        let missing = AppTarget(name: "Balatro", bundle: "com.playstack.balatro")
        let driver = MockWorkspaceDriver(steps: [
            .init(running: [], workspace: Workspace(front: 10, frontName: "Finder", frontBundle: "com.apple.finder", windows: []))
        ])
        do {
            _ = try await missing.openWithOutcome(bounds: screenBounds, driver: driver)
            XCTFail("Expected UserIssue for missing app")
        } catch let issue as UserIssue {
            XCTAssertEqual(issue.localizedDescription, "Balatro isn’t installed.")
        } catch {
            XCTFail("Unexpected error: \(error)")
        }
    }

    @MainActor
    func testRetryExhaustionOnPersistentWrongAppAndChangedTarget() async {
        let photoBooth = AppTarget(name: "Photo Booth", bundle: "com.apple.PhotoBooth",
                                   url: URL(fileURLWithPath: "/System/Applications/Photo Booth.app"))
        let photosWin = WindowState(pid: 101, id: 5, bounds: CGRect(x: 40, y: 40, width: 1000, height: 700), title: "Photos")
        let boothHandle = RunningAppHandle(pid: 303, bundle: photoBooth.bundle, localizedName: "Photo Booth",
                                           isActive: false, isHidden: false, isFinishedLaunching: true)
        let photosFront = Workspace(front: 101, frontName: "Photos", frontBundle: "com.apple.Photos", windows: [photosWin])

        let driver = MockWorkspaceDriver(steps: [
            .init(running: [boothHandle], workspace: photosFront)
        ])
        var policy = AppLaunchPolicy.default
        policy.timeout = .milliseconds(300)
        policy.pollInterval = .milliseconds(50)
        policy.recoveryCooldown = .milliseconds(100)
        policy.maxRecoveryAttempts = 2

        do {
            _ = try await photoBooth.openWithOutcome(bounds: screenBounds, policy: policy, driver: driver)
            XCTFail("Expected timeout error when wrong app stays in front")
        } catch let issue as UserIssue {
            XCTAssertTrue(issue.localizedDescription.contains("Photos"))
            XCTAssertEqual(driver.activateCalls.count, 2, "Recovery retries should be bounded by maxRecoveryAttempts")
        } catch {
            XCTFail("Unexpected error: \(error)")
        }

        // Workspace.matches detects changed front app, moved window, and tolerates title updates on the same window
        let click = Action(action: .click, x: 0.5, y: 0.5)
        let w1 = WindowState(pid: 303, id: 8, bounds: CGRect(x: 100, y: 100, width: 1000, height: 700), title: "Photo Booth")
        let w1Retitled = WindowState(pid: 303, id: 8, bounds: CGRect(x: 100, y: 100, width: 1000, height: 700), title: "Photo Booth - Live")
        let w1Moved = WindowState(pid: 303, id: 8, bounds: CGRect(x: 200, y: 100, width: 1000, height: 700), title: "Photo Booth")

        let before = Workspace(front: 303, frontName: "Photo Booth", frontBundle: "com.apple.PhotoBooth", windows: [w1])
        let retitled = Workspace(front: 303, frontName: "Photo Booth", frontBundle: "com.apple.PhotoBooth", windows: [w1Retitled])
        let moved = Workspace(front: 303, frontName: "Photo Booth", frontBundle: "com.apple.PhotoBooth", windows: [w1Moved])
        let switched = Workspace(front: 101, frontName: "Photos", frontBundle: "com.apple.Photos", windows: [photosWin, w1])

        XCTAssertTrue(before.matches(retitled, step: click, bounds: screenBounds))
        XCTAssertFalse(before.matches(moved, step: click, bounds: screenBounds))
        XCTAssertFalse(before.matches(switched, step: click, bounds: screenBounds))
    }

    @MainActor
    func testLiveMacCatalogResolution() {
        AppCatalog.invalidateCache()
        XCTAssertEqual(AppTarget.resolve("打开 Photo Booth")?.bundle, "com.apple.PhotoBooth")
        XCTAssertEqual(AppTarget.resolve("open Photos")?.bundle, "com.apple.Photos")
        XCTAssertEqual(AppTarget.resolve("open com.apple.TextEdit")?.bundle, "com.apple.TextEdit")
        if case .ambiguous = AppTarget.resolveResult("open Photo") {
            // Expected on macOS where both Photo Booth and Photos exist in /System/Applications
        } else {
            XCTFail("Expected 'open Photo' to be ambiguous on macOS with Photos and Photo Booth installed")
        }
    }
}
