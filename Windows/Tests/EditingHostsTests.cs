using System.Net;

namespace Airglide;

file sealed class FeedHandler : HttpMessageHandler
{
    public HttpStatusCode Status = HttpStatusCode.OK;
    public string Body = "";
    public Uri? Asked;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Asked = request.RequestUri;
        return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
    }
}

public class EditingHostsTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "airglide-hosts-" + Guid.NewGuid().ToString("N"));

    public EditingHostsTests() => Directory.CreateDirectory(folder);

    public void Dispose()
    {
        try { Directory.Delete(folder, true); } catch (IOException) { }
    }

    [Fact]
    public void PicturesSurviveBeingWrittenAndRead()
    {
        var image = new Raster(7, 5);
        for (int i = 0; i < image.Pixels.Length; i++) image.Pixels[i] = (byte)(i * 37 + i / 4);
        byte[] png = image.ToPng();
        Assert.True(Raster.IsPng(png));
        var reopened = Raster.FromPng(png);
        Assert.NotNull(reopened);
        Assert.Equal((7, 5), (reopened!.Width, reopened.Height));
        Assert.Equal(image.Pixels, reopened.Pixels);
        Assert.Null(Raster.FromPng(new byte[] { 1, 2, 3 }));
        Assert.Null(Raster.FromPng(png[..40]));
        Assert.Throws<UserIssue>(() => new Raster(0, 4));
    }

    [Fact]
    public void PhotosThatAreNotPicturesAreRefused()
    {
        string text = Path.Combine(folder, "notes.png");
        File.WriteAllText(text, "not a picture");
        var saved = PhotoDocument.Decoder;
        PhotoDocument.Decoder = _ => null;
        try
        {
            if (LocalProcess.Ffmpeg.Executable() == null)
                Assert.Equal("Select a valid image file.", Assert.Throws<UserIssue>(() => new PhotoDocument(text)).Message);
            PhotoDocument.Decoder = _ => new Raster(2, 2, new byte[] { 255, 255, 255, 255, 255, 255, 255, 255, 0, 0, 0, 255, 0, 0, 0, 255 });
            var doc = new PhotoDocument(text);
            var inspection = doc.Render().Inspection;
            Assert.Equal((2, 2, 0.5), (inspection.Width, inspection.Height, inspection.OriginalMeanLuminance));
            Assert.Equal("Photo 2x2 · layers 0/0 visible · luminance 0.50 -> 0.50 (overexposed warning) · unchanged", inspection.Summary);
            Assert.Throws<UserIssue>(() => doc.Undo());
            Assert.Throws<UserIssue>(() => doc.SetLayerVisibility("curves", false));
            Assert.Throws<UserIssue>(() => doc.SetApprovedWebEditor(new Uri("http://www.photopea.com")));
        }
        finally { PhotoDocument.Decoder = saved; }
    }

    [Fact]
    public void ToneCurvesPassThroughTheirPoints()
    {
        var curve = ToneCurve.BrightenUnderexposed;
        Assert.Equal(0.04, curve.At(0), 6);
        Assert.Equal(0.38, curve.At(0.25), 6);
        Assert.Equal(0.66, curve.At(0.5), 6);
        Assert.Equal(0.85, curve.At(0.75), 6);
        Assert.Equal(0.98, curve.At(1), 6);
        Assert.Equal(0.98, curve.At(4), 6);
        for (double x = 0; x <= 1; x += 0.05) Assert.Equal(x, ToneCurve.Neutral.At(x), 6);
        Assert.Equal(0.5, new AdjustmentLayer("Soft", new AdjustmentLayerKind.Contrast(1), opacity: 0.5).Opacity);
        Assert.Equal(1, new AdjustmentLayer("Loud", new AdjustmentLayerKind.Saturation(2), opacity: 7).Opacity);
    }

    [Fact]
    public void ShaderCodeFollowsItsState()
    {
        var shader = new ShaderDocument();
        Assert.Contains("// StageShader · palette: monochrome", shader.SourceCode);
        Assert.Contains("vec2 grid = vec2(1.0, 1.0);", shader.SourceCode);
        Assert.Contains("vec3 primary = vec3(0.92, 0.92, 0.94);", shader.SourceCode);
        Assert.Equal("Shader 1x1 grid (1/1 forms) · axes [z] · palette monochrome · unsaved", shader.Verify().Summary);
        shader.Update(state => state with { GridColumns = 3, GridRows = 2, Palette = ShaderPalette.Warm });
        var verified = shader.Verify();
        Assert.Equal((6, 6, true), (verified.ExpectedFormCount, verified.RenderedFormCount, verified.CodeMatchesState));
        Assert.Throws<UserIssue>(() => shader.Update(state => state with { GridColumns = 7 }));
        Assert.Throws<UserIssue>(() => shader.Update(state => state with { RotationAxes = Array.Empty<ShaderAxis>() }));
        Assert.Equal(3, shader.State.GridColumns);
        shader.Undo();
        Assert.Equal(1, shader.State.ExpectedFormCount);
        Assert.Throws<UserIssue>(() => shader.Undo());
        var (code, preview) = shader.Save(folder);
        Assert.Equal(("StageShader.glsl", "StageShader.png"), (Path.GetFileName(code), Path.GetFileName(preview)));
        Assert.Equal(shader.SourceCode, File.ReadAllText(code));
        Assert.Equal((384, 384), (Raster.FromPng(File.ReadAllBytes(preview))!.Width, Raster.FromPng(File.ReadAllBytes(preview))!.Height));
    }

    [Fact]
    public async Task ClockHandsMoveOnRequestAndUndo()
    {
        var clock = new VectorDocument();
        Assert.Throws<UserIssue>(() => clock.AddFineTicks());
        await Assert.ThrowsAsync<UserIssue>(() => clock.MoveSecondsHand());
        clock.DrawAnalogClock(3, 30, 15);
        var drawn = clock.InspectClock();
        Assert.Equal((true, 17, 12, "center-hub"), (drawn.IsSquare, drawn.IndividualObjectCount, drawn.NumeralCount, drawn.SelectedID));
        Assert.Equal((105.0, 181.5, 90.0), (drawn.HourAngleDegrees, drawn.MinuteAngleDegrees, drawn.SecondAngleDegrees));
        var stamps = new Queue<DateTimeOffset>(Enumerable.Range(0, 3).Select(i => DateTimeOffset.UnixEpoch.AddSeconds(i)));
        var records = await clock.MoveSecondsHand(3, TimeSpan.Zero, stamps.Dequeue);
        Assert.Equal(new[] { 96.0, 102.0, 108.0 }, records.Select(record => record.AngleDegrees));
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(2), records[2].WallTime);
        Assert.Throws<UserIssue>(() => clock.SetClockTime(24, 0));
        await Assert.ThrowsAsync<UserIssue>(() => clock.MoveSecondsHand(61));
        clock.Undo();
        Assert.Equal(90.0, clock.InspectClock().SecondAngleDegrees);
        string url = clock.Save(folder, "station clock");
        Assert.Equal("Station Clock.svg", Path.GetFileName(url));
        Assert.Equal("Station Clock.svg", clock.DisplayTitle);
        var reopened = VectorDocument.ReopenAndVerify(url);
        Assert.Equal((675.0, 675.0, true, 17, 12, 90.0),
            (reopened.Width, reopened.Height, reopened.IsSquare, reopened.ObjectIDs.Count, reopened.NumeralCount, reopened.SecondHandRotation));
        Assert.Contains("<line id=\"second-hand\" data-label=\"Seconds Hand\" data-rotation=\"90.00\"", File.ReadAllText(url));
        File.WriteAllText(url, "<svg>");
        Assert.Throws<UserIssue>(() => VectorDocument.ReopenAndVerify(url));
    }

    [Fact]
    public async Task InstalledShortcutsRunTheirFeed()
    {
        string installed = Path.Combine(folder, "Shortcuts"), drafts = Path.Combine(folder, "Drafts");
        var handler = new FeedHandler
        {
            Body = "<?xml version=\"1.0\"?><!DOCTYPE rss><rss><channel><title>Feed</title>" +
                string.Concat(Enumerable.Range(1, 4).Select(i => $"<item><title> Story {i} </title></item>")) + "</channel></rss>"
        };
        var adapter = new WindowsShortcutsAdapter(installed, handler);
        Assert.Empty(await adapter.ListInstalledShortcuts());
        var workflow = ShortcutWorkflow.RssReader("Morning Brief", new Uri("https://example.org/feed.xml"), 3);
        string draft = workflow.ExportPlist(drafts);
        Assert.Equal("Morning Brief.shortcut", Path.GetFileName(draft));
        Assert.Contains("<!DOCTYPE plist PUBLIC", File.ReadAllText(draft));

        // A created workflow is not installed until its file is in the Shortcuts folder.
        var waiting = await adapter.RunShortcut("Morning Brief");
        Assert.IsType<ShortcutRunOutcome.PermissionRequired>(waiting);
        Assert.Null(handler.Asked);

        workflow.ExportPlist(installed);
        File.WriteAllText(Path.Combine(installed, "Broken.shortcut"), "<plist><dict/></plist>");
        Assert.Equal(new[] { "Morning Brief" }, await adapter.ListInstalledShortcuts());
        var done = Assert.IsType<ShortcutRunOutcome.Completed>(await adapter.RunShortcut("Morning Brief"));
        Assert.Equal(new[] { "Story 1", "Story 2", "Story 3" }, done.Items);
        Assert.Equal("Story 1\nStory 2\nStory 3", done.RawOutput);
        Assert.Equal("https://example.org/feed.xml", handler.Asked?.AbsoluteUri);

        handler.Status = HttpStatusCode.Forbidden;
        Assert.IsType<ShortcutRunOutcome.Denied>(await adapter.RunShortcut("Morning Brief"));
        handler.Status = HttpStatusCode.InternalServerError;
        await Assert.ThrowsAsync<UserIssue>(() => adapter.RunShortcut("Morning Brief"));
        handler.Status = HttpStatusCode.OK;
        handler.Body = "not a feed";
        await Assert.ThrowsAsync<UserIssue>(() => adapter.RunShortcut("Morning Brief"));

        Assert.Throws<UserIssue>(() => ShortcutWorkflow.RssReader("Files", new Uri("file:///feed.xml")));
        Assert.Throws<UserIssue>(() => ShortcutWorkflow.VerifyExportedPlist(Path.Combine(installed, "Broken.shortcut")));
        Assert.Equal(new[] { "Entry" }, WindowsShortcutsAdapter.FeedTitles(
            "<feed xmlns=\"http://www.w3.org/2005/Atom\"><entry><title>Entry</title></entry></feed>"));
    }

    [Fact]
    public async Task RequestsWithWindowsPathsAndOtherDomains()
    {
        Assert.True(EditingTools.Accepts(@"open clip C:\Users\me\Videos\trip.mp4"));
        Assert.True(EditingTools.Accepts("open movie \"D:\\My Clips\\first cut.mov\""));
        Assert.True(EditingTools.Accepts(@"Edit this photo \\server\share\dog.png"));
        Assert.False(EditingTools.Accepts("open clip please"));
        Assert.False(EditingTools.Accepts("Explain the shader grid"));
        Assert.False(EditingTools.Accepts("Do not save the shader"));

        var tools = new EditingTools(folder);
        Assert.True(tools.CanContinue("Go back"));
        Assert.False(tools.CanContinue("Tell me a story"));
        await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Go back", default));
        await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("What's the weather in Chicago?", default));
        string missing = Path.Combine(folder, "Photos", "clip.mp4");
        var issue = await Assert.ThrowsAsync<UserIssue>(() => tools.Perform($"open clip \"{missing}\"", default));
        Assert.Equal("Could not read clip at clip.mp4.", issue.Message);
        Assert.Equal(EditingDomain.Movie, tools.ActiveDomain);

        Assert.Equal("Opened shader workspace · Shader 1x1 grid (1/1 forms) · axes [z] · palette monochrome · unsaved",
            await tools.Perform("Open shader", default));
        Assert.Equal(EditingDomain.Shader, tools.ActiveDomain);
        Assert.Contains("3x2 grid (6/6 forms)", await tools.Perform("Make the shader a 3 by 2 grid", default));
        Assert.True(tools.CanContinue("Actually, go back."));
        Assert.StartsWith("Undid shader edit · Shader 1x1 grid", await tools.Perform("Actually, go back.", default));
        Assert.Equal("The clock is not saved yet", await tools.Perform("Verify clock", default));
        Assert.Equal("Set the clock to 11:08", await tools.Perform("Set clock to 11:08", default));
        Assert.Equal((334.0, 48.0, 0.0), (tools.Vector.InspectClock().HourAngleDegrees, tools.Vector.InspectClock().MinuteAngleDegrees,
            tools.Vector.InspectClock().SecondAngleDegrees));
        Assert.Equal("No installed shortcuts found.",
            await new EditingTools(folder, new WindowsShortcutsAdapter(Path.Combine(folder, "None"))).Perform("List shortcuts", default));
        await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Save the photo", default));
        tools.Close();
        Assert.Null(tools.ActiveDomain);
    }
}
