using System.Globalization;

namespace Airglide;

public class ChartSummaryTests
{
    static void InEnglish(Action test)
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try { test(); }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Theory]
    [InlineData("write a summary in Notepad")]
    [InlineData("Write a summary in Notepad.")]
    [InlineData("write a summary")]
    [InlineData("Write a summary!")]
    [InlineData("summarize the chart")]
    [InlineData("Summarize it.")]
    [InlineData("summarise that")]
    [InlineData("Summarise this?")]
    [InlineData("write a summary of the chart in Notepad")]
    [InlineData("Please write a summary of this chart.")]
    [InlineData("Can you summarize it?")]
    [InlineData("could you write a summary of that in notepad please")]
    [InlineData("summarize the chart in Notepad")]
    [InlineData("  write   a summary  ")]
    public void AskingForASummaryOfTheChartIsRecognized(string words) => Assert.True(ChartSummary.Asks(words), words);

    [Theory]
    [InlineData("write a summary of last quarter")]
    [InlineData("summarize the selection")]
    [InlineData("summarize the selected text")]
    [InlineData("write a summary of the email")]
    [InlineData("summarize this document")]
    [InlineData("write a summary in Word")]
    [InlineData("don't write a summary")]
    [InlineData("write a note saying summary")]
    [InlineData("write a summary in Notepad of the meeting")]
    [InlineData("what is a summary")]
    public void OtherSummariesAreNotThisOne(string words) => Assert.False(ChartSummary.Asks(words), words);

    [Fact]
    public void TheDemoChartIsSummarizedInItsOwnNumbers() => InEnglish(() =>
    {
        Assert.Equal("Five values add up to 70.\nHighest: Fixture, 44 (63%).\nLowest: Blocked, 1 (1%).\nAverage: 14.\n" +
            "In order: Fixture 44, Partial 20, Reference 3, Live 2, Blocked 1.",
            ChartSummary.Text(new[] { "Live", "Fixture", "Partial", "Reference", "Blocked" }, new[] { 2d, 44, 20, 3, 1 }));
    });

    [Fact]
    public void TiesAreNamedTogether() => InEnglish(() =>
    {
        Assert.Equal("Four values add up to 60.\nHighest: North and South, 20 each (33% each).\nLowest: East, 5 (8%).\nAverage: 15.\n" +
            "In order: North 20, South 20, West 15, East 5.",
            ChartSummary.Text(new[] { "North", "South", "East", "West" }, new[] { 20d, 20, 5, 15 }));
        Assert.Equal("Three values add up to 30.\nHighest: C, 20 (67%).\nLowest: A and B, 5 each (17% each).\nAverage: 10.\n" +
            "In order: C 20, A 5, B 5.", ChartSummary.Text(new[] { "A", "B", "C" }, new[] { 5d, 5, 20 }));
        Assert.Equal("Three values add up to 9.\nEach value is 3 (33%).\nIn order: X 3, Y 3, Z 3.",
            ChartSummary.Text(new[] { "X", "Y", "Z" }, new[] { 3d, 3, 3 }));
        Assert.Equal("Two values add up to 10.\nEach value is 5 (50%).\nIn order: May 5, June 5.", ChartSummary.Text(new[] { "May", "June" }, new[] { 5d, 5 }));
    });

    [Fact]
    public void OneValueDecimalsAndTotalsWithoutShares() => InEnglish(() =>
    {
        Assert.Equal("One value: Live, 2.", ChartSummary.Text(new[] { "Live" }, new[] { 2d }));
        Assert.Equal("Two values add up to 3.8.\nHighest: Growth, 2.5 (67%).\nLowest: Decline, 1.3 (33%).\nAverage: 1.9.\n" +
            "In order: Growth 2.5, Decline 1.3.", ChartSummary.Text(new[] { "Growth", "Decline" }, new[] { 2.5, 1.25 }));
        Assert.Equal("Two values add up to 1,250.\nHighest: Sales, 1,200 (96%).\nLowest: Costs, 50 (4%).\nAverage: 625.\n" +
            "In order: Sales 1,200, Costs 50.", ChartSummary.Text(new[] { "Sales", "Costs" }, new[] { 1200d, 50 }));
        Assert.Equal("Two values add up to 3.\nHighest: B, 5.\nLowest: A, -2.\nAverage: 1.5.\nIn order: B 5, A -2.",
            ChartSummary.Text(new[] { "A", "B" }, new[] { -2d, 5 }));
        Assert.Equal("Two values add up to 0.\nEach value is 0.\nIn order: A 0, B 0.", ChartSummary.Text(new[] { "A", "B" }, new[] { 0d, 0 }));
        Assert.Equal("Two values add up to -1.\nHighest: B, 2.\nLowest: A, -3.\nAverage: -0.5.\nIn order: B 2, A -3.",
            ChartSummary.Text(new[] { "A", "B" }, new[] { -3d, 2 }));
        Assert.Equal(ChartSummary.NoChart, Assert.Throws<UserIssue>(() => ChartSummary.Text(Array.Empty<string>(), Array.Empty<double>())).Message);
        Assert.Equal(("14", "14.3", "2.3", "1,234.5"), (ChartSummary.Number(14), ChartSummary.Number(14.25), ChartSummary.Number(2.25), ChartSummary.Number(1234.5)));
    });

    [Fact]
    public void TheNoteIsTheChartsTitleAndItsSummary() => InEnglish(() =>
    {
        var tools = new Tools();
        Assert.Equal(ChartSummary.NoChart, Assert.Throws<UserIssue>(() => tools.Summary()).Message);
        var step = Tools.Direct("Make a bar chart with Live 2, Fixture 44, Partial 20, Reference 3, Blocked 1.")!;
        var chart = tools.Chart(step);
        tools.KeepChart(step, chart, new byte[] { 1 });
        var note = tools.Summary();
        Assert.Equal(("document", "Overview"), (note.Action, note.Title));
        var (title, url) = tools.KeepDocument(note);
        Assert.Equal("Overview", title);
        Assert.Equal("Overview\r\n\r\nFive values add up to 70.\r\nHighest: Fixture, 44 (63%).\r\nLowest: Blocked, 1 (1%).\r\nAverage: 14.\r\n" +
            "In order: Fixture 44, Partial 20, Reference 3, Live 2, Blocked 1.", File.ReadAllText(url));
        Assert.Equal("Writing in Notepad", Tools.Progress("summary"));
    });

    [Fact]
    public void ConversationToolsLeaveTheseWordsToTheSummary()
    {
        foreach (string words in new[] { "write a summary in Notepad", "write a summary", "summarize the chart", "summarize it", "summarise that",
            "write a summary of the chart in Notepad" })
        {
            Assert.Null(ConversationTool.From(words, new Worker(), true));
            Assert.Null(Tools.Direct(words));
        }
    }
}

