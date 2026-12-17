import AppKit
import ScreenCaptureKit

struct Desktop {
    let id: CGDirectDisplayID
    let bounds: CGRect
    let frame: CGRect
    private let driver: any DesktopDriver

    @MainActor
    init(screen: NSScreen) {
        // A screen can briefly lack its number while displays are being reconfigured.
        id = (screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber)?.uint32Value ?? kCGNullDirectDisplay
        bounds = CGDisplayBounds(id)
        frame = screen.frame
        driver = LiveDesktopDriver()
    }

    init(
        id: CGDirectDisplayID,
        bounds: CGRect,
        frame: CGRect? = nil,
        driver: any DesktopDriver = LiveDesktopDriver()
    ) {
        self.id = id
        self.bounds = bounds
        self.frame = frame ?? bounds
        self.driver = driver
    }

    func globalPoint(for normalized: CGPoint) -> CGPoint {
        let localX = min(max(0, bounds.width - 1), normalized.x * bounds.width)
        let localY = min(max(0, bounds.height - 1), normalized.y * bounds.height)
        return CGPoint(x: bounds.minX + localX, y: bounds.minY + localY)
    }

    static func pixelDiff(
        before: [UInt8],
        after: [UInt8],
        width: Int = 128,
        height: Int = 80,
        threshold: Int = 12,
        region: CGRect? = nil
    ) -> PixelDiff {
        PixelDiff.compute(before: before, after: after, width: width, height: height, threshold: threshold, region: region)
    }

    func screenshot() async throws -> (jpeg: Data, pixels: [UInt8]) {
        try Task.checkCancellation()
        guard driver.isScreenCaptureAuthorized() else {
            throw UserIssue("Allow Screen Recording in System Settings, then reopen Airglide.")
        }
        let started = ContinuousClock.now
        return try await Timings.captured(driver.captureScreen(displayID: id, expectedBounds: bounds), since: started)
    }

    /// A screenshot taken while spoken words go on, for the model request they may become. No request is timed for it.
    func screenshotAhead() async throws -> ScreenAhead {
        try Task.checkCancellation()
        guard driver.isScreenCaptureAuthorized() else {
            throw UserIssue("Allow Screen Recording in System Settings, then reopen Airglide.")
        }
        return try await driver.captureAhead(displayID: id, expectedBounds: bounds)
    }

    /// The screenshot a request sends when one was taken ahead: that one while the screen still looks the same,
    /// otherwise the new capture that told them apart. A capture that fails this way is taken again the usual way.
    func screenshot(since ahead: ScreenAhead?) async throws -> (jpeg: Data, pixels: [UInt8], reused: Bool) {
        guard let ahead, ahead.display == id, ahead.bounds == bounds else {
            let shot = try await screenshot()
            return (shot.jpeg, shot.pixels, false)
        }
        try Task.checkCancellation()
        guard driver.isScreenCaptureAuthorized() else {
            throw UserIssue("Allow Screen Recording in System Settings, then reopen Airglide.")
        }
        let started = ContinuousClock.now
        let shot: (jpeg: Data, pixels: [UInt8], reused: Bool)
        do {
            shot = try await driver.capture(since: ahead)
        } catch {
            try Task.checkCancellation()
            let fresh = try await screenshot()
            return (fresh.jpeg, fresh.pixels, false)
        }
        _ = Timings.captured((shot.jpeg, shot.pixels), reused: shot.reused, since: started)
        return shot
    }

    @MainActor
    func perform(_ step: Action, for pid: pid_t) throws {
        try Task.checkCancellation()
        _ = try step.validated()
        guard step.control == nil else { throw UserIssue("Choose a control from the current window.") }
        try validateTarget(pid: pid, takeover: nil)

        let local = step.position(in: bounds.size)
        let point = CGPoint(x: bounds.minX + local.x, y: bounds.minY + local.y)
        let failed = UserIssue("macOS could not create the input event.")
        switch step.action {
        case .click:
            try driver.verifyHit(point, pid: pid)
            try driver.postMouseClick(at: point, button: .left, clicks: 1, modifiers: [])
        case .scroll:
            guard let pixels = step.pixels else { throw failed }
            try driver.postScroll(at: point, deltaY: pixels, deltaX: 0)
        case .key:
            guard let name = step.text, let shortcut = KeyShortcut.named(name),
                  let code = DesktopKeyCode.code(for: shortcut.key) else { throw failed }
            try sendKey(code, modifiers: shortcut.modifiers)
        case .type:
            guard let text = step.text else { throw failed }
            try insert(text, into: pid, takeover: nil)
        default: break
        }
    }

