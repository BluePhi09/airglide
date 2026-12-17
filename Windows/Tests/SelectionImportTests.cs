namespace Airglide;

public sealed class SelectionImportTests
{
    static Task<string> NoChart(Step step) => throw new InvalidOperationException("No chart expected.");

    [Fact]
    public void PhrasesNameExactlyOneImport()
    {
        Assert.Same(SelectionImport.Contacts, SelectionImport.From("use selected contacts"));
        Assert.Same(SelectionImport.Chart, SelectionImport.From("chart selected table"));
        Assert.Null(SelectionImport.From("use selected"));
        Assert.Null(SelectionImport.From("Use selected contacts"));
        Assert.Equal(6, SelectionImport.AllCases.Count);
        Assert.True(SelectionImport.IsEmail("kate.rivera@example.test"));
        Assert.False(SelectionImport.IsEmail("kate.rivera@example"));
        Assert.False(SelectionImport.IsEmail("kate@example.test\n"));
    }

    [Fact]
    public void SelectionsAreLimitedInLength()
    {
        Assert.Equal("a", SelectionImport.Verify("a"));
        Assert.Throws<UserIssue>(() => SelectionImport.Verify(""));
        Assert.Throws<UserIssue>(() => SelectionImport.Verify(new string('a', 200_001)));
    }

    [Fact]
    public async Task ContactsLoadOnlyWhenEveryRowIsValid()
    {
        var tools = new ProductivityTools();
        string reply = await SelectionImport.Contacts.Load(
            "Chen, Andrew\t andrew.chen@example.test \r\nLeah Brooks\tleah.brooks@example.test\n\n", tools, NoChart);
        Assert.Equal("Read 2 contacts from the selection", reply);
        Assert.Equal(new MailContact("Chen, Andrew", "andrew.chen@example.test", null), tools.Contacts[0]);

        var issue = await Assert.ThrowsAsync<UserIssue>(() => SelectionImport.Contacts.Load(
            "Kate Rivera\tkate.rivera@example.test\nBroken row", tools, NoChart));
        Assert.Equal("Use one name and email address per row, separated by a tab.", issue.Message);
        Assert.Equal(2, tools.Contacts.Count);
        await Assert.ThrowsAsync<UserIssue>(() => SelectionImport.Contacts.Load(" \n", tools, NoChart));
    }

    [Fact]
    public async Task CalendarRowsNeedAWeekdayATimeAndADurationThatFitsTheDay()
    {
        var tools = new ProductivityTools();
        await SelectionImport.Calendar.Load("Crit\tThu\t9:30\t90\nHandoff\tfriday\t23:00\t60", tools, NoChart);
        Assert.Equal(WeekdayColumn.Thursday, tools.CalendarEvents[0].Day);
        Assert.Equal(570, tools.CalendarEvents[0].StartMinute);
        Assert.Equal(1440, tools.CalendarEvents[1].EndMinute);
        Assert.NotEqual(tools.CalendarEvents[0].Id, tools.CalendarEvents[1].Id);

        foreach (string bad in new[] { "Crit\tThu\t24:00\t30", "Crit\tThu\t23:30\t31", "Crit\tSomeday\t9:30\t30",
                     "Crit\tThu\t9:5\t30", "Crit\tThu\t9:30\t0", "\tThu\t9:30\t30", "Crit\tThu\t9:30" })
            await Assert.ThrowsAsync<UserIssue>(() => SelectionImport.Calendar.Load(bad, tools, NoChart));
        Assert.Equal(2, tools.CalendarEvents.Count);
    }

