#if DEBUG
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Airglide;

/// Keyboard requests run after a wheel scroll or an edit allowed with a click, however the person moves the pointer
/// afterwards, while moving it in the middle of a click or a scroll still pauses the work. The windows that show a
/// result come up above the app the request was made in.
static class PointerChecks
{
    [DllImport("user32")] static extern bool GetCursorPos(out System.Drawing.Point point);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] static extern bool ShowWindow(nint window, int command);
    [DllImport("user32")] static extern bool GetWindowRect(nint window, out Edges rect);
    [DllImport("user32")] static extern nint WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32")] static extern nint GetAncestor(nint window, int flags);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32")] static extern bool EnumWindows(Visit visit, nint state);
    [DllImport("user32")] static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint SendMessageW(nint window, int message, nint wide, string text);
    [DllImport("user32")] static extern nint SendMessageW(nint window, int message, nint wide, nint low);
    delegate bool Visit(nint window, nint state);
    [StructLayout(LayoutKind.Sequential)] struct Edges { public int L, T, R, B; }

    static System.Drawing.Point Pointer() => GetCursorPos(out var at) ? at : default;

    static double Distance(System.Drawing.Point a, System.Drawing.Point b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

    // The real pointer moved by hand to the corner of the screen farthest from where it is, more than 300 px away.
    internal static string Away()
    {
        var screen = Forms.Screen.PrimaryScreen!.Bounds;
        var from = Pointer();
        var corners = new[] { new System.Drawing.Point(screen.Left + 40, screen.Bottom - 40), new System.Drawing.Point(screen.Right - 40, screen.Bottom - 40),
            new System.Drawing.Point(screen.Left + 40, screen.Top + screen.Height / 2), new System.Drawing.Point(screen.Right - 40, screen.Top + screen.Height / 2) };
        var to = corners.OrderByDescending(corner => Distance(corner, from)).First();
        FocusChecks.Move(new Point(to.X, to.Y));
        return $"pointer moved {Distance(Pointer(), from):0} px";
    }

    static string Reply(Session session) => session.Reply?.Text ?? session.Status;

    [Check(Order = 1)]
    static async Task KeyboardRequestsRunHoweverThePointerMovedAfterAScrollOrAClick()
    {
        using var stage = new FocusChecks.Stage();
        Process? edge = null;
        string profile = Path.Combine(Path.GetTempPath(), "airglide-pointer-" + Guid.NewGuid().ToString("N"));
        var began = DateTime.Now.AddSeconds(-1);
        try
        {
            if (await stage.Open() is { } missing)
            {
                Checks.Skip(missing);
                return;
            }
            var session = stage.Bar.Session;
            nint notepad = stage.Notepad;
            string edgePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe");
            nint window = 0;
            if (!File.Exists(edgePath)) stage.Lines.Add("SKIP Microsoft Edge is not installed here");
            else
            {
                // A long page that says in its title how far it was scrolled.
                Directory.CreateDirectory(profile);
                string page = Path.Combine(profile, "long.html");
                File.WriteAllText(page, "<title>Long page</title><script>onscroll=()=>document.title='scrolled '+Math.round(scrollY)</script>" +
                    string.Concat(Enumerable.Range(1, 300).Select(line => $"<p>Line {line} of a long page.</p>")));
                var info = new ProcessStartInfo(edgePath) { UseShellExecute = false };
                foreach (var part in new[] { "--user-data-dir=" + Path.Combine(profile, "data"), "--no-first-run", "--no-default-browser-check",
                             "--disable-features=msEdgeWelcomePage", "--new-window", "--start-maximized", new Uri(page).AbsoluteUri })
                    info.ArgumentList.Add(part);
                edge = Process.Start(info);
                if (edge == null || !await Checks.Until(() =>
                    {
                        edge.Refresh();
                        window = edge.HasExited ? 0 : edge.MainWindowHandle;
                        return window != 0 && FocusChecks.Title(window).StartsWith("Long page");
                    }, 20000)) stage.Lines.Add("SKIP No Microsoft Edge window opened here with the long page");
            }
            if (window != 0)
            {
                await Task.Delay(1500);
                string Shown() => FocusChecks.Title(window);
                stage.Add(await FocusChecks.Request(stage, FocusChecks.Ask.Spoken, "Scroll down.", FocusChecks.Allow.None,
                    () => Shown().StartsWith("scrolled"), Shown, window));
                stage.Lines.Add("   " + Away());
                await Task.Delay(300);
                foreach (var (words, done) in new[] { ("Refresh the page.", "Pressed F5 in Microsoft Edge"), ("Select all.", "Pressed Ctrl+A in Microsoft Edge"),
                             ("Copy that.", "Pressed Ctrl+C in Microsoft Edge") })
                    stage.Add(await FocusChecks.Request(stage, FocusChecks.Ask.Spoken, words, FocusChecks.Allow.None, () => Reply(session) == done, Shown, window));
                // Moved once more, then left still for two more requests.
                stage.Lines.Add("   " + Away());
                await Task.Delay(1500);
                foreach (var (words, done) in new[] { ("Select all.", "Pressed Ctrl+A in Microsoft Edge"), ("Copy that.", "Pressed Ctrl+C in Microsoft Edge") })
                    stage.Add(await FocusChecks.Request(stage, FocusChecks.Ask.Spoken, words, FocusChecks.Allow.None, () => Reply(session) == done, Shown, window));
            }

            // An edit allowed with a click on Allow once leaves the pointer on the bar; then it moves away.
            FocusChecks.Reset(notepad, "", 0, 0);
            stage.Add(await FocusChecks.Request(stage, FocusChecks.Ask.Spoken, "Type hello world.", FocusChecks.Allow.Click,
                () => FocusChecks.Text(notepad).StartsWith("hello world")));
            stage.Lines.Add("   " + Away());
            await Task.Delay(300);
            foreach (var (words, done) in new[] { ("Select all.", "Pressed Ctrl+A in Notepad"), ("Copy that.", "Pressed Ctrl+C in Notepad") })
                stage.Add(await FocusChecks.Request(stage, FocusChecks.Ask.Spoken, words, FocusChecks.Allow.None, () => Reply(session) == done));
        }
        finally
        {
            FocusChecks.Save("pointer-keyboard.txt", stage.Lines);
            try { if (edge is { HasExited: false }) edge.Kill(true); } catch (InvalidOperationException) { }
            edge?.Dispose();
            foreach (var helper in Process.GetProcessesByName("msedge"))
                try
                {
                    if (helper.StartTime >= began)
                    {
                        helper.Kill();
                        await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
                finally { helper.Dispose(); }
            try { await Task.Delay(500); Directory.Delete(profile, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        Checks.Check(stage.All, "Keyboard requests run however the pointer moved after a scroll or a click:\n  " + string.Join("\n  ", stage.Lines));
    }

    // The windows of Airglide's own that hold a result, newest last.
    static List<Window> Results() => Application.Current.Windows.Cast<Window>().Where(window => Equals(window.Tag, Tools.Content) && window.IsVisible).ToList();

    static nint Handle(Window window) => new System.Windows.Interop.WindowInteropHelper(window).Handle;

    // Where a window stands among the top-level windows, from the top.
    internal static int Place(nint window)
    {
        int index = 0, found = -1;
        EnumWindows((each, _) =>
        {
            if (each == window) { found = index; return false; }
            index++;
            return true;
        }, 0);
        return found;
    }

    // Runs after the other checks of this kind, so the windows it leaves never sit over theirs.
    [Check(Order = 2)]
    static async Task ResultWindowsShowAboveTheAppTheRequestWasMadeIn()
    {
        var started = new List<Process>();
        var lines = new List<string>();
        bool all = true;
        var bar = new Bar(new());
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "airglide-results-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        string? output = Tools.OutputFolder;
        Tools.OutputFolder = folder;
        nint front = GetForegroundWindow();
        try
        {
            if (await ActionExecutionChecks.OpenNotepad(started) is not var (_, notepad))
            {
                Checks.Skip("No classic Notepad opened a window in front");
                return;
            }
            // The app fills the screen, as a person's browser or editor often does.
            ShowWindow(notepad, 3);
            SendMessageW(FocusChecks.Field(notepad), 0x000C, 0, "Status\tCount\r\nLive\t2\r\nFixture\t44\r\nPartial\t20");
            SendMessageW(FocusChecks.Field(notepad), 0x00B1, 0, -1);
            var session = bar.Session;
            bar.Open(expand: false);
            await Checks.Until(() => bar.IsActive);
            bar.Display.Screen = Forms.Screen.PrimaryScreen!.Bounds;
            Desktop.Takeover.ResumeAssistantControl();
            // Each request is spoken with the app in front, covering any result window shown before.
            foreach (var (words, title, keyboard) in new (string, string?, bool)[]
                     {
                         ("Draw a clock.", "Untitled.svg*", true), ("Set the clock to 10:10.", "Untitled.svg*", true),
                         ("Draw what we talk about.", "Live Discussion", true), ("Chart selected table.", null, false),
                         ("Make a bar chart with Live 2, Fixture 44, Partial 20, Reference 3, Blocked 1.", null, false)
                     })
            {
                LiveDesktopDriver.Foreground(notepad);
                await Checks.Until(() => GetForegroundWindow() == notepad);
                await Task.Delay(400);
                session.Submit(words, true);
                await Checks.Until(() => session.Pending != null || session.Running, 3000);
                await Checks.Until(() => session.Pending != null || !session.Running, 15000);
                string asked = session.Pending == null ? "no review" : "asked";
                if (session.Pending != null)
                {
                    session.Approve();
                    await Checks.Until(() => !session.Running, 15000);
                }
                await Task.Delay(600);
                var shown = Results().Where(window => title == null ? window.Content is Image && window.Title != "Live Discussion" && !window.Title.EndsWith(".svg*")
                    : window.Title == title).ToList();
                if (shown.Count != 1)
                {
                    all = false;
                    lines.Add($"BAD “{words}” · {Reply(session)} · {shown.Count} result windows titled {title ?? "as a chart"}");
                    continue;
                }
                nint view = Handle(shown[0]);
                GetWindowRect(view, out var edges);
                var centre = new System.Drawing.Point((edges.L + edges.R) / 2, (edges.T + edges.B) / 2);
                nint hit = GetAncestor(WindowFromPoint(centre), 2);
                GetWindowThreadProcessId(hit, out int owner);
                bool above = Place(view) >= 0 && Place(view) < Place(notepad);
                bool seen = hit == view || owner == Environment.ProcessId && hit != 0;
                bool kept = GetForegroundWindow() == notepad;
                bool topmost = (GetWindowLongW(view, -20) & 0x8) != 0;
                bool ok = above && seen && (!keyboard || kept) && !topmost;
                all &= ok;
                lines.Add($"{(ok ? "OK " : "BAD")} “{words}” · {asked} · {Reply(session)} · {shown[0].Title} is {(above ? "above" : "BELOW")} the app, " +
                    $"at its centre {FocusChecks.Describe(hit)} · in front {FocusChecks.Describe(GetForegroundWindow())}{(topmost ? " · stays topmost" : "")}");
            }
        }
        finally
        {
            FocusChecks.Save("result-windows.txt", lines);
            foreach (var window in Results()) window.Close();
            bar.Dispose();
            bar.Hide();
            ActionExecutionChecks.CloseNotepads(started);
            Tools.OutputFolder = output;
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (front != 0) SetForegroundWindow(front);
        }
        Checks.Check(all, "Result windows show above the app the request was made in:\n  " + string.Join("\n  ", lines));
    }

    [DllImport("user32")] static extern uint SendInput(uint count, Key[] inputs, int size);
    [StructLayout(LayoutKind.Explicit, Size = 40)] struct Key { [FieldOffset(0)] public int Type; [FieldOffset(8)] public ushort Code; [FieldOffset(12)] public uint Flags; }

    // A key no app uses, pressed and let go as by a hand on the keyboard.
    static void Unassigned() => SendInput(2, new[] { new Key { Type = 1, Code = 0xE8 }, new Key { Type = 1, Code = 0xE8, Flags = 2 } }, Marshal.SizeOf<Key>());

    // A click or a wheel scroll at a point in Notepad, watched for three seconds for what it did, as Airglide watches its
    // input; or a drag across the text a step every 100 ms. While it runs, the person moves the real pointer, presses a
    // key or brings another app to the front: each pauses the work, as it always has. A pause there ends with the request.
    [Check(Order = 1)]
    static async Task ThePointerMovedAKeyPressedOrTheAppSwitchedWhileAClickScrollOrDragRunsStillPauses()
    {
        var started = new List<Process>();
        var lines = new List<string>();
        bool all = true;
        nint front = GetForegroundWindow();
        var monitor = Desktop.Takeover;
        IDisposable? watch = null;
        try
        {
            if (await ActionExecutionChecks.OpenNotepad(started) is not var (_, behind))
            {
                Checks.Skip("No classic Notepad opened a window in front");
                return;
            }
            if (await ActionExecutionChecks.OpenNotepad(started) is not var (app, notepad))
            {
                Checks.Skip("Notepad did not open a second window in front");
                return;
            }
            SendMessageW(FocusChecks.Field(notepad), 0x000C, 0, "a few words");
            SendMessageW(FocusChecks.Field(notepad), 0x00B1, 11, 11);
            var desktop = new Desktop { Screen = Forms.Screen.FromHandle(notepad).Bounds };
            var bounds = desktop.Bounds;
            GetWindowRect(FocusChecks.Field(notepad), out var field);
            // Blank space in the text area, well below the one line of text, where a click changes nothing to see.
            var point = new CGPoint(((field.L + field.R) / 2.0 - bounds.MinX) / bounds.Width, (field.T + (field.B - field.T) * 0.7 - bounds.MinY) / bounds.Height);
            var target = desktop.GlobalPoint(point);
            bool There() => Distance(Pointer(), new((int)Math.Floor(target.X), (int)Math.Floor(target.Y))) <= 2;
            watch = HumanInput.Attach(monitor, _ => { });
            var watched = ObservationPolicy.Default with { Timeout = TimeSpan.FromSeconds(3) };
            foreach (var (what, hand) in new (string, Action)[]
                     {
                         ("the pointer moved during a click", () => Away()), ("a key pressed during a click", Unassigned),
                         ("another app brought to the front during a click", () => LiveDesktopDriver.Foreground(behind)),
                         ("the pointer moved during a wheel scroll", () => Away())
                     })
            {
                LiveDesktopDriver.Foreground(notepad);
                await Checks.Until(() => GetForegroundWindow() == notepad);
                await Task.Delay(400);
                Away();
                await Task.Delay(300);
                monitor.BeginRequest();
                monitor.ResumeAssistantControl();
                var baseline = (await desktop.Screenshot()).Pixels;
                DesktopInput input = what.Contains("scroll") ? new DesktopInput.Scroll(point, -360) : new DesktopInput.Click(point);
                var running = desktop.ExecuteAndObserve(input, app.Id, baseline, watched, takeover: monitor);
                bool reached = await Checks.Until(There, 2000);
                hand();
                var result = await running;
                bool ok = reached && result.Observation.Outcome == ObservationOutcome.HumanTakeover;
                all &= ok;
                lines.Add($"{(ok ? "OK " : "BAD")} {what} · {result.Observation.Outcome} · {result.Observation.Takeover?.Detail ?? "no takeover"} · " +
                    $"{result.Observation.Elapsed.TotalMilliseconds:0} ms watched");
            }

            // A drag across the text, a step every 100 ms, with the pointer taken by hand after the second step.
            LiveDesktopDriver.Foreground(notepad);
            await Checks.Until(() => GetForegroundWindow() == notepad);
            await Task.Delay(400);
            monitor.BeginRequest();
            monitor.ResumeAssistantControl();
            var path = Enumerable.Range(0, 10).Select(step => new CGPoint(point.X - 0.1 + step * 0.02, point.Y)).ToList();
            var second = desktop.GlobalPoint(path[1]);
            var dragging = desktop.Perform(new DesktopInput.Drag(path, stepInterval: TimeSpan.FromMilliseconds(100)), app.Id, monitor);
            bool moved = await Checks.Until(() => Distance(Pointer(), new((int)Math.Floor(second.X), (int)Math.Floor(second.Y))) <= 2, 3000);
            Away();
            string paused = "";
            try { await dragging; }
            catch (UserIssue issue) { paused = issue.Message; }
            bool released = (GetAsyncKeyState(0x01) & 0x8000) == 0;
            bool dragOk = moved && paused.StartsWith("Paused because you took control (Pointer moved") && released;
            all &= dragOk;
            lines.Add($"{(dragOk ? "OK " : "BAD")} the pointer moved during a drag · {(paused.Length > 0 ? paused : "not paused")} · " +
                $"{(released ? "button let go" : "BUTTON STILL DOWN")}");

            // A pause there does not carry into the next request: a key then runs.
            monitor.BeginRequest();
            LiveDesktopDriver.Foreground(notepad);
            await Checks.Until(() => GetForegroundWindow() == notepad);
            string next = "";
            try { await desktop.Perform(new DesktopInput.Key("end"), app.Id, monitor); }
            catch (UserIssue issue) { next = issue.Message; }
            all &= next.Length == 0;
            lines.Add($"{(next.Length == 0 ? "OK " : "BAD")} a key in the next request · {(next.Length == 0 ? "sent" : next)}");
        }
        finally
        {
            watch?.Dispose();
            monitor.ResumeAssistantControl();
            FocusChecks.Save("pointer-during-input.txt", lines);
            ActionExecutionChecks.CloseNotepads(started);
            if (front != 0) SetForegroundWindow(front);
        }
        Checks.Check(all, "Moving the pointer, pressing a key or switching apps while a click, scroll or drag runs still pauses:\n  " +
            string.Join("\n  ", lines));
    }

    [DllImport("user32")] static extern short GetAsyncKeyState(int key);
}

#endif
