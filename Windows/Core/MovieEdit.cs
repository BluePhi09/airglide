using System.Globalization;

namespace Airglide;

enum Adjustment { Zoom, Saturation, Exposure, Volume }

/// The range, unit and spoken name of each inspector control.
static class Adjustments
{
    public static readonly Adjustment[] AllCases = { Adjustment.Zoom, Adjustment.Saturation, Adjustment.Exposure, Adjustment.Volume };

    public static string RawValue(Adjustment setting) => setting switch
    {
        Adjustment.Zoom => "zoom", Adjustment.Saturation => "saturation", Adjustment.Exposure => "exposure", _ => "volume"
    };

    public static Adjustment? Named(string rawValue)
    {
        foreach (var setting in AllCases) if (RawValue(setting) == rawValue) return setting;
        return null;
    }

    public static (double LowerBound, double UpperBound) Range(Adjustment setting) => setting switch
    {
        Adjustment.Zoom => (100, 400), Adjustment.Saturation => (0, 300), Adjustment.Exposure => (-3, 3), _ => (-60, 12)
    };

    public static string Unit(Adjustment setting) => setting switch
    {
        Adjustment.Zoom or Adjustment.Saturation => "%", Adjustment.Exposure => " EV", _ => " dB"
    };

    public static string Capitalized(Adjustment setting)
    {
        string name = RawValue(setting);
        return char.ToUpperInvariant(name[0]) + name[1..];
    }
}

/// One spoken or typed movie edit. An adjustment carries the control's name, so
/// `new Edit("zoom", 15, true)` and `Edit.Adjust(Adjustment.Zoom, 15, true)` are the same edit.
sealed record Edit(string Name, double Amount = 0, bool Relative = false, string Title = "Sequence")
{
    public static readonly Edit Open = new("open"), Cut = new("cut"), Undo = new("undo"), Play = new("play"),
        CancelExport = new("cancelExport"), VerifyExport = new("verifyExport");
    public static Edit Seek(double seconds) => new("seek", seconds);
    public static Edit Adjust(Adjustment key, double amount, bool relative) => new(Adjustments.RawValue(key), amount, relative);
    public static Edit Export(string title) => new("export", Title: title);

    /// The control an adjustment names. A follow-up parsed without context has none yet.
    public Adjustment? Control => Adjustments.Named(Name);
    public bool IsAdjustment => Name == "last" || Control != null;

    public static readonly Dictionary<string, (double min, double max, string unit)> Controls =
        Adjustments.AllCases.ToDictionary(Adjustments.RawValue,
            key => (Adjustments.Range(key).LowerBound, Adjustments.Range(key).UpperBound, Adjustments.Unit(key)));

    /// Parses without knowing the last adjustment. A follow-up such as "go ten more"
    /// is kept and resolved against the movie's last adjustment when it is applied.
    /// Without an editor to ask, a seek must name the playhead, so "go to page 4" stays a question for the model.
    public static Edit? Parse(string words)
    {
        if (Parse(words, null) is Edit edit)
            return edit.Name != "seek" || Regex.IsMatch(words, @"playhead|^\W*(seek|jump to) ", RegexOptions.IgnoreCase) ? edit : null;
        return Parse(words, Adjustment.Zoom) is { Control: not null } followUp ? followUp with { Name = "last" } : null;
    }

    public static Edit? Parse(string words, Adjustment? last)
    {
        var clauses = SplitClauses(words);
        if (clauses.Count > 1)
        {
            // Allow accessible undo phrased after a rejection clause, e.g. "No, I don't like that. Go back."
            if (IsUndoPhrase(NormalizeClause(clauses[^1]))) return Undo;
            // Allow "Let's export this and title it ... I Love Me": the pause is not part of the title.
            string spoken = words.Replace("...", " ").Replace("…", " ").Replace("—", " ");
            if (ParseExport(NormalizeClause(spoken)) is Edit combined) return combined;
        }
        return ParseSingleClause(words, last);
    }

