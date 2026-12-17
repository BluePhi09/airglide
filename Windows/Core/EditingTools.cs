using System.Globalization;

namespace Airglide;

enum EditingDomain { Movie, Shader, Vector, Shortcut, Photo }

/// Hands-free editing for one conversation: the movie editor, a shader, a vector clock,
/// shortcut workflows and a photo, each driven by plain requests and each able to undo.
sealed class EditingTools
{
    public Studio Studio { get; }
    public ShaderDocument Shader { get; } = new();
    public VectorDocument Vector { get; } = new();
    public PhotoDocument? Photo { get; private set; }
    public ShortcutWorkflow? Shortcut { get; private set; }
    public EditingDomain? ActiveDomain { get; private set; }
    public ShortcutRunOutcome? LastShortcutOutcome { get; private set; }

    string? outputDirectory;
    public string? OutputDirectory
    {
        get => outputDirectory;
        set
        {
            outputDirectory = value;
            Studio.OutputDirectory = value;
        }
    }
    public bool HeadlessMovie;
    public TimeSpan SecondsHandStepInterval = TimeSpan.FromSeconds(1);
    readonly ShortcutHostAdapter shortcutHost;

    public EditingTools() : this(null) { }

    public EditingTools(string? outputDirectory = null, ShortcutHostAdapter? shortcutHost = null, bool headlessMovie = false,
        IMovieEngine? movieEngine = null)
    {
        Studio = new Studio(movieEngine);
        OutputDirectory = outputDirectory;
        this.shortcutHost = shortcutHost ?? new WindowsShortcutsAdapter();
        HeadlessMovie = headlessMovie;
    }

    public void Close()
    {
        Studio.Close();
        ActiveDomain = null;
    }

    public static bool Accepts(string input) => ParseIntent(input) != null;

    public bool CanContinue(string input) => ParseIntent(input, ActiveDomain, Studio.State.Last) != null;

    /// What a request does, as a row of the review line: work on Airglide's own canvas and files, open a file
    /// of the person's, or list or run a shortcut.
    public string ReviewKind(string input) => ParseIntent(input, ActiveDomain, Studio.State.Last) switch
    {
        Intent.MovieOpenPath or Intent.PhotoOpen => "openFile",
        Intent.ShortcutRun => "runShortcut",
        Intent.ShortcutList => "listShortcuts",
        null => "",
        _ => "canvas"
    };

