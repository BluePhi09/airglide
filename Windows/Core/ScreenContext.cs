using System.Globalization;

namespace Airglide;

// Roles and actions use UI Automation words: Button, ListItem, DataItem, Document, and the
// pattern names Invoke, Toggle, SelectionItem and ExpandCollapse. Process names stand in
// for bundle identifiers, and a window handle for a window number.

sealed record DisplayGeometry(uint Id, CGRect Bounds, double ScaleFactor = 1.0)
{
    public CGPoint Normalize(CGPoint point)
    {
        if (!(Bounds.Width > 0 && Bounds.Height > 0)) return CGPoint.Zero;
        return new(
            Math.Max(0, Math.Min(1, (point.X - Bounds.MinX) / Bounds.Width)),
            Math.Max(0, Math.Min(1, (point.Y - Bounds.MinY) / Bounds.Height)));
    }

    public CGRect Normalize(CGRect rect)
    {
        if (!(Bounds.Width > 0 && Bounds.Height > 0)) return CGRect.Zero;
        var clipped = rect.Intersection(Bounds);
        if (clipped.IsNull || clipped.IsEmpty) return CGRect.Zero;
        return new(
            (clipped.MinX - Bounds.MinX) / Bounds.Width,
            (clipped.MinY - Bounds.MinY) / Bounds.Height,
            clipped.Width / Bounds.Width,
            clipped.Height / Bounds.Height);
    }
}

sealed record WindowDescriptor(
    nint WindowID,
    int Pid,
    string OwnerName,
    CGRect Bounds,
    string? BundleID = null,
    string? Title = null,
    int Layer = 0,
    int ZIndex = 0,
    bool IsOnScreen = true,
    bool IsMinimized = false);

sealed class OverlayExclusionPolicy : IEquatable<OverlayExclusionPolicy>
{
    public IReadOnlySet<int> ExcludedPIDs { get; }
    public IReadOnlySet<string> ExcludedBundleIDs { get; }
    public bool ExcludeFloatingLayers { get; }

    public OverlayExclusionPolicy(
        IEnumerable<int>? excludedPIDs = null,
        IEnumerable<string>? excludedBundleIDs = null,
        bool excludeFloatingLayers = true)
    {
        ExcludedPIDs = new HashSet<int>(excludedPIDs ?? new[] { Environment.ProcessId });
        ExcludedBundleIDs = new HashSet<string>(excludedBundleIDs ?? OwnBundle(), StringComparer.OrdinalIgnoreCase);
        ExcludeFloatingLayers = excludeFloatingLayers;
    }

    static string[] OwnBundle()
    {
        using var own = Process.GetCurrentProcess();
        return new[] { own.ProcessName };
    }

    public static OverlayExclusionPolicy AirglideDefault => new();

    public bool IsExcluded(int pid, string? bundleID = null, int layer = 0)
    {
        if (ExcludedPIDs.Contains(pid)) return true;
        if (bundleID != null && ExcludedBundleIDs.Contains(bundleID)) return true;
        if (ExcludeFloatingLayers && layer != 0) return true;
        return false;
    }

    public bool IsExcluded(WindowDescriptor window) => IsExcluded(window.Pid, window.BundleID, window.Layer);

    public bool Equals(OverlayExclusionPolicy? other) =>
        other != null && ExcludeFloatingLayers == other.ExcludeFloatingLayers &&
        ExcludedPIDs.SetEquals(other.ExcludedPIDs) && ExcludedBundleIDs.SetEquals(other.ExcludedBundleIDs);
    public override bool Equals(object? other) => Equals(other as OverlayExclusionPolicy);
    public override int GetHashCode() => HashCode.Combine(ExcludedPIDs.Count, ExcludedBundleIDs.Count, ExcludeFloatingLayers);
}

sealed record NestedMediaRegion(
    string Id,
    NestedMediaRegion.Kind RegionKind,
    CGRect Frame,
    nint? SourceWindowID = null,
    string Role = "Group",
    string? Label = null,
    IReadOnlyList<string>? Signals = null)
{
    public enum Kind { VideoPlayer, ScreenShareMirror, PictureInPicture, EmbeddedFrame }

    public IReadOnlyList<string> Signals { get; init; } = Signals ?? Array.Empty<string>();

    /// The kind as the text a model reads: videoPlayer, screenShareMirror, pictureInPicture, embeddedFrame.
    public string KindName
    {
        get
        {
            string name = RegionKind.ToString();
            return char.ToLowerInvariant(name[0]) + name[1..];
        }
    }
}

abstract record ControlSurface
{
    public sealed record LiveOuter : ControlSurface;
    public sealed record NestedCopy(string RegionID) : ControlSurface;
    public sealed record Occluded(string ByOwner, nint WindowID) : ControlSurface;
    public sealed record AppOverlay : ControlSurface;

    public bool IsLiveOuter => this is LiveOuter;
}

/// The way a control can be used without moving the pointer. On the Mac these are the
/// accessibility actions press, confirm, pick and show menu, in the same order of preference.
sealed record ScopedActionKind
{
    public static readonly ScopedActionKind Invoke = new("Invoke");
    public static readonly ScopedActionKind Toggle = new("Toggle");
    public static readonly ScopedActionKind SelectionItem = new("SelectionItem");
    public static readonly ScopedActionKind ExpandCollapse = new("ExpandCollapse");
    public static readonly ScopedActionKind LegacyIAccessible = new("LegacyIAccessible");
    public static readonly ScopedActionKind CoordinateClick = new("coordinateClick");

    public static readonly IReadOnlyList<ScopedActionKind> Priority =
        new[] { Invoke, Toggle, SelectionItem, ExpandCollapse, LegacyIAccessible };

    public string RawValue { get; }
    ScopedActionKind(string rawValue) => RawValue = rawValue;

    public bool IsNativeScoped => this != CoordinateClick;

    public static ScopedActionKind Preferred(IEnumerable<string> actions) =>
        Priority.FirstOrDefault(candidate => actions.Contains(candidate.RawValue)) ?? CoordinateClick;

    public override string ToString() => RawValue;
}

