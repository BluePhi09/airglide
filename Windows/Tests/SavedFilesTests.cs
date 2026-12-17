namespace Airglide;

public class SavedFilesTests : IDisposable
{
    readonly string scratch = Path.Combine(Path.GetTempPath(), "airglide-saved-" + Guid.NewGuid().ToString("N"));
    readonly DateTime start = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    int minutes;

    public void Dispose()
    {
        try { Directory.Delete(scratch, true); } catch (DirectoryNotFoundException) { }
    }

    // Writes a file the way a tool would, each one a minute after the one before.
    string Save(params string[] parts)
    {
        string file = Path.Combine(new[] { scratch }.Concat(parts).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "saved");
        File.SetLastWriteTimeUtc(file, start.AddMinutes(++minutes));
        return file;
    }

    [Theory]
    [InlineData("show my files", "files")]
    [InlineData("show the files", "files")]
    [InlineData("show in explorer", "files")]
    [InlineData("show in file explorer", "files")]
    [InlineData("show my files in file explorer", "files")]
    [InlineData("show my charts", "charts")]
    [InlineData("show the charts in explorer", "charts")]
    [InlineData("show my diagrams", "diagrams")]
    [InlineData("show my clocks", "clocks")]
    [InlineData("show my drafts", "email drafts")]
    [InlineData("show my emails", "email drafts")]
    [InlineData("show my e-mails", "email drafts")]
    [InlineData("show my email drafts", "email drafts")]
    [InlineData("show my movies", "movie exports")]
    [InlineData("show my exports", "movie exports")]
    [InlineData("show my notes", "notes")]
    [InlineData("show my documents", "notes")]
    [InlineData("show my screenshots", "captures")]
    [InlineData("show the last file", "last file")]
    [InlineData("show my latest file", "last file")]
    [InlineData("show that file", "last file")]
    [InlineData("please show my diagrams", "diagrams")]
    public void EachSpokenKindIsKnown(string request, string kind) => Assert.Equal(kind, SavedFiles.Spoken(request)?.Name);

    [Theory]
    [InlineData("show my favorite songs")]
    [InlineData("open notepad")]
    [InlineData("show me the save button")]
    [InlineData("open file explorer")]
    public void OtherWordsAreNotAReveal(string request) => Assert.Null(SavedFiles.Spoken(request));

    [Fact]
    public void DirectNamesTheKindInTheRevealStep()
    {
        Assert.Equal(new Step("reveal"), Tools.Direct("Show my files."));
        Assert.Equal(new Step("reveal", Text: "diagrams"), Tools.Direct("Show my diagrams."));
        Assert.Equal(new Step("reveal", Text: "email drafts"), Tools.Direct("show my emails"));
        Assert.Equal(new Step("reveal", Text: "last file"), Tools.Direct("Show that file!"));
        foreach (var kind in SavedFiles.AllCases)
            Assert.Same(kind, SavedFiles.Kind(Tools.Direct("show my " + (kind == SavedFiles.Last ? "last file" : kind.Name))?.Text));
        Assert.Same(SavedFiles.Files, SavedFiles.Kind(null));
        Assert.Same(SavedFiles.Files, SavedFiles.Kind("anything a model writes"));
    }