    static string One(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
    static string Whole(double value) => ((int)value).ToString(CultureInfo.InvariantCulture);

    /// Performs one request and returns what really happened. The display is the screen the editor
    /// window belongs on; the default display means the primary one.
    public async Task<string> Perform(string input, DesktopDisplay display, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var intent = ParseIntent(input, ActiveDomain, Studio.State.Last) ?? throw new UserIssue("Unrecognized editing command.");
        switch (intent)
        {
            case Intent.MovieOpenPath open:
                ActiveDomain = EditingDomain.Movie;
                return await Studio.Open(open.Path, display, HeadlessMovie, token);

            case Intent.MovieEdits movie:
            {
                ActiveDomain = EditingDomain.Movie;
                var outputs = new List<string>();
                foreach (var edit in movie.Edits)
                {
                    token.ThrowIfCancellationRequested();
                    outputs.Add(await Studio.Perform(edit, display, null, token));
                }
                return Wording.Joined(outputs);
            }

            case Intent.ShaderOpen:
                ActiveDomain = EditingDomain.Shader;
                Shader.RenderPreview();
                return $"Opened shader workspace · {Shader.Verify().Summary}";

            case Intent.ShaderPalette palette:
                ActiveDomain = EditingDomain.Shader;
                Shader.Update(state => state with { Palette = palette.Palette });
                return Shader.Verify().Summary;

            case Intent.ShaderAxes axes:
                ActiveDomain = EditingDomain.Shader;
                Shader.Update(state => state with { RotationAxes = axes.Axes });
                return Shader.Verify().Summary;

            case Intent.ShaderGrid grid:
                ActiveDomain = EditingDomain.Shader;
                Shader.Update(state => state with { GridColumns = grid.Columns, GridRows = grid.Rows });
                return Shader.Verify().Summary;

            case Intent.ShaderSave save:
            {
                ActiveDomain = EditingDomain.Shader;
                var (shaderURL, previewURL) = Shader.Save(ResolveOutputDirectory(), save.Name);
                return $"Saved {Path.GetFileName(shaderURL)} and {Path.GetFileName(previewURL)} · {Shader.Verify().Summary}";
            }

            case Intent.ShaderVerify:
                ActiveDomain = EditingDomain.Shader;
                return Shader.Verify().Summary;

            case Intent.VectorNewSquare square:
            {
                ActiveDomain = EditingDomain.Vector;
                Vector.NewDocument();
                Vector.MakeSquare(square.Side);
                var info = Vector.InspectClock();
                Timings.Detail($"{Whole(info.Width)}x{Whole(info.Height)} pt at {Movie.Num(info.ZoomPercent)}%", info.DisplayTitle);
                return Wording.SquareDocument;
            }

            case Intent.VectorDrawClock:
            {
                ActiveDomain = EditingDomain.Vector;
                Vector.DrawAnalogClock();
                var info = Vector.InspectClock();
                Timings.Detail($"{info.IndividualObjectCount} objects, {info.NumeralCount} numerals", info.DisplayTitle);
                return Wording.ClockDrawn;
            }

            case Intent.VectorSetTime time:
            {
                ActiveDomain = EditingDomain.Vector;
                var now = DateTime.Now;
                var (hour, minute, second) = time.Hour is int h && time.Minute is int m ? (h, m, time.Second ?? 0) : (now.Hour, now.Minute, now.Second);
                Vector.SetClockTime(hour, minute, second);
                var info = Vector.InspectClock();
                Timings.Detail($"hour {One(info.HourAngleDegrees ?? 0)}°, minute {One(info.MinuteAngleDegrees ?? 0)}°, " +
                    $"second {One(info.SecondAngleDegrees ?? 0)}°", info.DisplayTitle);
                return Wording.ClockSet(hour, minute, second);
            }

            case Intent.VectorAddFineTicks:
            {
                ActiveDomain = EditingDomain.Vector;
                Vector.AddFineTicks();
                var info = Vector.InspectClock();
                Timings.Detail($"{info.FineTickCount} fine ticks, {info.IndividualObjectCount} objects", info.DisplayTitle);
                return Wording.ClockTicks;
            }

            case Intent.VectorMoveSecondsHand move:
            {
                ActiveDomain = EditingDomain.Vector;
                var records = await Vector.MoveSecondsHand(move.Steps, SecondsHandStepInterval, null, token);
                var info = Vector.InspectClock();
                double finalAngle = records.LastOrDefault()?.AngleDegrees ?? info.SecondAngleDegrees ?? 0;
                Timings.Detail($"{records.Count} steps to {One(finalAngle)}°, unsaved", info.DisplayTitle);
                return Wording.SecondsHandMoved(records.Count);
            }

            case Intent.VectorSave save:
            {
                ActiveDomain = EditingDomain.Vector;
                string url = Vector.Save(ResolveOutputDirectory(), save.Name);
                var reopened = VectorDocument.ReopenAndVerify(url);
                Timings.Detail($"{Whole(reopened.Width)}x{Whole(reopened.Height)} pt, {reopened.ObjectIDs.Count} objects, {reopened.NumeralCount} numerals",
                    Path.GetFileName(url));
                return Wording.ClockSaved(Path.GetFileNameWithoutExtension(url));
            }

            case Intent.VectorVerify:
            {
                ActiveDomain = EditingDomain.Vector;
                if (Vector.SavedURL is not string url)
                {
                    var info = Vector.InspectClock();
                    Timings.Detail($"{info.IndividualObjectCount} objects", info.DisplayTitle);
                    return Wording.ClockUnsaved;
                }
                var reopened = VectorDocument.ReopenAndVerify(url);
                Timings.Detail($"{reopened.ObjectIDs.Count} objects, {reopened.NumeralCount} numerals", Path.GetFileName(url));
                return Wording.ClockReopened(Path.GetFileName(url), Vector.IsModified);
            }

            case Intent.ShortcutCreateRSS create:
            {
                ActiveDomain = EditingDomain.Shortcut;
                var workflow = ShortcutWorkflow.RssReader(create.Name, create.Url, create.Limit);
                string saved = workflow.ExportPlist(ResolveOutputDirectory());
                var verified = ShortcutWorkflow.VerifyExportedPlist(saved);
                Shortcut = workflow with { SavedURL = saved };
                return $"Created shortcut \"{verified.Name}\" ({verified.ActionIdentifiers.Count} actions, " +
                    $"feed {verified.FeedURL ?? create.Url.AbsoluteUri}) at {Path.GetFileName(saved)}";
            }

            case Intent.ShortcutRun run:
            {
                ActiveDomain = EditingDomain.Shortcut;
                string? targetName = run.Name ?? Shortcut?.Name;
                if (string.IsNullOrEmpty(targetName)) throw new UserIssue("Specify which shortcut to run.");
                var outcome = await shortcutHost.RunShortcut(targetName, token);
                LastShortcutOutcome = outcome;
                return outcome switch
                {
                    ShortcutRunOutcome.PermissionRequired permission =>
                        $"Shortcut \"{targetName}\" paused for system permission: {permission.Prompt}",
                    ShortcutRunOutcome.Denied denied => throw new UserIssue($"Shortcut \"{targetName}\" denied: {denied.Reason}"),
                    ShortcutRunOutcome.Unavailable unavailable => throw new UserIssue(unavailable.Reason),
                    ShortcutRunOutcome.Completed completed => $"Shortcut \"{targetName}\" returned {completed.Items.Count} items",
                    _ => throw new UserIssue("Unrecognized editing command.")
                };
            }

            case Intent.ShortcutList:
            {
                ActiveDomain = EditingDomain.Shortcut;
                var names = await shortcutHost.ListInstalledShortcuts(token);
                return names.Count == 0 ? "No installed shortcuts found."
                    : $"Installed shortcuts ({names.Count}): {string.Join(", ", names.Take(8))}";
            }

            case Intent.PhotoOpen open:
            {
                ActiveDomain = EditingDomain.Photo;
                var doc = new PhotoDocument(open.Path);
                if (open.WebEditorURL != null) doc.SetApprovedWebEditor(open.WebEditorURL);
                doc.AddLayer(new AdjustmentLayer("Curves Brighten", new AdjustmentLayerKind.Curves(ToneCurve.BrightenUnderexposed)));
                var inspection = doc.Render().Inspection;
                Photo = doc;
                string handoffNote = doc.ApprovedWebEditorURL is Uri editor ? $" · approved editor {editor.Host}" : "";
                return inspection.Summary + handoffNote;
            }

            case Intent.PhotoBrighten:
            {
                ActiveDomain = EditingDomain.Photo;
                var doc = Photo ?? throw new UserIssue("Open a photo to edit first.");
                doc.AddLayer(new AdjustmentLayer("Curves Lift", new AdjustmentLayerKind.Curves(ToneCurve.BrightenUnderexposed)));
                return doc.Render().Inspection.Summary;
            }

            case Intent.PhotoRefineOverexposure:
            {
                ActiveDomain = EditingDomain.Photo;
                var doc = Photo ?? throw new UserIssue("Open a photo to edit first.");
                doc.RefineOverexposure();
                return doc.Render().Inspection.Summary;
            }

            case Intent.PhotoSetLayerVisibility visibility:
            {
                ActiveDomain = EditingDomain.Photo;
                var doc = Photo ?? throw new UserIssue("Open a photo to edit first.");
                doc.SetLayerVisibility(visibility.Name, visibility.Visible);
                return doc.Render().Inspection.Summary;
            }

            case Intent.PhotoSave save:
            {
                ActiveDomain = EditingDomain.Photo;
                var doc = Photo ?? throw new UserIssue("Open a photo to edit first.");
                string url = doc.Save(ResolveOutputDirectory(), save.Name);
                return $"Saved {Path.GetFileName(url)} · {PhotoDocument.ReopenAndVerify(url).Summary}";
            }

            case Intent.PhotoVerify:
            {
                ActiveDomain = EditingDomain.Photo;
                var doc = Photo ?? throw new UserIssue("Open a photo to edit first.");
                if (doc.SavedURL is string url)
                {
                    string note = doc.IsModified ? "unsaved edits pending" : "matches saved file";
                    return $"Reopened {Path.GetFileName(url)} · {PhotoDocument.ReopenAndVerify(url).Summary} · {note}";
                }
                return doc.Render().Inspection.Summary;
            }

            case Intent.UndoActive:
                switch (ActiveDomain)
                {
                    case EditingDomain.Movie:
                        return await Studio.Perform(Edit.Undo, display, null, token);
                    case EditingDomain.Shader:
                        Shader.Undo();
                        return $"Undid shader edit · {Shader.Verify().Summary}";
                    case EditingDomain.Vector:
                        Vector.Undo();
                        Timings.Detail("vector edit undone", Vector.DisplayTitle);
                        return Wording.ClockUndone;
                    case EditingDomain.Photo:
                        if (Photo is not PhotoDocument photo) throw new UserIssue("Nothing to undo.");
                        photo.Undo();
                        return $"Undid photo edit · {photo.Render().Inspection.Summary}";
                    default:
                        throw new UserIssue("Nothing to undo.");
                }
        }
        throw new UserIssue("Unrecognized editing command.");
    }

    string ResolveOutputDirectory()
    {
        if (OutputDirectory == null) return Studio.AirglideOutputFolder();
        Directory.CreateDirectory(OutputDirectory);
        return OutputDirectory;
    }

    // MARK: - Strict Intent Parsing

    abstract record Intent
    {
        public sealed record MovieOpenPath(string Path) : Intent;
        public sealed record MovieEdits(List<Edit> Edits) : Intent;
        public sealed record ShaderOpen : Intent;
        public sealed record ShaderPalette(Airglide.ShaderPalette Palette) : Intent;
        public sealed record ShaderAxes(ShaderAxis[] Axes) : Intent;
        public sealed record ShaderGrid(int Columns, int Rows) : Intent;
        public sealed record ShaderSave(string? Name) : Intent;
        public sealed record ShaderVerify : Intent;
        public sealed record VectorNewSquare(double? Side) : Intent;
        public sealed record VectorDrawClock : Intent;
        public sealed record VectorSetTime(int? Hour, int? Minute, int? Second) : Intent;
        public sealed record VectorAddFineTicks : Intent;
        public sealed record VectorMoveSecondsHand(int Steps) : Intent;
        public sealed record VectorSave(string? Name) : Intent;
        public sealed record VectorVerify : Intent;
        public sealed record ShortcutCreateRSS(string Name, Uri Url, int Limit) : Intent;
        public sealed record ShortcutRun(string? Name) : Intent;
        public sealed record ShortcutList : Intent;
        public sealed record PhotoOpen(string Path, Uri? WebEditorURL) : Intent;
        public sealed record PhotoBrighten : Intent;
        public sealed record PhotoRefineOverexposure : Intent;
        public sealed record PhotoSetLayerVisibility(string Name, bool Visible) : Intent;
        public sealed record PhotoSave(string? Name) : Intent;
        public sealed record PhotoVerify : Intent;
        public sealed record UndoActive : Intent;
    }

    static bool Has(string text, params string[] needles) => needles.Any(needle => text.Contains(needle, StringComparison.Ordinal));
    static bool Starts(string text, params string[] prefixes) => prefixes.Any(prefix => text.StartsWith(prefix, StringComparison.Ordinal));

    static Intent? ParseIntent(string raw, EditingDomain? activeDomain = null, Adjustment? lastMovieAdjustment = null)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length == 0) return null;
        string lower = trimmed.ToLowerInvariant();

