using System.Globalization;

namespace Airglide;

/// The platform-neutral half of the local tools: the planner contract, the spoken
/// grammar, chart data and the files each result leaves behind. Tools.cs beside
/// the project opens the windows.
partial class Tools
{
    public const string Instructions = $$"""
    You operate Windows apps. Choose ONE action based on the latest user request.
    Output only one JSON object matching one of the examples. Replace example content with user data.
    Bar chart: {"action":"bar","title":"Visitors","labels":["Mon","Tue"],"values":[40,90]}
    Pie chart: {"action":"pie","title":"Visits","labels":["North","South"],"values":[80,20]}
    Donut chart: {"action":"donut","title":"Visits","labels":["North","South"],"values":[80,20]}
    For a chart revision preserve the title, labels and values unless the user changes them.
    Write or summarize in Notepad: {"action":"document","title":"Title","text":"Actual complete prose for the requested document."}
    Use previous data for follow-ups. Include only supplied facts. Omit invented dates, signatures, placeholders and markdown.
    Show files or folder in File Explorer: {"action":"reveal"}
    Use Calculator: {"action":"calculate","text":"45*9"} (digits and + - * / only, no equals).
    {{Shortcut.Contract}}
    To answer a question: {"action":"answer","text":"Short reply"}
    """;

    /// The chart actions, and every local tool action a model may return.
    public static readonly string[] Charts = { "bar", "pie", "donut" };
    public static readonly string[] Actions = Charts.Concat(new[] { "document", "reveal", "calculate", "answer" }).ToArray();

    /// What the bar says while a tool runs.
    public static string Progress(string action) => action switch
    {
        "bar" or "pie" or "donut" => "Drawing chart",
        "document" or "summary" => "Writing in Notepad",
        "reveal" => "Opening files in File Explorer",
        "calculate" => "Entering calculation",
        _ => "Answering"
    };

    public static string Downloads => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// Tests point this at a scratch folder.
    public static string? OutputFolder { get; set; }

