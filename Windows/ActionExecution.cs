using System.Runtime.InteropServices;
using Drawing = System.Drawing;

namespace Airglide;

// The Windows half of desktop input and observation: SendInput, window lookups and screen capture.

/// Sends input with SendInput and observes the desktop with Win32 window queries and screen copies.
/// A display carries the same identifier as in the display topology and is measured in the pixels Windows reports to Airglide.
sealed partial class LiveDesktopDriver : DesktopDriver
{
    static UserIssue Blocked => new("Windows blocked this input.");

    /// The identifier of the display with exactly these bounds, or zero when none has them.
    public static uint DisplayID(Drawing.Rectangle screen) =>
        Forms.Screen.AllScreens.FirstOrDefault(s => s.Bounds == screen) is { } match ? SystemDisplays.Id(match.DeviceName) : 0;

    // Input reaches the desktop only while the person's own desktop is showing, and only for
    // windows that do not run with more rights than Airglide.
    public bool IsAccessibilityTrusted()
    {
        if (!InputDesktopOpen()) return false;
        nint front = GetForegroundWindow();
        if (front == 0) return true;
        GetWindowThreadProcessId(front, out int pid);
        if (pid == 0 || pid == Environment.ProcessId) return true;
        return ProcessRights.CanDrive(pid);
    }

    public bool IsScreenCaptureAuthorized() => InputDesktopOpen();

    public CGRect DisplayBounds(uint id)
    {
        var screen = id == 0 ? null : Forms.Screen.AllScreens.FirstOrDefault(s => SystemDisplays.Id(s.DeviceName) == id);
        return screen == null ? CGRect.Null : SystemDisplays.Area(screen.Bounds);
    }

    public int? FrontmostPID()
    {
        nint front = GetForegroundWindow();
        if (front == 0) return null;
        GetWindowThreadProcessId(front, out int pid);
        return pid == 0 ? null : pid;
    }

    public CGPoint? CurrentPointerLocation() => GetCursorPos(out var point) ? new CGPoint(point.X, point.Y) : null;

    public bool HasVisibleWindow(int pid, nint? windowID, CGRect bounds)
    {
        bool found = false;
        EnumWindows((window, _) =>
        {
            if (windowID is nint wanted && window != wanted) return true;
            if (!IsWindowVisible(window) || IsIconic(window) || !GetWindowRect(window, out var rect)) return true;
            GetWindowThreadProcessId(window, out int owner);
            if (owner != pid) return true;
            if (!bounds.Intersects(new CGRect(rect.L, rect.T, rect.R - rect.L, rect.B - rect.T))) return true;
            found = true;
            return false;
        }, 0);
        return found;
    }

    public void VerifyHit(CGPoint point, int pid)
    {
        if (pid == Environment.ProcessId) throw new UserIssue("Cannot target Airglide’s own overlay.");
        nint hit = GetAncestor(WindowFromPoint(Pixel(point)), 2);
        nint front = GetForegroundWindow();
        GetWindowThreadProcessId(hit, out int owner);
        if (hit == 0 || owner != pid || hit != GetAncestor(front, 2) && GetAncestor(hit, 3) != GetAncestor(front, 3))
            throw new UserIssue("The pointer is outside the focused window. Bring the intended app forward.");
    }

    public Task<(byte[] Jpeg, byte[] Pixels)> CaptureScreen(uint displayID, CGRect expectedBounds, CancellationToken token)
    {
        if (!IsScreenCaptureAuthorized())
            throw new UserIssue("Windows blocked screen capture. Unlock the desktop, then reopen Airglide.");
        if (DisplayBounds(displayID) != expectedBounds) throw new UserIssue("Display changed. Reopen Airglide.");
        var screen = new Drawing.Rectangle((int)expectedBounds.X, (int)expectedBounds.Y,
            (int)expectedBounds.Width, (int)expectedBounds.Height);
        // The bars, pointer and overlays are left out of this copy only, so what the model reads is the desktop itself.
        return Desktop.WithoutOwnWindows(() => Capture(screen), token);
    }

