using System.Runtime.InteropServices;
using System.Windows.Interop;
using Drawing=System.Drawing;

namespace Airglide;

sealed partial class Desktop
{
#if DEBUG
    public static nint Foreground() => GetForegroundWindow();
#endif
    internal static void NoActivate(nint handle) => SetWindowLong(handle,-20,GetWindowLong(handle,-20)|0x08000000|0x80);
    // Gives the keyboard to the window FrontWindow reads as the target: the last app in front, which Windows reports
    // even when a click on the bar gives no window being deactivated, before the one this bar remembered.
    public void ReleaseBar()
    {
        if (Pid(GetForegroundWindow())!=Environment.ProcessId) return;
        nint before=FrontWindow;
        if (before==0 || Pid(before)==Environment.ProcessId || IsIconic(before)) return;
        Takeover.RecordOwnActivation();
        SetForegroundWindow(before);
    }

    /// Gives the keyboard back to a window of the process a request was read for when Airglide's own window has it,
    /// then waits up to a second until Windows has that window in front with a focused control. Another app in
    /// front is left alone: the checks that follow refuse it. False when the window could not be brought back.
    public async Task<bool> Refocus(nint window,int pid,CancellationToken token)
    {
        nint front=GetForegroundWindow();
        if (window==0 || front==window) return true;
        if (front!=0 && Pid(front)!=Environment.ProcessId) return true;
        if (!IsWindow(window) || !IsWindowVisible(window) || IsIconic(window) || Pid(window)!=pid) return false;
        Takeover.RecordOwnActivation();
        LiveDesktopDriver.Foreground(window);
        var clock=Stopwatch.StartNew();
        long reached=-1, asked=0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            front=GetForegroundWindow();
            if (front==window)
            {
                if (reached<0) reached=clock.ElapsedMilliseconds;
                // An app puts the keyboard back in its own field a moment after it is activated.
                if (Focused(window)!=0 || clock.ElapsedMilliseconds-reached>=300) return true;
            }
            else
            {
                reached=-1;
                // Asked again while Airglide still has the keyboard, in case Windows was mid-way through another change.
                if ((front==0 || Pid(front)==Environment.ProcessId) && clock.ElapsedMilliseconds-asked>=100)
                {
                    asked=clock.ElapsedMilliseconds;
                    LiveDesktopDriver.Foreground(window);
                }
            }
            if (clock.ElapsedMilliseconds>=1000) return front==window;
            await Task.Delay(5,token);
        }
    }

    static nint Focused(nint window)
    {
        var gui=new Gui { Size=Marshal.SizeOf<Gui>() };
        uint thread=GetWindowThreadProcessId(window,out _);
        return thread!=0 && GetGUIThreadInfo(thread,ref gui) ? gui.Focus : 0;
    }

    record AppWindow(nint Handle,string Name,bool Minimized,Bounds Rect);
    delegate bool Visit(nint hwnd,nint arg);
    [DllImport("user32")] static extern bool EnumWindows(Visit visit,nint arg);
    [DllImport("user32")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] static extern bool ShowWindowAsync(nint hwnd,int command);
    [DllImport("user32")] static extern int GetWindowTextLengthW(nint hwnd);
    static List<AppWindow> Windows()
    {
        List<AppWindow> list=new();
        EnumWindows((hwnd,_)=>
        {
            if (!IsWindowVisible(hwnd) || GetWindowTextLengthW(hwnd)==0 || !GetWindowRect(hwnd,out var rect)) return true;
            int pid=Pid(hwnd);
            if (pid==0 || pid==Environment.ProcessId) return true;
            try
            {
                using var app=Process.GetProcessById(pid);
                list.Add(new(hwnd,app.ProcessName,IsIconic(hwnd),rect));
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return true;
        },0);
        return list;
    }
    /// The window the next step is aimed at: the one in front, or the one that was in front
    /// before the bar took the keyboard.
    internal nint FrontWindow
    {
        get
        {
            nint front = GetForegroundWindow();
            if (Pid(front) != Environment.ProcessId) return front;
            // While Airglide has the keyboard, the target is the app that had it before. Any of Airglide's
            // windows may have taken it, such as another assistant's bar when its review is allowed, so the
            // last app in front counts before the one this bar remembered when it last took the keyboard.
            nint before = lastExternal != 0 && IsWindow(lastExternal) ? lastExternal : previous;
            return before != 0 && IsWindow(before) ? before : front;
        }
    }
    /// This display in the coordinates windows are measured in.
    internal CGRect DisplayBounds => new(Screen.X, Screen.Y, Screen.Width, Screen.Height);

    string Summary() => new Workspace(this).Summary + " Reuse open apps. Avoid repeating failed steps.";

    // The apps named by recent prompts, by the process name callers compare against.
    static readonly Dictionary<string, AppTarget> named = new(StringComparer.OrdinalIgnoreCase);

    /// The process name of the app a prompt asks to open, or nothing when the prompt is
    /// not a plain request for one installed app.
    public static string? App(string prompt)
    {
        if (AppTarget.Resolve(prompt) is not { } target) return null;
        string key = target.ProcessName;
        named[key] = target;
        return key;
    }

    public Task<Result> OpenApp(string app, CancellationToken token) =>
        OpenApp(named.GetValueOrDefault(app) ?? AppTarget.ResolveOrFail("open " + app)
            ?? throw new UserIssue($"Couldn’t find an installed app named “{app}”."), token);

    /// Brings an app to the front of this display and marks its window. Started is called once Windows
    /// has started the app or found it running.
    public async Task<Result> OpenApp(AppTarget target, CancellationToken token, Action? started = null)
    {
        string message = "";
        await Exclusive(async () =>
        {
            // The bar keeps the foreground until the app takes it: Windows only lets the
            // foreground process hand the foreground to the window it opens.
            // The launch and the wait for its window run off the interface thread, so nothing Windows, the app
            // or a first look-up takes can hold the interface: the app index, activation, UI Automation.
            var bounds = DisplayBounds;
            var outcome = await Task.Run(() => AppLaunchCoordinator.Shared.Open(target.Canonical(), bounds, null, null,
                new LiveWorkspaceDriver { Started = started }, token), token);
            if (outcome.Content is WindowContentState.ExistingTabMismatch mismatch)
                throw new UserIssue($"{target.Name} is open to “{mismatch.ActualTitle}” instead of “{mismatch.ExpectedTitle}”.");
            if (outcome.Content is WindowContentState.Usable usable)
            {
                Remember(usable.Window.Id);
                MarkWindow(usable.Window.Id);
            }
            message = (outcome.ReusedProcess ? "Switched to " : "Opened ") + target.Name;
        }, token);
        return new(message);
    }
}