sealed record ControlNode(
    int Id,
    int Pid,
    CGRect WindowFrame,
    CGRect DisplayBounds,
    string Name,
    string Role,
    CGRect Frame,
    string? BundleID = null,
    nint? WindowID = null,
    string? WindowTitle = null,
    uint DisplayID = 0,
    string? Subrole = null,
    string? Identifier = null,
    IReadOnlyList<string>? Actions = null,
    IReadOnlyList<string>? AncestorRoles = null,
    string? ContainerID = null,
    string? ContainerRole = null,
    int? OrderIndex = null,
    bool IsEnabled = true,
    bool IsVisible = true,
    bool IsCalculatorDigit = false)
{
    // A menu item counts through its open Menu. The items of a menu bar are always on screen
    // and are not a list anyone means by "the first one".
    static readonly HashSet<string> itemRoles = new() { "DataItem", "ListItem", "TreeItem" };
    // Popup is the root of a menu, drop-down or flyout window that belongs to the front window.
    static readonly HashSet<string> orderedContainers = new() { "List", "Menu", "Popup", "DataGrid", "Table", "Tree", "ComboBox" };
    static readonly HashSet<string> transientContainers = new() { "Popup", "Menu", "List", "ComboBox" };

    public IReadOnlyList<string> Actions { get; init; } = Actions ?? new[] { "Invoke" };
    public IReadOnlyList<string> AncestorRoles { get; init; } = AncestorRoles ?? Array.Empty<string>();

    public CGPoint Center => new(Frame.MidX, Frame.MidY);

    public CGRect WindowRelativeFrame =>
        new(Frame.MinX - WindowFrame.MinX, Frame.MinY - WindowFrame.MinY, Frame.Width, Frame.Height);

    public ScopedActionKind PreferredAction => ScopedActionKind.Preferred(Actions);

    public bool IsOrderedItem
    {
        get
        {
            if (itemRoles.Contains(Role)) return true;
            if (ContainerRole != null && orderedContainers.Contains(ContainerRole)) return true;
            return OrderIndex != null;
        }
    }

    public bool IsInTransientSuggestionContainer
    {
        get
        {
            if (ContainerRole != null && transientContainers.Contains(ContainerRole)) return true;
            if (ContainerID != null)
            {
                string lowered = ContainerID.ToLowerInvariant();
                if (lowered.Contains("suggest") || lowered.Contains("autocomplete")
                    || lowered.Contains("completion") || lowered.Contains("popover")
                    || lowered.Contains("popup") || lowered.Contains("flyout")
                    || lowered.Contains("dropdown")) return true;
            }
            return false;
        }
    }

    public Step ClickAction(CGRect display, bool useControlID = false)
    {
        if (useControlID && Id is >= 1 and <= 48) return new Step("click", Control: Id);
        var norm = new DisplayGeometry(DisplayID, display).Normalize(Center);
        return new Step("click", X: norm.X, Y: norm.Y);
    }

    public Step GuidanceAction(CGRect display, bool highlight = false, string? message = null)
    {
        var geom = new DisplayGeometry(DisplayID, display);
        if (highlight)
        {
            var area = geom.Normalize(Frame);
            if (area.Width > 0 && area.Height > 0 && area.MaxX <= 1 && area.MaxY <= 1)
                return new Step("highlight", message ?? Name, area.MinX, area.MinY, area.Width, area.Height);
        }
        var norm = geom.Normalize(Center);
        return new Step("point", message ?? Name, norm.X, norm.Y);
    }
}

sealed record ScreenContextSnapshot(
    DisplayGeometry Display,
    int FrontPID,
    string FrontAppName,
    string? FrontBundleID = null,
    WindowDescriptor? TargetWindow = null,
    IReadOnlyList<WindowDescriptor>? VisibleWindows = null,
    IReadOnlyList<WindowDescriptor>? ExcludedOverlayWindows = null,
    IReadOnlyList<ControlNode>? Controls = null,
    IReadOnlyList<NestedMediaRegion>? NestedMediaRegions = null,
    CGRect? OuterPageFrame = null,
    string? ChannelOrDocumentTitle = null)
{
    public IReadOnlyList<WindowDescriptor> VisibleWindows { get; init; } = VisibleWindows ?? Array.Empty<WindowDescriptor>();
    public IReadOnlyList<WindowDescriptor> ExcludedOverlayWindows { get; init; } =
        ExcludedOverlayWindows ?? Array.Empty<WindowDescriptor>();
    public IReadOnlyList<ControlNode> Controls { get; init; } = Controls ?? Array.Empty<ControlNode>();
    public IReadOnlyList<NestedMediaRegion> NestedMediaRegions { get; init; } =
        NestedMediaRegions ?? Array.Empty<NestedMediaRegion>();
    public DateTimeOffset CapturedAt { get; init; } = DateTimeOffset.Now;
}

static class SnapshotSelector
{
    public static (WindowDescriptor? Target, List<WindowDescriptor> Visible, List<WindowDescriptor> Excluded) SelectTargetWindow(
        IEnumerable<WindowDescriptor> windows,
        int? preferredPID,
        DisplayGeometry display,
        OverlayExclusionPolicy? policy = null)
    {
        policy ??= OverlayExclusionPolicy.AirglideDefault;
        var visible = new List<WindowDescriptor>();
        var excluded = new List<WindowDescriptor>();
        foreach (var window in windows.OrderBy(window => window.ZIndex))
        {
            if (policy.IsExcluded(window))
            {
                excluded.Add(window);
                continue;
            }
            if (!window.IsOnScreen || window.IsMinimized || window.Bounds.IsEmpty ||
                !window.Bounds.Intersects(display.Bounds)) continue;
            visible.Add(window);
        }
        var target = preferredPID is int pid && pid > 0
            ? visible.FirstOrDefault(window => window.Pid == pid)
            : visible.FirstOrDefault();
        return (target, visible, excluded);
    }

    public static DisplayGeometry? SelectDisplay(CGRect windowBounds, IEnumerable<DisplayGeometry> displays)
    {
        if (windowBounds.IsEmpty) return null;
        DisplayGeometry? best = null;
        double bestArea = 0;
        foreach (var display in displays)
        {
            var intersection = windowBounds.Intersection(display.Bounds);
            if (intersection.IsNull || intersection.IsEmpty) continue;
            double area = intersection.Width * intersection.Height;
            if (best == null || area > bestArea)
            {
                best = display;
                bestArea = area;
            }
        }
        return best;
    }