        // Reject casual informational questions that are not actionable editing commands.
        if (Starts(lower, "what is ", "how do ", "how does ", "why ", "explain ", "tell me about ")) return null;

        // Check negated non-undo commands early.
        var movieEdit = Edit.Parse(trimmed, lastMovieAdjustment);
        bool isUndoWithRejection = movieEdit == Edit.Undo, isCancelExport = movieEdit == Edit.CancelExport;
        if (!isUndoWithRejection && !isCancelExport)
        {
            string[] tokens = Regex.Replace(lower, "[,!?.\"“”]", "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (new[] { "don't", "don’t", "dont", "never", "not" }.Any(tokens.Contains)) return null;
        }

        // An explicit local movie open comes first, so a folder named after another kind of document cannot claim it.
        if (Starts(lower, "open clip ", "open movie ", "edit movie ") && ExtractFilePath(trimmed) is string clip)
            return new Intent.MovieOpenPath(clip);

        // 1. Shortcut workflows
        if (lower.Contains("shortcut"))
        {
            if (lower.Contains("list shortcut") || lower == "list shortcuts") return new Intent.ShortcutList();
            if (Starts(lower, "run shortcut", "run the shortcut"))
                return new Intent.ShortcutRun(ExtractSuffix(trimmed, "run shortcut ", "run the shortcut "));
            if (Has(lower, "create", "build", "make"))
            {
                if (ExtractURL(trimmed) is Uri url)
                    return new Intent.ShortcutCreateRSS(lower.Contains("macstories") ? "MacStories RSS" : "RSS Feed Reader",
                        url, ExtractLimit(lower) ?? 5);
                if (lower.Contains("macstories") && lower.Contains("rss"))
                    return new Intent.ShortcutCreateRSS("MacStories RSS", new Uri("https://www.macstories.net/feed/"), ExtractLimit(lower) ?? 5);
            }
        }

        // 2. Photo editing
        if (Has(lower, "photo", "image", "online editor", "overexpos", "layer"))
        {
            if (ExtractFilePath(trimmed) is string path && Has(lower, "edit", "open", "photo", "image"))
                return new Intent.PhotoOpen(path, Has(lower, "online editor", "photopea") ? new Uri("https://www.photopea.com") : null);
            if (Has(lower, "save photo", "save the photo", "export photo"))
                return new Intent.PhotoSave(ExtractSuffix(trimmed, " as ", " named "));
            if (Has(lower, "verify photo", "reopen photo", "inspect photo")) return new Intent.PhotoVerify();
            if (Has(lower, "overexpos", "too bright", "darken photo", "darken the photo", "reduce exposure"))
                return new Intent.PhotoRefineOverexposure();
            if (Has(lower, "brighten photo", "brighten the photo", "apply curves", "add curves layer")) return new Intent.PhotoBrighten();
            if (lower.StartsWith("hide layer ", StringComparison.Ordinal))
                return new Intent.PhotoSetLayerVisibility(trimmed["hide layer ".Length..].Trim(), false);
            if (lower.StartsWith("show layer ", StringComparison.Ordinal))
                return new Intent.PhotoSetLayerVisibility(trimmed["show layer ".Length..].Trim(), true);
        }

        // 3. Shader iteration
        if (Has(lower, "shader", "rotate across", "two-by-two grid", "2x2 grid", "reds and blues"))
        {
            if (lower.Contains("open the shader") || lower is "open shader" or "open shader tool") return new Intent.ShaderOpen();
            if (Has(lower, "save shader", "save the shader")) return new Intent.ShaderSave(ExtractSuffix(trimmed, " as ", " named "));
            if (Has(lower, "verify shader", "inspect shader")) return new Intent.ShaderVerify();
            if (Has(lower, "reds and blues", "red and blue")) return new Intent.ShaderPalette(Airglide.ShaderPalette.RedsAndBlues);
            if (lower.Contains("warm") && lower.Contains("shader")) return new Intent.ShaderPalette(Airglide.ShaderPalette.Warm);
            if (lower.Contains("cool") && lower.Contains("shader")) return new Intent.ShaderPalette(Airglide.ShaderPalette.Cool);
            if (lower.Contains("rotate across") || (lower.Contains("rotate") && lower.Contains("axes")))
                return new Intent.ShaderAxes(new[] { ShaderAxis.X, ShaderAxis.Y, ShaderAxis.Z });
            if (Has(lower, "two-by-two", "2x2", "two by two")) return new Intent.ShaderGrid(2, 2);
            if (ExtractGridDimensions(lower) is var (c, r)) return new Intent.ShaderGrid(c, r);
        }

        // 4. Vector clock and timed repeated edits
        if (Has(lower, "clock", "square document", "make a square", "fine ticks", "seconds hand"))
        {
            if (lower.Contains("square") && Has(lower, "document", "make a square", "new square"))
                return new Intent.VectorNewSquare(ExtractFirstPositiveNumber(lower));
            // Whisper drops the article: "Draw clock."
            if (Regex.IsMatch(lower, @"\bdraw\s+(?:(?:an?|the)\s+)?(?:analog(?:ue)?\s+)?clock\b", RegexOptions.CultureInvariant)) return new Intent.VectorDrawClock();
            if (Has(lower, "fine ticks", "add ticks")) return new Intent.VectorAddFineTicks();
            if (Has(lower, "move the seconds hand", "move seconds hand"))
                return new Intent.VectorMoveSecondsHand(ExtractFirstPositiveNumber(lower) is double steps ? (int)Math.Min(steps, 1000) : 9);
            if (Has(lower, "save clock", "save the clock", "save vector"))
                return new Intent.VectorSave(ExtractSuffix(trimmed, " as ", " named "));
            if (Has(lower, "reopen clock", "verify clock", "inspect clock")) return new Intent.VectorVerify();
            if (Has(lower, "set clock", "clock to") && ExtractClockTime(lower) is var (h, m, s))
                return new Intent.VectorSetTime(h, m, s);
        }
        if (Has(lower, "make that the current time", "set to current time", "set it to the current time"))
            return new Intent.VectorSetTime(null, null, null);

        // 5. Undo routed to active non-movie domain when applicable
        if (isUndoWithRejection && activeDomain is EditingDomain domain && domain != EditingDomain.Movie) return new Intent.UndoActive();

        // 6. Movie edits
        var edits = Edit.ParseSequence(trimmed, lastMovieAdjustment);
        return edits.Count > 0 ? new Intent.MovieEdits(edits) : null;
    }