    @MainActor
    func perform(
        _ input: DesktopInput,
        for pid: pid_t,
        takeover: HumanTakeoverMonitor? = nil
    ) async throws {
        try Task.checkCancellation()
        let validated = try input.validated()
        try validateTarget(pid: pid, takeover: takeover)
        if validated.postsKeys { try await giveKeyboard(to: pid) }
        Timings.acted(.input)

        switch validated {
        case .move(let target, let steps):
            let end = globalPoint(for: target)
            if steps <= 1 {
                takeover?.recordSyntheticPointer(at: end)
                try driver.postMouseMove(to: end)
                return
            }
            let start = driver.currentPointerLocation() ?? globalPoint(for: CGPoint(x: 0.5, y: 0.5))
            for stepIndex in 1...steps {
                try Task.checkCancellation()
                try validateTarget(pid: pid, takeover: takeover)
                let t = CGFloat(stepIndex) / CGFloat(steps)
                let next = CGPoint(x: start.x + (end.x - start.x) * t, y: start.y + (end.y - start.y) * t)
                takeover?.recordSyntheticPointer(at: next)
                try driver.postMouseMove(to: next)
                if stepIndex < steps {
                    try await Task.sleep(for: .milliseconds(4))
                }
            }

        case .click(let target, let button, let clicks, let modifiers):
            let point = globalPoint(for: target)
            try driver.verifyHit(point, pid: pid)
            takeover?.recordSyntheticPointer(at: point)
            try driver.postMouseClick(at: point, button: button, clicks: clicks, modifiers: modifiers)

        case .scroll(let target, let deltaY, let deltaX, let steps):
            let point = globalPoint(for: target)
            let baseY = deltaY / steps
            let remY = deltaY % steps
            let baseX = deltaX / steps
            let remX = deltaX % steps
            for stepIndex in 0..<steps {
                try Task.checkCancellation()
                try validateTarget(pid: pid, takeover: takeover)
                let stepY = baseY + (stepIndex < abs(remY) ? remY.signum() : 0)
                let stepX = baseX + (stepIndex < abs(remX) ? remX.signum() : 0)
                guard stepY != 0 || stepX != 0 else { continue }
                takeover?.recordSyntheticInput()
                try driver.postScroll(at: point, deltaY: stepY, deltaX: stepX)
                if stepIndex + 1 < steps {
                    try await Task.sleep(for: .milliseconds(6))
                }
            }

        case .drag(let path, let button, let stepInterval):
            let points = path.map(globalPoint(for:))
            guard let start = points.first else { return }
            try driver.verifyHit(start, pid: pid)
            takeover?.recordSyntheticPointer(at: start)
            try driver.postMouseDown(at: start, button: button, modifiers: [])
            var lastPoint = start
            var released = false
            defer {
                if !released {
                    takeover?.recordSyntheticPointer(at: lastPoint)
                    try? driver.postMouseUp(at: lastPoint, button: button, modifiers: [])
                }
            }
            for waypoint in points.dropFirst() {
                if stepInterval > .zero {
                    try await Task.sleep(for: stepInterval)
                }
                try Task.checkCancellation()
                try validateTarget(pid: pid, takeover: takeover)
                takeover?.recordSyntheticPointer(at: waypoint)
                try driver.postMouseDrag(to: waypoint, button: button)
                lastPoint = waypoint
            }
            takeover?.recordSyntheticPointer(at: lastPoint)
            try driver.postMouseUp(at: lastPoint, button: button, modifiers: [])
            released = true

        case .key(let name, let modifiers, let repeatCount):
            guard let code = DesktopKeyCode.code(for: name) else {
                throw UserIssue("macOS could not create the input event.")
            }
            for count in 0..<repeatCount {
                try Task.checkCancellation()
                try validateTarget(pid: pid, takeover: takeover)
                takeover?.recordSyntheticInput()
                try await pressKey(code, modifiers: modifiers, for: pid)
                if count + 1 < repeatCount {
                    try await Task.sleep(for: .milliseconds(16))
                }
            }

        case .keyHold(let name, let modifiers, let duration):
            guard let code = DesktopKeyCode.code(for: name) else {
                throw UserIssue("macOS could not create the input event.")
            }
            takeover?.recordSyntheticInput()
            try driver.postKeyDown(code: code, modifiers: modifiers, units: [])
            var released = false
            defer {
                if !released {
                    takeover?.recordSyntheticInput()
                    try? driver.postKeyUp(code: code, modifiers: modifiers, units: [])
                }
            }
            let deadline = ContinuousClock.now + duration
            while ContinuousClock.now < deadline {
                let remaining = deadline - ContinuousClock.now
                let slice = remaining < .milliseconds(25) ? remaining : .milliseconds(25)
                if slice > .zero {
                    try await Task.sleep(for: slice)
                }
                try Task.checkCancellation()
                try validateTarget(pid: pid, takeover: takeover)
            }
            takeover?.recordSyntheticInput()
            try driver.postKeyUp(code: code, modifiers: modifiers, units: [])
            released = true

        case .type(let text):
            try await type(text, into: pid, takeover: takeover)
        }
    }

