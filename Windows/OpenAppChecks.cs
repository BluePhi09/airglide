#if DEBUG
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Airglide;

static class OpenAppChecks
{
    static readonly string[] calculators = { "win32calc", "CalculatorApp", "Calculator", "calc" };

    /// The first app opened while the app index is read again, as at the start of a session: the request
    /// answers within its limit, and the interface thread keeps running the whole time.
    [Check]
    static async Task OpeningAnAppNeverHoldsTheInterface()
    {
        if (calculators.Any(name => Process.GetProcessesByName(name).Length > 0))
        {
            Checks.Skip("Calculator is already open here, so the first launch is not checked");
            return;
        }
        var began = DateTime.Now.AddSeconds(-1);
        var bar = new Bar(new());
        var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(20) };
        try
        {
            var session = bar.Session;
            bar.Display.Screen = Forms.Screen.PrimaryScreen!.Bounds;
            var ticks = Stopwatch.StartNew();
            long gap = 0;
            timer.Tick += (_, _) => { gap = Math.Max(gap, ticks.ElapsedMilliseconds); ticks.Restart(); };
            timer.Start();
            var clock = Stopwatch.StartNew();
            session.Submit("open Calculator");
            var worker = session.Current;
            // As at the start of a session, the app index is still being read while the app opens.
            await Checks.Until(() => worker.Progress == "Opening Calculator" || !worker.Running, 5000);
            AppCatalog.InvalidateCache();
            await Checks.Until(() => !worker.Running, 60000);
            long replied = clock.ElapsedMilliseconds;
            timer.Stop();
            string reply = worker.Error ?? session.Reply?.Text ?? session.Status;
            if (reply.Contains("isn’t installed"))
            {
                Checks.Skip("Calculator is not installed here: " + reply);
                return;
            }
            Checks.Check(reply is "Opened Calculator" or "Switched to Calculator" or "Started Calculator. It is taking a while to show." &&
                replied < session.OpenLimit.TotalMilliseconds + 1000, $"Opening Calculator answers within its limit ({replied} ms: {reply})");
            Checks.Check(gap < 500, $"The interface keeps running while an app opens (longest pause {gap} ms)");
        }
        finally
        {
            timer.Stop();
            bar.Dispose();
            Calculator.CloseStartedSince(began);
        }
    }
    const int LiveRegionChangedEvent = 20024;
    [DllImport("user32")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] static extern bool LockSetForegroundWindow(uint code);

    /// The other process of the speech loop check, started with --uia-harness: a tool with a window in front that
    /// reads Airglide's bar through UI Automation on its own window thread, as simple tools do, while it listens for
    /// live regions and focus as a screen reader does. It writes how many reads it made and the longest one.
    internal static int Harness(Application app, string result)
    {
        var args = Environment.GetCommandLineArgs();
        int at = Array.IndexOf(args, "--uia-harness");
        string stop = args[at + 2];
        nint target = (nint)long.Parse(args[at + 3], CultureInfo.InvariantCulture);
        var listener = new SelectionImportChecks.Listener();
        var listening = new Thread(() =>
        {
            var events = (NativeAutomation.IUIAutomation)new NativeAutomation.CUIAutomation();
            try
            {
                events.AddFocusChangedEventHandler(0, listener);
                if (events.ElementFromHandle(target) is { } root)
                    events.AddAutomationEventHandler(LiveRegionChangedEvent, root, NativeAutomation.Subtree, 0, listener);
            }
            catch (Exception e) when (e is COMException or InvalidCastException or ArgumentException) { }
            while (!File.Exists(stop)) Thread.Sleep(100);
            try { events.RemoveAllEventHandlers(); } catch (COMException) { }
        }) { IsBackground = true };
        listening.SetApartmentState(ApartmentState.MTA);
        listening.Start();
        var ui = (NativeAutomation.IUIAutomation)new NativeAutomation.CUIAutomation();
        var all = ui.CreateTrueCondition();
        int reads = 0, refused = 0;
        long longest = 0;
        var window = new Window { Title = "Airglide UIA harness", Width = 420, Height = 180, Left = 60, Top = 60,
            WindowStartupLocation = WindowStartupLocation.Manual, Content = new TextBlock { Text = "Reading Airglide's bar", Margin = new(20) } };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        // While the check asks for it, the tool keeps the foreground to itself, as when Windows refuses an app
        // started from the background its place in front.
        string hold = stop + ".hold";
        bool held = false;
        timer.Tick += (_, _) =>
        {
            if (File.Exists(stop))
            {
                timer.Stop();
                if (held) LockSetForegroundWindow(2);
                window.Close();
                app.Shutdown();
                return;
            }
            if (File.Exists(hold) != held)
            {
                held = !held;
                if (held) window.Activate();
                LockSetForegroundWindow(held ? 1u : 2u);
            }
            var clock = Stopwatch.StartNew();
            SelectionImportChecks.PollOnce(ui, all, target, ref refused);
            longest = Math.Max(longest, clock.ElapsedMilliseconds);
            if (++reads == 1) File.WriteAllText(result + ".polled", "");
        };
        window.Loaded += (_, _) => timer.Start();
        window.Show();
        window.Activate();
        app.Run();
        File.WriteAllText(result, $"{reads} reads of the bar, longest {longest} ms, {refused} refused, {listener.Events} events heard");
        return 0;
    }

    /// Calculator by speech, again and again: "Open Calculator." and "Open Calculator and add 2 and 2.", with Calculator
    /// closed and open, while another app has the foreground and reads Airglide's bar through UI Automation on its window
    /// thread and listens for live regions. Every request answers in time and the interface thread never stops.
    [Check]
    static async Task CalculatorRequestsBySpeechNeverHoldTheInterface()
    {
        if (calculators.Any(name => Process.GetProcessesByName(name).Length > 0))
        {
            Checks.Skip("Calculator is already open here, so the speech loop is not checked");
            return;
        }
        var began = DateTime.Now.AddSeconds(-1);
        string folder = Path.Combine(Path.GetTempPath(), "airglide-harness-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string result = Path.Combine(folder, "harness.txt"), stop = Path.Combine(folder, "stop");
        string artifacts = Path.Combine(Environment.CurrentDirectory, "artifacts");
        Directory.CreateDirectory(artifacts);
        string log = Path.Combine(artifacts, "calculator-by-speech.txt");
        var bar = new Bar(new());
        Process? harness = null;
        bool watching = true;
        long worst = 0;
        try
        {
            var session = bar.Session;
            bar.Display.Screen = Forms.Screen.PrimaryScreen!.Bounds;
            bar.Open(expand: false);
            await Checks.Until(() => bar.IsVisible);
            nint barWindow = new System.Windows.Interop.WindowInteropHelper(bar).Handle;
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            foreach (string argument in new[] { "--uia-harness", result, stop, ((long)barWindow).ToString(CultureInfo.InvariantCulture) })
                start.ArgumentList.Add(argument);
            harness = Process.Start(start)!;
            nint harnessWindow = 0;
            await Checks.Until(() =>
            {
                harness.Refresh();
                harnessWindow = harness.HasExited ? 0 : harness.MainWindowHandle;
                return harnessWindow != 0 && File.Exists(result + ".polled") || harness.HasExited;
            }, 60000);
            Checks.Check(harnessWindow != 0 && File.Exists(result + ".polled"), "A tool in front reads Airglide's bar through UI Automation");

            // A thread of its own measures how long the interface thread takes to run a posted step, and writes a
            // stall to the log as it happens, so a hang shows even if this check never comes back.
            var dispatcher = Dispatcher.CurrentDispatcher;
            var dog = new Thread(() =>
            {
                while (Volatile.Read(ref watching))
                {
                    var clock = Stopwatch.StartNew();
                    var step = dispatcher.InvokeAsync(() => { }, DispatcherPriority.Send);
                    bool told = false;
                    while (step.Status != DispatcherOperationStatus.Completed && Volatile.Read(ref watching))
                    {
                        Thread.Sleep(10);
                        if (!told && clock.ElapsedMilliseconds > 2000)
                        {
                            told = true;
                            File.AppendAllText(log, $"STALL the interface thread has not run a posted step for 2 s ({DateTime.UtcNow:HH:mm:ss.fff})\n");
                        }
                    }
                    long waited = clock.ElapsedMilliseconds;
                    if (waited > Interlocked.Read(ref worst)) Interlocked.Exchange(ref worst, waited);
                    if (told) File.AppendAllText(log, $"STALL ended after {waited} ms\n");
                    Thread.Sleep(50);
                }
            }) { IsBackground = true };
            dog.Start();

            long slowest = 0, slowestAllowed = long.MaxValue / 2;
            string slowestLine = "";
            var lines = new List<string>();
            for (int round = 0; round < 6; round++)
            {
                if (round % 2 == 0)
                {
                    Calculator.CloseStartedSince(began);
                    await Checks.Until(() => !calculators.Any(name => Process.GetProcessesByName(name).Length > 0), 5000);
                }
                // The last rounds keep the tool in front while Calculator starts behind it.
                if (round == 4) File.WriteAllText(stop + ".hold", "");
                foreach (string words in new[] { "Open Calculator.", "Open Calculator and add 2 and 2." })
                {
                    // Another app is in front when a person speaks. It is asked without joining its input,
                    // which would wait on that app's thread.
                    SetForegroundWindow(harnessWindow);
                    await Task.Delay(200);
                    bool behind = AppWindows.Foreground == harnessWindow;
                    var clock = Stopwatch.StartNew();
                    bar.Submit(words, true);
                    await Checks.Until(() => !session.Running || session.Pending != null, 60000);
                    long ms = clock.ElapsedMilliseconds;
                    // Each request answers within its own limit, with a little room for the bar.
                    long allowed = (long)(words.Contains("add") ? session.CalculateLimit : session.OpenLimit).TotalMilliseconds + 2000;
                    string reply = session.Pending?.Message ?? session.Current.Error ?? session.Reply?.Text ?? session.Status;
                    if (session.Pending != null) session.DenyReview();
                    string line = $"round {round + 1}{(round >= 4 ? " (tool holds the foreground)" : "")} · {words} · {ms} ms · {reply}" +
                        (behind ? "" : " (the tool was not in front)");
                    lines.Add(line);
                    File.AppendAllText(log, line + "\n");
                    if (ms - allowed > slowest - slowestAllowed) (slowest, slowestAllowed, slowestLine) = (ms, allowed, line);
                    await Checks.Until(() => !session.Running, 10000);
                }
            }
            Volatile.Write(ref watching, false);
            File.WriteAllText(stop, "");
            await harness.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            string read = File.Exists(result) ? File.ReadAllText(result) : "exit " + harness.ExitCode;
            File.AppendAllText(log, $"longest wait of the interface thread {Interlocked.Read(ref worst)} ms; harness: {read}\n");
            Checks.Check(slowest <= slowestAllowed, $"Every Calculator request by speech answers within its limit while a tool in front reads the bar " +
                $"(nearest its limit: {slowestLine}; harness: {read})");
            Checks.Check(Interlocked.Read(ref worst) < 1000,
                $"The interface thread keeps running through the Calculator requests (longest wait {Interlocked.Read(ref worst)} ms)");
        }
        finally
        {
            Volatile.Write(ref watching, false);
            try { File.WriteAllText(stop, ""); } catch (IOException) { }
            try { if (harness is { HasExited: false } && !harness.WaitForExit(5000)) harness.Kill(); harness?.Dispose(); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            bar.Dispose();
            Calculator.CloseStartedSince(began);
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
#endif
