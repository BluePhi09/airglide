using System.Globalization;

namespace Airglide;

/// Reads what is selected in the app the person is working in.
interface SelectionSource
{
    Task<string> SelectedText(CancellationToken token);
}

/// Tab-separated text keeps commas in names and subjects intact. Every row is parsed
/// before any of the current data is replaced.
sealed partial class SelectionImport
{
    // Charting the selection reads only what the person selected and draws Airglide's own chart, so the ways people
    // say it, and "chart select a table", which is how Whisper hears "chart selected table", are the command itself.
    public static readonly SelectionImport Chart = new("chart selected table",
        "chart select a table", "chart the selected table", "chart selection", "chart the selection", "chart this table");
    public static readonly SelectionImport Contacts = new("use selected contacts");
    public static readonly SelectionImport Calendar = new("use selected calendar");
    public static readonly SelectionImport Recipe = new("use selected recipe");
    public static readonly SelectionImport Inbox = new("use selected inbox");
    public static readonly SelectionImport Analytics = new("use selected analytics");
    public static readonly IReadOnlyList<SelectionImport> AllCases =
        new[] { Chart, Contacts, Calendar, Recipe, Inbox, Analytics };

    public string RawValue { get; }
    /// Every phrase the offline grammar reads as this import, word for word, the raw value first.
    public IReadOnlyList<string> Forms { get; }
    SelectionImport(string rawValue, params string[] forms)
    {
        RawValue = rawValue;
        Forms = forms.Prepend(rawValue).ToArray();
    }
    public override string ToString() => RawValue;

    /// The import a phrase names exactly, by any of its forms, if any.
    public static SelectionImport? From(string rawValue) => AllCases.FirstOrDefault(item => item.Forms.Contains(rawValue));

    public static bool IsEmail(string value) =>
        Regex.IsMatch(value, @"\A[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\z", RegexOptions.CultureInvariant);

    /// A selection is usable when it holds between 1 and 200,000 characters.
    public static string Verify(string selection)
    {
        if (selection.Length is < 1 or > 200_000)
            throw new UserIssue("Select between 1 and 200,000 characters in an editable document.");
        return selection;
    }

    /// Loads the selected rows into the conversation's local data. A chart is handed to
    /// the caller as a bar step, so that it is drawn by the same tool as any other chart.
    /// Its rows may be split by tabs, commas or spaces and may have a heading.
    public async Task<string> Load(string text, ProductivityTools tools, Func<Step, Task<string>> chart)
    {
        var rows = text.Split(new[] { '\n', '\r', '\u000B', '\u000C', '\u0085', (char)0x2028, (char)0x2029 },
                StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t').Select(cell => cell.Trim()).ToArray()).ToArray();
        if (rows.Length == 0) throw new UserIssue("Select some text first.");

        if (this == Recipe)
        {
            tools.ConfigureRecipe("Selected recipe", text);
            return Wording.RecipeRead;
        }
        if (this == Chart) return await chart(ChartText.Table(text));
        if (this == Contacts)
        {
            tools.ConfigureContacts(rows.Select(row =>
                row.Length == 2 && row[0].Length > 0 && IsEmail(row[1])
                    ? new MailContact(row[0], row[1], null)
                    : throw new UserIssue("Use one name and email address per row, separated by a tab.")).ToArray());
        }
        else if (this == Calendar)
        {
            tools.ConfigureCalendar(rows.Select(row =>
            {
                Match? time = row.Length == 4 ? Regex.Match(row[2], @"\A([0-9]{1,2}):([0-9]{2})\z") : null;
                if (time is { Success: true } && row[0].Length > 0 && WeekdayColumn.Parse(row[1]) is WeekdayColumn day &&
                    Whole(time.Groups[1].Value) is int hour and < 24 && Whole(time.Groups[2].Value) is int minute and < 60 &&
                    Whole(row[3]) is int duration && duration >= 1 && duration <= 1440 - hour * 60 - minute)
                    return new CalendarEventItem(NewID(), row[0], day, hour * 60 + minute, duration, "", Array.Empty<string>(), "");
                throw new UserIssue("Use title, weekday, HH:mm and duration in minutes separated by tabs.");
            }).ToArray());
        }
        else if (this == Inbox)
        {
            tools.ConfigureInbox(rows.Select(row =>
            {
                if (row.Length != 5 || !IsEmail(row[1]) || Whole(row[4]) is not (int score and >= 0 and <= 100))
                    throw new UserIssue("Use sender, email, subject, body and priority (0–100) separated by tabs.");
                var links = row[3].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .Where(word => SecureLink(word) is { UserInfo.Length: 0 }).ToArray();
                var snippet = new StringInfo(row[3]);
                string preview = snippet.LengthInTextElements == 0 ? "" : snippet.SubstringByTextElements(0, Math.Min(160, snippet.LengthInTextElements));
                return new InboxMessage(NewID(), row[0], row[1], row[2], preview, row[3], links,
                    true, false, score);
            }).ToArray());
        }
        else
        {
            tools.ConfigureAnalytics(rows.Select(row =>
                row.Length == 4 && DateOnly.TryParseExact(row[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
                row[1].Length > 0 && Whole(row[2]) is int impressions and >= 0 && SecureLink(row[3]) != null
                    ? new AnalyticsRow(NewID(), row[0], row[1], impressions, row[3])
                    : throw new UserIssue("Use YYYY-MM-DD, title, impressions and HTTPS link separated by tabs.")).ToArray());
        }
        return this == Contacts ? Wording.RowsRead(rows.Length, "contact", "contacts")
            : this == Calendar ? Wording.RowsRead(rows.Length, "event", "events")
            : this == Inbox ? Wording.RowsRead(rows.Length, "email", "emails")
            : Wording.RowsRead(rows.Length, "row", "rows");
    }

    static string NewID() => Guid.NewGuid().ToString().ToUpperInvariant();

    static int? Whole(string text) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value) ? value : null;

    static Uri? SecureLink(string text) =>
        text.StartsWith("https://", StringComparison.Ordinal) && Uri.TryCreate(text, UriKind.Absolute, out var url) &&
        url.Host.Length > 0 ? url : null;
}
