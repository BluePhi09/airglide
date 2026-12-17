namespace Airglide;

enum AppMatchKind { BundleIdentifier, ExactName, NormalizedName, Alias, TokenPrefix }

sealed record WebDestination(string Title, string Host, Uri Url, string ExpectedTitle);

abstract record AppResolution
{
    public sealed record NotAnAppRequest : AppResolution;
    public sealed record Resolved(AppTarget App, AppMatchKind MatchKind) : AppResolution;
    public sealed record Ambiguous(string Query, IReadOnlyList<AppTarget> Candidates) : AppResolution;
    public sealed record Missing(string Query, IReadOnlyList<AppTarget> Suggestions) : AppResolution;
    public sealed record WebDestination(Airglide.WebDestination Destination) : AppResolution;

    public AppTarget? Target => this is Resolved resolved ? resolved.App : null;

    public UserIssue? FailureIssue
    {
        get
        {
            switch (this)
            {
                case Ambiguous ambiguous:
                    string names = string.Join(", ", ambiguous.Candidates.Select(c => c.Name));
                    return new UserIssue($"“{ambiguous.Query}” matches multiple apps: {names}. Say the full app name.");
                case Missing missing:
                    if (missing.Suggestions.Count == 0)
                        return new UserIssue($"Couldn’t find an installed app named “{missing.Query}”.");
                    string similar = string.Join(", ", missing.Suggestions.Take(3).Select(c => c.Name));
                    return new UserIssue($"Couldn’t find “{missing.Query}”. Installed similar apps: {similar}.");
                default:
                    return null;
            }
        }
    }
}

/// One app the catalog knows about. On Windows the bundle is the app's identity: the full
/// path of its executable, or the AppUserModelID of a packaged app. The URL is what gets
/// launched: the executable, a Start Menu shortcut, or a shell:AppsFolder reference.
sealed record AppEntry
{
    public string Name { get; }
    public string Bundle { get; }
    public Uri? Url { get; }
    public IReadOnlyList<string> Aliases { get; }
    public bool IsInstalled { get; }
    public bool IsRunning { get; }
    public int? Pid { get; }

    public AppEntry(string name, string bundle, Uri? url = null, IReadOnlyList<string>? aliases = null,
        bool isInstalled = true, bool isRunning = false, int? pid = null)
    {
        Name = name;
        Bundle = bundle;
        Url = url;
        Aliases = aliases ?? Array.Empty<string>();
        IsInstalled = isInstalled;
        IsRunning = isRunning;
        Pid = pid;
    }

    public bool Equals(AppEntry? other) =>
        other != null && Name == other.Name && Bundle == other.Bundle && Url == other.Url &&
        Aliases.SequenceEqual(other.Aliases) && IsInstalled == other.IsInstalled &&
        IsRunning == other.IsRunning && Pid == other.Pid;

    public override int GetHashCode() => HashCode.Combine(Name, Bundle, IsInstalled, IsRunning, Pid);
}

abstract record WindowContentState
{
    public sealed record Usable(AppWindowState Window, string? MenuTitle, int ControlCount,
        bool AccessibilityVerified) : WindowContentState;
    public sealed record WrongApp(string ActualName, string? ActualBundle, string? ActualWindowTitle) : WindowContentState;
    public sealed record NoVisibleWindow : WindowContentState;
    public sealed record Loading(string Reason) : WindowContentState;
    public sealed record ExistingTabMismatch(string ActualTitle, string ExpectedTitle) : WindowContentState;

    public bool IsUsable => this is Usable;
}

abstract record LaunchEvent
{
    public sealed record Resolved(string Name, string Bundle, AppMatchKind MatchKind) : LaunchEvent;
    public sealed record ReusedExistingProcess(int Pid, bool WasHidden, bool RestoredMinimized) : LaunchEvent;
    public sealed record LaunchedOrReopened(string Bundle, Uri? Url) : LaunchEvent;
    public sealed record WrongAppObserved(string Name, string? Bundle, int Pid, string? WindowTitle) : LaunchEvent;
    public sealed record RepeatRequestObserved(string Prompt, bool WhileInFlight) : LaunchEvent;
    public sealed record WaitingForLaunch(int ElapsedMs, bool FinishedLaunching, int WindowCount) : LaunchEvent;
    public sealed record ContentStateObserved(WindowContentState State) : LaunchEvent;
    public sealed record Recovered(string? FromBundle, string ToBundle, int Pid) : LaunchEvent;
    public sealed record Cancelled : LaunchEvent;
    public sealed record Failed(string Message) : LaunchEvent;
}

sealed record AppLaunchPolicy
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(50);
    public TimeSpan UnhideWait { get; init; } = TimeSpan.FromMilliseconds(150);
    public TimeSpan RecoveryCooldown { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan EmptyWindowReopenDelay { get; init; } = TimeSpan.FromMilliseconds(350);
    public int MaxRecoveryAttempts { get; init; } = 2;
    public double MinimumWindowSize { get; init; } = 40;
    public string? ExpectedTitle { get; init; }

    public static readonly AppLaunchPolicy Default = new();
}

sealed record RunningAppHandle(int Pid, string Bundle, string LocalizedName, bool IsActive, bool IsHidden,
    bool IsFinishedLaunching);

sealed record AppLaunchOutcome(AppTarget Target, RunningAppHandle Handle, WindowContentState Content,
    IReadOnlyList<LaunchEvent> Events, bool ReusedProcess, bool RecoveredFromWrongApp);