    /// The first file path in a request: quoted, with a drive letter, on a share, or rooted with a slash.
    static string? ExtractFilePath(string text)
    {
        var quoted = Regex.Match(text, "[\"“]((?:[A-Za-z]:[\\\\/]|\\\\\\\\|/)[^\"”]+)[\"”]");
        if (quoted.Success) return quoted.Groups[1].Value.Trim();
        var match = Regex.Match(text, "((?:[A-Za-z]:[\\\\/]|\\\\\\\\|/)[^\\s\"']+)");
        return match.Success ? match.Groups[1].Value.Trim('.', ',', ';', '!', '?', '"', '\'') : null;
    }

    static Uri? ExtractURL(string text)
    {
        var match = Regex.Match(text, "https?://[^\\s\"'>]+");
        return match.Success && Uri.TryCreate(match.Value.Trim('.', ',', ';', '!', '?'), UriKind.Absolute, out var url) ? url : null;
    }

    static string? ExtractSuffix(string text, params string[] markers)
    {
        string lower = text.ToLowerInvariant();
        foreach (string marker in markers)
        {
            int at = lower.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0 || lower.Length != text.Length) continue;
            string value = text[(at + marker.Length)..];
            int start = 0, end = value.Length;
            while (start < end && (char.IsWhiteSpace(value[start]) || char.IsPunctuation(value[start]))) start++;
            while (end > start && (char.IsWhiteSpace(value[end - 1]) || char.IsPunctuation(value[end - 1]))) end--;
            if (end > start) return value[start..end];
        }
        return null;
    }

    static (int, int)? ExtractGridDimensions(string lower)
    {
        var match = Regex.Match(lower, @"([0-9])\s*(?:x|by)\s*([0-9])");
        return match.Success ? (match.Groups[1].Value[0] - '0', match.Groups[2].Value[0] - '0') : null;
    }

    static double? ExtractFirstPositiveNumber(string lower)
    {
        var match = Regex.Match(lower, @"\b([0-9]+(?:\.[0-9]+)?)\b");
        return match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) &&
            value > 0 ? value : null;
    }

    static int? ExtractLimit(string lower)
    {
        var match = Regex.Match(lower, @"\b(?:latest|top|last)\s+([0-9]+)\b");
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int limit) ? limit : null;
    }

    static (int, int, int?)? ExtractClockTime(string lower) =>
        SpokenTime.First(lower) is { } time ? (time.Hour, time.Minute, time.Second) : null;
}

