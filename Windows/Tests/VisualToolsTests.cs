namespace Airglide;

file sealed class StubCaptureProvider : ScreenCaptureProvider
{
    public bool Permitted;
    public int FailCountBeforeSuccess;
    public string FailureMessage;
    public byte[] PngData;
    public CGSize PixelSize;
    public TimeSpan? Delay;
    public int Attempts { get; private set; }

    public StubCaptureProvider(bool permitted = true, int failCountBeforeSuccess = 0, string failureMessage = "Transient capture error",
        byte[]? pngData = null, CGSize? pixelSize = null, TimeSpan? delay = null)
    {
        Permitted = permitted;
        FailCountBeforeSuccess = failCountBeforeSuccess;
        FailureMessage = failureMessage;
        PngData = pngData ?? new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
        PixelSize = pixelSize ?? new CGSize(640, 420);
        Delay = delay;
    }

    public bool HasPermission() => Permitted;

    public async Task<(byte[] PngData, CGSize PixelSize)> CaptureRegion(CGRect normalizedRect, DesktopDisplay display, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Attempts++;
        if (Delay is TimeSpan delay)
        {
            await Task.Delay(delay, token);
            token.ThrowIfCancellationRequested();
        }
        if (!Permitted) throw new UserIssue("Allow screen capture in Settings before capturing a screen region.");
        if (Attempts <= FailCountBeforeSuccess) throw new UserIssue(FailureMessage);
        double width = Math.Max(1, Math.Round(normalizedRect.Width * PixelSize.Width, MidpointRounding.AwayFromZero));
        double height = Math.Max(1, Math.Round(normalizedRect.Height * PixelSize.Height, MidpointRounding.AwayFromZero));
        return (PngData, new CGSize(width, height));
    }
}

file sealed class StubVideoRecorder : RegionVideoRecorder
{
    public double MeasuredDuration;
    public TimeSpan? Delay;
    public List<string> RecordedDestinations { get; } = new();

    public StubVideoRecorder(double measuredDuration = 3.0, TimeSpan? delay = null)
    {
        MeasuredDuration = measuredDuration;
        Delay = delay;
    }

    public async Task<RecordedClip> RecordRegion(CGRect normalizedRect, double duration, DesktopDisplay display, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Delay is TimeSpan delay)
        {
            await Task.Delay(delay, token);
            token.ThrowIfCancellationRequested();
        }
        byte[] bytes = Encoding.UTF8.GetBytes("FAKE-AVI-" + Guid.NewGuid());
        File.WriteAllBytes(destination, bytes);
        RecordedDestinations.Add(destination);
        return new RecordedClip(destination, normalizedRect, duration, MeasuredDuration, bytes.Length,
            Math.Max(1, (int)(MeasuredDuration * 10)), VisualGeometry.Sha256Hex(bytes), true);
    }
}

public sealed class VisualToolsTests : IDisposable
{
    readonly string tempDir;
    static readonly Func<TimeSpan, CancellationToken, Task> noSleep = (_, token) =>
    {
        token.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    };