    func observeChange(
        from baseline: [UInt8],
        pid: pid_t,
        policy: ObservationPolicy = .default,
        takeover: HumanTakeoverMonitor? = nil
    ) async throws -> DesktopObservation {
        let start = ContinuousClock.now
        let deadline = start + policy.timeout
        // One sampler for the whole observation, so the display is looked up once.
        let sampler = driver.observationSampler(displayID: id, expectedBounds: bounds)
        var samples = 0
        var latestPixels = baseline
        var latestDiff = PixelDiff.empty
        var latestFront = pid
        var latestWindowPresent = true

        while true {
            try Task.checkCancellation()
            let currentFront = await MainActor.run { driver.frontmostPID() ?? -1 }
            let windowPresent = await MainActor.run {
                driver.hasVisibleWindow(pid: pid, windowID: policy.targetWindowID, in: bounds)
            }
            latestFront = currentFront
            latestWindowPresent = windowPresent

            if let event = await MainActor.run(body: {
                takeover?.checkTakeover(
                    expectedFrontPID: policy.expectWindowDisappearance ? nil : pid,
                    currentFrontPID: currentFront
                )
            }) {
                return DesktopObservation(
                    outcome: .humanTakeover,
                    changed: false,
                    pixelDiff: latestDiff,
                    frontPID: currentFront,
                    targetWindowPresent: windowPresent,
                    elapsed: ContinuousClock.now - start,
                    samples: samples,
                    pixels: latestPixels,
                    jpeg: nil,
                    takeover: event
                )
            }

            if policy.expectWindowDisappearance && !windowPresent {
                return DesktopObservation(
                    outcome: .windowClosed,
                    changed: true,
                    pixelDiff: latestDiff,
                    frontPID: currentFront,
                    targetWindowPresent: false,
                    elapsed: ContinuousClock.now - start,
                    samples: samples,
                    pixels: latestPixels,
                    jpeg: nil,
                    takeover: nil
                )
            }

            if !policy.expectWindowDisappearance && currentFront != pid {
                return DesktopObservation(
                    outcome: .frontAppChanged,
                    changed: true,
                    pixelDiff: latestDiff,
                    frontPID: currentFront,
                    targetWindowPresent: windowPresent,
                    elapsed: ContinuousClock.now - start,
                    samples: samples,
                    pixels: latestPixels,
                    jpeg: nil,
                    takeover: nil
                )
            }

            if !policy.expectWindowDisappearance && !baseline.isEmpty {
                let pixels = try await sample(sampler)
                samples += 1
                latestPixels = pixels
                latestDiff = PixelDiff.compute(
                    before: baseline,
                    after: pixels,
                    threshold: policy.pixelThreshold,
                    region: policy.focusRegion
                )
                if policy.counts(latestDiff) {
                    return DesktopObservation(
                        outcome: .changed,
                        changed: true,
                        pixelDiff: latestDiff,
                        frontPID: currentFront,
                        targetWindowPresent: windowPresent,
                        elapsed: ContinuousClock.now - start,
                        samples: samples,
                        pixels: latestPixels,
                        jpeg: nil,
                        takeover: nil
                    )
                }
            } else {
                samples += 1
            }

            let now = ContinuousClock.now
            if now >= deadline {
                return DesktopObservation(
                    outcome: .stalled,
                    changed: false,
                    pixelDiff: latestDiff,
                    frontPID: latestFront,
                    targetWindowPresent: latestWindowPresent,
                    elapsed: now - start,
                    samples: samples,
                    pixels: latestPixels,
                    jpeg: nil,
                    takeover: nil
                )
            }
            let remaining = deadline - now
            let wait = remaining < policy.pollInterval ? remaining : policy.pollInterval
            if wait > .zero {
                try await Task.sleep(for: wait)
            }
        }
    }

