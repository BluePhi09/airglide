namespace Airglide;

/// A request to open an app answers within its limit, even when the app's window is never confirmed.
public class OpenLimitTests
{
    static async Task Asked(FakeDesktop desktop, string call)
    {
        for (int i = 0; i < 200 && !desktop.Calls.Contains(call); i++) await Task.Delay(1);
        Assert.Contains(call, desktop.Calls);
    }

    [Theory]
    [InlineData(true, "Started Notepad. It is taking a while to show.")]
    [InlineData(false, "Couldn’t open Notepad in time. Try again.")]
    public void AnAppWhoseWindowIsNotConfirmedEndsTheRequestWithinTheLimit(bool starts, string reply) => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Gate = new();
        desktop.Starts = starts;
        session.Submit("open Notepad");
        var opening = session.Current;
        await Asked(desktop, "open Notepad");
        Assert.Equal("Opening Notepad", opening.Progress);

        desktop.Clock.Advance(session.OpenLimit.TotalMilliseconds - 1);
        await Task.Delay(5);
        Assert.True(opening.Running);
        desktop.Clock.Advance(1);
        await opening.Finished();
        Assert.False(opening.Running);
        Assert.Null(opening.Error);
        Assert.Equal(reply, session.Reply?.Text);

        // Its confirmation has stopped, and the next request opens its app as usual.
        desktop.Gate = null;
        session.Submit("open Calculator");
        await session.Current.Settled(desktop.Clock);
        Assert.Equal("open Calculator", session.Reply?.Text);
        Assert.Equal(new[] { "open Notepad", "open Calculator" }, desktop.Calls);
    });

    [Fact]
    public void ACalculationCalculatorDoesNotTakeEndsWithinTheLimit() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Gate = new();
        session.Submit("calculate 84 * 36");
        var entering = session.Current;
        await Asked(desktop, "direct calculate 84 * 36");
        Assert.Equal("Entering calculation", entering.Progress);

        desktop.Clock.Advance(session.CalculateLimit.TotalMilliseconds - 1);
        await Task.Delay(5);
        Assert.True(entering.Running);
        desktop.Clock.Advance(1);
        await entering.Finished();
        Assert.Null(entering.Error);
        Assert.Equal("Calculator didn’t take the sum in time. Try again.", session.Reply?.Text);

        desktop.Gate = null;
        session.Submit("calculate 2 + 2");
        await session.Current.Settled(desktop.Clock);
        Assert.Equal("direct calculate 2 + 2", session.Reply?.Text);
    });

    [Fact]
    public void AnAppConfirmedInTimeKeepsItsReply() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        session.Submit("open Notepad");
        await session.Current.Settled(desktop.Clock);
        Assert.Equal("open Notepad", session.Reply?.Text);
    });
}
