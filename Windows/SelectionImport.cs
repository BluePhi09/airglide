using System.Runtime.InteropServices;
using System.Windows.Automation;
using Element = System.Windows.Automation.AutomationElement;
using UICondition = System.Windows.Automation.Condition;
using IUIAutomation = Airglide.NativeAutomation.IUIAutomation;
using IUIAutomationElement = Airglide.NativeAutomation.IUIAutomationElement;
using IUIAutomationElementArray = Airglide.NativeAutomation.IUIAutomationElementArray;
using IUIAutomationTextPattern = Airglide.NativeAutomation.IUIAutomationTextPattern;
using IUIAutomationSelectionPattern = Airglide.NativeAutomation.IUIAutomationSelectionPattern;
using IUIAutomationGridItemPattern = Airglide.NativeAutomation.IUIAutomationGridItemPattern;
using IUIAutomationValuePattern = Airglide.NativeAutomation.IUIAutomationValuePattern;

namespace Airglide;

sealed partial class SelectionImport
{
    /// Loads a selection for one conversation. A selected table is drawn by that conversation's chart tool.
    public Task<string> Load(string text, ProductivityTools productivity, Tools tools, Desktop display, CancellationToken token) =>
        Load(text, productivity, async step => (await tools.Perform(step, display, token)).Message);
}

/// Reads the selected text or table of a window through UI Automation. It works while
/// Airglide has the keyboard, because the app keeps its selection when it loses focus.
sealed class FocusedSelection : SelectionSource
{
    readonly nint window;
    readonly bool ownWindows;

    /// Reads from the given window, or from the foreground window when none is given.
    public FocusedSelection(nint window = 0) => this.window = window != 0 ? window : GetForegroundWindow();

    // Airglide's own windows are never a source for the person's selection. The checks read
    // their fixture windows this way to prove the table and password paths.
    internal FocusedSelection(nint window, bool ownWindows) : this(window) => this.ownWindows = ownWindows;

    /// How long a read may take before the person is asked to try again.
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    public async Task<string> SelectedText(CancellationToken token)
    {
        GetWindowThreadProcessId(window, out int owner);
        if (owner == Environment.ProcessId && !ownWindows) return SelectionImport.Verify("");
        // The reads run on the one UI Automation thread, so the interface thread never waits on another app.
        string text;
        try { text = await NativeAutomation.Run(Read, Limit, token); }
        catch (Exception e) when (e is COMException or InvalidCastException or ArgumentException) { text = ""; }
        return SelectionImport.Verify(text);
    }

    string Read(IUIAutomation ui, CancellationToken stop)
    {
        if (window == 0 || !IsWindow(window)) return "";
        // An app whose windows do not answer would only make each call wait for its timeout.
        if (SendMessageTimeout(window, 0, 0, 0, SMTO_ABORTIFHUNG, NativeAutomation.ConnectionMilliseconds, out _) == 0)
            throw NativeAutomation.Late;
        uint thread = GetWindowThreadProcessId(window, out int process);
        if (Try(() => ui.ElementFromHandle(window), null) is not { } root) return "";

        // The control with the keyboard, or the one that had it before Airglide took over.
        var held = new List<IUIAutomationElement>();
        if (Try(ui.GetFocusedElement, null) is { } focused && Try(focused.GetCurrentProcessId, 0) == process) held.Add(focused);
        var gui = new GuiThread { Size = Marshal.SizeOf<GuiThread>() };
        if (thread != 0 && GetGUIThreadInfo(thread, ref gui) && gui.Focus != window && IsChild(window, gui.Focus) &&
            Try(() => ui.ElementFromHandle(gui.Focus), null) is { } control) held.Add(control);
        var walker = ui.GetControlViewWalker();
        foreach (var start in held)
        {
            // Only a control inside this window counts, however the app nests it.
            var chain = new List<IUIAutomationElement>();
            bool inside = false;
            for (var element = start; element != null && chain.Count < 64; element = Try(() => walker.GetParentElement(element), null))
            {
                stop.ThrowIfCancellationRequested();
                if (inside = Try(() => ui.CompareElements(element, root), 0) != 0) break;
                chain.Add(element);
            }
            if (!inside) continue;
            foreach (var candidate in chain)
                if (Try(() => Selected(ui, candidate, stop), "") is { Length: > 0 } text) return text;
        }

        // Otherwise the first text or table in the window that reports a selection.
        var selectable = ui.CreateOrCondition(ui.CreatePropertyCondition(NativeAutomation.IsTextPatternAvailable, true),
            ui.CreatePropertyCondition(NativeAutomation.IsSelectionPatternAvailable, true));
        if (Try(() => root.FindAll(NativeAutomation.Subtree, selectable), null) is not { } found) return "";
        for (int i = 0, count = found.GetLength(); i < count; i++)
            if (Try(() => Selected(ui, found.GetElement(i), stop), "") is { Length: > 0 } text) return text;
        return "";
    }