/// Everything the launch coordinator needs from the desktop. The app implements it with
/// Win32 and UI Automation, tests implement it with a script and a virtual clock.
interface WorkspaceDriver
{
    IReadOnlyList<RunningAppHandle> RunningApps(string bundle);
    bool Unhide(int pid);
    (bool Restored, bool AccessibilityAvailable) RestoreMinimized(int pid);
    bool Activate(int pid);
    Uri? ApplicationURL(string bundle, Uri? preferredURL);
    Task<RunningAppHandle> OpenApplication(Uri url, CancellationToken token);
    Workspace Snapshot(CGRect bounds);
    WindowContentState InspectContent(AppTarget target, RunningAppHandle handle, Workspace workspace,
        double minimumWindowSize, string? expectedTitle);
    Task Sleep(TimeSpan duration, CancellationToken token);
    TimeSpan Now();
}

/// Where the live catalog gets its apps. The app registers an index built from the Start
/// Menu, the App Paths registry, the shell's AppsFolder and the open windows.
interface AppIndex
{
    IReadOnlyList<AppEntry> InstalledApps();
    IReadOnlyList<AppEntry> RunningApps();
    void Invalidate();
}

static class AppPromptParser
{
    public sealed record Parsed(string Verb, string Query, string RawQuery, bool IsNavigationVerb);

    static readonly string[] negationPrefixes =
    {
        "don't ", "do not ", "never ", "stop ", "close ", "quit ", "hide ", "kill ",
        "不要", "别", "关闭", "退出"
    };

    static readonly string[] compoundMarkers =
    {
        " and ", " then ", " to search", " in order to ", "; ", " 然后", " 并且"
    };

    static readonly string[] politenessPrefixes =
    {
        "hey airglide", "ok airglide", "airglide",
        "please can you", "can you please", "could you please", "would you please",
        "can you", "could you", "would you", "can u", "could u",
        "i want you to", "i need you to", "please",
        "请帮我", "帮我", "麻烦", "请", "能不能", "可以"
    };

    static readonly (string Phrase, bool Navigation)[] openVerbs =
    {
        ("switch back to", false),
        ("bring forward", false),
        ("take me to", true),
        ("navigate to", true),
        ("switch to", false),
        ("bring up", false),
        ("focus on", false),
        ("open up", false),
        ("pull up", false),
        ("pop open", false),
        ("show me", false),
        ("head to", true),
        ("go to", true),
        ("launch", false),
        ("activate", false),
        ("reopen", false),
        ("reuse", false),
        ("focus", false),
        ("start", false),
        ("open", false),
        ("show", false),
        ("切换到", false),
        ("打开", false),
        ("开启", false),
        ("启动", false),
        ("切到", false),
        ("显示", false),
        ("调出", false),
        ("回到", false)
    };

    static readonly string[] trailingFillers =
    {
        "right now", "for me", "back up", "please", "again", "now", "too", "一下", "吧"
    };

    static readonly HashSet<string> genericNonApps = new(StringComparer.Ordinal)
    {
        "it", "that", "this", "them", "there", "here", "one", "something",
        "file", "document", "folder", "link", "page", "tab", "window", "menu",
        "email", "video", "image", "picture", "screenshot", "chart", "project",
        "draft", "report", "note", "url", "website", "site"
    };

    const string extraTrimChars = "。？！，；：“”‘’「」『』";

    static bool IsTrimChar(char c) => char.IsWhiteSpace(c) || char.IsPunctuation(c) || extraTrimChars.Contains(c);

    static string Trim(string value)
    {
        int start = 0, end = value.Length;
        while (start < end && IsTrimChar(value[start])) start++;
        while (end > start && IsTrimChar(value[end - 1])) end--;
        return value[start..end];
    }

    static bool StartsWith(string value, string prefix) => value.StartsWith(prefix, StringComparison.Ordinal);
    static bool EndsWith(string value, string suffix) => value.EndsWith(suffix, StringComparison.Ordinal);

    public static Parsed? Parse(string prompt)
    {
        string collapsed = string.Join(" ",
            Trim(prompt).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length == 0) return null;
        string lowered = collapsed.ToLowerInvariant();
        if (negationPrefixes.Any(prefix => StartsWith(lowered, prefix))) return null;
        if (compoundMarkers.Any(marker => lowered.Contains(marker, StringComparison.Ordinal))) return null;

        string remaining = collapsed;
        bool strippedPrefix = true;
        while (strippedPrefix)
        {
            strippedPrefix = false;
            string lower = remaining.ToLowerInvariant();
            foreach (string prefix in politenessPrefixes)
            {
                if (!StartsWith(lower, prefix)) continue;
                string rest = remaining[prefix.Length..];
                bool needsBoundary = prefix[^1] < 128;
                if (!needsBoundary || rest.Length == 0 || rest[0] == ' ' || rest[0] == ',')
                {
                    remaining = Trim(rest);
                    strippedPrefix = true;
                    break;
                }
            }
        }

        string lowerRemaining = remaining.ToLowerInvariant();
        (string Phrase, bool Navigation)? matchedVerb = null;
        string targetPart = "";
        foreach (var entry in openVerbs)
        {
            if (!StartsWith(lowerRemaining, entry.Phrase)) continue;
            string rest = remaining[entry.Phrase.Length..];
            bool needsSpace = entry.Phrase[^1] < 128;
            if (needsSpace && (rest.Length == 0 || rest[0] != ' ')) continue;
            matchedVerb = entry;
            targetPart = Trim(rest);
            break;
        }
        if (matchedVerb is not { } verb || targetPart.Length == 0) return null;

        string cleaned = targetPart;
        bool strippedSuffix = true;
        while (strippedSuffix)
        {
            strippedSuffix = false;
            string lower = cleaned.ToLowerInvariant();
            foreach (string suffix in trailingFillers)
            {
                if (!EndsWith(lower, suffix)) continue;
                string prefix = cleaned[..^suffix.Length];
                bool needsBoundary = suffix[0] < 128;
                if (needsBoundary && !prefix.EndsWith(' ')) continue;
                string candidate = Trim(prefix);
                if (candidate.Length == 0) continue;
                cleaned = candidate;
                strippedSuffix = true;
                break;
            }
        }

        string rawQuery = cleaned;
        string lowerCleaned = cleaned.ToLowerInvariant();
        bool hadArticle = StartsWith(lowerCleaned, "the ") || StartsWith(lowerCleaned, "a ") || StartsWith(lowerCleaned, "an ");
        if (StartsWith(lowerCleaned, "the ")) cleaned = Trim(cleaned[4..]);
        else if (StartsWith(lowerCleaned, "a ")) cleaned = Trim(cleaned[2..]);
        else if (StartsWith(lowerCleaned, "an ")) cleaned = Trim(cleaned[3..]);

        foreach (string appSuffix in new[] { " application", " app" })
        {
            if (!EndsWith(cleaned.ToLowerInvariant(), appSuffix)) continue;
            string trimmed = Trim(cleaned[..^appSuffix.Length]);
            if (trimmed.Length > 0) cleaned = trimmed;
        }

        if (cleaned.Length == 0) return null;
        string normalizedGeneric = cleaned.ToLowerInvariant();
        if (genericNonApps.Contains(normalizedGeneric)) return null;
        if (hadArticle && normalizedGeneric is "photo" or "photos") return null;

        return new Parsed(verb.Phrase, cleaned, rawQuery, verb.Navigation);
    }

