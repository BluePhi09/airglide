namespace Airglide;

/// The files Airglide saves, by the kind a person asks for. "Show my files" selects the newest of
/// them in File Explorer, "show my diagrams" the newest diagram, and each kind says plainly when
/// there is none yet.
sealed record SavedFiles(string Name, string Shown, string None, Func<string, bool> Matches)
{
    // What the tools write: chart pictures and notes, diagram and capture pictures, clocks and other
    // vector documents, unsent messages, movie exports and recordings, reports and calendar exports.
    static readonly string[] userFacing =
        { ".png", ".jpg", ".svg", ".txt", ".rtf", ".csv", ".eml", ".mp4", ".avi", ".ics", ".excalidraw", ".glsl" };

    static bool Named(string file, string prefix, params string[] extensions) =>
        Path.GetFileName(file).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

    static bool Extension(string file, params string[] extensions) =>
        extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

    public static readonly SavedFiles Files = new("files", "Here are your files",
        "Create a chart, document, diagram or clock first.", file => Extension(file, userFacing));
    public static readonly SavedFiles Last = Files with { Name = "last file", Shown = "Here is your last file" };
    public static readonly SavedFiles Charts = new("charts", "Here are your charts", "No charts yet. Ask for a chart to start one.",
        file => Named(file, "Bar chart ", ".png") || Named(file, "Pie chart ", ".png") || Named(file, "Donut chart ", ".png"));
    public static readonly SavedFiles Notes = new("notes", "Here are your notes",
        "No notes yet. Say “write a note saying Hello” to start one.",
        file => Extension(file, ".txt", ".rtf", ".csv") && !Named(file, "draft-", ".rtf"));
    public static readonly SavedFiles Diagrams = new("diagrams", "Here are your diagrams",
        "No diagrams yet. Say “draw what we talk about” to start one.", file => Named(file, "Live-Diagram-", ".png", ".excalidraw"));
    public static readonly SavedFiles Clocks = new("clocks", "Here are your clocks",
        "No clocks yet. Say “draw a clock”, then “save the clock”.",
        file => Extension(file, ".svg") && !Named(file, "Portrait-", ".svg") ||
            Path.GetFileName(file).Contains("clock", StringComparison.OrdinalIgnoreCase) && Extension(file, ".png", ".svg"));
    public static readonly SavedFiles Drafts = new("email drafts", "Here are your email drafts",
        "No email drafts yet. After a chart, say “draft the chart for” and an email address.", file => Extension(file, ".eml"));
    public static readonly SavedFiles Movies = new("movie exports", "Here are your movie exports",
        "No movie exports yet. In the movie editor, say “export this as” and a name.", file => Extension(file, ".mp4"));
    public static readonly SavedFiles Captures = new("captures", "Here are your captures",
        "No captures yet. Say “take a screenshot of this chart” to make one.",
        file => Named(file, "Region-Capture-", ".png") || Named(file, "Region-Clip-", ".avi"));

    public static readonly IReadOnlyList<SavedFiles> AllCases =
        new[] { Files, Last, Charts, Notes, Diagrams, Clocks, Drafts, Movies, Captures };

    public override string ToString() => Name;

    // The words for each kind, as people say them and Whisper writes them, singular or plural.
    static readonly Dictionary<string, SavedFiles> words = new[]
    {
        ("chart", Charts), ("graph", Charts), ("bar chart", Charts), ("pie chart", Charts), ("donut chart", Charts),
        ("note", Notes), ("document", Notes), ("diagram", Diagrams), ("drawing", Diagrams), ("clock", Clocks),
        ("draft", Drafts), ("email", Drafts), ("e-mail", Drafts), ("email draft", Drafts), ("e-mail draft", Drafts),
        ("mail draft", Drafts), ("movie", Movies), ("export", Movies), ("video", Movies), ("movie export", Movies),
        ("capture", Captures), ("screenshot", Captures), ("recording", Captures)
    }.SelectMany(item => new[] { (item.Item1, item.Item2), (item.Item1 + "s", item.Item2) })
        .Append(("files", Files)).Append(("file", Last)).ToDictionary(item => item.Item1, item => item.Item2);

    static readonly Regex spoken = new(
        @"^(?:please )?(?:(?:can|could|would) you (?:please )?)?(?:show(?<me> me)?|open(?: up)?|bring up|pull up|find|where(?:'s|’s| is| are))" +
        @"(?<whose> (?:my|the|that|this|our))?(?: (?<last>last|latest|newest|most recent|recent))?(?<saved> saved)? (?<what>[\p{L} -]+?)" +
        @"(?: (?:please|for me))?(?: in (?:file )?explorer)?$", RegexOptions.CultureInvariant);

    /// The kind of saved file a request names: "show my files", "show me the draft", "open my last chart",
    /// "where is that diagram", "show the last file". A file in the singular is the newest of all. The words
    /// say whose or which, so "open notes" stays a request for an app. The request is lowercase without closing
    /// punctuation. Whether an app of exactly that name comes first is the caller's to say.
    public static SavedFiles? Spoken(string request)
    {
        if (request is "show in explorer" or "show in file explorer") return Files;
        if (spoken.Match(request) is not { Success: true } match ||
            !(match.Groups["me"].Success || match.Groups["whose"].Success || match.Groups["last"].Success || match.Groups["saved"].Success))
            return null;
        var kind = words.GetValueOrDefault(match.Groups["what"].Value);
        return kind == Files && match.Groups["last"].Success ? Last : kind;
    }

    /// The kind a reveal step names, as Direct writes it into the step's text. A reveal without one shows all files.
    public static SavedFiles Kind(string? name) => AllCases.FirstOrDefault(kind => kind.Name == name) ?? Files;

    /// The newest file of this kind in the folders, by when it was last written, or nothing. The search goes
    /// three folders deep and skips hidden and half-written files.
    public string? Newest(IEnumerable<string> folders)
    {
        string? newest = null;
        var latest = DateTime.MinValue;
        foreach (string file in folders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).SelectMany(folder => Under(folder, 3)))
        {
            string name = Path.GetFileName(file);
            if (name.StartsWith('.') || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || !Matches(file)) continue;
            DateTime written;
            try { written = File.GetLastWriteTimeUtc(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            if (written > latest || written == latest && newest != null && string.CompareOrdinal(file, newest) > 0)
                (newest, latest) = (file, written);
        }
        return newest;
    }

    static IEnumerable<string> Under(string folder, int depth)
    {
        string[] files, folders;
        try
        {
            files = Directory.GetFiles(folder);
            folders = depth > 0 ? Directory.GetDirectories(folder) : Array.Empty<string>();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        foreach (string file in files) yield return file;
        foreach (string inner in folders)
            if (!Path.GetFileName(inner).StartsWith('.'))
                foreach (string file in Under(inner, depth - 1)) yield return file;
    }
}
