#if DEBUG
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Airglide;

/// Charts made from a table selected in another app or from numbers said aloud, on a real desktop.
static class ChartChecks
{
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint FindWindowExW(nint parent, nint after, string cls, string? title);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint SendMessageW(nint window, int message, nint wide, string text);
    [DllImport("user32")] static extern nint SendMessageW(nint window, int message, nint wide, nint low);
    [DllImport("user32")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] static extern bool IsIconic(nint window);
    const int WM_SETTEXT = 0x000C, EM_SETSEL = 0x00B1;

    static List<Window> Charts() =>
        Application.Current.Windows.Cast<Window>().Where(window => Equals(window.Tag, Tools.Content) && window.Content is Image).ToList();

    // Where the review is aimed now, so a failed check says what moved.
    static string Aim(Bar bar)
    {
        var state = new Workspace(bar.Display);
        return $"{state.FrontName} {state.Front} {state.Windows.FirstOrDefault(window => window.Pid == state.Front)?.Id} " +
            $"in front {GetForegroundWindow()}";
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

    // Clicks Allow once on the bar that shows the open review, the way a person does, and says where.
    // Without a review there is nothing to click.
    static async Task<string> ClickAllowOnce(Session session, Bar bar)
    {
        if (session.Pending == null) return "no review";
        await Checks.Until(() => bar.Team.Exists(agent => agent.Asking && Find(agent, "Allow once") != null));
        // The review grows out of the bar. It is clicked where it rests.
        await Task.Delay(1000);
        var asking = bar.Team.FindIndex(agent => agent.Asking);
        if (asking < 0 || Find(bar.Team[asking], "Allow once") is not { } allow) return "no Allow once on a bar";
        var centre = allow.PointToScreen(new Point(allow.ActualWidth / 2, allow.ActualHeight / 2));
        new LiveDesktopDriver().PostMouseClick(new CGPoint(centre.X, centre.Y), PointerButton.Left, 1, KeyModifiers.None);
        await Checks.Until(() => !session.Running, 15000);
        await Task.Delay(200);
        return $"clicked bar {asking} at {centre.X:0},{centre.Y:0}{(session.Pending != null ? ", still asking" : "")}";
    }

    // The chart in its window has one bar of the palette's colour for each row of the table.
    static bool ShowsBars(Tools tools, int count) => tools.LastChart is { } chart && tools.LastImage is { } image &&
        new ChartArt(chart).Bars() is var bars && bars.Count == count &&
        bars.Select((bar, i) => VisualChecks.Shows(image, new(bar.MidX, bar.MidY), ChartArt.Colors[i])).All(shown => shown);

    [Check]
    static async Task ASelectedTableInNotepadBecomesAChart()
    {
        var started = new List<Process>();
        var bar = new Bar(new());
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "airglide-table-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        string? output = Tools.OutputFolder;
        Tools.OutputFolder = folder;
        try
        {
            if (await ActionExecutionChecks.OpenNotepad(started) is not var (_, window))
            {
                Checks.Skip("No classic Notepad opened a window in front");
                return;
            }
            var session = bar.Session;
            bar.Display.Screen = Forms.Screen.FromHandle(window).Bounds;
            nint field = FindWindowExW(window, 0, "Edit", null);
            SendMessageW(field, WM_SETTEXT, 0, "Status\tCount\r\nLive\t2\r\nFixture\t44\r\nPartial\t20");
            SendMessageW(field, EM_SETSEL, 0, -1);

            // Typed: the person clicks the mark, so the bar has the keyboard, and asks.
            bar.Open();
            await Checks.Until(() => bar.IsActive);
            bar.Submit("Chart selected table");
            await Checks.Until(() => session.Pending != null || !session.Running, 15000);
            string asked = Aim(bar);
            if (session.Pending != null)
            {
                Checks.Check(session.Pending.Message == "Read the selected text and use it locally · Chart selected table",
                    "A review before charting names the selection it reads (" + session.Pending.Message + ")");
                session.Approve();
            }
            await Checks.Until(() => !session.Running, 15000);
            await Task.Delay(200);
            var tools = session.Current.Tools;
            Checks.Check(session.Reply?.Text == "Opened Count in Airglide" && Charts().Count == 1 && Charts()[0].Title == "Count" &&
                tools.LastChart is { Action: "bar" } chart && chart.Labels.SequenceEqual(new[] { "Live", "Fixture", "Partial" }) &&
                chart.Values.SequenceEqual(new[] { 2d, 44, 20 }) && ShowsBars(tools, 3),
                $"A table selected in Notepad becomes a bar chart in its own window once allowed ({session.Reply?.Text ?? session.Status} · asked at {asked} · now {Aim(bar)})");

            // Spoken while Notepad is in front: clicking Allow once gives the bar the keyboard.
            foreach (var view in Charts()) view.Close();
            SendMessageW(field, WM_SETTEXT, 0, "Live, 2\r\nFixture, 44\r\nPartial, 20\r\nReference, 3\r\nBlocked, 1");
            SendMessageW(field, EM_SETSEL, 0, -1);
            SetForegroundWindow(window);
            await Checks.Until(() => GetForegroundWindow() == window);
            await Task.Delay(300);
            bar.Submit("Chart selected table.", true);
            await Checks.Until(() => session.Pending != null || !session.Running, 15000);
            asked = Aim(bar);
            string clicked = await ClickAllowOnce(session, bar);
            Checks.Check(session.Reply?.Text == "Opened Selected table in Airglide" && Charts().Count == 1 && ShowsBars(tools, 5) &&
                tools.LastChart!.Values.SequenceEqual(new[] { 2d, 44, 20, 3, 1 }),
                $"A spoken request is charted, after a click on Allow once when it asks ({session.Reply?.Text ?? session.Status} · asked at {asked} · {clicked} · now {Aim(bar)})");

            // A selection without numbers says so and opens nothing.
            foreach (var view in Charts()) view.Close();
            SendMessageW(field, WM_SETTEXT, 0, "Live\r\nFixture");
            SendMessageW(field, EM_SETSEL, 0, -1);
            SetForegroundWindow(window);
            await Checks.Until(() => GetForegroundWindow() == window);
            bar.Submit("Chart selected table");
            await Checks.Until(() => session.Pending != null || !session.Running, 15000);
            if (session.Pending != null) session.Approve();
            await Checks.Until(() => !session.Running, 15000);
            Checks.Check(session.Status == ChartText.NoNumbers && Charts().Count == 0,
                "A selection without numbers says so and draws nothing (" + session.Status + ")");
        }
        finally
        {
            foreach (var view in Charts()) view.Close();
            bar.Dispose();
            ActionExecutionChecks.CloseNotepads(started);
            Tools.OutputFolder = output;
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }
    [Check]
    static async Task ASecondAssistantChartsATableAfterAllowOnceOnItsOwnBar()
    {
        var started = new List<Process>();
        var bar = new Bar(new());
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "airglide-table-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        string? output = Tools.OutputFolder;
        Tools.OutputFolder = folder;
        try
        {
            // The person last opened the composer while another window was in front.
            if (await ActionExecutionChecks.OpenNotepad(started) is not var (_, other))
            {
                Checks.Skip("No classic Notepad opened a window in front");
                return;
            }
            var session = bar.Session;
            bar.Display.Screen = Forms.Screen.FromHandle(other).Bounds;
            bar.Open();
            await Checks.Until(() => bar.IsActive);
            bar.Submit("Can you hear me?");
            session.Fold();
            // Then selected a table in a second window and asked a second assistant for it.
            if (await ActionExecutionChecks.OpenNotepad(started) is not var (_, window))
            {
                Checks.Skip("Notepad did not open a second window in front");
                return;
            }
            nint field = FindWindowExW(window, 0, "Edit", null);
            SendMessageW(field, WM_SETTEXT, 0, "Live\t2\r\nFixture\t44\r\nPartial\t20");
            SendMessageW(field, EM_SETSEL, 0, -1);
            bar.Submit("Meanwhile, chart selected table.", true);
            await Checks.Until(() => session.Pending != null || !session.Running, 15000);
            string asked = Aim(bar);
            string clicked = await ClickAllowOnce(session, bar);
            Checks.Check(session.Reply?.Text == "Opened Selected table in Airglide" && Charts().Count == 1 &&
                (clicked == "no review" || clicked.StartsWith("clicked bar 1 ")) && session.Current.Tools.LastChart is { } chart &&
                chart.Labels.SequenceEqual(new[] { "Live", "Fixture", "Partial" }),
                $"A second assistant charts the table selected in the window in front, after Allow once on its own bar when it asks " +
                $"({session.Reply?.Text ?? session.Status} · {session.Workers.Count} assistants · asked at {asked} · {clicked} · now {Aim(bar)})");
        }
        finally
        {
            foreach (var view in Charts()) view.Close();
            bar.Dispose();
            ActionExecutionChecks.CloseNotepads(started);
            Tools.OutputFolder = output;
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    [Check]
    static async Task SpokenNumbersMakeAChartWhoseKindChangesInTheSameWindow()
    {
        var bar = new Bar(new());
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "airglide-spoken-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        string? output = Tools.OutputFolder;
        Tools.OutputFolder = folder;
        try
        {
            var session = bar.Session;
            bar.Display.Screen = Forms.Screen.PrimaryScreen!.Bounds;
            async Task Say(string words)
            {
                bar.Submit(words, true);
                await Checks.Until(() => session.Pending != null || !session.Running, 15000);
                await Task.Delay(200);
            }
            await Say("Make a bar chart with Live 2, Fixture 44, Partial 20, Reference 3, Blocked 1.");
            var tools = session.Current.Tools;
            var values = new[] { 2d, 44, 20, 3, 1 };
            Checks.Check(session.Settings == null && session.Pending == null && session.Reply?.Text == "Opened Overview in Airglide" &&
                Charts() is [{ IsVisible: true }] && tools.LastChart is { Action: "bar" } chart && chart.Values.SequenceEqual(values) &&
                chart.Labels.SequenceEqual(new[] { "Live", "Fixture", "Partial", "Reference", "Blocked" }) && ShowsBars(tools, 5),
                "The spoken numbers draw five bars in a chart window with no model and no review (" + (session.Reply?.Text ?? session.Status) + ")");
            if (Charts() is not [var window]) return;
            foreach (var (words, kind) in new[] { ("Make it a pie chart.", "pie"), ("Make it a donut chart.", "donut"), ("Make it a bar chart.", "bar") })
            {
                await Say(words);
                var art = new ChartArt(tools.LastChart!);
                var image = tools.LastImage!;
                // Fixture is the widest wedge. A pie is filled to its centre, a donut is open there.
                bool drawn = kind switch
                {
                    "pie" => !VisualChecks.Shows(image, ChartArt.Centre, "#111B2D", 40) &&
                        VisualChecks.Shows(image, VisualChecks.InSegment(art, 1, 60), ChartArt.Colors[1]) &&
                        VisualChecks.Shows(image, VisualChecks.InSegment(art, 1, 170), ChartArt.Colors[1]),
                    "donut" => VisualChecks.Shows(image, VisualChecks.InSegment(art, 1, 60), "#111B2D", 24) &&
                        VisualChecks.Shows(image, VisualChecks.InSegment(art, 1, 158), ChartArt.Colors[1]),
                    _ => ShowsBars(tools, 5)
                };
                Checks.Check(session.Pending == null && session.Reply?.Text == $"Changed Overview to a {kind} chart" &&
                    Charts() is [var same] && same == window && same.Content is Image { Source: var shown } &&
                    shown == image && tools.LastChart is { } changed && changed.Action == kind && changed.Values.SequenceEqual(values) && drawn,
                    $"“{words}” redraws the same window as a {kind} chart with the same numbers ({session.Reply?.Text ?? session.Status})");
            }
        }
        finally
        {
            foreach (var view in Charts()) view.Close();
            bar.Dispose();
            Tools.OutputFolder = output;
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }
    [Check]
    static async Task ASpokenChartIsSummarizedInNotepadWithoutAModel()
    {
        var before = Process.GetProcessesByName("notepad").Select(app => app.Id).ToHashSet();
        var bar = new Bar(new());
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "airglide-summary-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        string? output = Tools.OutputFolder;
        Tools.OutputFolder = folder;
        List<Process> Opened() => Process.GetProcessesByName("notepad").Where(app => !before.Contains(app.Id)).ToList();
        try
        {
            var session = bar.Session;
            bar.Display.Screen = Forms.Screen.PrimaryScreen!.Bounds;
            async Task Say(string words)
            {
                bar.Submit(words, true);
                await Checks.Until(() => session.Pending != null || !session.Running, 15000);
                await Task.Delay(200);
            }
            await Say("Write a summary in Notepad.");
            Checks.Check(session.Settings == null && session.Status == ChartSummary.NoChart && Opened().Count == 0,
                "Asking for a summary before any chart says to make one first (" + session.Status + ")");
            await Say("Make a bar chart with Live 2, Fixture 44, Partial 20, Reference 3, Blocked 1.");
            await Say("Write a summary in Notepad.");
            nint window = 0;
            string text = "";
            await Checks.Until(() =>
            {
                foreach (var app in Opened())
                {
                    app.Refresh();
                    if (app.MainWindowHandle == 0) continue;
                    window = app.MainWindowHandle;
                    text = ActionExecutionChecks.NotepadText(window);
                }
                return text.Length > 0;
            }, 8000);
            const string summary = "Overview\r\n\r\nFive values add up to 70.\r\nHighest: Fixture, 44 (63%).\r\nLowest: Blocked, 1 (1%).\r\n" +
                "Average: 14.\r\nIn order: Fixture 44, Partial 20, Reference 3, Live 2, Blocked 1.";
            Checks.Check(session.Pending == null && session.Reply?.Text == "Opened Overview in Notepad" && text == summary &&
                window != 0 && IsWindowVisible(window) && !IsIconic(window),
                $"Without a model the chart's summary is written into a Notepad window that shows it ({session.Reply?.Text ?? session.Status}" +
                $" · {(window != 0 && GetForegroundWindow() == window ? "Notepad in front" : "Notepad not in front")} · {text.ReplaceLineEndings(" / ")})");
        }
        finally
        {
            foreach (var view in Charts()) view.Close();
            bar.Dispose();
            foreach (var app in Opened())
                try { app.Kill(); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            Tools.OutputFolder = output;
            try { await Task.Delay(300); Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
#endif
