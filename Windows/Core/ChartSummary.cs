using System.Globalization;

namespace Airglide;

/// A summary of the last chart that needs no model: only the chart's own labels and numbers, in plain sentences.
static class ChartSummary
{
    public const string NoChart = "Make a chart first, then ask for a summary.";

    // "Write a summary in Notepad", "summarize it", "can you summarise the chart?", "write a summary of that in Notepad".
    static readonly Regex request = new(@"\A(?:(?:please|can you|could you|would you)[ ,]+)*(?:" +
        @"(?:write|make|create|give me) (?:me )?(?:a |the )?summary(?: of (?:this|that|it|(?:the|this|that) chart))?|" +
        @"summari[sz]e(?: (?:this|that|it|(?:the|this|that) chart))?)(?: in notepad)?(?:[ ,]+please)?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// True when the words ask for a summary of the chart and nothing more.
    public static bool Asks(string words) => request.IsMatch(Regex.Replace(words.Trim().TrimEnd('.', '!', '?', ' '), @"\s+", " "));

    static readonly string[] counts = { "", "One", "Two", "Three", "Four", "Five", "Six", "Seven", "Eight" };

    /// How many values there are and their total, the highest and lowest with their shares of the total, the
    /// average, and every value from high to low. Values that tie are named together. A total of zero or less,
    /// or a value below zero, leaves the shares out.
    public static string Text(IReadOnlyList<string> labels, IReadOnlyList<double> values)
    {
        int count = Math.Min(labels.Count, values.Count);
        if (count == 0) throw new UserIssue(NoChart);
        var rows = Enumerable.Range(0, count).Select(i => (Label: labels[i], Value: values[i])).ToList();
        if (count == 1) return $"One value: {rows[0].Label}, {Number(rows[0].Value)}.";
        double total = rows.Sum(row => row.Value), high = rows.Max(row => row.Value), low = rows.Min(row => row.Value);
        bool shares = total > 0 && low >= 0;
        string Share(double value, string each) =>
            shares ? $" ({Math.Round(value / total * 100, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.CurrentCulture)}%{each})" : "";
        string Named(double value)
        {
            var named = rows.Where(row => row.Value == value).Select(row => row.Label).ToList();
            string who = named.Count == 1 ? named[0] : string.Join(", ", named.SkipLast(1)) + " and " + named[^1];
            string each = named.Count == 1 ? "" : " each";
            return $"{who}, {Number(value)}{each}{Share(value, each)}";
        }
        string many = count < counts.Length ? counts[count] : count.ToString(CultureInfo.CurrentCulture);
        var lines = new List<string> { $"{many} values add up to {Number(total)}." };
        if (high == low) lines.Add($"Each value is {Number(high)}{Share(high, "")}.");
        else
        {
            lines.Add($"Highest: {Named(high)}.");
            lines.Add($"Lowest: {Named(low)}.");
            lines.Add($"Average: {Number(total / count)}.");
        }
        lines.Add("In order: " + string.Join(", ", rows.OrderByDescending(row => row.Value)
            .Select(row => $"{row.Label} {Number(row.Value)}")) + ".");
        return string.Join("\n", lines);
    }

    /// A whole number without decimals, any other with one, in the person's own number format.
    public static string Number(double value) => value == Math.Floor(value)
        ? value.ToString("#,##0", CultureInfo.CurrentCulture)
        : Math.Round(value, 1, MidpointRounding.AwayFromZero).ToString("#,##0.0", CultureInfo.CurrentCulture);
}
