namespace Airglide;

public class SelectedTableChartTests
{
    // "Chart select the table" is read as the chart import only after a fix for how speech recognition hears it.
    // Words heard only after that fix are reviewed, which leaves a review open in which the window or the selection can change.
    const string Heard = "Chart select the table";

    static async Task<Worker> Ask(Session session, string request = "Chart selected table", bool spoken = false)
    {
        session.Submit(request, spoken);
        for (int i = 0; i < 200 && session.Pending == null && session.Current.Running; i++) await Task.Delay(1);
        return session.Current;
    }

    [Fact]
    public void AnAllowedTableIsChartedOnceForTheWindowItWasReadFrom() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Selected = "Status, Count\nLive, 2\nFixture, 44";
        // Asked for in so many words, the selection is read and charted without a review.
        var typed = await Ask(session);
        await typed.Finished();
        Assert.Null(session.Pending);
        Assert.Equal(new[] { "direct Chart selected table" }, desktop.Calls);
        desktop.Calls.Clear();
        var worker = await Ask(session, Heard, true);
        Assert.Equal("Read the selected text and use it locally · " + Heard, session.Pending?.Message);
        var bound = session.ReviewGate.ActiveRequest?.TargetFingerprint;
        Assert.Equal(desktop.Fingerprint(), bound);
        Assert.Empty(desktop.Calls);
        session.Approve();
        await worker.Finished();
        Assert.Equal(new[] { "direct " + Heard }, desktop.Calls);
        Assert.Equal(WorkerStatus.Completed, worker.Status);
        Assert.Null(session.Pending);
    });

    [Fact]
    public void AnotherWindowInFrontAfterAllowOnceStopsTheChart() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Selected = "Live\t2\nFixture\t44";
        var worker = await Ask(session, Heard, true);
        Assert.NotNull(session.Pending);
        desktop.FrontProcess = 43;
        session.Approve();
        await worker.Finished();
        Assert.Equal("The target window or control changed after approval. Action stopped.", worker.Error);
        Assert.Equal(WorkerStatus.Failed, worker.Status);
        Assert.Empty(desktop.Calls);
    });

    [Fact]
    public void ASelectionWithoutNumbersSaysSoAndDrawsNothing() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Selected = "Live\nFixture";
        var worker = await Ask(session);
        session.Approve();
        await worker.Finished();
        Assert.Equal(ChartText.NoNumbers, worker.Error);
        Assert.Equal(ChartText.NoNumbers, session.Status);
        Assert.Empty(desktop.Calls);
    });

    [Fact]
    public void ATableChangedDuringTheReviewIsNotCharted() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Selected = "Live 2\nFixture 44";
        var worker = await Ask(session, Heard, true);
        Assert.NotNull(session.Pending);
        desktop.Selected = "Live 2\nFixture 45";
        session.Approve();
        await worker.Finished();
        Assert.Equal("The selection changed. Check the document and try again.", worker.Error);
        Assert.Empty(desktop.Calls);
    });
}
