using System.Globalization;

namespace Airglide;

public class LiveDrawingTests
{
    // Whether an edit asks first is the review policy's business. A drawing is shown only once the request has run.
    static async Task Allow(Session session, string request)
    {
        session.Submit(request, true);
        for (int i = 0; i < 100 && session.Pending == null && session.Current.Running; i++) await Task.Delay(10);
        if (session.Pending != null) session.Approve();
        await session.Current.Finished();
        Assert.Null(session.Current.Error);
    }

    static SceneLine Hand(LiveDrawing drawing, string id) => drawing.Scene.Items.OfType<SceneLine>().Single(line => line.Id == id);

    static double Degrees(SceneLine hand)
    {
        double turn = Math.Atan2(hand.Points[1].X - hand.Points[0].X, -(hand.Points[1].Y - hand.Points[0].Y)) * 180 / Math.PI;
        return Math.Round(turn < 0 ? turn + 360 : turn, 3);
    }

    [Fact]
    public void TheDiagramIsShownOnceStartedAndEachAdditionRevisesTheSameDrawing() => MainActor.Run(async () =>
    {
        var (session, _, _) = Sessions.Make();
        try
        {
            session.Submit("draw what we talk about", true);
            var worker = session.Current;
            await worker.Finished();
            Assert.Equal("Started a live diagram", session.Reply?.Text);
            var started = Assert.Single(worker.Tools.Drawings);
            Assert.Equal((LiveDrawingKind.Diagram, "Live Discussion"), (started.Kind, started.Title));
            Assert.Contains(started.Scene.Items.OfType<SceneText>(), text => text.Text == "LIVE · rev 0");
            Assert.DoesNotContain(started.Scene.Items, item => item.Id?.StartsWith("node-") == true);

            session.Submit("Add to diagram: speech under voice control.", true);
            await worker.Finished();
            Assert.Equal("Added speech under voice control", session.Reply?.Text);
            var added = Assert.Single(worker.Tools.Drawings);
            Assert.NotSame(started, added);
            Assert.Same(added, worker.Tools.Shown(LiveDrawingKind.Diagram));
            Assert.Equal(new[] { "node-voice-control", "node-speech" },
                added.Scene.Items.OfType<SceneBox>().Select(box => box.Id).Where(id => id?.StartsWith("node-") == true));
            Assert.Contains(added.Scene.Items, item => item.Id == "edge-voice-control->speech");
            // The window shows the scene the PNG export paints.
            var exported = new DiagramArt(worker.Visual.Diagram).Scene();
            Assert.Equal(exported.Size, added.Scene.Size);
            Assert.Equal(exported.Svg(), added.Scene.Svg());

            session.Submit("revise diagram node speech to speech input", true);
            await worker.Finished();
            var revised = Assert.Single(worker.Tools.Drawings).Scene.Items.OfType<SceneText>().Select(text => text.Text).ToList();
            Assert.Contains("speech input", revised);
            Assert.Contains("LIVE · rev 2", revised);
            Assert.Same(worker.Tools.Drawings[0], worker.Tools.LastDrawing);
        }
        finally { session.Stop(); }
    });

