using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Microsoft.Win32;

namespace Airglide;

/// The top-level windows people think of as apps, front to back, with the process that
/// really owns each one. A packaged app draws inside a frame window that belongs to the
/// system's frame host, so the owner is looked up through the frame.
static class AppWindows
{
    internal readonly record struct Top(nint Handle, int Pid, string Title, CGRect Bounds, bool Minimized, string Class);

    const string FrameClass = "ApplicationFrameWindow", CoreClass = "Windows.UI.Core.CoreWindow";
    static readonly HashSet<string> shellClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", CoreClass
    };

    public static nint Foreground => GetForegroundWindow();
    public static bool IsMinimized(nint window) => IsIconic(window);
    public static bool IsHung(nint window) => IsHungAppWindow(window);

    public static string Title(nint window)
    {
        int length = GetWindowTextLengthW(window);
        if (length <= 0) return "";
        var text = new StringBuilder(length + 1);
        GetWindowTextW(window, text, text.Capacity);
        return text.ToString().Trim();
    }

    public static string ClassName(nint window)
    {
        var text = new StringBuilder(256);
        return GetClassNameW(window, text, text.Capacity) > 0 ? text.ToString() : "";
    }

    /// The process that owns what a window shows.
    public static int OwnerPid(nint window)
    {
        if (window == 0) return -1;
        GetWindowThreadProcessId(window, out int pid);
        if (ClassName(window) != FrameClass) return pid;
        int hosted = 0;
        EnumChildWindows(window, (child, _) =>
        {
            if (ClassName(child) != CoreClass) return true;
            GetWindowThreadProcessId(child, out int owner);
            if (owner == 0 || owner == pid) return true;
            hosted = owner;
            return false;
        }, 0);
        if (hosted != 0) return hosted;
        // A frame without its content window, as while the app is minimized or starting:
        // the frame still names the app, so its process is found by that name.
        lock (framed)
        {
            if (framed.TryGetValue(window, out int known) && StartTime(known) != null) return known;
            framed.Remove(window);
            string id = FrameIdentity(window);
            if (id.Length == 0) return pid;
            foreach (int candidate in ProcessIds())
                if (string.Equals(ProcessIdentity(candidate), id, StringComparison.OrdinalIgnoreCase))
                    return framed[window] = candidate;
        }
        return pid;
    }
    static readonly Dictionary<nint, int> framed = new();

    /// Visible, titled app windows that are not cloaked, tool windows or part of the shell,
    /// front to back. Minimized windows are included and marked. Airglide's own are left out.
    public static List<Top> All()
    {
        var list = new List<Top>();
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window) || (GetWindowLongW(window, -20) & 0x80) != 0) return true;
            string title = Title(window);
            if (title.Length == 0) return true;
            string name = ClassName(window);
            if (shellClasses.Contains(name)) return true;
            if (DwmGetWindowAttribute(window, 14, out int cloaked, 4) == 0 && cloaked != 0) return true;
            int pid = OwnerPid(window);
            if (pid <= 0 || pid == Environment.ProcessId || !GetWindowRect(window, out var rect)) return true;
            list.Add(new(window, pid, title, new CGRect(rect.L, rect.T, rect.R - rect.L, rect.B - rect.T), IsIconic(window), name));
            return true;
        }, 0);
        return list;
    }

    /// The identity of the app behind a window before the catalog has its say: the
    /// AppUserModelID for a packaged app, otherwise the path of the executable.
    public static string RawIdentity(nint window, int pid)
    {
        if (ClassName(window) == FrameClass && FrameIdentity(window) is { Length: > 0 } frame) return frame;
        return ProcessIdentity(pid);
    }

    public static string ProcessIdentity(int pid)
    {
        if (pid <= 0) return "";
        nint process = OpenProcess(0x1000, false, pid);
        if (process == 0) return "";
        try
        {
            uint length = 0;
            if (GetApplicationUserModelId(process, ref length, null) == 122 && length > 0)
            {
                var id = new StringBuilder((int)length);
                if (GetApplicationUserModelId(process, ref length, id) == 0 && id.Length > 0) return id.ToString();
            }
            var path = new StringBuilder(1024);
            int size = path.Capacity;
            return QueryFullProcessImageNameW(process, 0, path, ref size) ? path.ToString(0, size) : "";
        }
        finally { CloseHandle(process); }
    }

    public static string ProcessPath(int pid)
    {
        nint process = pid <= 0 ? 0 : OpenProcess(0x1000, false, pid);
        if (process == 0) return "";
        try
        {
            var path = new StringBuilder(1024);
            int size = path.Capacity;
            return QueryFullProcessImageNameW(process, 0, path, ref size) ? path.ToString(0, size) : "";
        }
        finally { CloseHandle(process); }
    }

    public static DateTime? StartTime(int pid)
    {
        nint process = pid <= 0 ? 0 : OpenProcess(0x1000, false, pid);
        if (process == 0) return null;
        try { return GetProcessTimes(process, out long created, out _, out _, out _) ? DateTime.FromFileTimeUtc(created) : null; }
        finally { CloseHandle(process); }
    }

    /// True once the process has built its first window and is waiting for input.
    public static bool FinishedLaunching(int pid, bool hasWindow)
    {
        nint process = pid <= 0 ? 0 : OpenProcess(0x00100000 | 0x1000, false, pid);
        if (process == 0) return hasWindow;
        try
        {
            return WaitForInputIdle(process, 0) switch { 0 => true, 258 => false, _ => hasWindow };
        }
        finally { CloseHandle(process); }
    }

    public static List<int> ProcessIds()
    {
        var ids = new int[2048];
        if (!EnumProcesses(ids, ids.Length * sizeof(int), out int bytes)) return new();
        return ids.Take(bytes / sizeof(int)).Where(id => id > 4 && id != Environment.ProcessId).ToList();
    }

    public static void Restore(nint window) => ShowWindowAsync(window, 9);
    public static void Minimize(nint window) => ShowWindowAsync(window, 6);

    /// Brings a window to the front. Windows only lets the foreground process hand over the
    /// foreground, so when the plain request is refused this joins the input queue of the
    /// thread that has it. No keys or clicks are sent.
    public static bool Focus(nint window)
    {
        if (window == 0) return false;
        if (IsIconic(window)) ShowWindowAsync(window, 9);
        if (GetForegroundWindow() == window) return true;
        if (SetForegroundWindow(window) && GetForegroundWindow() == window) return true;
        uint current = GetCurrentThreadId();
        uint front = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        bool attached = front != 0 && front != current && AttachThreadInput(current, front, true);
        try
        {
            BringWindowToTop(window);
            bool accepted = SetForegroundWindow(window);
            return GetForegroundWindow() == window || accepted;
        }
        finally { if (attached) AttachThreadInput(current, front, false); }
    }

    static string FrameIdentity(nint window)
    {
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(window, ref iid, out var store) != 0 || store == null) return "";
        try
        {
            var key = new PropertyKey { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
            if (store.GetValue(ref key, out var value) != 0) return "";
            try { return value.Type == 31 && value.Pointer != 0 ? Marshal.PtrToStringUni(value.Pointer) ?? "" : ""; }
            finally { PropVariantClear(ref value); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    [StructLayout(LayoutKind.Sequential)] struct RectL { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid Format; public uint Id; }
    [StructLayout(LayoutKind.Sequential)] struct PropVariant { public ushort Type, R1, R2, R3; public nint Pointer; public nint Extra; }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }
    delegate bool Visit(nint window, nint arg);
    [DllImport("user32")] static extern bool EnumWindows(Visit visit, nint arg);
    [DllImport("user32")] static extern bool EnumChildWindows(nint parent, Visit visit, nint arg);
    [DllImport("user32")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] static extern bool IsIconic(nint window);
    [DllImport("user32")] static extern bool IsHungAppWindow(nint window);
    [DllImport("user32")] static extern int GetWindowTextLengthW(nint window);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(nint window, StringBuilder text, int count);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint window, StringBuilder text, int count);
    [DllImport("user32")] static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32")] static extern bool GetWindowRect(nint window, out RectL rect);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] static extern bool BringWindowToTop(nint window);
    [DllImport("user32")] static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32")] static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("user32")] static extern int WaitForInputIdle(nint process, int milliseconds);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32")] static extern nint OpenProcess(int access, bool inherit, int process);
    [DllImport("kernel32")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(nint process, int flags, StringBuilder path, ref int size);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern int GetApplicationUserModelId(nint process, ref uint length, StringBuilder? id);
    [DllImport("kernel32")] static extern bool GetProcessTimes(nint process, out long created, out long exited, out long kernel, out long user);
    [DllImport("psapi")] static extern bool EnumProcesses([Out] int[] ids, int bytes, out int needed);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("shell32")] static extern int SHGetPropertyStoreForWindow(nint window, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);
    [DllImport("ole32")] static extern int PropVariantClear(ref PropVariant value);
}

