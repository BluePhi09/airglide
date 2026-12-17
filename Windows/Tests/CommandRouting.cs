using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Airglide;

public class CommandRouting
{
    [Fact]
    public void TestHistoryRequiresReviewBeforeDisplayingEarlierPrompts() => MainActor.Run(async () =>
    {
        var (session, _, _) = Sessions.Make();
        try
        {
            session.Submit("Can you hear me?");
            session.Submit("Show my task history");
            for (int i = 0; i < 100 && session.Pending == null; i++) await Task.Delay(10);
            var review = session.Pending;
            Assert.NotNull(review);
            Assert.DoesNotContain("hear me", review!.Message);
            Assert.Null(session.Reply);
            session.Approve();
            await session.Current.Finished();
            Assert.True(session.Reply?.Text.Contains("Can you hear me?") == true);
            Assert.Empty(session.Current.Previous);
            Assert.True(session.Current.LocalOnlyReply);
        }
        finally { session.Stop(); }
    });

    [Fact]
    public void TestDeniedReviewCancelsOnlyThatRequest() => MainActor.Run(async () =>
    {
        var (session, _, _) = Sessions.Make();
        session.Submit("Can you hear me?");
        var first = session.Current;
        session.Submit("Show my task history");
        for (int i = 0; i < 100 && session.Pending == null; i++) await Task.Delay(10);
        var waiting = session.PendingWorker;
        Assert.NotNull(waiting);
        Assert.Equal(WorkerStatus.WaitingForApproval, waiting!.Status);
        var task = waiting.Task;
        session.DenyReview();
        await task!.Value;
        Assert.Null(session.Pending);
        Assert.Equal(WorkerStatus.Cancelled, waiting.Status);
        Assert.Null(waiting.Result);
        Assert.Null(waiting.Error);
        Assert.Equal("I can read your message", first.Result?.Text);
        Assert.False(session.InputLane.Occupied);
        session.Stop();
    });