/// A clock time the way speech recognizers write one. Neither Whisper nor Windows speech reliably writes
/// the colon: "10:10", "10.10", "10/10", "10 10", "1010", "10.10 p.m." and "ten ten" all count. Digits without a
/// separator, such as "905", count only when they make a valid time.
static class SpokenTime
{
    const string Half = @"(?:\s*([ap])\.?\s?m\.?)?";
    const string Separated = @"([0-9]{1,2})[:./\s]([0-9]{2})(?:[:.]([0-9]{2}))?(?![0-9])" + Half;
    const string Joined = @"([0-9]{1,2})([0-9]{2})(?![0-9])" + Half;

    /// The first time in the text: digits with or without a separator, then number words.
    public static (int Hour, int Minute, int? Second)? First(string text)
    {
        string lower = text.ToLowerInvariant();
        var match = Regex.Match(lower, @"\b" + Separated, RegexOptions.CultureInvariant);
        if (match.Success && Valid(match, 3, 4) is { } separated) return separated;
        var joined = Regex.Match(lower, @"\b" + Joined, RegexOptions.CultureInvariant);
        if (joined.Success && Valid(joined, null, 3) is { } together) return together;
        return Spoken(lower);
    }

    /// Text that holds one time written in digits and nothing else, such as "10.30", "1030" or "10:30 p.m.".
    public static (int Hour, int Minute, int? Second)? Digits(string text)
    {
        string lower = text.ToLowerInvariant().Trim();
        var match = Regex.Match(lower, "^" + Separated + "$", RegexOptions.CultureInvariant);
        if (match.Success) return Valid(match, 3, 4);
        var joined = Regex.Match(lower, "^" + Joined + "$", RegexOptions.CultureInvariant);
        return joined.Success ? Valid(joined, null, 3) : null;
    }

