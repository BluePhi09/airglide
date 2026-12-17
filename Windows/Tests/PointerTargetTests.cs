using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Airglide;

/// A screen whose front app takes every input, with a hook that runs right after each input goes out, as a hand on the
/// mouse or a switch of app would happen while Airglide watches what its input did.
sealed class HandDriver : DesktopDriver
{
    public readonly List<string> Sent = new();
    public int FrontPid = 42;
    public Action? AfterInput;
    void Changed(string what) { Sent.Add(what); AfterInput?.Invoke(); }
    public bool IsAccessibilityTrusted() => true;
    public bool IsScreenCaptureAuthorized() => true;
    public CGRect DisplayBounds(uint id) => new(0, 0, 1000, 800);
    public int? FrontmostPID() => FrontPid;
    public CGPoint? CurrentPointerLocation() => new(10, 10);
    public bool HasVisibleWindow(int pid, nint? windowID, CGRect bounds) => pid == FrontPid;
    public void VerifyHit(CGPoint point, int pid) { }
    // The screen never changes, so watching an input runs to its time limit.
    public Task<(byte[] Jpeg, byte[] Pixels)> CaptureScreen(uint displayID, CGRect expectedBounds, CancellationToken token) =>
        Task.FromResult((new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }, Enumerable.Repeat((byte)40, 128 * 80).ToArray()));
    public void PostMouseMove(CGPoint point) { }
    public void PostMouseClick(CGPoint point, PointerButton button, int clicks, KeyModifiers modifiers) => Changed($"click {point.X:F0},{point.Y:F0}");
    public void PostMouseDown(CGPoint point, PointerButton button, KeyModifiers modifiers) => Changed($"down {point.X:F0},{point.Y:F0}");
    public void PostMouseDrag(CGPoint point, PointerButton button) => Changed($"drag {point.X:F0},{point.Y:F0}");
    public void PostMouseUp(CGPoint point, PointerButton button, KeyModifiers modifiers) => Sent.Add($"up {point.X:F0},{point.Y:F0}");
    public void PostScroll(CGPoint point, int deltaY, int deltaX) => Changed("scroll " + deltaY);
    public void PostKeyDown(ushort code, KeyModifiers modifiers, char[] units) =>
        Changed(units.Length > 0 ? "text " + new string(units) : "keys " + RecordingDriver.Chord(code, modifiers));
    public void PostKeyUp(ushort code, KeyModifiers modifiers, char[] units) { }
    public bool InsertAXText(string text, int pid) { Changed("text " + text); return true; }
}

public class PointerTargetTests
{
    // What the screen shows, so watching an input sees no change and runs until it is stopped or times out.
    static readonly byte[] Screen = Enumerable.Repeat((byte)40, 128 * 80).ToArray();

    sealed class Hand : HumanInputProbe
    {
        public CGPoint? Pointer = new CGPoint(500, 400);
        public double? IdleSeconds = 10;
        public CGPoint? CurrentPointerLocation() => Pointer;
        public double? SecondsSinceLastHardwareInput() => IdleSeconds;
    }

    // The monitor's clock moves with every look, as time passes while Airglide works.
    static (HumanTakeoverMonitor Monitor, Hand Hand, HandDriver Driver, Desktop Desktop) Make()
    {
        var hand = new Hand();
        var clock = DateTimeOffset.UnixEpoch;
        var monitor = new HumanTakeoverMonitor(hand, now: () => clock += TimeSpan.FromMilliseconds(10), ownProcess: 99);
        var driver = new HandDriver();
        var elapsed = TimeSpan.Zero;
        var desktop = new Desktop(1, new CGRect(0, 0, 1000, 800), driver: driver, now: () => elapsed,
            sleep: (wait, _) => { elapsed += wait; return Task.CompletedTask; });
        return (monitor, hand, driver, desktop);
    }