    /// One copy of a display as a JPEG no wider or taller than 1600 pixels, with its 128 by 80 gray sample.
    internal static (byte[] Jpeg, byte[] Pixels) Capture(Drawing.Rectangle screen)
    {
        try
        {
            using var full = new Drawing.Bitmap(screen.Width, screen.Height);
            ScreenCopy.Into(full, screen.X, screen.Y);
            double scale = Math.Min(1, 1600.0 / Math.Max(screen.Width, screen.Height));
            using var bytes = new MemoryStream();
            var codec = Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == Drawing.Imaging.ImageFormat.Jpeg.Guid);
            using var quality = new Drawing.Imaging.EncoderParameters(1);
            quality.Param[0] = new Drawing.Imaging.EncoderParameter(Drawing.Imaging.Encoder.Quality, 82L);
            if (scale < 1)
            {
                using var reduced = Resize(full, (int)Math.Round(screen.Width * scale), (int)Math.Round(screen.Height * scale));
                reduced.Save(bytes, codec, quality);
            }
            else full.Save(bytes, codec, quality);
            return (bytes.ToArray(), Sample(full));
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or ExternalException or ArgumentException)
        {
            throw new UserIssue("Unable to encode screen.", e);
        }
    }

    static Drawing.Bitmap Resize(Drawing.Bitmap image, int width, int height)
    {
        var result = new Drawing.Bitmap(width, height, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Drawing.Graphics.FromImage(result);
        g.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
        g.PixelOffsetMode = Drawing.Drawing2D.PixelOffsetMode.Half;
        g.DrawImage(image, new Drawing.Rectangle(0, 0, width, height), 0, 0, image.Width, image.Height, Drawing.GraphicsUnit.Pixel);
        return result;
    }

    /// The gray sample that observations compare: 128 by 80, one byte a pixel.
    internal static byte[] Sample(Drawing.Bitmap image)
    {
        const int width = 128, height = 80;
        using var small = Resize(image, width, height);
        var data = small.LockBits(new(0, 0, width, height), Drawing.Imaging.ImageLockMode.ReadOnly,
            Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            var raw = new byte[data.Stride * height];
            Marshal.Copy(data.Scan0, raw, 0, raw.Length);
            var values = new byte[width * height];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int at = y * data.Stride + x * 4;
                    values[y * width + x] = (byte)((raw[at + 2] + 2 * raw[at + 1] + raw[at]) / 4);
                }
            return values;
        }
        finally { small.UnlockBits(data); }
    }

    public void PostMouseMove(CGPoint point) => Place(point);

    public void PostMouseClick(CGPoint point, PointerButton button, int clicks, KeyModifiers modifiers)
    {
        Place(point);
        var events = new List<Input>();
        events.AddRange(Modifiers(modifiers, false));
        for (int click = 0; click < clicks; click++)
        {
            events.Add(Mouse(Down(button)));
            events.Add(Mouse(Down(button) << 1));
        }
        events.AddRange(Modifiers(modifiers, true));
        Send(events.ToArray());
    }

    public void PostMouseDown(CGPoint point, PointerButton button, KeyModifiers modifiers)
    {
        Place(point);
        Send(Modifiers(modifiers, false).Append(Mouse(Down(button))).ToArray());
    }

    public void PostMouseDrag(CGPoint point, PointerButton button) => Place(point);

    public void PostMouseUp(CGPoint point, PointerButton button, KeyModifiers modifiers)
    {
        // Release even when the pointer cannot be placed, so no button stays held.
        bool placed = true;
        try { Place(point); }
        catch (UserIssue) { placed = false; }
        Send(Modifiers(modifiers, true).Prepend(Mouse(Down(button) << 1)).ToArray());
        if (!placed) throw Blocked;
    }

    public void PostScroll(CGPoint point, int deltaY, int deltaX)
    {
        Place(point);
        var events = new List<Input>();
        if (deltaY != 0) events.Add(Mouse(0x0800, deltaY));
        if (deltaX != 0) events.Add(Mouse(0x1000, deltaX));
        if (events.Count > 0) Send(events.ToArray());
    }

    public void PostKeyDown(ushort code, KeyModifiers modifiers, char[] units)
    {
        if (units.Length > 0) { Send(units.Select(unit => Unicode(unit, false)).ToArray()); return; }
        Send(Modifiers(modifiers, false).Append(Key(code, false)).ToArray());
    }

    public void PostKeyUp(ushort code, KeyModifiers modifiers, char[] units)
    {
        if (units.Length > 0) { Send(units.Select(unit => Unicode(unit, true)).ToArray()); return; }
        Send(Modifiers(modifiers, true).Prepend(Key(code, true)).ToArray());
    }

    // Replaces the selection of a focused standard edit control in one step, the way a paste would.
    // Other controls report false and receive the text one character at a time.
    public bool InsertAXText(string text, int pid)
    {
        nint front = GetForegroundWindow();
        uint thread = GetWindowThreadProcessId(front, out int owner);
        if (front == 0 || owner != pid) return false;
        var gui = new GuiThread { Size = Marshal.SizeOf<GuiThread>() };
        if (!GetGUIThreadInfo(thread, ref gui) || gui.Focus == 0) return false;
        var name = new StringBuilder(64);
        GetClassNameW(gui.Focus, name, name.Capacity);
        string kind = name.ToString();
        if (!kind.Equals("Edit", StringComparison.OrdinalIgnoreCase) &&
            !kind.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase) &&
            !kind.StartsWith("RICHEDIT", StringComparison.OrdinalIgnoreCase)) return false;
        long style = GetWindowLongPtrW(gui.Focus, -16);
        // Read-only, password and disabled fields are left to ordinary typing.
        if ((style & 0x0800) != 0 || (style & 0x0020) != 0 || (style & 0x08000000) != 0) return false;
        // Sent once. If Windows cannot say it arrived, the person checks before anything is typed again.
        if (SendMessageTimeoutW(gui.Focus, 0x00C2, 1, text, 0x0002, 500, out _) == 0 || GetForegroundWindow() != front)
            throw new UserIssue("Couldn’t confirm insertion. Check the document before retrying.");
        return true;
    }

    static Drawing.Point Pixel(CGPoint point) => new((int)Math.Floor(point.X), (int)Math.Floor(point.Y));

    // Moves the pointer with a tagged event in the input stream, so the window under it sees the move
    // and the watchers know it was Airglide. The position is then read back and must be exact.
    static void Place(CGPoint point)
    {
        var pixel = Pixel(point);
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77), width = GetSystemMetrics(78), height = GetSystemMetrics(79);
        if (width > 0 && height > 0)
        {
            var move = Mouse(0x0001 | 0x4000 | 0x8000);
            move.Mouse.X = (int)Math.Ceiling((pixel.X - left) * 65536.0 / width);
            move.Mouse.Y = (int)Math.Ceiling((pixel.Y - top) * 65536.0 / height);
            Send(move);
            if (GetCursorPos(out var reached) && reached == pixel) return;
        }
        // Where Windows scales coordinates for this process the event can land a pixel off.
        if (!SetCursorPos(pixel.X, pixel.Y) || !GetCursorPos(out var actual) || actual != pixel) throw Blocked;
    }

    static int Down(PointerButton button) => button switch
    {
        PointerButton.Right => 0x0008,
        PointerButton.Center => 0x0020,
        _ => 0x0002
    };

    static Input Mouse(int flags, int data = 0) => new() { Type = 0, Mouse = new() { Flags = flags, Data = data, Extra = Signature } };

    static Input Key(ushort code, bool up)
    {
        bool extended = code is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E or 0x5B or 0x5C;
        return new()
        {
            Type = 1,
            Key = new() { Code = code, Scan = (ushort)MapVirtualKeyW(code, 0), Flags = (extended ? 1 : 0) | (up ? 2 : 0), Extra = Signature }
        };
    }

    static Input Unicode(char unit, bool up) =>
        new() { Type = 1, Key = new() { Scan = unit, Flags = 4 | (up ? 2 : 0), Extra = Signature } };

    static IEnumerable<Input> Modifiers(KeyModifiers modifiers, bool up)
    {
        var keys = new List<Input>();
        if (modifiers.HasFlag(KeyModifiers.Ctrl)) keys.Add(Key(0x11, up));
        if (modifiers.HasFlag(KeyModifiers.Shift)) keys.Add(Key(0x10, up));
        if (modifiers.HasFlag(KeyModifiers.Alt)) keys.Add(Key(0x12, up));
        if (modifiers.HasFlag(KeyModifiers.Win)) keys.Add(Key(0x5B, up));
        if (up) keys.Reverse();
        return keys;
    }

    static void Send(params Input[] events)
    {
        if (SendInput(events.Length, events, Marshal.SizeOf<Input>()) != events.Length) throw Blocked;
    }

    static bool InputDesktopOpen()
    {
        nint desktop = OpenInputDesktop(0, false, 0x0001);
        if (desktop == 0) return false;
        CloseDesktop(desktop);
        return true;
    }

    // The integrity level of a process: 0x2000 for ordinary programs, 0x3000 when run as administrator.
    internal static int? Integrity(int pid)
    {
        nint process = OpenProcess(0x1000, false, pid);
        if (process == 0) return null;
        try
        {
            if (!OpenProcessToken(process, 0x0008, out nint token)) return null;
            try
            {
                GetTokenInformation(token, 25, 0, 0, out int size);
                if (size <= 0) return null;
                nint buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!GetTokenInformation(token, 25, buffer, size, out _)) return null;
                    nint sid = Marshal.ReadIntPtr(buffer);
                    int count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                    return count == 0 ? null : Marshal.ReadInt32(GetSidSubAuthority(sid, count - 1));
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    // Every event Airglide sends carries its tag, so the watchers for the person's input and for
    // the double Escape never take Airglide's own keys and clicks for the person's.
    static readonly nint Signature = unchecked((nint)HumanInput.OwnInputTag);

    [StructLayout(LayoutKind.Sequential)] struct MouseInput { public int X, Y, Data, Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)] struct KeyInput { public ushort Code, Scan; public int Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct Input
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(8)] public MouseInput Mouse;
        [FieldOffset(8)] public KeyInput Key;
    }
    [StructLayout(LayoutKind.Sequential)] struct Edges { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct GuiThread { public int Size, Flags; public nint Active, Focus, Capture, Menu, Move, Caret; public Edges Rect; }
    delegate bool Visit(nint window, nint arg);
    [DllImport("user32")] static extern int SendInput(int count, Input[] events, int size);
    [DllImport("user32")] static extern uint MapVirtualKeyW(uint code, uint kind);
    [DllImport("user32")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] static extern int GetSystemMetrics(int index);
    [DllImport("user32")] static extern bool GetCursorPos(out Drawing.Point point);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32")] static extern nint WindowFromPoint(Drawing.Point point);
    [DllImport("user32")] static extern nint GetAncestor(nint window, int mode);
    [DllImport("user32")] static extern bool EnumWindows(Visit visit, nint arg);
    [DllImport("user32")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] static extern bool IsIconic(nint window);
    [DllImport("user32")] static extern bool GetWindowRect(nint window, out Edges rect);
    [DllImport("user32")] static extern bool GetGUIThreadInfo(uint thread, ref GuiThread info);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint window, StringBuilder name, int capacity);
    [DllImport("user32")] static extern nint GetWindowLongPtrW(nint window, int index);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint SendMessageTimeoutW(nint window, uint message, nint w, string? l, uint flags, uint timeout, out nint result);
    [DllImport("user32")] static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32")] static extern bool CloseDesktop(nint desktop);
    [DllImport("kernel32")] static extern nint OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32")] static extern bool CloseHandle(nint handle);
    [DllImport("advapi32")] static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32")] static extern bool GetTokenInformation(nint token, int kind, nint buffer, int size, out int needed);
    [DllImport("advapi32")] static extern nint GetSidSubAuthorityCount(nint sid);
    [DllImport("advapi32")] static extern nint GetSidSubAuthority(nint sid, int index);
}

