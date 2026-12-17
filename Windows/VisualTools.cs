using System.Windows.Interop;
using Drawing = System.Drawing;

namespace Airglide;

/// Captures part of a display straight from the screen. Airglide's bar, pointer and
/// settings keep themselves out of captures; windows that hold results stay in.
sealed class LiveScreenCaptureProvider : ScreenCaptureProvider
{
    /// A locked or non-interactive session has no desktop to capture.
    public bool HasPermission() => Forms.SystemInformation.UserInteractive;

    static Forms.Screen Find(DesktopDisplay display, string changed)
    {
        var screen = SystemDisplays.Screen(display) ?? throw new UserIssue("Target display is no longer available.");
        if (SystemDisplays.Area(screen.Bounds) != display.Bounds) throw new UserIssue(changed);
        return screen;
    }

    /// Leaves Airglide's own windows out of this one capture: those without the content tag that are not
    /// already left out. Returns the windows it changed, so they can be put back right after.
    static List<nint> LeaveOutOwnWindows()
    {
        var changed = new List<nint>();
        var app = Application.Current;
        if (app == null || !app.Dispatcher.CheckAccess() || Environment.GetCommandLineArgs().Contains("--recordable")) return changed;
        foreach (Window window in app.Windows)
        {
            if (Equals(window.Tag, Tools.Content)) continue;
            nint handle = new WindowInteropHelper(window).Handle;
            if (handle == 0 || !GetWindowDisplayAffinity(handle, out uint affinity) || affinity != 0) continue;
            if (SetWindowDisplayAffinity(handle, 0x11)) changed.Add(handle);
        }
        return changed;
    }

    static void Restore(List<nint> windows)
    {
        foreach (nint handle in windows) SetWindowDisplayAffinity(handle, 0);
    }

    // Runs on the interface thread, which owns the windows.
    static async Task<T> OnInterface<T>(Func<T> work)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) return work();
        return await dispatcher.InvokeAsync(work);
    }

    internal static uint Affinity(nint window) => GetWindowDisplayAffinity(window, out uint affinity) ? affinity : uint.MaxValue;

    public const string CopyFailed = "Windows could not copy that part of the screen. Try again.";

    public async Task<(byte[] PngData, CGSize PixelSize)> CaptureRegion(CGRect normalizedRect, DesktopDisplay display, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!HasPermission()) throw new UserIssue("Allow screen capture in Settings before capturing a screen region.");
        var region = VisualGeometry.ValidateNormalizedRect(normalizedRect);
        var screen = Find(display, "Display target changed before capture. Retry on the active display.");
        var crop = VisualGeometry.CropPixels(region, screen.Bounds.Width, screen.Bounds.Height);
        if (crop.IsNull || crop.Width < 1 || crop.Height < 1) throw new UserIssue("Could not crop captured region to PNG.");
        int width = (int)crop.Width, height = (int)crop.Height;
        int left = screen.Bounds.X + (int)crop.X, top = screen.Bounds.Y + (int)crop.Y;
        var excluded = await OnInterface(LeaveOutOwnWindows);
        byte[] png;
        try
        {
            // The copy and the encoding run off the interface thread, so the bar and Stop stay responsive.
            png = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                if (excluded.Count > 0) DwmFlush();
                return Copy(left, top, width, height);
            }, token);
        }
        finally { await OnInterface(() => { Restore(excluded); return 0; }); }
        token.ThrowIfCancellationRequested();
        Find(display, "Display target changed during capture.");
        return (png, new CGSize(width, height));
    }

    static byte[] Copy(int left, int top, int width, int height)
    {
        Drawing.Bitmap bitmap;
        try { bitmap = new Drawing.Bitmap(width, height, Drawing.Imaging.PixelFormat.Format32bppArgb); }
        catch (ArgumentException e) { throw new UserIssue("Could not crop captured region to PNG.", e); }
        using (bitmap)
        {
            try { ScreenCopy.Into(bitmap, left, top); }
            // A failed copy is worth the one retry the Mac gives a capture error.
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException or ArgumentException)
            {
                throw new UserIssue(CopyFailed, e);
            }
            try
            {
                using var bytes = new MemoryStream();
                bitmap.Save(bytes, Drawing.Imaging.ImageFormat.Png);
                return bytes.ToArray();
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.ExternalException or ArgumentException)
            {
                throw new UserIssue("Could not crop captured region to PNG.", e);
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("user32")] static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);
    [System.Runtime.InteropServices.DllImport("user32")] static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [System.Runtime.InteropServices.DllImport("dwmapi")] static extern int DwmFlush();
}

partial class VisualTools
{
    /// Runs a visual request on the display an Airglide window works on.
    public Task<string> Perform(string input, Desktop display, CancellationToken token = default) =>
        Perform(input, SystemDisplays.Host(display.Screen), token);
}
