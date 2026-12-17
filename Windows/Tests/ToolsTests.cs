using System.Globalization;
using System.Runtime.CompilerServices;

namespace Airglide;

static class ToolsTestSetup
{
    // Charts and notes made by tests go to a scratch folder, never to Downloads.
    [ModuleInitializer]
    internal static void Isolate() =>
        Tools.OutputFolder = Path.Combine(Path.GetTempPath(), "airglide-tools-tests-" + Guid.NewGuid().ToString("N")[..8]);
}

public class ToolsTests
{
    static Step Bars(string? title = "Visitors") => new("bar", Title: title, Labels: new[] { "Mon", "Tue" }, Values: new[] { 40d, 90d });

    [Fact]
    public void DirectFollowsTheSpokenGrammar()
    {
        var note = Tools.Direct("Please write a note saying Launch at noon.")!;
        Assert.Equal(("document", "Notes", "Launch at noon."), (note.Action, note.Title, note.Text));
        Assert.Equal("Bring lunch", Tools.Direct("write a note that says Bring lunch")!.Text);
        foreach (string words in new[] { "Show my files.", "show the files", "Show in Explorer!", "show my files in File Explorer" })
            Assert.Equal("reveal", Tools.Direct(words)?.Action);
        foreach (string words in new[] { "Make it a donut chart.", "change it to a donut chart" })
            Assert.Equal(new Step("donut"), Tools.Direct(words));
        foreach (string words in new[] { "make it a pie chart", "Change it to a pie chart." })
            Assert.Equal(new Step("pie"), Tools.Direct(words));
        foreach (string words in new[] { "make it a bar chart", "Change it to a bar chart?" })
            Assert.Equal(new Step("bar"), Tools.Direct(words));
        Assert.Equal("45*9", Tools.Direct("calculate 45 * 9")?.Text);
        Assert.Equal("84*36", Tools.Direct("Calculate 84 * 36.")?.Text);
        Assert.Equal("7+8", Tools.Direct("7 + 8")?.Text);
        // A sum as it is said needs no model either.
        Assert.Equal("6*7", Tools.Direct("what is 6 times 7")?.Text);
        Assert.Equal("84*36", Tools.Direct("Calculate 84 × 36")?.Text);
        // A new chart whose labels and numbers are all in the request is drawn without a model.
        var chart = Tools.Direct("Make a bar chart with May 32, June 45")!;
        Assert.Equal("bar", chart.Action);
        Assert.Equal(new[] { "May", "June" }, chart.Labels);
        Assert.Equal(new[] { 32d, 45 }, chart.Values);
        // Anything else the Mac's direct grammar does not know goes to the model.
        foreach (string words in new[] { "open Notes", "can you hear me?", "stop", "calculate 4.5*2", "make it bigger", "1+2=3",
            "write a note about the launch plan", "create a note: buy milk",
            "write a summary in Notepad", "make a bar chart", "open file explorer" })
            Assert.Null(Tools.Direct(words));
    }

    [Fact]
    public void InstructionsNameEveryToolForWindows()
    {
        foreach (string action in new[] { "bar", "pie", "donut", "document", "reveal", "calculate", "answer" })
            Assert.Contains($"\"action\":\"{action}\"", Tools.Instructions);
        Assert.Contains("Notepad", Tools.Instructions);
        Assert.Contains("File Explorer", Tools.Instructions);
        Assert.DoesNotContain("Finder", Tools.Instructions);
        Assert.DoesNotContain("Mac", Tools.Instructions);
        Assert.Equal("Drawing chart", Tools.Progress("donut"));
        Assert.Equal("Writing in Notepad", Tools.Progress("document"));
        Assert.Equal("Opening files in File Explorer", Tools.Progress("reveal"));
        Assert.Equal("Entering calculation", Tools.Progress("calculate"));
        Assert.Equal("Answering", Tools.Progress("answer"));
    }