/// The index of apps on this computer: Start Menu shortcuts, the App Paths registry, the
/// packaged apps in the shell's AppsFolder, the known system apps, and whatever is running.
sealed class ShellAppIndex : AppIndex
{
    public static readonly ShellAppIndex Shared = new();

    /// What the last scan found, for the report of the desktop checks.
    public sealed record ScanReport(int Shortcuts, int Packaged, int AppPaths, int System, string Problems);
    public ScanReport LastScan { get; private set; } = new(0, 0, 0, 0, "not scanned");

    readonly object gate = new();
    IReadOnlyList<AppEntry>? scanned;
    Task<IReadOnlyList<AppEntry>>? scanning;
    // An app opens off the interface thread, so the identities found and adopted on the way are shared under this lock.
    static readonly object identities = new();
    static readonly Dictionary<string, string> adopted = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<nint, (int Pid, string Bundle)> adoptedWindows = new();
    static readonly Dictionary<string, string> descriptions = new(StringComparer.OrdinalIgnoreCase);

    // Reading the Start Menu takes a moment, so it starts as soon as the app does.
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register()
    {
        if (!OperatingSystem.IsWindows()) return;
        AppCatalog.Index ??= Shared;
        Shared.Begin();
    }
#pragma warning restore CA2255

    Task<IReadOnlyList<AppEntry>> Begin()
    {
        lock (gate)
        {
            if (scanning is { IsCompleted: false }) return scanning;
            var done = new TaskCompletionSource<IReadOnlyList<AppEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Shell links and shell folders are apartment objects, so the scan has its own thread.
            var thread = new Thread(() =>
            {
                IReadOnlyList<AppEntry> result;
                try { result = Scan(); }
                catch (Exception e) { result = SystemOnly(e.GetType().Name + ": " + e.Message); }
                lock (gate) scanned = result;
                done.TrySetResult(result);
            }) { IsBackground = true, Name = "Airglide app index" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return scanning = done.Task;
        }
    }

    /// The installed apps. The first call waits for the scan. Later calls answer at once
    /// with the last result and read the Start Menu again in the background.
    public IReadOnlyList<AppEntry> InstalledApps()
    {
        lock (gate)
        {
            if (scanned != null)
            {
                Begin();
                return scanned;
            }
        }
        var task = Begin();
        try { if (task.Wait(TimeSpan.FromSeconds(8))) return task.Result; }
        catch (AggregateException) { }
        return SystemOnly("The app scan took too long.");
    }

    public void Invalidate()
    {
        lock (gate) scanned = null;
    }

    public IReadOnlyList<AppEntry> RunningApps()
    {
        var entries = new List<AppEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var window in AppWindows.All())
        {
            string identity = WindowIdentity(window.Handle, window.Pid);
            if (identity.Length == 0 || !seen.Add(identity)) continue;
            string name = DisplayName(window.Pid, identity);
            if (name.Length > 0) entries.Add(new AppEntry(name, identity, isInstalled: true, isRunning: true, pid: window.Pid));
        }
        return entries;
    }

    // Identity

    static IReadOnlyList<AppEntry>? canonicalFor;
    static readonly Dictionary<(string, string?), string> canonical = new();

    /// The catalog's identity for a raw identity: see AppIdentity.Canonical.
    public static string Canonical(string identity, string? name = null)
    {
        if (identity.Length == 0) return "";
        var installed = AppCatalog.Installed();
        lock (identities)
        {
            if (!ReferenceEquals(installed, canonicalFor))
            {
                canonical.Clear();
                canonicalFor = installed;
            }
            if (!canonical.TryGetValue((identity, name), out var result))
                canonical[(identity, name)] = result = AppIdentity.Canonical(identity, installed, adopted, name);
            return result;
        }
    }

    public static string WindowIdentity(nint window, int pid)
    {
        (int Pid, string Bundle) kept;
        bool held;
        lock (identities) held = adoptedWindows.TryGetValue(window, out kept);
        if (held)
        {
            if (kept.Pid == pid && AppWindows.ClassName(window).Length > 0) return kept.Bundle;
            lock (identities) adoptedWindows.Remove(window);
        }
        string raw = AppWindows.RawIdentity(window, pid);
        return raw.Length == 0 ? "" : Canonical(raw, Description(AppWindows.ProcessPath(pid)));
    }

    public static string ProcessIdentity(int pid)
    {
        string raw = AppWindows.ProcessIdentity(pid);
        return raw.Length == 0 ? "" : Canonical(raw, Description(AppWindows.ProcessPath(pid)));
    }

    /// True when a window belongs to an app: by its identity in the catalog, or because the
    /// window was adopted for that app after a launch.
    public static bool WindowIs(nint window, int pid, string bundle)
    {
        if (window == 0 || bundle.Length == 0) return false;
        if (string.Equals(WindowIdentity(window, pid), bundle, StringComparison.OrdinalIgnoreCase)) return true;
        string raw = AppWindows.RawIdentity(window, pid);
        return raw.Length > 0 && string.Equals(Canonical(raw, Description(AppWindows.ProcessPath(pid))), bundle, StringComparison.OrdinalIgnoreCase);
    }

    /// After a launch, a process the catalog has never seen can turn out to be the app that
    /// was asked for. From then on it counts as that app.
    public static void Adopt(string identity, string bundle)
    {
        lock (identities)
        {
            adopted[identity] = bundle;
            canonical.Clear();
        }
    }
    public static void AdoptWindow(nint window, int pid, string bundle)
    {
        lock (identities) adoptedWindows[window] = (pid, bundle);
    }
    public static bool IsListed(string identity) =>
        AppCatalog.Installed().Any(entry => string.Equals(entry.Bundle, identity, StringComparison.OrdinalIgnoreCase));

