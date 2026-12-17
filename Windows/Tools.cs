global using System.Globalization;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Airglide;

/// The Windows half of the local tools: it opens the chart window, Notepad, File Explorer
/// and Calculator. The grammar, the chart data and the saved files live in Core/Tools.cs.
partial class Tools
{
    BitmapSource? lastImage;
    Window? chartView;
    Dictionary<LiveDrawingKind, Window> drawingViews = new();

    partial void Forked(Tools copy)
    {
        copy.chartView = null;
        copy.drawingViews = new();
    }

    /// Opens the last reply, document, chart, diagram or clock on the other display.
    public string ShowLast(SideDesk side, string? fallback)
    {
        if (LastDrawing is { } drawing) side.Show(new("drawing", Title: drawing.Title), Picture(drawing));
        else if (LastOutput != null) side.Show(LastOutput);
        else if (!string.IsNullOrEmpty(fallback)) side.Show(new("answer", Text: fallback));
        else throw new UserIssue("Select a reply, document or chart to open on the other screen.");
        return "Opened on the other screen";
    }

    public async Task<Result> OnSide(string prompt, string lastReply, Profile? profile, SideDesk side, Desktop desktop, CancellationToken token)
    {
        if (DisplayRequest.IsTransferCommand(prompt.ToLowerInvariant().Trim('.', '!', '?', ' ')))
            return new(ShowLast(side, lastReply));
        var step = DisplayRequest.Note(prompt, LastOutput) ?? Direct(prompt);
        if (step == null && profile?.Kind == Profile.Tools)
            step = await (await Provider.Load(profile, token)).Plan(prompt, Context, token);
        token.ThrowIfCancellationRequested();
        if (step == null) throw new UserIssue("Try “write a note saying Hello on the other screen” or select Windows tools.");
        return await Perform(step, desktop, token, side);
    }

    public async Task<Result> Perform(Step step, Desktop desktop, CancellationToken token, SideDesk? side = null)
    {
        if (step.Action == "answer")
        {
            string reply = KeepAnswer(step);
            lastImage = null;
            side?.Show(step);
            return new(reply);
        }
        if (step.Action == "summary") step = Summary();
        if (step.Action == "reveal" && side != null) throw new UserIssue("File Explorer requires foreground mode.");
        string message = "";
        async Task Produce()
        {
            switch (step.Action)
            {
                case "bar": case "pie": case "donut":
                    var chart = Chart(step);
                    string said = Shown(chart);
                    var rendered = ChartArtRenderer.RenderPNG(new ChartArt(chart));
                    KeepChart(step, chart, rendered.Data);
                    lastImage = Render(LastOutput!);
                    if (side != null) { side.Show(LastOutput!); break; }
                    ShowChart(chart.Title, lastImage, desktop);
                    message = said;
                    break;
                case "document":
                    var (title, file) = KeepDocument(step);
                    lastImage = null;
                    if (side != null) { side.Show(LastOutput!); break; }
                    await Launch("notepad.exe", file, desktop, token);
                    message = $"Opened {title} in Notepad";
                    break;
                case "reveal":
                    // The newest file of the kind asked for, selected in File Explorer.
                    var (newest, reply) = Reveal(step);
                    FileReveal.Select(newest ?? throw new UserIssue(reply));
                    if (await FileReveal.Shown(token) is var explorer and not 0) desktop.MarkWindow(explorer);
                    message = reply;
                    break;
                case "calculate":
                    var (expression, result) = KeepCalculation(step);
                    lastImage = null;
                    if (side != null)
                    {
                        // The other display shows the answer in Airglide's own panel.
                        var shown = new Step("answer", Text: result, Title: "Calculator");
                        KeepAnswer(shown);
                        side.Show(shown);
                        break;
                    }
                    if (await Calculator.Enter(expression, desktop, token)) { message = $"Calculated {expression}"; break; }
                    string value = result[(result.IndexOf('=') + 2)..];
                    OpenView("Airglide Calculator", new StackPanel { Margin = new(28), Children = {
                        new TextBlock { Text = expression, Foreground = Ink("#566678"), FontSize = 20 },
                        new TextBlock { Text = value, FontWeight = FontWeights.SemiBold, FontSize = 43, TextWrapping = TextWrapping.Wrap }
                    } }, 490, 220, desktop);
                    message = result;
                    break;
                default: throw new UserIssue("Unknown tool.");
            }
        }
        if (side == null) await desktop.Exclusive(Produce, token);
        else { await Produce(); message = "Opened on the other screen"; }
        return new(message);
    }