    [Fact]
    public void CalculatorKeepsPrecedenceAndRejectsOtherInput()
    {
        Assert.Equal("4+5*6 = 34", Calculator.Evaluate("4 + 5 * 6"));
        Assert.Equal("10/4 = 2.5", Calculator.Evaluate("10/4"));
        Assert.Equal("9/3*2 = 6", Calculator.Evaluate("9/3*2"));
        Assert.Equal("2-10 = -8", Calculator.Evaluate("2-10"));
        Assert.Equal("34", Tools.Calculate("4+5*6"));
        Assert.Equal("Cannot divide by zero.", Assert.Throws<UserIssue>(() => Calculator.Evaluate("5/0")).Message);
        foreach (string bad in new[] { "1+2=3", "4.5*2", "12", "2+", "1+" + new string('9', 32), "" })
            Assert.Equal("Use whole numbers and +, −, × or ÷.", Assert.Throws<UserIssue>(() => Calculator.Evaluate(bad)).Message);
        // Foundation's Decimal keeps 38 digits, so long numbers work as on the Mac.
        Assert.Equal("999999999999999*999999999999999 = 999999999999998000000000000001",
            Calculator.Evaluate("999999999999999*999999999999999"));
        Assert.Equal("12345678901234567890123456789+1 = 12345678901234567890123456790",
            Calculator.Evaluate("12345678901234567890123456789+1"));
        Assert.Equal("1/3*3 = 0.99999999999999999999999999999999999999", Calculator.Evaluate("1/3*3"));
        Assert.Equal("2/3 = 0.66666666666666666666666666666666666667", Calculator.Evaluate("2/3"));
        Assert.Equal("1-2/3 = 0.33333333333333333333333333333333333333", Calculator.Evaluate("1-2/3"));
        Assert.Equal("9999999999*9999999999*9999999999 = 999999999700000000029999999999",
            Calculator.Evaluate("9999999999*9999999999*9999999999"));
    }