    public static AppEntry? Entry(string bundle) =>
        AppCatalog.Installed().FirstOrDefault(entry => string.Equals(entry.Bundle, bundle, StringComparison.OrdinalIgnoreCase));

    /// The name people know a running app by: its catalog name, the description in its
    /// executable, or the name of the executable.
    public static string DisplayName(int pid, string identity)
    {
        if (Entry(identity) is { } entry) return entry.Name;
        string path = AppWindows.ProcessPath(pid);
        if (Description(path) is { Length: > 0 } description) return description;
        if (path.Length > 0) return Path.GetFileNameWithoutExtension(path);
        return AppIdentity.Stem(identity);
    }

    static string Description(string path)
    {
        if (path.Length == 0) return "";
        lock (descriptions)
        {
            if (descriptions.TryGetValue(path, out var known)) return known;
            string text = "";
            try { text = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() ?? ""; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
            if (text.Length > 48) text = "";
            return descriptions[path] = text;
        }
    }

    // Scan

    sealed class Found
    {
        public readonly List<AppEntry> Entries = new();
        readonly Dictionary<string, int> byBundle = new(StringComparer.OrdinalIgnoreCase);

        public bool Has(string bundle) => byBundle.ContainsKey(bundle);
        public bool HasFamily(string bundle) => Entries.Any(e => AppIdentity.Family(e.Bundle) == AppIdentity.Family(bundle));

        // The Start Menu folder a shortcut sits in, for telling apart shortcuts of one name.
        readonly Dictionary<string, string> folders = new(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> plainFolders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Programs", "Accessories", "Accessibility", "System Tools", "Administrative Tools", "Windows Accessories",
            "Windows System", "Windows Administrative Tools", "Windows Ease of Access", "Windows PowerShell", "Startup"
        };

        public void AddShortcut(string name, string bundle, Uri url, string folder, string alias)
        {
            if (!Has(bundle) && !plainFolders.Contains(folder)) folders[bundle] = folder;
            Add(name, bundle, url, alias);
        }

        public void Add(string name, string bundle, Uri? url, params string[] aliases)
        {
            name = name.Trim();
            if (name.Length == 0 || bundle.Length == 0) return;
            var extra = aliases.Where(alias => alias.Length > 0);
            if (byBundle.TryGetValue(bundle, out int at))
            {
                var existing = Entries[at];
                Entries[at] = new AppEntry(existing.Name, existing.Bundle, existing.Url ?? url,
                    Names(existing.Name, existing.Aliases.Append(name).Concat(extra)));
                return;
            }
            byBundle[bundle] = Entries.Count;
            Entries.Add(new AppEntry(name, bundle, url, Names(name, extra)));
        }

        static string[] Names(string name, IEnumerable<string> aliases) =>
            aliases.Where(alias => !string.Equals(alias, name, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        /// A system app can be listed twice, as its classic executable and as its package.
        /// The package is the one Windows opens, so it stays and takes the other's names.
        public List<AppEntry> Merged()
        {
            // Two apps can carry one name, such as an app's own "Settings" shortcut beside
            // Windows Settings. The one in an app's Start Menu folder takes the folder's name.
            foreach (var group in Entries.GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList())
                foreach (var entry in group)
                {
                    if (!folders.TryGetValue(entry.Bundle, out var folder) || folder.Length == 0 ||
                        entry.Name.Contains(folder, StringComparison.OrdinalIgnoreCase)) continue;
                    Entries[Entries.IndexOf(entry)] = new AppEntry($"{folder} {entry.Name}", entry.Bundle, entry.Url,
                        Names("", entry.Aliases.Append(entry.Name)));
                }
            var result = new List<AppEntry>();
            foreach (var group in Entries.GroupBy(e => (AppIdentity.Family(e.Bundle), e.Name.ToLowerInvariant())))
            {
                var packaged = group.FirstOrDefault(e => AppIdentity.IsPackaged(e.Bundle));
                var classic = group.Where(e => !AppIdentity.IsPackaged(e.Bundle)).ToList();
                if (packaged == null || classic.Count == 0) { result.AddRange(group); continue; }
                result.Add(new AppEntry(packaged.Name, packaged.Bundle, packaged.Url,
                    Names(packaged.Name, packaged.Aliases.Concat(classic.SelectMany(e => e.Aliases)))));
                result.AddRange(group.Where(e => e != packaged && AppIdentity.IsPackaged(e.Bundle)));
            }
            return result;
        }
    }

    IReadOnlyList<AppEntry> Scan()
    {
        var found = new Found();
        var problems = new List<string>();
        int shortcuts = Guarded(() => Shortcuts(found), problems, "Start Menu");
        int packaged = Guarded(() => Packaged(found), problems, "AppsFolder");
        int appPaths = Guarded(() => AppPaths(found), problems, "App Paths");
        int system = Guarded(() => SystemApps(found), problems, "system apps");
        LastScan = new(shortcuts, packaged, appPaths, system, string.Join("; ", problems));
        return found.Merged();
    }

    IReadOnlyList<AppEntry> SystemOnly(string problem)
    {
        var found = new Found();
        int system = Guarded(() => SystemApps(found), new(), "system apps");
        LastScan = new(0, 0, 0, system, problem);
        return found.Entries;
    }

    static int Guarded(Func<int> source, List<string> problems, string name)
    {
        try { return source(); }
        catch (Exception e) { problems.Add($"{name}: {e.GetType().Name} {e.Message}"); return 0; }
    }

    static int Shortcuts(Found found)
    {
        int count = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var folder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
        {
            string root = Environment.GetFolderPath(folder);
            if (root.Length == 0 || !Directory.Exists(root)) continue;
            foreach (string link in Directory.EnumerateFiles(root, "*.lnk", options))
            {
                var (target, arguments) = Shortcut.Read(link);
                if (target.Length == 0 || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(target)) continue;
                string name = Path.GetFileNameWithoutExtension(link);
                string stem = Path.GetFileNameWithoutExtension(target);
                if (name.StartsWith("Uninstall", StringComparison.OrdinalIgnoreCase) ||
                    stem.StartsWith("unins", StringComparison.OrdinalIgnoreCase)) continue;
                // A shortcut that passes arguments is a different app from the bare executable.
                // An updater that starts the real program names it, so that program is the app.
                var updater = Regex.Match(arguments, @"--processStart[\s=]+""?([^""\s]+\.exe)", RegexOptions.IgnoreCase);
                string bundle = arguments.Trim().Length == 0 ? target
                    : updater.Success ? Path.Combine(Path.GetDirectoryName(target) ?? "", updater.Groups[1].Value)
                    : link;
                found.AddShortcut(name, bundle, new Uri(link), Path.GetFileName(Path.GetDirectoryName(link)) ?? "",
                    AppIdentity.IsShortcut(bundle) ? "" : AppIdentity.Stem(bundle));
                count++;
            }
        }
        return count;
    }

    static int Packaged(Found found)
    {
        int count = 0;
        foreach (var (name, id) in AppsFolder.Items())
        {
            if (!AppIdentity.IsPackaged(id) || !Regex.IsMatch(id, @"^[\w.\-]+_[a-z0-9]{13}!.+$") ||
                name.Length == 0 || name.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) continue;
            found.Add(name, id, new Uri("shell:AppsFolder\\" + id));
            count++;
        }
        return count;
    }

    static int AppPaths(Found found)
    {
        int count = 0;
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";
        foreach (var (hive, view) in new[] { (RegistryHive.CurrentUser, RegistryView.Default),
            (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32) })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var paths = root.OpenSubKey(key);
            if (paths == null) continue;
            foreach (string name in paths.GetSubKeyNames())
            {
                if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                using var app = paths.OpenSubKey(name);
                string path = Environment.ExpandEnvironmentVariables(app?.GetValue("") as string ?? "").Trim().Trim('"');
                if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !Path.IsPathRooted(path) || !File.Exists(path)) continue;
                string stem = Path.GetFileNameWithoutExtension(path), registered = Path.GetFileNameWithoutExtension(name);
                if (found.Has(path)) { found.Add(stem, path, null, registered); continue; }
                if (found.HasFamily(path)) continue;
                found.Add(KnownName(path) ?? (Description(path) is { Length: > 0 } text ? text : stem), path, new Uri(path), stem, registered);
                count++;
            }
        }
        return count;
    }

    // System apps that have no shortcut on some editions, such as File Explorer.
    static int SystemApps(Found found)
    {
        int count = 0;
        foreach (var known in AppCatalog.BuiltInKnown)
        {
            if (AppIdentity.IsPackaged(known.Bundle) || found.HasFamily(known.Bundle)) continue;
            if (Locate(known.Bundle, system: true) is not { } path) continue;
            found.Add(known.Name, path, new Uri(path), AppIdentity.Stem(path));
            count++;
        }
        return count;
    }

    static string? KnownName(string bundle) =>
        AppCatalog.BuiltInKnown.FirstOrDefault(known => AppIdentity.Family(known.Bundle) == AppIdentity.Family(bundle))?.Name;

    /// Finds an executable by name in the Windows folders and, unless only system apps are
    /// wanted, in the App Paths registry.
    public static string? Locate(string executable, bool system = false)
    {
        if (executable.Length == 0 || executable.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        foreach (string folder in new[] { Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows) })
        {
            string path = Path.Combine(folder, executable);
            if (File.Exists(path)) return path;
        }
        if (system) return null;
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var app = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + executable);
            string path = Environment.ExpandEnvironmentVariables(app?.GetValue("") as string ?? "").Trim().Trim('"');
            if (path.Length > 0 && File.Exists(path)) return path;
        }
        return null;
    }

    /// Reads where a Start Menu shortcut points.
    static class Shortcut
    {
        public static (string Target, string Arguments) Read(string link)
        {
            object? instance = null;
            try
            {
                instance = new ShellLink();
                if (((IPersistFile)instance).Load(link, 0) != 0) return ("", "");
                var shell = (IShellLinkW)instance;
                var path = new StringBuilder(1024);
                var arguments = new StringBuilder(2048);
                if (shell.GetPath(path, path.Capacity, 0, 0) != 0 || path.Length == 0) return ("", "");
                shell.GetArguments(arguments, arguments.Capacity);
                string target = Environment.ExpandEnvironmentVariables(path.ToString());
                return (Path.IsPathRooted(target) ? Path.GetFullPath(target) : "", arguments.ToString());
            }
            catch (Exception e) when (e is COMException or InvalidCastException or IOException or ArgumentException or UnauthorizedAccessException)
            {
                return ("", "");
            }
            finally { if (instance != null) Marshal.ReleaseComObject(instance); }
        }

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class ShellLink { }
        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellLinkW
        {
            [PreserveSig] int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int count, nint data, uint flags);
            [PreserveSig] int GetIDList(out nint list);
            [PreserveSig] int SetIDList(nint list);
            [PreserveSig] int GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int count);
            [PreserveSig] int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
            [PreserveSig] int GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder folder, int count);
            [PreserveSig] int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string folder);
            [PreserveSig] int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int count);
        }
        [ComImport, Guid("0000010B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPersistFile
        {
            [PreserveSig] int GetClassID(out Guid id);
            [PreserveSig] int IsDirty();
            [PreserveSig] int Load([MarshalAs(UnmanagedType.LPWStr)] string file, uint mode);
        }
    }

    /// Lists the shell's AppsFolder, where every app in Start appears with its AppUserModelID.
    static class AppsFolder
    {
        public static List<(string Name, string Id)> Items()
        {
            var items = new List<(string, string)>();
            var folderId = new Guid("1E87508D-89C2-42F0-8A7E-645A0F50CA58");
            var itemId = typeof(IShellItem).GUID;
            Marshal.ThrowExceptionForHR(SHGetKnownFolderItem(ref folderId, 0, 0, ref itemId, out var folder));
            try
            {
                var handler = new Guid("94F60519-2850-4924-AA5A-D15E84868039");
                var enumId = typeof(IEnumShellItems).GUID;
                Marshal.ThrowExceptionForHR(folder.BindToHandler(0, ref handler, ref enumId, out var list));
                try
                {
                    while (list.Next(1, out var item, out uint fetched) == 0 && fetched == 1 && item != null)
                    {
                        try
                        {
                            if (item.GetDisplayName(0, out string name) == 0 &&
                                item.GetDisplayName(0x80018001, out string id) == 0 && name != null && id != null)
                                items.Add((name, id));
                        }
                        finally { Marshal.ReleaseComObject(item); }
                    }
                }
                finally { Marshal.ReleaseComObject(list); }
            }
            finally { Marshal.ReleaseComObject(folder); }
            return items;
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            [PreserveSig] int BindToHandler(nint context, ref Guid handler, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IEnumShellItems result);
            [PreserveSig] int GetParent([MarshalAs(UnmanagedType.Interface)] out IShellItem parent);
            [PreserveSig] int GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        }
        [ComImport, Guid("70629033-E363-4A28-A567-0DB78006E6D7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IEnumShellItems
        {
            [PreserveSig] int Next(uint count, [MarshalAs(UnmanagedType.Interface)] out IShellItem? item, out uint fetched);
        }
        [DllImport("shell32")] static extern int SHGetKnownFolderItem(ref Guid folder, int flags, nint token, ref Guid iid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
    }
}

/// The desktop as the launch coordinator sees it, on Win32 and UI Automation.
sealed class LiveWorkspaceDriver : WorkspaceDriver
{
    static readonly Stopwatch clock = Stopwatch.StartNew();
    string lastBundle = "";
    // What was launched last, to recognize a launcher stub's real process when it appears.
    string? launchBundle;
    TimeSpan launchAt;
    DateTime launchWall;
    HashSet<nint> windowsBeforeLaunch = new();
    int launchedPid;

    /// Called whenever the app is found running or Windows has been asked to start it.
    public Action? Started { get; init; }

    public IReadOnlyList<RunningAppHandle> RunningApps(string bundle)
    {
        bundle = lastBundle = ShellAppIndex.Canonical(bundle);
        var handles = Find(bundle);
        if (handles.Count == 0 && Adopt(bundle)) handles = Find(bundle);
        if (handles.Count > 0) Started?.Invoke();
        return handles;
    }

    static List<RunningAppHandle> Find(string bundle)
    {
        var handles = new List<RunningAppHandle>();
        if (bundle.Length == 0) return handles;
        int front = AppWindows.OwnerPid(AppWindows.Foreground);
        var seen = new HashSet<int>();
        foreach (var window in AppWindows.All())
        {
            if (seen.Contains(window.Pid) || !ShellAppIndex.WindowIs(window.Handle, window.Pid, bundle)) continue;
            seen.Add(window.Pid);
            handles.Add(new(window.Pid, bundle, ShellAppIndex.DisplayName(window.Pid, bundle), window.Pid == front,
                IsHidden: false, AppWindows.FinishedLaunching(window.Pid, hasWindow: true)));
        }
        if (handles.Count > 0) return handles;
        // No window: the app may still be running in the background or in the notification area.
        foreach (int pid in AppWindows.ProcessIds())
        {
            if (!Same(ShellAppIndex.ProcessIdentity(pid), bundle)) continue;
            handles.Add(new(pid, bundle, ShellAppIndex.DisplayName(pid, bundle), pid == front,
                IsHidden: false, AppWindows.FinishedLaunching(pid, hasWindow: false)));
        }
        return handles;
    }

    // Some shortcuts start a stub that starts the real app under another executable. When
    // nothing with the wanted identity is running shortly after a launch, a window that is
    // new since the launch is taken to be the app that was asked for: the one in front, or
    // else one whose process started after the launch.
    bool Adopt(string bundle)
    {
        if (launchBundle == null || !Same(launchBundle, bundle)) return false;
        var elapsed = clock.Elapsed - launchAt;
        if (elapsed < TimeSpan.FromMilliseconds(400) || elapsed > TimeSpan.FromSeconds(15)) return false;
        bool StartedSince(int pid) => AppWindows.StartTime(pid) is { } started && started >= launchWall.AddSeconds(-1);
        nint front = AppWindows.Foreground;
        var fresh = AppWindows.All().Where(w => !windowsBeforeLaunch.Contains(w.Handle)).ToList();
        var window = fresh.FirstOrDefault(w => w.Handle == front);
        if (window.Handle == 0) window = fresh.FirstOrDefault(w => StartedSince(w.Pid));
        if (window.Handle == 0) return false;
        string raw = AppWindows.RawIdentity(window.Handle, window.Pid);
        if (raw.Length == 0) return false;
        // A program the catalog does not list becomes this app. A window of a listed app
        // is adopted alone, so the rest of that app keeps its own name.
        if (StartedSince(window.Pid) && !ShellAppIndex.IsListed(ShellAppIndex.Canonical(raw))) ShellAppIndex.Adopt(raw, bundle);
        else ShellAppIndex.AdoptWindow(window.Handle, window.Pid, bundle);
        return true;
    }

    /// Windows has no way to hide a whole app. An app that closed its windows to the
    /// notification area is brought back by opening it again, which its running copy answers.
    public bool Unhide(int pid) => false;

    public (bool Restored, bool AccessibilityAvailable) RestoreMinimized(int pid)
    {
        var minimized = Owned(pid).Where(w => w.Minimized).ToList();
        if (minimized.Count == 0) return (false, true);
        AppWindows.Restore(minimized[0].Handle);
        for (int i = 0; i < 25 && AppWindows.IsMinimized(minimized[0].Handle); i++) Thread.Sleep(10);
        return (true, true);
    }

    public bool Activate(int pid)
    {
        var windows = Owned(pid);
        return windows.Count > 0 && AppWindows.Focus(windows[0].Handle);
    }

    List<AppWindows.Top> Owned(int pid) => AppWindows.All().Where(w => w.Pid == pid &&
        (lastBundle.Length == 0 || ShellAppIndex.WindowIs(w.Handle, w.Pid, lastBundle))).ToList();

    public Uri? ApplicationURL(string bundle, Uri? preferredURL)
    {
        bundle = lastBundle = ShellAppIndex.Canonical(bundle);
        if (preferredURL != null && Exists(preferredURL)) return preferredURL;
        if (ShellAppIndex.Entry(bundle)?.Url is { } listed && Exists(listed)) return listed;
        if (AppIdentity.IsPackaged(bundle) || AppIdentity.IsShortcut(bundle)) return null;
        if (Path.IsPathRooted(bundle)) return File.Exists(bundle) ? new Uri(bundle) : null;
        return ShellAppIndex.Locate(bundle) is { } path ? new Uri(path) : null;
    }

    static bool Exists(Uri url) => url.IsFile ? File.Exists(url.LocalPath) : url.Scheme == "shell";

    public async Task<RunningAppHandle> OpenApplication(Uri url, CancellationToken token)
    {
        string bundle = lastBundle;
        // The shell starts a new copy every time it is asked. A launch that is still under
        // way is not repeated, so an app that is slow to show itself is never started twice.
        bool underWay = launchBundle != null && Same(launchBundle, bundle) && clock.Elapsed - launchAt < TimeSpan.FromSeconds(12);
        int pid = launchedPid;
        if (!underWay)
        {
            windowsBeforeLaunch = AppWindows.All().Select(w => w.Handle).ToHashSet();
            launchBundle = bundle;
            launchAt = clock.Elapsed;
            launchWall = DateTime.UtcNow;
            pid = launchedPid = await Task.Run(() => Launch(url), token);
            Started?.Invoke();
        }
        // The shell returns before the app has a process of its own. Give it a moment.
        for (int i = 0; i < 30; i++)
        {
            token.ThrowIfCancellationRequested();
            var running = RunningApps(bundle);
            if ((running.FirstOrDefault(app => app.Pid == pid) ?? running.FirstOrDefault(app => app.IsActive)
                ?? running.FirstOrDefault()) is { } handle) return handle;
            await Task.Delay(50, token);
        }
        string name = ShellAppIndex.Entry(bundle)?.Name ?? Path.GetFileNameWithoutExtension(url.IsFile ? url.LocalPath : bundle);
        return new RunningAppHandle(pid > 0 ? pid : -1, bundle, name, IsActive: false, IsHidden: false, IsFinishedLaunching: false);
    }

    static int Launch(Uri url)
    {
        if (!url.IsFile)
        {
            string reference = url.OriginalString;
            string id = reference[(reference.IndexOf('\\') + 1)..];
            try
            {
                var manager = (IApplicationActivationManager)new ApplicationActivationManager();
                try
                {
                    Marshal.ThrowExceptionForHR(manager.ActivateApplication(id, null, 0, out uint started));
                    return (int)started;
                }
                finally { Marshal.ReleaseComObject(manager); }
            }
            catch (Exception e) when (e is COMException or InvalidCastException or UnauthorizedAccessException or FileNotFoundException)
            {
                using var shell = Process.Start(new ProcessStartInfo("explorer.exe", reference) { UseShellExecute = true });
                return 0;
            }
        }
        string path = url.LocalPath;
        var start = new ProcessStartInfo(path) { UseShellExecute = true };
        if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            start.WorkingDirectory = Path.GetDirectoryName(path) ?? "";
        try
        {
            using var process = Process.Start(start);
            return process?.Id ?? 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            throw new UserIssue($"Windows couldn’t open {Path.GetFileNameWithoutExtension(path)}: {e.Message}", e);
        }
    }

    public Workspace Snapshot(CGRect bounds) => new(bounds);

    public WindowContentState InspectContent(AppTarget target, RunningAppHandle handle, Workspace workspace,
        double minimumWindowSize, string? expectedTitle)
    {
        string bundle = ShellAppIndex.Canonical(target.Bundle);
        nint front = AppWindows.Foreground;
        int frontPid = AppWindows.OwnerPid(front);
        // A window can be in front under another name: one a shortcut with arguments opened
        // inside an app the catalog lists. It still counts for the app that owns it.
        bool owned = workspace.Front == frontPid && ShellAppIndex.WindowIs(front, frontPid, bundle);
        if (!workspace.IsFrontmost(bundle) && !owned)
        {
            // Airglide's own windows are not in the workspace, so their title is read directly.
            string? wrongTitle = workspace.PrimaryWindow(workspace.Front)?.Title
                ?? (workspace.Front == frontPid ? AppWindows.Title(front) : null);
            return new WindowContentState.WrongApp(workspace.FrontName, workspace.FrontBundle,
                wrongTitle is { Length: 0 } ? null : wrongTitle);
        }
        var primary = workspace.VisibleWindows(handle.Pid, minimumWindowSize).FirstOrDefault()
            ?? workspace.VisibleWindows(workspace.Front, minimumWindowSize).FirstOrDefault();
        if (primary == null) return new WindowContentState.NoVisibleWindow();
        if (!handle.IsFinishedLaunching) return new WindowContentState.Loading("launching");

        // Look again at what is in front right now. The Mac reads the name in the menu bar
        // here. On Windows the check is the identity of the window that has the foreground.
        string frontBundle = front == 0 ? "" : ShellAppIndex.WindowIdentity(front, frontPid);
        string? menuTitle = frontBundle.Length == 0 ? null : ShellAppIndex.DisplayName(frontPid, frontBundle);
        string windowTitle = AppWindows.Title(primary.Id) is { Length: > 0 } live ? live : primary.Title;
        if (frontBundle.Length > 0 && !ShellAppIndex.WindowIs(front, frontPid, bundle))
            return new WindowContentState.WrongApp(menuTitle ?? workspace.FrontName, frontBundle,
                AppWindows.Title(front) is { Length: > 0 } title ? title : null);

        if (AppWindows.IsHung(primary.Id)) return new WindowContentState.Loading("not responding");
        string lowerTitle = windowTitle.ToLowerInvariant();
        if (lowerTitle.Contains("loading") || lowerTitle.Contains("connecting") || lowerTitle.Contains("please wait"))
            return new WindowContentState.Loading(windowTitle);

        if (expectedTitle is { Length: > 0 })
        {
            if (windowTitle.Length == 0) return new WindowContentState.Loading($"waiting for {expectedTitle}");
            if (!lowerTitle.Contains(expectedTitle.ToLowerInvariant()))
                return new WindowContentState.ExistingTabMismatch(windowTitle, expectedTitle);
        }

        var (controlCount, verified) = CountShallowControls(primary.Id, 24);
        return new WindowContentState.Usable(primary, menuTitle, controlCount, verified);
    }

    public Task Sleep(TimeSpan duration, CancellationToken token) => Task.Delay(duration, token);

    public TimeSpan Now() => clock.Elapsed;

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    static readonly HashSet<ControlType> interactive = new()
    {
        ControlType.Button, ControlType.Edit, ControlType.Document, ControlType.CheckBox, ControlType.RadioButton,
        ControlType.ComboBox, ControlType.MenuItem, ControlType.Slider, ControlType.Hyperlink, ControlType.TabItem,
        ControlType.SplitButton
    };

    /// Counts the controls near the top of a window through UI Automation: a few levels,
    /// a few children each. An app that does not answer in time counts as not verified.
    static (int Count, bool Verified) CountShallowControls(nint window, int limit)
    {
        var work = Task.Run(() =>
        {
            var walker = TreeWalker.ControlViewWalker;
            var queue = new Queue<(AutomationElement Node, int Depth)>();
            queue.Enqueue((AutomationElement.FromHandle(window), 0));
            int visited = 0, count = 0;
            while (queue.Count > 0 && visited < limit)
            {
                var (node, depth) = queue.Dequeue();
                visited++;
                if (interactive.Contains(node.Current.ControlType)) count++;
                if (depth >= 3) continue;
                var child = walker.GetFirstChild(node);
                for (int i = 0; i < 8 && child != null && queue.Count + visited < limit; i++)
                {
                    queue.Enqueue((child, depth + 1));
                    child = walker.GetNextSibling(child);
                }
            }
            return count;
        });
        try { return work.Wait(400) ? (work.Result, true) : (0, false); }
        catch (AggregateException) { return (0, false); }
    }

    [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")] class ApplicationActivationManager { }
    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IApplicationActivationManager
    {
        [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string id,
            [MarshalAs(UnmanagedType.LPWStr)] string? arguments, int options, out uint process);
    }
}

#if DEBUG
static class AppTargetingChecks
{
    static CGRect Display()
    {
        var screen = Forms.Screen.PrimaryScreen!.Bounds;
        return new(screen.X, screen.Y, screen.Width, screen.Height);
    }

    [Check(Order = 10)]
    static void InstalledAppsAreIndexedAndResolved()
    {
        AppCatalog.InvalidateCache();
        var installed = AppCatalog.Installed();
        var scan = ShellAppIndex.Shared.LastScan;
        Checks.Check(installed.Count > 0 && scan.Problems.Length == 0,
            $"App index: {installed.Count} apps from {scan.Shortcuts} Start Menu shortcuts, {scan.Packaged} packaged apps, " +
            $"{scan.AppPaths} App Paths entries and {scan.System} system apps{(scan.Problems.Length > 0 ? " · " + scan.Problems : "")}");
        Checks.Check(installed.Any(e => e.Url is { IsFile: true } url && url.LocalPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)),
            "Start Menu shortcuts resolve to the executables they start");
        if (scan.Packaged == 0) Checks.Skip("No packaged apps on this system");
        else Checks.Check(installed.Any(e => AppIdentity.IsPackaged(e.Bundle)), "Packaged apps are indexed by AppUserModelID: " +
            string.Join(", ", installed.Where(e => AppIdentity.IsPackaged(e.Bundle)).Take(4).Select(e => e.Name)));

        var notepad = AppTarget.Resolve("open Notepad");
        Checks.Check(notepad != null && AppIdentity.Family(notepad.Bundle) == "notepad.exe" && notepad.Url != null,
            "Notepad resolves from the installed apps with something to launch");
        Checks.Check(AppTarget.Resolve("打开 Notepad") == notepad && AppTarget.Resolve("Could you please launch the notepad app?") == notepad &&
            AppTarget.Resolve("switch to notepad.exe") == notepad && AppTarget.Resolve("open " + notepad?.Bundle) == notepad,
            "Name, executable name, identity and other languages reach the same app");
        var explorer = AppTarget.Resolve("show me File Explorer");
        Checks.Check(explorer != null && AppTarget.Resolve("open explorer") == explorer &&
            string.Equals(AppIdentity.FileName(explorer.Bundle), "explorer.exe", StringComparison.OrdinalIgnoreCase),
            "A system app without a listed name resolves through its known names");
        var missing = AppTarget.ResolveResult("open Zyxwvut Quorble");
        Checks.Check(missing is AppResolution.Missing && missing.FailureIssue?.Message == "Couldn’t find an installed app named “Zyxwvut Quorble”.",
            "A missing app is named instead of guessed");
        Checks.Check(AppTarget.ResolveResult("open Notepad and type hello") is AppResolution.NotAnAppRequest &&
            AppTarget.ResolveResult("don't open Notepad") is AppResolution.NotAnAppRequest &&
            AppTarget.ResolveResult("go to example.com") is AppResolution.WebDestination,
            "Compound requests, negations and web addresses are not app launches");
        Checks.Check(new AppTarget("Notepad", AppIdentity.Notepad).Canonical().Bundle == notepad!.Bundle &&
            new LiveWorkspaceDriver().ApplicationURL(AppIdentity.Notepad, null) != null &&
            new LiveWorkspaceDriver().ApplicationURL(@"C:\Airglide Missing\Missing.exe", null) == null,
            "A known identity becomes the installed app and a missing one has nothing to launch");
    }

    [Check(Order = 11)]
    static async Task NotepadOpensIsReusedRestoredAndNotConfused()
    {
        var target = AppTarget.Resolve("open Notepad")!;
        var bounds = Display();
        if (new LiveWorkspaceDriver().RunningApps(target.Bundle).Count > 0)
        {
            Checks.Skip("Notepad is already open, so the launch checks leave it alone");
            return;
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var policy = AppLaunchPolicy.Default with { Timeout = TimeSpan.FromSeconds(15) };
        Task<AppLaunchOutcome> Open(AppTarget app, string prompt) =>
            app.OpenWithOutcome(bounds, new LiveWorkspaceDriver(), prompt, policy, token: limit.Token);
        int Running() => new LiveWorkspaceDriver().RunningApps(target.Bundle).Count;
        bool InFront(AppLaunchOutcome outcome) => outcome.Content is WindowContentState.Usable usable &&
            AppWindows.Foreground == usable.Window.Id && !AppWindows.IsMinimized(usable.Window.Id) &&
            new Workspace(bounds) is { } now && now.IsFrontmost(target.Bundle) && now.Front == outcome.Handle.Pid;
        var started = new List<int>();
        Window? cover = null;
        try
        {
            var first = await Open(target, "open Notepad");
            started.AddRange(new LiveWorkspaceDriver().RunningApps(target.Bundle).Select(app => app.Pid));
            Checks.Check(first.Content.IsUsable && !first.ReusedProcess && InFront(first) &&
                first.Events.OfType<LaunchEvent.LaunchedOrReopened>().Count() == 1 && Running() == 1,
                "Notepad opens from closed with a usable window in front");
            var usable = (WindowContentState.Usable)first.Content;
            Checks.Check(usable.AccessibilityVerified && usable.ControlCount > 0 && usable.MenuTitle == target.Name,
                $"UI Automation finds {usable.ControlCount} controls in the opened window");

            var again = await Open(target, "open Notepad");
            Checks.Check(again.ReusedProcess && again.Handle.Pid == first.Handle.Pid && InFront(again) && Running() == 1 &&
                !again.Events.OfType<LaunchEvent.LaunchedOrReopened>().Any(),
                "An open Notepad is reused without a second process");

            cover = new Window { Title = "Airglide check", Width = 420, Height = 260, WindowStartupLocation = WindowStartupLocation.CenterScreen };
            cover.Show();
            AppWindows.Focus(new System.Windows.Interop.WindowInteropHelper(cover).Handle);
            await Task.Delay(300, limit.Token);
            var behind = await Open(target, "switch to Notepad");
            Checks.Check(behind.ReusedProcess && InFront(behind) && Running() == 1 &&
                behind.Events.OfType<LaunchEvent.WaitingForLaunch>().Count() <= 1,
                "A running Notepad behind another window comes back to the front");
            nint coverWindow = new System.Windows.Interop.WindowInteropHelper(cover).Handle;
            AppWindows.Focus(coverWindow);
            for (int i = 0; i < 20 && AppWindows.Foreground != coverWindow; i++) await Task.Delay(50, limit.Token);
            var covered = new LiveWorkspaceDriver().InspectContent(target, behind.Handle, new Workspace(bounds), 40, null);
            Checks.Check(AppWindows.Foreground == coverWindow && covered is WindowContentState.WrongApp { ActualWindowTitle: "Airglide check" },
                "A window of another app in front is reported as the wrong app");
            // The first request to activate is dropped, as when Windows refuses the foreground.
            var stubborn = new RefusingDriver();
            var recovered = await target.OpenWithOutcome(bounds, stubborn, "open Notepad", policy, token: limit.Token);
            Checks.Check(stubborn.Refused >= 2 && recovered.RecoveredFromWrongApp && InFront(recovered) && Running() == 1 &&
                recovered.Events.OfType<LaunchEvent.WrongAppObserved>().Any(e => e.WindowTitle == "Airglide check"),
                "When the wrong app stays in front, Notepad is brought forward again");
            cover.Close();
            cover = null;

            AppWindows.Minimize(usable.Window.Id);
            for (int i = 0; i < 40 && !AppWindows.IsMinimized(usable.Window.Id); i++) await Task.Delay(50, limit.Token);
            Checks.Check(AppWindows.IsMinimized(usable.Window.Id) && !new Workspace(bounds).Windows.Any(w => w.Id == usable.Window.Id),
                "A minimized window leaves the visible windows");
            var restored = await Open(target, "open Notepad");
            Checks.Check(restored.Events.Contains(new LaunchEvent.ReusedExistingProcess(first.Handle.Pid, false, true)) &&
                InFront(restored) && Running() == 1, "A minimized Notepad is restored instead of launched again");

            var similar = new AppTarget("Notepad++", Path.Combine(Path.GetTempPath(), "Airglide Missing", "notepad++.exe"));
            string refusal = "";
            try { await Open(similar, "open Notepad++"); }
            catch (UserIssue issue) { refusal = issue.Message; }
            Checks.Check(refusal == "Notepad++ isn’t installed." && new LiveWorkspaceDriver().RunningApps(similar.Bundle).Count == 0 &&
                Running() == 1 && !AppIdentity.SameApp(similar.Bundle, target.Bundle),
                "A similar name neither reuses Notepad nor starts anything");

            var before = new Workspace(bounds);
            Checks.Check(before.Summary.StartsWith($"Front app: {target.Name} ({AppIdentity.Label(target.Bundle)}). Visible windows front to back [x,y,w,h]: [{target.Name} \"") &&
                before.Matches(new Workspace(bounds), new Step("type", Text: "a"), bounds) &&
                before.Matches(new Workspace(bounds), new Step("click", X: (usable.Window.Bounds.MidX - bounds.X) / bounds.Width,
                    Y: (usable.Window.Bounds.MidY - bounds.Y) / bounds.Height), bounds),
                "The workspace names the front app and matches itself for the next step");

            var desktop = new Desktop { Screen = Forms.Screen.PrimaryScreen!.Bounds };
            try
            {
                string? key = Desktop.App("switch to Notepad");
                var result = await desktop.OpenApp(key!, limit.Token);
                Checks.Check(string.Equals(key, "notepad", StringComparison.OrdinalIgnoreCase) && result.Message == "Switched to Notepad" &&
                    desktop.Guiding && Running() == 1 && target.VerifyDestination(desktop).IsUsable &&
                    new Workspace(desktop).Front == first.Handle.Pid,
                    "The bar's app route reuses the open window and marks it");
                var handle = await target.Open(desktop, limit.Token);
                nint shown = AppWindows.Foreground;
                Checks.Check(handle.Pid == first.Handle.Pid && handle.IsActive && handle.IsFinishedLaunching,
                    "Opening an app returns its running process" + (handle.Pid == first.Handle.Pid && handle.IsActive && handle.IsFinishedLaunching ? ""
                        : $" (process {handle.Pid} of {first.Handle.Pid}, active {handle.IsActive}, launched {handle.IsFinishedLaunching}, " +
                          $"in front now: “{AppWindows.Title(shown)}” of process {AppWindows.OwnerPid(shown)})"));
            }
            finally { desktop.Clear(); }
        }
        finally
        {
            cover?.Close();
            Stop(started);
        }
        for (int i = 0; i < 40 && Running() > 0; i++) await Task.Delay(50);
        Checks.Check(Running() == 0 && !new Workspace(bounds).IsFrontmost(target.Bundle), "Closing Notepad leaves nothing of it running");
    }

    // A live driver whose first activation does nothing.
    sealed class RefusingDriver : WorkspaceDriver
    {
        readonly LiveWorkspaceDriver live = new();
        public int Refused;
        public IReadOnlyList<RunningAppHandle> RunningApps(string bundle) => live.RunningApps(bundle);
        public bool Unhide(int pid) => live.Unhide(pid);
        public (bool Restored, bool AccessibilityAvailable) RestoreMinimized(int pid) => live.RestoreMinimized(pid);
        public bool Activate(int pid) => Refused++ == 0 ? false : live.Activate(pid);
        public Uri? ApplicationURL(string bundle, Uri? preferredURL) => live.ApplicationURL(bundle, preferredURL);
        public Task<RunningAppHandle> OpenApplication(Uri url, CancellationToken token) => live.OpenApplication(url, token);
        public Workspace Snapshot(CGRect bounds) => live.Snapshot(bounds);
        public WindowContentState InspectContent(AppTarget target, RunningAppHandle handle, Workspace workspace,
            double minimumWindowSize, string? expectedTitle) => live.InspectContent(target, handle, workspace, minimumWindowSize, expectedTitle);
        public Task Sleep(TimeSpan duration, CancellationToken token) => live.Sleep(duration, token);
        public TimeSpan Now() => live.Now();
    }

    static void Stop(IEnumerable<int> pids)
    {
        foreach (int pid in pids)
        {
            try { using var process = Process.GetProcessById(pid); process.Kill(); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    // Opens an app that was closed, opens it again, and closes what it started.
    static async Task OpenTwice(string prompt, string what, Func<AppTarget, bool>? applies = null)
    {
        var bounds = Display();
        var resolution = AppTarget.ResolveResult(prompt);
        if (resolution.Target?.Canonical() is not { } target || applies?.Invoke(target) == false ||
            new LiveWorkspaceDriver().ApplicationURL(target.Bundle, target.Url) == null)
        {
            string found = resolution.Target is { } app ? $"{app.Name} is {AppIdentity.Label(app.Bundle)}"
                : resolution is AppResolution.Ambiguous several ? "one of " + string.Join(", ", several.Candidates.Select(c => AppIdentity.Label(c.Bundle) + " " + c.Url?.Scheme))
                : resolution.FailureIssue?.Message ?? resolution.GetType().Name;
            Checks.Skip($"{what} is not on this system ({found})");
            return;
        }
        List<int> Pids() => new LiveWorkspaceDriver().RunningApps(target.Bundle).Select(app => app.Pid).ToList();
        if (Pids().Count > 0)
        {
            Checks.Skip($"{target.Name} is already open, so the launch checks leave it alone");
            return;
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var policy = AppLaunchPolicy.Default with { Timeout = TimeSpan.FromSeconds(20) };
        var started = new List<int>();
        try
        {
            AppLaunchOutcome first;
            try { first = await target.OpenWithOutcome(bounds, new LiveWorkspaceDriver(), prompt, policy, token: limit.Token); }
            finally { started.AddRange(Pids()); }
            string process = Path.GetFileName(AppWindows.ProcessPath(first.Handle.Pid));
            Checks.Check(first.Content is WindowContentState.Usable usable && AppWindows.Foreground == usable.Window.Id &&
                new Workspace(bounds).IsFrontmost(target.Bundle) && started.Contains(first.Handle.Pid),
                $"{what}: {target.Name} ({AppIdentity.Label(target.Bundle)}) opens in front, running as {process}");
            var again = await target.OpenWithOutcome(bounds, new LiveWorkspaceDriver(), prompt, policy, token: limit.Token);
            Checks.Check(again.ReusedProcess && again.Handle.Pid == first.Handle.Pid && again.Content.IsUsable &&
                !again.Events.OfType<LaunchEvent.LaunchedOrReopened>().Any() && Pids().SequenceEqual(started),
                $"{what}: asking again reuses the same process");
        }
        finally { Stop(started); }
        for (int i = 0; i < 40 && Pids().Count > 0; i++) await Task.Delay(50);
    }

    [Check(Order = 12)]
    static Task CalculatorOpensThroughWhateverRunsIt() => OpenTwice("open calc", "A system app behind a launcher");

    [Check(Order = 13)]
    static Task PackagedAppOpensInsideItsFrame() =>
        OpenTwice("open Settings", "A packaged app", target => AppIdentity.IsPackaged(target.Bundle));

    // A script stands in for a launcher: it has no window of its own and starts another program.
    [Check(Order = 14)]
    static async Task LauncherStubIsFollowedToItsWindow()
    {
        string host = Path.Combine(Environment.SystemDirectory, "wscript.exe");
        string write = Path.Combine(Environment.SystemDirectory, "write.exe");
        var real = AppTarget.Resolve("open WordPad")?.Canonical();
        if (!File.Exists(host) || !File.Exists(write) || real == null || new LiveWorkspaceDriver().RunningApps(real.Bundle).Count > 0)
        {
            Checks.Skip("No script host or WordPad to stand in for a launcher");
            return;
        }
        string folder = Path.Combine(Path.GetTempPath(), "airglide-launcher-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string script = Path.Combine(folder, "Launcher.vbs");
        File.WriteAllText(script, "CreateObject(\"WScript.Shell\").Run \"write.exe\"\r\n");
        var target = new AppTarget("Launcher", script, new Uri(script));
        var bounds = Display();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var policy = AppLaunchPolicy.Default with { Timeout = TimeSpan.FromSeconds(20) };
        List<int> Pids() => new LiveWorkspaceDriver().RunningApps(real.Bundle).Select(app => app.Pid).ToList();
        var started = new List<int>();
        try
        {
            AppLaunchOutcome first;
            try { first = await target.OpenWithOutcome(bounds, new LiveWorkspaceDriver(), "open Launcher", policy, token: limit.Token); }
            finally { started.AddRange(Pids()); }
            Checks.Check(first.Content is WindowContentState.Usable usable && AppWindows.Foreground == usable.Window.Id &&
                started.Contains(first.Handle.Pid) && started.Count == 1,
                "A launcher with no window of its own is followed to the window it opens");
            var again = await target.OpenWithOutcome(bounds, new LiveWorkspaceDriver(), "open Launcher", policy, token: limit.Token);
            Checks.Check(again.ReusedProcess && again.Handle.Pid == first.Handle.Pid && Pids().SequenceEqual(started),
                "Asking for the launcher again reuses that window");
            var owner = await real.OpenWithOutcome(bounds, new LiveWorkspaceDriver(), "open WordPad", policy, token: limit.Token);
            Checks.Check(owner.ReusedProcess && owner.Content.IsUsable && Pids().SequenceEqual(started),
                "The window still counts for the app that owns it");
        }
        finally
        {
            Stop(started);
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
        for (int i = 0; i < 40 && Pids().Count > 0; i++) await Task.Delay(50);
    }
}
#endif