    public static List<Edit> ParseSequence(string words, Adjustment? last)
    {
        var results = new List<Edit>();
        var runningLast = last;
        if (Parse(words, last) is Edit single)
        {
            // Check if a compound adjustment like "saturation 130 and exposure one" was spoken.
            string[] parts = words.Split(" and ");
            if (parts.Length > 1)
            {
                foreach (string part in parts)
                {
                    if (ParseSingleClause(part, runningLast) is not Edit edit) { results.Clear(); break; }
                    if (edit.Control is Adjustment key) runningLast = key;
                    results.Add(edit);
                }
                // "Export this and title it …" names one export, it does not ask for two.
                if (results.Count > 1 && results.Count(edit => edit.Name == "export") <= 1) return results;
            }
            // Several sentences that are each an edit are several edits, not one read across the pauses.
            var spoken = ParseClauses(words, last);
            return spoken.Count > 1 ? spoken : new() { single };
        }
        return ParseClauses(words, last);
    }

    static List<Edit> ParseClauses(string words, Adjustment? last)
    {
        var results = new List<Edit>();
        var clauses = SplitClauses(words);
        if (clauses.Count <= 1) return results;
        foreach (string clause in clauses)
        {
            if (ParseSingleClause(clause, last) is not Edit edit) continue;
            if (edit.Control is Adjustment key) last = key;
            results.Add(edit);
        }
        return results;
    }

    static List<string> SplitClauses(string words) =>
        words.Replace("...", ".").Replace("…", ".").Replace(";", ".").Replace("—", ".")
            .Split('.').Select(clause => clause.Trim()).Where(clause => clause.Length > 0).ToList();