    static readonly Dictionary<string, (string Title, string Host, string Url)> knownWebApps = new(StringComparer.Ordinal)
    {
        ["2048"] = ("2048", "play2048.co", "https://play2048.co"),
        ["play2048"] = ("2048", "play2048.co", "https://play2048.co"),
        ["play2048.co"] = ("2048", "play2048.co", "https://play2048.co"),
        ["excalidraw"] = ("Excalidraw", "excalidraw.com", "https://excalidraw.com"),
        ["gmail"] = ("Gmail", "mail.google.com", "https://mail.google.com"),
        ["youtube"] = ("YouTube", "youtube.com", "https://www.youtube.com")
    };

    static readonly Regex domainPattern = new(@"^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?(?:\.[a-z]{2,})(?:/[^\s]*)?\z",
        RegexOptions.CultureInvariant);

    // Names that look like a domain but are app identities: reverse-DNS identifiers and,
    // on Windows, executable and shortcut names.
    static readonly string[] identityPrefixes = { "com.apple.", "com.google.", "com.microsoft.", "com.adobe.", "org.mozilla." };
    static readonly string[] identitySuffixes = { ".exe", ".lnk" };

    public static WebDestination? WebDestination(string query, bool isNavigationVerb)
    {
        string trimmed = Trim(query);
        string lower = trimmed.ToLowerInvariant();
        if (knownWebApps.TryGetValue(lower, out var known))
            return new WebDestination(known.Title, known.Host, new Uri(known.Url), known.Title);
        if ((StartsWith(lower, "http://") || StartsWith(lower, "https://")) &&
            Uri.TryCreate(trimmed, UriKind.Absolute, out var direct) && direct.Host.Length > 0)
            return new WebDestination(direct.Host, direct.Host, direct, direct.Host);
        if (isNavigationVerb || trimmed.Contains('.'))
        {
            if (domainPattern.IsMatch(lower) &&
                !identityPrefixes.Any(prefix => StartsWith(lower, prefix)) &&
                !identitySuffixes.Any(suffix => EndsWith(lower, suffix)) &&
                Uri.TryCreate("https://" + trimmed, UriKind.Absolute, out var url) && url.Host.Length > 0)
                return new WebDestination(url.Host, url.Host, url, url.Host);
        }
        return null;
    }
}

/// App identity on Windows. A packaged app is its AppUserModelID. Any other app is the full
/// path of its executable. The same app can show up under more than one identity: a launcher
/// stub that starts another executable, or a system app that ships either classic or packaged.
static class AppIdentity
{
    public const string Calculator = "calc.exe";
    public const string FileExplorer = "explorer.exe";
    public const string Notepad = "notepad.exe";
    public const string Paint = "mspaint.exe";
    public const string Edge = "msedge.exe";
    public const string Chrome = "chrome.exe";
    public const string Photos = "Microsoft.Windows.Photos_8wekyb3d8bbwe!App";
    public const string Camera = "Microsoft.WindowsCamera_8wekyb3d8bbwe!App";
    public const string Settings = "windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel";

    // The first name in each row is the one the known apps use. The rest are other
    // identities of the same app: its packaged form and the executables it really runs as.
    static readonly string[][] families =
    {
        new[] { Calculator, "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", "win32calc.exe", "CalculatorApp.exe" },
        new[] { Notepad, "Microsoft.WindowsNotepad_8wekyb3d8bbwe!App" },
        new[] { Paint, "Microsoft.Paint_8wekyb3d8bbwe!App" },
        new[] { "SnippingTool.exe", "Microsoft.ScreenSketch_8wekyb3d8bbwe!App", "ScreenSketch.exe" },
        new[] { "Microsoft.WindowsTerminal_8wekyb3d8bbwe!App", "WindowsTerminal.exe", "wt.exe" },
        new[] { "outlook.exe", "Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows", "olk.exe" },
        new[] { "Spotify.exe", "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify" },
        new[] { "MSTeams_8wekyb3d8bbwe!MSTeams", "ms-teams.exe" },
        new[] { Settings, "SystemSettings.exe" },
        new[] { Photos, "Microsoft.Photos.exe", "PhotosApp.exe" },
        new[] { Camera, "WindowsCamera.exe" }
    };

