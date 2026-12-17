using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Shapes;
using Drawing = System.Drawing;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace Airglide;

sealed partial class Desktop
{
    // The display this Airglide works on, in the pixels Windows reports. Setting it also sets
    // the identifier and bounds that input and observation are checked against.
    Drawing.Rectangle screen;
    public Drawing.Rectangle Screen
    {
        get => screen;
        set
        {
            screen = value;
            Id = LiveDesktopDriver.DisplayID(value);
            Bounds = Frame = new CGRect(value.X,value.Y,value.Width,value.Height);
        }
    }
    static HumanTakeoverMonitor? takeover;
    /// Yields the desktop when the person takes the mouse or keyboard. One for the whole Windows session.
    public static HumanTakeoverMonitor Takeover { get => takeover ??= new(); set => takeover = value; }
    /// The one input lane of the Windows session: physical input and the screen revision.
    /// Targets and pointer windows belong to one Airglide.
    public static readonly WorkLane Lane = new();
    static int revision => Lane.Revision;
    nint previous;
    Target? lastActive;
    public Desktop Fork() => new() { Screen=Screen,previous=previous,lastActive=lastActive };
    // The last window of another app that was in front, seen by any bar.
    static nint lastExternal;

    /// Records a window of another app that came to the front.
    public static void NoteForeground(nint window)
    {
        if (window != 0 && Pid(window) != Environment.ProcessId) lastExternal = window;
    }

    public void Remember(nint window = 0)
    {
        if (window == 0) window = GetForegroundWindow();
        if (window == 0 || Pid(window) == Environment.ProcessId) return;
        lastExternal = window;
        if (previous != window) lastActive = null;
        previous = window;
        if (window == GetForegroundWindow()) lastActive = Target.Read(window,Screen,revision);
    }

    public static (string jpeg,byte[] sample) Capture(Drawing.Rectangle screen)
    {
        var (jpeg,pixels) = LiveDesktopDriver.Capture(screen);
        return (Convert.ToBase64String(jpeg),pixels);
    }

    /// The tray submenu that chooses how quickly approved input follows the pointer.
    public static Forms.ToolStripMenuItem PaceMenu()
    {
        var menu = new Forms.ToolStripMenuItem("Action pace");
        foreach (var option in ActionPace.AllCases)
        {
            var choice = new Forms.ToolStripMenuItem(option.RawValue) { Checked=option==ActionPace.Current,
                ToolTipText="Applies to the next desktop input. Model response time depends on the provider." };
            choice.Click += (_,_) =>
            {
                ActionPace.Current = option;
                foreach (Forms.ToolStripMenuItem entry in menu.DropDownItems) entry.Checked = entry==choice;
            };
            menu.DropDownItems.Add(choice);
        }
        return menu;
    }

    public Task Exclusive(Func<Task> op,CancellationToken token) => Lane.Run(async () =>
    {
        try { await op(); }
        finally { Lane.DidChangeDesktop(); }
    },token);

    internal record Target(nint Window,int Process,nint Focus,Bounds Rect,Drawing.Rectangle Display,int Revision,int Scale=0)
    {
        // Inactive threads may have no focus HWND. Never substitute a cached control
        // once the target is active, especially during the final check before Send.
        public Target WithBackgroundFocus(Target? active)
        {
            if (Focus != 0 || active == null || active.Window != Window || active.Process != Process)
                return this;
            return this with { Focus = active.Focus };
        }

        public static Target Read(nint window,Drawing.Rectangle display,int revision)
        {
            var gui = new Gui { Size=Marshal.SizeOf<Gui>() };
            uint thread=GetWindowThreadProcessId(window,out int pid);
            if (thread!=0) GetGUIThreadInfo(thread,ref gui);
            GetWindowRect(window,out var rect);
            // The scale the window is drawn at. A change means its observed positions are stale.
            return new(window,pid,gui.Focus,rect,display,revision,GetDpiForWindow(window));
        }
    }

    Target ReadTarget()
    {
        var current = Target.Read(previous,Screen,revision);
        return GetForegroundWindow() == previous ? current : current.WithBackgroundFocus(lastActive);
    }

    [StructLayout(LayoutKind.Sequential)] struct Gui { public int Size,Flags; public nint Active,Focus,Capture,Menu,Move,Caret; public Bounds Rect; }
    static int Pid(nint window) { GetWindowThreadProcessId(window,out int pid); return pid; }

    // Airglide's own bars, pointer, overlays and settings. They are left out of the screenshots Airglide takes itself,
    // only while it takes them, so the person's own screenshots and recordings still show them.
    static readonly HashSet<nint> own = new();
    static int copying;

    /// With --recordable nothing is left out, not even from Airglide's own screenshots. Checks switch it.
    public static bool Recordable { get; internal set; } = Environment.GetCommandLineArgs().Contains("--recordable");

    /// Leaves a window of Airglide's out of the screenshots Airglide takes. Other apps still capture it.
    public static void Exclude(nint window)
    {
        lock (own)
        {
            own.Add(window);
            if (copying > 0) SetWindowDisplayAffinity(window,0x11);
        }
    }

    /// True for a window that Airglide's own screenshots leave out.
    internal static bool LeftOut(nint window) { lock (own) return own.Contains(window); }

    /// Copies the screen with Airglide's own windows left out of that copy only. The windows are changed on the
    /// interface thread, which owns them, and copies that overlap put them back once the last one is done.
    public static async Task<T> WithoutOwnWindows<T>(Func<T> copy, CancellationToken token = default)
    {
        bool counted = await OnInterface(() =>
        {
            if (Recordable) return false;
            lock (own)
            {
                own.RemoveWhere(window => !IsWindow(window));
                if (copying++ == 0) foreach (nint window in own) SetWindowDisplayAffinity(window,0x11);
                return true;
            }
        });
        try
        {
            return await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                // The next frame Windows composes is the first without them.
                if (counted) DwmFlush();
                return copy();
            },token);
        }
        finally
        {
            if (counted) await OnInterface(() =>
            {
                lock (own) if (--copying == 0) foreach (nint window in own) SetWindowDisplayAffinity(window,0);
                return true;
            });
        }
    }

    static async Task<T> OnInterface<T>(Func<T> work)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) return work();
        return await dispatcher.InvokeAsync(work);
    }

    [DllImport("user32")] static extern bool SetWindowDisplayAffinity(nint window,uint affinity);
    [DllImport("dwmapi")] static extern int DwmFlush();
    [DllImport("user32")] static extern int GetWindowLong(nint window,int index);
    [DllImport("user32")] static extern int SetWindowLong(nint window,int index,int value);
    [DllImport("user32")] static extern bool IsIconic(nint handle);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern bool SetForegroundWindow(nint handle);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint handle,out int process);
    [DllImport("user32")] static extern bool GetGUIThreadInfo(uint id,ref Gui gui);
    [DllImport("user32")] static extern bool GetWindowRect(nint handle,out Bounds rect);
    [DllImport("user32")] static extern nint WindowFromPoint(Drawing.Point point);
    [DllImport("user32")] static extern nint GetAncestor(nint handle,int mode);
    [DllImport("user32")] static extern int GetDpiForWindow(nint handle);
    [DllImport("user32")] static extern bool ClientToScreen(nint handle,ref Drawing.Point point);

}

/// The edges of a window in the pixels Windows reports.
[StructLayout(LayoutKind.Sequential)] struct Bounds { public int L,T,R,B; }
