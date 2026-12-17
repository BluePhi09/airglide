namespace Airglide;

public class ScreenContextTargetingTests
{
    const int ownPID = 9999;
    const int appPID = 4242;
    const int presenterPID = 5151;

    static OverlayExclusionPolicy Policy => new(
        excludedPIDs: new[] { ownPID },
        excludedBundleIDs: new[] { "Airglide" },
        excludeFloatingLayers: true);

    static DisplayGeometry PrimaryDisplay => new(1, new CGRect(0, 0, 1440, 900), 2.0);
    static DisplayGeometry SecondaryDisplay => new(2, new CGRect(1440, 0, 1920, 1080), 1.0);

    static ControlNode Node(int id, string name, string role, CGRect frame, CGRect windowFrame,
        nint? windowID = null, string? bundleID = null, string? windowTitle = null, int pid = appPID,
        DisplayGeometry? display = null, string? identifier = null, string[]? actions = null,
        string[]? ancestorRoles = null, string? containerID = null, string? containerRole = null, int? orderIndex = null)
    {
        display ??= PrimaryDisplay;
        return new ControlNode(id, pid, windowFrame, display.Bounds, name, role, frame, bundleID, windowID, windowTitle,
            display.Id, Identifier: identifier, Actions: actions, AncestorRoles: ancestorRoles,
            ContainerID: containerID, ContainerRole: containerRole, OrderIndex: orderIndex);
    }

    [Fact]
    public void AButtonReportedWithItsTextIsOneTarget()
    {
        var windowFrame = new CGRect(120, 80, 900, 640);
        var window = new WindowDescriptor(101, appPID, "Edge", windowFrame, "msedge", "Page", ZIndex: 0);
        var controls = new[]
        {
            Node(1, "Details", "Text", new CGRect(400, 300, 90, 30), windowFrame, 101, "msedge"),
            Node(2, "Details", "Button", new CGRect(400, 300, 90, 30), windowFrame, 101, "msedge", actions: new[] { "Invoke" })
        };
        var snapshot = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Edge", "msedge", window, new[] { window }, Controls: controls);
        var resolved = Assert.IsType<TargetResolution.Resolved>(ControlGrounder.Resolve(TargetQuery.Parse("Point to Details in Edge")!, snapshot, Policy));
        Assert.Equal("Button", resolved.Match.Control.Role);
        // Two buttons in different places are still two.
        var apart = controls.Append(Node(3, "Details", "Button", new CGRect(400, 500, 90, 30), windowFrame, 101, "msedge",
            actions: new[] { "Invoke" })).ToArray();
        Assert.IsType<TargetResolution.Ambiguous>(ControlGrounder.Resolve(TargetQuery.Parse("Point to Details")!,
            snapshot with { Controls = apart }, Policy));
    }

    [Fact]
    public void ABrowsersNewTabButtonIsPreferredToATabOfTheSameName()
    {
        var windowFrame = new CGRect(0, 0, 1200, 800);
        var window = new WindowDescriptor(101, appPID, "Microsoft Edge", windowFrame, "msedge", "New Tab - Microsoft Edge", ZIndex: 0);
        var controls = new[]
        {
            Node(1, "New Tab", "TabItem", new CGRect(10, 5, 220, 30), windowFrame, 101, "msedge", actions: new[] { "Select" }),
            Node(2, "New Tab", "Button", new CGRect(240, 5, 30, 30), windowFrame, 101, "msedge", actions: new[] { "Invoke" })
        };
        var snapshot = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Microsoft Edge", "msedge", window, new[] { window }, Controls: controls);
        var resolved = Assert.IsType<TargetResolution.Resolved>(ControlGrounder.Resolve(
            TargetQuery.Parse("Point to new tab in Microsoft Edge")!, snapshot, Policy));
        Assert.Equal("Button", resolved.Match.Control.Role);
    }

    [Fact]
    public void OneTargetKeepsTheButtonInsideASplitButtonAndNotTheTab()
    {
        var shapes = new[]
        {
            ("TabItem", new CGRect(10, 5, 220, 30)),
            ("SplitButton", new CGRect(236, 3, 60, 34)),
            ("Button", new CGRect(240, 5, 30, 30)),
            ("Text", new CGRect(240, 5, 30, 30))
        };
        var one = ControlGrounder.OneTarget(shapes, shape => shape.Item2, shape => shape.Item1, shape => shape.Item1 != "Text");
        Assert.Equal("Button", Assert.Single(one).Item1);
        // Two real buttons of one name stay two.
        var two = ControlGrounder.OneTarget(new[] { ("Button", new CGRect(0, 0, 30, 30)), ("Button", new CGRect(400, 0, 30, 30)) },
            shape => shape.Item2, shape => shape.Item1, _ => true);
        Assert.Equal(2, two.Count);
    }

