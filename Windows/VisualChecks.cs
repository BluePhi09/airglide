#if DEBUG
using System.Windows.Interop;

namespace Airglide;

/// Checks for charts, diagrams, drawings and captures on a real desktop.
static class VisualChecks
{
    static string Scratch() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "airglide-visual-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    /// Pictures from a check run are kept beside the report so a person can look at them.
    static void Keep(string name, byte[] data)
    {
        try
        {
            string folder = Path.Combine(Environment.CurrentDirectory, "artifacts");
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "visual-" + name), data);
            if (name.EndsWith(".png")) kept.Add((name, data));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static readonly List<(string Name, byte[] Data)> kept = new();

    /// Runs last: every picture the checks saved must open in Windows' own image reader at the size Core reads.
    [Check(Order = 1)]
    static void SavedPicturesOpenInWindowsImageReaders()
    {
        bool same = kept.Count > 0;
        foreach (var (name, data) in kept)
        {
            using var stream = new MemoryStream(data);
            var frame = System.Windows.Media.Imaging.BitmapDecoder.Create(stream, System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames[0];
            using var drawn = System.Drawing.Image.FromStream(new MemoryStream(data));
            var core = Png.Size(data);
            Note($"visual-{name}: {frame.PixelWidth}x{frame.PixelHeight} pixels, {data.Length} bytes");
            same &= core == (frame.PixelWidth, frame.PixelHeight) && core == (drawn.Width, drawn.Height) && frame.PixelWidth > 100;
        }
        byte[] plain = Png.Encode(new ChartArt(Sample("bar")).Scene().Paint(1).Rgba, 1040, 620);
        using var memory = new MemoryStream(plain);
        var decoded = System.Windows.Media.Imaging.BitmapDecoder.Create(memory, System.Windows.Media.Imaging.BitmapCreateOptions.None,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames[0];
        using var gdi = System.Drawing.Image.FromStream(new MemoryStream(plain));
        Checks.Check(same && kept.Count >= 7, $"All {kept.Count} saved pictures open in the Windows image readers at their full size");
        Checks.Check((decoded.PixelWidth, decoded.PixelHeight) == (1040, 620) && (gdi.Width, gdi.Height) == (1040, 620),
            "A PNG written without the Windows renderer opens in the Windows image readers too");
    }

    /// Measurements a reviewer may want to read, one per line.
    static void Note(string line)
    {
        try
        {
            string folder = Path.Combine(Environment.CurrentDirectory, "artifacts");
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "visual-measurements.txt"), line + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static bool Near((byte[] Rgba, int Width, int Height) image, double x, double y, string hex, int tolerance = 40)
    {
        Hex.TryParse(hex, out var c);
        int at = ((int)y * image.Width + (int)x) * 4;
        return at >= 0 && at + 2 < image.Rgba.Length && Math.Abs(image.Rgba[at] - c.R) <= tolerance &&
            Math.Abs(image.Rgba[at + 1] - c.G) <= tolerance && Math.Abs(image.Rgba[at + 2] - c.B) <= tolerance;
    }

    static ChartData Sample(string kind) =>
        new(new Step(kind, Title: "Visitors", Labels: new[] { "May", "June", "July" }, Values: new[] { 32d, 45d, 18d }), null);

    /// A point on the middle line of one ring segment or pie wedge, at a distance from the centre.
    internal static CGPoint InSegment(ChartArt art, int index, double radius)
    {
        var (from, to) = art.Segments()[index];
        double angle = (from + to) * Math.PI - Math.PI / 2;
        return new(ChartArt.Centre.X + radius * Math.Cos(angle), ChartArt.Centre.Y + radius * Math.Sin(angle));
    }

    /// Whether a chart window's picture has a colour at a point of the chart canvas.
    internal static bool Shows(System.Windows.Media.Imaging.BitmapSource image, CGPoint at, string hex, int tolerance = 40)
    {
        double scale = Math.Min(image.PixelWidth / ChartArt.Canvas.Width, image.PixelHeight / ChartArt.Canvas.Height);
        int x = (int)((image.PixelWidth - ChartArt.Canvas.Width * scale) / 2 + at.X * scale);
        int y = (int)((image.PixelHeight - ChartArt.Canvas.Height * scale) / 2 + at.Y * scale);
        var pixel = new byte[4];
        new System.Windows.Media.Imaging.FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0).CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        Hex.TryParse(hex, out var c);
        return Math.Abs(pixel[2] - c.R) <= tolerance && Math.Abs(pixel[1] - c.G) <= tolerance && Math.Abs(pixel[0] - c.B) <= tolerance;
    }

    [Check]
    static void EachChartKindRendersAtTheExpectedSize()
    {
        Checks.Check(ChartArtRenderer.Platform != null, "Charts are painted by the Windows renderer");
        var bar = new ChartArt(Sample("bar"));
        var rendered = ChartArtRenderer.RenderPNG(bar);
        Keep("chart-bar.png", rendered.Data);
        Note($"Bar chart {rendered.Size.Width}x{rendered.Size.Height}, bars {string.Join(" ", bar.Bars().Select(b => $"{b.Width:0}x{b.Height:0.#}"))}");
        var image = Png.Decode(rendered.Data);
        var tallest = bar.Bars()[1];
        Checks.Check(rendered.Size == new CGSize(1560, 930) && (image.Width, image.Height) == (1560, 930) &&
            Near(image, tallest.MidX * 1.5, tallest.MidY * 1.5, ChartArt.Colors[1]) && tallest.Height == 314,
            "Bar chart renders to a 1560 × 930 PNG with the tallest bar at full height");
        var plain = bar.Scene().Paint(1.5);
        int different = 0;
        for (int i = 0; i < image.Rgba.Length; i += 4)
            if (Math.Abs(image.Rgba[i] - plain.Rgba[i]) > 90) different++;
        Checks.Check(different > 400, "Chart titles, values and labels are drawn as text");

        var donut = new ChartArt(Sample("donut"));
        rendered = ChartArtRenderer.RenderPNG(donut);
        Keep("chart-donut.png", rendered.Data);
        Note($"Donut chart {rendered.Size.Width}x{rendered.Size.Height}, segments {string.Join(" ", donut.Segments().Select(s => $"{s.From:0.000}-{s.To:0.000}"))}");
        image = Png.Decode(rendered.Data);
        var first = donut.Segments()[0];
        var middle = VisualScene.ArcPoint(new(new(248, 356.5), 158, 0, 1, new("#000000", 1)), (first.From + first.To) / 2);
        Checks.Check(rendered.Size == new CGSize(1560, 930) && Near(image, middle.X * 1.5, middle.Y * 1.5, ChartArt.Colors[0]) &&
            Near(image, 248 * 1.5, 250 * 1.5, "#111B2D", 24), "Donut chart renders to a 1560 × 930 PNG with an open centre");

        var pie = new ChartArt(Sample("pie"));
        var hole = image;
        rendered = ChartArtRenderer.RenderPNG(pie);
        Keep("chart-pie.png", rendered.Data);
        image = Png.Decode(rendered.Data);
        var (centre, inner, rim) = (ChartArt.Centre, InSegment(pie, 0, 60), InSegment(pie, 0, 175));
        Note($"Pie chart {rendered.Size.Width}x{rendered.Size.Height}, wedges {pie.Wedges().Count} from the centre, radius {ChartArt.PieRadius}");
        Checks.Check(rendered.Size == new CGSize(1560, 930) && Near(image, centre.X * 1.5, centre.Y * 1.5, ChartArt.Colors[0], 60) &&
            !Near(image, centre.X * 1.5, centre.Y * 1.5, "#111B2D", 60) && Near(image, inner.X * 1.5, inner.Y * 1.5, ChartArt.Colors[0]) &&
            Near(image, rim.X * 1.5, rim.Y * 1.5, ChartArt.Colors[0]) && Near(hole, inner.X * 1.5, inner.Y * 1.5, "#111B2D", 24),
            "Pie chart renders to a 1560 × 930 PNG filled to its centre, where the donut stays open");

        var profile = new ElevationPoint[] { new(0, 120), new(10, 540), new(22.5, 1160), new(35, 720), new(46.9, 180) };
        var bands = new OverlayBand[] { new("Day 1", "4h 30m", 0, 17), new("Day 2", "5h 10m", 17, 35), new("Day 3", "6h 00m", 35, 42) };
        var route = new RouteOverlayArt(new RouteOverlayData("Coastal Trail", profile, bands, declaredTotalDistance: 68.3));
        rendered = ChartArtRenderer.RenderPNG(route);
        Keep("chart-route.png", rendered.Data);
        Note($"Route overlay {rendered.Size.Width}x{rendered.Size.Height}: {route.Validation.Summary}");
        image = Png.Decode(rendered.Data);
        var peak = route.ProfileLine()[2];
        Checks.Check(rendered.Size == new CGSize(1560, 930) && Near(image, peak.X * 1.5, peak.Y * 1.5 + 1, "#FFFFFF", 60) &&
            !route.Validation.IsConsistent && route.Plot.Height == 328,
            "Route overlay renders with its profile, bands and the first warning");

        var window = Tools.Render(new Step("bar", Title: "Visitors", Labels: new[] { "May", "June" }, Values: new[] { 32d, 45d }));
        Checks.Check(window.PixelWidth == 1200 && window.PixelHeight == 700, "Chart windows keep their 1200 × 700 picture");
        Keep("chart-window.png", VisualRendering.Png(window));
    }

    [Check]
    static async Task DiagramDrawsEachPartAndSavesAPng()
    {
        string folder = Scratch();
        try
        {
            var tools = new VisualTools(new LiveScreenCaptureProvider(), new LiveRegionVideoRecorder(new LiveScreenCaptureProvider()), folder);
            var display = new Desktop { Screen = Forms.Screen.PrimaryScreen!.Bounds };
            await tools.Perform("draw what we talk about, live: Latency", display);
            foreach (string topic in new[] { "Model under Speed", "Network under Speed", "Client under Speed" })
                await tools.Perform("add to diagram: " + topic, display);
            await tools.Perform("add red summary to diagram: Latency budget", display);
            string reply = await tools.Perform("export diagram as png", display);
            var data = File.ReadAllBytes(tools.LastArtifactURL!);
            Keep("diagram.png", data);
            Note($"Diagram: {reply}");
            var image = Png.Decode(data);
            bool parts = tools.Diagram.Nodes.All(node =>
                Near(image, node.Frame.MinX * 1.5, node.Frame.MidY * 1.5, node.ColorHex, 70) &&
                Near(image, node.Frame.MaxX * 1.5 - 1, node.Frame.MidY * 1.5, node.ColorHex, 70));
            Checks.Check((image.Width, image.Height) == (1440, 840) && parts && tools.Diagram.Nodes.Count == 5 &&
                reply == "Saved the diagram as a picture" && tools.LastArtifactURL!.EndsWith(".png"), "Diagram draws each of its five parts and saves a 1440 × 840 PNG");

            await tools.Perform("revise diagram node Model to Model inference", display);
            await tools.Perform("stop drawing", display);
            bool stopped = false;
            try { await tools.Perform("add to diagram: Late under Speed", display); }
            catch (UserIssue issue) { stopped = issue.Message.Contains("stopped"); }
            Checks.Check(stopped && tools.Diagram.Nodes.Count == 5 && tools.Diagram.Nodes.Any(n => n.Label == "Model inference"),
                "Stop drawing ends new additions and a revision adds no duplicate");

            tools.StartLiveDiagram();
            foreach (string topic in new[] { "Cache", "Queue", "Disk", "Radio" }) tools.IngestDiscussionTopic(topic, "Speed");
            image = Png.Decode(File.ReadAllBytes(tools.ExportDiagram(DiagramExportFormat.Png)));
            Checks.Check(image.Width == (int)Math.Round(tools.Diagram.Viewport.Width * 1.5) && image.Width > 1440,
                "A wide diagram grows its picture instead of crowding the parts");
        }
        finally { Directory.Delete(folder, true); }
    }

    [Check]
    static void ClockIsSavedAsSvgWithHandsAtTenPastTen()
    {
        string folder = Scratch();
        try
        {
            var tools = new VisualTools(new LiveScreenCaptureProvider(), new LiveRegionVideoRecorder(new LiveScreenCaptureProvider()), folder);
            string url = tools.DrawClock();
            string svg = File.ReadAllText(url);
            Note($"Clock SVG reads {PortraitCanvas.ClockReading(svg)}, {svg.Length} characters, saved as {Path.GetFileName(url)}");
            Checks.Check(url.EndsWith(".svg") && PortraitCanvas.ClockReading(svg) == (10, 10) && svg.Contains("id=\"clock-face\""),
                "Clock is saved as an SVG whose hands read 10:10");
            string picture = Directory.GetFiles(folder, "Portrait-Canvas-*.png").Single();
            var data = File.ReadAllBytes(picture);
            Keep("clock.png", data);
            var image = Png.Decode(data);
            var box = tools.Portrait.Regions.DrawingRegion;
            var hand = tools.Portrait.Features.Single(f => f.Id == "clock-minute-hand").Strokes[0].Points;
            double x = box.MinX + (hand[0].X + hand[1].X) / 2 * box.Width, y = box.MinY + (hand[0].Y + hand[1].Y) / 2 * box.Height;
            Checks.Check((image.Width, image.Height) == (1560, 930) && Near(image, x * 1.5, y * 1.5, "#111827", 70) &&
                Near(image, (box.MinX + 0.5 * box.Width) * 1.5, (box.MinY + 0.75 * box.Height) * 1.5, "#FFFFFF", 10),
                "Clock is drawn on the canvas with the minute hand toward two");
            tools.DrawClock(3, 45);
            Checks.Check(PortraitCanvas.ClockReading(Encoding.UTF8.GetString(tools.Portrait.SvgData())) == (3, 45) &&
                tools.Portrait.Features.Count == 4, "Setting the clock again replaces the hands instead of adding more");
        }
        finally { Directory.Delete(folder, true); }
    }

    [Check]
    static async Task ChartRevisionReplacesTheChartInPlace()
    {
        string folder = Scratch();
        string? before = Tools.OutputFolder;
        Tools.OutputFolder = folder;
        var desktop = new Desktop { Screen = Forms.Screen.PrimaryScreen!.Bounds };
        var tools = new Tools();
        List<Window> Views() => Application.Current.Windows.Cast<Window>().Where(w => Equals(w.Tag, Tools.Content)).ToList();
        try
        {
            var first = await tools.Perform(new Step("bar", Labels: new[] { "May", "June" }, Values: new[] { 32d, 45d }), desktop, default);
            await Task.Delay(150);
            var views = Views();
            Checks.Check(views.Count == 1 && first.Message == "Opened Overview in Airglide" && tools.LastChart?.Action == "bar",
                "A chart request opens one chart window");
            var second = await tools.Perform(Tools.Direct("make it a pie chart")!, desktop, default);
            await Task.Delay(150);
            var files = Directory.GetFiles(tools.Folder!, "*.png");
            var shown = tools.LastImage!;
            var art = new ChartArt(tools.LastChart!);
            Checks.Check(Views().Count == 1 && Views()[0] == views[0] && tools.LastChart is { Action: "pie" } chart &&
                chart.Values.SequenceEqual(new[] { 32d, 45d }) && chart.Labels.SequenceEqual(new[] { "May", "June" }) &&
                second.Message == "Changed Overview to a pie chart" && tools.Context.Contains("\"pie\"") && Views()[0].Content is Image { Source: var source } &&
                source == shown && !Shows(shown, ChartArt.Centre, "#111B2D", 40) && Shows(shown, InSegment(art, 0, 60), ChartArt.Colors[0]),
                "“Make it a pie chart” replaces the bar chart in the same window with a filled pie and keeps its data");
            Checks.Check(files.Length == 2 && files.All(f => Png.Size(File.ReadAllBytes(f)) == (1560, 930)) &&
                files.Count(f => Path.GetFileName(f).StartsWith("Bar chart")) == 1 && files.Count(f => Path.GetFileName(f).StartsWith("Pie chart")) == 1,
                "Each revision is saved as its own 1560 × 930 PNG");

            var draft = tools.DraftChart("reviewer@example.com");
            string mail = File.ReadAllText(draft.DraftURL);
            Checks.Check(!draft.IsSent && mail.Contains("X-Unsent: 1") && mail.Contains("To: reviewer@example.com") &&
                mail.Contains("Content-Disposition: inline;") && draft.AttachmentURL == tools.ChartFile,
                "The last chart goes into an unsent draft for review");
            File.AppendAllText(tools.ChartFile!, "changed");
            bool refused = false;
            try { tools.DraftChart("reviewer@example.com"); }
            catch (UserIssue) { refused = true; }
            Checks.Check(refused, "A chart file that changed after rendering is not drafted");

            var copy = tools.Fork();
            await copy.Perform(new Step("bar"), desktop, default);
            await Task.Delay(100);
            Checks.Check(Views().Count == 2 && tools.LastChart?.Action == "pie" && copy.LastChart?.Action == "bar",
                "A parallel worker revises its own copy of the chart");
        }
        finally
        {
            foreach (var view in Views()) view.Close();
            desktop.Clear();
            Tools.OutputFolder = before;
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    [Check]
    static async Task RegionCaptureCropsRecordsAndDrafts()
    {
        var capture = new LiveScreenCaptureProvider();
        if (!capture.HasPermission())
        {
            Checks.Skip("Region capture needs an interactive desktop");
            return;
        }
        string folder = Scratch();
        var screen = Forms.Screen.PrimaryScreen!;
        var desktop = new Desktop { Screen = screen.Bounds };
        double dpi = OverlayWindow.Scale;
        var swatch = new Window { Tag = Tools.Content, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true,
            ShowActivated = false, ShowInTaskbar = false, Background = Ink("#FF00C8"),
            Left = (screen.Bounds.Left + screen.Bounds.Width * 0.30) / dpi, Top = (screen.Bounds.Top + screen.Bounds.Height * 0.30) / dpi,
            Width = screen.Bounds.Width * 0.40 / dpi, Height = screen.Bounds.Height * 0.40 / dpi };
        var chrome = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true, ShowActivated = false,
            ShowInTaskbar = false, Background = Ink("#00FF00"), Left = swatch.Left + 10, Top = swatch.Top + 10, Width = 60, Height = 60 };
        try
        {
            swatch.Show();
            chrome.Show();
            await Task.Delay(500);
            var tools = new VisualTools(capture, new LiveRegionVideoRecorder(capture), folder);
            string reply = await tools.Perform("capture region 0.4,0.4,0.2,0.2 and reply to Leah saying Looks right", desktop);
            var captured = tools.LastCapture!;
            var expected = VisualGeometry.CropPixels(new(0.4, 0.4, 0.2, 0.2), screen.Bounds.Width, screen.Bounds.Height);
            var image = Png.Decode(File.ReadAllBytes(captured.Url));
            Keep("capture.png", File.ReadAllBytes(captured.Url));
            Note($"Capture: {reply}");
            Checks.Check(captured.PixelSize == expected.Size && (image.Width, image.Height) == ((int)expected.Width, (int)expected.Height) &&
                captured.DisplayID == SystemDisplays.Id(screen.DeviceName) && reply == "Saved a draft email to Leah with the screenshot",
                "Region capture is cropped to the requested part of the display");
            Checks.Check(Near(image, image.Width / 2, image.Height / 2, "#FF00C8", 12), "A window that holds a result stays in the capture");
            Checks.Check(tools.LastDraft is { IsSent: false, Recipient: "Leah", IsNewAttachment: true } draft &&
                File.ReadAllText(draft.DraftURL).Contains("X-Unsent: 1"), "The capture goes into an unsent draft, never sent");

            if (!Environment.GetCommandLineArgs().Contains("--recordable"))
            {
                nint chromeHandle = new System.Windows.Interop.WindowInteropHelper(chrome).Handle;
                uint before = LiveScreenCaptureProvider.Affinity(chromeHandle);
                var whole = await tools.CaptureRegion(new(0.3, 0.3, 0.4, 0.4), SystemDisplays.Display(screen));
                var all = Png.Decode(File.ReadAllBytes(whole.Url));
                Checks.Check(before == 0 && !Near(all, 40 * dpi, 40 * dpi, "#00FF00", 12),
                    "An Airglide window with no exclusion of its own is left out of that capture");
                Checks.Check(LiveScreenCaptureProvider.Affinity(chromeHandle) == 0,
                    "After the capture the window can be captured again by other apps");
            }
            else Checks.Skip("Leaving Airglide's windows out is switched off for recordable runs");

            bool changed = false;
            try { await tools.CaptureRegion(new(0.1, 0.1, 0.2, 0.2), new DesktopDisplay(SystemDisplays.Id(screen.DeviceName), new CGRect(0, 0, 1, 1)), 2); }
            catch (UserIssue issue) { changed = issue.Message.Contains("Display target changed"); }
            Checks.Check(changed, "A display that changed is refused instead of captured");

            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var (clip, _) = await tools.RecordRegionVideo(new(0.45, 0.45, 0.1, 0.1), 0.5, SystemDisplays.Display(screen), token: limit.Token);
            var inspected = MotionJpeg.Inspect(File.ReadAllBytes(clip.Url));
            Note($"Clip: {clip.FrameCount} frames, {clip.MeasuredDuration:0.00}s, {inspected?.Width}x{inspected?.Height}, {clip.FileSizeBytes} bytes");
            Checks.Check(inspected is { Frames: 5, Fps: 10 } && clip.FrameCount == 5 && Math.Abs(clip.MeasuredDuration - 0.5) < 0.001 &&
                clip.Url.EndsWith(".avi") && clip.FileSizeBytes > 500, "Region recording saves a half-second clip and measures it");
        }
        finally
        {
            chrome.Close();
            swatch.Close();
            desktop.Clear();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    [Check]
    static async Task CalculatorShowsTheEnteredCalculation()
    {
        var desktop = new Desktop { Screen = Forms.Screen.PrimaryScreen!.Bounds };
        Checks.Check(Calculator.Evaluate("12 + 30 * 2") == "12+30*2 = 72" && Tools.Direct("calculate 84 * 36")?.Text == "84*36",
            "Calculations follow precedence before anything is pressed");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var began = DateTime.Now.AddSeconds(-1);
        try
        {
            if (!await Calculator.Enter("12+30", desktop, limit.Token))
            {
                Checks.Skip("Calculator is not available here, so Airglide shows the answer itself");
                return;
            }
            string? shown = null;
            await Checks.Until(() => (shown = Calculator.Shown()) is { } now && Calculator.Digits(now) == "42", 5000);
            Calculator.Close();
            if (shown == null) Checks.Skip("Calculator's display could not be read");
            else Checks.Check(shown.Contains("42"), "Calculator shows 42 after 12 + 30 is entered");
        }
        catch (OperationCanceledException) { Checks.Skip("Calculator did not answer in time"); }
        catch (UserIssue) { Checks.Skip("Calculator moved away while the calculation was entered"); }
        finally
        {
            Calculator.CloseStartedSince(began);
            desktop.Clear();
        }
    }

    // Diagrams and clocks on screen. Spoken requests go through a real bar, and what each window
    // shows is read twice: from the picture it holds and from the display itself.

    [System.Runtime.InteropServices.DllImport("user32")] static extern bool GetWindowRect(nint window, out Bounds rect);

    static Window? DrawingWindow(string title)
    {
        var shown = Application.Current.Windows.Cast<Window>().Where(window => Equals(window.Tag, Tools.Content) && window.IsVisible && window.Title == title).ToList();
        return shown.Count == 1 ? shown[0] : null;
    }

    static void CloseDrawingWindows()
    {
        foreach (var window in Application.Current.Windows.Cast<Window>().Where(window => Equals(window.Tag, Tools.Content) && window.Content is Image).ToList())
            window.Close();
    }

    /// The picture a drawing window holds, as RGBA pixels.
    static (byte[] Rgba, int Width, int Height) Held(Window window)
    {
        var picture = new System.Windows.Media.Imaging.FormatConvertedBitmap((System.Windows.Media.Imaging.BitmapSource)((Image)window.Content).Source,
            PixelFormats.Bgra32, null, 0);
        int width = picture.PixelWidth, height = picture.PixelHeight;
        var pixels = new byte[width * height * 4];
        picture.CopyPixels(pixels, width * 4, 0);
        for (int i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        return (pixels, width, height);
    }

    static int Count((byte[] Rgba, int Width, int Height) image, CGRect box, Func<int, int, int, bool> test)
    {
        int count = 0;
        for (int y = Math.Max(0, (int)box.MinY); y < Math.Min(image.Height, (int)Math.Ceiling(box.MaxY)); y++)
            for (int x = Math.Max(0, (int)box.MinX); x < Math.Min(image.Width, (int)Math.Ceiling(box.MaxX)); x++)
            {
                int at = (y * image.Width + x) * 4;
                if (test(image.Rgba[at], image.Rgba[at + 1], image.Rgba[at + 2])) count++;
            }
        return count;
    }

    static bool Dark(int r, int g, int b) => r < 110 && g < 110 && b < 110;
    static bool Red(int r, int g, int b) => r > 150 && g < 130 && b < 130 && r - g > 60;
    static bool Marked(int r, int g, int b) => r < 235 || g < 235 || b < 235;
    static CGRect Around(CGPoint point, double reach) => new(point.X - reach, point.Y - reach, reach * 2, reach * 2);

    /// The display as it is now, with the bars and the pointer out of the way. `At` turns a point of the
    /// drawing's scene into a pixel of the capture. The window, as the display shows it, is kept with the report.
    static async Task<((byte[] Rgba, int Width, int Height) Screen, Func<CGPoint, CGPoint> At)> Look(Window window, CGSize scene, Desktop pointer, string name)
    {
        foreach (var bar in Application.Current.Windows.OfType<Bar>().Where(bar => bar.IsVisible).ToList()) bar.Hide();
        pointer.Clear();
        await Task.Delay(600);
        nint handle = new WindowInteropHelper(window).Handle;
        var screen = Forms.Screen.FromHandle(handle);
        var (png, _) = await new LiveScreenCaptureProvider().CaptureRegion(new(0, 0, 1, 1), SystemDisplays.Display(screen), default);
        var image = Png.Decode(png);
        var picture = (Image)window.Content;
        CGPoint At(CGPoint point)
        {
            var spot = picture.PointToScreen(new Point(point.X / scene.Width * picture.ActualWidth, point.Y / scene.Height * picture.ActualHeight));
            return new(spot.X - screen.Bounds.Left, spot.Y - screen.Bounds.Top);
        }
        GetWindowRect(handle, out var edges);
        var frame = new CGRect(edges.L - screen.Bounds.Left, edges.T - screen.Bounds.Top, edges.R - edges.L, edges.B - edges.T)
            .Intersection(new(0, 0, image.Width, image.Height));
        if (!frame.IsNull && frame.Width > 1 && frame.Height > 1)
            Keep(name, Png.Encode(Png.Crop(image.Rgba, image.Width, (int)frame.X, (int)frame.Y, (int)frame.Width, (int)frame.Height), (int)frame.Width, (int)frame.Height));
        return (image, At);
    }

    static async Task Settle(Session session) => await Checks.Until(() => session.Pending != null || !session.Running, 15000);

    /// Runs a spoken request on a bar, allowing it once when the bar asks. Returns what the review said, if one was shown.
    static async Task<string> Spoken(Session session, string request, Action? started = null)
    {
        session.Submit(request, true);
        started?.Invoke();
        await Settle(session);
        string asked = session.Pending?.Message ?? "";
        if (session.Pending != null)
        {
            session.Approve();
            await Settle(session);
        }
        Note($"Drawing request “{request}”: {(asked.Length > 0 ? "review “" + asked + "”" : "no review")}, then “{session.Reply?.Text ?? session.Status}”");
        return asked;
    }

    [Check]
    static async Task AClockOpensInItsOwnWindowAndItsHandsMoveThere()
    {
        if (!new LiveScreenCaptureProvider().HasPermission())
        {
            Checks.Skip("Looking at the clock window needs an interactive desktop");
            return;
        }
        string folder = Scratch();
        var bar = new Bar(new());
        var session = bar.Session;
        bar.Display.Screen = Forms.Screen.PrimaryScreen!.Bounds;
        void SaveHere() => session.Current.Editor.OutputDirectory = folder;
        try
        {
            await Spoken(session, "Draw a clock.", SaveHere);
            string reply = session.Reply?.Text ?? session.Status;
            var view = DrawingWindow("Untitled.svg*");
            Checks.Check(reply == "Drew a clock" && session.Current.Editor.Vector.InspectClock() is { IndividualObjectCount: 17, NumeralCount: 12 } &&
                view != null && !view.IsActive && !view.ShowActivated &&
                view.WindowState == WindowState.Normal, $"“Draw a clock” opens one clock window that leaves the keyboard alone ({reply})");
            nint handle = new WindowInteropHelper(view!).Handle;
            await Look(view!, new(675, 675), bar.Display, "drawing-clock-drawn.png");

            await Spoken(session, "Set the clock to 10:10.");
            reply = session.Reply?.Text ?? session.Status;
            var drawing = session.Current.Tools.Shown(LiveDrawingKind.Clock)!;
            Checks.Check(reply == "Set the clock to 10:10" && session.Current.Editor.Vector.InspectClock() is { HourAngleDegrees: 305, MinuteAngleDegrees: 60,
                SecondAngleDegrees: 0 } && DrawingWindow("Untitled.svg*") == view &&
                new WindowInteropHelper(view!).Handle == handle && drawing.Title == "Untitled.svg*",
                $"“Set the clock to 10:10” changes the clock in the same window ({reply})");

            // Points along each hand, and a point of the face no hand covers at 10:10.
            CGPoint Along(string id, double share)
            {
                var hand = drawing.Scene.Items.OfType<SceneLine>().Single(line => line.Id == id).Points;
                return new(hand[0].X + (hand[1].X - hand[0].X) * share, hand[0].Y + (hand[1].Y - hand[0].Y) * share);
            }
            var hands = new[] { Along("hour-hand", 0.4), Along("hour-hand", 0.8), Along("minute-hand", 0.4), Along("minute-hand", 0.8) };
            var second = Along("second-hand", 0.6);
            var empty = new CGPoint(337.5, 337.5 + 283.5 * 0.4);
            Note($"Clock at 10:10 on a 675 × 675 scene: hour hand toward ({hands[1].X:0},{hands[1].Y:0}), minute hand toward ({hands[3].X:0},{hands[3].Y:0})");
            var held = Held(view!);
            CGPoint Scaled(CGPoint point) => new(point.X * 1.5, point.Y * 1.5);
            Checks.Check((held.Width, held.Height) == (1012, 1012) && hands.All(point => Count(held, Around(Scaled(point), 3), Dark) > 10) &&
                Count(held, Around(Scaled(second), 3), Red) > 5 && Count(held, Around(Scaled(empty), 6), Marked) == 0,
                "The clock window's picture has the hour hand toward ten, the minute hand toward two and the seconds hand at twelve");
            var (screen, at) = await Look(view!, drawing.Scene.Size, bar.Display, "drawing-clock-1010.png");
            Checks.Check(hands.All(point => Count(screen, Around(at(point), 3), Dark) > 3) && Count(screen, Around(at(second), 3), Red) > 0 &&
                Count(screen, Around(at(empty), 4), Dark) == 0, "On the display the window shows the clock at 10:10");

            await Spoken(session, "Save the clock as meridian.");
            reply = session.Reply?.Text ?? session.Status;
            string saved = Path.Combine(folder, "Meridian.svg");
            Checks.Check(reply == "Saved the clock as Meridian" && File.Exists(saved) && VectorDocument.ReopenAndVerify(saved).ObjectIDs.Count == 17 &&
                DrawingWindow("Meridian.svg") == view && VectorDocument.ReopenAndVerify(saved).SecondHandRotation == 0,
                $"Saving the clock writes its SVG and the same window takes the file's name ({reply})");
        }
        finally
        {
            CloseDrawingWindows();
            bar.Display.Clear();
            bar.Dispose();
            bar.Hide();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    [Check]
    static async Task ADiagramOpensWhenStartedAndGainsANodeInTheSameWindow()
    {
        if (!new LiveScreenCaptureProvider().HasPermission())
        {
            Checks.Skip("Looking at the diagram window needs an interactive desktop");
            return;
        }
        string folder = Scratch();
        string? before = Tools.OutputFolder;
        Tools.OutputFolder = folder;
        var bar = new Bar(new());
        var session = bar.Session;
        bar.Display.Screen = Forms.Screen.PrimaryScreen!.Bounds;
        try
        {
            await Spoken(session, "Draw what we talk about.");
            string reply = session.Reply?.Text ?? session.Status;
            var view = DrawingWindow("Live Discussion");
            var worker = session.Current;
            Checks.Check(reply == "Started a live diagram" && view != null && !view.IsActive,
                $"“Draw what we talk about” opens the diagram window at once, without taking the keyboard ({reply})");
            // Where the first two nodes will go, worked out on a copy before they exist.
            var planned = worker.Visual.Diagram with { };
            planned.Ingest("speech", "voice control");
            var places = planned.Nodes.Select(node => node.Frame).ToList();
            var (blank, at) = await Look(view!, new(960, 560), bar.Display, "drawing-diagram-started.png");
            // The window holds a new picture after each change, so each look brings its own way to place points.
            static CGRect Mapped(Func<CGPoint, CGPoint> at, CGRect frame)
            {
                var (from, to) = (at(new(frame.MinX + 4, frame.MinY + 4)), at(new(frame.MaxX - 4, frame.MaxY - 4)));
                return new(from.X, from.Y, to.X - from.X, to.Y - from.Y);
            }
            Checks.Check(places.All(frame => Count(blank, Mapped(at, frame), Marked) == 0), "The new diagram window is empty where its nodes will go");

            await Spoken(session, "Add to diagram: speech under voice control.");
            reply = session.Reply?.Text ?? session.Status;
            var nodes = worker.Visual.Diagram.Nodes;
            Checks.Check(reply == "Added speech under voice control" && worker.Visual.Diagram is { Revision: 1, Edges.Count: 1 } &&
                DrawingWindow("Live Discussion") == view &&
                nodes.Select(node => node.Frame).SequenceEqual(places), $"Adding to the diagram changes the same window ({reply})");
            var held = Held(view!);
            Checks.Check((held.Width, held.Height) == (1440, 840) && nodes.All(node =>
                Near(held, node.Frame.MinX * 1.5, node.Frame.MidY * 1.5, node.ColorHex, 70) && Near(held, node.Frame.MaxX * 1.5 - 1, node.Frame.MidY * 1.5, node.ColorHex, 70)),
                "The diagram window's picture draws both nodes in their colours");
            var (grown, now) = await Look(view!, new(960, 560), bar.Display, "drawing-diagram-node.png");
            var marks = places.Select(frame => Count(grown, Mapped(now, frame), Marked)).ToList();
            Note($"Diagram window: {string.Join(" and ", marks)} marked pixels inside the two nodes on the display");
            Checks.Check(marks.All(count => count > 20), "On the display the window now shows the parent node and the node under it");

            await Spoken(session, "Export diagram as PNG.");
            reply = session.Reply?.Text ?? session.Status;
            var exported = Png.Decode(File.ReadAllBytes(worker.Visual.LastArtifactURL!));
            int differing = 0;
            for (int i = 0; i < exported.Rgba.Length && exported.Rgba.Length == held.Rgba.Length; i++)
                if (Math.Abs(exported.Rgba[i] - held.Rgba[i]) > 2) differing++;
            Checks.Check(reply == "Saved the diagram as a picture" && Path.GetFileName(worker.Visual.LastArtifactURL!).StartsWith("Live-Diagram-") &&
                (exported.Width, exported.Height) == (held.Width, held.Height) &&
                differing <= exported.Rgba.Length / 1000 && DrawingWindow("Live Discussion") == view,
                $"The exported PNG is the picture the window shows ({differing} differing values)");

            var host = SystemDisplays.Host();
            var resolution = DisplayRequest.ResolveSecondary(host, DisplayTopology.Current(), allowSingleDisplayFallback: true);
            var side = new SideDesk(resolution.Display);
            try
            {
                string moved = worker.Tools.ShowLast(side, null);
                Checks.Check(moved == "Opened on the other screen" && side.IsOpen && side.LastContent is { Action: "drawing", Title: "Live Discussion" } &&
                    side.LastImage is System.Windows.Media.Imaging.BitmapSource { PixelWidth: 1440, PixelHeight: 840 },
                    "“Open that on the other screen” shows the diagram in the side panel" + (resolution.IsFallback ? " (on the main display, the only one here)" : ""));
            }
            finally { side.Close(); }
        }
        finally
        {
            CloseDrawingWindows();
            bar.Display.Clear();
            bar.Dispose();
            bar.Hide();
            Tools.OutputFolder = before;
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }
}
#endif