    public static List<(string ContainerKey, List<ControlNode> Items)> OrderedLists(IEnumerable<ControlNode> controls)
    {
        var orderedItems = controls.Where(item => item.IsOrderedItem && item.IsEnabled && item.IsVisible).ToList();
        var result = new List<(string ContainerKey, List<ControlNode> Items)>();
        if (orderedItems.Count == 0) return result;
        var grouped = new Dictionary<string, List<ControlNode>>();
        var keys = new List<string>();
        foreach (var item in orderedItems)
        {
            string key = item.ContainerID ?? item.ContainerRole ?? $"window-{item.WindowID ?? 0}";
            if (!grouped.TryGetValue(key, out var list))
            {
                grouped[key] = list = new List<ControlNode>();
                keys.Add(key);
            }
            list.Add(item);
        }
        var byPosition = Comparer<ControlNode>.Create((lhs, rhs) =>
        {
            if (lhs.OrderIndex is int l && rhs.OrderIndex is int r && l != r) return l.CompareTo(r);
            if (Math.Abs(lhs.Frame.MinY - rhs.Frame.MinY) > 4) return lhs.Frame.MinY.CompareTo(rhs.Frame.MinY);
            return lhs.Frame.MinX.CompareTo(rhs.Frame.MinX);
        });
        foreach (string key in keys)
            result.Add((key, grouped[key].OrderBy(item => item, byPosition).ToList()));
        return result
            .OrderBy(list => list.Items[0].IsInTransientSuggestionContainer ? 0 : 1)
            .ThenBy(list => list.Items[0].Frame.MinY)
            .ToList();
    }
}

sealed record RecursiveShareAnalysis(
    CGRect? OuterPageFrame,
    IReadOnlyList<NestedMediaRegion> NestedRegions,
    IReadOnlyList<WindowDescriptor> OccludingWindows,
    IReadOnlyDictionary<int, ControlSurface> Surfaces)
{
    public ControlSurface Surface(int controlID) =>
        Surfaces.TryGetValue(controlID, out var surface) ? surface : new ControlSurface.LiveOuter();
}

static class RecursiveShareAnalyzer
{
    static readonly string[] mediaTokens =
    {
        "video", "player", "stream", "screenshare", "screen share",
        "screen-share", "preview", "mirror", "pip", "picture-in-picture",
        "ytd-player", "html5-video-player", "movie_player", "watch-party"
    };

    static readonly HashSet<string> mediaRoles = new() { "Video", "Media", "Movie", "Canvas" };

    public static List<string> IsMediaSignal(string role, string? identifier, string? label)
    {
        var signals = new List<string>();
        if (mediaRoles.Contains(role)) signals.Add($"role:{role}");
        foreach (var (source, value) in new[] { ("id", identifier), ("label", label) })
        {
            string? raw = value?.ToLowerInvariant();
            if (string.IsNullOrEmpty(raw)) continue;
            foreach (string token in mediaTokens)
                if (raw.Contains(token)) signals.Add($"{source}:{token}");
        }
        return signals;
    }

    public static RecursiveShareAnalysis Analyze(ScreenContextSnapshot snapshot, OverlayExclusionPolicy? policy = null)
    {
        policy ??= OverlayExclusionPolicy.AirglideDefault;
        CGRect? outerFrame = snapshot.OuterPageFrame ?? snapshot.TargetWindow?.Bounds;
        int targetZ = snapshot.TargetWindow?.ZIndex ?? int.MaxValue;
        var occludingWindows = snapshot.VisibleWindows.Where(window =>
        {
            if (policy.IsExcluded(window) || !window.IsOnScreen || window.IsMinimized) return false;
            if (snapshot.TargetWindow is { } target && window.WindowID == target.WindowID) return false;
            return window.ZIndex < targetZ;
        }).ToList();

        var regions = snapshot.NestedMediaRegions.ToList();
        var seenRegionFrames = regions.Select(region => region.Frame).ToList();

        // Detect screen-share mirror windows or nested video indicators from control ancestry.
        foreach (var control in snapshot.Controls)
        {
            bool ancestorMedia = control.AncestorRoles.Any(mediaRoles.Contains);
            var idSignals = IsMediaSignal(control.Role, control.ContainerID, null);
            if (!ancestorMedia && idSignals.Count == 0) continue;
            if (regions.Any(region => region.Frame.Contains(control.Center))) continue;
            var inferred = new NestedMediaRegion(
                control.ContainerID ?? $"nested-media-{control.Id}",
                ancestorMedia ? NestedMediaRegion.Kind.VideoPlayer : NestedMediaRegion.Kind.ScreenShareMirror,
                control.Frame.InsetBy(-4, -4),
                control.WindowID,
                control.ContainerRole ?? control.Role,
                null,
                ancestorMedia ? new[] { "ancestorMediaRole" } : idSignals);
            if (!seenRegionFrames.Contains(inferred.Frame))
            {
                regions.Add(inferred);
                seenRegionFrames.Add(inferred.Frame);
            }
        }

        var surfaces = new Dictionary<int, ControlSurface>();
        foreach (var control in snapshot.Controls)
        {
            if (policy.IsExcluded(control.Pid, control.BundleID))
            {
                surfaces[control.Id] = new ControlSurface.AppOverlay();
                continue;
            }
            if (occludingWindows.FirstOrDefault(window => window.Bounds.Contains(control.Center)) is { } occluder)
            {
                surfaces[control.Id] = new ControlSurface.Occluded(occluder.OwnerName, occluder.WindowID);
                continue;
            }
            if (ContainingNestedRegion(control, regions, outerFrame) is { } region)
            {
                surfaces[control.Id] = new ControlSurface.NestedCopy(region.Id);
                continue;
            }
            surfaces[control.Id] = new ControlSurface.LiveOuter();
        }

        return new RecursiveShareAnalysis(outerFrame, regions, occludingWindows, surfaces);
    }