    /// The folders "show my files" looks in: the output folder, and the Airglide folder in the person's profile
    /// that holds movie exports, clocks and drafts. With the output pointed at a scratch folder, only that one.
    public static IEnumerable<string> SavedFolders() => OutputFolder is { } scratch ? new[] { scratch } : new[]
    {
        Path.Combine(Downloads, "Airglide"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Airglide"),
        ProductivityTools.DefaultFolder
    };

    /// The file a reveal step shows, the newest of the kind it names, and what to say; or no file and why.
    public static (string? File, string Message) Reveal(Step step, IEnumerable<string>? folders = null)
    {
        var kind = SavedFiles.Kind(step.Text);
        return kind.Newest(folders ?? SavedFolders()) is { } file ? (file, kind.Shown) : (null, kind.None);
    }

    /// Where charts, notes, captures and drawings are saved.
    public static string AirglideOutputFolder()
    {
        string directory = OutputFolder ?? Path.Combine(Downloads, "Airglide");
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// The few requests that run without a model, as on the Mac: a note with its words, files in
    /// File Explorer, a chart type change, and plain arithmetic. A new chart whose labels and numbers
    /// are all in the request is drawn too. Everything else goes to the model.
    public static Step? Direct(string words)
    {
        var note = Regex.Match(words, @"(?i)^(?:please )?write a note (?:saying|that says) +", RegexOptions.CultureInvariant);
        if (note.Success) return new("document", Title: "Notes", Text: words[note.Length..]);
        string request = words.ToLowerInvariant().Trim('.', '!', '?', ' ');
        // "Show my files" shows the newest file of all, "show my diagrams" the newest diagram.
        if (SavedFiles.Spoken(request) is { } saved) return saved == SavedFiles.Files ? new("reveal") : new("reveal", Text: saved.Name);
        switch (request)
        {
            case "make it a pie chart": case "change it to a pie chart":
                return new("pie");
            case "make it a donut chart": case "change it to a donut chart":
                return new("donut");
            case "make it a bar chart": case "change it to a bar chart":
                return new("bar");
        }
        string expression = (request.StartsWith("calculate ", StringComparison.Ordinal) ? request[10..] : request).Replace(" ", "");
        if (IsExpression(expression)) return new("calculate", Text: expression);
        // The same sum as it is said: "add 2 and 2", "84 times 36", "open Calculator and add 2 and 2".
        if (SpokenSum.Expression(request) is { } sum) return new("calculate", Text: sum);
        return ChartText.Spoken(words);
    }

    static bool IsExpression(string expression) =>
        expression.Length <= 32 && Regex.IsMatch(expression, @"\A[0-9]+([+*/-][0-9]+)+\z", RegexOptions.CultureInvariant);

    /// Removes spaces and accepts only whole numbers joined by + - * /.
    public static string Expression(string text)
    {
        string expression = text.Replace(" ", "");
        if (!IsExpression(expression)) throw new UserIssue("Use whole numbers and +, −, × or ÷.");
        return expression;
    }

    /// The value of whole-number arithmetic, as the Mac prints it.
    public static string Calculate(string expression) => Calculator.Format(Calculator.Value(Expression(expression)));

    /// Fills in whatever a chart request leaves out from the chart before it.
    public static Step Data(Step step, Step? prior)
    {
        var chart = new ChartData(step, prior == null ? null : new ChartData(prior, null));
        return step with { Title = chart.Title, Labels = chart.Labels, Values = chart.Values };
    }

    public string Context { get; private set; } = "";
    string? folder;
    ChartData? lastChart;
    (string Url, string Hash)? chartFile;
    public DraftTransfer? LastChartDraft { get; private set; }
    public Step? LastOutput { get; private set; }

    /// The folder this conversation saves into, once it has saved something.
    public string? Folder => folder;
    public ChartData? LastChart => lastChart;
    public string? ChartFile => chartFile?.Url;

    public Tools Fork()
    {
        var copy = (Tools)MemberwiseClone();
        copy.LastChartDraft = null;
        Forked(copy);
        return copy;
    }

    partial void Forked(Tools copy);

    /// Saves an unsent email with the last chart inline. Nothing is sent.
    public DraftTransfer DraftChart(string recipient)
    {
        if (chartFile is not var (url, hash) || lastChart == null || folder == null || !File.Exists(url) ||
            VisualGeometry.Sha256Hex(File.ReadAllBytes(url)) != hash)
            throw new UserIssue("Create a chart first, or render it again if the file changed.");
        var draft = MailDraftBuilder.WriteUnsentDraft(recipient, lastChart.Title, "Here is the chart for review.",
            url, "image/png", true, new HashSet<string>(), folder);
        if (draft.AttachmentSHA256 != hash)
        {
            try { File.Delete(draft.DraftURL); } catch (IOException) { }
            throw new UserIssue("Chart changed. Render it again.");
        }
        LastChartDraft = draft;
        return draft;
    }

    /// The chart a request describes, completed from the previous chart. Nothing changes yet.
    public ChartData Chart(Step command) => new(command, lastChart);

    /// What the bar says about a chart about to be kept: the same title and numbers in another kind of chart are a
    /// change of that chart, anything else a chart opened in Airglide.
    public string Shown(ChartData chart) =>
        lastChart is { } before && before.Action != chart.Action && before.Title == chart.Title &&
        before.Labels.SequenceEqual(chart.Labels) && before.Values.SequenceEqual(chart.Values)
            ? $"Changed {chart.Title} to a {chart.Action} chart" : $"Opened {chart.Title} in Airglide";

    /// Saves a rendered chart and makes it the one that revisions and drafts refer to.
    public string KeepChart(Step command, ChartData chart, byte[] png)
    {
        string url = Save(png, command.Action switch { "bar" => "Bar chart", "pie" => "Pie chart", _ => "Donut chart" }, "png");
        lastChart = chart;
        chartFile = (url, VisualGeometry.Sha256Hex(png));
        LastChartDraft = null;
        LastOutput = command with { Title = chart.Title, Labels = chart.Labels, Values = chart.Values };
        Context = Json.Encode(chart);
        return url;
    }

    /// Saves a note as UTF-8 text and returns its title and file.
    public (string Title, string Url) KeepDocument(Step command)
    {
        if (string.IsNullOrEmpty(command.Text)) throw new UserIssue("No document text received.");
        string title = Prefix(command.Title ?? "Notes", 80);
        string url = Save(new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(title + "\r\n\r\n" +
            command.Text.ReplaceLineEndings("\r\n"))).ToArray(), "Notes", "txt");
        LastOutput = command with { Title = title };
        Context = Prefix(title + "\n" + command.Text, 1800);
        return (title, url);
    }

    /// Checks a calculation and remembers it. Returns the expression and the answer line.
    public (string Expression, string Result) KeepCalculation(Step command)
    {
        string expression = Expression(command.Text ?? "");
        string result = Calculator.Evaluate(expression);
        Context = expression;
        LastOutput = null;
        return (expression, result);
    }

    public string KeepAnswer(Step command)
    {
        LastOutput = command;
        return string.IsNullOrEmpty(command.Text) ? "Try a chart, a document or a calculation." : command.Text;
    }

    /// The last chart as a note: the leader, the total and every row.
    public Step Summary()
    {
        if (lastChart == null) throw new UserIssue("Make a chart first.");
        var (labels, values) = (lastChart.Labels, lastChart.Values);
        int high = Array.IndexOf(values, values.Max());
        return new("document", Title: lastChart.Title,
            Text: $"{labels[high]} leads at {ChartData.Number(values[high])}. Total: {ChartData.Number(values.Sum())}.\n\n" +
                string.Join("\n", labels.Zip(values, (label, value) => $"{label}    {ChartData.Number(value)}")));
    }

    public string RevealFolder() => folder ?? throw new UserIssue("Create a chart or document first.");

    string Save(byte[] bytes, string name, string ext)
    {
        if (folder == null)
        {
            string directory = Path.Combine(AirglideOutputFolder(), "Airglide " + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(directory);
            folder = directory;
        }
        string url = Path.Combine(folder, $"{name} {Guid.NewGuid().ToString("N")[..4]}.{ext}");
        using var file = new FileStream(url, FileMode.CreateNew, FileAccess.Write);
        file.Write(bytes);
        return url;
    }

    static string Prefix(string text, int count) => Characters.Prefix(text, count);
}
