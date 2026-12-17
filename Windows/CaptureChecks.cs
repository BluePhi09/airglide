#if DEBUG
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Drawing = System.Drawing;

namespace Airglide;

/// Airglide asks Windows to leave its bar, pointer and overlays out of captures, so the screenshots it sends a model
/// show the desktop itself. Settings, the first-run window and its other windows are captured like any window.
static class CaptureChecks
{
    [DllImport("user32")] static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);

    static nint Handle(Window window) => new WindowInteropHelper(window).Handle;

    static uint Affinity(Window window) => GetWindowDisplayAffinity(Handle(window), out uint affinity) ? affinity : uint.MaxValue;

    // The share of an area that is not the magenta backdrop.
    static double Covered(Drawing.Bitmap image, Drawing.Rectangle area)
    {
        int covered = 0, all = 0;
        for (int y = Math.Max(0, area.Top); y < Math.Min(image.Height, area.Bottom); y += 2)
            for (int x = Math.Max(0, area.Left); x < Math.Min(image.Width, area.Right); x += 2)
            {
                var pixel = image.GetPixel(x, y);
                all++;
                if (!(pixel.R > 190 && pixel.G < 100 && pixel.B > 140)) covered++;
            }
        return all == 0 ? 0 : covered / (double)all;
    }

    // A copy of the display taken the way another app takes a screenshot.
    static Drawing.Bitmap Screenshot(Drawing.Rectangle screen)
    {
        var bitmap = new Drawing.Bitmap(screen.Width, screen.Height);
        ScreenCopy.Into(bitmap, screen.X, screen.Y);
        return bitmap;
    }

    // The copy Airglide sends a model, through its own capture, at the size of the display.
    static async Task<Drawing.Bitmap> OwnCapture(Drawing.Rectangle screen)
    {
        var (jpeg, _) = await new LiveDesktopDriver().CaptureScreen(LiveDesktopDriver.DisplayID(screen),
            new CGRect(screen.X, screen.Y, screen.Width, screen.Height), default);
        using var stream = new MemoryStream(jpeg);
        using var image = new Drawing.Bitmap(stream);
        return new Drawing.Bitmap(image, screen.Width, screen.Height);
    }

    static void Keep(string name, Drawing.Bitmap image, Drawing.Rectangle area)
    {
        area.Inflate(30, 30);
        area.Intersect(new Drawing.Rectangle(0, 0, image.Width, image.Height));
        if (area.Width < 2 || area.Height < 2) return;
        using var part = image.Clone(area, image.PixelFormat);
        string folder = Path.Combine(Environment.CurrentDirectory, "artifacts");
        Directory.CreateDirectory(folder);
        part.Save(Path.Combine(folder, name + ".png"), Drawing.Imaging.ImageFormat.Png);
    }

    // A window's place in pixels from the top left of the display, a margin inside its frame.
    static Drawing.Rectangle Inside(Window window, Drawing.Rectangle screen, int margin)
    {
        OverlayWindow.GetWindowRect(Handle(window), out var edges);
        var area = Drawing.Rectangle.FromLTRB(edges.L - screen.X, edges.T - screen.Y, edges.R - screen.X, edges.B - screen.Y);
        area.Inflate(-margin, -margin);
        return area;
    }

    // Shows a window over the backdrop and takes a screenshot the way another app does.
    static async Task Captured(Window window, string name, Drawing.Rectangle screen, string what)
    {
        double dpi = OverlayWindow.Scale;
        window.Topmost = true;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = screen.Left / dpi + 40;
        window.Top = screen.Top / dpi + 40;
        window.Show();
        await Task.Delay(900);
        var inside = Inside(window, screen, 40);
        using var shot = Screenshot(screen);
        double share = Covered(shot, inside);
        Keep(name, shot, Inside(window, screen, 0));
        Checks.Check(!Desktop.Excluded(Handle(window)) && Affinity(window) == 0 && share > 0.6,
            $"{what} is an ordinary window that a screenshot shows (it covers {share:P0} of its place)");
        window.Close();
    }

    [Check]
    static async Task SettingsAndTheFirstRunWindowAreInScreenshots()
    {
        // The checks run with --recordable so that their pictures show Airglide. This one asks Windows to leave
        // Airglide's bar out of captures, as Airglide does on a person's PC.
        bool recordable = Desktop.Recordable;
        Desktop.Recordable = false;
        var screen = Forms.Screen.PrimaryScreen!.Bounds;
        double dpi = OverlayWindow.Scale;
        // A window that holds a result is in every capture. It is magenta, behind the bar and the windows.
        var backdrop = new Window { Tag = Tools.Content, Title = "Capture backdrop", WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize, Topmost = true, ShowActivated = false, ShowInTaskbar = false, Background = Ink("#FF00C8"),
            Left = screen.Left / dpi, Top = screen.Top / dpi, Width = screen.Width / dpi, Height = screen.Height / dpi };
        var bar = new Bar(new());
        string defaults = Path.Combine(Path.GetTempPath(), "airglide-capture-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            backdrop.Show();
            bar.Open();
            bar.Topmost = false;
            bar.Topmost = true;
            await Checks.Until(() => bar.ComposerPixels.Width > 0, 2000);
            await Task.Delay(800);
            var composer = bar.ComposerPixels;
            composer.Offset(-screen.X, -screen.Y);
            int refused = Desktop.ExclusionError;
            Checks.Check(Desktop.Excluded(Handle(bar)), "The bar asks Windows to stay out of captures" +
                (refused == 0 ? "" : $" (Windows refused here with error {refused}, so captures on this desktop show it)"));
            if (refused == 0)
            {
                using var own = await OwnCapture(screen);
                double share = Covered(own, composer);
                Checks.Check(share < 0.1, $"The screenshot Airglide sends a model leaves the open bar out (it covers {share:P0} of its place)");
            }
            else Checks.Skip($"Windows refuses to leave windows out of captures on this desktop (error {refused}), so the model's screenshot shows the bar here");
            bar.Hide();
            await Captured(new Settings(new Preferences(), new Voice(), false) { Width = 720, Height = 460 }, "capture-settings", screen,
                "The Settings window");
            await Captured(new AccessSetup(() => { }, defaults: new UserDefaults(defaults)), "capture-first-run", screen, "The first-run window");
            await Captured(new RulesView(bar.Session.RuleStore) { Width = 720, Height = 460 }, "capture-rules", screen, "The Rules window");
        }
        finally
        {
            Desktop.Recordable = recordable;
            bar.Dispose();
            bar.Hide();
            backdrop.Close();
            try { File.Delete(defaults); } catch (IOException) { }
        }
    }
}

partial class Bar
{
    /// Where the command field is, in screen pixels, or nothing while it is folded.
    internal Drawing.Rectangle ComposerPixels => composer.IsVisible ? Pixels(composer) : Drawing.Rectangle.Empty;
    /// Where the mark that opens the command field is, in screen pixels.
    internal Drawing.Rectangle MarkPixels => launcher.IsVisible ? Pixels(launcher) : Drawing.Rectangle.Empty;
}
#endif