    // Chart numbers follow the person's own format, so these tests read them in US English.
    static void InEnglish(Action test)
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try { test(); }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Fact]
    public void ChartNumbersFollowThePersonsFormatAndTextsKeepWholeCharacters() => InEnglish(() =>
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        Assert.Equal("1.234,5", ChartData.Number(1234.5));
        Assert.Equal("80,0 %", ChartArt.Percent(0.8));
        string title = new string('a', 69) + "😀😀";
        Assert.Equal(new string('a', 69) + "😀", new ChartData(new Step("bar", Title: title, Labels: new[] { "A", "B" }, Values: new[] { 1d, 2d }), null).Title);
        Assert.Equal(new string('b', 79) + "👍🏽", Characters.Prefix(new string('b', 79) + "👍🏽x", 80));
        // Printf rounds the exact value: 2.25 to 2.2, and 2.5 to 2 with no decimals.
        Assert.Equal(("2.2", "2"), (RouteOverlayData.F1(2.25), RouteOverlayData.F0(2.5)));
        Assert.Equal("3", RouteOverlayData.Whole(2.5));
    });

    [Fact]
    public void ChartDataKeepsItsLimitsAndFillsInFromThePreviousChart() => InEnglish(() =>
    {
        var first = new ChartData(Bars(), null);
        var pie = new ChartData(new Step("pie"), first);
        Assert.Equal(("pie", "Visitors"), (pie.Action, pie.Title));
        Assert.Equal(first.Labels, pie.Labels);
        Assert.Equal(first.Values, pie.Values);
        Assert.Equal(new[] { 1d, 2d }, new ChartData(new Step("bar", Values: new[] { 1d, 2d }), first).Values);
        Assert.Equal("Overview", new ChartData(Bars(null), null).Title);
        Assert.Equal(70, new ChartData(Bars(new string('t', 90)), null).Title.Length);

        const string issue = "Provide two to eight labeled, nonnegative values.";
        var one = new Step("bar", Labels: new[] { "A" }, Values: new[] { 1d });
        var nine = new Step("bar", Labels: Enumerable.Range(0, 9).Select(i => "L" + i).ToArray(), Values: Enumerable.Repeat(1d, 9).ToArray());
        var uneven = new Step("bar", Labels: new[] { "A", "B" }, Values: new[] { 1d });
        var negative = new Step("bar", Labels: new[] { "A", "B" }, Values: new[] { -2d, 7d });
        var empty = new Step("bar", Labels: new[] { "A", "B" }, Values: new[] { 0d, 0d });
        var huge = new Step("bar", Labels: new[] { "A", "B" }, Values: new[] { 2e12, 1d });
        var notNumber = new Step("bar", Labels: new[] { "A", "B" }, Values: new[] { double.NaN, 1d });
        foreach (var bad in new[] { one, nine, uneven, negative, empty, huge, notNumber, new Step("bar") })
            Assert.Equal(issue, Assert.Throws<UserIssue>(() => new ChartData(bad, null)).Message);
        Assert.Equal(new[] { 40d, 90d }, Tools.Data(new Step("donut"), Bars()).Values);
        Assert.Equal("1,234.5", ChartData.Number(1234.5));
        Assert.Equal("80.0%", ChartArt.Percent(0.8));
    });

    [Fact]
    public void ChartLayoutScalesBarsAndSplitsTheRing() => InEnglish(() =>
    {
        var art = new ChartArt(new ChartData(new Step("bar", Labels: new[] { "A", "B", "C" }, Values: new[] { 10d, 40d, 0d }), null));
        var bars = art.Bars();
        Assert.Equal(new[] { 78.5, 314d, 1d }, bars.Select(b => b.Height));
        Assert.All(bars, bar => Assert.Equal(517, bar.MaxY, 6));
        Assert.All(bars, bar => Assert.Equal(142, bar.Width));
        Assert.True(bars[0].MinX >= 58 && bars[2].MaxX <= 982 && bars[0].MaxX < bars[1].MinX);
        Assert.True(new ChartArt(new ChartData(new Step("bar", Labels: Enumerable.Range(0, 8).Select(i => "L" + i).ToArray(),
            Values: Enumerable.Repeat(3d, 8).ToArray()), null)).Bars().All(b => b.Width < 142 && b.Height == 314));

        var segments = art.Segments();
        Assert.Equal(0, segments[0].From);
        Assert.Equal(0.2 - 0.004, segments[0].To, 9);
        Assert.Equal(0.2, segments[1].From, 9);
        Assert.Equal(1 - 0.004, segments[1].To, 9);
        Assert.Equal(segments[2].From, segments[2].To);

        var scene = new ChartArt(new ChartData(new Step("donut", Title: "Visits", Labels: new[] { "North", "South" }, Values: new[] { 80d, 20d }), null)).Scene();
        Assert.Equal(ChartArt.Canvas, scene.Size);
        Assert.Equal(2, scene.Items.OfType<SceneArc>().Count());
        Assert.Contains(scene.Items.OfType<SceneText>(), t => t.Text == "80.0%");
        Assert.Contains(scene.Items.OfType<SceneText>(), t => t.Text == "100");
        Assert.All(scene.Items.OfType<SceneText>(), t => Assert.True(t.Box.MinX >= 0 && t.Box.MaxX <= 1040 && t.Box.MinY >= 0 && t.Box.MaxY <= 620));
    });

    [Fact]
    public void RevisingAChartReplacesItAndTheDraftFollowsTheLastFile()
    {
        var tools = new Tools();
        Assert.Equal("Create a chart or document first.", Assert.Throws<UserIssue>(() => tools.RevealFolder()).Message);
        Assert.Throws<UserIssue>(() => tools.DraftChart("reviewer@example.com"));

        var bar = tools.Chart(Bars());
        string first = tools.KeepChart(Bars(), bar, ChartArtRenderer.RenderPNG(new ChartArt(bar)).Data);
        var command = Tools.Direct("make it a pie chart")!;
        var pie = tools.Chart(command);
        string second = tools.KeepChart(command, pie, ChartArtRenderer.RenderPNG(new ChartArt(pie)).Data);

        Assert.Equal("pie", tools.LastChart?.Action);
        Assert.Equal(new[] { 40d, 90d }, tools.LastChart?.Values);
        Assert.Equal(("pie", "Visitors"), (tools.LastOutput?.Action, tools.LastOutput?.Title));
        Assert.Equal(new[] { "Mon", "Tue" }, tools.LastOutput?.Labels);
        Assert.Equal("""{"action":"pie","title":"Visitors","labels":["Mon","Tue"],"values":[40,90]}""", tools.Context);
        Assert.StartsWith("Bar chart ", Path.GetFileName(first));
        Assert.StartsWith("Pie chart ", Path.GetFileName(second));
        Assert.Equal(second, tools.ChartFile);
        Assert.Equal(tools.Folder, Path.GetDirectoryName(second));
        Assert.Equal((1560, 930), Png.Size(File.ReadAllBytes(second)));

        var draft = tools.DraftChart("reviewer@example.com");
        Assert.Equal((second, "Visitors", false), (draft.AttachmentURL, draft.Subject, draft.IsSent));
        Assert.Same(draft, tools.LastChartDraft);
        string mail = File.ReadAllText(draft.DraftURL);
        Assert.Contains("X-Unsent: 1", mail);
        Assert.Contains("Content-Disposition: inline;", mail);
        Assert.Contains("Here is the chart for review.", mail);

        var copy = tools.Fork();
        Assert.Null(copy.LastChartDraft);
        Assert.Equal("pie", copy.LastChart?.Action);
        copy.KeepChart(new Step("bar"), copy.Chart(new Step("bar")), new byte[] { 1, 2, 3 });
        Assert.Equal("pie", tools.LastChart?.Action);

        File.AppendAllText(second, "changed");
        Assert.Equal("Create a chart first, or render it again if the file changed.",
            Assert.Throws<UserIssue>(() => tools.DraftChart("reviewer@example.com")).Message);
        tools.KeepChart(command, pie, new byte[] { 1 });
        Assert.Equal("Specify a recipient before creating a Mail draft.", Assert.Throws<UserIssue>(() => tools.DraftChart(" ")).Message);
    }

    [Fact]
    public void NotesCalculationsAndAnswersLeaveTheRightContext()
    {
        var tools = new Tools();
        Assert.Equal("No document text received.", Assert.Throws<UserIssue>(() => tools.KeepDocument(new Step("document"))).Message);
        var (title, url) = tools.KeepDocument(new Step("document", Text: "Launch at noon.\nBring lunch."));
        Assert.Equal("Notes", title);
        Assert.Equal("Notes\r\n\r\nLaunch at noon.\r\nBring lunch.", File.ReadAllText(url));
        Assert.Equal("Notes\nLaunch at noon.\nBring lunch.", tools.Context);
        Assert.Equal("document", tools.LastOutput?.Action);
        Assert.Equal(tools.Folder, tools.RevealFolder());
        tools.KeepDocument(new Step("document", Title: "Long", Text: new string('x', 4000)));
        Assert.Equal(1800, tools.Context.Length);

        Assert.Equal(("45*9", "45*9 = 405"), tools.KeepCalculation(new Step("calculate", Text: "45 * 9")));
        Assert.Equal("45*9", tools.Context);
        Assert.Null(tools.LastOutput);
        Assert.Throws<UserIssue>(() => tools.KeepCalculation(new Step("calculate", Text: "45*")));

        Assert.Equal("Short reply", tools.KeepAnswer(new Step("answer", Text: "Short reply")));
        Assert.Equal("Try a chart, a document or a calculation.", tools.KeepAnswer(new Step("answer")));

        Assert.Equal("Make a chart first, then ask for a summary.", Assert.Throws<UserIssue>(() => tools.Summary()).Message);
        var chart = tools.Chart(new Step("bar", Title: "Visitors", Labels: new[] { "Mon", "Tue" }, Values: new[] { 40d, 90d }));
        tools.KeepChart(new Step("bar"), chart, new byte[] { 1, 2, 3 });
        var summary = tools.Summary();
        Assert.Equal(("document", "Visitors"), (summary.Action, summary.Title));
        Assert.StartsWith("Two values add up to 130.\nHighest: Tue, 90", summary.Text);
    }
}