/// Copies part of the screen with CAPTUREBLT, so other apps' layered windows (drop-downs, menus, tooltips)
/// are in the picture. Airglide's own windows stay out through their capture exclusion.
/// One answer, used everywhere, to whether Airglide may send input to a process and read its controls.
sealed partial class LiveDesktopDriver
{
    /// Presses and releases a media key, tagged as Airglide's own like all its input, so the takeover and
    /// Escape watchers never count it as the person's.
    public static bool PressMediaKey(byte code)
    {
        var inputs = new[]
        {
            new MediaInput { Type = 1, Key = code, Flags = 1, Extra = (nuint)HumanInput.OwnInputTag },
            new MediaInput { Type = 1, Key = code, Flags = 1 | 2, Extra = (nuint)HumanInput.OwnInputTag }
        };
        return SendMediaInput((uint)inputs.Length, inputs, Marshal.SizeOf<MediaInput>()) == inputs.Length;
    }

    // INPUT holding a KEYBDINPUT, 40 bytes on 64-bit Windows: the tag sits in dwExtraInfo at offset 24.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct MediaInput
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint Flags;
        [FieldOffset(16)] public uint Time;
        [FieldOffset(24)] public nuint Extra;
    }
    [DllImport("user32", EntryPoint = "SendInput")] static extern uint SendMediaInput(uint count, MediaInput[] inputs, int size);
}