sealed partial class Workspace
{
    /// Reads the desktop as one Airglide window sees it. While the bar has the keyboard,
    /// the app in front is the one that was in front before.
    public Workspace(Desktop display) : this(Read(display.DisplayBounds, display.FrontWindow)) { }

    public Workspace(CGRect bounds) : this(Read(bounds, AppWindows.Foreground)) { }

    Workspace((int Front, string Name, string? Bundle, List<AppWindowState> Windows, string Summary, nint Window) state)
        : this(state.Front, state.Name, state.Bundle, state.Windows, state.Summary) { Window = state.Window; }

    public bool Matches(Workspace other, Step step, Desktop display) => Matches(other, step, display.DisplayBounds);

    static (int, string, string?, List<AppWindowState>, string, nint) Read(CGRect bounds, nint front)
    {
        int pid = AppWindows.OwnerPid(front);
        string identity = front == 0 ? "" : ShellAppIndex.WindowIdentity(front, pid);
        string name = front == 0 ? "unknown" : ShellAppIndex.DisplayName(pid, identity);
        var all = AppWindows.All();
        var visible = all.Where(w => !w.Minimized && w.Bounds.Width > 0 && w.Bounds.Height > 0 && w.Bounds.Intersects(bounds))
            .Select(w => new AppWindowState(w.Pid, w.Handle, w.Bounds, w.Title)).ToList();
        var names = new Dictionary<int, string>();
        foreach (var window in all)
            if (!names.ContainsKey(window.Pid))
                names[window.Pid] = ShellAppIndex.DisplayName(window.Pid, ShellAppIndex.WindowIdentity(window.Handle, window.Pid));
        return (pid, name.Length > 0 ? name : "unknown", identity.Length > 0 ? identity : null, visible,
            Describe(name, identity.Length > 0 ? identity : null, visible, names, bounds), front);
    }
}