    // A control that goes away or refuses a call is skipped. A call the app does not answer in time ends the read.
    static T Try<T>(Func<T> read, T otherwise)
    {
        try { return read(); }
        catch (COMException e) when (e.HResult != NativeAutomation.TimedOut) { return otherwise; }
        catch (Exception e) when (e is InvalidCastException or ArgumentException) { return otherwise; }
    }

    static string Selected(IUIAutomation ui, IUIAutomationElement? element, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        // What is typed into a password field is never read.
        if (element == null || element.GetCurrentIsPassword() != 0) return "";
        if (element.GetCurrentPattern(NativeAutomation.TextPattern) is IUIAutomationTextPattern text && text.GetSelection() is { } ranges)
        {
            var parts = new List<string>();
            for (int i = 0, count = ranges.GetLength(); i < count; i++)
                if (ranges.GetElement(i)?.GetText(200_001) is { Length: > 0 } part) parts.Add(part);
            if (parts.Count > 0) return string.Join("\n", parts);
        }
        return element.GetCurrentPattern(NativeAutomation.SelectionPattern) is IUIAutomationSelectionPattern selection &&
            selection.GetCurrentSelection() is { } items ? Table(ui, items, stop) : "";
    }

    /// Selected cells or rows as lines of tab-separated values, in reading order.
    static string Table(IUIAutomation ui, IUIAutomationElementArray items, CancellationToken stop)
    {
        var cells = new List<(int Row, int Column, string Text)>();
        var lines = new List<string>();
        var all = ui.CreateTrueCondition();
        for (int i = 0, count = items.GetLength(); i < count; i++)
        {
            stop.ThrowIfCancellationRequested();
            if (items.GetElement(i) is not { } item) continue;
            if (item.GetCurrentPattern(NativeAutomation.GridItemPattern) is IUIAutomationGridItemPattern grid)
            {
                cells.Add((grid.GetCurrentRow(), grid.GetCurrentColumn(), Value(item)));
                continue;
            }
            var parts = new List<string>();
            if (item.FindAll(NativeAutomation.Children, all) is { } children)
                for (int j = 0, length = children.GetLength(); j < length; j++)
                    if (children.GetElement(j) is { } part &&
                        part.GetCurrentControlType() is not (NativeAutomation.HeaderItemControl or NativeAutomation.HeaderControl))
                        parts.Add(Value(part));
            lines.Add(parts.Count > 0 ? string.Join("\t", parts) : Value(item));
        }
        lines.AddRange(cells.GroupBy(cell => cell.Row).OrderBy(row => row.Key)
            .Select(row => string.Join("\t", row.OrderBy(cell => cell.Column).Select(cell => cell.Text))));
        return string.Join("\n", lines);
    }

    static string Value(IUIAutomationElement element) =>
        element.GetCurrentIsPassword() != 0 ? ""
            : element.GetCurrentPattern(NativeAutomation.ValuePattern) is IUIAutomationValuePattern value ? value.GetCurrentValue() ?? ""
            : element.GetCurrentName() ?? "";

    const int SMTO_ABORTIFHUNG = 0x0002;
    [StructLayout(LayoutKind.Sequential)]
    struct GuiThread { public int Size, Flags; public nint Active, Focus, Capture, Menu, Move, Caret; public int L, T, R, B; }
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32")] static extern bool GetGUIThreadInfo(uint thread, ref GuiThread info);
    [DllImport("user32")] static extern bool IsChild(nint parent, nint window);
    [DllImport("user32")] static extern bool IsWindow(nint window);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW")]
    static extern nint SendMessageTimeout(nint window, int message, nint w, nint l, int flags, int milliseconds, out nint result);
}