    static (int, int, int?)? Valid(Match match, int? secondAt, int halfAt)
    {
        static int Int(Group group) => int.Parse(group.Value, CultureInfo.InvariantCulture);
        int hour = Int(match.Groups[1]), minute = Int(match.Groups[2]);
        int? second = secondAt is int at && match.Groups[at].Success ? Int(match.Groups[at]) : null;
        string half = match.Groups[halfAt].Value;
        if (half.Length > 0)
        {
            if (hour is < 1 or > 12) return null;
            hour = half == "p" ? hour % 12 + 12 : hour % 12;
        }
        return hour is >= 0 and <= 23 && minute is >= 0 and <= 59 && second is null or (>= 0 and <= 59)
            ? (hour, minute, second) : null;
    }

    static readonly string[] hourWords = { "twelve", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven" };
    static readonly Dictionary<string, int> minuteWords = new()
    {
        ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9,
        ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14, ["fifteen"] = 15, ["sixteen"] = 16,
        ["seventeen"] = 17, ["eighteen"] = 18, ["nineteen"] = 19, ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50
    };

    // "ten ten", "ten oh five", "eleven forty-five", "seven o'clock".
    static (int, int, int?)? Spoken(string lower)
    {
        var words = Regex.Split(lower.Replace('-', ' '), @"[^a-z']+", RegexOptions.CultureInvariant).Where(word => word.Length > 0).ToArray();
        for (int i = 0; i + 1 < words.Length; i++)
        {
            int hour = Array.IndexOf(hourWords, words[i]);
            if (hour < 0) continue;
            if (words[i + 1] is "o'clock" or "oclock") return (hour, 0, null);
            if (words[i + 1] is "oh" or "o" && i + 2 < words.Length && minuteWords.TryGetValue(words[i + 2], out int single) && single < 10)
                return (hour, single, null);
            if (!minuteWords.TryGetValue(words[i + 1], out int minute) || minute < 10) continue;
            if (minute >= 20 && i + 2 < words.Length && minuteWords.TryGetValue(words[i + 2], out int unit) && unit < 10) minute += unit;
            return (hour, minute, null);
        }
        return null;
    }
}
