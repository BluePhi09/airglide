#if DEBUG
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Drawing = System.Drawing;

namespace Airglide;

/// Airglide leaves its bar, pointer, overlays and settings out of the screenshots it takes itself, and only while it
/// takes them. Another app's screenshot, taken at any other moment, shows them.
static class CaptureChecks
{
    [DllImport("user32")] static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);
    [DllImport("user32", SetLastError = true)] static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [DllImport("dwmapi")] static extern int DwmIsCompositionEnabled(out bool enabled);
    [DllImport("user32")] static extern int GetWindowLong(nint window, int index);

    // What Windows does here with a window left out of captures for a while, and with one shown black in them.
    static async Task<string> Probe(Window window, Drawing.Rectangle screen, Drawing.Rectangle area)
    {
        nint handle = new WindowInteropHelper(window).Handle;
        DwmIsCompositionEnabled(out bool composed);
        var parts = new List<string> { $"composition {composed}, layered {(GetWindowLong(handle, -20) & 0x80000) != 0}" };
        foreach (uint affinity in new uint[] { 0x11, 0x1 })
        {
            bool set = SetWindowDisplayAffinity(handle, affinity);
            int error = set ? 0 : Marshal.GetLastWin32Error();
            GetWindowDisplayAffinity(handle, out uint reads);
            await Task.Delay(700);
            using var plain = Screenshot(screen);
            using var graphics = new Drawing.Bitmap(screen.Width, screen.Height);
            using (var g = Drawing.Graphics.FromImage(graphics)) g.CopyFromScreen(screen.Location, Drawing.Point.Empty, screen.Size);
            parts.Add($"0x{affinity:X} set {set} error {error} reads 0x{reads:X}: covered {Covered(plain, area):P0}, " +
                $"without layered windows {Covered(graphics, area):P0}, middle {plain.GetPixel(area.Left + area.Width / 2, area.Top + area.Height / 2)}");
        }
        SetWindowDisplayAffinity(handle, 0);
        await Task.Delay(300);
        return string.Join("; ", parts);
    }

    static uint Affinity(Window window) =>
        GetWindowDisplayAffinity(new WindowInteropHelper(window).Handle, out uint affinity) ? affinity : uint.MaxValue;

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

    // A copy of the display taken the way another app takes a screenshot, at a moment Airglide is not capturing.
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
        OverlayWindow.GetWindowRect(new WindowInteropHelper(window).Handle, out var edges);
        var area = Drawing.Rectangle.FromLTRB(edges.L - screen.X, edges.T - screen.Y, edges.R - screen.X, edges.B - screen.Y);
        area.Inflate(-margin, -margin);
        return area;
    }

    // How many of some screenshots show an area, and how many of Airglide's own leave it out.
    static async Task<(int Shown, int LeftOut, double Least, double Most)> Compare(Drawing.Rectangle screen, Drawing.Rectangle area,
        string name, int rounds)
    {
        int shown = 0, leftOut = 0;
        double least = 1, most = 0;
        for (int round = 0; round < rounds; round++)
        {
            using (var plain = Screenshot(screen))
            {
                double share = Covered(plain, area);
                least = Math.Min(least, share);
                if (share > 0.6) shown++;
                if (round == 0) Keep(name + "-screenshot", plain, area);
            }
            using (var own = await OwnCapture(screen))
            {
                double share = Covered(own, area);
                most = Math.Max(most, share);
                if (share < 0.1) leftOut++;
                if (round == 0) Keep(name + "-airglide", own, area);
            }
            await Task.Delay(120);
        }
        return (shown, leftOut, least, most);
    }

    [Check]
    static async Task AirglideIsLeftOutOfItsOwnScreenshotsOnly()
    {
        // The checks run with --recordable so that their pictures show Airglide. This one leaves Airglide's windows
        // out of its own screenshots, as Airglide does on a person's PC.
        bool recordable = Desktop.Recordable;
        Desktop.Recordable = false;
        var screen = Forms.Screen.PrimaryScreen!.Bounds;
        double dpi = OverlayWindow.Scale;
        // A window that holds a result stays in every capture. It is magenta, behind the bar and the windows.
        var backdrop = new Window { Tag = Tools.Content, Title = "Capture backdrop", WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize, Topmost = true, ShowActivated = false, ShowInTaskbar = false, Background = Ink("#FF00C8"),
            Left = screen.Left / dpi, Top = screen.Top / dpi, Width = screen.Width / dpi, Height = screen.Height / dpi };
        var bar = new Bar(new());
        Settings? settings = null;
        AccessSetup? welcome = null;
        string defaults = Path.Combine(Path.GetTempPath(), "airglide-capture-" + Guid.NewGuid().ToString("N") + ".json");
        const int Rounds = 4;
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
            var (shown, leftOut, least, most) = await Compare(screen, composer, "capture-bar", Rounds);
            string probe = leftOut == Rounds ? "" : " · " + await Probe(bar, screen, composer);
            Checks.Check(shown == Rounds && leftOut == Rounds && Affinity(bar) == 0,
                $"The open bar is in every screenshot another app takes and left out of every one Airglide takes " +
                $"({shown}/{Rounds} show it, {leftOut}/{Rounds} leave it out; covered at least {least:P0} and at most {most:P0}){probe}");
            bar.Hide();

            settings = new Settings(new Preferences(), new Voice(), false) { WindowStartupLocation = WindowStartupLocation.Manual,
                Left = screen.Left / dpi + 40, Top = screen.Top / dpi + 40, Width = 720, Height = 460 };
            settings.Show();
            await Task.Delay(900);
            (shown, leftOut, least, most) = await Compare(screen, Inside(settings, screen, 40), "capture-settings", Rounds);
            probe = leftOut == Rounds ? "" : " · " + await Probe(settings, screen, Inside(settings, screen, 40));
            Checks.Check(shown == Rounds && leftOut == Rounds && Affinity(settings) == 0,
                $"The Settings window is in every screenshot another app takes and left out of every one Airglide takes " +
                $"({shown}/{Rounds} and {leftOut}/{Rounds}; covered at least {least:P0} and at most {most:P0}){probe}");
            settings.Close();
            settings = null;

            welcome = new AccessSetup(() => { }, defaults: new UserDefaults(defaults)) { Topmost = true,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = screen.Left / dpi + 40, Top = screen.Top / dpi + 40 };
            welcome.Show();
            await Task.Delay(900);
            using (var plain = Screenshot(screen))
            {
                var inside = Inside(welcome, screen, 40);
                double share = Covered(plain, inside);
                Checks.Check(share > 0.6 && Affinity(welcome) == 0,
                    $"The first-run window is in a screenshot another app takes (covered {share:P0})");
            }
        }
        finally
        {
            Desktop.Recordable = recordable;
            settings?.Close();
            welcome?.Close();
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
