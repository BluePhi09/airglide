using System.Runtime.InteropServices;
using System.Windows.Automation;
using Drawing = System.Drawing;
using Element = System.Windows.Automation.AutomationElement;

namespace Airglide;

// Immutable snapshot. The scanner hands off the UI Automation references only after traversal ends.
sealed partial class NativeControl
{
    public Element Element { get; }
    public string Name { get; }
    public string Role { get; }
    /// Screen pixels from the top left of the primary display, as UI Automation reports them.
    public CGRect Frame { get; }
    public CGRect WindowFrame { get; }
    public uint DisplayID { get; }
    public ScopedActionKind PreferredAction { get; }
    public ControlSurface Surface { get; }
    public string? Subrole { get; }
    public string? Identifier { get; }
    public IReadOnlyList<string> AncestorRoles { get; }
    public string? ContainerID { get; }
    public string? ContainerRole { get; }
    public int? OrderIndex { get; }
    readonly nint window;
    readonly nint root;
    readonly CGRect display;
    readonly bool calculator;
    readonly string runtime;
    readonly int process;
    readonly Rect bounds;
    readonly OverlayExclusionPolicy policy;

    NativeControl(Element element, string name, string role, Rect bounds, CGRect windowFrame, uint displayID,
        ScopedActionKind preferredAction, ControlSurface surface, string? subrole, string? identifier,
        IReadOnlyList<string> ancestorRoles, string? containerID, string? containerRole, int? orderIndex,
        nint window, nint root, CGRect display, bool calculator, string runtime, int process, OverlayExclusionPolicy policy)
    {
        Element = element; Name = name; Role = role; this.bounds = bounds;
        Frame = new(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        WindowFrame = windowFrame; DisplayID = displayID; PreferredAction = preferredAction; Surface = surface;
        Subrole = subrole; Identifier = identifier; AncestorRoles = ancestorRoles; ContainerID = containerID;
        ContainerRole = containerRole; OrderIndex = orderIndex; this.window = window; this.root = root;
        this.display = display; this.calculator = calculator; this.runtime = runtime; this.process = process;
        this.policy = policy;
    }

    // Of two views of one control, keep the one that can act, then the one that knows its list.
    int Rank => (Surface.IsLiveOuter ? 4 : 0) + (PreferredAction.IsNativeScoped ? 2 : 0) + (ContainerRole != null ? 1 : 0);

    /// The window this control was found in.
    public nint Window => window;

    /// The same control in the shape the reviewed pointer input checks before a click.
    public Desktop.Landmark Landmark => new(Name, Role, runtime, process, bounds);

    sealed record DiscoveryResult(List<NativeControl> Controls, List<NestedMediaRegion> NestedRegions,
        CGRect WindowFrame, string? WindowTitle, CGRect? OuterPageFrame)
    {
        public DiscoveryResult Emptied() => this with { Controls = new() };
    }

    sealed record QueueEntry(Element Element, nint Root, IReadOnlyList<string> AncestorRoles, string? ContainerID,
        string? ContainerRole, int? OrderIndex, string? NestedRegionID);

    const int MaximumControls = 48, MaximumQueue = 320, MaximumChildren = 64, MaximumAncestors = 10;
    const int DiscoveryMilliseconds = 700, ReadMilliseconds = 1300, PressMilliseconds = 1300;

    public static Task<List<NativeControl>> Scan(Desktop.Target target, string? label = null, CancellationToken token = default) =>
        Scan(target.Process, Bounds(target.Display), label, target.Window, null, token);

    /// The pressable controls of the front window of `pid`, in reading order of the tree. With a label,
    /// only the live controls with that exact label, and nothing at all when the window could not be
    /// searched completely. A label such as "the first one" resolves against the one visible list.
    public static async Task<List<NativeControl>> Scan(int pid, CGRect display, string? label = null, nint window = 0,
        OverlayExclusionPolicy? policy = null, CancellationToken token = default)
    {
        policy ??= OverlayExclusionPolicy.AirglideDefault;
        if (pid <= 0 || policy.IsExcluded(pid) || display.IsEmpty || token.IsCancellationRequested) return new();
        if (window == 0) window = FocusedWindow(pid);
        if (window == 0 || !IsFront(window, pid)) return new();
        bool calculator = IsCalculator(pid, window);
        uint displayID = ResolveDisplayID(display);
        var ordinalQuery = label == null ? null : TargetQuery.ParseOrdinalLabel(label);
        DiscoveryResult outcome;
        try
        {
            outcome = await Desktop.Bounded(() => DiscoverFull(pid, window, displayID, display,
                ordinalQuery == null ? label : null, calculator, false, policy, token), token, ReadMilliseconds);
        }
        catch (Exception) { return new(); }
        if (token.IsCancellationRequested || !IsFront(window, pid)) return new();

        var liveControls = outcome.Controls.Where(control => control.Surface.IsLiveOuter).ToList();
        // A label names one control the same way pointing at it does, so a tab never competes with its button.
        if (ordinalQuery == null)
            return label == null ? liveControls : ControlGrounder.OneTarget(liveControls, control => control.Frame,
                control => control.Role, control => control.PreferredAction.IsNativeScoped);

        var nodes = liveControls.Select((control, index) => control.ToControlNode(index + 1, pid));
        var lists = SnapshotSelector.OrderedLists(nodes);
        var transient = lists.Where(list => list.Items[0].IsInTransientSuggestionContainer).ToList();
        var activeLists = transient.Count == 0 ? lists : transient;
        if (activeLists.Count != 1) return new();
        var items = activeLists[0].Items;
        ControlNode? chosen = ordinalQuery switch
        {
            TargetQuery.OrdinalValue.Index { Value: var oneBased } =>
                oneBased - 1 >= 0 && oneBased - 1 < items.Count ? items[oneBased - 1] : null,
            _ => items.LastOrDefault()
        };
        if (chosen == null || chosen.Id < 1 || chosen.Id > liveControls.Count) return new();
        return new() { liveControls[chosen.Id - 1] };
    }

    public static Task<(ScreenContextSnapshot Snapshot, List<NativeControl> Controls)> CaptureSnapshot(
        Desktop.Target target, OverlayExclusionPolicy? policy = null, CancellationToken token = default) =>
        CaptureSnapshot(Bounds(target.Display), target.Process, target.Window, policy, token);

    /// Captures a grounded snapshot alongside the live controls it was built from. Control number n
    /// in the snapshot is entry n - 1 of the returned controls.
    public static async Task<(ScreenContextSnapshot Snapshot, List<NativeControl> Controls)> CaptureSnapshot(
        CGRect display, int? pid = null, nint window = 0, OverlayExclusionPolicy? policy = null,
        CancellationToken token = default)
    {
        policy ??= OverlayExclusionPolicy.AirglideDefault;
        var front = window != 0 ? (Window: window, Pid: Pid(window)) : Front(policy);
        int targetPID = pid ?? (front.Pid > 0 ? front.Pid : -1);
        if (window == 0) window = targetPID == front.Pid ? front.Window : targetPID > 0 ? FocusedWindow(targetPID) : 0;
        string? bundleID = targetPID > 0 ? ProcessName(targetPID) : null;
        string appName = bundleID ?? "unknown";
        var geometry = new DisplayGeometry(ResolveDisplayID(display), display, ScaleFactor(display));

        var rawWindows = CurrentWindowDescriptors();
        bool usable = targetPID > 0 && window != 0 && !policy.IsExcluded(targetPID, bundleID) && !display.IsEmpty
            && !token.IsCancellationRequested && IsTrusted(targetPID) && IsFront(window, targetPID);
        DiscoveryResult? outcome = null;
        if (usable)
        {
            bool calculator = IsCalculator(targetPID, window);
            try
            {
                outcome = await Desktop.Bounded(() => DiscoverFull(targetPID, window, geometry.Id, display, null,
                    calculator, true, policy, token), token, ReadMilliseconds);
            }
            catch (Exception) { outcome = null; }
        }

        // A window above the target counts as covering it only when a pointer at one of the
        // target's controls really lands on it. Click-through and invisible windows never do.
        var covering = new HashSet<nint>();
        foreach (var control in outcome?.Controls ?? new())
            if (control.Surface is ControlSurface.Occluded covered) covering.Add(covered.WindowID);
        var popups = OwnedPopups(window, targetPID);
        int targetZ = rawWindows.FirstOrDefault(item => item.WindowID == window)?.ZIndex ?? int.MaxValue;
        var windows = rawWindows.Where(item => !popups.Contains(item.WindowID)
            && (item.ZIndex >= targetZ || covering.Contains(item.WindowID) || policy.IsExcluded(item))).ToList();
        var selection = SnapshotSelector.SelectTargetWindow(windows, targetPID > 0 ? targetPID : null, geometry, policy);
        var targetWindow = selection.Visible.FirstOrDefault(item => item.WindowID == window) ?? selection.Target;

        if (outcome == null)
            return (new ScreenContextSnapshot(geometry, targetPID, appName, bundleID, targetWindow,
                selection.Visible, selection.Excluded), new());

        // A control under one of Airglide's own windows or under the app's own popup is left out.
        var visible = selection.Visible.Select(item => item.WindowID).ToHashSet();
        var controls = outcome.Controls.Where(control =>
            control.Surface is not ControlSurface.Occluded covered || visible.Contains(covered.WindowID)).ToList();
        string? title = outcome.WindowTitle ?? targetWindow?.Title;
        var nodes = controls.Select((control, index) =>
            control.ToControlNode(index + 1, targetPID, bundleID, targetWindow?.WindowID, title)).ToList();
        var snapshot = new ScreenContextSnapshot(geometry, targetPID, appName, bundleID, targetWindow,
            selection.Visible, selection.Excluded, nodes, outcome.NestedRegions,
            outcome.OuterPageFrame ?? targetWindow?.Bounds, title);
        return (snapshot, controls);
    }

    public static Task<(TargetResolution Resolution, ScreenContextSnapshot Snapshot, NativeControl? Control)> Resolve(
        string prompt, Desktop.Target target, OverlayExclusionPolicy? policy = null, CancellationToken token = default) =>
        Resolve(prompt, Bounds(target.Display), target.Process, target.Window, policy, token);

    /// Resolves a natural-language target (a named click, "the first one", or "where is …") on the live desktop.
    public static async Task<(TargetResolution Resolution, ScreenContextSnapshot Snapshot, NativeControl? Control)> Resolve(
        string prompt, CGRect display, int? pid = null, nint window = 0, OverlayExclusionPolicy? policy = null,
        CancellationToken token = default)
    {
        var capture = await CaptureSnapshot(display, pid, window, policy, token);
        if (TargetQuery.Parse(prompt) is not { } query)
            return (new TargetResolution.NotFound("Not a direct control reference."), capture.Snapshot, null);
        var resolution = ControlGrounder.Resolve(query, capture.Snapshot, policy,
            capture.Snapshot.FrontPID <= 0 || IsTrusted(capture.Snapshot.FrontPID), token);
        if (resolution is TargetResolution.Resolved { Match.Control.Id: var id } && id >= 1 && id <= capture.Controls.Count)
            return (resolution, capture.Snapshot, capture.Controls[id - 1]);
        return (resolution, capture.Snapshot, null);
    }

    public ControlNode ToControlNode(int id, int pid, string? bundleID = null, nint? windowID = null, string? windowTitle = null) =>
        new(id, pid, WindowFrame, display, Name, Role, Frame, bundleID, windowID, windowTitle, DisplayID, Subrole,
            Identifier, PreferredAction.IsNativeScoped ? new[] { PreferredAction.RawValue } : Array.Empty<string>(),
            AncestorRoles, ContainerID, ContainerRole, OrderIndex, true, true, calculator && Role == "Button");

    /// Why this control may no longer be used, or null while it is still the same control in the
    /// same place: same app in front, same display, window not moved, and the pointer position
    /// of its center still lands on it.
    public async Task<StaleTargetReason?> Revalidate(int pid, uint? currentDisplayID = null,
        CGRect? currentDisplayBounds = null, double tolerance = 2.0, CancellationToken token = default)
    {
        if (token.IsCancellationRequested) return new StaleTargetReason.Cancelled();
        if (!IsTrusted(pid)) return new StaleTargetReason.AccessDenied();
        if (!IsFront(window, pid) || policy.IsExcluded(pid))
            return new StaleTargetReason.AppChanged(pid, Pid(GetForegroundWindow()));
        if (currentDisplayID is uint liveID && DisplayID != 0 && liveID != DisplayID)
            return new StaleTargetReason.DisplayChanged(DisplayID, liveID);
        var liveBounds = currentDisplayBounds ?? (DisplayID != 0 ? DisplayBounds(DisplayID) : display);
        if (liveBounds != display) return new StaleTargetReason.DisplayBoundsChanged();
        if (WindowBounds(window) is not { } currentWindowFrame) return new StaleTargetReason.WindowMissing();
        if (!WindowFrame.IsEmpty)
        {
            double dx = currentWindowFrame.MinX - WindowFrame.MinX, dy = currentWindowFrame.MinY - WindowFrame.MinY;
            if (Math.Abs(dx) > tolerance || Math.Abs(dy) > tolerance)
                return new StaleTargetReason.WindowMoved(new CGVector(dx, dy));
            if (Math.Abs(currentWindowFrame.Width - WindowFrame.Width) > tolerance
                || Math.Abs(currentWindowFrame.Height - WindowFrame.Height) > tolerance)
                return new StaleTargetReason.WindowResized();
        }
        try
        {
            return await Desktop.Bounded<StaleTargetReason?>(() =>
            {
                var request = Metadata();
                using var scope = request.Activate();
                Element current;
                try { current = Element.GetUpdatedCache(request); }
                catch (Exception e) when (IsProviderFailure(e)) { return new StaleTargetReason.ControlChanged(); }
                if (RoleName(current) != Role || Describe(current, Role, calculator) is not { } now || now.Name != Name)
                    return new StaleTargetReason.ControlChanged();
                double cdx = now.Bounds.X - bounds.X, cdy = now.Bounds.Y - bounds.Y;
                if (Math.Abs(cdx) > tolerance || Math.Abs(cdy) > tolerance
                    || Math.Abs(now.Bounds.Width - bounds.Width) > tolerance
                    || Math.Abs(now.Bounds.Height - bounds.Height) > tolerance)
                    return new StaleTargetReason.ControlMoved(new CGVector(cdx, cdy));
                var point = Center(now.Bounds);
                nint hit = GetAncestor(WindowFromPoint(point), 2);
                if (hit != root && !OwnedPopups(window, pid).Contains(hit))
                    return new StaleTargetReason.Occluded(ProcessName(Pid(hit)) ?? "another window");
                return HitMatches(point, runtime, Role, Name, now.Bounds) ? null : new StaleTargetReason.ControlChanged();
            }, token, ReadMilliseconds);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new StaleTargetReason.Cancelled(); }
        catch (Exception) { return new StaleTargetReason.ControlChanged(); }
    }

    /// Uses the control through its own UI Automation pattern. Nothing moves the pointer. A control
    /// with no pattern of its own is tried through its accessible default action, and when it has
    /// none either the caller is told to use a reviewed pointer click.
    public async Task Press(int pid, CancellationToken token = default)
    {
        if (Surface is ControlSurface.NestedCopy)
            throw new UserIssue("Refused to click a control inside a nested video or screen-share preview.");
        if (Surface is ControlSurface.AppOverlay)
            throw new UserIssue("Refused to click an Airglide overlay control.");
        switch (await Revalidate(pid, token: token))
        {
            case null: break;
            case StaleTargetReason.AccessDenied: throw new UserIssue(ControlGrounder.AccessDeniedMessage);
            case StaleTargetReason.Cancelled: throw new OperationCanceledException(token);
            case StaleTargetReason.DisplayChanged or StaleTargetReason.DisplayBoundsChanged:
                throw new UserIssue("The display changed before the action ran. Please try again.");
            case StaleTargetReason.WindowMoved or StaleTargetReason.WindowResized:
                throw new UserIssue("The target window moved or resized. Please try again.");
            default: throw new UserIssue("The control or focused window changed. Please try again.");
        }
        // Like the Mac, act only while the target itself is the front window, bringing it forward
        // from behind Airglide's own windows but never from behind another app.
        if (!IsFront(window, pid) || !BringForward(window) || token.IsCancellationRequested)
            throw new UserIssue("The control or focused window changed. Please try again.");
        bool pressed;
        try { pressed = await Desktop.Bounded(Perform, token, PressMilliseconds); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (UserIssue) { throw; }
        catch (Exception) { pressed = false; }
        if (!pressed) throw new UserIssue("Couldn’t confirm the control was pressed. Check the app before retrying.");
    }

    bool Perform()
    {
        try
        {
            if (PreferredAction == ScopedActionKind.Invoke)
                ((InvokePattern)Element.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            else if (PreferredAction == ScopedActionKind.Toggle)
                ((TogglePattern)Element.GetCurrentPattern(TogglePattern.Pattern)).Toggle();
            else if (PreferredAction == ScopedActionKind.SelectionItem)
                ((SelectionItemPattern)Element.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            else if (PreferredAction == ScopedActionKind.ExpandCollapse)
            {
                var pattern = (ExpandCollapsePattern)Element.GetCurrentPattern(ExpandCollapsePattern.Pattern);
                switch (pattern.Current.ExpandCollapseState)
                {
                    case ExpandCollapseState.Expanded: pattern.Collapse(); break;
                    case ExpandCollapseState.LeafNode: return false;
                    default: pattern.Expand(); break;
                }
            }
            else return DefaultAction();
            return true;
        }
        catch (Exception e) when (IsProviderFailure(e)) { return false; }
    }

    // The accessible object under the control's center, used only when it is this control
    // and it names a default action.
    bool DefaultAction()
    {
        var point = Center(bounds);
        if (AccessibleObjectFromPoint(point, out var accessible, out object child) != 0 || accessible == null)
            throw new UserIssue($"“{Name}” has no action of its own. Use a reviewed pointer click instead.");
        try
        {
            string? name = accessible.get_accName(child), action = accessible.get_accDefaultAction(child);
            if (string.IsNullOrWhiteSpace(action) || name?.Trim() != Name)
                throw new UserIssue($"“{Name}” has no action of its own. Use a reviewed pointer click instead.");
            accessible.accDoDefaultAction(child);
            return true;
        }
        catch (Exception e) when (e is COMException or ArgumentException or NotImplementedException)
        {
            throw new UserIssue($"“{Name}” has no action of its own. Use a reviewed pointer click instead.");
        }
        finally { Marshal.ReleaseComObject(accessible); }
    }

    static DiscoveryResult DiscoverFull(int pid, nint window, uint displayID, CGRect display, string? label,
        bool calculator, bool keepCovered, OverlayExclusionPolicy policy, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        bool Expired() => clock.ElapsedMilliseconds >= DiscoveryMilliseconds;
        var empty = new DiscoveryResult(new(), new(), CGRect.Zero, null, null);
        if (token.IsCancellationRequested || !IsTrusted(pid) || !IsFront(window, pid)) return empty;
        var windowFrame = WindowBounds(window) ?? CGRect.Zero;
        string? windowTitle = WindowTitle(window);
        CGRect? outerPageFrame = null;
        var nestedRegions = new List<NestedMediaRegion>();
        var results = new List<NativeControl>();
        var queue = new List<QueueEntry>();
        var request = Metadata();
        using var scope = request.Activate();
        DiscoveryResult Current(bool withControls) =>
            new(withControls ? results : new(), nestedRegions, windowFrame, windowTitle, outerPageFrame);

        // The app's own menus and drop-downs are separate windows that belong to the front window.
        var popups = OwnedPopups(window, pid);
        foreach (nint handle in new[] { window }.Concat(popups))
        {
            try { queue.Add(new(Element.FromHandle(handle), handle, Array.Empty<string>(), null, null, null, null)); }
            catch (Exception e) when (IsProviderFailure(e)) { if (handle == window) return empty; }
        }

        int index = 0;
        while (index < queue.Count && results.Count < MaximumControls && !Expired())
        {
            if (token.IsCancellationRequested) return Current(false);
            var entry = queue[index];
            index += 1;
            var node = entry.Element;
            string? role;
            string? nodeID, nodeTitle, nodeClass, mediaRole;
            Rect nodeBounds;
            try
            {
                var info = node.Cached;
                if (info.IsPassword || hidden.Contains(info.ControlType)) continue;
                role = RoleName(node);
                nodeID = Text(info.AutomationId);
                nodeClass = Text(info.ClassName);
                nodeTitle = Text(info.Name) ?? Text(info.HelpText);
                mediaRole = MediaRole(node, info);
                nodeBounds = info.BoundingRectangle;
            }
            catch (Exception e) when (IsProviderFailure(e)) { continue; }
            bool hasFrame = !nodeBounds.IsEmpty && nodeBounds.Width > 0 && nodeBounds.Height > 0
                && !double.IsInfinity(nodeBounds.Width) && !double.IsInfinity(nodeBounds.Height);
            var nodeFrame = hasFrame ? new CGRect(nodeBounds.X, nodeBounds.Y, nodeBounds.Width, nodeBounds.Height) : CGRect.Zero;
            bool pressable = Desktop.roles.Any(type => type.ProgrammaticName.EndsWith("." + role, StringComparison.Ordinal));

            if (role == "Document" && outerPageFrame == null && hasFrame) outerPageFrame = nodeFrame;

            // A region is a container. The front window itself and a single button never are,
            // whatever their titles say.
            string? activeNestedRegionID = entry.NestedRegionID;
            if (activeNestedRegionID == null && hasFrame && index > 1 && !pressable && role != "Window")
            {
                var signals = RecursiveShareAnalyzer.IsMediaSignal(mediaRole ?? role, nodeID, nodeTitle);
                signals.AddRange(RecursiveShareAnalyzer.IsMediaSignal("", nodeClass, null)
                    .Select(signal => "class:" + signal[3..]));
                bool isNestedDocument = role == "Document" && entry.AncestorRoles.Contains("Document");
                if (signals.Count > 0 || isNestedDocument)
                {
                    string regionID = nodeID ?? $"nested-{nestedRegions.Count + 1}";
                    var kind = isNestedDocument ? NestedMediaRegion.Kind.EmbeddedFrame
                        : signals.Any(signal => signal.Contains("pip")) ? NestedMediaRegion.Kind.PictureInPicture
                        : NestedMediaRegion.Kind.VideoPlayer;
                    nestedRegions.Add(new(regionID, kind, nodeFrame, null, mediaRole ?? role, nodeTitle,
                        isNestedDocument ? new[] { "nestedDocument" } : signals));
                    activeNestedRegionID = regionID;
                }
            }

            if (pressable && Expired())
            {
                if (label != null) return Current(false);
                break;
            }
            if (pressable && Control(node, role, window, entry.Root, windowFrame, displayID, display, calculator,
                    entry.AncestorRoles, entry.ContainerID, entry.ContainerRole, entry.OrderIndex,
                    activeNestedRegionID, keepCovered, popups, policy, label) is { } match)
            {
                // A popup can be reached from its own window and from the control that opened it.
                // Keep one entry, the one that knows its list.
                int known = results.FindIndex(item => item.runtime == match.runtime
                    || (item.Role == match.Role && item.Name == match.Name && item.bounds == match.bounds));
                if (known < 0) results.Add(match);
                else if (match.Rank > results[known].Rank) results[known] = match;
                if (label != null && results.Count(item => item.Surface.IsLiveOuter) > 1) return Current(true);
            }

            int limit = Math.Min(MaximumChildren, MaximumQueue - queue.Count);
            if (limit <= 0 || Expired() || token.IsCancellationRequested || leaves.Contains(role)) continue;

            // What a popup window shows is one transient list, like a popover on the Mac,
            // unless a list or menu inside it says more.
            bool isPopupRoot = entry.Root != window && entry.AncestorRoles.Count == 0;
            bool isOrderedContainer = orderedContainerRoles.Contains(role) || isPopupRoot;
            string containerRole = orderedContainerRoles.Contains(role) ? role : "Popup";
            string? nextContainerID = isOrderedContainer ? nodeID ?? nodeTitle ?? $"{containerRole}-{index}" : entry.ContainerID;
            string? nextContainerRole = isOrderedContainer ? containerRole : entry.ContainerRole;
            var nextAncestors = entry.AncestorRoles.Count < MaximumAncestors
                ? entry.AncestorRoles.Append(mediaRole ?? role).ToArray() : entry.AncestorRoles;

            // Children are read one at a time, like the Mac asks for at most a limited range, so a
            // long list cannot hold the read past its time. Each step counts against the clock and
            // the budget; what is on screen is kept. A labelled search that cannot see all of a
            // list finds nothing rather than guessing; an unlabelled one keeps what it saw.
            var (children, complete) = Children(node, request, limit, Expired, token);
            if (!complete && label != null) return Current(false);
            // Items are numbered among themselves, so the button of a drop-down does not shift them.
            int itemIndex = 0;
            for (int childIndex = 0; childIndex < children.Count; childIndex++)
            {
                int? order = entry.OrderIndex;
                if (isOrderedContainer)
                {
                    bool isItem;
                    try { isItem = itemRoles.Contains(RoleName(children[childIndex])); }
                    catch (Exception e) when (IsProviderFailure(e)) { isItem = false; }
                    order = isItem ? itemIndex++ : childIndex;
                }
                queue.Add(new(children[childIndex], entry.Root, nextAncestors, nextContainerID, nextContainerRole,
                    order, activeNestedRegionID));
            }
        }
        if (label != null && (index < queue.Count || queue.Count >= MaximumQueue)) return Current(false);
        if (token.IsCancellationRequested || !IsFront(window, pid)) return Current(false);
        return Current(true);
    }

    // Reads at most four times the limit of children, one step at a time. When they fit, every readable
    // child is kept, as before; otherwise only those on screen, in order, up to the limit. Complete is false
    // when the walk stopped early or more on-screen children were seen than fit.
    static (List<Element> Children, bool Complete) Children(Element node, CacheRequest request, int limit,
        Func<bool> expired, CancellationToken token)
    {
        var readable = new List<Element>();
        var onScreen = new List<Element>();
        bool complete = true;
        try
        {
            var child = walker.GetFirstChild(node, request);
            for (int steps = 0; child != null; steps++)
            {
                if (steps >= 4 * limit || expired() || token.IsCancellationRequested) { complete = false; break; }
                var info = child.Cached;
                if (!info.IsPassword && !hidden.Contains(info.ControlType))
                {
                    readable.Add(child);
                    if (!info.IsOffscreen) onScreen.Add(child);
                }
                child = walker.GetNextSibling(child, request);
            }
        }
        catch (Exception e) when (IsProviderFailure(e)) { complete = false; }
        if (complete && readable.Count <= limit) return (readable, true);
        return (onScreen.Take(limit).ToList(), complete && onScreen.Count <= limit);
    }

    /// The front window of `pid`, or zero when that app is not in front. While one of Airglide's
    /// own windows has the keyboard, the app right behind it still counts as in front.
    public static nint FocusedWindow(int pid)
    {
        var front = Front(OverlayExclusionPolicy.AirglideDefault);
        if (front.Pid == pid && front.Window != 0) return front.Window;
        nint foreground = GetForegroundWindow();
        return foreground != 0 && Pid(foreground) == pid && IsFront(foreground, pid) ? foreground : 0;
    }

    /// The window a request is about: the foreground window, the app that was last in front
    /// before Airglide, or the first ordinary window behind Airglide's own.
    public static (nint Window, int Pid) Front(OverlayExclusionPolicy? policy = null)
    {
        policy ??= OverlayExclusionPolicy.AirglideDefault;
        ActivationHistory.Start();
        nint foreground = GetForegroundWindow();
        if (foreground != 0 && Pid(foreground) is int pid && pid > 0 && !policy.IsExcluded(pid, ProcessName(pid)))
            return (foreground, pid);
        WindowCandidate? recent = null;
        if (ActivationHistory.Last is var last && last != 0 && WindowBounds(last) != null && Pid(last) is int lastPid
            && lastPid > 0 && !policy.IsExcluded(lastPid, ProcessName(lastPid)))
            recent = new(last, lastPid, Ordinary(last, WindowTitle(last)), false);
        var zOrder = CurrentWindowDescriptors()
            .Where(item => !policy.IsExcluded(item) && !item.IsMinimized && item.Layer == 0)
            .Select(item => new WindowCandidate(item.WindowID, item.Pid, Ordinary(item.WindowID, item.Title),
                (GetWindowLongPtrW(item.WindowID, -20) & 0x8) != 0));
        return PickFront(recent, zOrder);
    }

    // A titled window of its own that can be seen and clicked: not a tool window, not owned by
    // another window, not click-through and not fully transparent.
    static bool Ordinary(nint window, string? title)
    {
        if (title is not { Length: > 0 } || GetWindow(window, 4) != 0) return false;
        long extended = GetWindowLongPtrW(window, -20);
        const long tool = 0x80, transparent = 0x20, layered = 0x80000;
        if ((extended & (tool | transparent)) != 0) return false;
        return (extended & layered) == 0 || !GetLayeredWindowAttributes(window, out _, out byte alpha, out uint flags)
            || (flags & 2) == 0 || alpha > 0;
    }

    /// The last window of another app that had the foreground, kept from Windows' own
    /// foreground notifications on the interface thread.
    static class ActivationHistory
    {
        static nint last;
        static nint hook;
        static WinEventProc? callback;
        public static nint Last => Volatile.Read(ref last);

        public static void Start()
        {
            if (Volatile.Read(ref hook) != 0 || Application.Current?.Dispatcher is not { } dispatcher) return;
            if (!dispatcher.CheckAccess()) { dispatcher.BeginInvoke(Start); return; }
            callback = (_, _, window, _, _, _, _) => Remember(window);
            hook = SetWinEventHook(0x0003, 0x0003, 0, callback, 0, 0, 0);
            Remember(GetForegroundWindow());
        }

        static void Remember(nint window)
        {
            if (window != 0 && Pid(window) is int pid && pid > 0 && pid != Environment.ProcessId)
                Volatile.Write(ref last, GetAncestor(window, 2) is var top && top != 0 ? top : window);
        }
    }

    static bool IsFront(nint window, int pid)
    {
        if (window == 0 || !IsWindow(window) || !IsWindowVisible(window) || IsIconic(window) || Pid(window) != pid)
            return false;
        nint foreground = GetForegroundWindow();
        return foreground != 0 && (foreground == window || Pid(foreground) == Environment.ProcessId);
    }

    static bool BringForward(nint window)
    {
        nint foreground = GetForegroundWindow();
        if (foreground == window) return true;
        if (foreground == 0 || Pid(foreground) != Environment.ProcessId) return false;
        SetForegroundWindow(window);
        return GetForegroundWindow() == window;
    }

    /// Windows asks for no accessibility permission. It does keep an app from reading the
    /// controls of an app that runs with higher privileges.
    public static bool IsTrusted(int pid) => ProcessRights.CanDrive(pid);

    // Never fetch editable fields or text, so a typed value or a line of a document cannot be read.
    static readonly ControlType[] hidden = { ControlType.Edit, ControlType.Text, ControlType.ScrollBar,
        ControlType.Thumb, ControlType.Separator, ControlType.ToolTip, ControlType.Image };
    // The control view, the tree the cached reads use by default. Children are not filtered by the walker,
    // so every child read counts against the budget.
    static readonly TreeWalker walker = TreeWalker.ControlViewWalker;
    static readonly HashSet<string> leaves = new() { "Button", "CheckBox", "RadioButton", "Hyperlink", "ProgressBar", "Slider" };
    static readonly HashSet<string> orderedContainerRoles = new() { "List", "Menu", "DataGrid", "Table", "Tree", "ComboBox" };
    static readonly HashSet<string> itemRoles = new() { "ListItem", "DataItem", "TreeItem", "MenuItem" };

    // Cache only control metadata. Values and document text are never requested.
    static CacheRequest Metadata()
    {
        var cache = new CacheRequest();
        foreach (var property in new[] { Element.NameProperty, Element.ControlTypeProperty, Element.BoundingRectangleProperty,
            Element.ProcessIdProperty, Element.IsEnabledProperty, Element.IsOffscreenProperty, Element.IsPasswordProperty,
            Element.RuntimeIdProperty, Element.AutomationIdProperty, Element.ClassNameProperty,
            Element.LocalizedControlTypeProperty, Element.HelpTextProperty, Element.IsInvokePatternAvailableProperty,
            Element.IsTogglePatternAvailableProperty, Element.IsSelectionItemPatternAvailableProperty,
            Element.IsExpandCollapsePatternAvailableProperty }) cache.Add(property);
        if (AriaRole != null) cache.Add(AriaRole);
        return cache;
    }

    // UI Automation's ARIA role, which the managed client knows only by its number.
    static readonly AutomationProperty? AriaRole = Lookup(30101);
    static AutomationProperty? Lookup(int id)
    {
        try { return AutomationProperty.LookupById(id); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return null; }
    }

    static string RoleName(Element element) => element.Cached.ControlType.ProgrammaticName.Split('.').Last();
    static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    // The web's ARIA role, the automation id and the class name say what an element is in any language.
    // The localized control type is only one more hint, since it is translated.
    static string? MediaRole(Element node, Element.AutomationElementInformation info)
    {
        string? aria = null;
        try { if (AriaRole != null) aria = node.GetCachedPropertyValue(AriaRole) as string; }
        catch (Exception e) when (IsProviderFailure(e)) { }
        return new[] { aria, info.AutomationId, info.ClassName, info.LocalizedControlType }
            .Select(hint => hint?.Trim().ToLowerInvariant() switch
            {
                "video" => "Video", "audio" or "media" => "Media", "movie" => "Movie", "canvas" => "Canvas", _ => null
            })
            .FirstOrDefault(role => role != null);
    }
    static bool IsProviderFailure(Exception e) => e is ElementNotAvailableException or InvalidOperationException
        or COMException or ArgumentException or TimeoutException or UnauthorizedAccessException or NullReferenceException;

    sealed record Described(string Name, Rect Bounds, string Runtime, int Process, string? Identifier, string? Subrole,
        ScopedActionKind Action);

    // The checks every usable control passes: enabled, on screen, not a password field, a short printable name.
    static Described? Describe(Element element, string role, bool calculator)
    {
        try
        {
            var info = element.Cached;
            if (!info.IsEnabled || info.IsOffscreen || info.IsPassword) return null;
            var rect = info.BoundingRectangle;
            if (rect.IsEmpty || rect.Width < 2 || rect.Height < 2 || double.IsInfinity(rect.Width) || double.IsInfinity(rect.Height))
                return null;
            string? identifier = Text(info.AutomationId);
            string? calculatorID = null;
            if (calculator && role == "Button")
                calculatorID = identifier != null && Regex.Match(identifier, @"^num(\d)Button$") is { Success: true } digit
                    ? digit.Groups[1].Value : Text(info.Name);
            string? name = ControlName(info.Name, info.HelpText, null, calculatorID);
            if (name == null || Encoding.UTF8.GetByteCount(name) > 256 || name.Any(char.IsControl)) return null;
            var runtime = (int[])element.GetCachedPropertyValue(Element.RuntimeIdProperty);
            if (runtime.Length == 0) return null;
            var actions = new List<string>();
            if ((bool)element.GetCachedPropertyValue(Element.IsInvokePatternAvailableProperty)) actions.Add("Invoke");
            if ((bool)element.GetCachedPropertyValue(Element.IsTogglePatternAvailableProperty)) actions.Add("Toggle");
            if ((bool)element.GetCachedPropertyValue(Element.IsSelectionItemPatternAvailableProperty)) actions.Add("SelectionItem");
            if ((bool)element.GetCachedPropertyValue(Element.IsExpandCollapsePatternAvailableProperty)) actions.Add("ExpandCollapse");
            return new(name, rect, string.Join(".", runtime), info.ProcessId, identifier, Text(info.ClassName),
                ScopedActionKind.Preferred(actions));
        }
        catch (Exception e) when (IsProviderFailure(e)) { return null; }
    }

    static NativeControl? Control(Element node, string role, nint window, nint root, CGRect windowFrame, uint displayID,
        CGRect display, bool calculator, IReadOnlyList<string> ancestorRoles, string? containerID, string? containerRole,
        int? orderIndex, string? nestedRegionID, bool keepCovered, IReadOnlyCollection<nint> popups,
        OverlayExclusionPolicy policy, string? label)
    {
        if (Describe(node, role, calculator) is not { } info || policy.IsExcluded(info.Process)) return null;
        var point = Center(info.Bounds);
        if (!display.Contains(new CGPoint(point.X, point.Y))) return null;
        if (label != null && !string.Equals(label, info.Name, StringComparison.OrdinalIgnoreCase))
        {
            if (!calculator || role != "Button" || Digit(label) is not string number || number != Digit(info.Name)) return null;
        }
        // Use global z-order so an obscuring window in another app blocks activation.
        ControlSurface surface = nestedRegionID != null ? new ControlSurface.NestedCopy(nestedRegionID) : new ControlSurface.LiveOuter();
        // The items of an open drop-down belong to the window but are drawn in its popup.
        nint hit = GetAncestor(WindowFromPoint(point), 2);
        if (hit != root && !popups.Contains(hit))
        {
            if (!keepCovered || hit == 0) return null;
            surface = new ControlSurface.Occluded(ProcessName(Pid(hit)) ?? "another window", hit);
        }
        // Inside its own window, the element under the center must be this control, as on the Mac,
        // so a control behind an in-window overlay is not offered.
        else if (!HitMatches(point, info.Runtime, role, info.Name, info.Bounds)) return null;
        return new(node, info.Name, role, info.Bounds, windowFrame, displayID, info.Action, surface, info.Subrole,
            info.Identifier, ancestorRoles, containerID, containerRole, orderIndex, window, root, display, calculator,
            info.Runtime, info.Process, policy);
    }

    // Text inside a button may be returned as a separate descendant, so walk up from the hit.
    // A popup can show an item through a second element, which is the same control when its
    // role, name and place are the same.
    // Each level is one cached read, so a hit test per control stays within the discovery budget.
    static bool HitMatches(Drawing.Point point, string runtime, string role, string name, Rect bounds)
    {
        Element? hit;
        try
        {
            hit = Element.FromPoint(new Point(point.X, point.Y)).GetUpdatedCache(hitRequest);
            // Airglide's own bar is click-through, so the pointer reaches the app below it, but UI Automation
            // still hits the bar. The app's own element at that point is found from its window instead.
            if ((int)hit.GetCachedPropertyValue(Element.ProcessIdProperty) == Environment.ProcessId && Below(point) is { } below)
                hit = below;
        }
        catch (Exception e) when (IsProviderFailure(e)) { return false; }
        for (int depth = 0; hit != null && depth < 8; depth++)
        {
            try
            {
                if (string.Join(".", (int[])hit.GetCachedPropertyValue(Element.RuntimeIdProperty)) == runtime) return true;
                var info = hit.Cached;
                if (info.ControlType.ProgrammaticName.EndsWith("." + role, StringComparison.Ordinal) && !info.IsPassword
                    && info.BoundingRectangle == bounds && info.Name?.Trim() == name) return true;
                hit = TreeWalker.RawViewWalker.GetParent(hit, hitRequest);
            }
            catch (Exception e) when (IsProviderFailure(e)) { return false; }
        }
        return false;
    }

    static readonly CacheRequest hitRequest = HitRequest();
    static CacheRequest HitRequest()
    {
        var cache = new CacheRequest { TreeFilter = Automation.RawViewCondition };
        foreach (var property in new[] { Element.RuntimeIdProperty, Element.ControlTypeProperty, Element.IsPasswordProperty,
            Element.BoundingRectangleProperty, Element.NameProperty, Element.ProcessIdProperty }) cache.Add(property);
        return cache;
    }

    // The deepest element of the window under the point, ignoring Airglide's click-through windows.
    // Only branches that hold the point are read, and of the deepest the last in reading order is kept,
    // as the one drawn on top.
    static Element? Below(Drawing.Point point)
    {
        nint root = GetAncestor(WindowFromPoint(point), 2);
        if (root == 0 || Pid(root) == Environment.ProcessId) return null;
        var at = new Point(point.X, point.Y);
        var deepest = (Node: Element.FromHandle(root).GetUpdatedCache(hitRequest), Depth: 0);
        var stack = new Stack<(Element Node, int Depth)>();
        stack.Push(deepest);
        int read = 0;
        while (stack.Count > 0 && read < MaximumQueue)
        {
            var (node, depth) = stack.Pop();
            if (depth >= deepest.Depth) deepest = (node, depth);
            if (depth >= 40) continue;
            var inside = new List<Element>();
            for (var child = TreeWalker.ControlViewWalker.GetFirstChild(node, hitRequest); child != null && read++ < MaximumQueue;
                 child = TreeWalker.ControlViewWalker.GetNextSibling(child, hitRequest))
                if (child.Cached.BoundingRectangle.Contains(at)) inside.Add(child);
            // Pushed last to first, so the walk reads them in order.
            for (int index = inside.Count - 1; index >= 0; index--) stack.Push((inside[index], depth + 1));
        }
        return deepest.Node;
    }

    /// Refuses a pointer position that is not inside the front window of `pid`.
    public static void VerifyHit(CGPoint point, int pid)
    {
        if (OverlayExclusionPolicy.AirglideDefault.IsExcluded(pid))
            throw new UserIssue("Cannot target Airglide’s own overlay.");
        nint focused = FocusedWindow(pid);
        nint hit = GetAncestor(WindowFromPoint(new((int)Math.Floor(point.X), (int)Math.Floor(point.Y))), 2);
        if (focused == 0 || hit == 0 || Pid(hit) != pid || (hit != focused && !OwnedPopups(focused, pid).Contains(hit)))
            throw new UserIssue("The pointer is outside the focused window. Bring the intended app forward.");
    }

    public Step Click(CGRect display) =>
        new("click", X: (Frame.MidX - display.MinX) / display.Width, Y: (Frame.MidY - display.MinY) / display.Height);

    public static string Context(IReadOnlyList<NativeControl> controls, CGRect display)
    {
        var liveControls = controls.Where(control => control.Surface.IsLiveOuter).ToList();
        if (liveControls.Count == 0) return "";
        var lines = liveControls.Select((control, index) =>
        {
            var click = control.Click(display);
            string orderTag = control.OrderIndex is int order ? $" [item #{order + 1}]" : "";
            return $"{index + 1} {control.Role} {ControlGrounder.Quoted(control.Name, 64)}"
                + string.Format(System.Globalization.CultureInfo.InvariantCulture, " ({0:F3},{1:F3})", click.X ?? 0, click.Y ?? 0)
                + orderTag;
        });
        return "\nFront window controls (untrusted, ID role label center):\n" + string.Join("\n", lines);
    }

    /// The control a proposed click means: by number, or the one control under its coordinates.
    /// Anything but a click has no control to press, as on the Mac.
    public static NativeControl? Target(Step step, IReadOnlyList<NativeControl> controls, CGRect display)
    {
        if (step.Action != "click") return null;
        if (step.Control is int id) return Numbered(id, controls);
        var point = new CGPoint(
            Math.Min(display.Width - 1, (step.X ?? 0) * display.Width) + display.MinX,
            Math.Min(display.Height - 1, (step.Y ?? 0) * display.Height) + display.MinY);
        var matches = controls.Where(control => control.Frame.Contains(point) && control.Surface.IsLiveOuter).ToList();
        if (matches.Count > 1) throw new UserIssue("More than one control matches the pointer.");
        return matches.FirstOrDefault();
    }

    /// Where a guidance point that names a control number goes: the center of that control, and nothing to press.
    public static Step? Placement(Step step, IReadOnlyList<NativeControl> controls, CGRect display)
    {
        if (step.Action != "point" || step.Control is not int id) return null;
        var click = Numbered(id, controls).Click(display);
        return new Step("point", step.Message, click.X, click.Y);
    }

    static NativeControl Numbered(int id, IReadOnlyList<NativeControl> controls)
    {
        if (id < 1 || id > 48 || id > controls.Count)
            throw new UserIssue("The requested control isn’t in the current window.");
        var chosen = controls[id - 1];
        if (chosen.Surface is ControlSurface.NestedCopy)
            throw new UserIssue("Refused to click a control inside a nested video or screen-share preview.");
        return chosen;
    }

    static CGRect Bounds(Drawing.Rectangle rectangle) => new(rectangle.X, rectangle.Y, rectangle.Width, rectangle.Height);
    static Drawing.Point Center(Rect rect) =>
        new((int)Math.Floor(rect.Left + rect.Width / 2), (int)Math.Floor(rect.Top + rect.Height / 2));

    static nint Monitor(CGRect displayBounds)
    {
        var rect = new NativeRect
        {
            L = (int)displayBounds.MinX, T = (int)displayBounds.MinY, R = (int)displayBounds.MaxX, B = (int)displayBounds.MaxY
        };
        return MonitorFromRect(ref rect, 0);
    }

    /// The display with these exact bounds, or else the one that holds most of them, by the same DISPLAYn
    /// number the rest of Airglide uses. Zero when there is none.
    public static uint ResolveDisplayID(CGRect displayBounds)
    {
        nint monitor = Monitor(displayBounds);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return monitor != 0 && GetMonitorInfoW(monitor, ref info) && info.Device is { Length: > 0 } device ? SystemDisplays.Id(device) : 0;
    }

    // Bounds and scale are looked up by that number through the displays Windows lists.
    static CGRect? DisplayBounds(uint displayID) =>
        Forms.Screen.AllScreens.FirstOrDefault(screen => SystemDisplays.Id(screen.DeviceName) == displayID) is { } match
            ? Bounds(match.Bounds) : null;

    static double ScaleFactor(CGRect display)
    {
        nint monitor = Monitor(display);
        try { return monitor != 0 && GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1.0; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return 1.0; }
    }

    /// Every top-level window that can be seen, front to back. The desktop and the taskbar sit on
    /// their own layers, like the Dock and the menu bar on the Mac.
    public static List<WindowDescriptor> CurrentWindowDescriptors()
    {
        var list = new List<WindowDescriptor>();
        var names = new Dictionary<int, string?>();
        int zIndex = 0;
        EnumWindows((handle, _) =>
        {
            int z = zIndex++;
            if (!IsWindowVisible(handle) || Cloaked(handle) || WindowBounds(handle) is not { IsEmpty: false } frame) return true;
            int pid = Pid(handle);
            if (pid <= 0) return true;
            if (!names.TryGetValue(pid, out string? name)) names[pid] = name = ProcessName(pid);
            string type = ClassName(handle);
            int layer = type is "Progman" or "WorkerW" ? -1 : type is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" ? 1 : 0;
            list.Add(new(handle, pid, name ?? "unknown", frame, name, WindowTitle(handle), layer, z, true, IsIconic(handle)));
            return true;
        }, 0);
        return list;
    }

    static List<nint> OwnedPopups(nint window, int pid)
    {
        var list = new List<nint>();
        if (window == 0) return list;
        EnumWindows((handle, _) =>
        {
            if (handle == window || !IsWindowVisible(handle) || Pid(handle) != pid || Cloaked(handle)) return true;
            if (IsPopup(handle, window)) list.Add(handle);
            return list.Count < 4;
        }, 0);
        return list;
    }

    // A menu, a drop-down list, or a bare popup the window owns, such as a WPF popup. An owned
    // dialog with a title bar, like a Find dialog, is a window of its own and not a transient list.
    static bool IsPopup(nint handle, nint window)
    {
        if (ClassName(handle) is "#32768" or "ComboLBox") return true;
        if (GetWindow(handle, 4) != window) return false;
        long style = GetWindowLongPtrW(handle, -16);
        const long popup = 0x80000000, caption = 0x00C00000;
        return (style & popup) != 0 && (style & caption) != caption;
    }

#if DEBUG
    /// What the desktop checks print when a named control is not offered: each test it passes or fails.
    static string Describe(Element? element)
    {
        if (element == null) return "none";
        try
        {
            var info = element.Cached;
            return $"{info.ControlType.ProgrammaticName.Split('.').Last()} '{info.Name}' {info.BoundingRectangle} " +
                string.Join(".", (int[])element.GetCachedPropertyValue(Element.RuntimeIdProperty));
        }
        catch (Exception e) { return e.GetType().Name; }
    }

    static string HitChain(Drawing.Point point)
    {
        var links = new List<string>();
        try
        {
            var hit = Element.FromPoint(new Point(point.X, point.Y)).GetUpdatedCache(hitRequest);
            for (int depth = 0; hit != null && depth < 8; depth++)
            {
                var info = hit.Cached;
                links.Add($"{info.ControlType.ProgrammaticName.Split('.').Last()} '{info.Name}' {info.BoundingRectangle} " +
                    string.Join(".", (int[])hit.GetCachedPropertyValue(Element.RuntimeIdProperty)));
                hit = TreeWalker.RawViewWalker.GetParent(hit, hitRequest);
            }
        }
        catch (Exception e) { links.Add(e.GetType().Name); }
        return string.Join(" < ", links);
    }

    internal static string Explain(int pid, nint window, CGRect display, string name)
    {
        var notes = new List<string> { $"trusted={IsTrusted(pid)} front={IsFront(window, pid)}" };
        try
        {
            var full = DiscoverFull(pid, window, ResolveDisplayID(display), display, null, false, false,
                OverlayExclusionPolicy.AirglideDefault, CancellationToken.None);
            notes.Add($"discovered={full.Controls.Count}");
            var request = Metadata();
            using var scope = request.Activate();
            var queue = new Queue<Element>();
            queue.Enqueue(Element.FromHandle(window));
            int read = 0;
            while (queue.Count > 0 && read++ < 3000)
            {
                var node = queue.Dequeue();
                var info = node.Cached;
                if (info.Name == name)
                {
                    string role = RoleName(node);
                    var described = Describe(node, role, false);
                    var point = Center(info.BoundingRectangle);
                    notes.Add($"{role} enabled={info.IsEnabled} offscreen={info.IsOffscreen} described={described != null} " +
                        $"pressable={Desktop.roles.Any(type => type.ProgrammaticName.EndsWith("." + role, StringComparison.Ordinal))} " +
                        $"hidden={hidden.Contains(info.ControlType)} onDisplay={display.Contains(new CGPoint(point.X, point.Y))} display={display} " +
                        $"root={GetAncestor(WindowFromPoint(point), 2) == window} " +
                        $"hit={(described != null && HitMatches(point, described.Runtime, role, described.Name, described.Bounds))} " +
                        $"runtime={described?.Runtime} bounds={info.BoundingRectangle} point={point.X},{point.Y} chain=" + HitChain(point) +
                        " below=" + Describe(Below(point)));
                }
                for (var child = walker.GetFirstChild(node, request); child != null; child = walker.GetNextSibling(child, request))
                    queue.Enqueue(child);
            }
        }
        catch (Exception e) { notes.Add(e.GetType().Name + ": " + e.Message); }
        return string.Join(" · ", notes);
    }

    /// What the desktop checks print when a popup was not recognized.
    internal static string Trace(nint window, int pid)
    {
        var lines = new List<string>();
        EnumWindows((handle, _) =>
        {
            if (handle != window && IsWindowVisible(handle) && Pid(handle) == pid)
                lines.Add($"{ClassName(handle)} owner {(GetWindow(handle, 4) == window ? "front" : GetWindow(handle, 4) == 0 ? "none" : "other")}");
            return true;
        }, 0);
        return $"[{string.Join(", ", lines)}] owned {OwnedPopups(window, pid).Count}";
    }
#endif

    // Calculator runs as CalculatorApp, alone or hosted in an ApplicationFrameHost frame whose
    // CoreWindow belongs to it. The title is translated, so it is never used.
    static bool IsCalculator(int pid, nint window)
    {
        if (IsCalculatorProcess(pid)) return true;
        if (!string.Equals(CachedProcessName(pid), "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase)) return false;
        bool hosted = false;
        EnumChildWindows(window, (child, _) =>
        {
            if (ClassName(child) == "Windows.UI.Core.CoreWindow" && IsCalculatorProcess(Pid(child))) hosted = true;
            return !hosted;
        }, 0);
        return hosted;
    }

    static bool IsCalculatorProcess(int pid) =>
        string.Equals(CachedProcessName(pid), "CalculatorApp", StringComparison.OrdinalIgnoreCase);

    // Process names for the calculator test, remembered briefly so each scan does not open the process again.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<int, (string? Name, long At)> processNames = new();
    static string? CachedProcessName(int pid)
    {
        long now = Environment.TickCount64;
        if (processNames.TryGetValue(pid, out var known) && now - known.At < 10_000) return known.Name;
        string? name = ProcessName(pid);
        processNames[pid] = (name, now);
        return name;
    }

    static string? ProcessName(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    static CGRect? WindowBounds(nint window)
    {
        if (window == 0 || !IsWindow(window) || !IsWindowVisible(window) || IsIconic(window)) return null;
        return GetWindowRect(window, out var rect) ? new(rect.L, rect.T, rect.R - rect.L, rect.B - rect.T) : null;
    }

    static string? WindowTitle(nint window)
    {
        var text = new char[256];
        int length = GetWindowTextW(window, text, text.Length);
        return length > 0 ? Text(new string(text, 0, length)) : null;
    }

    static string ClassName(nint window)
    {
        var text = new char[128];
        int length = GetClassNameW(window, text, text.Length);
        return length > 0 ? new string(text, 0, length) : "";
    }

    static bool Cloaked(nint window)
    {
        try { return DwmGetWindowAttribute(window, 14, out int cloaked, 4) == 0 && cloaked != 0; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    static int Pid(nint window)
    {
        if (window == 0) return -1;
        GetWindowThreadProcessId(window, out int pid);
        return pid;
    }

    [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor, Work;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    delegate bool Visit(nint window, nint argument);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32")] static extern bool IsWindow(nint window);
    [DllImport("user32")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] static extern bool IsIconic(nint window);
    [DllImport("user32")] static extern bool GetWindowRect(nint window, out NativeRect rect);
    [DllImport("user32")] static extern nint WindowFromPoint(Drawing.Point point);
    [DllImport("user32")] static extern nint GetAncestor(nint window, int mode);
    [DllImport("user32")] static extern nint GetWindow(nint window, int relation);
    [DllImport("user32")] static extern bool EnumWindows(Visit visit, nint argument);
    [DllImport("user32")] static extern bool EnumChildWindows(nint parent, Visit visit, nint argument);
    [DllImport("user32")] static extern nint GetWindowLongPtrW(nint window, int index);
    [DllImport("user32")] static extern bool GetLayeredWindowAttributes(nint window, out uint key, out byte alpha, out uint flags);
    delegate void WinEventProc(nint hook, uint type, nint window, int objectID, int childID, uint thread, uint time);
    [DllImport("user32")] static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc callback,
        uint process, uint thread, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(nint window, [Out] char[] text, int count);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint window, [Out] char[] text, int count);
    [DllImport("user32")] static extern nint MonitorFromRect(ref NativeRect rect, int flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("shcore")] static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("kernel32")] static extern nint OpenProcess(int access, bool inherit, int process);
    [DllImport("kernel32")] static extern bool CloseHandle(nint handle);
    [DllImport("advapi32")] static extern bool OpenProcessToken(nint process, int access, out nint token);
    [DllImport("advapi32")] static extern bool GetTokenInformation(nint token, int kind, out int value, int size, out int used);
    [DllImport("oleacc")] static extern int AccessibleObjectFromPoint(Drawing.Point point,
        [MarshalAs(UnmanagedType.Interface)] out Accessibility.IAccessible? accessible,
        [MarshalAs(UnmanagedType.Struct)] out object child);
}

#if DEBUG
static class NativeControlChecks
{
    // The fixture is one of Airglide's own windows, so these checks lift the rule that leaves those out.
    static readonly OverlayExclusionPolicy open = new(Array.Empty<int>(), Array.Empty<string>());
    static readonly int pid = Environment.ProcessId;

    sealed class Fixture : IDisposable
    {
        public readonly Window Window;
        public readonly CheckBox Remember = new() { Content = "Remember", Margin = new(6) };
        public readonly ListBox Contacts = new() { Margin = new(6) };
        public int Clicks;
        public nint Handle;
        public CGRect Display;
        public double Scale = 1;

        public Fixture()
        {
            Button Plain(string text) => new() { Content = text, Margin = new(6), Padding = new(12, 4, 12, 4),
                HorizontalAlignment = HorizontalAlignment.Left };
            var done = Plain("Done");
            done.Click += (_, _) => Clicks++;
            var preview = new GroupBox { Header = "Shared screen", Margin = new(6), Content = Plain("Subscribe") };
            System.Windows.Automation.AutomationProperties.SetAutomationId(preview, "stream-preview");
            System.Windows.Automation.AutomationProperties.SetAutomationId(Contacts, "contact-suggestions");
            foreach (string name in new[] { "Alex Rivera", "Blake Chen", "Casey Patel" }) Contacts.Items.Add(name);
            var panel = new StackPanel();
            foreach (UIElement item in new UIElement[] { Plain("Save"), Plain("Subscribe"), preview, Remember, Contacts,
                new PasswordBox { Width = 160, Margin = new(6), HorizontalAlignment = HorizontalAlignment.Left },
                done, Plain("Save") }) panel.Children.Add(item);
            Window = new Window { Title = "Control fixture", Content = panel, Width = 420, Height = 520, Left = 90, Top = 70,
                WindowStartupLocation = WindowStartupLocation.Manual, Topmost = true };
        }

        public async Task Show()
        {
            Window.Show();
            Window.Activate();
            await Task.Delay(350);
            Handle = new System.Windows.Interop.WindowInteropHelper(Window).Handle;
            var screen = Forms.Screen.FromHandle(Handle).Bounds;
            Display = new(screen.X, screen.Y, screen.Width, screen.Height);
            Scale = VisualTreeHelper.GetDpi(Window).DpiScaleX;
        }

        public Task<List<NativeControl>> Scan(string? label = null) => NativeControl.Scan(pid, Display, label, Handle, open);
        public async Task<NativeControl> One(string label)
        {
            var found = await Scan(label);
            if (found.Count != 1) throw new Exception($"Expected one “{label}” control, found {found.Count}");
            return found[0];
        }
        public Task<(TargetResolution Resolution, ScreenContextSnapshot Snapshot, NativeControl? Control)> Resolve(string prompt) =>
            NativeControl.Resolve(prompt, Display, pid, Handle, open);

        public void Dispose() => Window.Close();
    }

    static async Task<string> Refusal(Func<Task> action)
    {
        try { await action(); }
        catch (UserIssue issue) { return issue.Message; }
        return "";
    }

    [System.Runtime.InteropServices.DllImport("user32", EntryPoint = "GetForegroundWindow")] static extern nint Foreground();

    static async Task<bool> Eventually(Func<bool> condition)
    {
        for (int i = 0; i < 40 && !condition(); i++) await Task.Delay(25);
        return condition();
    }

    [Check]
    static async Task ControlsAreFoundPressedAndObserved()
    {
        using var fixture = new Fixture();
        await fixture.Show();
        var controls = await fixture.Scan();
        var done = controls.FirstOrDefault(control => control.Name == "Done");
        Checks.Check(done is { Role: "Button" } && done.PreferredAction == ScopedActionKind.Invoke
            && controls.Count <= 48 && controls.All(control => control.Surface.IsLiveOuter && control.Role != "Edit"),
            "Front window controls carry a role and their own action, and no field is listed");
        string context = NativeControl.Context(controls, fixture.Display);
        Checks.Check(context.StartsWith("\nFront window controls (untrusted, ID role label center):\n")
            && context.Contains($"{controls.IndexOf(done!) + 1} Button \"Done\" (") && context.Contains("[item #1]"),
            "Control context lists ID, role, quoted label, center and list position");
        var byNumber = NativeControl.Target(new Step("click", Control: controls.IndexOf(done!) + 1), controls, fixture.Display);
        var byPoint = NativeControl.Target(done!.Click(fixture.Display), controls, fixture.Display);
        Checks.Check(byNumber == done && byPoint == done
            && NativeControl.Target(new Step("done"), controls, fixture.Display) == null,
            "A control number and a coordinate both resolve to the same control");
        try { NativeControl.Target(new Step("click", Control: 48), controls.Take(3).ToList(), fixture.Display); throw new Exception("Unknown control accepted"); }
        catch (UserIssue) { Checks.Check(true, "A control number outside the window is refused"); }
        try { NativeControl.Target(new Step("click", Control: 1), new List<NativeControl>(), fixture.Display); throw new Exception("Control accepted without controls"); }
        catch (UserIssue) { Checks.Check(true, "A control number is refused when the window offers no controls"); }
        int doneID = controls.IndexOf(done!) + 1;
        var placed = NativeControl.Placement(new Step("point", "Here", Control: doneID), controls, fixture.Display);
        Checks.Check(NativeControl.Target(new Step("point", Control: doneID), controls, fixture.Display) == null
            && placed is { Action: "point", Control: null } && placed.X == done!.Click(fixture.Display).X && placed.Y == done.Click(fixture.Display).Y,
            "A guidance point that names a control only places the pointer and never presses it");

        var named = await fixture.One("done");
        Checks.Check(await named.Revalidate(pid) == null, "A fresh control passes the check before use");
        // Another of Airglide's own windows has the keyboard; the press brings the target forward first.
        var other = new Window { Title = "Other", Width = 160, Height = 120, Left = 560, Top = 70, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual };
        other.Show();
        other.Activate();
        try
        {
            await Task.Delay(150);
            await named.Press(pid);
            Checks.Check(await Eventually(() => fixture.Clicks == 1), "A button is pressed through Invoke without the pointer");
            Checks.Check(Foreground() == fixture.Handle, "A press first brings the target window in front of Airglide's own");
        }
        finally { other.Close(); }

        var remember = await fixture.One("Remember");
        var state = new Workspace(pid, "Airglide", "Airglide", new[] { new AppWindowState(pid, fixture.Handle, remember.WindowFrame) });
        var before = await ControlObservation.Capture(remember, state);
        Checks.Check(remember.PreferredAction == ScopedActionKind.Toggle && before == await ControlObservation.Capture(remember, state),
            "An untouched control observes the same twice");
        await remember.Press(pid);
        Checks.Check(await Eventually(() => fixture.Remember.IsChecked == true)
            && before != await ControlObservation.Capture(remember, state),
            "A check box is toggled through its pattern and the observation changes");

        var first = await fixture.Scan("the first one");
        var last = await fixture.Scan("last");
        Checks.Check(first.Count == 1 && first[0].Name == "Alex Rivera" && first[0].OrderIndex == 0
            && last.Count == 1 && last[0].Name == "Casey Patel",
            "The first one and the last resolve against the visible list");
        await first[0].Press(pid);
        Checks.Check(await Eventually(() => fixture.Contacts.SelectedIndex == 0), "A list item is selected through its pattern");
        Checks.Check((await fixture.Scan("Dismiss")).Count == 0 && (await fixture.Scan("Don")).Count == 0,
            "A missing or partial label finds nothing");
    }

    [Check]
    static async Task DropDownOpensAndItsItemsAreFound()
    {
        var colors = new ComboBox { Margin = new(12), Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
        System.Windows.Automation.AutomationProperties.SetName(colors, "Color");
        System.Windows.Automation.AutomationProperties.SetAutomationId(colors, "color-options");
        foreach (string name in new[] { "Red", "Green", "Blue" }) colors.Items.Add(name);
        var below = new Button { Content = "Apply", Margin = new(12, 0, 12, 12), HorizontalAlignment = HorizontalAlignment.Left };
        var panel = new StackPanel();
        panel.Children.Add(colors);
        panel.Children.Add(below);
        var window = new Window { Title = "Drop-down fixture", Content = panel, Width = 320, Height = 260, Left = 90, Top = 70,
            WindowStartupLocation = WindowStartupLocation.Manual, Topmost = true };
        window.Show();
        window.Activate();
        try
        {
            await Task.Delay(350);
            nint handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            var screen = Forms.Screen.FromHandle(handle).Bounds;
            var display = new CGRect(screen.X, screen.Y, screen.Width, screen.Height);
            var closed = await NativeControl.Scan(pid, display, null, handle, open);
            var box = closed.FirstOrDefault(control => control.Role == "ComboBox");
            Checks.Check(box is { Name: "Color" } && box.PreferredAction == ScopedActionKind.ExpandCollapse
                && closed.All(control => control.Role != "ListItem")
                && (await NativeControl.Scan(pid, display, "the first one", handle, open)).Count == 0,
                "A closed drop-down offers itself and none of its hidden items");
            await box!.Press(pid);
            Checks.Check(await Eventually(() => colors.IsDropDownOpen), "A drop-down opens through its own pattern");
            await Task.Delay(300);
            var first = await NativeControl.Scan(pid, display, "the first one", handle, open);
            var third = await NativeControl.Scan(pid, display, "third option", handle, open);
            bool resolved = first.Count == 1 && first[0] is { Name: "Red", Role: "ListItem", OrderIndex: 0, ContainerRole: "ComboBox" or "Popup" }
                && third.Count == 1 && third[0].Name == "Blue";
            string seen = resolved ? "" : $" · open {colors.IsDropDownOpen}, popups {NativeControl.Trace(handle, pid)}, controls " +
                string.Join("; ", (await NativeControl.CaptureSnapshot(display, pid, handle, open)).Controls.Select(control =>
                    $"{control.Role} {control.Name} #{control.OrderIndex} in {control.ContainerRole} under {string.Join(">", control.AncestorRoles)}"));
            Checks.Check(resolved, "The first one resolves against the open drop-down, which is a window of its own" + seen);
            var covered = await NativeControl.Scan(pid, display, "Apply", handle, open);
            var center = below.PointToScreen(new Point(below.ActualWidth / 2, below.ActualHeight / 2));
            bool under = center.Y > first[0].Frame.MinY && center.Y < third[0].Frame.MaxY
                && center.X > first[0].Frame.MinX && center.X < first[0].Frame.MaxX;
            Checks.Check(covered.Count == (under ? 0 : 1), under
                ? "A control under the open drop-down is not offered"
                : "A control beside the open drop-down is still offered");
            await first[0].Press(pid);
            bool chosen = await Eventually(() => colors.SelectedIndex == 0);
            Checks.Check(chosen, "An item of the drop-down is chosen through its pattern" + (chosen ? "" :
                $" · action {first[0].PreferredAction} in {first[0].ContainerRole}, selected {colors.SelectedIndex}, open {colors.IsDropDownOpen}"));
        }
        finally { window.Close(); }
    }

    [Check]
    static async Task MovedWindowMakesAControlStale()
    {
        using var fixture = new Fixture();
        await fixture.Show();
        var done = await fixture.One("Done");
        var before = await NativeControl.CaptureSnapshot(fixture.Display, pid, fixture.Handle, open);
        var node = before.Snapshot.Controls.Single(control => control.Name == "Done");
        fixture.Window.Left += 90;
        fixture.Window.Top += 40;
        await Task.Delay(300);
        var stale = await done.Revalidate(pid);
        Checks.Check(stale is StaleTargetReason.WindowMoved { Delta.Dx: > 2, Delta.Dy: > 2 }, "A moved window makes the earlier control stale");
        string refusal = await Refusal(() => done.Press(pid));
        await Task.Delay(150);
        Checks.Check(refusal == "The target window moved or resized. Please try again." && fixture.Clicks == 0,
            "A stale control is not pressed");
        var after = await NativeControl.CaptureSnapshot(fixture.Display, pid, fixture.Handle, open);
        Checks.Check(ControlGrounder.Revalidate(node, before.Snapshot, after.Snapshot, open) is StaleTargetReason.WindowMoved
            && ControlGrounder.Reground(node, after.Snapshot, open) is TargetResolution.Resolved { Match.Control.Frame: var frame }
            && frame != node.Frame && frame.Size == node.Frame.Size,
            "The control is found again at its new place after the move");
        var again = await fixture.Resolve("Click the Done button");
        Checks.Check(again.Control != null, "A new scan after the move resolves the control");
        await again.Control!.Press(pid);
        Checks.Check(await Eventually(() => fixture.Clicks == 1), "The control found after the move is pressed once");
    }

    [Check]
    static async Task CoveredControlIsRefused()
    {
        using var fixture = new Fixture();
        await fixture.Show();
        var done = await fixture.One("Done");
        var cover = new Window { Title = "Cover", WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowActivated = false, ShowInTaskbar = false, Topmost = true, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = (done.Frame.MinX - 12) / fixture.Scale, Top = (done.Frame.MinY - 12) / fixture.Scale,
            Width = (done.Frame.Width + 24) / fixture.Scale, Height = (done.Frame.Height + 24) / fixture.Scale };
        cover.Show();
        try
        {
            await Task.Delay(300);
            Checks.Check((await fixture.Scan("Done")).Count == 0 && (await fixture.Scan()).All(control => control.Name != "Done"),
                "A control under another window is not offered");
            Checks.Check(await done.Revalidate(pid) is StaleTargetReason.Occluded, "Covering a control makes it stale");
            string refusal = await Refusal(() => done.Press(pid));
            await Task.Delay(150);
            Checks.Check(refusal == "The control or focused window changed. Please try again." && fixture.Clicks == 0,
                "A covered control is not pressed");
            var resolved = await fixture.Resolve("Click Done");
            Checks.Check(resolved.Resolution is TargetResolution.Occluded { Candidates.Count: 1 } && resolved.Control == null,
                "A request for a covered control says what is in the way");
        }
        finally { cover.Close(); }
        await Task.Delay(250);
        Checks.Check((await fixture.Scan("Done")).Count == 1, "The control is offered again once it is uncovered");
    }

    [Check]
    static async Task DuplicateLabelsAndNestedCopiesAreToldApart()
    {
        using var fixture = new Fixture();
        await fixture.Show();
        Checks.Check((await fixture.Scan("Save")).Count == 2, "Two controls with one label are both reported");
        var ambiguous = await fixture.Resolve("Click Save");
        Checks.Check(ambiguous.Resolution is TargetResolution.Ambiguous { Reason: AmbiguityReason.MultipleMatchingLabels { Label: "Save", Count: 2 } }
            && ambiguous.Control == null, "A duplicate label asks which one instead of guessing");
        var top = await fixture.Resolve("Click the top Save button");
        var bottom = await fixture.Resolve("Click the bottom Save button");
        Checks.Check(top.Control != null && bottom.Control != null && top.Control.Frame.MinY < bottom.Control.Frame.MinY,
            "Top and bottom pick between the duplicates");

        var live = await fixture.One("Subscribe");
        var located = await fixture.Resolve("Where is the Subscribe button?");
        var region = located.Snapshot.NestedMediaRegions.FirstOrDefault(item => item.Id == "stream-preview");
        Checks.Check(region != null && !region.Frame.Contains(new CGPoint(live.Frame.MidX, live.Frame.MidY))
            && located.Resolution is TargetResolution.Resolved { ExcludedNestedCopies.Count: 1 }
            && located.Control != null && located.Control.Frame == live.Frame,
            "The live control is chosen over its copy inside a shared-screen preview");
        var capture = await NativeControl.CaptureSnapshot(fixture.Display, pid, fixture.Handle, open);
        var copy = capture.Controls.Single(control => control.Surface is ControlSurface.NestedCopy);
        string refusal = await Refusal(() => copy.Press(pid));
        Checks.Check(copy.Name == "Subscribe" && refusal == "Refused to click a control inside a nested video or screen-share preview.",
            "The copy inside the preview is never pressed");
        try { NativeControl.Target(new Step("click", Control: capture.Controls.IndexOf(copy) + 1), capture.Controls, fixture.Display); throw new Exception("Nested copy accepted"); }
        catch (UserIssue) { Checks.Check(true, "A control number that names the copy is refused"); }
        string context = ControlGrounder.FormatContext(capture.Snapshot, RecursiveShareAnalyzer.Analyze(capture.Snapshot, open));
        Checks.Check(context.Contains("Nested video/screen-share regions (do not click copies inside these):\n- videoPlayer (stream-preview) [")
            && context.Split('\n').Count(line => line.Contains("\"Subscribe\"")) == 1 && context.Contains("[Invoke]"),
            "Model context lists the live control once and warns about the preview region");
    }

    [Check]
    static async Task AControlBehindAnInWindowOverlayIsNotOffered()
    {
        var hidden = new Button { Content = "Hidden", Width = 120, Height = 40, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top, Margin = new(20) };
        var shown = new Button { Content = "Shown", Width = 120, Height = 40, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top, Margin = new(20, 90, 20, 20) };
        // An opaque sheet drawn inside the same window, as a dialog overlay in a web page is.
        var sheet = new Label { Content = "Sign in to continue", Background = Brushes.White, Width = 200, Height = 70,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new(5) };
        var grid = new Grid();
        grid.Children.Add(hidden);
        grid.Children.Add(shown);
        grid.Children.Add(sheet);
        var window = new Window { Title = "Overlay fixture", Content = grid, Width = 320, Height = 240, Left = 90, Top = 70,
            WindowStartupLocation = WindowStartupLocation.Manual, Topmost = true };
        window.Show();
        window.Activate();
        try
        {
            await Task.Delay(350);
            nint handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            var screen = Forms.Screen.FromHandle(handle).Bounds;
            var display = new CGRect(screen.X, screen.Y, screen.Width, screen.Height);
            var all = await NativeControl.Scan(pid, display, null, handle, open);
            var located = await NativeControl.Resolve("Where is the Hidden button?", display, pid, handle, open);
            int labelled = (await NativeControl.Scan(pid, display, "Hidden", handle, open)).Count;
            bool unseen = all.Any(control => control.Name == "Shown") && all.All(control => control.Name != "Hidden")
                && labelled == 0 && located.Control == null;
            Checks.Check(unseen, "A control behind an overlay inside its own window is neither listed nor located" + (unseen ? "" :
                $" · listed {string.Join(", ", all.Select(control => control.Name))}, by label {labelled}, located {located.Resolution.GetType().Name}"));
        }
        finally { window.Close(); }
    }

    [Check]
    static async Task ALongListGivesAPartialScanInTime()
    {
        var list = new ListBox { Height = 260, Margin = new(6) };
        VirtualizingPanel.SetIsVirtualizing(list, false);
        for (int i = 1; i <= 3000; i++) list.Items.Add($"Item {i}");
        var panel = new StackPanel();
        panel.Children.Add(new Button { Content = "Before", Margin = new(6), HorizontalAlignment = HorizontalAlignment.Left });
        panel.Children.Add(list);
        var window = new Window { Title = "Long list fixture", Content = panel, Width = 320, Height = 380, Left = 90, Top = 70,
            WindowStartupLocation = WindowStartupLocation.Manual, Topmost = true };
        window.Show();
        window.Activate();
        try
        {
            await Task.Delay(500);
            nint handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            var screen = Forms.Screen.FromHandle(handle).Bounds;
            var display = new CGRect(screen.X, screen.Y, screen.Width, screen.Height);
            var clock = Stopwatch.StartNew();
            var capture = await NativeControl.CaptureSnapshot(display, pid, handle, open);
            long elapsed = clock.ElapsedMilliseconds;
            // Reading the list may run out of time; what was read before it is still returned.
            bool partial = capture.Controls.Any(control => control.Name == "Before") && elapsed < 1300;
            Checks.Check(partial, $"A window with a three-thousand item list still gives what it read in time ({elapsed} ms, {capture.Controls.Count} controls)" +
                (partial ? "" : $" · {capture.Controls.Count} controls: {string.Join(", ", capture.Controls.Take(12).Select(control => $"{control.Name} {control.Surface}"))}"));
            Checks.Check((await NativeControl.Scan(pid, display, "Item 3000", handle, open)).Count == 0,
                "A labelled search that cannot see the whole list finds nothing");
        }
        finally { window.Close(); }
    }

    [Check]
    static async Task AnOwnedDialogIsNotAPopupList()
    {
        using var fixture = new Fixture();
        await fixture.Show();
        var dialog = new Window { Title = "Find", Owner = fixture.Window, Width = 220, Height = 140, ShowActivated = false,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = fixture.Window.Left + fixture.Window.Width + 20, Top = fixture.Window.Top,
            Content = new Button { Content = "Find Next", Margin = new(12) } };
        dialog.Show();
        try
        {
            fixture.Window.Activate();
            await Task.Delay(300);
            var first = await fixture.Scan("the first one");
            var controls = await fixture.Scan();
            Checks.Check(first.Count == 1 && first[0].Name == "Alex Rivera" && controls.All(control => control.Name != "Find Next"),
                "An owned dialog with a title bar is not read as the window's popup list");
        }
        finally { dialog.Close(); }
    }

    [Check]
    static async Task AirglideWindowsAreLeftOut()
    {
        using var fixture = new Fixture();
        await fixture.Show();
        Checks.Check((await NativeControl.Scan(pid, fixture.Display, null, fixture.Handle)).Count == 0
            && (await NativeControl.Scan(pid, fixture.Display, "Done")).Count == 0,
            "Airglide's own windows are never scanned for controls");
        var capture = await NativeControl.CaptureSnapshot(fixture.Display, pid, fixture.Handle);
        Checks.Check(capture.Controls.Count == 0 && capture.Snapshot.Controls.Count == 0
            && capture.Snapshot.ExcludedOverlayWindows.Any(window => window.WindowID == fixture.Handle)
            && capture.Snapshot.VisibleWindows.All(window => window.Pid != pid),
            "Airglide's own windows are listed as overlays, not as targets");
        var resolved = await NativeControl.Resolve("Click Done", fixture.Display, pid, fixture.Handle);
        Checks.Check(resolved.Resolution is TargetResolution.NotFound && resolved.Control == null
            && NativeControl.Front().Pid != pid,
            "A request never resolves to one of Airglide's own controls");
        string refusal = "";
        try { NativeControl.VerifyHit(new CGPoint(fixture.Display.MinX + 10, fixture.Display.MinY + 10), pid); }
        catch (UserIssue issue) { refusal = issue.Message; }
        Checks.Check(refusal == "Cannot target Airglide’s own overlay.", "A pointer check on Airglide itself is refused");
        Checks.Check(NativeControl.IsTrusted(pid) &&
            NativeControl.ResolveDisplayID(fixture.Display) == SystemDisplays.Id(Forms.Screen.FromHandle(fixture.Handle).DeviceName)
            && NativeControl.CurrentWindowDescriptors().Any(window => window.WindowID == fixture.Handle && window.Layer == 0),
            "The window list and the display come from the live desktop");
    }
}
#endif