    [Fact]
    public void EachKindChoosesItsNewestFile()
    {
        string conversation = "Airglide 1a2b3c", visual = "Visual-4d5e6f";
        string chart = Save(conversation, "Bar chart 1a2b.png");
        string note = Save(conversation, "Notes 3c4d.txt");
        string pie = Save(conversation, "Donut chart 5e6f.png");
        string diagram = Save(visual, "Live-Diagram-0a1b2c.png");
        string capture = Save(visual, "Region-Capture-3d4e5f.png");
        string chartDraft = Save(conversation, "Draft-0a1b2c3d.eml");
        string clip = Save(visual, "Region-Clip-6a7b8c.avi");
        string captureDraft = Save(visual, "Drafts", "Draft-4e5f6a7b.eml");
        string report = Save("Productivity", "Weekly report.rtf");
        Save("Productivity", "Drafts", "draft-1.rtf");
        Save("Productivity", "Drafts", "draft-1.json");
        string mailDraft = Save("Productivity", "Drafts", "draft-1.eml");
        string clock = Save("Swiss Railway Clock.svg");
        string movie = Save("Solar Flare.mp4");
        Save(".5f0c2e94.mp4");
        Save("Notes 9a9a.txt.tmp");
        var folders = new[] { scratch };

        Assert.Equal(movie, SavedFiles.Files.Newest(folders));
        Assert.Equal(movie, SavedFiles.Last.Newest(folders));
        Assert.Equal(pie, SavedFiles.Charts.Newest(folders));
        Assert.Equal(report, SavedFiles.Notes.Newest(folders));
        Assert.Equal(diagram, SavedFiles.Diagrams.Newest(folders));
        Assert.Equal(clock, SavedFiles.Clocks.Newest(folders));
        Assert.Equal(mailDraft, SavedFiles.Drafts.Newest(folders));
        Assert.Equal(movie, SavedFiles.Movies.Newest(folders));
        Assert.Equal(clip, SavedFiles.Captures.Newest(folders));

        // A newer file of one kind changes only that kind's choice.
        File.SetLastWriteTimeUtc(chartDraft, start.AddHours(1));
        Assert.Equal(chartDraft, SavedFiles.Drafts.Newest(folders));
        Assert.Equal(chartDraft, SavedFiles.Files.Newest(folders));
        Assert.Equal(pie, SavedFiles.Charts.Newest(folders));
        File.SetLastWriteTimeUtc(chart, start.AddHours(2));
        Assert.Equal(chart, SavedFiles.Charts.Newest(folders));
        Assert.All(new[] { note, capture, captureDraft }, file => Assert.True(File.Exists(file)));
    }

    [Fact]
    public void AKindWithNothingSavedSaysWhatStartsOne()
    {
        Save("Airglide 1a2b3c", "Bar chart 1a2b.png");
        var folders = new[] { scratch, Path.Combine(scratch, "missing") };
        foreach (var kind in new[] { SavedFiles.Diagrams, SavedFiles.Clocks, SavedFiles.Drafts, SavedFiles.Movies, SavedFiles.Notes, SavedFiles.Captures })
            Assert.Null(kind.Newest(folders));
        Assert.Equal("No diagrams yet. Say “draw what we talk about” to start one.", SavedFiles.Diagrams.None);
        Assert.Equal("No clocks yet. Say “draw a clock”, then “save the clock”.", SavedFiles.Clocks.None);
        Assert.Equal("No email drafts yet. After a chart, say “draft the chart for” and an email address.", SavedFiles.Drafts.None);
        Assert.Equal("Create a chart, document, diagram or clock first.", SavedFiles.Files.None);
        Assert.Null(SavedFiles.Files.Newest(new[] { Path.Combine(scratch, "missing") }));
    }

    [Fact]
    public void FilesDeeperThanThreeFoldersAreNotSearched()
    {
        Save("a", "b", "c", "Notes 1.txt");
        string deep = Save("a", "b", "c", "d", "Notes 2.txt");
        Assert.NotEqual(deep, SavedFiles.Notes.Newest(new[] { scratch }));
    }

    [Theory]
    [InlineData(@"C:\Users\Ana\Downloads\Airglide\Airglide 1a2b3c\Draft-0a1b2c3d.eml",
        @"/select,""C:\Users\Ana\Downloads\Airglide\Airglide 1a2b3c\Draft-0a1b2c3d.eml""")]
    [InlineData(@"C:\Users\Ana\Airglide\Solar Flare, final.mp4", @"/select,""C:\Users\Ana\Airglide\Solar Flare, final.mp4""")]
    [InlineData(@"""C:\Temp\Notes 1.txt""", @"/select,""C:\Temp\Notes 1.txt""")]
    public void FileExplorerGetsThePathQuotedInsideTheSelectArgument(string path, string arguments) =>
        Assert.Equal(arguments, FileReveal.ExplorerArguments(path));

    [Theory]
    [InlineData("show my files")]
    [InlineData("show my diagrams")]
    [InlineData("show my clocks")]
    [InlineData("show my drafts")]
    [InlineData("show my emails")]
    [InlineData("show my movies")]
    [InlineData("show my exports")]
    [InlineData("show my notes")]
    [InlineData("show my documents")]
    [InlineData("show the last file")]
    [InlineData("show that file")]
    public void ARevealGoesToTheLocalToolWithoutAModel(string words) => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        session.Submit(words);
        await session.Current.Settled(desktop.Clock);
        Assert.Equal(new[] { "direct " + words }, desktop.Calls);
        Assert.Null(session.Current.Error);
    });
}
