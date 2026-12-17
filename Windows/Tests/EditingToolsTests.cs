using System.Globalization;

namespace Airglide;

file sealed class MockShortcutHost : ShortcutHostAdapter
{
    public List<string> Installed = new();
    public ShortcutRunOutcome Outcome = new ShortcutRunOutcome.PermissionRequired("Allow Shortcuts to access macstories.net?");
    public string? LastRunName;

    public Task<IReadOnlyList<string>> ListInstalledShortcuts(CancellationToken token = default) =>
        Task.FromResult<IReadOnlyList<string>>(Installed);

    public Task<ShortcutRunOutcome> RunShortcut(string name, CancellationToken token = default)
    {
        LastRunName = name;
        return Task.FromResult(Outcome);
    }
}

/// Stands in for ffmpeg so the editing flow is proven on systems without media tools.
/// A clip is a small text file that records its length and whether it has sound.
file sealed class ScriptedMovieEngine : IMovieEngine
{
    public static void WriteClip(string path, double duration, bool audio = true) =>
        File.WriteAllText(path, FormattableString.Invariant($"clip {duration} {(audio ? 1 : 0)}"));

    public Task<MovieProbe> Probe(string path, CancellationToken token)
    {
        string[] parts = File.ReadAllText(path).Split(' ');
        if (parts.Length != 3 || parts[0] != "clip") throw new UserIssue("ffprobe could not process the media.");
        return Task.FromResult(new MovieProbe(double.Parse(parts[1], CultureInfo.InvariantCulture), true, 320, 180, parts[2] == "1"));
    }

    public Task<byte[]> Frame(string path, Movie edit, CancellationToken token) => Task.FromResult(new byte[] { 0xFF, 0xD8 });
    public Task<byte[]> Strip(string path, double length, CancellationToken token) => Task.FromResult(new byte[] { 0xFF, 0xD8 });

    public async Task Export(string source, Movie state, bool hasAudio, string destination, CancellationToken token)
    {
        var probe = await Probe(source, token);
        await Task.Delay(120, token);
        WriteClip(destination, probe.Duration - state.Start, hasAudio);
    }

    public Task<bool> Decodes(string path, CancellationToken token) => Task.FromResult(true);
}

public class EditingToolsTests : IDisposable
{
    readonly string tempDir = Path.Combine(Path.GetTempPath(), "airglide-editing-" + Guid.NewGuid().ToString("N"));
    static readonly DesktopDisplay display = new(1, new CGRect(0, 0, 1920, 1080));

    public EditingToolsTests() => Directory.CreateDirectory(tempDir);

    public void Dispose()
    {
        try { Directory.Delete(tempDir, true); } catch (IOException) { }
    }

    async Task<string> MakeSyntheticClip(string name, double durationSeconds, bool real)
    {
        string url = Path.Combine(tempDir, name);
        if (!real)
        {
            ScriptedMovieEngine.WriteClip(url, durationSeconds);
            return url;
        }
        string length = durationSeconds.ToString(CultureInfo.InvariantCulture);
        await LocalProcess.Ffmpeg.Run(new[]
        {
            "-v", "error", "-y",
            "-f", "lavfi", "-i", $"testsrc=duration={length}:size=320x180:rate=24",
            "-f", "lavfi", "-i", $"sine=frequency=440:duration={length}",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-shortest", url
        });
        return url;
    }