    // The first one: screen and app context

    [Fact]
    public void TestFirstOneSelectsFirstVisibleContactAndCapturesTransientList()
    {
        var query = TargetQuery.Parse("The first one");
        Assert.NotNull(query);
        Assert.Equal(TargetQuery.IntentKind.Click, query!.Intent);
        Assert.Equal(new TargetQuery.OrdinalValue.Index(1), query.Ordinal);

        var windowFrame = new CGRect(120, 80, 900, 640);
        var window = new WindowDescriptor(101, appPID, "Outlook", windowFrame, "olk", "New Message", ZIndex: 0);

        // Dummy contact suggestions in a transient autocomplete list plus a background inbox grid.
        var contacts = new[]
        {
            Node(1, "Alex Rivera", "ListItem", new CGRect(240, 190, 260, 28), windowFrame, 101, "olk",
                actions: new[] { "Invoke" }, containerID: "contact-suggestions", containerRole: "List", orderIndex: 0),
            Node(2, "Blake Chen", "ListItem", new CGRect(240, 222, 260, 28), windowFrame, 101, "olk",
                actions: new[] { "Invoke" }, containerID: "contact-suggestions", containerRole: "List", orderIndex: 1),
            Node(3, "Casey Patel", "ListItem", new CGRect(240, 254, 260, 28), windowFrame, 101, "olk",
                actions: new[] { "Invoke" }, containerID: "contact-suggestions", containerRole: "List", orderIndex: 2),
            Node(4, "Inbox Row 1", "DataItem", new CGRect(130, 300, 200, 40), windowFrame, 101, "olk",
                actions: new[] { "Invoke" }, containerID: "mailbox-table", containerRole: "DataGrid", orderIndex: 0)
        };

        var snapshot = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Outlook", "olk", window,
            new[] { window }, Controls: contacts);

        var resolution = ControlGrounder.Resolve(query, snapshot, Policy);
        var resolved = Assert.IsType<TargetResolution.Resolved>(resolution);

        Assert.Equal("Alex Rivera", resolved.Match.Control.Name);
        Assert.Equal(new ControlSurface.LiveOuter(), resolved.Match.Surface);
        Assert.Equal(ScopedActionKind.Invoke, resolved.Match.PreferredAction);
        Assert.Empty(resolved.ExcludedNestedCopies);
        Assert.Equal(new[] { "Alex Rivera", "Blake Chen", "Casey Patel" }, resolved.CapturedList.Select(item => item.Name));

