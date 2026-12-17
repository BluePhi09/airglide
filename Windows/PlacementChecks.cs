#if DEBUG
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Interop;
using Drawing = System.Drawing;

namespace Airglide;

/// Measures what the bar covers at the top of the display, alone and over a maximized Microsoft Edge.
static class PlacementChecks
{
    [DllImport("user32")] static extern nint WindowFromPoint(Drawing.Point point);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32")] static extern bool ShowWindow(nint window, int command);
    [DllImport("user32")] static extern bool SetForegroundWindow(nint window);

    // The part of the top of the display where a click lands on Airglide instead of the window under it.
    static Drawing.Rectangle Catches(Drawing.Rectangle screen, int from = 0, int to = 240)
    {
        int left = int.MaxValue, top = int.MaxValue, right = int.MinValue, bottom = int.MinValue;
        for (int y = screen.Top + from; y < screen.Top + to; y += 2)
            for (int x = screen.Left; x < screen.Right; x += 2)
            {
                GetWindowThreadProcessId(WindowFromPoint(new(x, y)), out int pid);
                if (pid != Environment.ProcessId) continue;
                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x + 2);
                bottom = Math.Max(bottom, y + 2);
            }
        return left == int.MaxValue ? Drawing.Rectangle.Empty : Drawing.Rectangle.FromLTRB(left, top, right, bottom);
    }

    static string Span(Drawing.Rectangle area, Drawing.Rectangle screen) => area.IsEmpty ? "nothing"
        : $"x {area.Left - screen.Left}–{area.Right - screen.Left}, y {area.Top - screen.Top}–{area.Bottom - screen.Top}";

    static string Span(System.Windows.Rect? area, Drawing.Rectangle screen) => area is not { IsEmpty: false } rect ? "not found"
        : Span(Drawing.Rectangle.FromLTRB((int)rect.Left, (int)rect.Top, (int)rect.Right, (int)rect.Bottom), screen);

    static Drawing.Rectangle WindowPixels(Window window)
    {
        OverlayWindow.GetWindowRect(new WindowInteropHelper(window).Handle, out var edges);
        return Drawing.Rectangle.FromLTRB(edges.L, edges.T, edges.R, edges.B);
    }

    static void Picture(string name, Drawing.Rectangle screen, int depth)
    {
        using var bitmap = new Drawing.Bitmap(screen.Width, depth);
        ScreenCopy.Into(bitmap, screen.X, screen.Y);
        string folder = Path.Combine(Environment.CurrentDirectory, "artifacts");
        Directory.CreateDirectory(folder);
        bitmap.Save(Path.Combine(folder, name + ".png"), Drawing.Imaging.ImageFormat.Png);
    }

    // The tab strip, the first tab and the address bar of a browser window, in screen pixels.
    static (System.Windows.Rect? Strip, System.Windows.Rect? Tab, System.Windows.Rect? Address) Browser(nint window)
    {
        try
        {
            var root = AutomationElement.FromHandle(window);
            System.Windows.Rect? Find(ControlType type)
            {
                var found = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, type));
                return found?.Current.BoundingRectangle;
            }
            return (Find(ControlType.Tab), Find(ControlType.TabItem), Find(ControlType.Edit));
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or COMException) { return (null, null, null); }
    }

    [Check]
    static async Task ADraggedMarkKeepsItsPlaceOnTheNextLaunch()
    {
        var bars = new List<Bar>();
        void Close(Bar bar)
        {
            bars.Remove(bar);
            bar.Dispose();
            bar.Hide();
        }
        async Task<Bar> Launch()
        {
            var bar = new Bar(new());
            bars.Add(bar);
            bar.Open(expand:false);
            await Task.Delay(500);
            return bar;
        }
        try
        {
            var first = await Launch();
            double home = first.Left + first.Width / 2;
            first.Actions.OnDrag!(new CGSize(-1600, 0), true);
            bool left = first.Docked is PanelDock.TopLeft;
            Close(first);
            var next = await Launch();
            Checks.Check(left && next.Docked is PanelDock.TopLeft && next.Left + next.Width / 2 < home - 200,
                "A mark dragged to the top left is there again on the next launch on that display");
            next.Actions.OnResetPosition!();
            Close(next);
            var last = await Launch();
            Checks.Check(last.Docked == null && Math.Abs(last.Left + last.Width / 2 - home) <= 1,
                "Reset Position puts the mark back at the top center for later launches too");
        }
        finally
        {
            foreach (var bar in bars.ToArray())
            {
                if (bar.Docked != null) bar.Actions.OnResetPosition!();
                Close(bar);
            }
        }
    }

    [Check]
    static async Task WhatTheBarCoversAtTheTopIsMeasured()
    {
        var screen = Forms.Screen.PrimaryScreen!.Bounds;
        var lines = new List<string> { $"# Display {screen.Width}×{screen.Height} at {OverlayWindow.Scale * 100:0}% scale. Pixels from its top left." };
        var bar = new Bar(new());
        string? profile = null;
        Process? edge = null;
        try
        {
            // Bars other checks left on screen would be measured too.
            foreach (var other in Application.Current.Windows.OfType<Bar>().Where(other => other.IsVisible).ToList()) other.Hide();
            bar.Open(expand:false);
            await Task.Delay(800);
            var idle = Catches(screen);
            lines.Add($"Idle bar window: {Span(WindowPixels(bar), screen)}; the mark: {Span(bar.MarkPixels, screen)}; clicks land on Airglide at {Span(idle, screen)}");
            bar.Open();
            await Task.Delay(900);
            var composer = bar.ComposerPixels;
            var open = Catches(screen, 0, composer.IsEmpty ? 72 : composer.Top - screen.Top);
            var field = Catches(screen, composer.IsEmpty ? 72 : composer.Top - screen.Top);
            lines.Add($"Open bar window: {Span(WindowPixels(bar), screen)}; the composer: {Span(composer, screen)}; " +
                $"clicks land on Airglide at {Span(open, screen)} above it and {Span(field, screen)} from its top down");
            bar.Session.Fold();
            Checks.Check(!idle.IsEmpty && !open.IsEmpty && idle.Top - screen.Top < 40,
                "What the bar covers at the top of the display is measured · " + lines[1] + " · " + lines[2]);

            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe");
            if (!File.Exists(path)) { Checks.Skip("Microsoft Edge is not installed here, so the bar was not measured over its tabs"); return; }
            profile = Path.Combine(Path.GetTempPath(), "airglide-edge-" + Guid.NewGuid().ToString("N"));
            var info = new ProcessStartInfo(path) { UseShellExecute = false };
            foreach (var part in new[] { "--user-data-dir=" + profile, "--no-first-run", "--no-default-browser-check",
                         "--disable-features=msEdgeWelcomePage", "--start-maximized", "--new-window", "about:blank" })
                info.ArgumentList.Add(part);
            edge = Process.Start(info);
            nint window = 0;
            if (edge == null || !await Checks.Until(() =>
                {
                    edge.Refresh();
                    window = edge.HasExited ? 0 : edge.MainWindowHandle;
                    return window != 0;
                }, 20000))
            {
                Checks.Skip("No Microsoft Edge window opened here, so the bar was not measured over its tabs");
                return;
            }
            ShowWindow(window, 3);
            SetForegroundWindow(window);
            await Task.Delay(2500);
            var (strip, tab, address) = await Task.Run(() => Browser(window));
            lines.Add($"Maximized Edge: tab strip {Span(strip, screen)}; first tab {Span(tab, screen)}; address bar {Span(address, screen)}");
            bar.Open(expand:false);
            bar.Session.Fold();
            bar.Topmost = false;
            bar.Topmost = true;
            await Task.Delay(800);
            Picture("placement-edge-idle", screen, Math.Min(screen.Height, 200));
            bar.Open();
            await Task.Delay(900);
            Picture("placement-edge-composer", screen, Math.Min(screen.Height, 200));
            Checks.Check(true, "The bar over a maximized Microsoft Edge is measured · " + lines[^1]);
        }
        finally
        {
            string folder = Path.Combine(Environment.CurrentDirectory, "artifacts");
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder, "placement.txt"), lines);
            bar.Dispose();
            bar.Hide();
            try { if (edge is { HasExited: false }) edge.Kill(true); } catch (InvalidOperationException) { }
            edge?.Dispose();
            if (profile != null) try { await Task.Delay(500); Directory.Delete(profile, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
partial class Bar
{
    internal PanelDock? Docked => dock;
}
#endif
