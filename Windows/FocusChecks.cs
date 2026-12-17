#if DEBUG
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Input;

namespace Airglide;

/// Requests spoken, heard from a recording or typed into the bar, then allowed with a real click on the review or from
/// the keyboard alone, reach the window that was in front when they were made and no other. Declining from the keyboard
/// sends nothing, and the keyboard goes back to that window either way.
static class FocusChecks
{
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint FindWindowExW(nint parent, nint after, string cls, string? title);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint SendMessageW(nint window, int message, nint wide, string text);
    [DllImport("user32")] static extern nint SendMessageW(nint window, int message, nint wide, nint low);
    [DllImport("user32")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(nint window, StringBuilder text, int count);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint window, StringBuilder text, int count);
    [DllImport("user32")] static extern int GetSystemMetrics(int index);
    [DllImport("user32")] static extern uint SendInput(uint count, Injection[] inputs, int size);
    const int WM_SETTEXT = 0x000C, EM_GETSEL = 0x00B0, EM_SETSEL = 0x00B1;

    // One INPUT for SendInput, 40 bytes on 64-bit Windows. Nothing marks it as Airglide's own, as for the person's hands.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct Injection
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(8)] public int Dx;
        [FieldOffset(12)] public int Dy;
        [FieldOffset(20)] public uint MouseFlags;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint KeyFlags;
    }

    static void Send(params Injection[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Injection>());

    // A click of the left button at a point on the screen, as from a mouse.
    static void Click(Point at)
    {
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77), width = GetSystemMetrics(78), height = GetSystemMetrics(79);
        Send(new Injection { Type = 0, Dx = (int)Math.Ceiling((at.X - left) * 65536.0 / width), Dy = (int)Math.Ceiling((at.Y - top) * 65536.0 / height),
            MouseFlags = 0x0001 | 0x4000 | 0x8000 });
        Send(new Injection { Type = 0, MouseFlags = 0x0002 }, new Injection { Type = 0, MouseFlags = 0x0004 });
    }

    // A key or a chord such as Alt+A, as from a keyboard.
    static void Chord(params ushort[] keys) =>
        Send(keys.Select(key => new Injection { Type = 1, Key = key }).Concat(keys.Reverse().Select(key => new Injection { Type = 1, Key = key, KeyFlags = 2 })).ToArray());

    const ushort Alt = 0x12, Enter = 0x0D, Tab = 0x09, Escape = 0x1B;

    // Text typed character by character, then Enter, as from a keyboard.
    static void Type(string text)
    {
        foreach (char unit in text)
            Send(new Injection { Type = 1, Scan = unit, KeyFlags = 4 }, new Injection { Type = 1, Scan = unit, KeyFlags = 4 | 2 });
        Chord(Enter);
    }

    static string Describe(nint window)
    {
        if (window == 0) return "none";
        GetWindowThreadProcessId(window, out int pid);
        var kind = new StringBuilder(64);
        GetClassNameW(window, kind, kind.Capacity);
        var title = new StringBuilder(64);
        GetWindowTextW(window, title, title.Capacity);
        string name = title.Length > 20 ? title.ToString()[..20] : title.ToString();
        return pid == Environment.ProcessId ? "Airglide “" + name + "”" : "pid " + pid + " " + kind + " “" + name + "”";
    }

    // Every change of the window in front while a request runs, in milliseconds from its start.
    sealed class Timeline : IDisposable
    {
        readonly List<string> seen = new();
        readonly Thread thread;
        volatile bool done;
        public Timeline()
        {
            var clock = Stopwatch.StartNew();
            thread = new Thread(() =>
            {
                nint last = -1;
                while (!done)
                {
                    nint now = GetForegroundWindow();
                    if (now != last)
                    {
                        lock (seen) seen.Add(clock.ElapsedMilliseconds + "ms " + Describe(now));
                        last = now;
                    }
                    Thread.Sleep(1);
                }
            }) { IsBackground = true, Name = "Foreground timeline" };
            thread.Start();
        }
        public override string ToString() { lock (seen) return string.Join(" > ", seen); }
        public void Dispose() { done = true; thread.Join(500); }
    }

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

    internal enum Ask { Spoken, Typed, Heard }
    // How the person answers the review. The last five decline it or must not answer it.
    internal enum Allow { Click, ClickForApp, AltA, AltU, TabEnter, None, AltD, Escape, StrayEnter, BareA }

    static bool Declines(Allow allow) => allow >= Allow.AltD;

    internal static nint Field(nint window) => FindWindowExW(window, 0, "Edit", null);

    internal static (int Start, int End) Selection(nint window)
    {
        long packed = SendMessageW(Field(window), EM_GETSEL, 0, 0);
        return ((int)(packed & 0xFFFF), (int)((packed >> 16) & 0xFFFF));
    }

    internal static void Reset(nint window, string text, int start, int end)
    {
        SendMessageW(Field(window), WM_SETTEXT, 0, text);
        SendMessageW(Field(window), EM_SETSEL, start, end);
    }

    internal static string Text(nint window) => ActionExecutionChecks.NotepadText(window).Replace("\r\n", "⏎");

    static string Title(nint window)
    {
        var text = new StringBuilder(256);
        GetWindowTextW(window, text, text.Capacity);
        return text.ToString();
    }

    internal static async Task Front(nint window)
    {
        SetForegroundWindow(window);
        await Checks.Until(() => GetForegroundWindow() == window);
        await Task.Delay(300);
    }

    // The bar, a second Notepad right behind the one requests are for, and the person's mouse and keyboard watched as
    // in the running app, so input that lands in the wrong window shows and desktop work yields to the person.
    internal sealed class Stage : IDisposable
    {
        public readonly List<Process> Started = new();
        public readonly List<string> Lines = new();
        public bool All = true;
        public Bar Bar = null!;
        public nint Notepad, Behind;
        public int NotepadPid;
        IDisposable? watch;
        readonly nint front = GetForegroundWindow();

        public async Task<string?> Open()
        {
            if (await ActionExecutionChecks.OpenNotepad(Started) is not var (_, behind)) return "No classic Notepad opened a window in front";
            Behind = behind;
            SendMessageW(Field(behind), WM_SETTEXT, 0, "behind");
            if (await ActionExecutionChecks.OpenNotepad(Started) is not var (app, notepad)) return "Notepad did not open a second window in front";
            Notepad = notepad;
            NotepadPid = app.Id;
            // A check before may have left the person in control.
            Desktop.Takeover.ResumeAssistantControl();
            await Show(new Bar(new()));
            return null;
        }

        public async Task Show(Bar bar)
        {
            Bar = bar;
            bar.Open(expand: false);
            await Checks.Until(() => bar.IsActive);
            bar.Display.Screen = Forms.Screen.FromHandle(Notepad).Bounds;
            watch?.Dispose();
            watch = HumanInput.Attach(Desktop.Takeover, _ => { });
        }

        public bool Untouched() => ActionExecutionChecks.NotepadText(Behind) == "behind";

        public void Add((bool Ok, string Line) result)
        {
            All &= result.Ok;
            Lines.Add(result.Line);
        }

        public void Close()
        {
            watch?.Dispose();
            watch = null;
            if (Bar != null)
            {
                Bar.Dispose();
                Bar.Hide();
            }
        }

        public void Dispose()
        {
            Close();
            ActionExecutionChecks.CloseNotepads(Started);
            if (front != 0) SetForegroundWindow(front);
        }
    }

    // Makes one request the way a person does, answers the review the way given and says what happened. Ok when the
    // target changed as asked, or stayed as it was after a decline, the window behind did not change, and the target
    // window has the keyboard again.
    internal static async Task<(bool Ok, string Line)> Request(Stage stage, Ask ask, string words, Allow allow, Func<bool> reached,
        Func<string>? seen = null, nint? target = null)
    {
        var bar = stage.Bar;
        var session = bar.Session;
        nint window = target ?? stage.Notepad;
        if (ask != Ask.Typed && window != 0) await Front(window);
        using var timeline = new Timeline();
        var clock = Stopwatch.StartNew();
        if (ask == Ask.Typed)
        {
            // The person clicks the mark, so the bar takes the keyboard, then types the request and presses Enter.
            session.Draft = "";
            bar.Open();
            await Checks.Until(() => bar.IsActive && Keyboard.FocusedElement is TextBox);
            await Task.Delay(200);
            Type(words);
        }
        else if (ask == Ask.Spoken) bar.Submit(words, true);
        else session.ToggleMic();
        await Checks.Until(() => session.Pending != null || session.Running, ask == Ask.Heard ? 30000 : 3000);
        await Checks.Until(() => session.Pending != null || !session.Running, 15000);
        string asked = session.Pending?.Message ?? "no review";
        string answer = "";
        bool keyboard = true;
        if (session.Pending != null)
        {
            await Checks.Until(() => bar.Team.Exists(agent => agent.Asking && Find(agent, "Allow once") != null));
            var asking = bar.Team.Find(agent => agent.Asking);
            // The bar that asks takes the keyboard, with Decline focused, so a screen reader lands on the review.
            nint own = asking == null ? 0 : new System.Windows.Interop.WindowInteropHelper(asking).Handle;
            keyboard = await Checks.Until(() => GetForegroundWindow() == own && Keyboard.FocusedElement is Button focused &&
                AutomationProperties.GetName(focused) == "Decline", 1500);
            string focus = Keyboard.FocusedElement is Button on ? AutomationProperties.GetName(on) : Keyboard.FocusedElement?.GetType().Name ?? "nothing";
            answer = $"bar {bar.Team.IndexOf(asking!)} {(GetForegroundWindow() == own ? "has" : "lacks")} the keyboard on {focus} · ";
            // The review grows out of the bar, and a person reads it first.
            await Task.Delay(700);
            Button? Choice(string name) => asking == null ? null : Find(asking, name);
            void Press(string name)
            {
                if (Choice(name) is not { } button) { answer += "no " + name + " on the bar"; return; }
                var centre = button.PointToScreen(new Point(button.ActualWidth / 2, button.ActualHeight / 2));
                Click(centre);
                answer += $"clicked {name} at {centre.X:0},{centre.Y:0}";
            }
            switch (allow)
            {
                case Allow.Click: Press("Allow once"); break;
                case Allow.ClickForApp: Press("Allow for this app until I quit"); break;
                case Allow.AltA: Chord(Alt, 0x41); answer += "pressed Alt+A"; break;
                case Allow.AltU: Chord(Alt, 0x55); answer += "pressed Alt+U"; break;
                case Allow.AltD: Chord(Alt, 0x44); answer += "pressed Alt+D"; break;
                case Allow.TabEnter: Chord(Tab); await Task.Delay(150); Chord(Enter); answer += "pressed Tab then Enter"; break;
                case Allow.Escape: Chord(Escape); answer += "pressed Esc"; break;
                case Allow.StrayEnter: Chord(Enter); answer += "pressed Enter"; break;
                case Allow.BareA:
                    Chord(0x41);
                    await Task.Delay(600);
                    answer += session.Pending != null ? "pressed A and it still asks, then Esc" : "pressed A and it stopped asking";
                    keyboard &= session.Pending != null;
                    Chord(Escape);
                    break;
                default: answer += "asked though no review was expected"; break;
            }
            await Checks.Until(() => session.Pending == null, 4000);
            if (session.Pending != null)
            {
                answer += ", still asking";
                session.DenyReview();
            }
        }
        else if (allow != Allow.None) answer = "no review to answer";
        await Checks.Until(() => !session.Running, 15000);
        bool done = await Checks.Until(reached, 2000);
        bool back = window == 0 || await Checks.Until(() => GetForegroundWindow() == window, 1500);
        bool ok = done && back && stage.Untouched() && (allow == Allow.None) == (asked == "no review") &&
            (Declines(allow) || session.Current.Error == null) && (allow is Allow.Click or Allow.ClickForApp or Allow.None || keyboard);
        string line = $"{(ok ? "OK " : "BAD")} {ask} “{words}” · {asked} · {answer} · {session.Reply?.Text ?? session.Status} · " +
            $"{(seen ?? (() => Text(stage.Notepad)))()} · behind: {Text(stage.Behind)} · {(back ? "keyboard back" : "keyboard elsewhere")} · " +
            $"{clock.ElapsedMilliseconds} ms · front: {timeline}";
        return (ok, line);
    }

    // The time from Allow once to the first action of each reviewed request, from the timings log.
    internal static List<string> Gaps(string file)
    {
        var marks = File.ReadAllLines(file).Where(line => !line.StartsWith('#'))
            .Select(line => System.Text.RegularExpressions.Regex.Match(line, @" req=(\d+) mark=(\w+) ms_since_\w+=(\d+)"))
            .Where(match => match.Success).Select(match => (Request: match.Groups[1].Value, Mark: match.Groups[2].Value, Ms: long.Parse(match.Groups[3].Value)))
            .ToList();
        var gaps = new List<string>();
        foreach (var request in marks.GroupBy(mark => mark.Request))
        {
            var approved = request.FirstOrDefault(mark => mark.Mark == "approved");
            var plan = request.FirstOrDefault(mark => mark.Mark == "plan");
            var action = request.FirstOrDefault(mark => mark.Mark == "action" && (approved.Mark == null || mark.Ms >= approved.Ms));
            if (action.Mark == null) continue;
            gaps.Add(approved.Mark != null ? $"req {request.Key}: approved→action {action.Ms - approved.Ms} ms"
                : plan.Mark != null ? $"req {request.Key}: plan→action {action.Ms - plan.Ms} ms (no review)" : $"req {request.Key}: action");
        }
        return gaps;
    }

    internal static void Save(string name, IEnumerable<string> lines)
    {
        string folder = Path.Combine(Environment.CurrentDirectory, "artifacts");
        Directory.CreateDirectory(folder);
        File.WriteAllLines(Path.Combine(folder, name), lines);
    }

    // Runs after the checks of order zero, so they never share the desktop with the browser and windows this one starts.
    [Check(Order = 1)]
    static async Task RequestsReachTheWindowThatWasInFrontAfterAllowOnce()
    {
        using var stage = new Stage();
        Process? edge = null;
        string profile = Path.Combine(Path.GetTempPath(), "airglide-focus-" + Guid.NewGuid().ToString("N"));
        string timed = Path.Combine(Path.GetTempPath(), "airglide-focus-timings-" + Guid.NewGuid().ToString("N") + ".txt");
        string? recording = null;
        Timings? timings = null;
        var began = DateTime.Now.AddSeconds(-1);
        try
        {
            if (await stage.Open() is { } missing)
            {
                Checks.Skip(missing);
                return;
            }
            nint notepad = stage.Notepad;
            stage.Bar.Session.Timing = timings = Timings.Open(new[] { "--timings", timed });

            // How long giving the keyboard back takes when the window is already in front, and when the bar has it.
            await Front(notepad);
            var clock = Stopwatch.StartNew();
            bool fast = await stage.Bar.Display.Refocus(notepad, stage.NotepadPid, default);
            double inFront = clock.Elapsed.TotalMilliseconds;
            nint own = new System.Windows.Interop.WindowInteropHelper(stage.Bar).Handle;
            LiveDesktopDriver.Foreground(own);
            await Checks.Until(() => GetForegroundWindow() == own);
            clock.Restart();
            bool slow = await stage.Bar.Display.Refocus(notepad, stage.NotepadPid, default);
            double fromBar = clock.Elapsed.TotalMilliseconds;
            stage.Lines.Add($"{(fast && slow && GetForegroundWindow() == notepad ? "OK " : "BAD")} giving the keyboard back: " +
                $"{inFront:0.0} ms with Notepad already in front, {fromBar:0.0} ms from the bar ({Describe(GetForegroundWindow())} in front)");
            stage.All &= fast && slow && GetForegroundWindow() == notepad;

            stage.Bar.Session.Approvals.Clear();
            Reset(notepad, "", 0, 0);
            stage.Add(await Request(stage, Ask.Spoken, "Type hello world.", Allow.Click, () => Text(notepad).StartsWith("hello world")));
            Reset(notepad, "one", 3, 3);
            stage.Add(await Request(stage, Ask.Spoken, "Press enter.", Allow.Click, () => Text(notepad) == "one⏎"));
            for (int attempt = 0; attempt < 5; attempt++)
                try { Clipboard.SetText("pasted"); break; }
                catch (COMException) { await Task.Delay(100); }
            Reset(notepad, "", 0, 0);
            stage.Add(await Request(stage, Ask.Spoken, "Paste.", Allow.Click, () => Text(notepad) == "pasted"));
            stage.Add(await Request(stage, Ask.Spoken, "Undo.", Allow.Click, () => Text(notepad) == ""));
            Reset(notepad, "all of it", 0, 0);
            stage.Add(await Request(stage, Ask.Spoken, "Select all.", Allow.None, () => Selection(notepad) == (0, 9)));
            Reset(notepad, "two", 3, 3);
            stage.Add(await Request(stage, Ask.Spoken, "Press enter.", Allow.AltA, () => Text(notepad) == "two⏎"));
            Reset(notepad, "tab", 3, 3);
            stage.Add(await Request(stage, Ask.Spoken, "Press enter.", Allow.TabEnter, () => Text(notepad) == "tab⏎"));
            Reset(notepad, "kept", 4, 4);
            stage.Add(await Request(stage, Ask.Spoken, "Press enter.", Allow.AltD, () => Text(notepad) == "kept"));
            stage.Add(await Request(stage, Ask.Spoken, "Press enter.", Allow.Escape, () => Text(notepad) == "kept"));
            stage.Add(await Request(stage, Ask.Spoken, "Press enter.", Allow.StrayEnter, () => Text(notepad) == "kept"));
            stage.Add(await Request(stage, Ask.Spoken, "Type more.", Allow.BareA, () => Text(notepad) == "kept"));
            await Front(notepad);
            Reset(notepad, "", 0, 0);
            stage.Add(await Request(stage, Ask.Typed, "type hello world", Allow.Click, () => Text(notepad) == "hello world"));
            await Front(notepad);
            Reset(notepad, "three", 5, 5);
            stage.Add(await Request(stage, Ask.Typed, "press enter", Allow.AltA, () => Text(notepad) == "three⏎"));
            await Front(notepad);
            Reset(notepad, "typed all", 0, 0);
            stage.Add(await Request(stage, Ask.Typed, "select all", Allow.None, () => Selection(notepad) == (0, 9)));
            Reset(notepad, "second", 6, 6);
            stage.Add(await Request(stage, Ask.Spoken, "Meanwhile, press enter.", Allow.Click, () => Text(notepad) == "second⏎"));


            // Edge with a profile of its own and two tabs.
            string edgePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe");
            if (!File.Exists(edgePath)) stage.Lines.Add("SKIP Microsoft Edge is not installed here");
            else
            {
                Directory.CreateDirectory(profile);
                string first = Path.Combine(profile, "first.html"), second = Path.Combine(profile, "second.html");
                File.WriteAllText(first, "<title>First page</title><p>First page</p>");
                File.WriteAllText(second, "<title>Second page</title><p>Second page</p>");
                var info = new ProcessStartInfo(edgePath) { UseShellExecute = false };
                foreach (var part in new[] { "--user-data-dir=" + Path.Combine(profile, "data"), "--no-first-run", "--no-default-browser-check",
                             "--disable-features=msEdgeWelcomePage", "--new-window", new Uri(first).AbsoluteUri, new Uri(second).AbsoluteUri })
                    info.ArgumentList.Add(part);
                edge = Process.Start(info);
                nint window = 0;
                if (edge == null || !await Checks.Until(() =>
                    {
                        edge.Refresh();
                        window = edge.HasExited ? 0 : edge.MainWindowHandle;
                        return window != 0 && Title(window) is var shown && (shown.StartsWith("First page") || shown.StartsWith("Second page"));
                    }, 20000)) stage.Lines.Add("SKIP No Microsoft Edge window opened here with its two tabs: " + (window == 0 ? "none" : Title(window)));
                else
                {
                    await Task.Delay(1500);
                    string Shown() => Title(window);
                    // Edge's title names the tab in front and how many more are open.
                    int Tabs()
                    {
                        var more = System.Text.RegularExpressions.Regex.Match(Shown(), @" and (\d+) more page");
                        return more.Success ? int.Parse(more.Groups[1].Value) + 1 : 1;
                    }
                    int tabs = Tabs();
                    stage.Add(await Request(stage, Ask.Spoken, "Close this tab.", Allow.Click, () => Tabs() == tabs - 1, Shown, window));
                    tabs = Tabs();
                    stage.Add(await Request(stage, Ask.Spoken, "Open a new tab.", Allow.None, () => Tabs() == tabs + 1, Shown, window));
                    tabs = Tabs();
                    stage.Add(await Request(stage, Ask.Spoken, "Close this tab.", Allow.AltA, () => Tabs() == tabs - 1, Shown, window));
                    tabs = Tabs();
                    stage.Add(await Request(stage, Ask.Typed, "open a new tab", Allow.None, () => Tabs() == tabs + 1, Shown, window));
                    await Front(window);
                    tabs = Tabs();
                    stage.Add(await Request(stage, Ask.Typed, "close this tab", Allow.Click, () => Tabs() == tabs - 1, Shown, window));
                }
            }
            timings?.Dispose();
            timings = null;
            stage.Lines.Add("Allow once to the first action, from the timings log: " + string.Join(", ", Gaps(timed)));

            // Words a recording says, heard by the Windows recognizer in the bar's own session.
            if (!Speech.IsAvailable) stage.Lines.Add("SKIP No Windows speech recognizer is installed here");
            else if ((recording = VoiceChecks.Say("Type hello world.")) == null) stage.Lines.Add("SKIP Windows has no voice to read a recording here");
            else
            {
                stage.Close();
                Bar.Recording = recording;
                try { await stage.Show(new Bar(new())); }
                finally { Bar.Recording = null; }
                var session = stage.Bar.Session;
                Reset(notepad, "", 0, 0);
                var (ok, line) = await Request(stage, Ask.Heard, "Type hello world.", Allow.Click,
                    () => Text(notepad).StartsWith("hello world", StringComparison.OrdinalIgnoreCase));
                if (session.Listening) session.ToggleMic();
                if (!ok && session.Current.Title is { } heard && FocusedEdit.Parse(heard) == null)
                    stage.Lines.Add("SKIP The recognizer heard “" + heard + "”, not a request to type: " + line);
                else stage.Add((ok, line));
            }
        }
        finally
        {
            Save("focus-after-review.txt", stage.Lines);
            timings?.Dispose();
            stage.Close();
            try { if (edge is { HasExited: false }) edge.Kill(true); } catch (InvalidOperationException) { }
            edge?.Dispose();
            // Every browser process the check started goes, including helpers outside the first one's tree.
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
            if (recording != null) File.Delete(recording);
            try { File.Delete(timed); } catch (IOException) { }
        }
        Checks.Check(stage.All, "Requests reach the window that was in front once allowed with a click on the review or from the keyboard:\n  " +
            string.Join("\n  ", stage.Lines));
    }
}