    /// The screen's thumbnail alone, taken the way observation samples are, so it compares with them and with a
    /// screenshot's. Nothing is encoded.
    func thumbnail() async throws -> [UInt8] {
        try await sample(driver.observationSampler(displayID: id, expectedBounds: bounds))
    }

    /// One observation sample: the screen's thumbnail alone, which is all a comparison reads. Nothing is encoded.
    private func sample(_ sampler: ObservationSampler) async throws -> [UInt8] {
        try Task.checkCancellation()
        guard driver.isScreenCaptureAuthorized() else {
            throw UserIssue("Allow Screen Recording in System Settings, then reopen Airglide.")
        }
        let started = ContinuousClock.now
        return try await Timings.captured((Data(), sampler()), since: started).pixels
    }

    func waitForWindowDisappearance(
        pid: pid_t,
        windowID: CGWindowID? = nil,
        timeout: Duration = .seconds(2),
        pollInterval: Duration = .milliseconds(40)
    ) async throws -> Bool {
        let policy = ObservationPolicy.windowClose(windowID: windowID, timeout: timeout, pollInterval: pollInterval)
        let observation = try await observeChange(from: [], pid: pid, policy: policy)
        return observation.outcome == .windowClosed
    }

    @MainActor
    func executeAndObserve(
        _ step: Action,
        for pid: pid_t,
        baseline: [UInt8]? = nil,
        policy: ObservationPolicy = .default,
        retry: ExecutionRetryPolicy = .none,
        takeover: HumanTakeoverMonitor? = nil,
        tracker: ActionLatencyTracker? = nil
    ) async throws -> ActionExecutionResult {
        let input = try DesktopInput(action: step)
        return try await executeAndObserve(
            input,
            for: pid,
            baseline: baseline,
            policy: policy,
            retry: retry,
            takeover: takeover,
            tracker: tracker
        )
    }

    @MainActor
    func executeAndObserve(
        _ input: DesktopInput,
        for pid: pid_t,
        baseline: [UInt8]? = nil,
        policy: ObservationPolicy = .default,
        retry: ExecutionRetryPolicy = .none,
        takeover: HumanTakeoverMonitor? = nil,
        tracker: ActionLatencyTracker? = nil
    ) async throws -> ActionExecutionResult {
        let validated = try input.validated()
        tracker?.markFirstFeedback()
        let effectivePolicy = policy.focused(around: validated.focusPoint)
        let allowedAttempts: Int
        if validated.isConsequential && !retry.allowRetryForConsequential {
            allowedAttempts = 1
        } else {
            allowedAttempts = max(1, retry.maxAttempts)
        }

        var currentBaseline: [UInt8]
        if let baseline {
            currentBaseline = baseline
        } else if effectivePolicy.expectWindowDisappearance {
            currentBaseline = []
        } else {
            currentBaseline = try await screenshot().pixels
        }

        var attempts = 0
        var lastObservation: DesktopObservation?

        while attempts < allowedAttempts {
            try Task.checkCancellation()
            attempts += 1
            tracker?.markActionDispatched()
            try await perform(validated, for: pid, takeover: takeover)
            let observation = try await observeChange(
                from: currentBaseline,
                pid: pid,
                policy: effectivePolicy,
                takeover: takeover
            )
            lastObservation = observation
            if observation.changed {
                tracker?.markVerifiedAction()
                tracker?.markCompleted()
                return ActionExecutionResult(
                    input: validated,
                    observation: observation,
                    metrics: tracker?.snapshot(),
                    attempts: attempts
                )
            }
            if observation.outcome == .humanTakeover || observation.outcome == .frontAppChanged {
                break
            }
            if attempts < allowedAttempts {
                currentBaseline = observation.pixels
                if retry.retryDelay > .zero {
                    try await Task.sleep(for: retry.retryDelay)
                }
            }
        }

        tracker?.markCompleted()
        let finalObservation = lastObservation ?? DesktopObservation(
            outcome: .stalled,
            changed: false,
            pixelDiff: .empty,
            frontPID: driver.frontmostPID() ?? -1,
            targetWindowPresent: driver.hasVisibleWindow(pid: pid, windowID: effectivePolicy.targetWindowID, in: bounds),
            elapsed: .zero,
            samples: 0,
            pixels: currentBaseline,
            jpeg: nil,
            takeover: nil
        )
        return ActionExecutionResult(
            input: validated,
            observation: finalObservation,
            metrics: tracker?.snapshot(),
            attempts: attempts
        )
    }

