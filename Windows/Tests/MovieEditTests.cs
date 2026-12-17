namespace Airglide;

public class MovieEditTests
{
    [Fact]
    public void ExportsAreNamedCanceledAndVerified()
    {
        Assert.Equal(Edit.Export("I Love Me"), Edit.Parse("Let's export this and title it I Love Me", null));
        Assert.Equal(Edit.Export("I Love Me"), Edit.Parse("Let's export this and title it... I Love Me.", null));
        Assert.Equal(Edit.Export("Fixture"), Edit.Parse("Export this as Fixture", null));
        Assert.Equal(Edit.Export("Sequence"), Edit.Parse("export", null));
        Assert.Equal(Edit.Export("Final Cut"), Edit.Parse("Retry export as final cut.mp4", null));
        Assert.Equal(Edit.Export("Trip 2"), Edit.Parse("export named trip 2", null));
        Assert.Equal(Edit.CancelExport, Edit.Parse("Cancel the export!", null));
        Assert.Equal(Edit.CancelExport, Edit.Parse("stop export", null));
        Assert.Equal(Edit.VerifyExport, Edit.Parse("Reopen the export", null));
        Assert.Null(Edit.Parse("Never export this video", null));
        Assert.Equal("export", Edit.Export("A").Name);
    }

    [Fact]
    public void TitlesAreSafeFileNames()
    {
        Assert.Equal("I Love Me", Edit.SanitizeTitle("  i love   me.MP4 "));
        Assert.Equal("Cut-2 Final_take", Edit.SanitizeTitle("cut-2 final_take"));
        Assert.Equal("Abc", Edit.SanitizeTitle("a/b\\c:*?\"<>|"));
        Assert.Equal("", Edit.SanitizeTitle("..."));
        Assert.Equal(64, Edit.SanitizeTitle(new string('a', 90)).Length);
    }

    [Fact]
    public void NumbersAndTimecodesAreRead()
    {
        Assert.Equal(Edit.Seek(3725), Edit.Parse("jump to 1:02:05", null));
        Assert.Null(Edit.Parse("go to 1:75", null));
        Assert.Equal(Edit.Seek(4), Edit.Parse("Move the playhead to four seconds", null));
        Assert.Equal(Edit.Adjust(Adjustment.Exposure, 1.5, false), Edit.Parse("set exposure to one point five", null));
        Assert.Equal(Edit.Adjust(Adjustment.Exposure, -0.5, false), Edit.Parse("exposure minus half", null));
        Assert.Equal(Edit.Adjust(Adjustment.Volume, -6, true), Edit.Parse("make it quieter by 6db", Adjustment.Volume) ?? Edit.Parse("volume quieter by 6db", null));
        Assert.Equal(Edit.Adjust(Adjustment.Saturation, 150, false), Edit.Parse("Set saturation to 150%", null));
        Assert.Equal(Edit.Adjust(Adjustment.Zoom, 200, false), Edit.Parse("put it at 200", Adjustment.Zoom));
        Assert.Equal(Edit.Adjust(Adjustment.Zoom, -15, true), Edit.Parse("zoom out", null));
        Assert.Null(Edit.Parse("saturation", null));
        Assert.Null(Edit.Parse("stop the volume", null));
        Assert.Equal(Edit.Open, Edit.Parse("Please open the editor", null));
        Assert.Equal(Edit.Cut, Edit.Parse("Trim here.", null));
        Assert.Equal(Edit.Play, Edit.Parse("Play the export", null));
    }

    [Fact]
    public void SequencesKeepTheirContext()
    {
        Assert.Equal(new[] { Edit.Adjust(Adjustment.Zoom, 15, true), Edit.Adjust(Adjustment.Zoom, 10, true) },
            Edit.ParseSequence("Zoom in a little. Go ten more.", null));
        Assert.Equal(new[] { Edit.Adjust(Adjustment.Exposure, 1.5, false) }, Edit.ParseSequence("Set exposure to 1.5.", null));
        Assert.Equal(new[] { Edit.Seek(100) }, Edit.ParseSequence("Um... go to 1:40", null));
        Assert.Equal(new[] { Edit.Export("I Love Me") }, Edit.ParseSequence("Let's export this and title it... I Love Me.", null));
        Assert.Equal(new[] { Edit.Adjust(Adjustment.Zoom, 15, true), Edit.Adjust(Adjustment.Volume, -3, true) },
            Edit.ParseSequence("Zoom in a little. Hmm. Lower the volume by three.", null));
        Assert.Equal(new[] { Edit.Adjust(Adjustment.Saturation, 120, false), Edit.Adjust(Adjustment.Saturation, 10, true) },
            Edit.ParseSequence("saturation 120 and go ten more", null));
        Assert.Equal(new[] { Edit.Undo }, Edit.ParseSequence("No, I don't like that. Go back.", null));
        Assert.Empty(Edit.ParseSequence("What a lovely day", null));
        Assert.Equal(new[] { Edit.Export("I Love Me") }, Edit.ParseSequence("Let's export this and title it I Love Me", null));
        Assert.Equal(new[] { Edit.Cut, Edit.Export("Short Cut") }, Edit.ParseSequence("cut there and export as short cut", null));
        Assert.Equal(new[] { Edit.Seek(4), Edit.Cut }, Edit.ParseSequence("Go to 0:04; cut there", null));
    }