static class ProcessRights
{
    /// True when the process runs with no more rights than Airglide. When Windows will not say what rights a
    /// process has, the answer is no: Windows would silently drop input sent to it, and the person is better
    /// told to give both the same rights. The cost is that a protected process Windows will not describe is
    /// refused even where it would have accepted input.
    public static bool CanDrive(int pid)
    {
        if (pid == Environment.ProcessId) return true;
        return LiveDesktopDriver.Integrity(pid) is int theirs && LiveDesktopDriver.Integrity(Environment.ProcessId) is int ours
            && theirs <= ours;
    }
}

static class ScreenCopy
{
    public static void Into(Drawing.Bitmap bitmap, int left, int top)
    {
        using var g = Drawing.Graphics.FromImage(bitmap);
        nint screen = GetDC(0);
        if (screen == 0) throw new System.ComponentModel.Win32Exception();
        nint target = g.GetHdc();
        try
        {
            if (!BitBlt(target, 0, 0, bitmap.Width, bitmap.Height, screen, left, top, 0x00CC0020 | 0x40000000))
                throw new System.ComponentModel.Win32Exception();
        }
        finally
        {
            g.ReleaseHdc(target);
            ReleaseDC(0, screen);
        }
    }

    [DllImport("user32")] static extern nint GetDC(nint window);
    [DllImport("user32")] static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32", SetLastError = true)] static extern bool BitBlt(nint target, int x, int y, int width, int height, nint source,
        int fromX, int fromY, uint operation);
}

static class ActionExecutionSetup
{
    // Core asks for the live driver through this, so it never names a Windows type.
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Install() => Desktop.LiveDriver = () => new LiveDesktopDriver();
}

#if DEBUG
static class ActionExecutionChecks
{
    static readonly int self = Environment.ProcessId;
    internal static void Skip(string reason) => Checks.Skip(reason);

    static CancellationToken Within(int seconds) => new CancellationTokenSource(TimeSpan.FromSeconds(seconds)).Token;