    [Fact]
    public void TheClockIsShownOnceDrawnAndChangesInPlace() => MainActor.Run(async () =>
    {
        var (session, _, _) = Sessions.Make();
        string folder = Path.Combine(Path.GetTempPath(), "airglide-drawing-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            session.Submit("draw a clock", true);
            var worker = session.Current;
            worker.Editor.OutputDirectory = folder;
            for (int i = 0; i < 100 && session.Pending == null && worker.Running; i++) await Task.Delay(10);
            if (session.Pending != null)
            {
                // Nothing is drawn while the request waits for its review, or after it is declined.
                Assert.Empty(worker.Tools.Drawings);
                session.DenyReview();
                await worker.Finished();
                Assert.Empty(worker.Tools.Drawings);
                await Allow(session, "draw a clock");
            }
            else await worker.Finished();
            Assert.Equal("Drew a clock", session.Reply?.Text);
            Assert.Equal(17, worker.Editor.Vector.InspectClock().IndividualObjectCount);
            var drawn = Assert.Single(worker.Tools.Drawings);
            Assert.Equal((LiveDrawingKind.Clock, "Untitled.svg*"), (drawn.Kind, drawn.Title));
            Assert.Equal(new CGSize(675, 675), drawn.Scene.Size);

            await Allow(session, "Set the clock to 10:10.");
            Assert.Equal("Set the clock to 10:10", session.Reply?.Text);
            var set = Assert.Single(worker.Tools.Drawings);
            Assert.NotSame(drawn, set);
            Assert.Equal((305, 60, 0), (Degrees(Hand(set, "hour-hand")), Degrees(Hand(set, "minute-hand")), Degrees(Hand(set, "second-hand"))));

            await Allow(session, "add fine ticks");
            Assert.Equal(60, Assert.Single(worker.Tools.Drawings).Scene.Items.Count(item => item.Id?.StartsWith("tick-") == true));

            await Allow(session, "save the clock as meridian");
            Assert.Equal("Saved the clock as Meridian", session.Reply?.Text);
            var saved = Assert.Single(worker.Tools.Drawings);
            Assert.Equal("Meridian.svg", saved.Title);
            var ids = Regex.Matches(File.ReadAllText(Path.Combine(folder, "Meridian.svg")), "\\bid=\"([^\"]+)\"").Select(m => m.Groups[1].Value);
            Assert.Equal(ids.Prepend("background"), saved.Scene.Items.Select(item => item.Id));
            Assert.Same(saved, worker.Tools.LastDrawing);
        }
        finally
        {
            session.Stop();
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    });

    [Fact]
    public void TheClockSceneDrawsEachObjectWhereTheSvgPutsIt()
    {
        var document = new VectorDocument();
        document.DrawAnalogClock(10, 10, 0);
        document.AddFineTicks();
        var scene = new VectorArt(document.State).Scene();
        string svg = document.ToSVG();
        static string N(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);
        foreach (Match line in Regex.Matches(svg, "<line id=\"([^\"]+)\"[^>]*x1=\"([-0-9.]+)\" y1=\"([-0-9.]+)\" x2=\"([-0-9.]+)\" y2=\"([-0-9.]+)\""))
        {
            var drawn = scene.Items.OfType<SceneLine>().Single(item => item.Id == line.Groups[1].Value);
            Assert.Equal(Enumerable.Range(2, 4).Select(i => line.Groups[i].Value),
                new[] { N(drawn.Points[0].X), N(drawn.Points[0].Y), N(drawn.Points[1].X), N(drawn.Points[1].Y) });
        }
        var face = scene.Items.OfType<SceneOval>().Single(item => item.Id == "clock-face");
        Assert.Equal(new CGRect(337.5 - 283.5, 337.5 - 283.5, 567, 567), face.Frame);
        Assert.Equal(("#FFFFFF", "#111111", 6.0), (face.Fill?.Hex, face.Stroke?.Hex, face.Stroke?.Width));
        foreach (var numeral in document.State.Objects.Where(item => item.Kind == VectorObjectKind.Text))
        {
            var text = scene.Items.OfType<SceneText>().Single(item => item.Id == numeral.Id);
            Assert.Equal((numeral.Text, N(numeral.X), N(numeral.Y), 36.0), (text.Text, N(text.Box.MidX), N(text.Box.MidY), text.Size));
        }
        Assert.Equal(12, scene.Items.OfType<SceneText>().Count());

        // Painted, the minute hand points at two and the lower half of the face stays white.
        var (rgba, width, _) = scene.Paint(1);
        var minute = scene.Items.OfType<SceneLine>().Single(item => item.Id == "minute-hand").Points;
        int Ink(double x, double y) => rgba[((int)y * width + (int)x) * 4];
        Assert.True(Ink((minute[0].X + minute[1].X) / 2, (minute[0].Y + minute[1].Y) / 2) < 60);
        Assert.True(Ink(337.5, 337.5 + 283.5 * 0.4) > 245);
    }

    [Fact]
    public async Task OnlyDrawingRequestsShowSomething()
    {
        var worker = new Worker();
        var display = new DesktopDisplay(1, new CGRect(0, 0, 1000, 800), new CGRect(0, 0, 1000, 800));
        var editing = new ConversationTool.Editing();
        Assert.Null(LiveDrawing.After(new ConversationTool.Visual(new VisualIntent.ExportDiagram(DiagramExportFormat.Png)), worker));
        Assert.Null(LiveDrawing.After(new ConversationTool.Visual(new VisualIntent.CaptureRegion(new(0, 0, 1, 1), null, null)), worker));
        Assert.Null(LiveDrawing.After(editing, worker));
        Assert.False(worker.HasEditor);
        Assert.Equal("Live Discussion", LiveDrawing.After(new ConversationTool.Visual(new VisualIntent.StartLiveDiagram(null)), worker)?.Title);

        // A blank square document is not a drawing yet, and a shader edit never is.
        await worker.Editor.Perform("Make a new square document 675", display);
        Assert.Null(LiveDrawing.After(editing, worker));
        await worker.Editor.Perform("Draw a clock", display);
        Assert.Equal("Swiss Railway Clock.svg*", LiveDrawing.After(editing, worker)?.Title);
        await worker.Editor.Perform("Open the shader tool", display);
        Assert.Null(LiveDrawing.After(editing, worker));
    }

    [Fact]
    public void OpeningThatOnTheOtherScreenMovesTheLatestDrawingUntilSomethingElseIsKept()
    {
        var tools = new Tools();
        var display = new Desktop(1, new CGRect(0, 0, 1000, 800));
        Assert.Null(tools.LastDrawing);
        var diagram = LiveDrawing.Diagram(new LiveDiagram("Roadmap", true));
        tools.Show(diagram, display);
        Assert.Same(diagram, tools.LastDrawing);
        var clock = new VectorDocument();
        clock.DrawAnalogClock(10, 10, 0);
        var face = LiveDrawing.Clock(clock);
        tools.Show(face, display);
        tools.Show(null, display);
        Assert.Equal(new[] { diagram, face }, tools.Drawings);
        Assert.Same(face, tools.LastDrawing);
        var copy = tools.Fork();
        Assert.Same(face, copy.LastDrawing);

        tools.KeepAnswer(new Step("answer", Text: "Noted"));
        Assert.Null(tools.LastDrawing);
        Assert.Same(face, copy.LastDrawing);
        tools.Show(LiveDrawing.Diagram(new LiveDiagram("Roadmap", true)), display);
        Assert.Equal(LiveDrawingKind.Diagram, tools.LastDrawing?.Kind);
        Assert.Equal(new[] { LiveDrawingKind.Clock, LiveDrawingKind.Diagram }, tools.Drawings.Select(drawing => drawing.Kind));
        tools.KeepCalculation(new Step("calculate", Text: "84*36"));
        Assert.Null(tools.LastDrawing);
    }
}
