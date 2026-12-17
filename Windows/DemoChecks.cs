#if DEBUG
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Threading;

namespace Airglide;

/// The demo script, the requests the recordings use in their order, said to a real bar on the real desktop with no model,
/// reviews allowed with a real click. Every request must answer in time, answer as it should and leave a result that can
/// be seen, while the interface thread never stops for long. Run on its own: Airglide.exe --test report --only DemoScript,
/// with --demo-rounds N for N rounds in one run of the app (three when not given).
static class DemoChecks
{
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint SendMessageW(nint window, int message, nint wide, string text);
    [DllImport("user32")] static extern nint SendMessageW(nint window, int message, nint wide, nint low);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint window, StringBuilder text, int count);

    // What each kind of request may take, in milliseconds: until its reply or review shows, then until what it did can be
    // seen. Offline requests answer at once; Explorer and other apps start on their own time.
    enum Kind { Reply, Window, File, Explorer, App, Keys }
    static readonly Dictionary<Kind, (int Reply, int Result)> Limits = new()
    {
        [Kind.Reply] = (5000, 2000),     // a reply in the bar, or a change to it
        [Kind.Window] = (5000, 3000),    // a chart, clock or diagram drawn in its window
        [Kind.File] = (5000, 3000),      // a file written
        [Kind.Explorer] = (5000, 10000), // File Explorer showing a file selected
        [Kind.App] = (5000, 5000),       // an app brought to the front, or what it shows changed
        [Kind.Keys] = (5000, 3000),      // keys or text reaching the app in front
    };
    // The longest the interface thread may go without running.
    const int InterfaceLimit = 2000;

    /// Watches Airglide's interface thread from a thread of its own: a timer on the interface thread notes each time it
    /// runs, and the watcher measures the longest gap. A gap past the limit is noted with what the assistant was doing.
    sealed class InterfaceWatch : IDisposable
    {
        readonly DispatcherTimer beat = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(50) };
        readonly Thread watcher;
        readonly Stopwatch clock = Stopwatch.StartNew();
        long lastBeat, stepLongest, longest;
        volatile bool done, paused;
        volatile string doing = "";
        public readonly List<string> Stalls = new();
        public Func<string> Activity = () => "";

        public InterfaceWatch()
        {
            beat.Tick += (_, _) =>
            {
                Interlocked.Exchange(ref lastBeat, clock.ElapsedMilliseconds);
                doing = Activity();
            };
            beat.Start();
            Interlocked.Exchange(ref lastBeat, clock.ElapsedMilliseconds);
            watcher = new Thread(() =>
            {
                bool stalled = false;
                while (!done)
                {
                    long gap = paused ? 0 : clock.ElapsedMilliseconds - Interlocked.Read(ref lastBeat);
                    if (gap > Interlocked.Read(ref stepLongest)) Interlocked.Exchange(ref stepLongest, gap);
                    if (gap > Interlocked.Read(ref longest)) Interlocked.Exchange(ref longest, gap);
                    if (gap > InterfaceLimit && !stalled)
                    {
                        stalled = true;
                        lock (Stalls) Stalls.Add($"mark=stall gap_ms>{InterfaceLimit} during “{Step}” · last seen doing: {doing}");
                    }
                    else if (gap < 200) stalled = false;
                    Thread.Sleep(20);
                }
            }) { IsBackground = true, Name = "Interface watch" };
            watcher.Start();
        }

        public string Step = "";
        /// While the check itself tidies up between rounds, the interface thread is busy with the check, not with Airglide.
        public bool Paused
        {
            get => paused;
            set
            {
                Interlocked.Exchange(ref lastBeat, clock.ElapsedMilliseconds);
                paused = value;
            }
        }
        public long Longest => Interlocked.Read(ref longest);
        public long TakeStepLongest() => Interlocked.Exchange(ref stepLongest, 0);
        public void Dispose()
        {
            done = true;
            beat.Stop();
            watcher.Join(500);
        }
    }

    sealed record Step(string Words, Kind Kind, bool Reviewed, Func<Task>? Before, Func<(bool Ok, string Seen)> Result);

    static Button? Find(DependencyObject parent, string name)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Button button && AutomationProperties.GetName(button) == name && button.IsVisible) return button;
            if (Find(child, name) is { } found) return found;
        }
        return null;
    }

    static List<Window> Results() => Application.Current.Windows.Cast<Window>().Where(window => Equals(window.Tag, Tools.Content) && window.IsVisible).ToList();
    static Window? Drawing(string title) => Results().SingleOrDefault(window => window.Title == title);
    static List<Window> Charts() => Results().Where(window => window.Content is Image && window.Title != "Live Discussion" && !window.Title.EndsWith(".svg*") &&
        !window.Title.EndsWith(".svg") && window.Title != "Airglide Calculator").ToList();
    static nint Handle(Window window) => new System.Windows.Interop.WindowInteropHelper(window).Handle;

    static string ProcessOf(nint window)
    {
        GetWindowThreadProcessId(window, out int pid);
        try { using var app = Process.GetProcessById(pid); return app.ProcessName; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return "pid " + pid; }
    }

    static string ClassOf(nint window)
    {
        var name = new StringBuilder(64);
        GetClassNameW(window, name, name.Capacity);
        return name.ToString();
    }

    // The chart in its window has one bar of the palette's colour for each row, as the chart checks read it.
    static bool ShowsBars(Tools tools, int count) => tools.LastChart is { } chart && tools.LastImage is { } image &&
        new ChartArt(chart).Bars() is var bars && bars.Count == count &&
        bars.Select((bar, i) => VisualChecks.Shows(image, new(bar.MidX, bar.MidY), ChartArt.Colors[i])).All(shown => shown);

    static int Tabs(string title)
    {
        var more = System.Text.RegularExpressions.Regex.Match(title, @" and (\d+) more page");
        return more.Success ? int.Parse(more.Groups[1].Value) + 1 : 1;
    }

    // How red the bar's reply is drawn, in pixels of the reply as it is rendered. It is drawn from its own corner, so its
    // place in the bar does not move it out of the picture.
    static int RedPixels(FrameworkElement view)
    {
        if (view.ActualWidth < 1 || view.ActualHeight < 1) return 0;
        var picture = new System.Windows.Media.Imaging.RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var drawn = new DrawingVisual();
        using (var context = drawn.RenderOpen())
            context.DrawRectangle(new VisualBrush(view) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                null, new Rect(0, 0, view.ActualWidth, view.ActualHeight));
        picture.Render(drawn);
        var pixels = new byte[(int)view.ActualWidth * (int)view.ActualHeight * 4];
        picture.CopyPixels(pixels, (int)view.ActualWidth * 4, 0);
        int red = 0;
        for (int i = 0; i + 3 < pixels.Length; i += 4)
            if (VisualChecks.Red(pixels[i + 2], pixels[i + 1], pixels[i])) red++;
        return red;
    }

    static string? Clipboard()
    {
        for (int attempt = 0; attempt < 5; attempt++)
            try { return System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : ""; }
            catch (COMException) { Thread.Sleep(50); }
        return null;
    }

    [Check(Explicit = true, Minutes = 30)]
    static async Task DemoScript()
    {
        int rounds = int.TryParse(Program.Option("--demo-rounds"), out int asked) && asked > 0 ? asked : 3;
        var started = new List<Process>();
        var lines = new List<string>();
        string scratch = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "airglide-demo-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        string? output = Tools.OutputFolder;
        Tools.OutputFolder = scratch;
        string edgePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe");
        var bar = new Bar(new());
        var session = bar.Session;
        using var watch = new InterfaceWatch();
        watch.Activity = () => session.Current is { } worker ? $"{worker.Status} {worker.Progress}".Trim() : "";
        var process = Stopwatch.StartNew();
        Timings? timings = null;
        int passed = 0;
        (string Words, long Ms, int Round) slowest = ("", 0, 0);
        nint front = GetForegroundWindow();
        string table = Path.Combine(Environment.CurrentDirectory, "artifacts");
        Directory.CreateDirectory(table);
        string tableFile = Path.Combine(table, "demo-reliability.txt");
        void Write(string line)
        {
            lines.Add(line);
            File.AppendAllText(tableFile, line + "\n");
        }
        try
        {
            if (await ActionExecutionChecks.OpenNotepad(started) is not var (_, notepad))
            {
                Checks.Skip("No classic Notepad opened a window in front");
                return;
            }
            // The app opens as it does for a person: the mark, then everything it watches, the speech warm-up included,
            // while the first request is already being said.
            bar.Open(expand: false);
            bar.Display.Screen = Forms.Screen.PrimaryScreen!.Bounds;
            // Each step of every request is timed into the artifacts too, so a slow one shows where its time went.
            session.Timing = timings = Timings.Open(new[] { "--timings", Path.Combine(table, $"demo-timings-{Environment.ProcessId}.txt") });
            bar.StartWatchers();
            session.Current.Editor.OutputDirectory = scratch;
            Write($"# process {Environment.ProcessId} · {rounds} round(s) · started {DateTime.UtcNow:u} · limits: " +
                string.Join(", ", Limits.Select(limit => $"{limit.Key} reply {limit.Value.Reply} ms, result {limit.Value.Result} ms")) +
                $", interface {InterfaceLimit} ms");
            for (int round = 1; round <= rounds; round++)
            {
                var began = DateTime.Now.AddSeconds(-1);
                Process? edge = null;
                nint edgeWindow = 0;
                bool all = true;
                watch.Paused = true;
                try
                {
                    // Edge with a profile of its own and a long page that says in its title how far it was scrolled, behind Notepad.
                    if (File.Exists(edgePath))
                    {
                        string profile = Path.Combine(scratch, "edge-" + round);
                        Directory.CreateDirectory(profile);
                        string page = Path.Combine(profile, "long.html");
                        File.WriteAllText(page, "<title>Long page</title><script>onscroll=()=>document.title='scrolled '+Math.round(scrollY)</script>" +
                            string.Concat(Enumerable.Range(1, 300).Select(line => $"<p>Line {line} of a long page.</p>")));
                        var info = new ProcessStartInfo(edgePath) { UseShellExecute = false };
                        foreach (var part in new[] { "--user-data-dir=" + Path.Combine(profile, "data"), "--no-first-run", "--no-default-browser-check",
                                     "--disable-features=msEdgeWelcomePage", "--new-window", new Uri(page).AbsoluteUri })
                            info.ArgumentList.Add(part);
                        edge = Process.Start(info);
                        await Checks.Until(() =>
                        {
                            edge?.Refresh();
                            edgeWindow = edge == null || edge.HasExited ? 0 : edge.MainWindowHandle;
                            return edgeWindow != 0 && FocusChecks.Title(edgeWindow).StartsWith("Long page");
                        }, 20000);
                        await Task.Delay(1000);
                    }
                    FocusChecks.Reset(notepad, "", 0, 0);
                    LiveDesktopDriver.Foreground(notepad);
                    await Checks.Until(() => GetForegroundWindow() == notepad);
                    await Task.Delay(300);
                    watch.Paused = false;

                    var tools = () => session.Current.Tools;
                    bool Above(Window window) => PointerChecks.Place(Handle(window)) is int place && place >= 0 &&
                        (PointerChecks.Place(notepad) is int app && (app < 0 || place < app));
                    (bool, string) Chart(Func<Tools, bool> drawn)
                    {
                        var charts = Charts();
                        if (charts.Count != 1) return (false, $"{charts.Count} chart windows");
                        var t = tools();
                        bool shows = charts[0].Content is Image { Source: var source } && source == t.LastImage;
                        bool above = Above(charts[0]);
                        return (shows && drawn(t) && above, $"{charts[0].Title} · {t.LastChart?.Action} of {t.LastChart?.Values.Length} · " +
                            $"{(shows ? "window shows it" : "window shows another picture")} · {(drawn(t) ? "drawn" : "NOT DRAWN")} · {(above ? "above the app" : "BELOW the app")}");
                    }
                    ChartArt Art() => new(tools().LastChart!);
                    var image = () => tools().LastImage!;

                    double redScale = 0, height = 0;
                    int tabs = 0, items = 0, revision = 0;
                    (byte[] Rgba, int Width, int Height) picture = default;
                    string shownDigits = "", draft = "";
                    var stepStarted = DateTime.Now;

                    var steps = new List<Step>
                    {
                        new("Can you hear me?", Kind.Reply, false, null, () =>
                            (session.Reply?.Text is { Length: > 0 } said && bar.Reads == said, $"reply “{session.Reply?.Text}” · bar shows “{bar.Reads}”")),
                        new("Write that in red.", Kind.Reply, false, null, () =>
                        {
                            uint? red = ReplyStyle.Rgb(ReplyStyle.Edit("write that in red")?.Color);
                            int pixels = RedPixels(bar.Answer);
                            bool ok = red != null && ReplyStyle.Rgb(session.Reply?.Style.Color) == red && ReplyStyle.Rgb(bar.Answer.StyleInfo.Color) == red && pixels > 30;
                            return (ok, $"reply colour {session.Reply?.Style.Color ?? "none"} · bar draws {bar.Answer.StyleInfo.Color ?? "none"} · {pixels} red pixels");
                        }),
                        new("Make it way bigger.", Kind.Reply, false, async () =>
                        {
                            redScale = session.Reply?.Style.Scale ?? 1;
                            height = bar.Answer.ActualHeight;
                            await Task.CompletedTask;
                        }, () =>
                        {
                            double scale = session.Reply?.Style.Scale ?? 1;
                            bool ok = scale > redScale && bar.Answer.StyleInfo.Scale == scale && bar.Answer.ActualHeight > height &&
                                ReplyStyle.Rgb(session.Reply?.Style.Color) == ReplyStyle.Rgb(ReplyStyle.Edit("write that in red")?.Color);
                            return (ok, $"scale {redScale} → {scale} · reply drawn {height:0} → {bar.Answer.ActualHeight:0} px high · colour {session.Reply?.Style.Color}");
                        }),
                        new("Get rid of that.", Kind.Reply, false, null, () =>
                            (session.Reply == null && bar.Reads.Length == 0, $"reply “{session.Reply?.Text}” · bar shows “{bar.Reads}”")),
                        new("Make a bar chart with Live 2, Fixture 44, Partial 20, Reference 3, Blocked 1.", Kind.Window, false, null,
                            () => Chart(t => t.LastChart is { Action: "bar" } chart && chart.Values.SequenceEqual(new[] { 2d, 44, 20, 3, 1 }) && ShowsBars(t, 5))),
                        new("Make it a pie chart.", Kind.Window, false, null, () => Chart(t => t.LastChart is { Action: "pie" } &&
                            !VisualChecks.Shows(image(), ChartArt.Centre, "#111B2D", 40) && VisualChecks.Shows(image(), VisualChecks.InSegment(Art(), 1, 60), ChartArt.Colors[1]) &&
                            VisualChecks.Shows(image(), VisualChecks.InSegment(Art(), 1, 170), ChartArt.Colors[1]))),
                        new("Make it a donut chart.", Kind.Window, false, null, () => Chart(t => t.LastChart is { Action: "donut" } &&
                            VisualChecks.Shows(image(), VisualChecks.InSegment(Art(), 1, 60), "#111B2D", 24) &&
                            VisualChecks.Shows(image(), VisualChecks.InSegment(Art(), 1, 158), ChartArt.Colors[1]))),
                        new("Make it a bar chart.", Kind.Window, false, null, () => Chart(t => t.LastChart is { Action: "bar" } && ShowsBars(t, 5))),
                        new("Draft the chart for ana@example.com", Kind.Explorer, false, null, () =>
                        {
                            draft = Directory.EnumerateFiles(scratch, "*.eml", SearchOption.AllDirectories).Where(file => File.GetLastWriteTime(file) >= stepStarted)
                                .OrderByDescending(File.GetLastWriteTime).FirstOrDefault() ?? "";
                            var selected = FileRevealChecks.Explorers().SelectMany(explorer => explorer.Selected).ToList();
                            bool ok = draft.Length > 0 && selected.Contains(draft, StringComparer.OrdinalIgnoreCase);
                            return (ok, $"{(draft.Length > 0 ? Path.GetFileName(draft) : "no .eml written")} · Explorer selects {string.Join(", ", selected.Select(Path.GetFileName))}");
                        }),
                        // File Explorer came to the front with the draft; the person goes back to the app.
                        new("Draw a clock.", Kind.Window, false, async () =>
                        {
                            LiveDesktopDriver.Foreground(notepad);
                            await Checks.Until(() => GetForegroundWindow() == notepad);
                            await Task.Delay(300);
                        }, () =>
                        {
                            var shown = tools().Shown(LiveDrawingKind.Clock);
                            var view = shown == null ? null : Drawing(shown.Title);
                            bool ok = view != null && Above(view) && GetForegroundWindow() == notepad;
                            return (ok, $"{(view == null ? "no clock window" : view.Title)} · {(view != null && Above(view) ? "above the app" : "not above the app")} · " +
                                $"keyboard with {ProcessOf(GetForegroundWindow())}");
                        }),
                        new("Set the clock to 10:10.", Kind.Window, false, null, () =>
                        {
                            var shown = tools().Shown(LiveDrawingKind.Clock);
                            var view = shown == null ? null : Drawing(shown.Title);
                            if (shown == null || view == null) return (false, "no clock window");
                            double Angle(string id)
                            {
                                var hand = shown.Scene.Items.OfType<SceneLine>().Single(line => line.Id == id).Points;
                                double degrees = Math.Atan2(hand[1].X - hand[0].X, hand[0].Y - hand[1].Y) * 180 / Math.PI;
                                return (degrees + 360) % 360;
                            }
                            CGPoint Along(string id, double share)
                            {
                                var hand = shown.Scene.Items.OfType<SceneLine>().Single(line => line.Id == id).Points;
                                return new(hand[0].X + (hand[1].X - hand[0].X) * share, hand[0].Y + (hand[1].Y - hand[0].Y) * share);
                            }
                            double hour = Angle("hour-hand"), minute = Angle("minute-hand");
                            var held = VisualChecks.Held(view);
                            bool drawn = new[] { Along("hour-hand", 0.4), Along("hour-hand", 0.8), Along("minute-hand", 0.4), Along("minute-hand", 0.8) }
                                .All(point => VisualChecks.Count(held, VisualChecks.Around(new(point.X * 1.5, point.Y * 1.5), 3), VisualChecks.Dark) > 10);
                            bool ok = Math.Abs(hour - 305) < 3 && Math.Abs(minute - 60) < 3 && drawn && Above(view);
                            return (ok, $"hour hand {hour:0}°, minute hand {minute:0}° · window {(drawn ? "draws them" : "does NOT draw them")} · " +
                                $"{(Above(view) ? "above the app" : "BELOW the app")}");
                        }),
                        new("Add fine ticks.", Kind.Window, false, async () =>
                        {
                            items = tools().Shown(LiveDrawingKind.Clock)?.Scene.Items.Count ?? 0;
                            var shown = tools().Shown(LiveDrawingKind.Clock);
                            picture = shown != null && Drawing(shown.Title) is { } view ? VisualChecks.Held(view) : default;
                            await Task.CompletedTask;
                        }, () =>
                        {
                            var shown = tools().Shown(LiveDrawingKind.Clock);
                            var view = shown == null ? null : Drawing(shown.Title);
                            int now = shown?.Scene.Items.Count ?? 0;
                            bool redrawn = view != null && picture.Rgba != null && !VisualChecks.Held(view).Rgba.SequenceEqual(picture.Rgba);
                            return (now > items && redrawn, $"{items} → {now} objects · window {(redrawn ? "redrawn" : "NOT redrawn")}");
                        }),
                        new("Save the clock as Meridian.", Kind.File, false, null, () =>
                        {
                            string saved = Path.Combine(scratch, "Meridian.svg");
                            bool written = File.Exists(saved) && File.GetLastWriteTime(saved) >= stepStarted;
                            bool titled = Drawing("Meridian.svg") != null;
                            return (written && titled, $"{(written ? "Meridian.svg written" : "no Meridian.svg")} · {(titled ? "window titled Meridian.svg" : "window not renamed")}");
                        }),
                        new("Draw what we talk about.", Kind.Window, false, null, () =>
                        {
                            var view = Drawing("Live Discussion");
                            bool ok = view != null && Above(view) && GetForegroundWindow() == notepad;
                            return (ok, $"{(view == null ? "no diagram window" : view.Title)} · {(view != null && Above(view) ? "above the app" : "not above the app")} · " +
                                $"keyboard with {ProcessOf(GetForegroundWindow())}");
                        }),
                        new("Add to diagram: speech under voice control.", Kind.Window, false, async () =>
                        {
                            revision = session.Current.Visual.Diagram.Revision;
                            picture = Drawing("Live Discussion") is { } view ? VisualChecks.Held(view) : default;
                            await Task.CompletedTask;
                        }, () =>
                        {
                            var diagram = session.Current.Visual.Diagram;
                            bool nodes = diagram.Nodes.Any(node => node.Label.Contains("speech", StringComparison.OrdinalIgnoreCase)) &&
                                diagram.Nodes.Any(node => node.Label.Contains("voice control", StringComparison.OrdinalIgnoreCase));
                            var view = Drawing("Live Discussion");
                            bool redrawn = view != null && picture.Rgba != null && !VisualChecks.Held(view).Rgba.SequenceEqual(picture.Rgba);
                            return (nodes && diagram.Revision > revision && redrawn, $"revision {revision} → {diagram.Revision} · nodes {string.Join(", ", diagram.Nodes.Select(node => node.Label))} · " +
                                $"window {(redrawn ? "redrawn" : "NOT redrawn")}");
                        }),
                        new("Export diagram as PNG.", Kind.File, false, null, () =>
                        {
                            string? file = session.Current.Visual.LastArtifactURL;
                            bool ok = file != null && file.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && File.Exists(file) && File.GetLastWriteTime(file) >= stepStarted;
                            return (ok, file == null ? "no file" : Path.GetFileName(file) + (File.Exists(file) ? " written" : " missing"));
                        }),
                    };
                    if (edgeWindow != 0)
                    {
                        string Shown() => FocusChecks.Title(edgeWindow);
                        steps.Add(new("Switch to Edge.", Kind.App, false, null, () =>
                        {
                            nint now = GetForegroundWindow();
                            return (now == edgeWindow, $"in front {ProcessOf(now)} “{FocusChecks.Title(now)}”");
                        }));
                        steps.Add(new("Scroll down.", Kind.Keys, false, null, () => (Shown().StartsWith("scrolled"), Shown())));
                        steps.Add(new("Open a new tab.", Kind.Keys, false, async () => { tabs = Tabs(Shown()); await Task.CompletedTask; },
                            () => (Tabs(Shown()) == tabs + 1, $"{tabs} → {Tabs(Shown())} tabs · {Shown()}")));
                        steps.Add(new("Close this tab.", Kind.Keys, true, async () => { tabs = Tabs(Shown()); await Task.CompletedTask; },
                            () => (Tabs(Shown()) == tabs - 1, $"{tabs} → {Tabs(Shown())} tabs · {Shown()}")));
                    }
                    else Write($"round {round} · SKIP Edge steps: Microsoft Edge is not installed here");
                    steps.AddRange(new Step[]
                    {
                        new("Open Calculator.", Kind.App, false, null, () =>
                        {
                            nint now = GetForegroundWindow();
                            bool ok = FocusChecks.Title(now).Contains("Calculator");
                            return (ok, $"in front {ProcessOf(now)} {ClassOf(now)} “{FocusChecks.Title(now)}”");
                        }),
                        new("Open Calculator and add 2 and 2.", Kind.App, false, null, () =>
                        {
                            shownDigits = Calculator.Shown() is { } shown ? Calculator.Digits(shown) : "";
                            return (shownDigits == "4", $"Calculator shows “{Calculator.Shown()}”");
                        }),
                        new("Click 7 in Calculator.", Kind.App, false, null, () =>
                        {
                            string now = Calculator.Shown() is { } shown ? Calculator.Digits(shown) : "";
                            return (now.EndsWith('7') && now != shownDigits, $"Calculator shows “{Calculator.Shown()}”");
                        }),
                        new("Type hello world.", Kind.Keys, true, async () =>
                        {
                            FocusChecks.Reset(notepad, "", 0, 0);
                            LiveDesktopDriver.Foreground(notepad);
                            await Checks.Until(() => GetForegroundWindow() == notepad);
                            await Task.Delay(300);
                        }, () => (FocusChecks.Text(notepad).StartsWith("hello world"), $"Notepad holds “{FocusChecks.Text(notepad)}”")),
                        new("Select all.", Kind.Keys, false, null, () =>
                        {
                            var (start, end) = FocusChecks.Selection(notepad);
                            int length = ActionExecutionChecks.NotepadText(notepad).Length;
                            return (start == 0 && end == length && length > 0, $"selection {start}–{end} of {length}");
                        }),
                        new("Copy that.", Kind.Keys, false, async () =>
                        {
                            try { System.Windows.Clipboard.SetText("before copying"); } catch (COMException) { }
                            await Task.CompletedTask;
                        }, () =>
                        {
                            string? copied = Clipboard();
                            return (copied == ActionExecutionChecks.NotepadText(notepad) && copied?.Length > 0, $"clipboard “{copied}”");
                        }),
                        new("Show my files.", Kind.Explorer, false, null, () =>
                        {
                            string? newest = SavedFiles.Kind(Tools.Direct("Show my files.")?.Text).Newest(Tools.SavedFolders());
                            var selected = FileRevealChecks.Explorers().SelectMany(explorer => explorer.Selected).ToList();
                            bool ok = newest != null && selected.Contains(newest, StringComparer.OrdinalIgnoreCase);
                            return (ok, $"newest {Path.GetFileName(newest ?? "none")} · Explorer selects {string.Join(", ", selected.Select(Path.GetFileName))}");
                        }),
                    });

                    foreach (var step in steps)
                    {
                        watch.Step = step.Words;
                        // Saved drawings go to the scratch folder, as charts and drafts do.
                        session.Current.Editor.OutputDirectory = scratch;
                        if (step.Before != null) await step.Before();
                        var limit = Limits[step.Kind];
                        stepStarted = DateTime.Now.AddMilliseconds(-50);
                        watch.TakeStepLongest();
                        var clock = Stopwatch.StartNew();
                        bool reviewed = false, answered;
                        string kind;
                        bar.Submit(step.Words, true);
                        // The reply, or the review, shows; a request that changes only the reply needs no task.
                        answered = await Checks.Until(() => session.Pending != null || !session.Current.Running, limit.Reply);
                        long replyMs = clock.ElapsedMilliseconds;
                        long resultFrom = replyMs;
                        if (session.Pending != null)
                        {
                            reviewed = true;
                            await Checks.Until(() => bar.Team.Exists(agent => agent.Asking && Find(agent, "Allow once") != null), 2000);
                            // The review grows out of the bar, and a person reads it before clicking Allow once where it rests.
                            await Task.Delay(900);
                            var asking = bar.Team.Find(agent => agent.Asking);
                            if (asking != null && Find(asking, "Allow once") is { } allow)
                                FocusChecks.Click(allow.PointToScreen(new Point(allow.ActualWidth / 2, allow.ActualHeight / 2)));
                            await Checks.Until(() => session.Pending == null, 3000);
                            resultFrom = clock.ElapsedMilliseconds;
                            await Checks.Until(() => !session.Current.Running, limit.Reply);
                        }
                        var worker = session.Current;
                        kind = session.Pending != null ? "still asking" : worker.Running ? "still working" :
                            worker.Error != null ? "error: " + worker.Error : worker.Status is WorkerStatus.Failed or WorkerStatus.Cancelled ? worker.Status.ToString().ToLowerInvariant() :
                            "done";
                        (bool Ok, string Seen) result = (false, "");
                        var until = Stopwatch.StartNew();
                        while (true)
                        {
                            try { result = step.Result(); }
                            catch (Exception e) when (e is not OutOfMemoryException) { result = (false, "could not read the result: " + e.Message); }
                            if (result.Ok || until.ElapsedMilliseconds > limit.Result) break;
                            await Task.Delay(100);
                        }
                        long resultMs = result.Ok ? clock.ElapsedMilliseconds : -1;
                        long gap = watch.TakeStepLongest();
                        bool ok = answered && kind == "done" && reviewed == step.Reviewed && result.Ok && gap <= InterfaceLimit;
                        all &= ok;
                        if (resultMs > slowest.Ms) slowest = (step.Words, resultMs, round);
                        Write($"round {round} · “{step.Words}” · reply {(answered ? replyMs + " ms" : "NONE in " + limit.Reply + " ms")} · " +
                            $"result {(resultMs >= 0 ? resultMs + " ms" : "NOT SEEN in " + limit.Result + " ms")} · gap {gap} ms · {(ok ? "OK " : "BAD")} · " +
                            $"{(reviewed ? "asked, allowed with a click · " : "")}{kind} · {(session.Reply?.Text is { } said ? "“" + said + "” · " : "")}{result.Seen}");
                        if (!ok && !answered && worker.Running)
                            Write($"round {round} · still working on “{step.Words}” after {limit.Reply} ms: {worker.Status} {worker.Progress}");
                        // A request still running is stopped before the next one, so a stall shows once and the round goes on.
                        if (worker.Running || session.Pending != null) session.Stop();
                        await Task.Delay(250);
                    }
                }
                finally
                {
                    watch.Paused = true;
                    foreach (var window in Results()) window.Close();
                    FileRevealChecks.CloseUnder(scratch);
                    try { if (edge is { HasExited: false }) edge.Kill(true); } catch (InvalidOperationException) { }
                    edge?.Dispose();
                    foreach (var helper in Process.GetProcessesByName("msedge"))
                        try { if (helper.StartTime >= began) helper.Kill(); }
                        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                        finally { helper.Dispose(); }
                    Calculator.CloseStartedSince(began);
                    await Task.Delay(500);
                    watch.Paused = false;
                }
                if (all) passed++;
                Write($"round {round} · {(all ? "PASSED" : "FAILED")} · interface longest gap so far {watch.Longest} ms");
            }
        }
        finally
        {
            // The watch ends with the script, before the check tidies up.
            watch.Dispose();
            lock (watch.Stalls) foreach (var stall in watch.Stalls) Write(stall);
            Write($"# summary · process {Environment.ProcessId} · {passed} of {rounds} round(s) passed · slowest “{slowest.Words}” {slowest.Ms} ms in round {slowest.Round} · " +
                $"interface longest gap {watch.Longest} ms · {watch.Stalls.Count} stall(s) · {process.Elapsed.TotalSeconds:0} s");
            bar.Dispose();
            bar.Hide();
            timings?.Dispose();
            ActionExecutionChecks.CloseNotepads(started);
            Tools.OutputFolder = output;
            try { Directory.Delete(scratch, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (front != 0) LiveDesktopDriver.Foreground(front);
        }
        Checks.Check(passed == rounds && watch.Stalls.Count == 0, $"The demo script passed {passed} of {rounds} round(s) in a row:\n  " + string.Join("\n  ", lines));
    }
}
#endif
