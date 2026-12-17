namespace Airglide;

/// With --timings, a stall of the interface thread is written with the step that was running.
public class InterfaceStallTests
{
    [Fact]
    public void AStallNamesTheStepThatWasRunning()
    {
        var log = new StringWriter();
        var now = TimeSpan.Zero;
        var timings = new Timings(log, () => now, new DateTime(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc));
        now = TimeSpan.FromSeconds(4);
        timings.Stalled("stall", TimeSpan.FromMilliseconds(3050), "Open Calculator.: Opening Calculator");
        timings.Stalled("stall", TimeSpan.FromMilliseconds(98257), "Open Calculator.: Opening Calculator", ended: true);
        var lines = log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r')).ToArray();
        Assert.EndsWith("mark=stall ms=3050 doing=\"Open Calculator.: Opening Calculator\"", lines[^2]);
        Assert.EndsWith("mark=stall ms=98257 ended=true doing=\"Open Calculator.: Opening Calculator\"", lines[^1]);
    }
}