    string MakeUnderexposedPhoto(string name)
    {
        string url = Path.Combine(tempDir, name);
        const int width = 160, height = 120;
        var image = new Raster(width, height);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            double dx = (x + 0.5 - 80) / 40, dy = (y + 0.5 - 60) / 40;
            double[] color = dx * dx + dy * dy <= 1 ? new[] { 0.24, 0.22, 0.20 } : new[] { 0.14, 0.15, 0.17 };
            int i = (y * width + x) * 4;
            for (int c = 0; c < 3; c++) image.Pixels[i + c] = (byte)Math.Round(color[c] * 255);
            image.Pixels[i + 3] = 255;
        }
        File.WriteAllBytes(url, image.ToPng());
        return url;
    }

    // MARK: - Contract: Strict Accepts

    [Fact]
    public void TestAcceptsIsStrictAndActionable()
    {
        Assert.True(EditingTools.Accepts("Open the shader tool"));
        Assert.True(EditingTools.Accepts("have it rotate across different axes"));
        Assert.True(EditingTools.Accepts("Make a two-by-two grid"));
        Assert.True(EditingTools.Accepts("Make a new square document"));
        Assert.True(EditingTools.Accepts("Could you draw a clock"));
        Assert.True(EditingTools.Accepts("Draw clock."));
        Assert.True(EditingTools.Accepts("draw an analogue clock"));
        Assert.True(EditingTools.Accepts("Draw the analog clock!"));
        Assert.True(EditingTools.Accepts("draw  an  analog  clock"));
        Assert.True(EditingTools.Accepts("Make that the current time"));
        Assert.True(EditingTools.Accepts("Can you move the seconds hand?"));
        Assert.True(EditingTools.Accepts("Let's export this and title it I Love Me"));
        Assert.True(EditingTools.Accepts("No, I don't like that. Go back."));
        Assert.True(EditingTools.Accepts("I want you to create a shortcut to get the latest items from the MacStories RSS feed"));
        Assert.True(EditingTools.Accepts("Go to an online editor and edit this photo /tmp/dog.png"));

        Assert.False(EditingTools.Accepts("What is a shader?"));
        Assert.False(EditingTools.Accepts("How do I create a shortcut?"));
        Assert.False(EditingTools.Accepts("Don't raise the volume by two."));
        Assert.False(EditingTools.Accepts("Never export this video."));
        Assert.False(EditingTools.Accepts("What's the weather in Chicago?"));
    }

    // MARK: - Accessible editing, relative values, pauses and undo

    [Fact]
    public void TestAccessibleMovieEditParsing()
    {
        Assert.Equal(Edit.Seek(950), Edit.Parse("15:50", null));
        Assert.Equal(Edit.Seek(100), Edit.Parse("Um... go to 1:40", null));
        Assert.Equal(Edit.Adjust(Adjustment.Zoom, 15, true), Edit.Parse("Zoom on Danny", null));
        Assert.Equal(Edit.Adjust(Adjustment.Zoom, 10, true), Edit.Parse("Go ten more", Adjustment.Zoom));
        Assert.Equal(Edit.Undo, Edit.Parse("No, I don't like that. Go back.", Adjustment.Saturation));
        Assert.Equal(Edit.Adjust(Adjustment.Volume, 2, true), Edit.Parse("Raise Steve's audio by two", null));
        Assert.Null(Edit.Parse("Don't raise the volume by two", Adjustment.Volume));

        var sequence = Edit.ParseSequence("saturation 130 and exposure one", null);
        Assert.Equal(new[]
        {
            Edit.Adjust(Adjustment.Saturation, 130, false),
            Edit.Adjust(Adjustment.Exposure, 1, false)
        }, sequence);
    }

    [Fact]
    public Task TestMovieEditingExportCancelRetryAndVerify() => MovieEditingExportCancelRetryAndVerify(false);

    /// The same conversation against the real media tools, on systems that have them.
    [Fact]
    public async Task TestMovieEditingWithInstalledMediaTools()
    {
        if (!FfmpegEngine.Installed) return;
        await MovieEditingExportCancelRetryAndVerify(true);
    }

    async Task MovieEditingExportCancelRetryAndVerify(bool real)
    {
        string clipA = await MakeSyntheticClip("ClipA.mp4", 3.0, real);
        string clipB = await MakeSyntheticClip("ClipB.mp4", 2.0, real);

        var tools = new EditingTools(tempDir, headlessMovie: true, movieEngine: real ? null : new ScriptedMovieEngine());
        try
        {
            string opened = await tools.Perform($"open clip {clipA}", display);
            Assert.Contains("ClipA", opened);

            await tools.Perform("go to 0:01", display);
            Assert.Equal(1.0, tools.Studio.State.Position, 2);

            await tools.Perform("Cut there", display);
            Assert.Equal(1.0, tools.Studio.State.Start, 2);

            await tools.Perform("Zoom on Danny", display);
            await tools.Perform("Go ten more", display);
            Assert.Equal(125.0, tools.Studio.State.Zoom, 2);
            Assert.Equal(Adjustment.Zoom, tools.Studio.State.Last);

            await tools.Perform("saturation 130 and exposure one", display);
            Assert.Equal(130.0, tools.Studio.State.Saturation, 2);
            Assert.Equal(1.0, tools.Studio.State.Exposure, 2);

            await tools.Perform("No, I don't like that. Go back.", display);
            Assert.Equal(0.0, tools.Studio.State.Exposure, 2);
            Assert.Equal(130.0, tools.Studio.State.Saturation, 2);

            // Premature export -> cancel -> retry with corrected title "I Love Me"
            var prematureTask = tools.Perform("Export as Premature Draft", display);
            await Task.Delay(25);
            string? canceledTitle = tools.Studio.CancelExport();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prematureTask);
            Assert.Equal("Premature Draft", canceledTitle);
            Assert.Equal(new ExportJobStatus.Canceled("Premature Draft"), tools.Studio.ExportStatus);
            Assert.False(File.Exists(Path.Combine(tempDir, "Premature Draft.mp4")));
            Assert.Empty(Directory.GetFiles(tempDir, ".*.mp4"));

            string exportReply = await tools.Perform("Let's export this and title it I Love Me", display);
            Assert.Equal("Saved the movie as I Love Me", exportReply);
            Assert.Equal("I Love Me.mp4", Path.GetFileName(tools.Studio.LastExportReport?.Url));
            Assert.Equal("Premature Draft", tools.Studio.LastExportReport?.CanceledPriorTitle);
            Assert.False(File.Exists(Path.Combine(tempDir, "Sequence.mp4")));
            var report = Assert.IsType<ExportReport>(tools.Studio.LastExportReport);
            Assert.True(report.IsPlayable);
            Assert.True(report.HasVideo);
            Assert.True(report.HasAudio);
            Assert.InRange(report.Duration, 2.0 - 0.35, 2.0 + 0.35);
            Assert.True(File.Exists(report.Url));

            string verifiedReply = await tools.Perform("verify export", display);
            Assert.Contains("I Love Me.mp4", verifiedReply);
            Assert.Contains("audio ok", verifiedReply);

            string playReply = await tools.Perform("Play it", display);
            Assert.Contains("Playing I Love Me.mp4", playReply);
            Assert.NotNull(tools.Studio.Player);

            // Changed target resets clip state cleanly
            string switched = await tools.Perform($"open clip {clipB}", display);
            Assert.Contains("ClipB", switched);
            Assert.Equal(100.0, tools.Studio.State.Zoom);
            Assert.Null(tools.Studio.Exported);
        }
        finally { tools.Close(); }
    }

    // MARK: - Shader code and live visual iteration

    [Fact]
    public async Task TestShaderIterationGridCountAndSeparateSave()
    {
        var tools = new EditingTools(tempDir);

        await tools.Perform("Open the shader tool", display);
        await tools.Perform("Use reds and blues for the shader", display);
        await tools.Perform("Have it rotate across different axes", display);
        string gridReply = await tools.Perform("Make a two-by-two grid", display);

        var verification = tools.Shader.Verify();
        Assert.Equal(2, verification.GridColumns);
        Assert.Equal(2, verification.GridRows);
        Assert.Equal(4, verification.ExpectedFormCount);
        Assert.Equal(4, verification.RenderedFormCount);
        Assert.Equal(new[] { ShaderAxis.X, ShaderAxis.Y, ShaderAxis.Z }, verification.RotationAxes);
        Assert.True(verification.CodeMatchesState);
        Assert.False(verification.IsSaved);
        Assert.Contains("4/4 forms", gridReply);

        // Undo reverts grid back to 1x1
        await tools.Perform("Go back", display);
        Assert.Equal(1, tools.Shader.State.ExpectedFormCount);

        // Re-apply 2x2 and save separately
        await tools.Perform("Make a 2x2 grid", display);
        string saveReply = await tools.Perform("Save shader as StageGrid", display);
        Assert.Contains("StageGrid.glsl", saveReply);
        var savedVerification = tools.Shader.Verify();
        Assert.True(savedVerification.IsSaved);
        Assert.True(File.Exists(Assert.IsType<string>(savedVerification.SavedURL)));
    }

    // MARK: - Vector clock, timed repeated edits, cancellation and reopen

    [Fact]
    public async Task ClockTimesAreReadTheWaySpeechIsWritten()
    {
        var tools = new EditingTools(tempDir);
        await tools.Perform("Make a new square document 600", display);
        await tools.Perform("Draw clock.", display);
        Assert.Equal(12, tools.Vector.InspectClock().NumeralCount);
        foreach (string spoken in new[] { "Set the clock to 10:10", "Set the clock to 10.10", "set the clock to 10 10", "Set the clock to 10/10",
            "Set the clock to 1010", "Set the clock to 10:10am", "Set the clock to 10.10 p.m.", "Set the clock to ten ten" })
        {
            await tools.Perform("Set clock to 3:00", display);
            await tools.Perform(spoken, display);
            var clock = tools.Vector.InspectClock();
            Assert.Equal(60.0, clock.MinuteAngleDegrees ?? -1, 1);
            Assert.Equal(305.0, clock.HourAngleDegrees ?? -1, 1);
        }
        await tools.Perform("Set the clock to 905", display);
        Assert.Equal(30.0, tools.Vector.InspectClock().MinuteAngleDegrees ?? -1, 1);
        await tools.Perform("Set the clock to eleven forty-five", display);
        Assert.Equal(270.0, tools.Vector.InspectClock().MinuteAngleDegrees ?? -1, 1);
        // Digits that are no time are not taken for one.
        Assert.False(EditingTools.Accepts("Set the clock to 1075"));
    }

    [Fact]
    public async Task TestVectorClockTimedEditsCancelAndReopen()
    {
        var tools = new EditingTools(tempDir) { SecondsHandStepInterval = TimeSpan.FromMilliseconds(10) };

        string squareReply = await tools.Perform("Make a new square document 675", display);
        Assert.Equal("Made a new square document", squareReply);
        Assert.Equal((675.0, 675.0), (tools.Vector.InspectClock().Width, tools.Vector.InspectClock().Height));

        string drawReply = await tools.Perform("Could you draw a clock", display);
        Assert.Equal("Drew a clock", drawReply);
        Assert.Equal(12, tools.Vector.InspectClock().NumeralCount);

        Assert.Equal("Set the clock to 11:08", await tools.Perform("Set clock to 11:08", display));
        var inspection = tools.Vector.InspectClock();
        Assert.True(inspection.IsSquare);
        Assert.Equal(12, inspection.NumeralCount);
        Assert.Equal(334.0, inspection.HourAngleDegrees ?? -1, 1);
        Assert.Equal(48.0, inspection.MinuteAngleDegrees ?? -1, 1);
        Assert.True(inspection.IsModified);

        // Save and verify reopened SVG
        string saveReply = await tools.Perform("Save clock as Swiss Railway Clock", display);
        Assert.Equal("Saved the clock as Swiss Railway Clock", saveReply);
        Assert.Equal("Swiss Railway Clock.svg", Path.GetFileName(tools.Vector.SavedURL));
        Assert.False(tools.Vector.IsModified);

        // Add fine ticks and run 9 timed seconds-hand edits
        await tools.Perform("Add fine ticks", display);
        Assert.Equal(60, tools.Vector.InspectClock().FineTickCount);

        string moveReply = await tools.Perform("Can you move the seconds hand?", display);
        Assert.Equal("Moved the seconds hand 9 seconds", moveReply);
        Assert.True(tools.Vector.IsModified);
        Assert.EndsWith("*", tools.Vector.DisplayTitle);
        Assert.Equal("second-hand", tools.Vector.State.SelectedID);
        Assert.Equal(9, tools.Vector.TimedRecords.Count);

        // Reopen saved file separately -> reports unsaved local edits honestly
        string verifyReply = await tools.Perform("Reopen clock", display);
        Assert.Equal("Reopened Swiss Railway Clock.svg, and the clock has newer changes", verifyReply);

        // Cancellation during timed movement stops promptly and preserves modified marker & selection
        tools.SecondsHandStepInterval = TimeSpan.FromMilliseconds(80);
        using var cancel = new CancellationTokenSource();
        var timedTask = tools.Perform("Move the seconds hand 20", display, cancel.Token);
        await Task.Delay(30);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => timedTask);
        Assert.True(tools.Vector.IsModified);
        Assert.Equal("second-hand", tools.Vector.State.SelectedID);
        Assert.InRange(tools.Vector.TimedRecords.Count, 10, 28);
    }

    // MARK: - Shortcut workflow creation and permission separation

    [Fact]
    public async Task TestShortcutsCreationPermissionAndDenial()
    {
        var mock = new MockShortcutHost { Installed = { "Morning Brief" } };
        var tools = new EditingTools(tempDir, mock);

        string created = await tools.Perform(
            "I want you to create a shortcut to get the latest items from the MacStories RSS feed", display);
        Assert.Contains("MacStories RSS", created);
        Assert.Contains("https://www.macstories.net/feed/", created);
        string savedURL = Assert.IsType<string>(tools.Shortcut?.SavedURL);
        var verified = ShortcutWorkflow.VerifyExportedPlist(savedURL);
        Assert.Equal(new[]
        {
            "is.workflow.actions.downloadurl",
            "is.workflow.actions.rss",
            "is.workflow.actions.showresult"
        }, verified.ActionIdentifiers);

        // Permission prompt separated from feed items
        mock.Outcome = new ShortcutRunOutcome.PermissionRequired("Allow MacStories RSS to connect to macstories.net?");
        string permReply = await tools.Perform("Run shortcut MacStories RSS", display);
        Assert.Contains("paused for system permission", permReply);
        Assert.Equal(mock.Outcome, tools.LastShortcutOutcome);
        Assert.Equal("MacStories RSS", mock.LastRunName);

        // Denied access throws UserIssue
        mock.Outcome = new ShortcutRunOutcome.Denied("User declined privacy prompt.");
        var issue = await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Run shortcut MacStories RSS", display));
        Assert.Contains("denied", issue.Message);

        // Approved run returns items truthfully
        mock.Outcome = new ShortcutRunOutcome.Completed(new[] { "Item 1", "Item 2", "Item 3" }, "Item 1\nItem 2\nItem 3");
        string okReply = await tools.Perform("Run shortcut MacStories RSS", display);
        Assert.Contains("returned 3 items", okReply);

        // Live read-only check of the real adapter
        var liveAdapter = new WindowsShortcutsAdapter();
        await liveAdapter.ListInstalledShortcuts();
    }

    // MARK: - Non-destructive photo editing, overexposure refinement and save verification

    [Fact]
    public async Task TestPhotoEditingLayersRefinementAndReopenVerification()
    {
        string photoURL = MakeUnderexposedPhoto("underexposed-dog.png");
        var tools = new EditingTools(tempDir);

        string edited = await tools.Perform($"Go to an online editor and edit this photo {photoURL}", display);
        Assert.Contains("photopea.com", edited);
        var doc = Assert.IsType<PhotoDocument>(tools.Photo);
        var initialInspection = doc.Render().Inspection;
        Assert.True(initialInspection.EditedMeanLuminance > initialInspection.OriginalMeanLuminance);
        Assert.True(doc.IsModified);

        // Push exposure too far -> detect overexposure -> refine
        doc.AddLayer(new AdjustmentLayer("Excessive Boost", new AdjustmentLayerKind.Exposure(4.2)));
        var overInspection = doc.Render().Inspection;
        Assert.True(overInspection.IsOverexposed);

        string refined = await tools.Perform("It is overexposed, darken the photo", display);
        var refinedInspection = doc.Render().Inspection;
        Assert.True(refinedInspection.EditedMeanLuminance < overInspection.EditedMeanLuminance);
        Assert.Contains("luminance", refined);

        // Layer visibility toggle
        await tools.Perform("Hide layer Curves Brighten", display);
        Assert.False(doc.Layers.First(layer => layer.Name == "Curves Brighten").Visible);
        await tools.Perform("Show layer Curves Brighten", display);
        Assert.True(doc.Layers.First(layer => layer.Name == "Curves Brighten").Visible);

        // Separate save and independent reopen verification
        string savedReply = await tools.Perform("Save photo as Dog Corrected", display);
        Assert.Contains("Dog Corrected.png", savedReply);
        Assert.False(doc.IsModified);
        var reopened = PhotoDocument.ReopenAndVerify(Assert.IsType<string>(doc.SavedURL));
        Assert.Equal(160, reopened.Width);
        Assert.Equal(120, reopened.Height);

        // Missing file fails truthfully with UserIssue
        var issue = await Assert.ThrowsAsync<UserIssue>(() => tools.Perform("Edit photo /nonexistent/path/missing.png", display));
        Assert.Contains("Could not read image", issue.Message);
    }
}