    [Fact]
    public async Task InboxKeepsOnlySecureLinksWithoutCredentials()
    {
        var tools = new ProductivityTools();
        await SelectionImport.Inbox.Load(
            "Leah\tleah@example.test\tTrail map\tSee https://example.test/map and http://example.test/plain " +
            "and https://user:secret@example.test/private and javascript:alert(1)\t98", tools, NoChart);
        var message = Assert.Single(tools.InboxMessages);
        Assert.Equal(new[] { "https://example.test/map" }, message.Links);
        Assert.True(message.IsUnread);
        Assert.Equal(98, message.PriorityScore);
        Assert.StartsWith("See https://example.test/map", message.Snippet);

        await SelectionImport.Inbox.Load("Leah\tleah@example.test\tLong\t" + new string('x', 400) + "\t0", tools, NoChart);
        Assert.Equal(160, tools.InboxMessages[0].Snippet.Length);
        await Assert.ThrowsAsync<UserIssue>(() => SelectionImport.Inbox.Load("Leah\tleah@example.test\tS\tB\t101", tools, NoChart));
        await Assert.ThrowsAsync<UserIssue>(() => SelectionImport.Inbox.Load("Leah\tnot-an-address\tS\tB\t5", tools, NoChart));

        // An empty or blank body is an empty snippet, and every kind of space around a cell is trimmed as on the Mac.
        await SelectionImport.Inbox.Load("Leah\tleah@example.test\tEmpty\t\t5", tools, NoChart);
        Assert.Equal("", tools.InboxMessages[0].Snippet);
        await SelectionImport.Inbox.Load("\u3000Leah\u202F\tleah@example.test\tBlank\t \u3000 \t5", tools, NoChart);
        Assert.Equal(("Leah", ""), (tools.InboxMessages[0].SenderName, tools.InboxMessages[0].Snippet));
    }

    [Fact]
    public void RichTextEscapesKeepPlainDigitsInEveryLanguage()
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        var odd = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
        odd.NumberFormat.NegativeSign = "−";
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = odd;
            string rtf = Encoding.ASCII.GetString(ProductivityRTF.Render(new[] { new ProductivityRTF.Block("苹\uFFFD", "Calibri", 12) }));
            Assert.Contains(@"\u-32007?", rtf);
            Assert.Contains(@"\u-3?", rtf);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
    }

    [Fact]
    public async Task AnalyticsRowsNeedRealDatesCountsAndSecureLinks()
    {
        var tools = new ProductivityTools();
        await SelectionImport.Analytics.Load("2026-12-11\tParallel cursor demo\t38500\thttps://example.test/p/dec11", tools, NoChart);
        Assert.Equal(38500, Assert.Single(tools.AnalyticsRows).Impressions);
        foreach (string bad in new[] { "2026-02-30\tPost\t1\thttps://example.test/p", "2026-12-11\tPost\t-1\thttps://example.test/p",
                     "2026-12-11\tPost\t1\thttp://example.test/p", "2026-12-11\t\t1\thttps://example.test/p", "12/11/2026\tPost\t1\thttps://example.test/p" })
        {
            var issue = await Assert.ThrowsAsync<UserIssue>(() => SelectionImport.Analytics.Load(bad, tools, NoChart));
            Assert.Equal("Use YYYY-MM-DD, title, impressions and HTTPS link separated by tabs.", issue.Message);
        }
    }

    [Fact]
    public async Task RecipeAndChartHandTheSelectionOn()
    {
        var tools = new ProductivityTools();
        Assert.Equal("Read the recipe from the selection. Say “list all the ingredients” to list them",
            await SelectionImport.Recipe.Load("2 cups flour\n4 ripe pears", tools, NoChart));
        Assert.Equal("Selected recipe", tools.RecipeTitle);
        Assert.Equal("2 cups flour\n4 ripe pears", tools.RecipeSourceText);

        Step? drawn = null;
        string reply = await SelectionImport.Chart.Load("May\t32\nJune\t45.5", tools, step =>
        {
            drawn = step;
            return Task.FromResult("Saved bar chart");
        });
        Assert.Equal("Saved bar chart", reply);
        Assert.Equal("bar", drawn?.Action);
        Assert.Equal("Selected table", drawn?.Title);
        Assert.Equal(new[] { "May", "June" }, drawn?.Labels);
        Assert.Equal(new[] { 32, 45.5 }, drawn?.Values);
        drawn!.Validate(true);

        var issue = await Assert.ThrowsAsync<UserIssue>(() => SelectionImport.Chart.Load("Month\tVisitors\nMay\t32", tools, NoChart));
        Assert.Equal("Select two to eight rows with a label and a number each.", issue.Message);
    }

    [Fact]
    public void SpokenSelectionCommandsMatchDespitePunctuationAndMishearing()
    {
        var worker = new Worker();
        foreach (var heard in new[] { "Chart selected table.", "chart  selected table!", "Chart select a table.", "chart select the tables" })
            Assert.Equal(new ConversationTool.Selection(SelectionImport.Chart), ConversationTool.From(heard, worker, true));
        Assert.Equal(new ConversationTool.Selection(SelectionImport.Contacts), ConversationTool.From("Use selected contacts.", worker, true));
        Assert.Null(ConversationTool.From("chart the selected tablet sales", worker, true));
    }
}