#if DEBUG
static class SelectionImportChecks
{
    const string Rows = "Andrew Chen\tandrew.chen@example.test\nLeah Brooks\tleah.brooks@example.test";

    static async Task<string> Read(Window window)
    {
        window.Show();
        await Task.Delay(400);
        return await new FocusedSelection(new System.Windows.Interop.WindowInteropHelper(window).Handle, true).SelectedText(default);
    }

    [Check]
    static async Task SelectedTextIsReadFromAnotherApp()
    {
        string folder = Path.Combine(Path.GetTempPath(), "airglide-selection-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "contacts.txt");
        File.WriteAllText(file, Rows.Replace("\n", "\r\n"));
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe"));
        start.ArgumentList.Add(file);
        using var notepad = Process.Start(start)!;
        try
        {
            for (int i = 0; i < 50 && !notepad.HasExited && notepad.MainWindowHandle == 0; i++)
            {
                await Task.Delay(100);
                notepad.Refresh();
            }
            if (notepad.HasExited || notepad.MainWindowHandle == 0)
            {
                Checks.Skip("Notepad did not stay open as its own process on this system");
                return;
            }
            nint window = notepad.MainWindowHandle;
            // Select everything the way a person would, without sending any input.
            bool selected = await Task.Run(() =>
            {
                var editor = Element.FromHandle(window).FindFirst(TreeScope.Subtree,
                    new PropertyCondition(Element.IsTextPatternAvailableProperty, true));
                if (editor == null || !editor.TryGetCurrentPattern(TextPattern.Pattern, out object text)) return false;
                ((TextPattern)text).DocumentRange.Select();
                return true;
            }).WaitAsync(TimeSpan.FromSeconds(5));
            if (!selected)
            {
                Checks.Skip("Notepad does not expose its text on this system");
                return;
            }
            string selection = (await new FocusedSelection(window).SelectedText(default)).ReplaceLineEndings("\n");
            Checks.Check(selection == Rows, "Selected text is read from another app" + (selection == Rows ? "" : ": " + selection));
            var tools = new ProductivityTools(folder);
            string reply = await SelectionImport.From("use selected contacts")!.Load(selection, tools, _ => Task.FromResult(""));
            Checks.Check(reply == "Loaded 2 local rows for this task." && tools.Contacts[1].Email == "leah.brooks@example.test",
                "Contacts selected in another app become local contacts");

            await Task.Run(() =>
            {
                var editor = Element.FromHandle(window).FindFirst(TreeScope.Subtree,
                    new PropertyCondition(Element.IsTextPatternAvailableProperty, true));
                var caret = ((TextPattern)editor.GetCurrentPattern(TextPattern.Pattern)).DocumentRange;
                caret.MoveEndpointByRange(System.Windows.Automation.Text.TextPatternRangeEndpoint.End, caret,
                    System.Windows.Automation.Text.TextPatternRangeEndpoint.Start);
                caret.Select();
            }).WaitAsync(TimeSpan.FromSeconds(5));
            string empty = "";
            try { await new FocusedSelection(window).SelectedText(default); }
            catch (UserIssue issue) { empty = issue.Message; }
            Checks.Check(empty == "Select between 1 and 200,000 characters in an editable document.", "An empty selection is refused");
        }
        finally
        {
            try { if (!notepad.HasExited) { notepad.Kill(); await notepad.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    [Check]
    static async Task AirglideWindowsAreNotASelectionSource()
    {
        var box = new TextBox { Text = Rows, AcceptsReturn = true, AcceptsTab = true };
        var window = new Window { Content = box, Width = 420, Height = 200, Topmost = true, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen };
        try
        {
            box.SelectAll();
            window.Show();
            await Task.Delay(200);
            string refused = "";
            try { await new FocusedSelection(new System.Windows.Interop.WindowInteropHelper(window).Handle).SelectedText(default); }
            catch (UserIssue issue) { refused = issue.Message; }
            Checks.Check(refused == "Select between 1 and 200,000 characters in an editable document.",
                "Text selected in Airglide itself is not taken as the selection");
        }
        finally { window.Close(); }
    }

    [Check]
    static async Task SelectedTableRowsAreReadAsTabSeparatedText()
    {
        var grid = new DataGrid { AutoGenerateColumns = true, IsReadOnly = true, CanUserAddRows = false,
            ItemsSource = new[] { new { Name = "Andrew Chen", Email = "andrew.chen@example.test" },
                new { Name = "Leah Brooks", Email = "leah.brooks@example.test" } } };
        var window = new Window { Content = grid, Width = 460, Height = 220, Topmost = true, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen };
        try
        {
            window.Show();
            await Task.Delay(300);
            grid.SelectAll();
            string selection = await Read(window);
            Checks.Check(selection == Rows, "Selected table rows are read as tab-separated text" + (selection == Rows ? "" : ": " + selection));
        }
        finally { window.Close(); }
    }

    // Selects all the text of a window's first text control, as a person would, without sending input.
    static bool SelectAll(nint window)
    {
        var editor = Element.FromHandle(window).FindFirst(TreeScope.Subtree,
            new PropertyCondition(Element.IsTextPatternAvailableProperty, true));
        if (editor == null || !editor.TryGetCurrentPattern(TextPattern.Pattern, out object text)) return false;
        ((TextPattern)text).DocumentRange.Select();
        return true;
    }

    /// Reads the trees of some windows the way a screen reader does, through the native client with
    /// event handlers of its own, from three threads until it is told to stop. Gives the number of reads,
    /// of polls of one window and of calls the apps refused, and the events heard. Each step on the way is
    /// reported as it is reached: "connected", "listening", and "polled" with the polls so far once every
    /// window has been read through once.
    internal static string Poll(nint[] windows, Func<bool> running, Action<string>? reached = null)
    {
        int calls = 0, rounds = 0, refused = 0, heard = 0, unread = windows.Length;
        var read = new int[windows.Length];
        string listening = "";
        var host = new Thread(() =>
        {
            var ui = (NativeAutomation.IUIAutomation)new NativeAutomation.CUIAutomation();
            reached?.Invoke("connected");
            var listener = new Listener();
            try
            {
                ui.AddFocusChangedEventHandler(0, listener);
                foreach (nint window in windows)
                    if (ui.ElementFromHandle(window) is { } root)
                        ui.AddAutomationEventHandler(NativeAutomation.TextSelectionChangedEvent, root, NativeAutomation.Subtree, 0, listener);
                listening = "listening";
            }
            catch (Exception e) when (e is COMException or InvalidCastException or ArgumentException) { listening = "not listening: " + e.Message; }
            reached?.Invoke("listening");
            var pollers = Enumerable.Range(0, 3).Select(_ => new Thread(() =>
            {
                var all = ui.CreateTrueCondition();
                while (running())
                    for (int i = 0; i < windows.Length; i++)
                    {
                        Interlocked.Add(ref calls, PollOnce(ui, all, windows[i], ref refused));
                        int polls = Interlocked.Increment(ref rounds);
                        if (Interlocked.Exchange(ref read[i], 1) == 0 && Interlocked.Decrement(ref unread) == 0) reached?.Invoke("polled " + polls);
                    }
            }) { IsBackground = true }).ToList();
            foreach (var poller in pollers) { poller.SetApartmentState(ApartmentState.MTA); poller.Start(); }
            foreach (var poller in pollers) poller.Join();
            try { ui.RemoveAllEventHandlers(); } catch (COMException) { }
            heard = listener.Events;
        }) { IsBackground = true };
        host.SetApartmentState(ApartmentState.MTA);
        host.Start();
        host.Join();
        return $"{calls} reads in {rounds} polls, {refused} refused, {heard} events, {listening}";
    }

    internal static int PollOnce(NativeAutomation.IUIAutomation ui, NativeAutomation.IUIAutomationCondition all, nint window, ref int refused)
    {
        int calls = 0;
        NativeAutomation.IUIAutomationElementArray? found;
        try
        {
            _ = ui.GetFocusedElement()?.GetCurrentName();
            calls++;
            if ((found = ui.ElementFromHandle(window)?.FindAll(NativeAutomation.Subtree, all)) == null) return calls;
        }
        catch (Exception e) when (e is COMException or InvalidCastException or ArgumentException)
        {
            Interlocked.Increment(ref refused);
            return calls;
        }
        // An element that went away on the way is skipped, as a screen reader skips it.
        for (int i = 0, count = found.GetLength(); i < count; i++)
            try
            {
                if (found.GetElement(i) is not { } element) continue;
                _ = element.GetCurrentName();
                _ = element.GetCurrentControlType();
                _ = element.GetCurrentBoundingRectangle();
                calls += 3;
                if (element.GetCurrentPattern(NativeAutomation.TextPattern) is NativeAutomation.IUIAutomationTextPattern text &&
                    text.GetSelection() is { } ranges)
                    for (int j = 0, length = ranges.GetLength(); j < length; j++, calls++) _ = ranges.GetElement(j)?.GetText(-1);
                if (element.GetCurrentPattern(NativeAutomation.SelectionPattern) is NativeAutomation.IUIAutomationSelectionPattern selection &&
                    selection.GetCurrentSelection() is { } items)
                    for (int j = 0, length = items.GetLength(); j < length; j++, calls++) _ = items.GetElement(j)?.GetCurrentName();
                if (element.GetCurrentIsPassword() == 0 &&
                    element.GetCurrentPattern(NativeAutomation.ValuePattern) is NativeAutomation.IUIAutomationValuePattern value)
                {
                    _ = value.GetCurrentValue();
                    calls++;
                }
            }
            catch (Exception e) when (e is COMException or InvalidCastException or ArgumentException) { Interlocked.Increment(ref refused); }
        return calls;
    }

    // The same reads through the managed client, as Airglide's own control discovery makes them.
    static int PollManaged(nint[] windows, Func<bool> running, Action polled)
    {
        int calls = 0;
        for (; running(); polled())
            foreach (nint window in windows)
                try
                {
                    foreach (Element element in Element.FromHandle(window).FindAll(TreeScope.Subtree, UICondition.TrueCondition))
                    {
                        _ = element.Current.Name;
                        calls++;
                        if (element.TryGetCurrentPattern(TextPattern.Pattern, out object text))
                            calls += ((TextPattern)text).GetSelection().Select(range => range.GetText(-1)).Count();
                        if (element.TryGetCurrentPattern(SelectionPattern.Pattern, out object selection))
                            calls += ((SelectionPattern)selection).Current.GetSelection().Select(item => item.Current.Name).Count();
                    }
                }
                catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or COMException or ArgumentException) { }
        return calls;
    }

    [ComVisible(true)]
    public sealed class Listener : NativeAutomation.IUIAutomationEventHandler, NativeAutomation.IUIAutomationFocusChangedEventHandler
    {
        int events;
        public int Events => events;
        public void HandleAutomationEvent(NativeAutomation.IUIAutomationElement sender, int eventId) => Touch(sender);
        public void HandleFocusChangedEvent(NativeAutomation.IUIAutomationElement sender) => Touch(sender);
        void Touch(NativeAutomation.IUIAutomationElement sender)
        {
            Interlocked.Increment(ref events);
            try { _ = sender.GetCurrentName(); } catch (COMException) { }
        }
    }

    /// The second process of the stress check, started with --uia-poller: polls the windows given after
    /// the flag until a stop file appears, then writes how many reads and events it had. Each step it reaches
    /// leaves a file of its own beside the result, holding the milliseconds since the process started.
    internal static int Poller(string result)
    {
        var args = Environment.GetCommandLineArgs();
        int at = Array.IndexOf(args, "--uia-poller");
        string stop = args[at + 2];
        nint[] windows = args.Skip(at + 3).Select(item => (nint)long.Parse(item, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var began = Process.GetCurrentProcess().StartTime;
        void Reached(string step)
        {
            try
            {
                File.WriteAllText(result + "." + step.Split(' ')[0],
                    $"{(long)(DateTime.Now - began).TotalMilliseconds} {(step.Contains(' ') ? step[(step.IndexOf(' ') + 1)..] : "")}".Trim());
            }
            catch (IOException) { }
        }
        Reached("running");
        var clock = Stopwatch.StartNew();
        File.WriteAllText(result, Poll(windows, () => !File.Exists(stop) && clock.Elapsed < TimeSpan.FromSeconds(150), Reached));
        return 0;
    }

    static readonly string[] steps = { "running", "connected", "listening", "polled" };

    // How far one poller process has come, from the files it leaves: "polled after 2140 ms", or "listening
    // after 900 ms, then nothing" when it stopped on the way, and how it ended if it has.
    static string Progress(Process process, string result)
    {
        string? last = null, at = "";
        foreach (string step in steps)
            if (File.Exists(result + "." + step))
            {
                last = step;
                try { at = File.ReadAllText(result + "." + step).Split(' ')[0]; } catch (IOException) { }
            }
        string reached = last == null ? "no step reported" : $"{last} after {at} ms" + (last == "polled" ? "" : ", then nothing");
        return process.HasExited ? $"{reached}, exited with {process.ExitCode}" : reached;
    }

    static int PolledAt(string result)
    {
        try { return int.Parse(File.ReadAllText(result + ".polled").Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture); }
        catch (Exception e) when (e is IOException or FormatException or IndexOutOfRangeException) { return int.MaxValue; }
    }

    /// Reads selections from a table in Airglide and from Notepad hundreds of times while another
    /// UI Automation client polls the same windows from threads here and from two other processes.
    /// A list above the table changes all the time, so elements come and go under every reader.
    /// The reads start once every other client has read each window through once, however long the
    /// other processes take to start on a busy machine.
    [Check]
    static async Task SelectionReadsHoldUpWhileAnotherClientPolls()
    {
        var grid = new DataGrid { AutoGenerateColumns = true, IsReadOnly = true, CanUserAddRows = false,
            ItemsSource = new[] { new { Name = "Andrew Chen", Email = "andrew.chen@example.test" },
                new { Name = "Leah Brooks", Email = "leah.brooks@example.test" } } };
        var items = new System.Collections.ObjectModel.ObservableCollection<string>(Enumerable.Range(0, 8).Select(i => "Item " + i));
        var list = new ListBox { ItemsSource = items, Height = 90 };
        var window = new Window { Content = new StackPanel { Children = { list, grid } }, Width = 460, Height = 320, Topmost = true,
            ShowActivated = false, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        int changes = 0;
        var churn = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        churn.Tick += (_, _) =>
        {
            items.RemoveAt(0);
            items.Add("Item " + (8 + ++changes));
        };
        string folder = Path.Combine(Path.GetTempPath(), "airglide-polled-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "contacts.txt"), stop = Path.Combine(folder, "stop");
        File.WriteAllText(file, Rows.Replace("\n", "\r\n"));
        Process? notepad = null;
        var pollers = new List<(Process Process, string Result)>();
        bool running = true;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        try
        {
            window.Show();
            await Task.Delay(300);
            grid.SelectAll();
            var targets = new List<nint> { new System.Windows.Interop.WindowInteropHelper(window).Handle };
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe"));
            start.ArgumentList.Add(file);
            notepad = Process.Start(start)!;
            for (int i = 0; i < 50 && !notepad.HasExited && notepad.MainWindowHandle == 0; i++)
            {
                await Task.Delay(100);
                notepad.Refresh();
            }
            nint pad = notepad.HasExited ? 0 : notepad.MainWindowHandle;
            if (pad != 0 && await Task.Run(() => SelectAll(pad)).WaitAsync(TimeSpan.FromSeconds(5))) targets.Add(pad);
            else Checks.Skip("Notepad did not open with its text exposed here, so only Airglide's table is read under load");
            nint[] windows = targets.ToArray();

            // The other processes start first, so nothing else loads the windows while they start, connect
            // and read each window once. Each reports every step, so a poller that stops on the way is named.
            for (int i = 0; i < 2; i++)
            {
                var poll = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                string result = Path.Combine(folder, $"poller-{i + 1}.txt");
                foreach (string argument in new[] { "--uia-poller", result, stop }.Concat(windows.Select(item => ((long)item).ToString())))
                    poll.ArgumentList.Add(argument);
                pollers.Add((Process.Start(poll)!, result));
            }
            bool Polling((Process Process, string Result) item) => File.Exists(item.Result + ".polled");
            await Checks.Until(() => pollers.All(Polling) || pollers.Any(item => item.Process.HasExited && !Polling(item)), 60_000);
            string started = string.Join("; ", pollers.Select((item, i) => $"poller {i + 1}: {Progress(item.Process, item.Result)}"));
            Checks.Check(pollers.All(Polling), $"Two other processes read every window once before the reads start ({started})");

            churn.Start();
            string insideStep = "no step reported", insidePolledAt = "";
            var managedPolled = new TaskCompletionSource();
            var inside = Task.Run(() => Poll(windows, () => Volatile.Read(ref running), step =>
            {
                insideStep = step;
                if (step.StartsWith("polled ")) insidePolledAt = step[7..];
            }));
            var managed = Task.Run(() => PollManaged(windows, () => Volatile.Read(ref running), () => managedPolled.TrySetResult()));
            await Checks.Until(() => insidePolledAt.Length > 0 && managedPolled.Task.IsCompleted, 30_000);
            Checks.Check(insidePolledAt.Length > 0 && managedPolled.Task.IsCompleted, "Two threads here read every window once before the reads start " +
                $"(native: {insideStep}, managed: {(managedPolled.Task.IsCompleted ? "polled" : "no pass finished")})");

            // The interface thread keeps its timer ticking while the reads wait.
            var ticks = Stopwatch.StartNew();
            long gap = 0;
            timer.Tick += (_, _) => { gap = Math.Max(gap, ticks.ElapsedMilliseconds); ticks.Restart(); };
            timer.Start();
            int reads = 0, wrong = 0;
            long slowest = 0;
            string? first = null;
            var clock = Stopwatch.StartNew();
            while ((reads < 200 || clock.ElapsedMilliseconds < 6000) && clock.ElapsedMilliseconds < 90_000)
            {
                nint target = windows[reads % windows.Length];
                var one = Stopwatch.StartNew();
                string text;
                try { text = (await new FocusedSelection(target, true).SelectedText(default)).ReplaceLineEndings("\n"); }
                catch (UserIssue issue) { text = issue.Message; }
                slowest = Math.Max(slowest, one.ElapsedMilliseconds);
                reads++;
                if (text != Rows) { wrong++; first ??= text; }
                // Selecting again raises selection events for the other clients.
                if (windows.Length > 1 && reads % 50 == 0) await Task.Run(() => SelectAll(windows[1])).WaitAsync(TimeSpan.FromSeconds(5));
            }
            double seconds = clock.Elapsed.TotalSeconds;
            timer.Stop();
            Volatile.Write(ref running, false);
            File.WriteAllText(stop, "");
            string insidePolls = await inside.WaitAsync(TimeSpan.FromSeconds(30));
            int managedCalls = await managed.WaitAsync(TimeSpan.FromSeconds(30));
            churn.Stop();
            var outside = new List<string>();
            foreach (var (process, result) in pollers)
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                outside.Add(process.ExitCode == 0 && File.Exists(result) ? File.ReadAllText(result) : "exit " + process.ExitCode);
            }
            string summary = $"{reads} reads of {windows.Length} windows in {seconds:0.0} s, slowest {slowest} ms, " +
                $"longest pause of the interface thread {gap} ms, {changes} changes to the list; polls here: native {insidePolls}, " +
                $"managed {managedCalls} reads; other processes: {string.Join("; ", outside)}; before the reads: {started}";
            string artifacts = Path.Combine(Environment.CurrentDirectory, "artifacts");
            Directory.CreateDirectory(artifacts);
            File.AppendAllText(Path.Combine(artifacts, "selection-under-load.txt"), summary + "\n");
            Checks.Check(wrong == 0 && reads >= 200, "Every selection read is right while other clients poll the same windows: " + summary +
                (wrong == 0 ? "" : $"; {wrong} wrong, first: {first}"));
            Checks.Check(slowest < 3000, $"No selection read waits for the time limit while other clients poll ({slowest} ms)");
            // Each poller runs until the stop file once the reads end, and has more polls then than when it first reported.
            static int Polls(string polls) => polls.Split(' ') is [_, _, _, var count, ..] && int.TryParse(count, out int n) ? n : 0;
            Checks.Check(Polls(insidePolls) > int.Parse(insidePolledAt, System.Globalization.CultureInfo.InvariantCulture) && managedCalls > 0 &&
                outside.Select((polls, i) => Polls(polls) > PolledAt(pollers[i].Result)).All(more => more),
                "Two other processes and four threads here kept polling the same windows until the reads ended and exited cleanly");
        }
        finally
        {
            timer.Stop();
            churn.Stop();
            Volatile.Write(ref running, false);
            try { File.WriteAllText(stop, ""); } catch (IOException) { }
            foreach (var (process, _) in pollers)
                try { if (!process.WaitForExit(5000)) process.Kill(); process.Dispose(); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            try { if (notepad is { HasExited: false }) { notepad.Kill(); await notepad.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
            notepad?.Dispose();
            window.Close();
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Check]
    static async Task SelectionReadsAreBoundedByTheClientTimeouts()
    {
        var limits = await NativeAutomation.Limits();
        Checks.Check(limits == (NativeAutomation.ConnectionMilliseconds, NativeAutomation.TransactionMilliseconds),
            $"The UI Automation client waits at most {limits.Connection} ms for an app to connect and {limits.Transaction} ms for a call");
    }

    /// A table on a thread of its own stops answering while its selection is read: the read ends with a
    /// plain message in time, the interface keeps running, and the next read works once the table answers again.
    [Check]
    static async Task ASelectionThatIsNotSharedInTimeEndsWithAPlainMessage()
    {
        var shown = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var grid = new DataGrid { AutoGenerateColumns = true, IsReadOnly = true, CanUserAddRows = false,
                ItemsSource = new[] { new { Name = "Andrew Chen", Email = "andrew.chen@example.test" },
                    new { Name = "Leah Brooks", Email = "leah.brooks@example.test" } } };
            var window = new Window { Content = grid, Width = 460, Height = 220, Topmost = true, ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.CenterScreen };
            window.Show();
            window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () =>
            {
                grid.SelectAll();
                shown.SetResult(window);
            });
            System.Windows.Threading.Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var view = await shown.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var dispatcher = view.Dispatcher;
        nint handle = await dispatcher.InvokeAsync(() => new System.Windows.Interop.WindowInteropHelper(view).Handle);
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        try
        {
            await Task.Delay(300);
            string before = await new FocusedSelection(handle, true).SelectedText(default);
            Checks.Check(before == Rows, "A table on another thread shares its selection while it answers");

            var asleep = dispatcher.InvokeAsync(() => Thread.Sleep(6000));
            await Task.Delay(300);
            var ticks = Stopwatch.StartNew();
            long gap = 0;
            timer.Tick += (_, _) => { gap = Math.Max(gap, ticks.ElapsedMilliseconds); ticks.Restart(); };
            timer.Start();
            var clock = Stopwatch.StartNew();
            string message = "";
            try { message = "read: " + await new FocusedSelection(handle, true).SelectedText(default); }
            catch (UserIssue issue) { message = issue.Message; }
            long waited = clock.ElapsedMilliseconds;
            await Task.Delay(200);
            timer.Stop();
            Checks.Check(message == "Couldn’t read the selection in time. Try again." && waited <= FocusedSelection.Limit.TotalMilliseconds + 500,
                $"A window that stops answering gives “{message}” after {waited} ms");
            Checks.Check(gap < 500, $"The interface keeps running while it waits for that window (longest pause {gap} ms)");

            await asleep.Task.WaitAsync(TimeSpan.FromSeconds(15));
            string after = await new FocusedSelection(handle, true).SelectedText(default);
            Checks.Check(after == Rows, "The selection is read again once the window answers");
        }
        finally
        {
            timer.Stop();
            await dispatcher.InvokeAsync(() => { view.Close(); dispatcher.InvokeShutdown(); }).Task.WaitAsync(TimeSpan.FromSeconds(10));
            thread.Join(5000);
        }
    }

    [Check]
    static async Task PasswordsAreNeverReadAsASelection()
    {
        var secret = new PasswordBox { Password = "fixture-secret" };
        var window = new Window { Content = secret, Width = 320, Height = 120, Topmost = true, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen };
        try
        {
            secret.SelectAll();
            string refused = "";
            try { await Read(window); }
            catch (UserIssue issue) { refused = issue.Message; }
            Checks.Check(refused.StartsWith("Select between 1 and 200,000"), "A password field never yields a selection");
        }
        finally { window.Close(); }
    }
}
#endif
