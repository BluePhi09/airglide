using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Airglide;

/// A screen that shows one window of the front app and changes after every input.
sealed class ScreenDriver : DesktopDriver
{
    public readonly List<string> Sent = new();
    public int FrontPid = 42;
    int frame;

    public bool IsAccessibilityTrusted() => true;
    public bool IsScreenCaptureAuthorized() => true;
    public CGRect DisplayBounds(uint id) => new(0, 0, 1000, 800);
    public int? FrontmostPID() => FrontPid;
    public CGPoint? CurrentPointerLocation() => new(10, 10);
    public bool HasVisibleWindow(int pid, nint? windowID, CGRect bounds) => pid == FrontPid;
    public void VerifyHit(CGPoint point, int pid) { }
    public Task<(byte[] Jpeg, byte[] Pixels)> CaptureScreen(uint displayID, CGRect expectedBounds, CancellationToken token) =>
        Task.FromResult((new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }, Enumerable.Repeat((byte)(40 + frame * 60), 128 * 80).ToArray()));
    void Changed(string what) { Sent.Add(what); frame++; }
    public void PostMouseMove(CGPoint point) { }
    public void PostMouseClick(CGPoint point, PointerButton button, int clicks, KeyModifiers modifiers) =>
        Changed($"click {point.X:F0},{point.Y:F0}");
    public void PostMouseDown(CGPoint point, PointerButton button, KeyModifiers modifiers) { }
    public void PostMouseDrag(CGPoint point, PointerButton button) { }
    public void PostMouseUp(CGPoint point, PointerButton button, KeyModifiers modifiers) { }
    public void PostScroll(CGPoint point, int deltaY, int deltaX) => Changed("scroll");
    public void PostKeyDown(ushort code, KeyModifiers modifiers, char[] units) => Changed("key " + new string(units));
    public void PostKeyUp(ushort code, KeyModifiers modifiers, char[] units) { }
    public bool InsertAXText(string text, int pid) { Changed("text " + text); return true; }
}

public class SessionExecutionTests
{
    [Fact]
    public void AFocusedEditIsReviewedThenInsertedOnce() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Field.Range = (0, 3);
        session.Submit("type Hello there");
        var worker = session.Current;
        for (int i = 0; i < 50 && session.Pending == null; i++) await Task.Delay(1);
        Assert.Equal("Replace selection with “Hello there” in Notes", session.Pending?.Message);
        Assert.Empty(desktop.Field.Inserted);
        session.Approve();
        await worker.Settled(desktop.Clock);
        Assert.Equal(new[] { "Hello there" }, desktop.Field.Inserted);
        Assert.Equal("Typed “Hello there” in Notes", session.Reply?.Text);

        session.Submit("type Again");
        worker = session.Current;
        for (int i = 0; i < 50 && session.Pending == null; i++) await Task.Delay(1);
        session.DenyReview();
        await worker.Settled(desktop.Clock);
        Assert.Single(desktop.Field.Inserted);
        Assert.Equal(WorkerStatus.Cancelled, worker.Status);
    });

    [Fact]
    public void ANamedClickWithoutDesktopControlAsksForThePermission() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.CanControl = false;
        desktop.Controls.Add(new FakeControl { Name = "File" });
        session.Submit("click File");
        await session.Current.Settled(desktop.Clock);
        Assert.Equal("Turn on Desktop Control in Airglide → Permissions.", session.Status);
        Assert.Equal(0, desktop.Controls[0].Presses);
    });

    [Fact]
    public void VisionInputIsReviewedSentOnceAndObserved() => MainActor.Run(async () =>
    {
        var driver = new ScreenDriver();
        var (session, desktop, _) = Sessions.Make(new Profile { Model = "vision", Control = true, ScreenContext = true });
        desktop.CanCapture = true;
        var screen = new Desktop(1, new CGRect(0, 0, 1000, 800), driver: driver);
        desktop.Screen = screen;
        var model = session.Answering();
        model.Replies.Enqueue("""{"action":"click","x":0.5,"y":0.5,"message":"Open the menu"}""");
        model.Replies.Enqueue("""{"action":"done","message":"Opened the menu"}""");
        session.Submit("find the settings menu and select it");
        var worker = session.Current;
        for (int i = 0; i < 200 && session.Pending == null && worker.Running; i++) await Task.Delay(1);
        Assert.True(session.Pending != null, session.Status + " · " + worker.Progress + " · " + session.Reply?.Text);
        Assert.Empty(driver.Sent);
        session.Approve();
        for (int i = 0; i < 400 && worker.Running; i++)
        {
            desktop.Clock.Advance(100);
            await Task.Delay(5);
        }
        await worker.Finished();
        Assert.Equal("Opened the menu", session.Reply?.Text);
        Assert.Equal(new[] { "click 500,400" }, driver.Sent);
        Assert.Equal(2, model.Asked.Count);
        Assert.Contains("Open the menu", model.Asked[1]);
    });

    [Fact]
    public void UsageReportedWithAResponsePausesThatWorkerBeforeTheReplyIsRead() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make(new Profile { Model = "vision" });
        var model = session.Answering();
        model.Headers["x-ratelimit-limit-requests"] = "100";
        model.Headers["x-ratelimit-remaining-requests"] = "40";
        session.Submit("what is on screen");
        var worker = session.Current;
        for (int i = 0; i < 200 && worker.UsageResume == null; i++) await Task.Delay(1);
        Assert.Equal(WorkerStatus.Paused, worker.Status);
        Assert.Null(worker.Result);
        Assert.True(session.ResumeUsage(worker, UsageRecoveryAction.ContinueWork));
        await worker.Finished();
        Assert.Equal("model 1", session.Reply?.Text);
        Assert.Single(model.Asked);
    });
}