    [Fact]
    public async Task AKeyAfterAWheelScrollNeverChecksWhereThePointerIs()
    {
        var (monitor, hand, driver, desktop) = Make();
        await desktop.Perform(new DesktopInput.Scroll(new(0.5, 0.5), -360), 42, monitor);
        // The hand moves the pointer 400 px away from where the scroll put it, and leaves it there.
        hand.Pointer = new CGPoint(100, 100);
        Assert.Null(monitor.CheckTakeover(42, 42));
        await desktop.Perform(new DesktopInput.Key("f5"), 42, monitor);
        await desktop.Perform(new DesktopInput.Key("a", KeyModifiers.Ctrl), 42, monitor);
        await desktop.Perform(new DesktopInput.Type("hello"), 42, monitor);
        Assert.Equal(new[] { "scroll -360", "keys f5", "keys ctrl+a", "text hello" }, driver.Sent);
        Assert.False(monitor.IsHumanInControl);
    }

    [Fact]
    public async Task AnAllowedReviewLeavesNoPlaceThePointerHasToStay()
    {
        var (monitor, hand, driver, desktop) = Make();
        // Allowing a review, with the pointer on Allow once, then the pointer moves away.
        monitor.ResumeAssistantControl();
        hand.Pointer = new CGPoint(900, 700);
        Assert.Null(monitor.CheckTakeover(42, 42));
        await desktop.Perform(new DesktopInput.Key("a", KeyModifiers.Ctrl), 42, monitor);
        Assert.Equal(new[] { "keys ctrl+a" }, driver.Sent);
    }

    [Fact]
    public async Task ThePointerMovedWhileAClickIsWatchedStillPausesAndNoLonger()
    {
        var (monitor, hand, driver, desktop) = Make();
        driver.AfterInput = () => hand.Pointer = new CGPoint(100, 100);
        var result = await desktop.ExecuteAndObserve(new DesktopInput.Click(new(0.5, 0.5)), 42, baseline: Screen, takeover: monitor);
        Assert.Equal(ObservationOutcome.HumanTakeover, result.Observation.Outcome);
        Assert.Equal(HumanTakeoverKind.PointerMoved, result.Observation.Takeover?.Kind);
        Assert.True(monitor.IsHumanInControl);
        // The pause holds for the rest of this request; the next request starts without it, and the click's place is gone.
        Assert.Throws<UserIssue>(() => monitor.EnsureAssistantControl(42, 42));
        monitor.BeginRequest();
        Assert.False(monitor.IsHumanInControl);
        driver.AfterInput = null;
        await desktop.Perform(new DesktopInput.Key("return"), 42, monitor);
        Assert.Equal("keys return", driver.Sent[^1]);
    }

    [Fact]
    public async Task ThePointerMovedBetweenTheStepsOfADragStillPausesAndTheButtonIsLetGo()
    {
        var (monitor, hand, driver, desktop) = Make();
        // The hand takes the mouse as soon as the button goes down.
        driver.AfterInput = () => hand.Pointer = new CGPoint(900, 100);
        var drag = new DesktopInput.Drag(new[] { new CGPoint(0.2, 0.2), new CGPoint(0.4, 0.4), new CGPoint(0.6, 0.6) });
        var issue = await Assert.ThrowsAsync<UserIssue>(() => desktop.Perform(drag, 42, monitor));
        Assert.StartsWith("Paused because you took control (Pointer moved", issue.Message);
        Assert.Equal(new[] { "down 200,160", "up 200,160" }, driver.Sent);
    }

    [Fact]
    public async Task AKeyFromThePersonOrASwitchOfAppWhileAScrollIsWatchedStillPauses()
    {
        var (monitor, hand, driver, desktop) = Make();
        driver.AfterInput = () => hand.IdleSeconds = 0;
        var keyed = await desktop.ExecuteAndObserve(new DesktopInput.Scroll(new(0.5, 0.5), -360), 42, baseline: Screen, takeover: monitor);
        Assert.Equal(HumanTakeoverKind.HardwareInput, keyed.Observation.Takeover?.Kind);

        (monitor, hand, driver, desktop) = Make();
        driver.AfterInput = () => driver.FrontPid = 77;
        var switched = await desktop.ExecuteAndObserve(new DesktopInput.Click(new(0.5, 0.5)), 42, baseline: Screen, takeover: monitor);
        Assert.Equal(ObservationOutcome.HumanTakeover, switched.Observation.Outcome);
        Assert.Equal(HumanTakeoverKind.FrontAppSwitched, switched.Observation.Takeover?.Kind);
    }