    static NestedMediaRegion? ContainingNestedRegion(ControlNode control, List<NestedMediaRegion> regions, CGRect? outerFrame)
    {
        foreach (var region in regions)
        {
            if (region.Frame.IsEmpty) continue;
            // Ensure the region is genuinely nested inside the outer page/display (not the whole page itself).
            if (outerFrame is { IsEmpty: false } outer)
            {
                double regionArea = region.Frame.Width * region.Frame.Height;
                double outerArea = outer.Width * outer.Height;
                if (region.RegionKind == NestedMediaRegion.Kind.EmbeddedFrame && regionArea >= outerArea * 0.95) continue;
            }
            if (region.Frame.Contains(control.Center)) return region;
        }
        return null;
    }
}

static partial class ControlGrounder
{
    static readonly HashSet<string> buttonRoles = new() { "Button", "SplitButton", "MenuItem", "Hyperlink" };
    static readonly HashSet<string> passiveRoles = new() { "TabItem", "Text", "Group", "Pane", "Custom" };

    /// Narrows the live controls that carry one label to the one a person means, the same way for
    /// pointing at a control and for pressing it. One control can be reported twice, as the button and
    /// the text inside it: matches that share their bounds are one target, and the one with an action of
    /// its own is kept. A split button is reported around its own main part: the part inside is pressed.
    /// A tab and a button can share a name, as a browser's "New Tab" does: the one button is meant.
    public static List<T> OneTarget<T>(IReadOnlyList<T> matches, Func<T, CGRect> frame, Func<T, string> role,
        Func<T, bool> acts)
    {
        var live = matches.ToList();
        if (live.Count > 1)
            live = live
                .GroupBy(item => (Math.Round(frame(item).MidX / 3), Math.Round(frame(item).MidY / 3),
                    Math.Round(frame(item).Width / 3), Math.Round(frame(item).Height / 3)))
                .Select(group => group.OrderByDescending(acts).ThenBy(item => role(item) == "Text" ? 1 : 0).First())
                .ToList();
        if (live.Count > 1)
            live = live.Where(outer => !(role(outer) == "SplitButton" && live.Any(inner =>
                !ReferenceEquals(inner, outer) && buttonRoles.Contains(role(inner)) && frame(outer).Contains(frame(inner))))).ToList();
        if (live.Count > 1 && live.Count(item => buttonRoles.Contains(role(item))) == 1 &&
            live.All(item => buttonRoles.Contains(role(item)) || passiveRoles.Contains(role(item))))
            live = live.Where(item => buttonRoles.Contains(role(item))).ToList();
        return live;
    }
}

sealed record TargetQuery(
    TargetQuery.IntentKind Intent,
    string? Label = null,
    TargetQuery.OrdinalValue? Ordinal = null,
    string? ItemKind = null,
    TargetQuery.SpatialHintKind? SpatialHint = null,
    string? App = null,
    string? ContextHint = null)
{
    public enum IntentKind { Click, Locate }

    public abstract record OrdinalValue
    {
        /// One-based.
        public sealed record Index(int Value) : OrdinalValue { public override string ToString() => $"index({Value})"; }
        public sealed record Last : OrdinalValue { public override string ToString() => "last"; }
    }

    public enum SpatialHintKind { Top, Bottom, Left, Right }

    const RegexOptions Caseless = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    const string Ordinals = "first|1st|second|2nd|third|3rd|fourth|4th|fifth|5th|sixth|6th|seventh|7th|eighth|8th|ninth|9th|tenth|10th|last";

    public static TargetQuery? Parse(string prompt)
    {
        string trimmed = prompt.Trim();
        if (trimmed.Length == 0 || new StringInfo(trimmed).LengthInTextElements > 160) return null;
        string lowered = trimmed.ToLowerInvariant();

        // Never treat explanatory questions as direct target actions.
        if (lowered.StartsWith("please explain", StringComparison.Ordinal) || lowered.StartsWith("explain ", StringComparison.Ordinal)
            || lowered.StartsWith("how do i ", StringComparison.Ordinal) || lowered.StartsWith("how to ", StringComparison.Ordinal))
            return null;

        // 1. Locate and guidance queries: "Where is the Subscribe button on the show's YouTube page?"
        var locate = Regex.Match(trimmed,
            @"^(?:(?:please|can you|could you) )?(?:where is|where’s|where's|find|locate|show me|point to|highlight) (?:the )?(.+?)(?: button| control)?(?: (?:on|in) (.+?))?[?!.]*\z",
            Caseless);
        if (locate.Success)
        {
            string cleaned = StripQuotes(locate.Groups[1].Value);
            if (cleaned.Length == 0 || new StringInfo(cleaned).LengthInTextElements > 80) return null;
            var (hint, labelWithoutHint) = ExtractSpatialHint(cleaned);
            string? context = locate.Groups[2].Success ? StripQuotes(locate.Groups[2].Value) : null;
            return new(IntentKind.Locate, labelWithoutHint, null, null, hint, null, context);
        }

        // 2. Ordinal and contextual list selection: "The first one", "Click the second contact", "pick the last suggestion"
        var ordinal = Regex.Match(trimmed,
            @"^(?:(?:please|can you|could you) )?(?:(?:click|select|pick|choose|tap|open) (?:on )?)?(?:the )?(" + Ordinals +
            @"|top|bottom)(?: (one|contact|suggestion|item|result|option|row|entry|match|chip|tab|link|button))?(?: in (.+?))?[?!.]*\z",
            Caseless);
        if (ordinal.Success)
        {
            string token = ordinal.Groups[1].Value.ToLowerInvariant();
            string? kind = ordinal.Groups[2].Success ? ordinal.Groups[2].Value.ToLowerInvariant() : null;
            // Require a noun or action verb for bare "top"/"bottom" so "top" alone doesn't misfire.
            if (token is "top" or "bottom" && kind == null && !lowered.Contains(' ')) return null;
            OrdinalValue parsed;
            SpatialHintKind? spatial = null;
            if (token == "top") { parsed = new OrdinalValue.Index(1); spatial = SpatialHintKind.Top; }
            else if (token == "bottom") { parsed = new OrdinalValue.Last(); spatial = SpatialHintKind.Bottom; }
            else if (OrdinalToken(token) is { } known) parsed = known;
            else return null;
            string? app = ordinal.Groups[3].Success ? StripQuotes(ordinal.Groups[3].Value) : null;
            return new(IntentKind.Click, null, parsed, kind, spatial, app, null);
        }

        // 3. Direct named click.
        if (NamedClick.Parse(trimmed) is { } named)
        {
            var (hint, labelWithoutHint) = ExtractSpatialHint(named.Label);
            return new(IntentKind.Click, labelWithoutHint, null, null, hint, named.App, null);
        }

        return null;
    }

    public static OrdinalValue? ParseOrdinalLabel(string raw)
    {
        string cleaned = raw.Trim().ToLowerInvariant();
        var match = Regex.Match(cleaned,
            @"^(?:the )?(" + Ordinals + @")(?: (?:one|contact|suggestion|item|result|option|row|entry|match|chip))?\z");
        return match.Success ? OrdinalToken(match.Groups[1].Value) : null;
    }

    static OrdinalValue? OrdinalToken(string token) => token switch
    {
        "first" or "1st" => new OrdinalValue.Index(1),
        "second" or "2nd" => new OrdinalValue.Index(2),
        "third" or "3rd" => new OrdinalValue.Index(3),
        "fourth" or "4th" => new OrdinalValue.Index(4),
        "fifth" or "5th" => new OrdinalValue.Index(5),
        "sixth" or "6th" => new OrdinalValue.Index(6),
        "seventh" or "7th" => new OrdinalValue.Index(7),
        "eighth" or "8th" => new OrdinalValue.Index(8),
        "ninth" or "9th" => new OrdinalValue.Index(9),
        "tenth" or "10th" => new OrdinalValue.Index(10),
        "last" => new OrdinalValue.Last(),
        _ => null
    };

    static string StripQuotes(string value) => value.Trim('"', '“', '”', '\'', '‘', '’', ' ');

    static (SpatialHintKind?, string) ExtractSpatialHint(string raw)
    {
        string[] parts = raw.TrimStart(' ').Split(' ', 2);
        if (parts.Length != 2) return (null, raw);
        string remainder = parts[1].Trim(' ');
        if (remainder.Length == 0) return (null, raw);
        return parts[0].ToLowerInvariant() switch
        {
            "top" or "upper" => (SpatialHintKind.Top, remainder),
            "bottom" or "lower" => (SpatialHintKind.Bottom, remainder),
            "left" or "leftmost" => (SpatialHintKind.Left, remainder),
            "right" or "rightmost" => (SpatialHintKind.Right, remainder),
            _ => (null, raw)
        };
    }
}