    /// Shows a chart in its window. A revision replaces the picture in the window that is already open.
    void ShowChart(string title, BitmapSource image, Desktop desktop)
    {
        if (chartView is { IsLoaded: true } open)
        {
            open.Title = title;
            open.Content = new Image { Source = image };
            desktop.MarkWindow(new WindowInteropHelper(open).Handle);
            Raise(open);
            return;
        }
        var view = chartView = OpenView(title, new Image { Source = image }, 790, 510, desktop);
        view.Closed += (_, _) => { if (chartView == view) chartView = null; };
    }

    /// Shows a diagram or a clock in its own window, the way a chart is shown, without taking the keyboard
    /// from the app in front. A change replaces the picture in the window that is already open.
    partial void Present(LiveDrawing drawing, Desktop display)
    {
        var picture = new Image { Source = Picture(drawing) };
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
        if (drawingViews.GetValueOrDefault(drawing.Kind) is { IsLoaded: true } open)
        {
            open.Title = drawing.Title;
            open.Content = picture;
            display.MarkWindow(new WindowInteropHelper(open).Handle);
            Raise(open);
            return;
        }
        var (width, height) = drawing.Kind == LiveDrawingKind.Clock ? (540, 580) : (790, 510);
        var view = drawingViews[drawing.Kind] = OpenView(drawing.Title, picture, width, height, display, activate: false);
        view.Closed += (_, _) => { if (drawingViews.GetValueOrDefault(drawing.Kind) == view) drawingViews.Remove(drawing.Kind); };
    }

    /// A drawing painted as its saved picture is: the same scene at the same scale.
    static BitmapSource Picture(LiveDrawing drawing) => VisualRendering.Render(drawing.Scene, 1.5);

    /// Windows that hold results stay visible to captures, unlike the bar and its overlays.
    internal const string Content = "Airglide content";

    static Window OpenView(string title, UIElement view, int width, int height, Desktop desktop, bool activate = true)
    {
        var window = new Window { Title = title, Content = view, Tag = Content, ShowActivated = activate, Width = Math.Min(width, SystemParameters.WorkArea.Width),
            Height = Math.Min(height, SystemParameters.WorkArea.Height - 120), WindowStartupLocation = WindowStartupLocation.CenterScreen };
        window.Show();
        desktop.MarkWindow(new WindowInteropHelper(window).Handle);
        Raise(window);
        return window;
    }

    // Windows puts a window that an app in the background shows behind the window in front, so a result would open, or
    // be redrawn, unseen behind the app the request was made in. It is lifted above that app without taking the
    // keyboard: made topmost and at once not topmost, which leaves it on top of the ordinary windows. Lifted again a
    // moment later, in case that app was still coming to the front after a review, unless another window came there since.
    static void Raise(Window window)
    {
        nint handle = new WindowInteropHelper(window).Handle;
        nint front = GetForegroundWindow();
        void Lift()
        {
            if (handle == 0 || !window.IsVisible) return;
            const uint keep = 0x0001 | 0x0002 | 0x0010; // SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
            SetWindowPos(handle, -1, 0, 0, 0, 0, keep);
            SetWindowPos(handle, -2, 0, 0, 0, 0, keep);
        }
        Lift();
        foreach (int wait in new[] { 150, 500 })
        {
            var later = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(wait) };
            later.Tick += (_, _) =>
            {
                later.Stop();
                if (GetForegroundWindow() == front) Lift();
            };
            later.Start();
        }
    }

    [System.Runtime.InteropServices.DllImport("user32")] static extern nint GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32")]
    static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    static async Task Launch(string app, string path, Desktop desktop, CancellationToken token)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), app));
        info.ArgumentList.Add(path);
        using var process = Process.Start(info) ?? throw new UserIssue($"Missing {app}.");
        for (int i = 0; i < 30 && !process.HasExited; i++)
        {
            process.Refresh();
            if (process.MainWindowHandle != 0) { desktop.MarkWindow(process.MainWindowHandle); break; }
            await Task.Delay(30, token);
        }
    }

    /// Opens File Explorer with one file selected, for drafts and exports.
    public static void RevealFile(string path)
    {
        if (!File.Exists(path)) throw new UserIssue("Create a chart or document first.");
        FileReveal.Select(path);
    }

    /// The chart as shown in Airglide's windows: the saved picture's layout on a 1200 by 700 canvas.
    public static BitmapSource Render(Step data)
    {
        var chart = data.Labels != null && data.Values != null ? new ChartData(data, null) : throw new UserIssue("Provide two to eight labeled, nonnegative values.");
        return VisualRendering.Fitted(new ChartArt(chart).Scene(), 1200, 700);
    }

    /// The last chart exactly as it was saved, at 1560 by 930.
    public BitmapSource? LastImage => lastImage;
}
