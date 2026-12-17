using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Airglide;

/// A desktop that writes down, in one list, when the app in front is read, when the keyboard is given back to the
/// window a request was read for, when the bar hides, and the input that reaches the app.
sealed class FocusDesktop : ISessionDesktop
{
    public readonly FakeClock Clock = new();
    public readonly List<string> Log = new();
    public readonly FocusDriver Driver;
    public readonly Desktop Screen;
    public string Front = "Notepad";
    public bool CanBringBack = true;
    /// Runs when the bar hides for input, as Windows may then hand the keyboard to the window behind.
    public Action? Hidden;
    public FocusDesktop()
    {
        Driver = new FocusDriver(Log);
        Screen = new Desktop(1, new CGRect(0, 0, 1000, 800), driver: Driver);
    }

    public CGSize Size => new(1000, 800);
    public string? ActiveApp => Front;
    public bool MovieMode => false;
    public string? MovieFile => null;
    public bool CanControl => true;
    public bool CanCapture => true;
    public Desktop Display(Worker worker) => Screen;
    public Workspace Read(Desktop display)
    {
        Log.Add("read");
        return new(42, Front, Front, new[] { new AppWindowState(42, 7, new CGRect(0, 0, 1000, 800), Front) }) { Window = 7 };
    }
    public bool Unchanged(Desktop display) => true;
    public void ReleaseBar(Worker worker) { }
    public void SetBarVisible(Worker worker, bool visible)
    {
        Log.Add(visible ? "show bar" : "hide bar");
        if (!visible) Hidden?.Invoke();
    }
    public Task<bool> Restore(Worker worker, Workspace target, Desktop display, CancellationToken token)
    {
        Log.Add("restore " + target.Window);
        return Task.FromResult(CanBringBack);
    }
    public bool InFront(AppTarget target, Desktop display) => false;
    public Task<Result> Open(AppTarget target, Desktop display, CancellationToken token) => Task.FromResult(new Result("Opened " + target.Name));
    public readonly List<FakeControl> Controls = new() { new FakeControl { Name = "Save" } };
    public Task<IReadOnlyList<ISessionControl>> Scan(int pid, Desktop display, string? label, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<ISessionControl>>(Controls.Where(control => label == null || control.Name == label).ToList());
    public Task<ISessionControl?> Locate(string prompt, Desktop display, int pid, CancellationToken token) => Task.FromResult<ISessionControl?>(null);
    public string Context(IReadOnlyList<ISessionControl> controls, CGRect display) =>
        string.Concat(controls.Select((control, index) => $"\n{index + 1} {control.Role} {control.Name}"));
    public ISessionControl? Target(Step step, IReadOnlyList<ISessionControl> controls, CGRect display) =>
        step.Control is int id && id <= controls.Count ? controls[id - 1] : null;
    public Task<object> Observe(ISessionControl control, Workspace workspace, CancellationToken token) =>
        Task.FromResult<object>(((FakeControl)control).Presses);
    public ISessionSelection Selection(int pid, Desktop display)
    {
        Log.Add("read field");
        return new Field(Log);
    }
    public Task<Result> Perform(Step command, Worker worker, Desktop display, CancellationToken token) => Task.FromResult(new Result("Ran"));
    public DesktopDisplay Placement(Desktop display) => new(display.Id, display.Bounds, display.Frame);
    public Task<string> SelectedText(Desktop display, CancellationToken token) => Task.FromResult("");
    public void Reveal(string path) { }
    public Task<TranslationResult> Translate(string text, string language, Profile? config, CancellationToken token) =>
        Task.FromResult(new TranslationResult(text, "English", text, null, null));
    public SessionWork OnSide(string prompt, Reply? last, Profile? profile, DesktopDisplay display) =>
        (worker, token) => Task.FromResult(new Result("side"));
    public bool SetFullScreen(bool enabled) => false;
    public TargetFingerprint Fingerprint(string? controlName = null, CGRect? controlFrame = null) => new(42, Front, 7, controlName, controlFrame);
    public ReviewContext ReviewContext(string prompt, Profile? profile, TargetFingerprint target, bool automatic) =>
        new(prompt, profile?.Kind ?? ReviewPolicy.Demo, Front, Front, Front, TargetFingerprint: target, AutomaticActionsEnabled: automatic);

    sealed class Field : ISessionSelection
    {
        readonly List<string> log;
        public Field(List<string> log) => this.log = log;
        public (int Location, int Length) Range => (0, 0);
        public string Value => "";
        public void Verify(int pid) { }
        public Task Insert(string text, int pid, CancellationToken token)
        {
            log.Add("insert " + text);
            return Task.CompletedTask;
        }
    }
}

/// A screen whose front app takes every input and changes after it, writing each input into the desktop's list.
sealed class FocusDriver : DesktopDriver
{
    readonly List<string> log;
    int frame;
    public int FrontPid = 42;
    public FocusDriver(List<string> log) => this.log = log;
    void Changed(string what) { log.Add(what); frame++; }
    public bool IsAccessibilityTrusted() => true;
    public bool IsScreenCaptureAuthorized() => true;
    public CGRect DisplayBounds(uint id) => new(0, 0, 1000, 800);
    public int? FrontmostPID() => FrontPid;
    public CGPoint? CurrentPointerLocation() => new(10, 10);
    public bool HasVisibleWindow(int pid, nint? windowID, CGRect bounds) => pid == FrontPid;
    public void VerifyHit(CGPoint point, int pid) { }
    public Task<(byte[] Jpeg, byte[] Pixels)> CaptureScreen(uint displayID, CGRect expectedBounds, CancellationToken token) =>
        Task.FromResult((new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }, Enumerable.Repeat((byte)(40 + frame * 60 % 200), 128 * 80).ToArray()));
    public void PostMouseMove(CGPoint point) { }
    public void PostMouseClick(CGPoint point, PointerButton button, int clicks, KeyModifiers modifiers) => Changed($"click {point.X:F0},{point.Y:F0}");
    public void PostMouseDown(CGPoint point, PointerButton button, KeyModifiers modifiers) { }
    public void PostMouseDrag(CGPoint point, PointerButton button) { }
    public void PostMouseUp(CGPoint point, PointerButton button, KeyModifiers modifiers) { }
    public void PostScroll(CGPoint point, int deltaY, int deltaX) => Changed("scroll " + deltaY);
    public void PostKeyDown(ushort code, KeyModifiers modifiers, char[] units) =>
        Changed(units.Length > 0 ? "text " + new string(units) : "keys " + RecordingDriver.Chord(code, modifiers));
    public void PostKeyUp(ushort code, KeyModifiers modifiers, char[] units) { }
    public bool InsertAXText(string text, int pid) { Changed("text " + text); return true; }
}