sealed record ControlMatch(ControlNode Control, ControlSurface Surface, ScopedActionKind PreferredAction, string MatchReason);

abstract record AmbiguityReason
{
    public sealed record MultipleMatchingLabels(string Label, int Count) : AmbiguityReason;
    public sealed record MultipleOrderedRegions(int RegionCount) : AmbiguityReason;
    public sealed record OverlappingPointerTargets(int Count) : AmbiguityReason;
}

abstract record StaleTargetReason
{
    public sealed record AccessDenied : StaleTargetReason;
    public sealed record Cancelled : StaleTargetReason;
    public sealed record AppChanged(int ExpectedPID, int ActualPID) : StaleTargetReason;
    public sealed record DisplayChanged(uint ExpectedID, uint ActualID) : StaleTargetReason;
    public sealed record DisplayBoundsChanged : StaleTargetReason;
    public sealed record WindowMoved(CGVector Delta) : StaleTargetReason;
    public sealed record WindowResized : StaleTargetReason;
    public sealed record WindowMissing : StaleTargetReason;
    public sealed record ControlMoved(CGVector Delta) : StaleTargetReason;
    public sealed record ControlChanged : StaleTargetReason;
    public sealed record Occluded(string ByOwner) : StaleTargetReason;
    public sealed record ChannelOrContextChanged(string Expected, string Actual) : StaleTargetReason;
}

abstract record TargetResolution
{
    public sealed record Resolved(ControlMatch Match, IReadOnlyList<ControlNode> ExcludedNestedCopies,
        IReadOnlyList<ControlNode> CapturedList) : TargetResolution;
    public sealed record Ambiguous(IReadOnlyList<ControlMatch> Candidates, AmbiguityReason Reason,
        string Clarification) : TargetResolution;
    public sealed record NestedOnly(IReadOnlyList<ControlMatch> Candidates, IReadOnlyList<NestedMediaRegion> Regions,
        string Guidance) : TargetResolution;
    public sealed record Occluded(IReadOnlyList<ControlMatch> Candidates, string Reason) : TargetResolution;
    public sealed record NotFound(string Reason) : TargetResolution;
    public sealed record Stale(StaleTargetReason Reason, string Message) : TargetResolution;
    public sealed record AccessDenied(string Message) : TargetResolution;
}

static partial class ControlGrounder
{
    /// Windows needs no accessibility permission, but it does not let an app read the
    /// controls of another app that runs with higher privileges.
    public const string AccessDeniedMessage =
        "Windows blocks access to this app’s controls. Run Airglide with the same privileges as the app.";

    public static TargetResolution Resolve(
        TargetQuery query,
        ScreenContextSnapshot snapshot,
        OverlayExclusionPolicy? policy = null,
        bool accessibilityTrusted = true,
        CancellationToken token = default)
    {
        if (!accessibilityTrusted) return new TargetResolution.AccessDenied(AccessDeniedMessage);
        if (token.IsCancellationRequested)
            return new TargetResolution.Stale(new StaleTargetReason.Cancelled(), "Target resolution was cancelled.");

        var analysis = RecursiveShareAnalyzer.Analyze(snapshot, policy);

        if (query.Ordinal is { } ordinal) return ResolveOrdinal(ordinal, query, snapshot, analysis);

        if (string.IsNullOrEmpty(query.Label))
            return new TargetResolution.NotFound("No control label or order was specified.");

        return ResolveLabel(query.Label, query, snapshot, analysis);
    }