    static readonly Dictionary<string, string> familyOf = BuildFamilies();

    static Dictionary<string, string> BuildFamilies()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in families)
            foreach (string member in row)
                map[Key(member)] = Key(row[0]);
        return map;
    }

    public static bool IsPackaged(string bundle) =>
        bundle.Contains('!') && !bundle.Contains('\\') && !bundle.Contains('/') && !bundle.Contains(':');

    /// The last path component, for example notepad.exe. Empty for a packaged app.
    public static string FileName(string bundle)
    {
        if (IsPackaged(bundle)) return "";
        int cut = bundle.LastIndexOfAny(new[] { '\\', '/' });
        return cut < 0 ? bundle : bundle[(cut + 1)..];
    }

    /// The executable's name without its extension, which is also its process name.
    public static string Stem(string bundle)
    {
        string name = FileName(bundle);
        int dot = name.LastIndexOf('.');
        return dot > 0 ? name[..dot] : name;
    }

    /// How an identity is written where others read it, such as a model: a packaged app's
    /// identifier or the executable's name. Folders stay out, since they can name the user.
    public static string Label(string? bundle) =>
        bundle == null ? "unknown" : IsPackaged(bundle) ? bundle : FileName(bundle);

    static string Key(string bundle) =>
        (IsPackaged(bundle) ? bundle : FileName(bundle)).ToLowerInvariant();

    /// Identities share a family when they are known forms of one app, or the same
    /// executable name in two folders.
    public static string Family(string bundle)
    {
        string key = Key(bundle);
        return familyOf.TryGetValue(key, out var family) ? family : key;
    }

    public static bool SameApp(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ||
        (Family(a).Length > 0 && Family(a) == Family(b));

    /// The identity the catalog uses for a running process. An identity the index lists stays
    /// as it is. Otherwise it becomes the one installed app of the same family, so that a
    /// launcher stub and the process it starts count as one app. Identities adopted after a
    /// launch come next. A shortcut with arguments hides its real executable, so it is matched
    /// by the name the process shows. Anything else stays itself.
    public static string Canonical(string identity, IReadOnlyList<AppEntry> installed,
        IReadOnlyDictionary<string, string>? adopted = null, string? name = null)
    {
        AppEntry? family = null, named = null;
        int familyCount = 0, namedCount = 0;
        string key = Family(identity);
        foreach (var entry in installed)
        {
            if (string.Equals(entry.Bundle, identity, StringComparison.OrdinalIgnoreCase)) return entry.Bundle;
            if (key.Length > 0 && Family(entry.Bundle) == key)
            {
                family ??= entry;
                familyCount++;
            }
            if (name != null && IsShortcut(entry.Bundle) && string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                named ??= entry;
                namedCount++;
            }
        }
        if (adopted != null && adopted.TryGetValue(identity, out var chosen)) return chosen;
        if (familyCount == 1) return family!.Bundle;
        return familyCount == 0 && namedCount == 1 ? named!.Bundle : identity;
    }

    /// A shortcut that passes arguments is its own app: the shortcut file is its identity.
    public static bool IsShortcut(string bundle) => bundle.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);
}

sealed class AppCatalog
{
    public IReadOnlyList<AppEntry> Entries { get; }

    public AppCatalog(IReadOnlyList<AppEntry> entries) => Entries = entries;

    static AppEntry Known(string name, string bundle, params string[] aliases) =>
        new(name, bundle, aliases: aliases, isInstalled: false);

    /// Apps with a well-known identity and the names people use for them. A classic app is
    /// listed by its executable name, a packaged app by its AppUserModelID. The live catalog
    /// binds each one to the copy that is installed or running.
    public static readonly IReadOnlyList<AppEntry> BuiltInKnown = new[]
    {
        Known("Calculator", AppIdentity.Calculator, "calc"),
        Known("File Explorer", AppIdentity.FileExplorer, "explorer", "windows explorer"),
        Known("Microsoft Edge", AppIdentity.Edge, "edge", "msedge"),
        Known("Notepad", AppIdentity.Notepad),
        Known("WordPad", "wordpad.exe", "word pad"),
        Known("Paint", AppIdentity.Paint, "mspaint", "ms paint"),
        Known("Mail", "microsoft.windowscommunicationsapps_8wekyb3d8bbwe!microsoft.windowslive.mail", "windows mail"),
        Known("Calendar", "microsoft.windowscommunicationsapps_8wekyb3d8bbwe!microsoft.windowslive.calendar", "windows calendar"),
        Known("Outlook", "outlook.exe", "microsoft outlook"),
        Known("Google Chrome", AppIdentity.Chrome, "chrome"),
        Known("Visual Studio Code", "Code.exe", "vs code", "vscode", "code"),
        Known("Camera", AppIdentity.Camera, "windows camera"),
        Known("Photos", AppIdentity.Photos, "microsoft photos", "windows photos"),
        Known("Settings", AppIdentity.Settings, "windows settings", "system settings", "preferences"),
        Known("Control Panel", "control.exe"),
        Known("Terminal", "Microsoft.WindowsTerminal_8wekyb3d8bbwe!App", "windows terminal", "term"),
        Known("Command Prompt", "cmd.exe", "cmd"),
        Known("Windows PowerShell", "powershell.exe", "powershell"),
        Known("Task Manager", "Taskmgr.exe", "taskmgr"),
        Known("Snipping Tool", "SnippingTool.exe", "snip"),
        Known("Sticky Notes", "Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe!App", "stickies"),
        Known("Sound Recorder", "Microsoft.WindowsSoundRecorder_8wekyb3d8bbwe!App", "voice recorder", "voice memos"),
        Known("Clock", "Microsoft.WindowsAlarms_8wekyb3d8bbwe!App", "alarms", "alarms & clock"),
        Known("Weather", "Microsoft.BingWeather_8wekyb3d8bbwe!App"),
        Known("Maps", "Microsoft.WindowsMaps_8wekyb3d8bbwe!App", "windows maps"),
        Known("Media Player", "Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic", "groove music"),
        Known("Windows Media Player", "wmplayer.exe", "wmplayer"),
        Known("Movies & TV", "Microsoft.ZuneVideo_8wekyb3d8bbwe!Microsoft.ZuneVideo", "films & tv"),
        Known("Microsoft Store", "Microsoft.WindowsStore_8wekyb3d8bbwe!App", "store"),
        Known("Word", "WINWORD.EXE", "microsoft word", "winword"),
        Known("Excel", "EXCEL.EXE", "microsoft excel"),
        Known("PowerPoint", "POWERPNT.EXE", "microsoft powerpoint"),
        Known("OneNote", "ONENOTE.EXE", "microsoft onenote"),
        Known("Microsoft Teams", "MSTeams_8wekyb3d8bbwe!MSTeams", "teams"),
        Known("Adobe Premiere Pro", "Adobe Premiere Pro.exe", "premiere", "premiere pro"),
        Known("Adobe Illustrator", "Illustrator.exe", "illustrator"),
        Known("Adobe Photoshop", "Photoshop.exe", "photoshop"),
        Known("Slack", "slack.exe"),
        Known("Discord", "Discord.exe"),
        Known("Spotify", "Spotify.exe"),
        Known("Firefox", "firefox.exe", "mozilla firefox"),
        Known("Arc", "Arc.exe"),
        Known("Visual Studio", "devenv.exe", "devenv")
    };