    internal static async Task<bool> Until(Func<bool> condition, int milliseconds)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > milliseconds) return false;
            await Task.Delay(25);
        }
        return true;
    }

    static async void Later(int milliseconds, Action action)
    {
        await Task.Delay(milliseconds);
        action();
    }

    static CGPoint Center(FrameworkElement element, double x = 0.5, double y = 0.5)
    {
        var point = element.PointToScreen(new Point(element.ActualWidth * x, element.ActualHeight * y));
        return new(Math.Floor(point.X), Math.Floor(point.Y));
    }

    [Check]
    static async Task LayeredWindowsOfOtherKindsAreInTheModelsPicture()
    {
        var screen = Forms.Screen.PrimaryScreen!.Bounds;
        var desktop = new Desktop { Screen = screen };
        double dpi;
        using (var g = Drawing.Graphics.FromHwnd(0)) dpi = g.DpiX / 96.0;
        var before = (await desktop.Screenshot()).Pixels;
        // A transparent-capable window, as WPF drop-downs and menus of other apps are.
        var layered = new Window { WindowStyle = WindowStyle.None, AllowsTransparency = true, Topmost = true, ShowActivated = false,
            ShowInTaskbar = false, Background = new SolidColorBrush(Color.FromArgb(250, 255, 0, 200)),
            WindowStartupLocation = WindowStartupLocation.Manual, Left = (screen.Left + screen.Width * 0.3) / dpi,
            Top = (screen.Top + screen.Height * 0.3) / dpi, Width = screen.Width * 0.4 / dpi, Height = screen.Height * 0.4 / dpi };
        try
        {
            layered.Show();
            await Task.Delay(400);
            var after = (await desktop.Screenshot()).Pixels;
            var diff = PixelDiff.Compute(before, after, region: new CGRect(0.35, 0.35, 0.3, 0.3));
            Checks.Check(diff.RegionRatio > 0.5, $"A layered window shows in the model's picture and counts as a change ({diff.RegionRatio:P0} of its area)");
        }
        finally { layered.Close(); }
    }

    [Check]
    static async Task DriverReadsTheLiveDesktop()
    {
        var driver = new LiveDesktopDriver();
        var screen = Forms.Screen.PrimaryScreen!.Bounds;
        uint id = LiveDesktopDriver.DisplayID(screen);
        var bounds = new CGRect(screen.X, screen.Y, screen.Width, screen.Height);
        Checks.Check(id != 0 && id == SystemDisplays.Host(screen).Id && driver.DisplayBounds(id) == bounds && driver.DisplayBounds(0).IsNull,
            "A display is found again by its identifier and bounds");
        var desktop = new Desktop { Screen = screen };
        Checks.Check(desktop.Id == id && desktop.Bounds == bounds && desktop.Fork().Bounds == bounds &&
            desktop.GlobalPoint(new(1, 1)) == new CGPoint(screen.Right - 1, screen.Bottom - 1) &&
            desktop.GlobalPoint(new(0, 0)) == new CGPoint(screen.Left, screen.Top),
            "Choosing a screen sets the bounds that input is checked against");
        Checks.Check(driver.CurrentPointerLocation() is CGPoint pointer &&
            pointer == new CGPoint(Forms.Cursor.Position.X, Forms.Cursor.Position.Y), "Pointer location matches Windows");
        if (!driver.IsScreenCaptureAuthorized()) { Skip("The desktop is locked, so nothing can be captured"); return; }
        var frame = await desktop.Screenshot(Within(15));
        using var decoded = Drawing.Image.FromStream(new MemoryStream(frame.Jpeg));
        Checks.Check(frame.Jpeg[0] == 0xFF && frame.Jpeg[1] == 0xD8 && frame.Pixels.Length == 128 * 80 &&
            Math.Max(decoded.Width, decoded.Height) == Math.Min(1600, Math.Max(screen.Width, screen.Height)),
            "A screenshot is a JPEG of at most 1600 pixels with a 128 by 80 sample");
        try { await driver.CaptureScreen(id, bounds with { Width = bounds.Width + 1 }, Within(15)); }
        catch (UserIssue e) when (e.Message.StartsWith("Display changed"))
        {
            Checks.Check(true, "A display with other bounds than observed is not captured");
            return;
        }
        throw new Exception("Captured a display whose bounds changed");
    }

    [Check]
    static async Task ObservationSeesAChangeAStallAndAClosedWindow()
    {
        var front = GetForegroundWindow();
        bool closed = false;
        var window = new Window { Width = 420, Height = 320, Topmost = true, Background = Brushes.White,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Title = "Airglide observation check" };
        window.Closed += (_, _) => closed = true;
        window.Show();
        window.Activate();
        try
        {
            var driver = new LiveDesktopDriver();
            if (!await Until(() => driver.FrontmostPID() == self, 2000)) { Skip("Windows did not bring the fixture forward"); return; }
            await Task.Delay(300);
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            var desktop = new Desktop { Screen = Forms.Screen.FromHandle(handle).Bounds };
            Checks.Check(driver.HasVisibleWindow(self, handle, desktop.Bounds) && !driver.HasVisibleWindow(self, 1, desktop.Bounds) &&
                !driver.HasVisibleWindow(self, handle, new CGRect(desktop.Bounds.MaxX + 10, 0, 10, 10)),
                "A window is visible only by its own handle and on its own display");
            var baseline = (await desktop.Screenshot(Within(15))).Pixels;

            var strict = new ObservationPolicy(TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(40), 12, 0.9, null, 2, false, handle);
            var clock = Stopwatch.StartNew();
            var stalled = await desktop.ObserveChange(baseline, self, strict, token: Within(15));
            Checks.Check(stalled.Outcome == ObservationOutcome.Stalled && !stalled.Changed && stalled.Samples >= 1 &&
                stalled.TargetWindowPresent && stalled.Elapsed >= strict.Timeout && clock.Elapsed < TimeSpan.FromSeconds(5),
                $"An unchanged display stalls after a bounded wait ({stalled.Elapsed.TotalMilliseconds:F0} ms, {stalled.Samples} samples)");

            var middle = Center((FrameworkElement)window.Content ?? window);
            var focus = new CGPoint((middle.X - desktop.Bounds.MinX) / desktop.Bounds.Width, (middle.Y - desktop.Bounds.MinY) / desktop.Bounds.Height);
            var watch = (ObservationPolicy.Default with { Timeout = TimeSpan.FromSeconds(4) }).Focused(focus);
            Later(150, () => window.Background = Brushes.Black);
            var changed = await desktop.ObserveChange(baseline, self, watch, token: Within(15));
            Checks.Check(changed.Outcome == ObservationOutcome.Changed && changed.Changed && (changed.PixelDiff.RegionRatio ?? 0) >= 0.5 &&
                changed.Jpeg != null && changed.Elapsed < TimeSpan.FromSeconds(4),
                $"A repainted window is seen as a change ({changed.Elapsed.TotalMilliseconds:F0} ms)");

            Later(150, window.Close);
            Checks.Check(await desktop.WaitForWindowDisappearance(self, handle, TimeSpan.FromSeconds(4), token: Within(15)) &&
                !driver.HasVisibleWindow(self, handle, desktop.Bounds), "A closed window is seen to disappear");
        }
        finally
        {
            if (!closed) window.Close();
            if (front != 0) SetForegroundWindow(front);
        }
    }

    [Check]
    static async Task DriverSendsPointerAndKeysToAFixture()
    {
        var front = GetForegroundWindow();
        var cursor = Forms.Cursor.Position;
        int presses = 0, downs = 0, drags = 0, ups = 0;
        var button = Btn("Press", () => presses++);
        var box = new TextBox { Width = 260, Margin = new(8) };
        var lines = new StackPanel();
        for (int i = 0; i < 60; i++) lines.Children.Add(new TextBlock { Text = "Line " + i, Height = 20 });
        var list = new ScrollViewer { Height = 80, Content = lines, Margin = new(8) };
        var pad = new Border { Height = 70, Background = Brushes.LightGray, Margin = new(8) };
        pad.MouseLeftButtonDown += (_, _) => downs++;
        pad.MouseLeftButtonUp += (_, _) => ups++;
        pad.MouseMove += (_, e) => { if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed) drags++; };
        var stack = new StackPanel();
        foreach (UIElement item in new UIElement[] { button, box, list, pad }) stack.Children.Add(item);
        var window = new Window { Content = stack, Width = 420, Height = 400, Topmost = true, Background = Brushes.White,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Title = "Airglide input check" };
        window.Show();
        window.Activate();
        bool watchStarted = false;
        try
        {
            var driver = new LiveDesktopDriver();
            if (!await Until(() => driver.FrontmostPID() == self, 2000)) { Skip("Windows did not bring the fixture forward"); return; }
            await Task.Delay(300);
            bool watching = HumanInput.Start();
            watchStarted = true;
            var probe = LiveHumanInputProbe.Shared;
            long human = HumanInput.HumanEvents, own = HumanInput.OwnEvents;

            var target = Center(button);
            driver.PostMouseMove(target);
            Checks.Check(driver.CurrentPointerLocation() == target, "The pointer lands on the exact pixel");
            try
            {
                driver.VerifyHit(target, self);
                throw new Exception("Airglide accepted its own window as a target");
            }
            catch (UserIssue) { Checks.Check(true, "Airglide’s own windows are never a click target"); }
            try
            {
                driver.VerifyHit(target, 4);
                throw new Exception("A point in another app's window passed the hit check");
            }
            catch (UserIssue e) when (e.Message.Contains("outside the focused window"))
            { Checks.Check(true, "A point that belongs to another app fails the hit check"); }

            driver.PostMouseClick(target, PointerButton.Left, 1, KeyModifiers.None);
            if (!await Until(() => presses == 1, 2000)) throw new Exception("A sent click did not press the button");
            Checks.Check(true, "A sent click presses the button under it once");

            box.Focus();
            await Task.Delay(100);
            driver.PostKeyDown(0x41, KeyModifiers.None, Array.Empty<char>());
            driver.PostKeyUp(0x41, KeyModifiers.None, Array.Empty<char>());
            driver.PostKeyDown(0x41, KeyModifiers.Shift, Array.Empty<char>());
            driver.PostKeyUp(0x41, KeyModifiers.Shift, Array.Empty<char>());
            foreach (string element in new[] { "é", "苹", "😀" })
            {
                driver.PostKeyDown(0, KeyModifiers.None, element.ToCharArray());
                driver.PostKeyUp(0, KeyModifiers.None, element.ToCharArray());
            }
            if (!await Until(() => box.Text == "aAé苹😀", 2000)) throw new Exception("Typed keys arrived as “" + box.Text + "”");
            Checks.Check(GetAsyncKeyState(0x10) >= 0, "Keys, a held modifier and Unicode text arrive in order, and Shift is released");

            driver.PostScroll(Center(list), -240, 0);
            if (!await Until(() => list.VerticalOffset > 0, 2000)) throw new Exception("A sent wheel turn did not scroll the list");
            Checks.Check(true, "A wheel turn scrolls the list under the pointer");

            driver.PostMouseDown(Center(pad, 0.2), PointerButton.Left, KeyModifiers.None);
            foreach (double x in new[] { 0.4, 0.6, 0.8 })
            {
                await Task.Delay(30);
                driver.PostMouseDrag(Center(pad, x), PointerButton.Left);
            }
            await Task.Delay(30);
            driver.PostMouseUp(Center(pad, 0.8), PointerButton.Left, KeyModifiers.None);
            if (!await Until(() => ups == 1, 2000)) throw new Exception($"A drag arrived as {downs} presses, {drags} moves, {ups} releases");
            Checks.Check(downs == 1 && drags >= 2 && GetAsyncKeyState(0x01) >= 0, "A drag presses, moves and releases the button");

            if (!watching || !HumanInput.Running) Skip("This session does not allow watching the mouse and keyboard");
            else if (HumanInput.HumanEvents != human) Skip("Someone used the keyboard or mouse during the check");
            else
            {
                Checks.Check(HumanInput.OwnEvents >= own + 15, "Every key, click, wheel turn and move Airglide sent carried its tag");
                Checks.Check(probe.SecondsSinceLastHardwareInput() is not double age || age > 0.12,
                    "Input that Airglide sends is not taken for the person’s");
            }

            var monitor = new HumanTakeoverMonitor(probe);
            monitor.ResumeAssistantControl();
            var rest = Center(pad, 0.5);
            monitor.RecordSyntheticPointer(rest);
            driver.PostMouseMove(rest);
            Checks.Check(monitor.CheckTakeover(self, self) == null, "The pointer Airglide moved is still Airglide’s");
            driver.PostMouseMove(new(rest.X + 60, rest.Y));
            Checks.Check(monitor.CheckTakeover(self, self)?.Kind == HumanTakeoverKind.PointerMoved && monitor.IsHumanInControl,
                "A pointer that leaves the place Airglide put it means the person took over");

            var desktop = new Desktop { Screen = Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(window).Handle).Bounds };
            try
            {
                await desktop.Perform(new DesktopInput.Key("a"), self, token: Within(5));
                throw new Exception("Airglide sent input to itself");
            }
            catch (UserIssue e) when (e.Message.StartsWith("The active app or display changed"))
            { Checks.Check(box.Text == "aAé苹😀", "Airglide never sends input to its own windows"); }
        }
        finally
        {
            if (watchStarted) HumanInput.Stop();
            window.Close();
            SetCursorPos(cursor.X, cursor.Y);
            if (front != 0) SetForegroundWindow(front);
        }
    }

    static readonly string notepad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");

    /// Opens a classic Notepad in front, or returns nothing when this system cannot.
    internal static async Task<(Process App, nint Window)?> OpenNotepad(List<Process> started)
    {
        if (!File.Exists(notepad)) return null;
        var app = Process.Start(new ProcessStartInfo(notepad) { UseShellExecute = false });
        if (app == null) return null;
        started.Add(app);
        nint window = 0;
        bool ready = await Until(() =>
        {
            if (app.HasExited) return true;
            app.Refresh();
            window = app.MainWindowHandle;
            return window != 0;
        }, 8000);
        if (!ready || window == 0 || FindWindowExW(window, 0, "Edit", null) == 0) return null;
        SetForegroundWindow(window);
        if (!await Until(() => GetForegroundWindow() == window, 3000)) return null;
        await Task.Delay(300);
        return (app, window);
    }

    internal static string NotepadText(nint window)
    {
        nint field = FindWindowExW(window, 0, "Edit", null);
        var text = new StringBuilder(512);
        if (field != 0) SendMessageTimeoutW(field, 0x000D, text.Capacity, text, 0x0002, 1000, out _);
        return text.ToString();
    }

    internal static void CloseNotepads(List<Process> started)
    {
        foreach (var app in started)
        {
            try { if (!app.HasExited) app.Kill(); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            app.Dispose();
        }
    }

    [Check]
    static async Task InputReachesAnotherAppOnceAndIsObserved()
    {
        var front = GetForegroundWindow();
        var cursor = Forms.Cursor.Position;
        var started = new List<Process>();
        Task<(Process App, nint Window)?> Open() => OpenNotepad(started);
        static string Text(nint window) => NotepadText(window);

        try
        {
            if (await Open() is not var (first, firstWindow)) { Skip("No classic Notepad opened a window in front"); return; }
            var desktop = new Desktop { Screen = Forms.Screen.FromHandle(firstWindow).Bounds };
            var tracker = new ActionLatencyTracker();
            var close = await desktop.ExecuteAndObserve(new DesktopInput.Key("f4", KeyModifiers.Alt), first.Id,
                baseline: Array.Empty<byte>(), policy: ObservationPolicy.WindowClose(firstWindow, TimeSpan.FromSeconds(5)),
                tracker: tracker, token: Within(20));
            Checks.Check(close.Observation.Outcome == ObservationOutcome.WindowClosed && close.Attempts == 1 &&
                !close.Observation.TargetWindowPresent && close.Metrics is { VerifiedActionCount: 1, DispatchedActionCount: 1 },
                "Alt+F4 is sent once and the window is seen to close · " + close.Metrics?.Summary);
            try
            {
                await desktop.Perform(new DesktopInput.Key("left"), first.Id, token: Within(5));
                throw new Exception("A closed window accepted input");
            }
            catch (UserIssue e) when (e.Message.StartsWith("The active app or display changed"))
            { Checks.Check(true, "A closed window takes no further input"); }

            if (await Open() is not var (second, window)) { Skip("Notepad did not open a second window in front"); return; }
            await desktop.Perform(new DesktopInput.Type("Airglide ✓"), second.Id, token: Within(10));
            if (!await Until(() => Text(window) == "Airglide ✓", 2000)) throw new Exception("Inserted text arrived as “" + Text(window) + "”");
            Checks.Check(true, "Text is inserted into the focused field of another app in one step");
            await desktop.Perform(new DesktopInput.Key("a", KeyModifiers.None, 3), second.Id, token: Within(10));
            if (!await Until(() => Text(window) == "Airglide ✓aaa", 2000)) throw new Exception("Repeated keys arrived as “" + Text(window) + "”");
            Checks.Check(true, "A repeated key arrives the stated number of times");
            await desktop.Perform(new DesktopInput.Key("a", KeyModifiers.Ctrl), second.Id, token: Within(10));
            await Task.Delay(100);
            await desktop.Perform(new DesktopInput.Type("Done"), second.Id, token: Within(10));
            if (!await Until(() => Text(window) == "Done", 2000)) throw new Exception("Replacing the selection left “" + Text(window) + "”");
            Checks.Check(true, "Ctrl+A then text replaces what was selected");

            var baseline = (await desktop.Screenshot(Within(15))).Pixels;
            var quiet = await desktop.ExecuteAndObserve(new DesktopInput.Key("end"), second.Id, baseline: baseline,
                policy: new ObservationPolicy(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(40), 12, 0.9, null, 2, false, window),
                retry: ExecutionRetryPolicy.Safe(3), token: Within(20));
            Checks.Check(quiet.Observation.Outcome == ObservationOutcome.Stalled && quiet.Attempts == 1 && Text(window) == "Done",
                "An input with no visible effect is sent once, reported as stalled and not repeated");

            second.Kill();
            Checks.Check(await desktop.WaitForWindowDisappearance(second.Id, window, TimeSpan.FromSeconds(5), token: Within(15)),
                "The window of an app that ended is seen to disappear");
        }
        finally
        {
            CloseNotepads(started);
            SetCursorPos(cursor.X, cursor.Y);
            if (front != 0) SetForegroundWindow(front);
        }
    }

    [Check]
    static void TheTrayMenuChoosesTheActionPace()
    {
        var saved = ActionPace.Current;
        try
        {
            ActionPace.Current = ActionPace.Normal;
            var menu = Desktop.PaceMenu();
            var choices = menu.DropDownItems.Cast<Forms.ToolStripMenuItem>().ToList();
            Checks.Check(menu.Text == "Action pace" && choices.Select(choice => choice.Text).SequenceEqual(ActionPace.AllCases.Select(pace => pace.RawValue)) &&
                choices.Single(choice => choice.Checked).Text == "Standard", "The pace menu lists every pace and marks the saved one");
            choices[2].PerformClick();
            Checks.Check(ActionPace.Current == ActionPace.Guided && choices.Single(choice => choice.Checked) == choices[2] &&
                new UserDefaults(Path.Combine(AppPaths.Data, "defaults.json")).String("actionPace") == "Slow · follow pointer",
                "Choosing a pace saves it for the next desktop input");
        }
        finally { ActionPace.Current = saved; }
    }

    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint FindWindowExW(nint parent, nint after, string? kind, string? title);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint SendMessageTimeoutW(nint window, uint message, nint w, StringBuilder l, uint flags, uint timeout, out nint result);
}
#endif