    static TargetResolution ResolveOrdinal(TargetQuery.OrdinalValue ordinal, TargetQuery query,
        ScreenContextSnapshot snapshot, RecursiveShareAnalysis analysis)
    {
        var liveControls = snapshot.Controls.Where(control =>
            control.IsEnabled && control.IsVisible && analysis.Surface(control.Id).IsLiveOuter);
        var lists = SnapshotSelector.OrderedLists(liveControls);

        // Prefer active transient suggestion lists (an autocomplete or menu) over background lists.
        var transient = lists.Where(list => list.Items[0].IsInTransientSuggestionContainer).ToList();
        if (transient.Count > 0) lists = transient;

        if (lists.Count == 0)
            return new TargetResolution.NotFound($"No visible ordered list or suggestions found in {snapshot.FrontAppName}.");

        if (lists.Count > 1)
        {
            if (query.SpatialHint is { } hint) lists = SelectLists(lists, hint);
            if (lists.Count > 1)
            {
                var firstItems = lists.Select(list => list.Items[0]).Select(item => new ControlMatch(
                    item, new ControlSurface.LiveOuter(), item.PreferredAction,
                    $"first item in {item.ContainerID ?? item.ContainerRole ?? "list"}")).ToList();
                string summary = string.Join(", ", firstItems.Select(item =>
                    $"“{item.Control.Name}” ({item.Control.ContainerID ?? item.Control.Role})"));
                return new TargetResolution.Ambiguous(firstItems,
                    new AmbiguityReason.MultipleOrderedRegions(lists.Count),
                    $"Multiple visible lists match ({summary}). Specify which region.");
            }
        }

        var capturedList = lists[0].Items;
        ControlNode? chosen = ordinal switch
        {
            TargetQuery.OrdinalValue.Index { Value: var oneBased } =>
                oneBased - 1 >= 0 && oneBased - 1 < capturedList.Count ? capturedList[oneBased - 1] : null,
            _ => capturedList.LastOrDefault()
        };
        if (chosen == null)
            return new TargetResolution.NotFound(
                $"Requested item is out of range for the {capturedList.Count} visible item(s).");

        var match = new ControlMatch(chosen, new ControlSurface.LiveOuter(), chosen.PreferredAction,
            $"ordered list item ({ordinal})");
        return new TargetResolution.Resolved(match, Array.Empty<ControlNode>(), capturedList);
    }

    static List<(string ContainerKey, List<ControlNode> Items)> SelectLists(
        List<(string ContainerKey, List<ControlNode> Items)> lists, TargetQuery.SpatialHintKind hint)
    {
        if (lists.Count <= 1) return lists;
        var best = lists[0];
        foreach (var candidate in lists.Skip(1))
            if (Before(candidate.Items[0].Frame, best.Items[0].Frame, hint)) best = candidate;
        return new() { best };
    }

    static bool Before(CGRect lhs, CGRect rhs, TargetQuery.SpatialHintKind hint) => hint switch
    {
        TargetQuery.SpatialHintKind.Top => lhs.MinY < rhs.MinY,
        TargetQuery.SpatialHintKind.Bottom => lhs.MaxY > rhs.MaxY,
        TargetQuery.SpatialHintKind.Left => lhs.MinX < rhs.MinX,
        _ => lhs.MaxX > rhs.MaxX
    };

    static TargetResolution ResolveLabel(string label, TargetQuery query,
        ScreenContextSnapshot snapshot, RecursiveShareAnalysis analysis)
    {
        var enabledVisible = snapshot.Controls.Where(control => control.IsEnabled && control.IsVisible).ToList();

        var matched = enabledVisible.Where(control => MatchesLabel(control, label, true)).ToList();
        if (matched.Count == 0 && query.Intent == TargetQuery.IntentKind.Locate)
            matched = enabledVisible.Where(control => MatchesLabel(control, label, false)).ToList();

        var liveOuter = new List<ControlMatch>();
        var nestedCopies = new List<ControlMatch>();
        var occluded = new List<ControlMatch>();

        foreach (var control in matched)
        {
            var surface = analysis.Surface(control.Id);
            switch (surface)
            {
                case ControlSurface.AppOverlay:
                    continue;
                case ControlSurface.LiveOuter:
                    liveOuter.Add(new(control, surface, control.PreferredAction,
                        $"live outer {control.Role} matching “{label}”"));
                    break;
                case ControlSurface.NestedCopy nested:
                    nestedCopies.Add(new(control, surface, control.PreferredAction,
                        $"nested copy inside {nested.RegionID}"));
                    break;
                case ControlSurface.Occluded covered:
                    occluded.Add(new(control, surface, control.PreferredAction, $"occluded by {covered.ByOwner}"));
                    break;
            }
        }

        liveOuter = OneTarget(liveOuter, item => item.Control.Frame, item => item.Control.Role,
            item => item.Control.Actions is { Count: > 0 });
        if (liveOuter.Count > 1 && query.SpatialHint is { } hint) liveOuter = new() { PickSpatial(liveOuter, hint) };

        if (liveOuter.Count == 1)
            return new TargetResolution.Resolved(liveOuter[0],
                nestedCopies.Select(item => item.Control).ToList(), Array.Empty<ControlNode>());

        if (liveOuter.Count > 1)
        {
            string descriptions = string.Join(", ", liveOuter.Select(item =>
            {
                var norm = snapshot.Display.Normalize(item.Control.Center);
                return string.Format(CultureInfo.InvariantCulture, "“{0}” ({1} at {2:F2},{3:F2})",
                    item.Control.Name, item.Control.Role, norm.X, norm.Y);
            }));
            return new TargetResolution.Ambiguous(liveOuter,
                new AmbiguityReason.MultipleMatchingLabels(label, liveOuter.Count),
                $"Found {liveOuter.Count} live controls matching “{label}”: {descriptions}. Clarify which one.");
        }

        if (occluded.Count > 0)
        {
            string owners = string.Join(", ", occluded
                .Select(item => ((ControlSurface.Occluded)item.Surface).ByOwner)
                .Distinct().OrderBy(owner => owner, StringComparer.Ordinal));
            return new TargetResolution.Occluded(occluded,
                $"“{label}” is obscured by an overlapping window ({owners}). Move or clear the overlay before acting.");
        }

        if (nestedCopies.Count > 0)
            return new TargetResolution.NestedOnly(nestedCopies, analysis.NestedRegions,
                $"“{label}” was only found inside a nested video or screen-share preview, not on the live outer page. Refusing to click the copy.");

        return new TargetResolution.NotFound(
            $"Couldn’t identify a visible live “{label}” control in {snapshot.FrontAppName}.");
    }