    /// The app registers its index here. Without one the live catalog holds only known apps.
    public static AppIndex? Index;
    /// A steady clock for the cache. Tests replace it.
    public static Func<TimeSpan> Clock = () => TimeSpan.FromTicks(Stopwatch.GetTimestamp() * TimeSpan.TicksPerSecond / Stopwatch.Frequency);

    static IReadOnlyList<AppEntry> cachedInstalled = Array.Empty<AppEntry>();
    static TimeSpan? cacheTime;
    static readonly TimeSpan cacheTTL = TimeSpan.FromSeconds(30);

    public static void InvalidateCache()
    {
        cachedInstalled = Array.Empty<AppEntry>();
        cacheTime = null;
        Index?.Invalidate();
    }

    /// The installed apps from the index, read again at most every thirty seconds.
    public static IReadOnlyList<AppEntry> Installed()
    {
        var now = Clock();
        if (cacheTime == null || now - cacheTime.Value >= cacheTTL)
        {
            cachedInstalled = Index?.InstalledApps() ?? Array.Empty<AppEntry>();
            cacheTime = now;
        }
        return cachedInstalled;
    }

    public static AppCatalog Live
    {
        get
        {
            var installed = Installed();
            var running = Index?.RunningApps() ?? Array.Empty<AppEntry>();
            return Merged(installed, running, Bound(BuiltInKnown, installed.Concat(running).ToList()));
        }
    }

