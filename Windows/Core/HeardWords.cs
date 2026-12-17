using System.Globalization;

namespace Airglide;

/// The words the recognizer wrote for one spoken request. The bar keeps them with the outcome of that request,
/// its reply, review or failure, until the next request replaces them, so a person can see whether Airglide
/// misheard and tell a new failure from the last one.
sealed record HeardWords(string Words, DateTimeOffset At, int Request)
{
    /// Longer words are cut here on the bar. A request is rarely this long.
    public const int Longest = 200;

    /// How Airglide read the words when it read them another way, as “in Calculator” for “and Calculator”.
    public string? Reading { get; init; }
    /// The assistant whose task the words started, or nothing when they started none.
    public Guid? Worker { get; init; }

    /// The words as heard and the reading used, without the time, as a screen reader says them. A click pressed
    /// by its label as heard keeps the heard words as its task's title; that title is given here and no reading is shown.
    public string Text(string? title = null)
    {
        string text = $"Heard “{Cut(Words)}”";
        if (Reading is { } reading && reading != Words && (Worker == null || title == null || title == reading))
            text += $" · read as “{Cut(reading)}”";
        return text;
    }

    /// The line the bar shows. The time it was heard tells two identical failures in a row apart.
    public string Line(string? title = null, CultureInfo? culture = null) =>
        Text(title) + " · " + At.ToString("T", culture ?? CultureInfo.CurrentCulture);

    static string Cut(string words)
    {
        words = words.Trim();
        return words.Length <= Longest ? words : words[..(Longest - 1)].TrimEnd() + "…";
    }
}

/// A short plain-text note of what Airglide did last, for a bug report from someone who cannot take a screenshot.
/// It names the model by its kind, ID and host only, never a key, a path or a query.
static class StatusNote
{
    public static string Text(string version, string windows, Profile? model, HeardWords? heard, string status, string? reply,
        DateTimeOffset now)
    {
        var lines = new List<string> { $"Airglide {version} for Windows", $"Windows {windows}", "Model: " + Model(model) };
        if (heard != null) lines.Add(heard.Text());
        if (status.Trim().Length > 0) lines.Add("Status: " + Short(status));
        if (reply is { } text && text.Trim().Length > 0) lines.Add("Reply: " + Short(text));
        lines.Add("Time: " + now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
        return string.Join(Environment.NewLine, lines);
    }

    static string Model(Profile? model)
    {
        if (model == null || ReferenceEquals(model, Profile.Offline) || model.Kind == Profile.Demo) return "none, local commands only";
        var parts = new List<string> { Profile.DisplayName(model.Kind) };
        if (model.Model.Trim().Length > 0) parts.Add(model.Model.Trim());
        if (Uri.TryCreate(model.Endpoint.Trim().Replace("{model}", "model"), UriKind.Absolute, out var url) && url.Host.Length > 0)
            parts.Add(url.IsDefaultPort ? url.Host : $"{url.Host}:{url.Port}");
        return string.Join(" · ", parts);
    }

    static string Short(string text)
    {
        text = Regex.Replace(text.Trim(), @"\s+", " ");
        return text.Length <= 300 ? text : text[..299].TrimEnd() + "…";
    }
}