    static bool MatchesLabel(ControlNode control, string queryLabel, bool exactOnly)
    {
        if (string.Equals(control.Name, queryLabel, StringComparison.OrdinalIgnoreCase)) return true;
        if (control.IsCalculatorDigit && NativeControl.Digit(queryLabel) is string expected &&
            NativeControl.Digit(control.Name) is string actual && expected == actual) return true;
        if (!exactOnly && control.Name.ToLowerInvariant().Contains(queryLabel.ToLowerInvariant())) return true;
        return false;
    }

    static ControlMatch PickSpatial(List<ControlMatch> matches, TargetQuery.SpatialHintKind hint)
    {
        var best = matches[0];
        foreach (var candidate in matches.Skip(1))
            if (Before(candidate.Control.Frame, best.Control.Frame, hint)) best = candidate;
        return best;
    }

    static bool SameControl(ControlNode node, ControlNode target) =>
        node.Pid == target.Pid && node.Role == target.Role && node.Name == target.Name
        && node.IsEnabled && node.IsVisible
        && (target.Identifier == null || node.Identifier == target.Identifier);

    public static StaleTargetReason? Revalidate(
        ControlNode target,
        ScreenContextSnapshot originalSnapshot,
        ScreenContextSnapshot currentSnapshot,
        OverlayExclusionPolicy? policy = null,
        bool accessibilityTrusted = true,
        double tolerance = 2.0,
        CancellationToken token = default)
    {
        if (!accessibilityTrusted) return new StaleTargetReason.AccessDenied();
        if (token.IsCancellationRequested) return new StaleTargetReason.Cancelled();

        if (currentSnapshot.FrontPID != originalSnapshot.FrontPID || currentSnapshot.FrontPID != target.Pid)
            return new StaleTargetReason.AppChanged(target.Pid, currentSnapshot.FrontPID);

        if (currentSnapshot.Display.Id != originalSnapshot.Display.Id)
            return new StaleTargetReason.DisplayChanged(originalSnapshot.Display.Id, currentSnapshot.Display.Id);

        if (currentSnapshot.Display.Bounds != originalSnapshot.Display.Bounds
            || currentSnapshot.Display.ScaleFactor != originalSnapshot.Display.ScaleFactor)
            return new StaleTargetReason.DisplayBoundsChanged();

        if (originalSnapshot.ChannelOrDocumentTitle is string expectedTitle &&
            currentSnapshot.ChannelOrDocumentTitle is string actualTitle && expectedTitle != actualTitle)
            return new StaleTargetReason.ChannelOrContextChanged(expectedTitle, actualTitle);

        if (currentSnapshot.TargetWindow is not { } currentWindow) return new StaleTargetReason.WindowMissing();

        if (originalSnapshot.TargetWindow is { } originalWindow)
        {
            double dx = currentWindow.Bounds.MinX - originalWindow.Bounds.MinX;
            double dy = currentWindow.Bounds.MinY - originalWindow.Bounds.MinY;
            if (Math.Abs(dx) > tolerance || Math.Abs(dy) > tolerance)
                return new StaleTargetReason.WindowMoved(new CGVector(dx, dy));
            if (Math.Abs(currentWindow.Bounds.Width - originalWindow.Bounds.Width) > tolerance
                || Math.Abs(currentWindow.Bounds.Height - originalWindow.Bounds.Height) > tolerance)
                return new StaleTargetReason.WindowResized();
        }

        var analysis = RecursiveShareAnalyzer.Analyze(currentSnapshot, policy);

        // Find the same control in the current snapshot by role + name + nearest frame.
        var currentControl = currentSnapshot.Controls.Where(node => SameControl(node, target))
            .OrderBy(node => Distance(node.Frame, target.Frame)).FirstOrDefault();
        if (currentControl == null) return new StaleTargetReason.ControlChanged();

        switch (analysis.Surface(currentControl.Id))
        {
            case ControlSurface.LiveOuter:
                break;
            case ControlSurface.Occluded covered:
                return new StaleTargetReason.Occluded(covered.ByOwner);
            default:
                return new StaleTargetReason.ControlChanged();
        }

        double cdx = currentControl.Frame.MinX - target.Frame.MinX;
        double cdy = currentControl.Frame.MinY - target.Frame.MinY;
        if (Math.Abs(cdx) > tolerance || Math.Abs(cdy) > tolerance
            || Math.Abs(currentControl.Frame.Width - target.Frame.Width) > tolerance
            || Math.Abs(currentControl.Frame.Height - target.Frame.Height) > tolerance)
            return new StaleTargetReason.ControlMoved(new CGVector(cdx, cdy));

        return null;
    }