    [Fact]
    public void ANewRequestKeepsAPauseThePersonAskedForOrOneWhileAClickRuns()
    {
        var (monitor, hand, _, _) = Make();
        monitor.MarkHumanControl("I'm controlling it right now");
        monitor.BeginRequest();
        Assert.True(monitor.ExplicitHumanControl);
        monitor.ResumeAssistantControl();
        // A click runs (its place is set) when the hand moves: that pause stays even as another request starts.
        monitor.RecordSyntheticPointer(new CGPoint(500, 400));
        hand.Pointer = new CGPoint(100, 100);
        Assert.Equal(HumanTakeoverKind.PointerMoved, monitor.CheckTakeover(42, 42)?.Kind);
        monitor.BeginRequest();
        Assert.True(monitor.IsHumanInControl);
        monitor.EndPointerAction();
        monitor.BeginRequest();
        Assert.False(monitor.IsHumanInControl);
        Assert.Null(monitor.CheckTakeover(42, 42));
    }

    static (Session Session, FocusDesktop Desktop, Hand Hand) Spoken()
    {
        var hand = new Hand();
        var monitor = new HumanTakeoverMonitor(hand, ownProcess: 99);
        var desktop = new FocusDesktop { Front = "Microsoft Edge" };
        var narration = new SpeechOutput(new SpeechSettings(), new UserDefaults(), () => Task.FromResult<SpeechSynthesizing>(new FakeVoice()),
            new FakeVoice(), cooldown: TimeSpan.Zero);
        var session = new Session(desktop, new FakeSpeech(), new Preferences(), new UserDefaults(), narration: narration, takeover: monitor)
        {
            Sleep = desktop.Clock.Sleep,
            Now = () => desktop.Clock.Now,
            Display = new DesktopDisplay(1, new CGRect(0, 0, 1000, 800), new CGRect(0, 0, 1000, 800)),
            Topology = Sessions.Displays(false),
            Apps = () => AppCatalog.Merged(Array.Empty<AppEntry>(), Array.Empty<AppEntry>(), AppCatalog.BuiltInKnown)
        };
        return (session, desktop, hand);
    }

    static async Task Say(Session session, FocusDesktop desktop, string words)
    {
        session.Submit(words, true);
        var worker = session.Current;
        for (int i = 0; i < 600 && (worker.Running || session.Pending != null); i++)
        {
            if (session.Pending != null) session.Approve();
            desktop.Clock.Advance(100);
            await Task.Delay(1);
        }
    }

    [Fact]
    public void KeyboardRequestsRunAfterAScrollOrAnAllowedEditHoweverThePointerMoved() => MainActor.Run(async () =>
    {
        var (session, desktop, hand) = Spoken();
        await Say(session, desktop, "Scroll down.");
        Assert.Equal("Scrolled down in Microsoft Edge", session.Reply?.Text);
        hand.Pointer = new CGPoint(100, 700);
        foreach (var (words, done) in new[] { ("Refresh the page.", "Pressed F5 in Microsoft Edge"), ("Select all.", "Pressed Ctrl+A in Microsoft Edge"),
                     ("Copy that.", "Pressed Ctrl+C in Microsoft Edge"), ("Select all.", "Pressed Ctrl+A in Microsoft Edge") })
        {
            await Say(session, desktop, words);
            Assert.Null(session.Current.Error);
            Assert.Equal(done, session.Reply?.Text);
        }
        desktop.Front = "Notepad";
        await Say(session, desktop, "Type hello world.");
        Assert.Equal("Typed “hello world.” in Notepad", session.Reply?.Text);
        hand.Pointer = new CGPoint(900, 100);
        await Say(session, desktop, "Select all.");
        Assert.Null(session.Current.Error);
        Assert.Equal("Pressed Ctrl+A in Notepad", session.Reply?.Text);
        Assert.Equal(new[] { "scroll -360", "keys f5", "keys ctrl+a", "keys ctrl+c", "keys ctrl+a", "insert hello world.", "keys ctrl+a" },
            desktop.Log.Where(entry => entry.StartsWith("keys") || entry.StartsWith("scroll") || entry.StartsWith("insert")));
    });
}