        // Also verify "last" and "second contact".
        var lastQuery = TargetQuery.Parse("Select the last suggestion");
        Assert.NotNull(lastQuery);
        var last = Assert.IsType<TargetResolution.Resolved>(ControlGrounder.Resolve(lastQuery!, snapshot, Policy));
        Assert.Equal("Casey Patel", last.Match.Control.Name);
        var second = Assert.IsType<TargetResolution.Resolved>(
            ControlGrounder.Resolve(TargetQuery.Parse("Click the second contact")!, snapshot, Policy));
        Assert.Equal("Blake Chen", second.Match.Control.Name);
    }

    [Fact]
    public void TestMultipleOrderedRegionsDetectAmbiguity()
    {
        var query = TargetQuery.Parse("The first one")!;
        var windowFrame = new CGRect(0, 0, 1200, 800);
        var window = new WindowDescriptor(102, appPID, "Notes", windowFrame, ZIndex: 0);

        var controls = new[]
        {
            Node(1, "Folder A", "TreeItem", new CGRect(20, 100, 180, 30), windowFrame, 102,
                containerID: "left-sidebar", containerRole: "Tree", orderIndex: 0),
            Node(2, "Note 1", "DataItem", new CGRect(240, 100, 220, 30), windowFrame, 102,
                containerID: "notes-table", containerRole: "DataGrid", orderIndex: 0)
        };

        var snapshot = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Notes", TargetWindow: window,
            VisibleWindows: new[] { window }, Controls: controls);

        var ambiguous = Assert.IsType<TargetResolution.Ambiguous>(ControlGrounder.Resolve(query, snapshot, Policy));
        Assert.Equal(2, ambiguous.Candidates.Count);
        Assert.Equal(new AmbiguityReason.MultipleOrderedRegions(2), ambiguous.Reason);
        Assert.Contains("Folder A", ambiguous.Clarification);
        Assert.Contains("Note 1", ambiguous.Clarification);
    }

    [Fact]
    public void TestScrollOrListChangeInvalidatesStaleTarget()
    {
        var windowFrame = new CGRect(100, 100, 800, 600);
        var window = new WindowDescriptor(103, appPID, "Outlook", windowFrame, ZIndex: 0);

        var originalFirst = Node(1, "Alex Rivera", "ListItem", new CGRect(200, 200, 240, 30), windowFrame, 103,
            containerID: "suggestions", containerRole: "List", orderIndex: 0);
        var scrolledFirst = Node(1, "Jordan Lee", "ListItem", new CGRect(200, 200, 240, 30), windowFrame, 103,
            containerID: "suggestions", containerRole: "List", orderIndex: 0);

        var before = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Outlook", TargetWindow: window,
            VisibleWindows: new[] { window }, Controls: new[] { originalFirst });
        var after = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Outlook", TargetWindow: window,
            VisibleWindows: new[] { window }, Controls: new[] { scrolledFirst });

        var stale = ControlGrounder.Revalidate(originalFirst, before, after, Policy);
        Assert.Equal(new StaleTargetReason.ControlChanged(), stale);
    }

    // Locate controls in a recursive screen share

    [Fact]
    public void TestRecursiveScreenShareSeparatesOuterLiveControlFromNestedVideoCopy()
    {
        var query = TargetQuery.Parse("Where is the Subscribe button on the show's YouTube page?");
        Assert.NotNull(query);
        Assert.Equal(TargetQuery.IntentKind.Locate, query!.Intent);
        Assert.Equal("Subscribe", query.Label);
        Assert.Equal("the show's YouTube page", query.ContextHint);

        var browserFrame = new CGRect(0, 25, 1440, 875);
        var browserWindow = new WindowDescriptor(201, appPID, "Google Chrome", browserFrame, "chrome",
            "Demo Show - YouTube", ZIndex: 0);

        // Nested video player inside the watch page showing a recursive screen share of the same page.
        var nestedVideo = new NestedMediaRegion("movie_player", NestedMediaRegion.Kind.VideoPlayer,
            new CGRect(60, 120, 880, 495), 201, "Group", "YouTube Video Player", new[] { "id:movie_player" });

        // Live outer Subscribe button below the player on the actual watch page.
        var liveSubscribe = Node(1, "Subscribe", "Button", new CGRect(320, 660, 112, 36), browserFrame, 201, "chrome",
            "Demo Show - YouTube", identifier: "subscribe-button", actions: new[] { "Invoke" },
            ancestorRoles: new[] { "Document", "Group" });
        // Recursive copy of Subscribe inside the nested video frame.
        var nestedSubscribeCopy = Node(2, "Subscribe", "Button", new CGRect(280, 490, 80, 24), browserFrame, 201, "chrome",
            "Demo Show - YouTube", identifier: "nested-subscribe", actions: new[] { "Invoke" },
            ancestorRoles: new[] { "Document", "Video" });

        var snapshot = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Google Chrome", "chrome", browserWindow,
            new[] { browserWindow }, Controls: new[] { liveSubscribe, nestedSubscribeCopy },
            NestedMediaRegions: new[] { nestedVideo }, OuterPageFrame: browserFrame,
            ChannelOrDocumentTitle: "Demo Show - YouTube");

        var analysis = RecursiveShareAnalyzer.Analyze(snapshot, Policy);
        Assert.Equal(browserFrame, analysis.OuterPageFrame);
        Assert.Single(analysis.NestedRegions);
        Assert.Equal(new ControlSurface.LiveOuter(), analysis.Surface(liveSubscribe.Id));
        Assert.Equal(new ControlSurface.NestedCopy("movie_player"), analysis.Surface(nestedSubscribeCopy.Id));

        var resolved = Assert.IsType<TargetResolution.Resolved>(ControlGrounder.Resolve(query, snapshot, Policy));
        Assert.Equal(liveSubscribe.Id, resolved.Match.Control.Id);
        Assert.Equal(new ControlSurface.LiveOuter(), resolved.Match.Surface);
        Assert.Equal(new[] { nestedSubscribeCopy.Id }, resolved.ExcludedNestedCopies.Select(item => item.Id));

        // Check that the guidance mark points at the live channel control (outside the nested video).
        var mark = resolved.Match.Control.GuidanceAction(PrimaryDisplay.Bounds, highlight: true).Validate(false);
        Assert.Equal("highlight", mark.Action);
        var markCenter = new CGPoint(
            (mark.X!.Value + mark.Width!.Value / 2) * PrimaryDisplay.Bounds.Width,
            (mark.Y!.Value + mark.Height!.Value / 2) * PrimaryDisplay.Bounds.Height);
        Assert.False(nestedVideo.Frame.Contains(markCenter));
        Assert.True(liveSubscribe.Frame.Contains(markCenter));
    }

    [Fact]
    public void TestNestedOnlyCopyRefusedWhenOuterControlMissing()
    {
        var query = TargetQuery.Parse("Click the Subscribe button")!;
        var browserFrame = new CGRect(0, 25, 1440, 875);
        var browserWindow = new WindowDescriptor(202, appPID, "Google Chrome", browserFrame, ZIndex: 0);
        var nestedVideo = new NestedMediaRegion("stream-preview", NestedMediaRegion.Kind.ScreenShareMirror,
            new CGRect(60, 120, 880, 495), Signals: new[] { "id:stream-preview" });
        var nestedOnly = Node(1, "Subscribe", "Button", new CGRect(280, 490, 80, 24), browserFrame, 202);

        var snapshot = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Google Chrome", TargetWindow: browserWindow,
            VisibleWindows: new[] { browserWindow }, Controls: new[] { nestedOnly },
            NestedMediaRegions: new[] { nestedVideo }, OuterPageFrame: browserFrame);

        var nested = Assert.IsType<TargetResolution.NestedOnly>(ControlGrounder.Resolve(query, snapshot, Policy));
        Assert.Single(nested.Candidates);
        Assert.Single(nested.Regions);
        Assert.Contains("Refusing to click", nested.Guidance);
    }

    [Fact]
    public void TestPresenterTileOcclusionAndChannelChangeDetected()
    {
        var browserFrame = new CGRect(0, 25, 1440, 875);
        var browserWindow = new WindowDescriptor(203, appPID, "Google Chrome", browserFrame, ZIndex: 1);
        var presenterTile = new WindowDescriptor(204, presenterPID, "StreamYard Presenter Tile",
            new CGRect(300, 640, 220, 140), ZIndex: 0);
        var liveSubscribe = Node(1, "Subscribe", "Button", new CGRect(320, 660, 112, 36), browserFrame, 203);

        var occludedSnapshot = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Google Chrome",
            TargetWindow: browserWindow, VisibleWindows: new[] { presenterTile, browserWindow },
            Controls: new[] { liveSubscribe }, ChannelOrDocumentTitle: "Demo Show - YouTube");
        var query = TargetQuery.Parse("Click Subscribe")!;
        var occluded = Assert.IsType<TargetResolution.Occluded>(ControlGrounder.Resolve(query, occludedSnapshot, Policy));
        Assert.Single(occluded.Candidates);
        Assert.Contains("StreamYard Presenter Tile", occluded.Reason);

        // Channel change check between guidance and action delegation.
        var cleanBefore = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Google Chrome",
            TargetWindow: browserWindow, VisibleWindows: new[] { browserWindow },
            Controls: new[] { liveSubscribe }, ChannelOrDocumentTitle: "Demo Show - YouTube");
        var switchedChannel = cleanBefore with { ChannelOrDocumentTitle = "Other Channel - YouTube" };
        var stale = ControlGrounder.Revalidate(liveSubscribe, cleanBefore, switchedChannel, Policy);
        Assert.Equal(new StaleTargetReason.ChannelOrContextChanged("Demo Show - YouTube", "Other Channel - YouTube"), stale);
    }

    // Overlay exclusion, ambiguity, and native action preference

    [Fact]
    public void TestAirglideOverlayExcludedFromSnapshotAndControls()
    {
        var overlayWindow = new WindowDescriptor(301, ownPID, "Airglide", new CGRect(400, 10, 240, 60),
            "Airglide", Layer: 25, ZIndex: 0);
        var appWindow = new WindowDescriptor(302, appPID, "Notepad", new CGRect(100, 100, 700, 500),
            "notepad", Layer: 0, ZIndex: 1);

        var selection = SnapshotSelector.SelectTargetWindow(new[] { overlayWindow, appWindow }, null, PrimaryDisplay, Policy);
        Assert.Equal((nint)302, selection.Target?.WindowID);
        Assert.Equal(new nint[] { 302 }, selection.Visible.Select(window => window.WindowID));
        Assert.Equal(new nint[] { 301 }, selection.Excluded.Select(window => window.WindowID));

        var overlayButton = Node(1, "Save", "Button", new CGRect(420, 20, 60, 30), overlayWindow.Bounds, 301,
            "Airglide", pid: ownPID);
        var realButton = Node(2, "Save", "Button", new CGRect(680, 540, 80, 30), appWindow.Bounds, 302,
            "notepad", actions: new[] { "Toggle", "Invoke" });

        var snapshot = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Notepad", TargetWindow: appWindow,
            VisibleWindows: new[] { appWindow }, ExcludedOverlayWindows: new[] { overlayWindow },
            Controls: new[] { overlayButton, realButton });

        var query = TargetQuery.Parse("Click Save")!;
        var resolved = Assert.IsType<TargetResolution.Resolved>(ControlGrounder.Resolve(query, snapshot, Policy));
        Assert.Equal(realButton.Id, resolved.Match.Control.Id);
        Assert.Equal(ScopedActionKind.Invoke, resolved.Match.PreferredAction);
        Assert.True(resolved.Match.PreferredAction.IsNativeScoped);

        // The live hit check rejects Airglide's own process the same way. It needs a desktop,
        // so the app's built-in checks cover the call itself.
        Assert.True(OverlayExclusionPolicy.AirglideDefault.IsExcluded(Environment.ProcessId));
    }

    [Fact]
    public void TestAmbiguousLiveLabelsAndSpatialDisambiguation()
    {
        var windowFrame = new CGRect(0, 0, 1000, 700);
        var window = new WindowDescriptor(401, appPID, "Editor", windowFrame, ZIndex: 0);
        var topSave = Node(1, "Save", "Button", new CGRect(800, 50, 70, 28), windowFrame, 401, actions: new[] { "Toggle" });
        var bottomSave = Node(2, "Save", "Button", new CGRect(800, 620, 70, 28), windowFrame, 401,
            actions: Array.Empty<string>());

        Assert.Equal(ScopedActionKind.Toggle, topSave.PreferredAction);
        Assert.Equal(ScopedActionKind.CoordinateClick, bottomSave.PreferredAction);

        var snapshot = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Editor", TargetWindow: window,
            VisibleWindows: new[] { window }, Controls: new[] { topSave, bottomSave });

        var ambiguous = Assert.IsType<TargetResolution.Ambiguous>(
            ControlGrounder.Resolve(TargetQuery.Parse("Click Save")!, snapshot, Policy));
        Assert.Equal(2, ambiguous.Candidates.Count);
        Assert.Equal(new AmbiguityReason.MultipleMatchingLabels("Save", 2), ambiguous.Reason);

        var resolved = Assert.IsType<TargetResolution.Resolved>(
            ControlGrounder.Resolve(TargetQuery.Parse("Click the top Save button")!, snapshot, Policy));
        Assert.Equal(topSave.Id, resolved.Match.Control.Id);
    }

    // Window move and display change cross-check and re-grounding

    [Fact]
    public void TestWindowMoveInvalidatesStaleTargetAndRegrounds()
    {
        var initialWindowFrame = new CGRect(100, 100, 700, 500);
        var movedWindowFrame = new CGRect(340, 220, 700, 500);

        var initialWindow = new WindowDescriptor(501, appPID, "Notes", initialWindowFrame, ZIndex: 0);
        var movedWindow = new WindowDescriptor(501, appPID, "Notes", movedWindowFrame, ZIndex: 0);

        var initialButton = Node(1, "Done", "Button", new CGRect(700, 140, 70, 28), initialWindowFrame, 501,
            identifier: "done-btn");
        var movedButton = Node(1, "Done", "Button", new CGRect(940, 260, 70, 28), movedWindowFrame, 501,
            identifier: "done-btn");

        var before = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Notes", TargetWindow: initialWindow,
            VisibleWindows: new[] { initialWindow }, Controls: new[] { initialButton });
        var after = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Notes", TargetWindow: movedWindow,
            VisibleWindows: new[] { movedWindow }, Controls: new[] { movedButton });

        var stale = ControlGrounder.Revalidate(initialButton, before, after, Policy);
        Assert.Equal(new StaleTargetReason.WindowMoved(new CGVector(240, 120)), stale);

        var regrounded = Assert.IsType<TargetResolution.Resolved>(ControlGrounder.Reground(initialButton, after, Policy));
        Assert.Equal(movedButton.Frame, regrounded.Match.Control.Frame);
    }

    [Fact]
    public void TestDisplayChangeInvalidatesStaleTargetAndRegroundsOnSecondaryDisplay()
    {
        var initialFrame = new CGRect(200, 120, 800, 600);
        var movedFrame = new CGRect(1640, 180, 800, 600);

        var selectedDisplay = SnapshotSelector.SelectDisplay(movedFrame, new[] { PrimaryDisplay, SecondaryDisplay });
        Assert.Equal(SecondaryDisplay.Id, selectedDisplay?.Id);

        var initialWindow = new WindowDescriptor(502, appPID, "Edge", initialFrame, ZIndex: 0);
        var movedWindow = new WindowDescriptor(502, appPID, "Edge", movedFrame, ZIndex: 0);

        var initialButton = Node(1, "Share", "Button", new CGRect(920, 150, 40, 28), initialFrame, 502,
            identifier: "share-btn");
        var movedButton = Node(1, "Share", "Button", new CGRect(2360, 210, 40, 28), movedFrame, 502,
            display: SecondaryDisplay, identifier: "share-btn");

        var before = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Edge", TargetWindow: initialWindow,
            VisibleWindows: new[] { initialWindow }, Controls: new[] { initialButton });
        var after = new ScreenContextSnapshot(SecondaryDisplay, appPID, "Edge", TargetWindow: movedWindow,
            VisibleWindows: new[] { movedWindow }, Controls: new[] { movedButton });

        var stale = ControlGrounder.Revalidate(initialButton, before, after, Policy);
        Assert.Equal(new StaleTargetReason.DisplayChanged(PrimaryDisplay.Id, SecondaryDisplay.Id), stale);

        var regrounded = Assert.IsType<TargetResolution.Resolved>(ControlGrounder.Reground(initialButton, after, Policy));
        Assert.Equal(SecondaryDisplay.Id, regrounded.Match.Control.DisplayID);
        var action = regrounded.Match.Control.ClickAction(SecondaryDisplay.Bounds);
        Assert.Equal((2380.0 - 1440) / 1920, action.X ?? -1, 3);
    }

    // Denied access, cancellation, retries, and context formatting

    [Fact]
    public async Task TestDeniedAccessibilityAccessReturnsAccessDeniedImmediately()
    {
        var query = TargetQuery.Parse("Click Save")!;
        var snapshot = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Notepad");

        var direct = ControlGrounder.Resolve(query, snapshot, Policy, accessibilityTrusted: false);
        Assert.IsType<TargetResolution.AccessDenied>(direct);

        var result = await ControlGrounder.ResolveWithRetry(query, _ => Task.FromResult(snapshot),
            maxAttempts: 3, policy: Policy, accessibilityTrusted: () => false);
        Assert.IsType<TargetResolution.AccessDenied>(result.Resolution);
        Assert.Equal(1, result.Attempts);
    }

    [Fact]
    public async Task TestCancellationStopsResolutionAndRetry()
    {
        var query = TargetQuery.Parse("The first one")!;
        var snapshot = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Outlook");
        var cancelled = new CancellationToken(true);

        var stale = Assert.IsType<TargetResolution.Stale>(
            ControlGrounder.Resolve(query, snapshot, Policy, token: cancelled));
        Assert.Equal(new StaleTargetReason.Cancelled(), stale.Reason);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ControlGrounder.ResolveWithRetry(
            query, _ => Task.FromResult(snapshot), maxAttempts: 3, policy: Policy, token: cancelled));
    }

    [Fact]
    public async Task TestBoundedRetryRecoversWhenTransientListAppears()
    {
        var query = TargetQuery.Parse("The first one")!;
        var windowFrame = new CGRect(0, 0, 900, 600);
        var window = new WindowDescriptor(601, appPID, "Outlook", windowFrame, ZIndex: 0);
        var empty = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Outlook", TargetWindow: window,
            VisibleWindows: new[] { window });
        var populated = empty with
        {
            Controls = new[]
            {
                Node(1, "Alex Rivera", "ListItem", new CGRect(200, 180, 220, 28), windowFrame, 601,
                    containerID: "contact-suggestions", containerRole: "List", orderIndex: 0)
            }
        };

        var outcome = await ControlGrounder.ResolveWithRetry(query,
            attempt => Task.FromResult(attempt == 1 ? empty : populated), maxAttempts: 3, policy: Policy);
        Assert.Equal(2, outcome.Attempts);
        var resolved = Assert.IsType<TargetResolution.Resolved>(outcome.Resolution);
        Assert.Equal("Alex Rivera", resolved.Match.Control.Name);
    }

    [Fact]
    public void TestFormatContextExcludesNestedCopiesAndWarnsAboutMediaRegions()
    {
        var windowFrame = new CGRect(0, 0, 1440, 900);
        var window = new WindowDescriptor(701, appPID, "Google Chrome", windowFrame, ZIndex: 0);
        var video = new NestedMediaRegion("yt-player", NestedMediaRegion.Kind.VideoPlayer, new CGRect(60, 100, 800, 450));
        var live = Node(1, "Subscribe", "Button", new CGRect(300, 600, 100, 32), windowFrame, 701,
            actions: new[] { "Invoke" });
        var copy = Node(2, "Nested Copy", "Button", new CGRect(200, 300, 80, 24), windowFrame, 701,
            actions: new[] { "Invoke" });

        var snapshot = new ScreenContextSnapshot(PrimaryDisplay, appPID, "Google Chrome", TargetWindow: window,
            VisibleWindows: new[] { window }, Controls: new[] { live, copy },
            NestedMediaRegions: new[] { video }, OuterPageFrame: windowFrame);
        string formatted = ControlGrounder.FormatContext(snapshot);
        Assert.Contains("1 Button \"Subscribe\" (0.243,0.684) [Invoke]", formatted);
        Assert.DoesNotContain("Nested Copy", formatted);
        Assert.Contains("Nested video/screen-share regions", formatted);
        Assert.Contains("- videoPlayer (yt-player) [0.042,0.111,0.556,0.500]", formatted);
    }

    // The grammars behind the queries above

    [Fact]
    public void TestNamedClickAndQueryGrammar()
    {
        Assert.Equal(new NamedClick("File", "Notepad"), NamedClick.Parse("Can you click on File in Notepad?"));
        Assert.Equal(new NamedClick("Save", null), NamedClick.Parse("click the “Save” button."));
        Assert.Null(NamedClick.Parse("click Save and close the window"));
        Assert.Null(NamedClick.Parse("don't click File"));

        Assert.Null(TargetQuery.Parse("How do I click Save?"));
        Assert.Null(TargetQuery.Parse("explain the Save button"));
        Assert.Null(TargetQuery.Parse("top"));
        Assert.Null(TargetQuery.Parse(new string('a', 161)));

        var top = TargetQuery.Parse("pick the top result in Edge")!;
        Assert.Equal(new TargetQuery.OrdinalValue.Index(1), top.Ordinal);
        Assert.Equal(TargetQuery.SpatialHintKind.Top, top.SpatialHint);
        Assert.Equal("result", top.ItemKind);
        Assert.Equal("Edge", top.App);

        var left = TargetQuery.Parse("highlight the leftmost Share control")!;
        Assert.Equal((TargetQuery.IntentKind.Locate, "Share", TargetQuery.SpatialHintKind.Left),
            (left.Intent, left.Label, left.SpatialHint));

        Assert.Equal(new TargetQuery.OrdinalValue.Last(), TargetQuery.ParseOrdinalLabel("the last item"));
        Assert.Equal(new TargetQuery.OrdinalValue.Index(3), TargetQuery.ParseOrdinalLabel("3rd"));
        Assert.Null(TargetQuery.ParseOrdinalLabel("Save"));
        Assert.Equal("7", NativeControl.Digit("Seven"));
        Assert.Equal("7", NativeControl.Digit("7"));
        Assert.Null(NativeControl.Digit("77"));
    }
}