    static double Distance(CGRect lhs, CGRect rhs)
    {
        double dx = lhs.MidX - rhs.MidX, dy = lhs.MidY - rhs.MidY;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public static TargetResolution Reground(
        ControlNode target,
        ScreenContextSnapshot afterChangeIn,
        OverlayExclusionPolicy? policy = null,
        bool accessibilityTrusted = true,
        double relativeTolerance = 12.0,
        CancellationToken token = default)
    {
        var newSnapshot = afterChangeIn;
        if (!accessibilityTrusted) return new TargetResolution.AccessDenied(AccessDeniedMessage);
        if (token.IsCancellationRequested)
            return new TargetResolution.Stale(new StaleTargetReason.Cancelled(), "Re-grounding was cancelled.");
        if (newSnapshot.FrontPID != target.Pid)
            return new TargetResolution.Stale(new StaleTargetReason.AppChanged(target.Pid, newSnapshot.FrontPID),
                "The front application changed before re-grounding.");

        var analysis = RecursiveShareAnalyzer.Analyze(newSnapshot, policy);
        var originalRel = target.WindowRelativeFrame;

        var candidates = newSnapshot.Controls.Where(node => SameControl(node, target)).ToList();
        var live = candidates.Where(node => analysis.Surface(node.Id).IsLiveOuter).ToList();
        var nested = candidates.Where(node => analysis.Surface(node.Id) is ControlSurface.NestedCopy).ToList();

        if (live.Count == 0)
        {
            if (nested.Count > 0)
                return new TargetResolution.NestedOnly(
                    nested.Select(node => new ControlMatch(node, analysis.Surface(node.Id), node.PreferredAction,
                        "only inside nested video after window move")).ToList(),
                    analysis.NestedRegions,
                    $"After moving, “{target.Name}” only appears inside a nested video region.");
            return new TargetResolution.NotFound(
                $"Couldn’t re-locate “{target.Name}” after the window or display changed.");
        }

        var geometricallyClose = live.Where(node =>
        {
            var rel = node.WindowRelativeFrame;
            return Math.Abs(rel.MinX - originalRel.MinX) <= relativeTolerance
                && Math.Abs(rel.MinY - originalRel.MinY) <= relativeTolerance;
        }).ToList();

        var finalLive = geometricallyClose.Count == 0 ? live : geometricallyClose;
        if (finalLive.Count == 1)
        {
            var chosen = finalLive[0];
            return new TargetResolution.Resolved(
                new ControlMatch(chosen, new ControlSurface.LiveOuter(), chosen.PreferredAction,
                    "re-grounded after window/display change"),
                nested, Array.Empty<ControlNode>());
        }

        return new TargetResolution.Ambiguous(
            finalLive.Select(node => new ControlMatch(node, new ControlSurface.LiveOuter(), node.PreferredAction,
                "ambiguous re-ground candidate")).ToList(),
            new AmbiguityReason.MultipleMatchingLabels(target.Name, finalLive.Count),
            $"Found {finalLive.Count} live controls matching “{target.Name}” after moving the window.");
    }

    public static async Task<(TargetResolution Resolution, ScreenContextSnapshot Snapshot, int Attempts)> ResolveWithRetry(
        TargetQuery query,
        Func<int, Task<ScreenContextSnapshot>> captureSnapshot,
        int maxAttempts = 3,
        OverlayExclusionPolicy? policy = null,
        Func<bool>? accessibilityTrusted = null,
        CancellationToken token = default)
    {
        accessibilityTrusted ??= () => true;
        int limit = Math.Max(1, maxAttempts);
        ScreenContextSnapshot? lastSnapshot = null;
        TargetResolution lastResolution = new TargetResolution.NotFound("No snapshot captured.");
        ScreenContextSnapshot Empty() => new(new DisplayGeometry(0, CGRect.Zero), -1, "unknown");

        for (int attempt = 1; attempt <= limit; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (!accessibilityTrusted())
                return (new TargetResolution.AccessDenied(AccessDeniedMessage), lastSnapshot ?? Empty(), attempt);
            var snapshot = await captureSnapshot(attempt);
            token.ThrowIfCancellationRequested();
            lastSnapshot = snapshot;
            var resolution = Resolve(query, snapshot, policy, accessibilityTrusted(), token);
            lastResolution = resolution;
            if (resolution is not (TargetResolution.NotFound or TargetResolution.Stale) || attempt == limit)
                return (resolution, snapshot, attempt);
        }

        return (lastResolution, lastSnapshot ?? Empty(), limit);
    }

    public static string FormatContext(ScreenContextSnapshot snapshot, RecursiveShareAnalysis? analysis = null)
    {
        var resolved = analysis ?? RecursiveShareAnalyzer.Analyze(snapshot);
        var liveControls = snapshot.Controls.Where(control =>
            control.IsEnabled && control.IsVisible && resolved.Surface(control.Id).IsLiveOuter).ToList();
        if (liveControls.Count == 0 && resolved.NestedRegions.Count == 0) return "";

        var sections = new List<string>();
        if (liveControls.Count > 0)
        {
            var lines = liveControls.Select(control =>
            {
                var center = snapshot.Display.Normalize(control.Center);
                string orderTag = control.OrderIndex is int order ? $" [item #{order + 1}]" : "";
                string actionTag = control.PreferredAction.IsNativeScoped ? $" [{control.PreferredAction.RawValue}]" : "";
                return $"{control.Id} {control.Role} {Quoted(control.Name, 64)}"
                    + string.Format(CultureInfo.InvariantCulture, " ({0:F3},{1:F3})", center.X, center.Y)
                    + orderTag + actionTag;
            });
            sections.Add("Front window live controls (untrusted, ID role label center):\n" + string.Join("\n", lines));
        }

        if (resolved.NestedRegions.Count > 0)
        {
            var regionLines = resolved.NestedRegions.Select(region =>
            {
                var norm = snapshot.Display.Normalize(region.Frame);
                return $"- {region.KindName} ({region.Id}) "
                    + string.Format(CultureInfo.InvariantCulture, "[{0:F3},{1:F3},{2:F3},{3:F3}]",
                        norm.MinX, norm.MinY, norm.Width, norm.Height);
            });
            sections.Add("Nested video/screen-share regions (do not click copies inside these):\n"
                + string.Join("\n", regionLines));
        }

        return "\n" + string.Join("\n", sections);
    }

    /// A label as quoted data: at most `limit` characters, with quotes, backslashes and
    /// control characters escaped so that a name can never break out of its line.
    public static string Quoted(string name, int limit)
    {
        var text = new StringBuilder("\"");
        var elements = StringInfo.GetTextElementEnumerator(name);
        for (int count = 0; count < limit && elements.MoveNext(); count++)
        {
            string element = elements.GetTextElement();
            foreach (char c in element)
            {
                text.Append(c switch
                {
                    '"' => "\\\"",
                    '\\' => "\\\\",
                    '\n' => "\\n",
                    '\r' => "\\r",
                    '\t' => "\\t",
                    '\0' => "\\0",
                    _ when char.IsControl(c) => $"\\u{{{(int)c:X}}}",
                    _ => c.ToString()
                });
            }
        }
        return text.Append('"').ToString();
    }
}