    /// How long an app has to take the keyboard after it is asked to.
    static let keyboardWait: Duration = .milliseconds(600)

    /// A posted key goes to the app that has the keyboard. With the app in front, keys are sent at once, except while
    /// one of Airglide's own windows still holds the keyboard: then it gets a short while to let go. Only an app that
    /// is not in front is asked to come forward, since asking the front app can move the keyboard elsewhere.
    /// When the keyboard's owner cannot be told, nothing waits for it: the key is sent and the check after it decides
    /// what is said. Every wait ends within `keyboardWait`.
    @MainActor
    func giveKeyboard(to pid: pid_t) async throws {
        let deadline = ContinuousClock.now + Self.keyboardWait
        var asked = false
        while true {
            let owner = driver.keyboardFocusPID()
            if driver.frontmostPID() == pid {
                guard let owner else {
                    KeyReport.write("keyboard owner unknown, sending anyway; the check after the key decides", code: 0,
                                    modifiers: [], pid: pid)
                    return
                }
                if owner == pid { return }
                if owner != getpid() {
                    KeyReport.write("keyboard reported with pid \(owner) while the app is in front, sending anyway; "
                                    + "the check after the key decides", code: 0, modifiers: [], pid: pid)
                    return
                }
            } else if !asked {
                KeyReport.write("asking the app to come to the front", code: 0, modifiers: [], pid: pid)
                driver.bringToFront(pid: pid)
                asked = true
            }
            guard ContinuousClock.now < deadline else {
                KeyReport.write("gave up", code: 0, modifiers: [], pid: pid, note: "the app never had the keyboard")
                throw UserIssue("Couldn’t bring \(driver.appName(pid: pid) ?? "the app") to the front, so nothing was pressed.")
            }
            try await Task.sleep(for: .milliseconds(25))
        }
    }

    /// Presses a shortcut in the app and checks, where a cheap check exists, that it did what it is for: a tab or
    /// window opened or closed, another tab came up, or the page moved.
    @MainActor
    func press(_ shortcut: KeyShortcut, for pid: pid_t, takeover: HumanTakeoverMonitor? = nil) async throws -> KeyOutcome {
        let effect = shortcut.effect
        let shapeBefore = effect.map { $0 != .pageMoved } == true ? driver.windowShape(pid: pid) : nil
        var pixelsBefore: [UInt8] = []
        var why = ""
        if effect == .pageMoved {
            if !driver.isScreenCaptureAuthorized() {
                why = "no Screen Recording permission for this build"
            } else {
                do { pixelsBefore = try await thumbnail() } catch { why = "the screen thumbnail failed: \(error.localizedDescription)" }
            }
        }
        try await perform(shortcut.input, for: pid, takeover: takeover)
        let outcome = try await check(effect, shapeBefore: shapeBefore, pixelsBefore: pixelsBefore, pid: pid, takeover: takeover)
        if let code = DesktopKeyCode.code(for: shortcut.key) {
            if outcome == .unchecked && why.isEmpty {
                why = effect == nil ? "nothing checks this shortcut"
                    : effect == .pageMoved ? "the screen could not be compared" : "Accessibility gave no window to compare"
            }
            KeyReport.write("checked", code: code, modifiers: shortcut.modifiers, pid: pid,
                            note: "check \(effect.map { "\($0)" } ?? "none") saw \(outcome)" + (why.isEmpty ? "" : " because " + why))
        }
        return outcome
    }