    /// Gives each known app the identity of the discovered app it stands for, so the names
    /// people use attach to the copy on this computer.
    public static IReadOnlyList<AppEntry> Bound(IReadOnlyList<AppEntry> known, IReadOnlyList<AppEntry> discovered)
    {
        var bound = new List<AppEntry>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in known)
        {
            string family = AppIdentity.Family(item.Bundle);
            var matches = discovered.Where(d => AppIdentity.Family(d.Bundle) == family).ToList();
            var match = matches.FirstOrDefault(d => string.Equals(d.Bundle, item.Bundle, StringComparison.OrdinalIgnoreCase))
                ?? matches.FirstOrDefault(d => string.Equals(d.Name, item.Name, StringComparison.OrdinalIgnoreCase))
                ?? matches.FirstOrDefault();
            var entry = match == null ? item
                : new AppEntry(item.Name, match.Bundle, item.Url, item.Aliases, item.IsInstalled, item.IsRunning, item.Pid);
            if (seen.TryGetValue(entry.Bundle, out int index))
            {
                var first = bound[index];
                bound[index] = new AppEntry(first.Name, first.Bundle, first.Url,
                    first.Aliases.Concat(entry.Aliases).Distinct().ToArray(), first.IsInstalled, first.IsRunning, first.Pid);
                continue;
            }
            seen[entry.Bundle] = bound.Count;
            bound.Add(entry);
        }
        return bound;
    }

    static string[] MergeAliases(AppEntry? existing, AppEntry item) =>
        (existing?.Aliases ?? Array.Empty<string>()).Concat(item.Aliases).Distinct()
            .OrderBy(alias => alias, StringComparer.Ordinal).ToArray();

    public static AppCatalog Merged(IReadOnlyList<AppEntry> installed, IReadOnlyList<AppEntry> running,
        IReadOnlyList<AppEntry>? known = null)
    {
        var byBundle = new Dictionary<string, AppEntry>(StringComparer.Ordinal);
        foreach (var item in known ?? BuiltInKnown)
            byBundle[item.Bundle.ToLowerInvariant()] = item;
        foreach (var item in installed)
        {
            string key = item.Bundle.ToLowerInvariant();
            byBundle.TryGetValue(key, out var existing);
            byBundle[key] = new AppEntry(item.Name, item.Bundle, item.Url ?? existing?.Url, MergeAliases(existing, item),
                isInstalled: true, isRunning: existing?.IsRunning ?? false, pid: existing?.Pid);
        }
        foreach (var item in running)
        {
            string key = item.Bundle.ToLowerInvariant();
            byBundle.TryGetValue(key, out var existing);
            byBundle[key] = new AppEntry(existing?.Name ?? item.Name, item.Bundle, item.Url ?? existing?.Url,
                MergeAliases(existing, item), isInstalled: true, isRunning: true, pid: item.Pid);
        }
        var sorted = byBundle.Values
            .OrderByDescending(entry => entry.IsRunning)
            .ThenByDescending(entry => entry.IsInstalled)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Bundle, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new AppCatalog(sorted);
    }

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public AppResolution Resolve(string prompt)
    {
        if (AppPromptParser.Parse(prompt) is not { } parsed) return new AppResolution.NotAnAppRequest();
        string query = parsed.Query;
        string lowerQuery = query.ToLowerInvariant();
        string normalizedQuery = Normalize(query);
        IReadOnlyList<AppTarget> Targets(IEnumerable<AppEntry> entries) => entries.Select(e => new AppTarget(e)).ToList();

        // 1. Exact identity match: the full identity, or the name of its executable
        var bundleMatches = Entries.Where(e => Same(e.Bundle, query)).ToList();
        if (bundleMatches.Count == 0)
            bundleMatches = Entries.Where(e => query.Contains('.') && Same(AppIdentity.FileName(e.Bundle), query)).ToList();
        if (PickSingleOrNil(bundleMatches) is { } byBundle)
            return new AppResolution.Resolved(new AppTarget(byBundle), AppMatchKind.BundleIdentifier);

        // 2. Exact display name match
        var exactMatches = Entries.Where(e => Same(e.Name, query)).ToList();
        if (PickSingleOrNil(exactMatches) is { } byName)
            return new AppResolution.Resolved(new AppTarget(byName), AppMatchKind.ExactName);
        if (exactMatches.Count > 1) return new AppResolution.Ambiguous(query, Targets(exactMatches));

        // 3. Exact normalized name match (e.g. "photobooth" -> "Photo Booth", "text edit" -> "TextEdit")
        var normMatches = Entries.Where(e => Normalize(e.Name) == normalizedQuery).ToList();
        if (PickSingleOrNil(normMatches) is { } byNormalized)
            return new AppResolution.Resolved(new AppTarget(byNormalized), AppMatchKind.NormalizedName);
        if (normMatches.Count > 1) return new AppResolution.Ambiguous(query, Targets(normMatches));

        // 4. Exact alias match
        var aliasMatches = Entries.Where(e => e.Aliases.Any(alias => Same(alias, query) || Normalize(alias) == normalizedQuery)).ToList();
        if (PickSingleOrNil(aliasMatches) is { } byAlias)
            return new AppResolution.Resolved(new AppTarget(byAlias), AppMatchKind.Alias);
        if (aliasMatches.Count > 1) return new AppResolution.Ambiguous(query, Targets(aliasMatches));

        // 5. Web destination check (e.g. "Can you go to 2048?" or explicit domain) when no exact app matched
        if (AppPromptParser.WebDestination(query, parsed.IsNavigationVerb) is { } web)
            return new AppResolution.WebDestination(web);

        // 6. Strict token-prefix matching on installed or running apps only.
        // Every query token must match a distinct word prefix so "photo booth" never matches "Photos".
        var queryTokens = Tokens(lowerQuery);
        if (queryTokens.Count > 0)
        {
            var tokenMatches = Entries.Where(e => (e.IsInstalled || e.IsRunning) &&
                (MatchesAllTokens(queryTokens, e.Name) || e.Aliases.Any(alias => MatchesAllTokens(queryTokens, alias)))).ToList();
            if (tokenMatches.Count == 1)
                return new AppResolution.Resolved(new AppTarget(tokenMatches[0]), AppMatchKind.TokenPrefix);
            if (tokenMatches.Count > 1) return new AppResolution.Ambiguous(query, Targets(tokenMatches));
        }

        // 7. Missing host — collect near-miss installed suggestions for a helpful offline error.
        var suggestions = Entries
            .Where(e => (e.IsInstalled || e.IsRunning) && IsNearMiss(lowerQuery, e.Name.ToLowerInvariant()))
            .Take(3);
        return new AppResolution.Missing(query, Targets(suggestions));
    }

    static AppEntry? PickSingleOrNil(List<AppEntry> candidates)
    {
        if (candidates.Count == 0) return null;
        if (candidates.Count == 1) return candidates[0];
        var installed = candidates.Where(e => e.IsInstalled || e.IsRunning).ToList();
        return installed.Count == 1 ? installed[0] : null;
    }

    static string Normalize(string value) =>
        new(value.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    static List<string> Tokens(string value)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        foreach (char c in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c)) { current.Append(c); continue; }
            if (current.Length > 0) { tokens.Add(current.ToString()); current.Clear(); }
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }

    static bool MatchesAllTokens(List<string> queryTokens, string candidate)
    {
        var candidateTokens = Tokens(candidate);
        if (queryTokens.Count > candidateTokens.Count) return false;
        var used = new HashSet<int>();
        foreach (string q in queryTokens)
        {
            int index = -1;
            for (int i = 0; i < candidateTokens.Count && index < 0; i++)
                if (!used.Contains(i) && candidateTokens[i].StartsWith(q, StringComparison.Ordinal)) index = i;
            if (index < 0) return false;
            used.Add(index);
        }
        return true;
    }

    static bool IsNearMiss(string query, string candidate)
    {
        var qTokens = Tokens(query);
        var cTokens = Tokens(candidate);
        if (qTokens.Count == 0 || cTokens.Count == 0) return false;
        return qTokens.Any(q => q.Length >= 3 && cTokens.Any(c =>
            c.StartsWith(q, StringComparison.Ordinal) || q.StartsWith(c, StringComparison.Ordinal)));
    }
}

sealed class AppLaunchCoordinator
{
    public static readonly AppLaunchCoordinator Shared = new();