public class ChartSummaryRoutingTests
{
    const string Ask = "Write a summary in Notepad.";

    [Fact]
    public void WithoutAModelTheSummaryIsWrittenLocallyWithoutAReview() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        Assert.Null(session.Settings);
        session.Submit(Ask, true);
        await session.Current.Settled(desktop.Clock);
        Assert.Null(session.Pending);
        Assert.Equal(new[] { "direct " + session.Current.Title }, desktop.Calls);
        Assert.Equal("Writing in Notepad", Tools.Progress("summary"));

        // A summary of something else still needs a model, as before.
        desktop.Calls.Clear();
        session.Submit("write a summary of last quarter", true);
        Assert.Equal(Session.NeedsModel, session.Status);
        Assert.Empty(desktop.Calls);
    });

    [Theory]
    [InlineData("vision")]
    [InlineData("tools")]
    public void WithAModelTheSummaryIsTheModelsRequest(string kind) => MainActor.Run(async () =>
    {
        var profile = kind == "tools" ? new Profile { Kind = Profile.Tools, Endpoint = Profile.Endpoints[Profile.Tools], Model = "m" }
            : new Profile { Model = "vision" };
        var (session, desktop, _) = Sessions.Make(profile);
        var model = session.Answering();
        if (kind == "tools") model.Replies.Enqueue("""{"action":"document","title":"Notes","text":"From the model"}""");
        session.Submit(Ask, true);
        await session.Current.Settled(desktop.Clock);
        Assert.Single(model.Asked);
        Assert.Contains("Write a summary in Notepad", model.Asked[0]);
        Assert.NotEqual(Session.NeedsModel, session.Status);
    });
}