    public VisualToolsTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "AirglideVisualTests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(tempDir, true); } catch (IOException) { }
    }

    static DesktopDisplay TestDesktop() => new(1, new CGRect(0, 0, 1920, 1080));

    VisualTools MakeTools(ScreenCaptureProvider? capture = null, RegionVideoRecorder? recorder = null,
        Func<TimeSpan, CancellationToken, Task>? sleep = null) =>
        new(capture ?? new StubCaptureProvider(), recorder ?? new StubVideoRecorder(), tempDir, sleep ?? noSleep);

    static async Task<UserIssue> Issue(Func<Task> work) => await Assert.ThrowsAsync<UserIssue>(work);

    // Contract and strict intent parsing

    [Fact]
    public void DiagramTopicsAreHeardWithOrWithoutTheColon()
    {
        foreach (string spoken in new[] { "add to diagram: Model under Speed", "Add to Diagram, Model under Speed", "add to diagram Model under Speed" })
            Assert.Equal(new VisualIntent.AddDiagramTopic("Model", "Speed", false), VisualIntent.Parse(spoken));
        Assert.Equal(new VisualIntent.AddDiagramTopic("Ship it", null, true), VisualIntent.Parse("Add summary to diagram, Ship it"));
        // Live Whisper transcripts.
        Assert.Equal(new VisualIntent.AddDiagramTopic("speech", "voice control", false), VisualIntent.Parse("Add to the diagram, speech under voice control."));
        Assert.Equal(new VisualIntent.AddDiagramTopic("audio", "speech", false), VisualIntent.Parse("Add to diagram audio under speech."));
        Assert.Equal(new VisualIntent.AddDiagramTopic("Latency", null, false), VisualIntent.Parse("diagram topics, Latency."));
        Assert.Equal(new VisualIntent.AddDiagramTopic("Ship it", null, true), VisualIntent.Parse("add red summary to the diagram: Ship it."));
        Assert.Equal(new VisualIntent.AddDiagramTopic("Latency", null, false), VisualIntent.Parse("add  to  the diagram  Latency"));
        foreach (string spoken in new[] { "add to diagram", "Add to the diagram.", "add to diagrams Model", "diagram topics",
                     "Add a diagram of the release flow", "Add the diagram, then export it", "add diagram Latency", "Add a summary to diagram, Ship it" })
            Assert.Null(VisualIntent.Parse(spoken));
        foreach (string spoken in new[] { "Export diagram as PNG", "Export Diagram as PINGE.", "export the diagram as ping", "Export diagram to P.N.G.",
                     "export diagram as an image", "Save diagram as picture!", "Export  diagram as  PNG" })
            Assert.Equal(new VisualIntent.ExportDiagram(DiagramExportFormat.Png), VisualIntent.Parse(spoken));
        Assert.Equal(new VisualIntent.ExportDiagram(DiagramExportFormat.Excalidraw), VisualIntent.Parse("Export diagram."));
        foreach (string spoken in new[] { "add canvas note: Keep it", "Add canvas note, Keep it", "add canvas note Keep it" })
            Assert.Equal(new VisualIntent.AddAnnotation("Keep it", CanvasAnnotation.AnnotationKind.Note), VisualIntent.Parse(spoken));
        Assert.Equal(new VisualIntent.AddAnnotation("Pose approved", CanvasAnnotation.AnnotationKind.Transcript),
            VisualIntent.Parse("Transcribe to canvas, Pose approved"));
        Assert.Equal(new VisualIntent.StartLiveDiagram("Roadmap"), VisualIntent.Parse("Start live diagram, Roadmap"));
        Assert.Equal(new VisualIntent.StartLiveDiagram("Roadmap"), VisualIntent.Parse("open live diagram , Roadmap"));
        Assert.Equal(new VisualIntent.StartLiveDiagram(null), VisualIntent.Parse("draw what we talk about in a graphical way, live"));
        foreach (string spoken in new[] { "Annotate paused frame: Speaker", "Annotate paused frame, Speaker", "annotate paused frame Speaker" })
            Assert.Equal(new PlaybackCommand.AddFieldMarking("text", "Speaker"), PlaybackCommand.Parse(spoken));
    }

    [Fact]
    public void TestContractDefaultInitAndStrictAccepts()
    {
        var defaultInstance = new VisualTools();
        Assert.Null(defaultInstance.LastArtifactURL);

        string[] accepted =
        {
            "Can you overlay this on top of that elevation map?",
            "clear elevation overlay",
            "validate elevation overlay",
            "take a screenshot of this chart",
            "take a screenshot of this chart and reply to Leah saying six or seven days",
            "capture region 0.1,0.1,0.5,0.5",
            "record a 3-second video of the animation for Kate",
            "draw what we talk about in a graphical way, live",
            "add to diagram: Model under Speed",
            "revise diagram node Model to Model latency",
            "stop drawing in Excalidraw",
            "export diagram",
            "Give Peter a countdown",
            "draw a freehand portrait of Peter",
            "add a moustache and dark glasses to the portrait",
            "add canvas task: Check export file",
            "stop portrait transcription"
        };
        foreach (string input in accepted) Assert.True(VisualTools.Accepts(input), $"Expected accepts=true for: {input}");

        string[] rejected =
        {
            "open Notes",
            "write a note saying Hello",
            "calculate 45*9",
            "make it a bar chart",
            "click 7 in Calculator",
            "can you hear me?",
            "stop",
            "stop listening",
            "start my morning playlist",
            "zoom in 10 percent"
        };
        foreach (string input in rejected) Assert.False(VisualTools.Accepts(input), $"Expected accepts=false for: {input}");
    }

    // Route, terrain and derived chart overlay

    [Fact]
    public void TestRouteOverlayValidationRecordsMismatchesAndRendersWithoutAccumulation()
    {
        var tools = MakeTools();
        var profile = new ElevationPoint[] { new(0.0, 120), new(10.0, 540), new(22.5, 1160), new(35.0, 720), new(46.9, 180) };
        var bands = new OverlayBand[]
        {
            new("Day 1", "4h 30m", 0.0, 8.5), new("Day 2", "5h 10m", 8.5, 17.0), new("Day 3", "6h 00m", 17.0, 26.5),
            new("Day 4", "5h 20m", 26.5, 35.0), new("Day 5", "4h 05m", 35.0, 42.0)
        };
        var overlay = new RouteOverlayData("Coastal Trail 5-Day Itinerary", profile, bands, RouteUnit.Miles, RouteUnit.Feet,
            declaredTotalDistance: 68.3, declaredHighPoint: 1160);

        var (url, validation) = tools.ApplyRouteOverlay(overlay);
        Assert.True(File.Exists(url));
        Assert.True(File.ReadAllBytes(url).Length > 1000);
        Assert.False(validation.IsConsistent);
        Assert.Equal(5, validation.BandCount);
        Assert.Equal(46.9, validation.ProfileDistance, 2);
        Assert.Equal(1160, validation.ProfileHighPoint, 2);
        Assert.InRange(validation.MileageMismatch!.Value, 21.35, 21.45);
        Assert.Contains(validation.Warnings, w => w.Contains("68.3 mi") && w.Contains("46.9 mi"));
        Assert.Contains(validation.Warnings, w => w.Contains("ends early"));

        // Revising with a corrected mapping replaces the overlay cleanly, with no bands piling up.
        var correctedBands = new OverlayBand[]
        {
            new("Day 1", "4h 30m", 0.0, 9.4), new("Day 2", "5h 10m", 9.4, 18.8), new("Day 3", "6h 00m", 18.8, 28.2),
            new("Day 4", "5h 20m", 28.2, 37.6), new("Day 5", "4h 05m", 37.6, 46.9)
        };
        var corrected = new RouteOverlayData("Coastal Trail Corrected", profile, correctedBands, RouteUnit.Miles, RouteUnit.Feet,
            declaredTotalDistance: 46.9, declaredHighPoint: 1160);
        var (_, cleanValidation) = tools.ApplyRouteOverlay(corrected);
        Assert.True(cleanValidation.IsConsistent);
        Assert.Equal(5, tools.RouteOverlay?.Bands.Count);
        Assert.Equal("Coastal Trail Corrected", tools.RouteOverlay?.Title);

        // Clearing removes the active overlay.
        tools.ClearRouteOverlay();
        Assert.Null(tools.RouteOverlay);

        // Unit conversion and the plain chart still work alongside.
        Assert.Equal(16.09344, RouteUnits.Convert(RouteUnit.Miles, 10, RouteUnit.Kilometers)!.Value, 3);
        Assert.Null(RouteUnits.Convert(RouteUnit.Miles, 10, RouteUnit.Feet));
        var baselineChart = new ChartData(new Step("bar", Title: "Trips", Labels: new[] { "A", "B" }, Values: new[] { 12d, 24d }), null);
        var rendered = ChartArtRenderer.RenderPNG(new ChartArt(baselineChart));
        Assert.True(rendered.Data.Length > 500);
    }

    [Fact]
    public void TestDetectsUnitMismatchAndOverlappingBands()
    {
        var profile = new ElevationPoint[] { new(0, 100), new(20, 500) };
        var bands = new OverlayBand[] { new("Leg 1", start: 0, end: 12, unit: RouteUnit.Kilometers), new("Leg 2", start: 10, end: 20) };
        var overlay = new RouteOverlayData("Mixed", profile, bands, RouteUnit.Miles, RouteUnit.Feet);
        var validation = overlay.Validate();
        Assert.False(validation.IsConsistent);
        Assert.Contains(validation.Warnings, w => w.Contains("km instead of mi"));
        Assert.Contains(validation.Warnings, w => w.Contains("overlaps"));
    }

    // Capture a region, transfer it to an email draft, record a region

    [Fact]
    public async Task TestCaptureRegionAndTransferToUnsentMailDraft()
    {
        var chart = new ChartData(new Step("bar", Title: "Route", Labels: new[] { "D1", "D2" }, Values: new[] { 10d, 14d }), null);
        byte[] chartPNG = ChartArtRenderer.RenderPNG(new ChartArt(chart)).Data;
        var captureStub = new StubCaptureProvider(pngData: chartPNG, pixelSize: new CGSize(1000, 600));
        var tools = MakeTools(captureStub);
        var display = TestDesktop();

        string reply = await tools.Perform(
            "take a screenshot of this chart 0.1,0.1,0.8,0.7 and reply to Leah saying Let's plan six or seven days", display);
        Assert.Contains("Leah", reply);
        var captured = tools.LastCapture!;
        Assert.InRange(captured.PixelSize.Width, 799, 801);
        Assert.InRange(captured.PixelSize.Height, 419, 421);

        var draft = tools.LastDraft!;
        Assert.Equal("Leah", draft.Recipient);
        Assert.False(draft.IsSent);
        Assert.True(draft.IsNewAttachment);
        Assert.Equal("image/png", draft.AttachmentContentType);

        string eml = File.ReadAllText(draft.DraftURL, Encoding.UTF8);
        Assert.Contains("To: Leah", eml);
        Assert.Contains("X-Unsent: 1", eml);
        Assert.Contains("Content-Disposition: inline;", eml);
        Assert.Contains("six or seven days", eml);

        // When the same picture is already quoted in the thread, the transfer says it is not new.
        tools.RegisterQuotedAttachmentHash(captured.Sha256Hex);
        var duplicateDraft = tools.TransferCaptureToDraft(captured, "Leah", "Re: Route", "Retry");
        Assert.False(duplicateDraft.IsNewAttachment);
        Assert.False(duplicateDraft.IsSent);
    }

    [Fact]
    public async Task TestDeniedAccessInvalidCropChangedTargetRetriesAndCancellation()
    {
        var display = TestDesktop();
        var half = new CGRect(0.1, 0.1, 0.5, 0.5);

        // Capture refused
        var deniedTools = MakeTools(new StubCaptureProvider(permitted: false));
        Assert.Contains("screen capture", (await Issue(() => deniedTools.CaptureRegion(half, display))).Message);

        // Crop outside the display
        var validTools = MakeTools();
        Assert.Contains("0...1", (await Issue(() => validTools.CaptureRegion(new CGRect(0.8, 0.8, 0.5, 0.5), display))).Message);

        // A display that changed is never retried
        var changedStub = new StubCaptureProvider(failCountBeforeSuccess: 2, failureMessage: "Display target changed before capture.");
        var changedTools = MakeTools(changedStub);
        Assert.Contains("Display target changed", (await Issue(() => changedTools.CaptureRegion(half, display, retries: 2))).Message);
        Assert.Equal(1, changedStub.Attempts);

        // A passing failure succeeds on the retry
        var flakyStub = new StubCaptureProvider(failCountBeforeSuccess: 1, failureMessage: "Temporary frame drop");
        var retryTools = MakeTools(flakyStub);
        var recovered = await retryTools.CaptureRegion(half, display, retries: 1);
        Assert.Equal(2, flakyStub.Attempts);
        Assert.True(File.Exists(recovered.Url));

        // A failed screen copy gets the retry; a failed crop does not.
        var copyStub = new StubCaptureProvider(failCountBeforeSuccess: 1, failureMessage: "Windows could not copy that part of the screen. Try again.");
        await MakeTools(copyStub).CaptureRegion(half, display, retries: 1);
        Assert.Equal(2, copyStub.Attempts);
        var cropStub = new StubCaptureProvider(failCountBeforeSuccess: 1, failureMessage: "Could not crop captured region to PNG.");
        await Issue(() => MakeTools(cropStub).CaptureRegion(half, display, retries: 1));
        Assert.Equal(1, cropStub.Attempts);

        // Cancelled in the middle of a capture
        var slowStub = new StubCaptureProvider(delay: TimeSpan.FromSeconds(5));
        var cancelTools = MakeTools(slowStub);
        using var cancel = new CancellationTokenSource();
        var task = cancelTools.CaptureRegion(half, display, token: cancel.Token);
        await Task.Delay(30);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Null(cancelTools.LastCapture);
    }

    [Fact]
    public async Task TestRegionVideoRecordingVerifiesNewFileAndDurationForKate()
    {
        var display = TestDesktop();
        var recorder = new StubVideoRecorder(measuredDuration: 3.12);
        var tools = MakeTools(recorder: recorder);

        string result = await tools.Perform("record a 3-second video of the animation for Kate", display);
        Assert.Equal("Recorded 3.1 seconds of the screen and saved a draft email to Kate", result);

        var clip = tools.LastClip!;
        Assert.True(clip.IsNewFile);
        Assert.Equal(3.0, clip.RequestedDuration, 2);
        Assert.Equal(3.12, clip.MeasuredDuration, 2);
        Assert.True(File.Exists(clip.Url));

        var draft = tools.LastDraft!;
        Assert.Equal("Kate", draft.Recipient);
        Assert.False(draft.IsSent);
        Assert.Equal("video/x-msvideo", draft.AttachmentContentType);
    }

    // Live discussion diagramming and the stop control

    [Fact]
    public async Task TestLiveDiagramTracksTopicsRevisesWithoutDuplicationStopsAndExportsExcalidraw()
    {
        var display = TestDesktop();
        var tools = MakeTools();

        await tools.Perform("draw what we talk about in a graphical way, live", display);
        Assert.True(tools.Diagram.IsDrawing);

        await tools.Perform("add to diagram: Model under Speed", display);
        await tools.Perform("add to diagram: Network under Speed", display);
        await tools.Perform("add to diagram: Client under Speed", display);
        await tools.Perform("add red summary to diagram: Latency budget", display);

        Assert.Equal(new[] { "Speed", "Model", "Network", "Client", "Latency budget" }, tools.Diagram.TopicOrder);
        Assert.Equal(5, tools.Diagram.Nodes.Count);
        Assert.Equal(3, tools.Diagram.Edges.Count);

        // Revise the wording in place without a second node.
        await tools.Perform("revise diagram node Model to Model inference", display);
        Assert.Equal(5, tools.Diagram.Nodes.Count);
        Assert.Contains(tools.Diagram.Nodes, n => n.Label == "Model inference");

        // Export a valid Excalidraw version 2 file and a PNG.
        string excalidrawURL = tools.ExportDiagram(DiagramExportFormat.Excalidraw);
        var json = JsonNode.Parse(File.ReadAllBytes(excalidrawURL))!.AsObject();
        Assert.Equal("excalidraw", (string?)json["type"]);
        Assert.Equal(2, (int?)json["version"]);
        var elements = json["elements"]!.AsArray();
        Assert.Contains(elements, e => (string?)e!["type"] == "rectangle");
        Assert.Contains(elements, e => (string?)e!["type"] == "arrow");

        string pngURL = tools.ExportDiagram(DiagramExportFormat.Png);
        Assert.True(File.ReadAllBytes(pngURL).Length > 1000);

        // "stop drawing in Excalidraw" ends new additions.
        await tools.Perform("stop drawing in Excalidraw", display);
        Assert.False(tools.Diagram.IsDrawing);
        var issue = await Issue(() => tools.Perform("add to diagram: After stop under Speed", display));
        Assert.Contains("stopped", issue.Message);
        Assert.Equal(5, tools.Diagram.Nodes.Count);
    }

    // Countdown reference, freehand drawing and annotations that stay put

    [Fact]
    public async Task TestCountdownReferencePortraitRevisionWithoutAccumulationAndPersistentAnnotations()
    {
        var display = TestDesktop();
        var tools = MakeTools();
        var ticks = new List<int>();

        var ref1 = await tools.RunCountdownAndCaptureReference("Peter", 3, new CGRect(0.05, 0.1, 0.3, 0.4), display, ticks.Add);
        Assert.Equal(new[] { 3, 2, 1 }, ticks);
        Assert.Equal("Peter", ref1.Subject);
        Assert.True(tools.Portrait.Regions.AreDisjoint);

        // Separate notes: a task, a note and a transcript line.
        await tools.Perform("add canvas task: Keep task list visible", display);
        await tools.Perform("add canvas note: Answers stay on right panel", display);
        await tools.Perform("transcribe to canvas: Initial pose approved", display);
        Assert.Equal(3, tools.Portrait.Annotations.Count);

        // Draw the freehand portrait.
        await tools.Perform("draw a freehand portrait of Peter", display);
        int initialCount = tools.Portrait.Features.Count;
        Assert.Equal(7, initialCount);
        Assert.Contains(tools.Portrait.Features, f => f.Kind == PortraitFeatureKind.Glasses);

        // Add a moustache and dark glasses: the dark pair replaces the plain pair.
        await tools.Perform("add a moustache and dark glasses to the portrait", display);
        Assert.Equal(initialCount + 1, tools.Portrait.Features.Count);
        Assert.Contains(tools.Portrait.Features, f => f.Kind == PortraitFeatureKind.Moustache);
        Assert.Contains(tools.Portrait.Features, f => f.Kind == PortraitFeatureKind.DarkGlasses);
        Assert.DoesNotContain(tools.Portrait.Features, f => f.Kind == PortraitFeatureKind.Glasses);

        // The notes are untouched by drawing revisions.
        Assert.Equal(3, tools.Portrait.Annotations.Count);

        // The editable SVG is saved apart from the rendered PNG.
        string svgURL = tools.ExportPortraitSVG();
        string svg = File.ReadAllText(svgURL, Encoding.UTF8);
        Assert.Contains("<svg", svg);
        Assert.Contains("id=\"moustache\"", svg);
        Assert.Contains("id=\"eyewear\"", svg);

        // Undo restores the earlier drawing and keeps the notes.
        await tools.Perform("undo portrait", display);
        Assert.DoesNotContain(tools.Portrait.Features, f => f.Kind == PortraitFeatureKind.Moustache);
        Assert.Equal(3, tools.Portrait.Annotations.Count);

        // Stopping transcript capture blocks new transcript lines and keeps earlier ones.
        await tools.Perform("stop portrait transcription", display);
        Assert.False(tools.Portrait.AnnotationCaptureEnabled);
        Assert.Equal(3, tools.Portrait.Annotations.Count);
        var issue = await Issue(() => tools.Perform("transcribe to canvas: Should be blocked", display));
        Assert.Contains("stopped", issue.Message);
        Assert.Equal(3, tools.Portrait.Annotations.Count);
    }

    [Fact]
    public async Task TestCountdownCancellationStopsBeforeCapture()
    {
        var display = TestDesktop();
        var captureStub = new StubCaptureProvider();
        var tools = MakeTools(captureStub, sleep: (_, token) => Task.Delay(TimeSpan.FromSeconds(5), token));

        using var cancel = new CancellationTokenSource();
        var task = tools.RunCountdownAndCaptureReference("Peter", 3, new CGRect(0.05, 0.1, 0.3, 0.4), display, token: cancel.Token);
        await Task.Delay(30);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(0, captureStub.Attempts);
        Assert.Null(tools.Portrait.Reference);
    }

    // Each worker keeps its own copy

    [Fact]
    public void TestForkIsolatesParallelWorkerState()
    {
        var workerA = MakeTools();
        workerA.StartLiveDiagram("Worker A");
        workerA.IngestDiscussionTopic("Audio");

        var workerB = workerA.Fork();
        workerB.IngestDiscussionTopic("Video");
        workerB.StopLiveDiagram();

        Assert.True(workerA.Diagram.IsDrawing);
        Assert.Single(workerA.Diagram.Nodes);
        Assert.False(workerB.Diagram.IsDrawing);
        Assert.Equal(2, workerB.Diagram.Nodes.Count);
    }

    [Fact]
    public async Task TestLiveRegionVideoRecorderEncodesAndInspectsActualDuration()
    {
        var display = TestDesktop();
        var chart = new ChartData(new Step("donut", Title: "Frames", Labels: new[] { "A", "B" }, Values: new[] { 3d, 7d }), null);
        var rendered = ChartArtRenderer.RenderPNG(new ChartArt(chart), scale: 0.5);
        var frameStub = new StubCaptureProvider(pngData: rendered.Data, pixelSize: rendered.Size);
        var realRecorder = new LiveRegionVideoRecorder(frameStub, fps: 5, sleep: noSleep);
        var tools = new VisualTools(frameStub, realRecorder, tempDir);

        var (clip, draft) = await tools.RecordRegionVideo(new CGRect(0.1, 0.1, 0.5, 0.5), 0.6, display, "Kate", "Animation clip");
        Assert.True(File.Exists(clip.Url));
        Assert.True(clip.FileSizeBytes > 500);
        Assert.True(clip.MeasuredDuration > 0.2);
        Assert.True(clip.FrameCount >= 2);
        Assert.True(clip.IsNewFile);
        Assert.Equal("Kate", draft?.Recipient);
        Assert.False(draft?.IsSent);
    }
}