    sealed class InFlight
    {
        public readonly AppTarget Target;
        public readonly List<LaunchEvent> RepeatEvents = new();
        public Task<AppLaunchOutcome>? Task;
        public InFlight(AppTarget target) => Target = target;
    }

    readonly Dictionary<string, InFlight> active = new(StringComparer.Ordinal);

    public async Task<AppLaunchOutcome> Open(AppTarget target, CGRect bounds, string? prompt, AppLaunchPolicy? policy,
        WorkspaceDriver driver, CancellationToken token = default)
    {
        string key = target.Bundle.ToLowerInvariant();
        // A launch can run off the interface thread, so the launches in flight are kept under a lock.
        Task<AppLaunchOutcome>? running = null;
        var repeatEvent = new LaunchEvent.RepeatRequestObserved(prompt ?? target.Name, true);
        var slot = new InFlight(target);
        lock (active)
        {
            if (active.TryGetValue(key, out var existing) && existing.Task is { } task)
            {
                running = task;
                lock (existing.RepeatEvents) existing.RepeatEvents.Add(repeatEvent);
            }
            else active[key] = slot;
        }
        if (running != null)
        {
            var outcome = await running;
            if (!outcome.Events.Contains(repeatEvent))
                outcome = outcome with { Events = outcome.Events.Append(repeatEvent).ToList() };
            return outcome;
        }

        try
        {
            slot.Task = PerformOpen(target, bounds, policy ?? AppLaunchPolicy.Default, driver, slot, token);
            return await slot.Task;
        }
        finally
        {
            lock (active)
                if (active.TryGetValue(key, out var held) && held == slot) active.Remove(key);
        }
    }

    static List<LaunchEvent> Repeats(InFlight slot)
    {
        lock (slot.RepeatEvents) return slot.RepeatEvents.ToList();
    }