sealed partial record AppTarget
{
    // Process names of packaged apps, where the identity does not carry one.
    static readonly Dictionary<string, string> packagedProcesses = new(StringComparer.Ordinal)
    {
        ["calc.exe"] = "CalculatorApp", ["microsoft.windowsterminal_8wekyb3d8bbwe!app"] = "WindowsTerminal",
        [AppIdentity.Settings] = "SystemSettings"
    };

    /// The same target under the identity the catalog uses on this computer, with what
    /// to launch filled in. A target made from a known identity such as calc.exe becomes
    /// the installed Calculator.
    public AppTarget Canonical()
    {
        string bundle = ShellAppIndex.Canonical(Bundle);
        return this with { Bundle = bundle, Url = Url ?? ShellAppIndex.Entry(bundle)?.Url };
    }

    /// The name of the process this app runs as, the way Process.ProcessName reports it.
    public string ProcessName
    {
        get
        {
            string fallback;
            if (AppIdentity.IsShortcut(Bundle)) fallback = Name;
            else if (!AppIdentity.IsPackaged(Bundle)) fallback = AppIdentity.Stem(Bundle);
            else
            {
                string family = AppIdentity.Family(Bundle);
                fallback = packagedProcesses.GetValueOrDefault(family) ??
                    (family.EndsWith(".exe", StringComparison.Ordinal) ? family[..^4] : Name);
            }
            if (new LiveWorkspaceDriver().RunningApps(Bundle).FirstOrDefault() is not { } running) return fallback;
            string actual = Path.GetFileNameWithoutExtension(AppWindows.ProcessPath(running.Pid));
            return actual.Length == 0 || string.Equals(actual, fallback, StringComparison.OrdinalIgnoreCase) ? fallback : actual;
        }
    }

    /// Brings the app to the front of a display and returns its running process.
    public async Task<RunningAppHandle> Open(Desktop display, CancellationToken token = default)
    {
        var outcome = await OpenWithOutcome(display, token: token);
        var running = new LiveWorkspaceDriver().RunningApps(outcome.Target.Bundle);
        return running.FirstOrDefault(app => app.Pid == outcome.Handle.Pid) ?? running.FirstOrDefault(app => app.IsActive)
            ?? running.FirstOrDefault() ?? throw new UserIssue($"Couldn’t locate running instance of {Name}.");
    }

    public Task<AppLaunchOutcome> OpenWithOutcome(Desktop display, string? prompt = null, AppLaunchPolicy? policy = null,
        CancellationToken token = default) =>
        AppLaunchCoordinator.Shared.Open(Canonical(), display.DisplayBounds, prompt, policy, new LiveWorkspaceDriver(), token);

    public WindowContentState VerifyDestination(Desktop display, string? expectedTitle = null, double minimumWindowSize = 40)
    {
        var target = Canonical();
        var driver = new LiveWorkspaceDriver();
        var workspace = driver.Snapshot(display.DisplayBounds);
        var running = driver.RunningApps(target.Bundle);
        var handle = running.FirstOrDefault(app => app.IsActive) ?? running.FirstOrDefault()
            ?? new RunningAppHandle(workspace.Front, workspace.FrontBundle ?? "", workspace.FrontName,
                IsActive: false, IsHidden: false, IsFinishedLaunching: false);
        return driver.InspectContent(target, handle, workspace, minimumWindowSize, expectedTitle);
    }
}