public class FocusAfterReviewTests
{
    static (Session Session, FocusDesktop Desktop, WireModel Model) Make(Profile? profile = null, string front = "Notepad",
        HumanTakeoverMonitor? takeover = null)
    {
        var desktop = new FocusDesktop { Front = front };
        var narration = new SpeechOutput(new SpeechSettings(), new UserDefaults(), () => Task.FromResult<SpeechSynthesizing>(new FakeVoice()),
            new FakeVoice(), cooldown: TimeSpan.Zero);
        var session = new Session(desktop, new FakeSpeech(), new Preferences(), new UserDefaults(), narration: narration, takeover: takeover)
        {
            LaunchSettings = profile,
            Sleep = desktop.Clock.Sleep,
            Now = () => desktop.Clock.Now,
            Display = new DesktopDisplay(1, new CGRect(0, 0, 1000, 800), new CGRect(0, 0, 1000, 800)),
            Topology = Sessions.Displays(false),
            Apps = () => AppCatalog.Merged(Array.Empty<AppEntry>(), Array.Empty<AppEntry>(), AppCatalog.BuiltInKnown)
        };
        var model = new WireModel(profile?.Kind ?? Profile.Chat);
        session.LoadProvider = (settings, token) => Task.FromResult(new Provider(settings, "fixture", new HttpClient(model)));
        return (session, desktop, model);
    }

    // Submits a request and lets it finish, writing "review" where each review shows and allowing it.
    static async Task Drive(Session session, FocusDesktop desktop, string words, bool spoken = true)
    {
        session.Submit(words, spoken);
        var worker = session.Current;
        for (int i = 0; i < 600 && (worker.Running || session.Pending != null); i++)
        {
            if (session.Pending != null)
            {
                desktop.Log.Add("review");
                session.Approve();
            }
            desktop.Clock.Advance(100);
            await Task.Delay(1);
        }
    }