static partial class ProviderChecks
{
    // Steps a model chose, through the vision loop and the steps that need no screenshot, reach the window that was in
    // front after a click on Allow once, and a later request in the same app runs with no review once allowed until quit.
    [Check(Order = 1)]
    static async Task ModelStepsReachTheWindowThatWasInFrontAfterAllowOnce()
    {
        var replies = new Queue<string>();
        string Reply(string action) => "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":" +
            System.Text.Json.JsonSerializer.Serialize(action) + "}}]}";
        using var server = new Loopback((_, _) => (200, Reply(replies.Count > 0 ? replies.Dequeue() : """{"action":"done","message":"Done"}"""), null, 0));
        var vision = new Profile { Kind = Profile.Chat, Endpoint = server.Origin + "/v1/chat/completions", Model = "fixture-vision",
            ScreenContext = true, Control = true, KeyScope = Guid.NewGuid() };
        using var stage = new FocusChecks.Stage();
        var began = DateTime.Now.AddSeconds(-1);
        var notepads = Process.GetProcessesByName("notepad").Select(app => app.Id).ToHashSet();
        try
        {
            Vault.Save(vision.Account, "focus-fixture-key");
            if (await stage.Open() is { } missing)
            {
                Checks.Skip(missing);
                return;
            }
            nint notepad = stage.Notepad;
            var session = stage.Bar.Session;
            if (!session.Desktop.CanCapture)
            {
                Checks.Skip("Screen capture is not available here, so the vision loop did not run");
                return;
            }
            session.LaunchSettings = vision;
            session.Approvals.Clear();
            // Typing by the vision loop, long enough to show on the screen it watches, as an input with no visible
            // effect is reported as attempted once. Allowed once with a click, then for the app until quit from the keyboard,
            // after which a request typed in the bar asks no more.
            string Line(string which) => "Typed by the vision loop after " + which + ", into the window that was in front.";
            async Task Typing(FocusChecks.Ask ask, string words, FocusChecks.Allow allow, string which)
            {
                replies.Clear();
                replies.Enqueue("{\"action\":\"type\",\"text\":\"" + Line(which) + "\"}");
                replies.Enqueue("""{"action":"done","message":"Done"}""");
                FocusChecks.Reset(notepad, "", 0, 0);
                stage.Add(await FocusChecks.Request(stage, ask, words, allow, () => FocusChecks.Text(notepad) == Line(which),
                    () => FocusChecks.Text(notepad) + " · " + server.Hits + " model calls"));
            }
            await Typing(FocusChecks.Ask.Spoken, "In Notepad, write a line from the model.", FocusChecks.Allow.Click, "Allow once");
            await Typing(FocusChecks.Ask.Spoken, "In Notepad, write another line from the model.", FocusChecks.Allow.AltU, "Alt+U");
            await Typing(FocusChecks.Ask.Typed, "In Notepad, write one more line from the model.", FocusChecks.Allow.None, "allowing the app");
            // A model without the screen chooses typing, asked in the bar and allowed with a click.
            session.LaunchSettings = vision with { ScreenContext = false, Model = "fixture-text" };
            replies.Clear();
            FocusChecks.Reset(notepad, "text", 4, 4);
            foreach (var step in new[] { """{"action":"type","text":" model"}""" }) replies.Enqueue(step);
            stage.Add(await FocusChecks.Request(stage, FocusChecks.Ask.Typed, "Add the word model at the caret.", FocusChecks.Allow.Click,
                () => FocusChecks.Text(notepad) == "text model"));
            // Calculator's keys are pressed through UI Automation once its review is allowed with a click.
            replies.Clear();
            replies.Enqueue("""{"action":"calculate","text":"12+30"}""");
            stage.Add(await FocusChecks.Request(stage, FocusChecks.Ask.Spoken, "Work out twelve plus thirty on the calculator.", FocusChecks.Allow.Click,
                () => session.Reply?.Text is { } said && (said.StartsWith("Calculated") || said.Contains("42")),
                () => Calculator.Shown() ?? "no Calculator display", target: 0));
            Calculator.CloseStartedSince(began);
            // The document tool writes its text into a new Notepad.
            replies.Clear();
            replies.Enqueue("""{"action":"document","title":"Focus note","text":"Written for the check."}""");
            stage.Add(await FocusChecks.Request(stage, FocusChecks.Ask.Typed, "Write a short focus note for me.", FocusChecks.Allow.None,
                () => session.Reply?.Text == "Opened Focus note in Notepad" && Process.GetProcessesByName("notepad").Any(app => !notepads.Contains(app.Id) &&
                    !stage.Started.Exists(mine => mine.Id == app.Id) && app.MainWindowHandle != 0),
                () => string.Join(" | ", Process.GetProcessesByName("notepad").Select(app => app.MainWindowTitle)), target: 0));
        }
        finally
        {
            FocusChecks.Save("focus-model-steps.txt", stage.Lines);
            Vault.Save(vision.Account, "");
            Calculator.CloseStartedSince(began);
            foreach (var app in Process.GetProcessesByName("notepad"))
                if (!notepads.Contains(app.Id) && !stage.Started.Exists(mine => mine.Id == app.Id))
                    try { app.Kill(); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        Checks.Check(stage.All, "Steps a model chose reach the window that was in front once allowed:\n  " + string.Join("\n  ", stage.Lines));
    }
}
#endif