    [Fact]
    public void TestApprovalIsSpentOnTheTargetItWasGivenFor() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        session.Submit("Can you hear me?");
        session.Submit("Show my task history");
        for (int i = 0; i < 100 && session.Pending == null; i++) await Task.Delay(10);
        var waiting = session.PendingWorker!;
        Assert.Equal(waiting.Id, session.ReviewGate.ActiveWorkerID);
        Assert.Equal(session.Pending!.Message, session.ReviewGate.ActiveRequest?.ActionLabel);
        desktop.FrontProcess = 43;
        session.Approve();
        await waiting.Finished();
        Assert.Null(waiting.Result);
        Assert.NotNull(waiting.Error);
        Assert.Equal(WorkerStatus.Failed, waiting.Status);
        Assert.Null(session.Pending);
        session.Stop();
    });

    [Fact]
    public void TestSelectedRowsImportedAtomicallyIntoOneWorker() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        // A selection the person just asked to use is read without a review.
        async Task Import(string request, string rows)
        {
            desktop.Selected = rows;
            session.Submit(request);
            await session.Current.Finished();
            Assert.Null(session.Pending);
        }
        await Import("use selected calendar", "Review\tMonday\t09:30\t60");
        var worker = session.Current;
        await Import("use selected calendar", "Trip\tWed\t06:00\t30\nBad\tFri\t25:22\t10");
        Assert.Same(worker, session.Current);
        Assert.Equal(WorkerStatus.Failed, worker.Status);
        Assert.Equal(new[] { "Review" }, worker.Productivity.CalendarEvents.Select(item => item.Title));
        Assert.Equal(570, worker.Productivity.CalendarEvents[0].StartMinute);
        await Import("use selected inbox", "Alex\talex@example.invalid\tPlan\thttps://example.invalid\t90");
        Assert.Equal(new[] { "https://example.invalid" }, worker.Productivity.InboxMessages[0].Links);
        await Import("use selected analytics", "2026-01-01\tReport\t15\thttps://example.invalid");
        Assert.Equal(15, worker.Productivity.AnalyticsRows[0].Impressions);
        await Import("use selected contacts", "Alex\talex@example.invalid");
        Assert.Equal("Alex", worker.Productivity.Contacts[0].Name);
        Assert.Empty(new Worker().Productivity.CalendarEvents);

        // A selection that changes while a review is open is never used. Words heard only after the fix for
        // how speech recognition hears the chart import still ask.
        desktop.Selected = "Live\t2\nFixture\t44";
        session.Submit("Chart select the table.", true);
        for (int i = 0; i < 100 && session.Pending == null; i++) await Task.Delay(1);
        Assert.Equal("Read the selected text and use it locally · Chart select the table.", session.Pending?.Message);
        desktop.Selected = "Changed\t9";
        session.Approve();
        await session.Current.Finished();
        Assert.Equal("The selection changed. Check the document and try again.", session.Status);
        Assert.Equal(new[] { "Alex" }, worker.Productivity.Contacts.Select(contact => contact.Name));
        session.Stop();
    });

    [Fact]
    public void TestCorrectionSupersedesReviewAndLateApproval() => MainActor.Run(async () =>
    {
        var (session, _, _) = Sessions.Make();
        session.Submit("record a 3-second video of the animation for Kate");
        var first = session.Current;
        var oldTask = first.Task;
        for (int i = 0; i < 100 && session.Pending == null; i++) await Task.Delay(1);
        Assert.NotNull(session.Pending);
        session.Submit("Actually, can you hear me?", true);
        session.Approve();
        if (oldTask != null) await Task.WhenAny(oldTask.Value, Task.Delay(1000));
        Assert.Same(first, session.Current);
        Assert.Equal(WorkerStatus.Cancelled, first.History[0].Status);
        Assert.Null(session.Pending);
        Assert.Equal("Yes, I can hear you", session.Reply?.Text);
        session.Submit("Write that in red");
        Assert.Equal("#FF334F", session.Reply?.Style.Color);
        session.Submit("Make it way bigger");
        Assert.True(session.Reply?.Style.Scale > 1);
        session.Submit("Get rid of that");
        Assert.Null(session.Reply);
    });

    [Fact]
    public void TestConversationToolsRespectWorkerAndReviewBoundaries() => MainActor.Run(async () =>
    {
        var (session, _, _) = Sessions.Make();
        session.Submit("draw what we talk about in a graphical way, live");
        await session.Current.Finished();
        Assert.Null(session.Current.Error);
        var first = session.Current;
        session.Submit("add to diagram: Network under Speed", true);
        await first.Finished();
        Assert.True(session.Reply?.Text.Contains("Updated live diagram") == true, session.Status);
        session.Submit("Meanwhile, can you hear me?");
        Assert.NotSame(first, session.Current);
        Assert.Empty(session.Current.Visual.Diagram.Nodes);
        session.Submit("record a 3-second video of the animation for Kate");
        var recording = session.Current;
        for (int i = 0; i < 100 && session.Pending == null; i++) await Task.Delay(1);
        Assert.NotNull(session.Pending);
        session.DenyReview();
        await recording.Finished();
        Assert.Null(session.Pending);
        Assert.NotEmpty(first.Visual.Diagram.Nodes);
        Assert.Null(session.Current.Result);
        session.Stop();
    });

    [Fact]
    public void TestProviderUsagePausesOnlyAffectedWorkerAndPreservesNewDraft() => MainActor.Run(async () =>
    {
        var (session, _, _) = Sessions.Make();
        var worker = session.Current;
        worker.Draft = "Original";
        var metadata = ProviderLimitParser.ExtractMetadata(200, new Dictionary<string, string>
        {
            ["x-ratelimit-limit-requests"] = "100", ["x-ratelimit-remaining-requests"] = "40"
        }, Array.Empty<byte>(), Profile.Chat);
        var paused = session.HandleUsage(metadata, worker);
        for (int i = 0; i < 40 && worker.UsageResume == null; i++) await Task.Delay(10);
        Assert.NotNull(worker.UsageResume);
        Assert.Equal(WorkerStatus.Paused, worker.Status);
        Assert.Equal(60, worker.Allowance.ActivePause?.UsagePercent);
        worker.Draft = "Revised";
        Assert.True(session.ResumeUsage(worker, UsageRecoveryAction.ContinueWork));
        await paused;
        Assert.Equal("Revised", worker.Draft);
        Assert.Null(worker.UsageResume);
        Assert.Null(worker.Allowance.ActivePause);
        Assert.Equal(WorkerStatus.Running, worker.Status);
        var second = new Worker();
        var stopped = session.HandleUsage(metadata, second);
        for (int i = 0; i < 40 && second.UsageResume == null; i++) await Task.Delay(10);
        Assert.Equal(WorkerStatus.Paused, second.Status);
        second.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped);
        Assert.Null(second.UsageResume);
        Assert.Equal(WorkerStatus.Running, worker.Status);
    });

    [Fact]
    public void TestIndependentRequestsDoNotInheritConversation() => MainActor.Run(() =>
    {
        var (session, _, _) = Sessions.Make();
        session.Submit("Can you hear me?");
        session.Current.Previous.Add("Private context");
        session.Submit("Meanwhile, can you hear me?");
        Assert.DoesNotContain("Private context", session.Current.Previous);
        Assert.Equal(2, session.Workers.Count);
        var alpha = session.Workers[0];
        var beta = session.Current;
        alpha.BeginTask("Alpha");
        beta.BeginTask("Beta");
        session.Submit("Stop the first task");
        Assert.Same(beta, session.Current);
        Assert.Equal(WorkerStatus.Running, beta.Status);
        Assert.Equal("", session.Status);
        Assert.Equal(WorkerStatus.Cancelled, alpha.Status);
        Assert.Equal("Stopped", alpha.Progress);
        var notice = StatusPresentation.Resolve(
            workerTitle: alpha.Title, workerProgress: alpha.Progress, workerRunning: alpha.Running,
            workerError: alpha.Error, sessionStatus: session.Status, selected: false, team: true, folded: true,
            pending: null, listening: false, speaking: false, synthesizing: false, previewing: false,
            workerCancelled: alpha.Status == WorkerStatus.Cancelled);
        Assert.True(notice.ShowBadge);
        Assert.True(notice.ShowDismiss);
        Assert.Equal("Stopped · Alpha", notice.Caption);
        return Task.CompletedTask;
    });

    [Fact]
    public void TestSessionVoiceToTypedChannelSteering() => MainActor.Run(async () =>
    {
        var (session, desktop, speech) = Sessions.Make();
        session.ToggleMic();
        speech.Hear!("Can you hear me?", true);
        desktop.Clock.Advance(900);
        await Task.Yield();
        Assert.Equal("Yes, I can hear you", session.Reply?.Text);
        // A typed follow-up restyles the spoken reply while the microphone stays on.
        session.Submit("make it red");
        Assert.True(session.Listening);
        Assert.Equal("Yes, I can hear you", session.Reply?.Text);
        Assert.Equal("#FF334F", session.Reply?.Style.Color);
        // A typed correction beats a spoken hypothesis whose final arrives late.
        var late = speech.Hear!;
        late("open notepad", false);
        session.Submit("Can you hear me?");
        late("open notepad", true);
        desktop.Clock.Advance(2000);
        await Task.Yield();
        Assert.Single(session.Workers);
        Assert.Equal("I can read your message", session.Reply?.Text);
        Assert.Empty(desktop.Calls);
        session.Submit("Meanwhile, can you hear me?");
        Assert.Equal(2, session.Workers.Count);
        session.Stop();
    });
}
