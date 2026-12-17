namespace Airglide;

/// "Show me the draft." and the other ways people ask for a saved file, and what still goes elsewhere.
public class SavedFilesPhrasingTests : IDisposable
{
    readonly string scratch = Path.Combine(Path.GetTempPath(), "airglide-phrasing-" + Guid.NewGuid().ToString("N"));

    public SavedFilesPhrasingTests() => Directory.CreateDirectory(scratch);

    public void Dispose()
    {
        try { Directory.Delete(scratch, true); } catch (DirectoryNotFoundException) { }
    }

    [Theory]
    [InlineData("Show me the draft.", "email drafts")]
    [InlineData("show me my drafts", "email drafts")]
    [InlineData("show the draft", "email drafts")]
    [InlineData("show me that draft", "email drafts")]
    [InlineData("open my drafts", "email drafts")]
    [InlineData("open up my drafts", "email drafts")]
    [InlineData("where is the draft", "email drafts")]
    [InlineData("where's my draft", "email drafts")]
    [InlineData("where are my drafts", "email drafts")]
    [InlineData("show me the last draft", "email drafts")]
    [InlineData("show my latest email", "email drafts")]
    [InlineData("show me the email draft", "email drafts")]
    [InlineData("find my drafts", "email drafts")]
    [InlineData("show me drafts", "email drafts")]
    [InlineData("show me the chart", "charts")]
    [InlineData("open my last chart", "charts")]
    [InlineData("where is the pie chart", "charts")]
    [InlineData("show me the diagram", "diagrams")]
    [InlineData("open that diagram", "diagrams")]
    [InlineData("show me my clock", "clocks")]
    [InlineData("where is the clock", "clocks")]
    [InlineData("show me the note", "notes")]
    [InlineData("open my notes", "notes")]
    [InlineData("show me the document", "notes")]
    [InlineData("show me the movie", "movie exports")]
    [InlineData("where is my export", "movie exports")]
    [InlineData("open the latest video", "movie exports")]
    [InlineData("show me the screenshot", "captures")]
    [InlineData("where are my captures", "captures")]
    [InlineData("show me the recording", "captures")]
    [InlineData("show me the file", "last file")]
    [InlineData("open the file", "last file")]
    [InlineData("where is that file", "last file")]
    [InlineData("show me the latest file", "last file")]
    [InlineData("open my last saved file", "last file")]
    [InlineData("show me my files", "files")]
    [InlineData("open my files", "files")]
    [InlineData("where are my files", "files")]
    [InlineData("show my saved files", "files")]
    [InlineData("can you show me the draft please", "email drafts")]
    public void EachWayOfAskingNamesItsKind(string words, string kind) =>
        Assert.Equal(new Step("reveal", Text: kind == "files" ? null : kind), Tools.Direct(words));

    [Theory]
    [InlineData("show me the save button")]
    [InlineData("where is the file menu")]
    [InlineData("open file explorer")]
    [InlineData("open notepad")]
    [InlineData("show me where the chart is")]
    [InlineData("show that")]
    [InlineData("open it")]
    [InlineData("show me the mail")]
    [InlineData("open the drafting table")]
    [InlineData("draft the chart for leah@example.com")]
    [InlineData("open notes")]
    [InlineData("show drafts")]
    [InlineData("open clock")]
    public void OtherWordsAreNotASavedFile(string words) => Assert.NotEqual("reveal", Tools.Direct(words)?.Action);

    [Fact]
    public void TheDraftJustSavedIsTheOneShownAndBeforeAnyThereIsNone()
    {
        var reveal = Tools.Direct("Show me the draft.")!;
        Assert.Equal((null, "No email drafts yet. After a chart, say “draft the chart for” and an email address."),
            Tools.Reveal(reveal, new[] { scratch }));
        string picture = Path.Combine(scratch, "Bar chart 1a2b.png");
        File.WriteAllBytes(picture, new byte[] { 1, 2, 3 });
        var older = MailDraftBuilder.WriteUnsentDraft("leah@example.com", "Visitors", "Here is the chart for review.", picture,
            "image/png", true, new HashSet<string>(), scratch);
        File.SetLastWriteTimeUtc(older.DraftURL, DateTime.UtcNow.AddMinutes(-5));
        var draft = MailDraftBuilder.WriteUnsentDraft("leah@example.com", "Visitors", "Here is the chart for review.", picture,
            "image/png", true, new HashSet<string>(), scratch);
        Assert.Equal((draft.DraftURL, "Here are your email drafts"), Tools.Reveal(reveal, new[] { scratch }));
    }

    // The words for saved files come second to an installed app of exactly that name, and pointing and
    // the reopening of a closed draft keep their own words.
    [Theory]
    [InlineData("open Notes", true, "open Notes")]
    [InlineData("open the notes", true, "open Notes")]
    [InlineData("open the notes", false, "direct open the notes")]
    [InlineData("open my notes", false, "direct open my notes")]
    [InlineData("show my notes", true, "direct show my notes")]
    [InlineData("Show me the draft.", true, "direct Show me the draft.")]
    [InlineData("Where is the draft?", false, "direct Where is the draft?")]
    [InlineData("open the clock", false, "direct open the clock")]
    public void ASavedFileComesAfterAnAppOfThatName(string words, bool notesInstalled, string call) => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        if (notesInstalled)
            session.Apps = () => AppCatalog.Merged(new[] { new AppEntry("Notes", @"C:\Apps\Notes\notes.exe", new Uri(@"C:\Apps\Notes\notes.exe")) },
                Array.Empty<AppEntry>(), AppCatalog.BuiltInKnown);
        session.Submit(words);
        await session.Current.Settled(desktop.Clock);
        Assert.Equal(new[] { call }, desktop.Calls);
    });

    [Fact]
    public void ShowMeTheDraftRevealsTheDraftJustSavedAndSaysWhenThereIsNone() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        Step? asked = null;
        desktop.Tool = (step, _) =>
        {
            asked = step;
            var (file, reply) = Tools.Reveal(step, new[] { scratch });
            return file == null ? throw new UserIssue(reply) : new Result(reply + " · " + Path.GetFileName(file));
        };
        session.Submit("Show me the draft.");
        await session.Current.Settled(desktop.Clock);
        Assert.Equal(new Step("reveal", Text: "email drafts"), asked);
        Assert.Equal("No email drafts yet. After a chart, say “draft the chart for” and an email address.", session.Current.Error);

        string picture = Path.Combine(scratch, "Bar chart 1a2b.png");
        File.WriteAllBytes(picture, new byte[] { 1, 2, 3 });
        var draft = MailDraftBuilder.WriteUnsentDraft("leah@example.com", "Visitors", "Here is the chart for review.", picture,
            "image/png", true, new HashSet<string>(), scratch);
        session.Submit("Show me the draft.");
        await session.Current.Settled(desktop.Clock);
        Assert.Null(session.Current.Error);
        Assert.Equal("Here are your email drafts · " + Path.GetFileName(draft.DraftURL), session.Reply?.Text);
    });

    [Fact]
    public void PointingAndReopeningADraftKeepTheirWords() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Controls.Add(new FakeControl { Name = "Save" });
        session.Submit("Where is the Save button?");
        await session.Current.Settled(desktop.Clock);
        Assert.Equal("Located Save", session.Reply?.Text);
        session.Submit("open the draft");
        await session.Current.Settled(desktop.Clock);
        Assert.DoesNotContain(desktop.Calls, call => call.StartsWith("direct"));
    });
}