    // The entries of the log from the first one that starts with the given text.
    static List<string> From(FocusDesktop desktop, string first) => desktop.Log.SkipWhile(entry => !entry.StartsWith(first)).ToList();

    [Fact]
    public void AnAllowedShortcutGivesTheKeyboardBackThenChecksTheWindowThenPresses() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Make(front: "Google Chrome");
        await Drive(session, desktop, "close this tab");
        Assert.Equal(new[] { "review", "restore 7", "read", "hide bar", "keys ctrl+w", "show bar" }, From(desktop, "review"));
        Assert.Equal("Pressed Ctrl+W in Google Chrome", session.Reply?.Text);
    });

    [Fact]
    public void AShortcutWithoutAReviewStillGivesTheKeyboardBackBeforeItIsSent() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Make();
        await Drive(session, desktop, "select all", spoken: false);
        Assert.DoesNotContain("review", desktop.Log);
        Assert.Equal(new[] { "restore 7", "read", "hide bar", "keys ctrl+a", "show bar" }, From(desktop, "restore"));
        Assert.Equal("Pressed Ctrl+A in Notepad", session.Reply?.Text);
    });

    [Fact]
    public void TypingReadsTheFieldWhereTheKeyboardIsAndGivesItBackAgainAfterTheReview() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Make();
        await Drive(session, desktop, "type hello world", spoken: false);
        Assert.Equal(new[] { "restore 7", "read field", "review", "restore 7", "read", "insert hello world" }, From(desktop, "restore"));
        Assert.Equal("Typed “hello world” in Notepad", session.Reply?.Text);
    });

    [Fact]
    public void ANamedControlIsPressedOnlyOnceTheKeyboardIsBackAndTheWindowChecked() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Make(new Profile { Kind = Profile.Chat, Model = "text", Endpoint = "https://example.invalid/v1" });
        await Drive(session, desktop, "click Save in Notepad");
        var after = From(desktop, "review");
        Assert.Equal(new[] { "review", "restore 7", "read" }, after.Take(3));
        Assert.Equal(1, desktop.Controls[0].Presses);
        Assert.StartsWith("Pressed Save", session.Reply?.Text);
    });

    [Fact]
    public void TheVisionLoopGivesTheKeyboardBackBeforeItHidesTheBarAndClicks() => MainActor.Run(async () =>
    {
        var vision = new Profile { Kind = Profile.Chat, Model = "vision", ScreenContext = true, Control = true };
        var (session, desktop, model) = Make(vision);
        model.Replies.Enqueue("""{"action":"click","x":0.5,"y":0.5,"message":"Middle"}""");
        model.Replies.Enqueue("""{"action":"done","message":"Clicked"}""");
        await Drive(session, desktop, "Put the caret in the middle of the page.");
        var after = From(desktop, "review");
        Assert.True(after.Count > 0, string.Join(" | ", desktop.Log) + " · " + session.Reply?.Text + " · " + session.Current.Error);
        Assert.Equal(new[] { "review", "restore 7", "hide bar", "read" }, after.Take(4));
        Assert.Contains("click 500,400", after);
        Assert.True(after.IndexOf("click 500,400") > after.IndexOf("restore 7"));
    });

    [Fact]
    public void AWindowThatCannotBeBroughtBackStopsWithAPlainMessageAndSendsNothing() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Make(front: "Google Chrome");
        desktop.CanBringBack = false;
        await Drive(session, desktop, "close this tab");
        Assert.DoesNotContain(desktop.Log, entry => entry.StartsWith("keys"));
        Assert.Equal("Bring Google Chrome to the front, then try again.", session.Current.Error);
        desktop.Log.Clear();
        await Drive(session, desktop, "type hello world");
        Assert.DoesNotContain(desktop.Log, entry => entry.StartsWith("insert") || entry.StartsWith("review"));
        Assert.Equal("Bring Google Chrome to the front, then try again.", session.Current.Error);
    });

    [Fact]
    public void TheWindowBehindTakingTheKeyboardWhenTheBarHidesIsRefusedPlainlyNotAsATakeover() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Make(front: "Microsoft Edge");
        desktop.Hidden = () => desktop.Driver.FrontPid = 77;
        await Drive(session, desktop, "close this tab");
        Assert.DoesNotContain(desktop.Log, entry => entry.StartsWith("keys"));
        Assert.Equal("The active app or display changed. Send a new request.", session.Current.Error);
        Assert.False(session.Takeover.IsHumanInControl);
    });

    sealed class Probe : HumanInputProbe
    {
        public CGPoint? Pointer = new CGPoint(100, 100);
        public double? IdleSeconds = 10;
        public CGPoint? CurrentPointerLocation() => Pointer;
        public double? SecondsSinceLastHardwareInput() => IdleSeconds;
    }

    [Fact]
    public void AirglidesOwnWindowInFrontIsNeverThePersonTakingControl()
    {
        var clock = DateTimeOffset.UnixEpoch;
        var monitor = new HumanTakeoverMonitor(new Probe(), now: () => clock, ownProcess: 99);
        Assert.Null(monitor.CheckTakeover(expectedFrontPID: 10, currentFrontPID: 99));
        Assert.False(monitor.IsHumanInControl);
        // Another app in front with no change of Airglide's own before it is the person switching, as before.
        Assert.Equal(HumanTakeoverKind.FrontAppSwitched, monitor.CheckTakeover(expectedFrontPID: 10, currentFrontPID: 11)?.Kind);
    }

    [Fact]
    public void AChangeAirglideMadeWithNoHandOnTheMouseOrKeyboardSinceIsNotATakeover()
    {
        var probe = new Probe();
        var clock = DateTimeOffset.UnixEpoch;
        var monitor = new HumanTakeoverMonitor(probe, now: () => clock, ownProcess: 99);
        monitor.RecordOwnActivation();
        clock += TimeSpan.FromMilliseconds(150);
        probe.IdleSeconds = 5;
        Assert.Null(monitor.CheckTakeover(expectedFrontPID: 10, currentFrontPID: 11));
        Assert.False(monitor.IsHumanInControl);
        // Without a way to read the person's input, a change right after Airglide's own is still Airglide's.
        probe.IdleSeconds = null;
        Assert.Null(monitor.CheckTakeover(expectedFrontPID: 10, currentFrontPID: 11));
        // Long after it, a change of app is the person's again.
        clock += TimeSpan.FromSeconds(3);
        Assert.Equal(HumanTakeoverKind.FrontAppSwitched, monitor.CheckTakeover(expectedFrontPID: 10, currentFrontPID: 11)?.Kind);
    }

    [Fact]
    public void APersonWhoSwitchesAppsOrMovesTheMouseAfterAirglidesChangeStillPausesTheWork()
    {
        var probe = new Probe();
        var clock = DateTimeOffset.UnixEpoch;
        var monitor = new HumanTakeoverMonitor(probe, now: () => clock, ownProcess: 99);
        monitor.RecordOwnActivation();
        // A click or a key 100 ms after Airglide's change, then another app in front: the person switched.
        clock += TimeSpan.FromMilliseconds(300);
        probe.IdleSeconds = 0.2;
        var switched = monitor.CheckTakeover(expectedFrontPID: 10, currentFrontPID: 11);
        Assert.Equal(HumanTakeoverKind.FrontAppSwitched, switched?.Kind);
        Assert.True(monitor.IsHumanInControl);
        var issue = Assert.Throws<UserIssue>(() => monitor.EnsureAssistantControl(10, 11));
        Assert.StartsWith("Paused because you took control (Active application changed from 10 to 11.)", issue.Message);

        // The pointer moved away from where Airglide put it, right after a change of its own.
        clock += TimeSpan.FromSeconds(1);
        monitor.ResumeAssistantControl();
        monitor.RecordOwnActivation();
        probe.IdleSeconds = 5;
        monitor.RecordSyntheticPointer(new CGPoint(200, 200));
        probe.Pointer = new CGPoint(400, 200);
        Assert.Equal(HumanTakeoverKind.PointerMoved, monitor.CheckTakeover(expectedFrontPID: 10, currentFrontPID: 10)?.Kind);
    }
}