    @MainActor
    private func check(_ effect: ShortcutEffect?, shapeBefore: WindowShape?, pixelsBefore: [UInt8], pid: pid_t,
                       takeover: HumanTakeoverMonitor?) async throws -> KeyOutcome {
        guard let effect else { return .unchecked }
        if effect == .pageMoved {
            guard !pixelsBefore.isEmpty else { return .unchecked }
            let observation = try await observeChange(from: pixelsBefore, pid: pid, policy: .default, takeover: takeover)
            switch observation.outcome {
            case .changed: return .confirmed
            case .stalled: return .unseen
            default: return .unchecked
            }
        }
        guard let before = shapeBefore else { return .unchecked }
        let deadline = ContinuousClock.now + Self.keyboardWait
        while true {
            try await Task.sleep(for: .milliseconds(50))
            if effect.seen(from: before, to: driver.windowShape(pid: pid)) { return .confirmed }
            if ContinuousClock.now >= deadline { return .unseen }
        }
    }

    /// Presses a key: one key-down with the modifier flags, a short hold, one key-up with the same flags.
    /// A key that went down always comes up, even when the press is stopped during the hold.
    @MainActor
    private func pressKey(_ code: CGKeyCode, modifiers: KeyModifiers, units: [UniChar] = [], for pid: pid_t) async throws {
        KeyReport.write("before", code: code, modifiers: modifiers, pid: pid)
        try driver.postKeyDown(code: code, modifiers: modifiers, units: units)
        try? await Task.sleep(for: KeyStroke.hold)
        try driver.postKeyUp(code: code, modifiers: modifiers, units: units)
        KeyReport.write("after", code: code, modifiers: modifiers, pid: pid)
    }

    /// Types text into the app: into its focused field over Accessibility, or else one character at a time as keys,
    /// each pressed the way `pressKey` presses a key.
    @MainActor
    private func type(_ text: String, into pid: pid_t, takeover: HumanTakeoverMonitor?) async throws {
        takeover?.recordSyntheticInput()
        if try driver.insertAXText(text, into: pid) {
            return
        }
        for character in text {
            try Task.checkCancellation()
            let currentFront = driver.frontmostPID()
            try takeover?.ensureAssistantControl(expectedFrontPID: pid, currentFrontPID: currentFront)
            guard currentFront == pid else {
                throw UserIssue("Stopped typing because the active app changed.")
            }
            takeover?.recordSyntheticInput()
            try await pressKey(0, modifiers: [], units: Array(character.utf16), for: pid)
        }
    }

    @MainActor
    private func validateTarget(pid: pid_t, takeover: HumanTakeoverMonitor?) throws {
        let currentFront = driver.frontmostPID()
        try takeover?.ensureAssistantControl(expectedFrontPID: pid, currentFrontPID: currentFront)
        guard driver.displayBounds(for: id) == bounds,
              currentFront == pid, pid != getpid() else {
            throw UserIssue("The active app or display changed. Send a new request.")
        }
        guard driver.isAccessibilityTrusted() else {
            throw UserIssue("Allow Accessibility in System Settings before approving an action.")
        }
    }

    @MainActor
    private func insert(_ text: String, into pid: pid_t, takeover: HumanTakeoverMonitor?) throws {
        takeover?.recordSyntheticInput()
        if try driver.insertAXText(text, into: pid) {
            return
        }
        for character in text {
            try Task.checkCancellation()
            let currentFront = driver.frontmostPID()
            try takeover?.ensureAssistantControl(expectedFrontPID: pid, currentFrontPID: currentFront)
            guard currentFront == pid else {
                throw UserIssue("Stopped typing because the active app changed.")
            }
            takeover?.recordSyntheticInput()
            try sendKey(0, units: Array(character.utf16))
        }
    }

    @MainActor
    private func sendKey(_ code: CGKeyCode, modifiers: KeyModifiers = [], units: [UniChar] = []) throws {
        try driver.postKeyDown(code: code, modifiers: modifiers, units: units)
        try driver.postKeyUp(code: code, modifiers: modifiers, units: units)
    }
}
