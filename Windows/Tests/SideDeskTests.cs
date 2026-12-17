namespace Airglide;

public class SideDeskTests
{
    sealed class MockTopologyProvider : DisplayTopologyProviding
    {
        public DisplayTopology Topology;
        public MockTopologyProvider(DisplayTopology topology) => Topology = topology;
        public DisplayTopology CurrentTopology() => Topology;
    }

    sealed class MockFocusProbe : PrimaryFocusProbing
    {
        public PrimaryFocusSnapshot Snapshot;
        public MockFocusProbe(int pid, string bundle = "notepad", string name = "Notepad") =>
            Snapshot = new PrimaryFocusSnapshot(pid, bundle, name);
        public PrimaryFocusSnapshot FrontmostApp() => Snapshot;
    }

    sealed class VirtualClock
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public void Advance(TimeSpan by) => Now += by;
    }

    static readonly DisplayDescriptor primaryDesc = new(
        id: 100,
        bounds: new CGRect(0, 0, 1440, 900),
        frame: new CGRect(0, 0, 1440, 900),
        isMain: true,
        isBuiltin: true,
        name: "Built-in Display");

    static readonly DisplayDescriptor rightExternalDesc = new(
        id: 200,
        bounds: new CGRect(1440, 0, 1920, 1080),
        frame: new CGRect(1440, 0, 1920, 1080),
        isMain: false,
        isBuiltin: false,
        name: "Studio Display");

    static readonly DisplayDescriptor leftExternalDesc = new(
        id: 300,
        bounds: new CGRect(-1920, 0, 1920, 1080),
        frame: new CGRect(-1920, 0, 1920, 1080),
        isMain: false,
        isBuiltin: false,
        name: "Left Monitor");

    static readonly DisplayTargetPreference left = new DisplayTargetPreference.Direction(DisplayDirection.Left);
    static readonly DisplayTargetPreference right = new DisplayTargetPreference.Direction(DisplayDirection.Right);

    [Fact]
    public void TestDisplayRequestParsingAndTransferCommands()
    {
        var other = new DisplayRequest("Open that on the other screen.");
        Assert.True(other.Secondary);
        Assert.Equal("Open that", other.Prompt);
        Assert.Equal(new DisplayTargetPreference.AnySecondary(), other.Preference);
        Assert.False(other.HandoffToPrimary);
        Assert.True(DisplayRequest.IsTransferCommand(other.Prompt));

        var external = new DisplayRequest("Move it to my external monitor");
        Assert.True(external.Secondary);
        Assert.Equal("Move it", external.Prompt);
        Assert.Equal(new DisplayTargetPreference.External(), external.Preference);
        Assert.True(DisplayRequest.IsTransferCommand(external.Prompt));

        var leftRequest = new DisplayRequest("Put that on the left display");
        Assert.True(leftRequest.Secondary);
        Assert.Equal("Put that", leftRequest.Prompt);
        Assert.Equal(left, leftRequest.Preference);
        Assert.True(DisplayRequest.IsTransferCommand(leftRequest.Prompt));

        var rightRequest = new DisplayRequest("Write a note saying Hi on the right screen");
        Assert.True(rightRequest.Secondary);
        Assert.Equal(right, rightRequest.Preference);
        Assert.Equal("Write a note saying Hi", rightRequest.Prompt);

        var primary = new DisplayRequest("Bring it back to the main screen");
        Assert.False(primary.Secondary);
        Assert.True(primary.HandoffToPrimary);
        Assert.Equal(new DisplayTargetPreference.Primary(), primary.Preference);
        Assert.Equal("Bring it", primary.Prompt);
        Assert.True(DisplayRequest.IsTransferCommand(primary.Prompt));

        var negative = new DisplayRequest("Open screen settings");
        Assert.False(negative.Secondary);
        Assert.False(negative.HandoffToPrimary);
        Assert.False(DisplayRequest.IsTransferCommand(negative.Prompt));
    }

    [Fact]
    public void TestTopologyExtendedAndDirectionalSelection()
    {
        var topology = new DisplayTopology(new[] { primaryDesc, rightExternalDesc, leftExternalDesc });
        var host = primaryDesc.Desktop;

        var extended = Assert.IsType<DisplayTopologyState.Extended>(topology.Classify(host));
        Assert.Equal(primaryDesc.Id, extended.Primary.Id);
        Assert.Equal(2, extended.Secondaries.Count);

        var leftRes = DisplayRequest.ResolveSecondary(host, topology, left);
        Assert.Equal(leftExternalDesc.Id, leftRes.Display.Id);
        Assert.False(leftRes.IsFallback);

        var rightRes = DisplayRequest.ResolveSecondary(host, topology, right);
        Assert.Equal(rightExternalDesc.Id, rightRes.Display.Id);
        Assert.False(rightRes.IsFallback);
    }

    [Fact]
    public void TestTopologySingleDisplayAndFallback()
    {
        var single = new DisplayTopology(new[] { primaryDesc });
        var host = primaryDesc.Desktop;

        Assert.Equal(new DisplayTopologyState.SingleDisplay(primaryDesc), single.Classify(host));
        var issue = Assert.Throws<UserIssue>(() => DisplayRequest.ResolveSecondary(host, single, allowSingleDisplayFallback: false));
        Assert.Contains("extended desktop", issue.Message);

        var fallback = DisplayRequest.ResolveSecondary(host, single, allowSingleDisplayFallback: true);
        Assert.Equal(new DisplayResolution.FallbackToPrimary(host, DisplayFallbackReason.SingleDisplay), fallback);
        Assert.True(fallback.IsFallback);
    }

    [Fact]
    public void TestTopologyMirroredAndOverlappingDisplays()
    {
        var mirroredDesc = new DisplayDescriptor(
            id: 201,
            bounds: primaryDesc.Bounds,
            frame: primaryDesc.Frame,
            isMain: false,
            isBuiltin: false,
            isMirrored: true,
            mirrorMasterID: primaryDesc.Id,
            name: "Mirrored External");
        var mirroredTopology = new DisplayTopology(new[] { primaryDesc, mirroredDesc });
        var host = primaryDesc.Desktop;

        var mirrored = Assert.IsType<DisplayTopologyState.Mirrored>(mirroredTopology.Classify(host));
        Assert.Equal(primaryDesc.Id, mirrored.Primary.Id);
        Assert.Equal(new uint[] { 201 }, mirrored.Displays.Select(d => d.Id));

        Assert.Equal(
            new DisplayTopologyValidation.Mirrored(201, primaryDesc.Id),
            mirroredTopology.ValidateSecondary(mirroredDesc.Desktop, host));

        var issue = Assert.Throws<UserIssue>(() => DisplayRequest.ResolveSecondary(host, mirroredTopology, allowSingleDisplayFallback: false));
        Assert.Contains("mirrored", issue.Message.ToLowerInvariant());

        var fallback = DisplayRequest.ResolveSecondary(host, mirroredTopology, allowSingleDisplayFallback: true);
        Assert.Equal(new DisplayResolution.FallbackToPrimary(host, DisplayFallbackReason.Mirrored), fallback);

        var overlappingDesc = new DisplayDescriptor(
            id: 202,
            bounds: new CGRect(700, 0, 1440, 900),
            frame: new CGRect(700, 0, 1440, 900),
            isMirrored: false);
        var overlappingTopology = new DisplayTopology(new[] { primaryDesc, overlappingDesc });
        Assert.Equal(
            new DisplayTopologyValidation.OverlapsPrimary(202),
            overlappingTopology.ValidateSecondary(overlappingDesc.Desktop, host));
    }

    [Fact]
    public void TestDisconnectedDisplayPreservesContentAndAllowsRetryAfterReconnect()
    {
        var provider = new MockTopologyProvider(new DisplayTopology(new[] { primaryDesc, rightExternalDesc }));
        var focus = new MockFocusProbe(4242);
        var side = new SideDesk(rightExternalDesc.Desktop, provider, focus, renderPanel: false);
        var note = new Step("document", Title: "Notes", Text: "Launch at noon");

        side.Show(note, host: primaryDesc.Desktop);
        Assert.True(side.IsOpen);
        Assert.False(side.DisplayDisconnected);
        Assert.Equal("Launch at noon", side.LastContent?.Text);
        Assert.True(side.LastFocusCheck?.Preserved);

        // Disconnect secondary display.
        provider.Topology = new DisplayTopology(new[] { primaryDesc });
        var change = side.HandleTopologyChange(provider.Topology, primaryDesc.Desktop);
        Assert.Equal(new SideDeskTopologyEvent.Disconnected(rightExternalDesc.Id, null, true), change);
        Assert.False(side.IsOpen);
        Assert.True(side.DisplayDisconnected);
        Assert.Equal("Launch at noon", side.LastContent?.Text);

        // Showing while disconnected fails with explicit error.
        var issue = Assert.Throws<UserIssue>(() => side.Show(note, host: primaryDesc.Desktop));
        Assert.Contains("disconnected", issue.Message.ToLowerInvariant());

        // Reconnect secondary display and retry.
        provider.Topology = new DisplayTopology(new[] { primaryDesc, rightExternalDesc });
        side.Show(note, host: primaryDesc.Desktop);
        Assert.True(side.IsOpen);
        Assert.False(side.DisplayDisconnected);
    }

    [Fact]
    public void TestGeometryChangeRepositionsSideDesk()
    {
        var provider = new MockTopologyProvider(new DisplayTopology(new[] { primaryDesc, rightExternalDesc }));
        var side = new SideDesk(rightExternalDesc.Desktop, provider, new MockFocusProbe(4242), renderPanel: false);
        side.Show(new Step("answer", Text: "Hello"), host: primaryDesc.Desktop);

        var shifted = new DisplayDescriptor(
            id: rightExternalDesc.Id,
            bounds: new CGRect(1440, 120, 1920, 1080),
            frame: new CGRect(1440, 120, 1920, 1080),
            isMain: false,
            isBuiltin: false,
            name: "Studio Display");
        provider.Topology = new DisplayTopology(new[] { primaryDesc, shifted });
        var change = side.HandleTopologyChange(provider.Topology, primaryDesc.Desktop);
        Assert.Equal(new SideDeskTopologyEvent.Repositioned(shifted), change);
        Assert.Equal(shifted.Desktop, side.Display);
    }

    [Fact]
    public void TestCrossDisplayHandoffAndPrimaryHandoff()
    {
        var provider = new MockTopologyProvider(new DisplayTopology(new[] { primaryDesc, rightExternalDesc, leftExternalDesc }));
        var focus = new MockFocusProbe(5150);
        var side = new SideDesk(rightExternalDesc.Desktop, provider, focus, renderPanel: false);
        var note = new Step("document", Title: "Plan", Text: "Step 1");
        side.Show(note, host: primaryDesc.Desktop);

        // Right display disconnects, left display remains as fallback.
        provider.Topology = new DisplayTopology(new[] { primaryDesc, leftExternalDesc });
        var disconnectEvent = side.HandleTopologyChange(provider.Topology, primaryDesc.Desktop);
        Assert.Equal(
            new SideDeskTopologyEvent.Disconnected(rightExternalDesc.Id, leftExternalDesc.Desktop, true),
            disconnectEvent);

        // Hand off preserved content to left external display.
        var handoff = side.Handoff(leftExternalDesc.Desktop, provider.Topology, primaryDesc.Desktop);
        Assert.Equal(rightExternalDesc.Id, handoff.FromDisplayID);
        Assert.Equal(leftExternalDesc.Id, handoff.ToDisplayID);
        Assert.Equal("Plan", handoff.PreservedTitle);
        Assert.True(handoff.FocusPreserved);
        Assert.Equal(leftExternalDesc.Id, side.Display.Id);
        Assert.True(side.IsOpen);
        Assert.Equal("Step 1", side.LastContent?.Text);

        // Hand off back to primary display.
        var primaryPayload = side.HandoffToPrimary();
        Assert.False(side.IsOpen);
        Assert.Equal("Step 1", primaryPayload?.Content.Text);
    }

    [Fact]
    public async Task TestCancellationAndControlGatingBeforeSideDeskShow()
    {
        var provider = new MockTopologyProvider(new DisplayTopology(new[] { primaryDesc, rightExternalDesc }));
        var side = new SideDesk(rightExternalDesc.Desktop, provider, new MockFocusProbe(700), renderPanel: false);
        var control = new HumanControlCoordinator(secureInputCheck: () => false);
        var note = new Step("document", Title: "Notes", Text: "Draft");

        // Cancellation before effect.
        using var cancelled = new CancellationTokenSource();
        async Task ShowLater()
        {
            await Task.Yield();
            side.Show(note, host: primaryDesc.Desktop, control: control, token: cancelled.Token);
        }
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(ShowLater);
        Assert.False(side.IsOpen);

        // Privacy pause blocks rendering until resumed.
        control.PauseForPrivacy(new PrivacyPauseReason.SignInPrompt("Please sign in privately"));
        var issue = Assert.Throws<UserIssue>(() => side.Show(note, host: primaryDesc.Desktop, control: control));
        Assert.Contains("sign-in", issue.Message.ToLowerInvariant());
        control.ResumeAfterPrivacyPause();
        side.Show(note, host: primaryDesc.Desktop, control: control);
        Assert.True(side.IsOpen);

        // Dedicated Stop blocks rendering until reset.
        control.PressDedicatedStop(onHalt: side.Close);
        Assert.False(side.IsOpen);
        Assert.Throws<UserIssue>(() => side.Show(note, host: primaryDesc.Desktop, control: control));
        control.ResetAfterStop();
        side.Show(note, host: primaryDesc.Desktop, control: control);
        Assert.True(side.IsOpen);
    }

    [Fact]
    public void TestPrimaryTypingPreservedDuringSecondarySideDeskWork()
    {
        var provider = new MockTopologyProvider(new DisplayTopology(new[] { primaryDesc, rightExternalDesc }));
        var focus = new MockFocusProbe(8888, "winword", "Word");
        var side = new SideDesk(rightExternalDesc.Desktop, provider, focus, renderPanel: false);
        var control = new HumanControlCoordinator(secureInputCheck: () => false);
        var workerID = Guid.NewGuid();

        var start = control.BeginAssistantControl(workerID, targetPID: null, displayID: rightExternalDesc.Id, usesSharedInput: false);
        Assert.Equal(new ControlDecision.Allowed(), start);

        // Human types and moves mouse on primary display — must not trigger contention.
        Assert.Null(control.ObserveHumanTyping(primaryDesc.Id, activePID: 8888));
        Assert.Null(control.ObserveHumanPointer(new CGPoint(400, 300), primaryDesc.Id, buttonDown: true));

        side.Show(new Step("document", Title: "Side Note", Text: "No focus theft"),
            host: primaryDesc.Desktop, control: control, workerID: workerID);
        Assert.True(side.IsOpen);
        Assert.True(side.LastFocusCheck?.Preserved);
    }

    [Fact]
    public void TestSharedPointerContentionAndSingleOwnerInvariant()
    {
        var clock = new VirtualClock();
        var control = new HumanControlCoordinator(
            pointerMoveThreshold: 20,
            humanCooldown: TimeSpan.FromSeconds(1),
            clock: () => clock.Now,
            secureInputCheck: () => false);
        var workerA = Guid.NewGuid();
        var workerB = Guid.NewGuid();

        Assert.Equal(
            new ControlDecision.Allowed(),
            control.BeginAssistantControl(workerA, targetPID: 1001, displayID: primaryDesc.Id, usesSharedInput: true,
                initialPoint: new CGPoint(100, 100)));

        // Second assistant cannot simultaneously own shared pointer.
        Assert.Equal(
            new ControlDecision.BusyWithAnotherAssistant(workerA),
            control.CanAssistantAct(workerB, primaryDesc.Id, usesSharedInput: true, expectedPID: 1001, currentFrontPID: 1001));

        // Small jitter below threshold does not cause contention.
        Assert.Null(control.ObserveHumanPointer(new CGPoint(105, 105), primaryDesc.Id));

        // Deliberate human move triggers contention and yields control.
        var contention = control.ObserveHumanPointer(new CGPoint(260, 260), primaryDesc.Id);
        Assert.NotNull(contention);
        Assert.Equal(new ControlOwner.Human(primaryDesc.Id), control.Owner);

        // Assistant blocked during cooldown.
        var blocked = control.CanAssistantAct(workerA, primaryDesc.Id, usesSharedInput: true, expectedPID: 1001, currentFrontPID: 1001);
        Assert.False(blocked.IsAllowed);

        // After cooldown expires, assistant can resume if frontmost app still matches.
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(
            new ControlDecision.Allowed(),
            control.CanAssistantAct(workerA, primaryDesc.Id, usesSharedInput: true, expectedPID: 1001, currentFrontPID: 1001));

        // Frontmost app change immediately yields.
        var appChanged = control.CanAssistantAct(workerA, primaryDesc.Id, usesSharedInput: true, expectedPID: 1001, currentFrontPID: 2002);
        Assert.Equal(new ControlDecision.YieldToHuman(new ContentionReason.FrontmostAppChanged(1001, 2002)), appChanged);
    }

    [Fact]
    public void TestPrivateSignInSecureInputAndReleaseIntents()
    {
        bool secureInput = true;
        var control = new HumanControlCoordinator(secureInputCheck: () => secureInput);
        var workerID = Guid.NewGuid();
        var paused = new ControlDecision.PausedForPrivacy(new PrivacyPauseReason.SecureInputActive());

        var blocked = control.CanAssistantAct(workerID, primaryDesc.Id, usesSharedInput: true);
        Assert.Equal(paused, blocked);

        secureInput = false;
        // Still paused until explicit user resume.
        Assert.Equal(paused, control.CanAssistantAct(workerID, primaryDesc.Id, usesSharedInput: true));
        control.ResumeAfterPrivacyPause();
        Assert.Equal(new ControlDecision.Allowed(), control.CanAssistantAct(workerID, primaryDesc.Id, usesSharedInput: true));

        Assert.NotNull(HumanControlCoordinator.DetectPrivacyCue("Sign-in required to play. Please sign in privately."));
        Assert.Null(HumanControlCoordinator.DetectPrivacyCue("Click New Game to begin."));

        Assert.Equal(
            new ControlReleaseIntent.StopTask("Stop playing the game."),
            HumanControlCoordinator.DetectReleaseIntent("Stop playing the game."));
        Assert.Equal(
            new ControlReleaseIntent.ReleasePointer("Please let go of the mouse so I can play"),
            HumanControlCoordinator.DetectReleaseIntent("Please let go of the mouse so I can play"));
        Assert.Equal(
            new ControlReleaseIntent.PrivateSignIn("Pause for sign-in"),
            HumanControlCoordinator.DetectReleaseIntent("Pause for sign-in"));
    }

    [Fact]
    public void TestDelayedSpokenHandoffComparedWithDedicatedStop()
    {
        var clock = new VirtualClock();
        var control = new HumanControlCoordinator(clock: () => clock.Now, secureInputCheck: () => false);
        var workerID = Guid.NewGuid();

        _ = control.BeginAssistantControl(workerID, targetPID: 3003, displayID: primaryDesc.Id, usesSharedInput: true);
        control.RecordHostChange(workerID, primaryDesc.Id, "Game move");

        // Spoken stop request arrives 1s later.
        clock.Advance(TimeSpan.FromSeconds(1));
        control.RequestRelease("Stop playing the game.", primaryDesc.Id);

        // Assistant cannot commit any further host change after release request.
        Assert.False(control.CanAssistantAct(workerID, primaryDesc.Id, usesSharedInput: true, expectedPID: 3003, currentFrontPID: 3003).IsAllowed);

        // Target switches 2.5s after spoken request (delayed handoff).
        clock.Advance(TimeSpan.FromMilliseconds(2500));
        control.RecordTargetChange("Left game for another app", primaryDesc.Id);

        // Compare with pressing dedicated Stop.
        clock.Advance(TimeSpan.FromSeconds(1));
        bool halted = false;
        control.PressDedicatedStop(onHalt: () =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(5));
            halted = true;
        });
        Assert.True(halted);

        var metrics = control.HandoffComparison();
        Assert.Equal(TimeSpan.FromMilliseconds(2500), metrics.SpokenHandoffDelay);
        Assert.Equal(TimeSpan.Zero, metrics.PostRequestHostDrift);
        Assert.Equal(TimeSpan.Zero, metrics.PostStopHostDrift);
        Assert.Equal(TimeSpan.FromMilliseconds(5), metrics.DedicatedStopLatency);
        Assert.True(metrics.DedicatedStopWasFaster);
    }

    // The Windows layouts the Mac tests do not script.

    [Fact]
    public void TestWindowsLayoutsWithNegativeOriginsScaleFactorsAndDuplicatedOutputs()
    {
        var above = new DisplayDescriptor(400, new CGRect(0, -1440, 2560, 1440), new CGRect(0, -1440, 2560, 1440),
            visibleFrame: new CGRect(0, -1440, 2560, 1392), name: "Top", scale: 1.5);
        var below = new DisplayDescriptor(500, new CGRect(0, 900, 1280, 720), new CGRect(0, 900, 1280, 720), name: "Bottom");
        var topology = new DisplayTopology(new[] { primaryDesc, below, above });
        var host = primaryDesc.Desktop;

        Assert.Equal(above.Id, topology.ResolveSecondary(host, new DisplayRequest("Put it on the top monitor").Preference).Display.Id);
        Assert.Equal(below.Id, topology.ResolveSecondary(host, new DisplayRequest("Put it on the lower screen").Preference).Display.Id);
        Assert.Equal(new DisplayTopologyValidation.Valid(above), topology.ValidateSecondary(above.Desktop, host));

        // A built-in panel is only chosen when no external display is left.
        var builtin = new DisplayDescriptor(600, new CGRect(-1366, 0, 1366, 768), new CGRect(-1366, 0, 1366, 768), isBuiltin: true);
        var external = new DisplayDescriptor(100, primaryDesc.Bounds, primaryDesc.Frame, isMain: true);
        var docked = new DisplayTopology(new[] { external, builtin, rightExternalDesc });
        Assert.Equal(rightExternalDesc.Id, docked.ResolveSecondary(external.Desktop, new DisplayTargetPreference.External()).Display.Id);
        Assert.Equal(rightExternalDesc.Id, docked.ResolveSecondary(external.Desktop).Display.Id);

        // The panel keeps its size on a scaled display and stays inside the area free of the taskbar.
        var side = new SideDesk(above.Desktop, new MockTopologyProvider(topology), new MockFocusProbe(1), renderPanel: false);
        side.Show(new Step("answer", Text: "Hello"), host: host);
        Assert.True(side.IsOpen);
        var scaled = SideDesk.PanelFrame(above);
        Assert.Equal((560.0, -1254.0, 1440.0, 1020.0), (scaled.X, scaled.Y, scaled.Width, scaled.Height));
        var small = SideDesk.PanelFrame(below);
        Assert.Equal((960.0, 576.0), (small.Width, small.Height));
        var wide = SideDesk.PanelFrame(new DisplayDescriptor(800, new CGRect(0, 0, 2560, 1440), new CGRect(0, 0, 2560, 1440)));
        Assert.Equal((800.0, 380.0, 960.0, 680.0), (wide.X, wide.Y, wide.Width, wide.Height));

        // Windows reports a duplicated desktop as one monitor that drives two outputs.
        var duplicated = new DisplayDescriptor(100, primaryDesc.Bounds, primaryDesc.Frame, isMain: true, isMirrored: true);
        var clone = new DisplayTopology(new[] { duplicated });
        Assert.IsType<DisplayTopologyState.Mirrored>(clone.Classify(duplicated.Desktop));
        Assert.Contains("mirrored", Assert.Throws<UserIssue>(() => clone.ResolveSecondary(duplicated.Desktop)).Message);

        // A display that is attached but switched off does not count.
        var off = new DisplayDescriptor(700, CGRect.Zero, CGRect.Zero, isOnline: false);
        var projectorOff = new DisplayTopology(new[] { primaryDesc, off });
        Assert.Equal(new DisplayTopologyState.SingleDisplay(primaryDesc), projectorOff.Classify(host));
        Assert.Equal(new DisplayTopologyValidation.Disconnected(700), projectorOff.ValidateSecondary(off.Desktop, host));
        Assert.Equal(new DisplayTopologyValidation.HostMissing(999),
            projectorOff.ValidateSecondary(rightExternalDesc.Desktop, new DesktopDisplay(999, CGRect.Zero)));
        Assert.Equal(new DisplayTopologyValidation.Empty(),
            new DisplayTopology(Array.Empty<DisplayDescriptor>()).ValidateSecondary(off.Desktop));
    }

    [Fact]
    public void TestOtherDisplay()
    {
        var request = new DisplayRequest("Open that on the other screen.");
        Assert.True(request.Secondary);
        Assert.Equal("Open that", request.Prompt);
        Assert.False(new DisplayRequest("Open screen settings").Secondary);
        var note = new DisplayRequest("On my second monitor, write a note saying Launch at noon");
        var command = DisplayRequest.Note(note.Prompt, null);
        Assert.Equal("Launch at noon", command?.Text);
        Assert.Equal("Launch at noon\nBring lunch", DisplayRequest.Note("append Bring lunch", command)?.Text);
        Assert.ThrowsAny<Exception>(() => DisplayRequest.Note("append hello", null));
    }

    [Fact]
    public void TestObservedDisplayChangesReachTheSideDeskUntilItCloses()
    {
        var provider = new MockTopologyProvider(new DisplayTopology(new[] { primaryDesc, rightExternalDesc }));
        var side = new SideDesk(rightExternalDesc.Desktop, provider, new MockFocusProbe(4242), renderPanel: false);
        side.Show(new Step("document", Title: "Notes", Text: "Kept"), host: primaryDesc.Desktop);
        var seen = new List<SideDeskTopologyEvent>();
        side.ObserveDisplayChanges(primaryDesc.Desktop, seen.Add);

        DisplayTopology.NotifyScreenParametersChanged();
        Assert.Equal(new SideDeskTopologyEvent.Unchanged(rightExternalDesc), Assert.Single(seen));

        var mirrored = new DisplayDescriptor(200, primaryDesc.Bounds, primaryDesc.Frame, isMirrored: true, mirrorMasterID: 100);
        provider.Topology = new DisplayTopology(new[] { primaryDesc, mirrored });
        DisplayTopology.NotifyScreenParametersChanged();
        Assert.Equal(new SideDeskTopologyEvent.BecameMirrored(200, true), seen[1]);
        Assert.False(side.IsOpen);
        Assert.Equal("Kept", side.LastContent?.Text);

        side.Close();
        DisplayTopology.NotifyScreenParametersChanged();
        Assert.Equal(2, seen.Count);
    }

    [Fact]
    public void TestNotesAppendOnlyToANoteOnTheOtherScreen()
    {
        var request = new DisplayRequest("On my second monitor, write a note saying Launch at noon");
        Assert.Equal("write a note saying Launch at noon", request.Prompt);
        var note = DisplayRequest.Note(request.Prompt, null);
        Assert.Equal(("document", "Notes", "Launch at noon"), (note!.Action, note.Title, note.Text));
        Assert.Equal("Launch at noon\nBring lunch", DisplayRequest.Note("append Bring lunch", note)?.Text);
        Assert.Null(DisplayRequest.Note("Make a bar chart", note));
        var issue = Assert.Throws<UserIssue>(() => DisplayRequest.Note("add milk", new Step("answer", Text: "4")));
        Assert.Equal("Write a note on the other screen first.", issue.Message);
    }

    [Fact]
    public void ASlowSecureInputReadRefusesOneAttemptAndNeverPauses()
    {
        var control = new HumanControlCoordinator(secureInputReading: () => null);
        var worker = Guid.NewGuid();
        var decision = control.CanAssistantAct(worker, 1, usesSharedInput: true);
        Assert.IsType<ControlDecision.SecureInputUnknown>(decision);
        Assert.Equal("Couldn’t confirm that no password field has the keyboard. Try again.", decision.Issue?.Message);
        Assert.IsNotType<ControlOwner.PausedForPrivacy>(control.Owner);
        Assert.True(control.CanAssistantAct(worker, 1, usesSharedInput: false).IsAllowed);

        double now = 0;
        using var release = new ManualResetEventSlim();
        int reads = 0;
        var reader = new SecureInputReader(() => false, () => { reads++; release.Wait(5000); return true; },
            limit: TimeSpan.FromMilliseconds(50), freshFor: TimeSpan.FromSeconds(1), now: () => now);
        Assert.Null(reader.Read());
        Assert.Null(reader.Read());
        release.Set();
        Assert.True(SpinWait.SpinUntil(() => reader.Read() == true, 15000));
        Assert.Equal(1, reads);
        Assert.True(new SecureInputReader(() => true, () => throw new InvalidOperationException()).Read());
        // The answer is what is tested here, not the time limit above: a busy thread pool can take longer than the
        // default limit just to start the read, so this one gets all the time it needs.
        Assert.False(new SecureInputReader(() => false, () => false, limit: TimeSpan.FromSeconds(15)).Read());
    }

    [Fact]
    public void ScreenWordsAreHeardInTurkishToo()
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
            Assert.False(new DisplayRequest("SHOW IT ON THE PRIMARY SCREEN").Secondary);
            Assert.True(new DisplayRequest("SHOW IT ON THE PRIMARY SCREEN").HandoffToPrimary);
            Assert.Equal("Hi", DisplayRequest.Note("WRITE Hi", null)?.Text);
            Assert.Equal("See You!", Tools.Direct("PLEASE WRITE A NOTE SAYING See You!")?.Text);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
    }

    [Fact]
    public void TopologyStatesCompareByTheirDisplays()
    {
        var a = new DisplayTopology(new[] { primaryDesc, rightExternalDesc }).Classify(primaryDesc.Desktop);
        var b = new DisplayTopology(new[] { primaryDesc, rightExternalDesc }).Classify(primaryDesc.Desktop);
        Assert.IsType<DisplayTopologyState.Extended>(a);
        Assert.True(a.Equals(b));
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.True(new DisplayTopologyState.Mirrored(primaryDesc, new List<DisplayDescriptor> { primaryDesc })
            .Equals(new DisplayTopologyState.Mirrored(primaryDesc, new[] { primaryDesc })));
        Assert.True(new DisplayTopologyState.HostDisconnected(9, new List<DisplayDescriptor> { primaryDesc })
            .Equals(new DisplayTopologyState.HostDisconnected(9, new[] { primaryDesc })));
        Assert.False(new DisplayTopologyState.HostDisconnected(9, new[] { primaryDesc })
            .Equals(new DisplayTopologyState.HostDisconnected(9, new[] { rightExternalDesc })));
    }
}