    static async Task<AppLaunchOutcome> PerformOpen(AppTarget target, CGRect bounds, AppLaunchPolicy policy,
        WorkspaceDriver driver, InFlight slot, CancellationToken token)
    {
        var events = new List<LaunchEvent>();
        string? observedWrongBundle = null;
        string? lastWrongSignature = null;
        WindowContentState? lastContentState = null;
        bool reusedProcess = false;

        void RecordWrongApp(string name, string? bundle, int pid, string? windowTitle)
        {
            string signature = $"{bundle ?? name}#{pid}#{windowTitle ?? ""}";
            if (signature == lastWrongSignature) return;
            lastWrongSignature = signature;
            observedWrongBundle = bundle ?? name;
            events.Add(new LaunchEvent.WrongAppObserved(name, bundle, pid, windowTitle));
        }

        void RecordContent(WindowContentState state)
        {
            if (state == lastContentState) return;
            lastContentState = state;
            events.Add(new LaunchEvent.ContentStateObserved(state));
        }

        UserIssue NotInstalled()
        {
            string message = $"{target.Name} isn’t installed.";
            events.Add(new LaunchEvent.Failed(message));
            return new UserIssue(message);
        }

        token.ThrowIfCancellationRequested();

        // Capture initial workspace to preserve any pre-existing wrong-app state (e.g. Photos before Photo Booth).
        var initialState = driver.Snapshot(bounds);
        if (initialState.FrontBundle is { } frontBundle &&
            !string.Equals(frontBundle, target.Bundle, StringComparison.OrdinalIgnoreCase) &&
            IsConfusable(initialState.FrontName, frontBundle, target))
        {
            string? wrongTitle = initialState.PrimaryWindow(initialState.Front)?.Title;
            RecordWrongApp(initialState.FrontName, frontBundle, initialState.Front, wrongTitle);
        }

        // Step 1: Reuse existing process or launch/reopen without spawning a second process.
        RunningAppHandle handle;
        var existingApps = driver.RunningApps(target.Bundle);
        if ((existingApps.FirstOrDefault(app => app.IsActive) ?? existingApps.FirstOrDefault()) is { } existing)
        {
            bool wasHidden = false;
            bool restoredMinimized = false;
            if (existing.IsHidden)
            {
                wasHidden = driver.Unhide(existing.Pid);
                var unhideStart = driver.Now();
                while (driver.Now() - unhideStart < policy.UnhideWait)
                {
                    token.ThrowIfCancellationRequested();
                    if (driver.Snapshot(bounds).VisibleWindows(existing.Pid, policy.MinimumWindowSize).Count > 0) break;
                    await driver.Sleep(policy.PollInterval, token);
                }
            }
            var stateAfterUnhide = driver.Snapshot(bounds);
            bool hasVisible = stateAfterUnhide.VisibleWindows(existing.Pid, policy.MinimumWindowSize).Count > 0;
            if (!hasVisible)
            {
                restoredMinimized = driver.RestoreMinimized(existing.Pid).Restored;
                if (restoredMinimized)
                {
                    stateAfterUnhide = driver.Snapshot(bounds);
                    hasVisible = stateAfterUnhide.VisibleWindows(existing.Pid, policy.MinimumWindowSize).Count > 0;
                }
            }
            if (hasVisible || restoredMinimized)
            {
                if (!existing.IsActive) driver.Activate(existing.Pid);
                reusedProcess = true;
                handle = existing;
                events.Add(new LaunchEvent.ReusedExistingProcess(existing.Pid, wasHidden, restoredMinimized));
            }
            else
            {
                // Inactive running app with no visible window: reopen through the shell without spawning a second process.
                var url = driver.ApplicationURL(target.Bundle, target.Url) ?? throw NotInstalled();
                handle = await driver.OpenApplication(url, token);
                reusedProcess = handle.Pid == existing.Pid;
                events.Add(new LaunchEvent.LaunchedOrReopened(target.Bundle, url));
            }
        }
        else
        {
            var url = driver.ApplicationURL(target.Bundle, target.Url) ?? throw NotInstalled();
            handle = await driver.OpenApplication(url, token);
            events.Add(new LaunchEvent.LaunchedOrReopened(target.Bundle, url));
        }

        // Step 2: Bounded verification & recovery loop (slow launch, wrong app, missing window, loading preview/tab).
        var start = driver.Now();
        var lastActionTime = start;
        int recoveryAttempts = 0;
        WindowContentState lastObserved = new WindowContentState.NoVisibleWindow();

        while (true)
        {
            if (token.IsCancellationRequested)
            {
                events.Add(new LaunchEvent.Cancelled());
                throw new OperationCanceledException(token);
            }

            var live = driver.RunningApps(target.Bundle);
            if ((live.FirstOrDefault(app => app.Pid == handle.Pid) ?? live.FirstOrDefault()) is { } refreshed)
                handle = refreshed;

            var state = driver.Snapshot(bounds);
            var content = driver.InspectContent(target, handle, state, policy.MinimumWindowSize, policy.ExpectedTitle);
            lastObserved = content;

            switch (content)
            {
                case WindowContentState.Usable:
                {
                    RecordContent(content);
                    bool recovered = false;
                    if (observedWrongBundle is { } wrong)
                    {
                        events.Add(new LaunchEvent.Recovered(wrong, target.Bundle, handle.Pid));
                        recovered = true;
                    }
                    return new AppLaunchOutcome(target, handle, content, events.Concat(Repeats(slot)).ToList(),
                        reusedProcess, recovered);
                }
                case WindowContentState.WrongApp wrongApp:
                {
                    RecordWrongApp(wrongApp.ActualName, wrongApp.ActualBundle, state.Front, wrongApp.ActualWindowTitle);
                    RecordContent(content);
                    var now = driver.Now();
                    if (recoveryAttempts < policy.MaxRecoveryAttempts && now - lastActionTime >= policy.RecoveryCooldown)
                    {
                        recoveryAttempts++;
                        lastActionTime = now;
                        if (driver.RunningApps(target.Bundle).FirstOrDefault() is { } liveApp)
                        {
                            if (liveApp.IsHidden) driver.Unhide(liveApp.Pid);
                            driver.Activate(liveApp.Pid);
                            handle = liveApp;
                        }
                        else if (driver.ApplicationURL(target.Bundle, target.Url) is { } url)
                        {
                            handle = await driver.OpenApplication(url, token);
                            events.Add(new LaunchEvent.LaunchedOrReopened(target.Bundle, url));
                        }
                    }
                    break;
                }
                case WindowContentState.NoVisibleWindow:
                {
                    RecordContent(content);
                    var now = driver.Now();
                    if (handle.IsFinishedLaunching && now - start >= policy.EmptyWindowReopenDelay &&
                        recoveryAttempts < policy.MaxRecoveryAttempts && now - lastActionTime >= policy.RecoveryCooldown)
                    {
                        recoveryAttempts++;
                        lastActionTime = now;
                        if (!driver.RestoreMinimized(handle.Pid).Restored &&
                            driver.ApplicationURL(target.Bundle, target.Url) is { } url)
                        {
                            handle = await driver.OpenApplication(url, token);
                            events.Add(new LaunchEvent.LaunchedOrReopened(target.Bundle, url));
                        }
                    }
                    break;
                }
                case WindowContentState.Loading:
                    RecordContent(content);
                    break;
                case WindowContentState.ExistingTabMismatch:
                    RecordContent(content);
                    return new AppLaunchOutcome(target, handle, content, events.Concat(Repeats(slot)).ToList(),
                        reusedProcess, observedWrongBundle != null);
            }

            var elapsed = driver.Now() - start;
            if (elapsed >= policy.Timeout) break;
            int visibleCount = state.VisibleWindows(handle.Pid, policy.MinimumWindowSize).Count;
            if (events.Count == 0 || events[^1] is not LaunchEvent.WaitingForLaunch)
                events.Add(new LaunchEvent.WaitingForLaunch((int)elapsed.TotalMilliseconds, handle.IsFinishedLaunching, visibleCount));

            await driver.Sleep(policy.PollInterval, token);
        }

        string failureMessage = lastObserved switch
        {
            WindowContentState.WrongApp wrongApp => $"Expected {target.Name}, but {wrongApp.ActualName} stayed in front.",
            WindowContentState.NoVisibleWindow => $"{target.Name} is running, but no visible window appeared.",
            WindowContentState.Loading loading => $"{target.Name} didn’t finish loading ({loading.Reason}).",
            WindowContentState.ExistingTabMismatch mismatch =>
                $"{target.Name} is open to “{mismatch.ActualTitle}” instead of “{mismatch.ExpectedTitle}”.",
            _ => $"Couldn’t bring {target.Name} to the front."
        };
        events.Add(new LaunchEvent.Failed(failureMessage));
        throw new UserIssue(failureMessage);
    }

    static bool IsConfusable(string frontName, string frontBundle, AppTarget target)
    {
        string a = frontName.ToLowerInvariant();
        string b = target.Name.ToLowerInvariant();
        if (a.Contains("photo") && b.Contains("photo")) return true;
        static HashSet<string> Words(string value) =>
            new(Regex.Split(value, @"[^\p{L}\p{N}]+").Where(word => word.Length > 0));
        var aTokens = Words(a);
        var bTokens = Words(b);
        return aTokens.Any(t => t.Length >= 4 && bTokens.Any(other =>
            other.StartsWith(t, StringComparison.Ordinal) || t.StartsWith(other, StringComparison.Ordinal)));
    }
}