    [Fact]
    public void BarEditsResolveFollowUpsWhenApplied()
    {
        var movie = new Movie().Apply(Edit.Parse("Zoom in a little.")!, 11).Apply(Edit.Parse("Go ten more.")!, 11);
        Assert.Equal(125, movie.Zoom);
        Assert.Equal(Adjustment.Zoom, movie.Last);
        Assert.Null(Edit.Parse("Don't raise the volume by two."));
        Assert.Null(Edit.Parse("go to page 4"));
        Assert.Null(Edit.Parse("15:50"));
        Assert.Equal(Edit.Seek(100), Edit.Parse("Put the playhead at 1 minute and 40 seconds."));
        Assert.Equal(Edit.Seek(12), Edit.Parse("Jump to 12"));
        Assert.Throws<UserIssue>(() => movie.Apply(new("zoom", 500), 11));
        Assert.Throws<UserIssue>(() => new Movie().Apply(Edit.Parse("Go ten more.")!, 11));
        Assert.Equal(new Edit("zoom", 15, true), Edit.Adjust(Adjustment.Zoom, 15, true));
        Assert.Equal((100, 400, "%"), Edit.Controls["zoom"]);
    }

    [Fact]
    public void StateReportsEditsAndFilters()
    {
        var state = new Movie().Apply(Edit.Seek(2.5), 10, out string seek);
        Assert.Equal("Moved the playhead to 2.5 seconds", seek);
        state = state.Apply(Edit.Cut, 10, out string cut);
        Assert.Equal("Trimmed the clip to 7.5 seconds", cut);
        Assert.Throws<UserIssue>(() => state.Apply(Edit.Cut, 10));
        state = state.Apply(Edit.Adjust(Adjustment.Zoom, 15, true), 10, out string zoom);
        Assert.Equal("Set zoom to 115%", zoom);
        state = state.Apply(Edit.Adjust(Adjustment.Exposure, 1, false), 10, out string exposure);
        Assert.Equal("Set exposure to 1 EV", exposure);
        Assert.Equal("scale=ceil(iw*1.15/2)*2:ceil(ih*1.15/2)*2,crop=round(iw/1.15/2)*2:round(ih/1.15/2)*2,eq=saturation=1,exposure=exposure=1",
            state.Filter);
        var issue = Assert.Throws<UserIssue>(() => state.Apply(Edit.Adjust(Adjustment.Volume, 20, false), 10));
        Assert.Equal("Use -60 to 12 for volume.", issue.Message);
        Assert.Equal("Choose a timeline or color adjustment.", Assert.Throws<UserIssue>(() => state.Apply(Edit.Play, 10)).Message);
        Assert.Equal(115, state[Adjustment.Zoom]);
        Assert.Equal(115, state.Value("zoom"));
    }

    [Fact]
    public void ExportReportsSummarizeWhatWasVerified()
    {
        var report = new ExportReport(Path.Combine("out", "I Love Me.mp4"), "I Love Me", 2048, 2.04, 2, true, 320, 180, true, true, null, -0.04);
        Assert.Equal("Verified I Love Me.mp4 · 2.04s · 320x180 · audio ok", report.Summary);
        var silent = report with { HasAudio = false, HasVideo = false, MissingRenderInterval = 0.5, CanceledPriorTitle = "Draft" };
        Assert.Equal("Verified I Love Me.mp4 · 2.04s · no video · no audio track · render delta 0.50s · replaced canceled \"Draft\"", silent.Summary);
    }

    [Fact]
    public async Task EditorRefusesWorkWithoutAClip()
    {
        using var studio = new Studio();
        Assert.False(studio.IsOpen);
        Assert.Equal("Open the editor first.", (await Assert.ThrowsAsync<UserIssue>(() => studio.Perform(Edit.Cut, default))).Message);
        Assert.Equal("No export in progress.", (await Assert.ThrowsAsync<UserIssue>(() => studio.Perform(Edit.CancelExport, default))).Message);
        Assert.Null(studio.CancelExport());
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "Missing.mp4");
        Assert.Equal("Could not read clip at Missing.mp4.", (await Assert.ThrowsAsync<UserIssue>(() => studio.Open(missing, default, true))).Message);
        Assert.Equal("Exported file not found at Missing.mp4.", (await Assert.ThrowsAsync<UserIssue>(() => studio.VerifyExport(missing))).Message);
    }
}