    static string NormalizeClause(string words)
    {
        string s = Regex.Replace(words, "[,!?“”\"]", "");
        s = Regex.Replace(s, @"\b(um+|uh+|er+|hmm+)\b", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+", " ");
        int start = 0, end = s.Length;
        while (start < end && Edge(s[start])) start++;
        while (end > start && Edge(s[end - 1])) end--;
        return s[start..end].ToLowerInvariant();
        static bool Edge(char c) => char.IsWhiteSpace(c) || char.IsPunctuation(c);
    }

    static bool IsUndoPhrase(string s) =>
        s is "undo" or "go back" or "actually go back" or "undo that" or "revert" or "revert that";

    static readonly string[] exportTriggers =
    {
        "export this and title it ", "let's export this and title it ", "lets export this and title it ",
        "export and title it ", "export this as ", "let's export this as ", "lets export this as ",
        "retry export as ", "retry export titled ", "title it ", "export as "
    };

    static Edit? ParseExport(string s)
    {
        if (s is "cancel export" or "cancel the export" or "abort export" or "stop export" or "stop the export") return CancelExport;
        if (s is "verify export" or "reopen export" or "check export" or "inspect export" or "verify the export" or "reopen the export")
            return VerifyExport;
        foreach (string trigger in exportTriggers)
        {
            int at = s.IndexOf(trigger, StringComparison.Ordinal);
            if (at < 0) continue;
            string cleaned = SanitizeTitle(s[(at + trigger.Length)..].Trim());
            return Export(cleaned.Length == 0 ? "Sequence" : cleaned);
        }
        if (s.StartsWith("export", StringComparison.Ordinal) || s.StartsWith("let's export", StringComparison.Ordinal) ||
            s.StartsWith("lets export", StringComparison.Ordinal))
        {
            string name = "Sequence";
            foreach (string marker in new[] { " as ", " titled ", " named " })
            {
                int at = s.IndexOf(marker, StringComparison.Ordinal);
                if (at >= 0) { name = s[(at + marker.Length)..]; break; }
            }
            string cleaned = SanitizeTitle(name);
            return Export(cleaned.Length == 0 ? "Sequence" : cleaned);
        }
        return null;
    }

    /// Letters, digits, spaces, hyphens and underscores only, each word capitalized, 64 characters at most.
    public static string SanitizeTitle(string raw)
    {
        string stripped = Regex.Replace(raw, @"\.mp4", "", RegexOptions.IgnoreCase).Trim();
        string allowed = new(stripped.Where(c => char.IsLetter(c) || char.IsNumber(c) || c is ' ' or '-' or '_').ToArray());
        string collapsed = Regex.Replace(allowed, @"\s+", " ").Trim();
        if (collapsed.Length == 0) return "";
        string title = string.Join(" ", collapsed.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
        return title.Length > 64 ? title[..64] : title;
    }

    static bool Any(string[] tokens, params string[] words) => words.Any(tokens.Contains);

    static Edit? ParseSingleClause(string words, Adjustment? last)
    {
        string s = NormalizeClause(words);
        if (s.Length == 0) return null;
        string[] tokens = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (IsUndoPhrase(s)) return Undo;
        if (ParseExport(s) is Edit exportEdit)
            return Any(tokens, "don't", "don’t", "dont", "never", "not") ? null : exportEdit;
        if (Any(tokens, "stop", "don't", "don’t", "dont", "never", "not")) return null;
        if (s.EndsWith("open the editor", StringComparison.Ordinal) || s is "open editor" or "open video editor" or "open movie editor")
            return Open;
        if (s is "cut there" or "cut here" or "trim to playhead" or "cut at the playhead" or "trim here") return Cut;
        if (s is "play" or "play it" or "play the clip" or "play that" or "play the export" or "open that clip") return Play;
        bool seeking = s.Contains("playhead") || s.StartsWith("seek ", StringComparison.Ordinal) ||
            s.StartsWith("jump to ", StringComparison.Ordinal) || s.StartsWith("go to ", StringComparison.Ordinal);
        if (ParseTimecode(tokens) is double timecode && (seeking || tokens.Length == 1)) return Seek(timecode);
        var numbers = ExtractNumbers(tokens);
        if (seeking)
        {
            if (numbers.Count == 0 || numbers[0] < 0) return null;
            return Seek(s.Contains("minute") ? numbers[0] * 60 + (numbers.Count > 1 ? numbers[1] : 0) : numbers[0]);
        }
        var named = MatchAdjustment(tokens);
        bool followUp = Any(tokens, "more", "less") || s.Contains("put it at") || s.Contains("set it to");
        if ((named ?? (followUp ? last : null)) is not Adjustment control) return null;
        bool decrease = Any(tokens, "down", "less", "lower", "out", "decrease", "reduce", "quieter");
        bool increase = Any(tokens, "up", "more", "raise", "increase", "boost", "louder");
        bool zoomIn = control == Adjustment.Zoom && (s.Contains("zoom in") || s.StartsWith("zoom on ", StringComparison.Ordinal));
        bool relative = !tokens.Contains("to") && !tokens.Contains("at") && (increase || decrease || tokens.Contains("by") || zoomIn);
        double amount;
        if (numbers.Count > 0) amount = numbers[0];
        else if (control == Adjustment.Zoom && relative) amount = 15;
        else return null;
        double sign = decrease || Any(tokens, "minus", "negative") ? -1 : 1;
        return Adjust(control, sign * amount, relative);
    }

    static Adjustment? MatchAdjustment(string[] tokens)
    {
        foreach (var setting in Adjustments.AllCases)
            if (tokens.Contains(Adjustments.RawValue(setting))) return setting;
        if (Any(tokens, "audio", "sound", "gain")) return Adjustment.Volume;
        if (tokens.Contains("scale")) return Adjustment.Zoom;
        return null;
    }

    static bool Number(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    static double? ParseTimecode(string[] tokens)
    {
        foreach (string token in tokens)
        {
            string[] parts = token.Split(':', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is not (2 or 3)) continue;
            var values = new List<double>();
            foreach (string part in parts)
                if (Number(part, out double value) && value >= 0) values.Add(value);
            if (values.Count != parts.Length) continue;
            if (values.Count == 2)
            {
                if (values[1] < 60) return values[0] * 60 + values[1];
            }
            else if (values[1] < 60 && values[2] < 60) return values[0] * 3600 + values[1] * 60 + values[2];
        }
        return null;
    }

    static readonly Dictionary<string, double> wordValues = new()
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5,
        ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9, ["ten"] = 10,
        ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14, ["fifteen"] = 15,
        ["sixteen"] = 16, ["seventeen"] = 17, ["eighteen"] = 18, ["nineteen"] = 19,
        ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50, ["sixty"] = 60,
        ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90, ["hundred"] = 100, ["half"] = 0.5
    };

    static List<double> ExtractNumbers(string[] tokens)
    {
        var result = new List<double>();
        int i = 0;
        while (i < tokens.Length)
        {
            string word = tokens[i];
            string digits = word.Replace("%", "").Replace("db", "").Replace("ev", "");
            if (Number(digits, out double value))
            {
                result.Add(value);
                i++;
                continue;
            }
            if (wordValues.TryGetValue(word, out value))
            {
                if (i + 2 < tokens.Length && tokens[i + 1] == "point" &&
                    wordValues.TryGetValue(tokens[i + 2], out double frac) && frac < 10)
                {
                    result.Add(value + frac / 10.0);
                    i += 3;
                    continue;
                }
                result.Add(value);
            }
            i++;
        }
        return result;
    }
}

/// The editable state of the open clip. Every edit gives a new value, so undo keeps the old one.
sealed record Movie(double Position = 0, double Start = 0, double Zoom = 100, double Saturation = 100,
    double Exposure = 0, double Volume = 0, Adjustment? Last = null)
{
    public double this[Adjustment setting] => setting switch
    {
        Adjustment.Zoom => Zoom, Adjustment.Saturation => Saturation, Adjustment.Exposure => Exposure, _ => Volume
    };

    public double Value(string key) =>
        Adjustments.Named(key) is Adjustment setting ? this[setting] : throw new UserIssue("Choose a control first.");

    public Movie With(Adjustment setting, double value) => setting switch
    {
        Adjustment.Zoom => this with { Zoom = value },
        Adjustment.Saturation => this with { Saturation = value },
        Adjustment.Exposure => this with { Exposure = value },
        _ => this with { Volume = value }
    };

    public static string Num(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    public Movie Apply(Edit edit, double duration) => Apply(edit, duration, out _);

    /// The edited state and the sentence that reports it. A rejected edit throws and changes nothing.
    public Movie Apply(Edit edit, double duration, out string message)
    {
        if (edit.Name == "seek")
        {
            if (!(edit.Amount >= Start && edit.Amount < duration)) throw new UserIssue("Outside this clip.");
            message = Wording.Playhead(edit.Amount);
            return this with { Position = edit.Amount };
        }
        if (edit.Name == "cut")
        {
            if (!(Position > Start)) throw new UserIssue("Move the playhead forward first.");
            message = Wording.Trimmed(duration - Position);
            return this with { Start = Position };
        }
        if (edit.IsAdjustment)
        {
            if ((edit.Control ?? Last) is not Adjustment key) throw new UserIssue("Choose a control first.");
            double value = edit.Amount + (edit.Relative ? this[key] : 0);
            var range = Adjustments.Range(key);
            if (!(value >= range.LowerBound && value <= range.UpperBound))
                throw new UserIssue($"Use {Num(range.LowerBound)} to {Num(range.UpperBound)} for {Adjustments.RawValue(key)}.");
            message = Wording.Adjusted(Adjustments.RawValue(key), Num(value) + Adjustments.Unit(key));
            return With(key, value) with { Last = key };
        }
        throw new UserIssue("Choose a timeline or color adjustment.");
    }

    static string Raw(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    public string Filter
    {
        get
        {
            string scale = Raw(Zoom / 100);
            string filter = $"scale=ceil(iw*{scale}/2)*2:ceil(ih*{scale}/2)*2,crop=round(iw/{scale}/2)*2:round(ih/{scale}/2)*2," +
                $"eq=saturation={Raw(Saturation / 100)}";
            return Exposure == 0 ? filter : filter + $",exposure=exposure={Raw(Exposure)}";
        }
    }
}
