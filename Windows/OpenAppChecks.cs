#if DEBUG
using System.Windows.Threading;

namespace Airglide;

static class OpenAppChecks
{
    static readonly string[] calculators = { "win32calc", "CalculatorApp", "Calculator", "calc" };

    /// The first app opened while the app index is read again, as at the start of a session: the request
    /// answers within its limit, and the interface thread keeps running the whole time.
    [Check]
    static async Task OpeningAnAppNeverHoldsTheInterface()
    {
        if (calculators.Any(name => Process.GetProcessesByName(name).Length > 0))
        {
            Checks.Skip("Calculator is already open here, so the first launch is not checked");
            return;
        }
        var began = DateTime.Now.AddSeconds(-1);
        var bar = new Bar(new());
        var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(20) };
        try
        {
            var session = bar.Session;
            bar.Display.Screen = Forms.Screen.PrimaryScreen!.Bounds;
            var ticks = Stopwatch.StartNew();
            long gap = 0;
            timer.Tick += (_, _) => { gap = Math.Max(gap, ticks.ElapsedMilliseconds); ticks.Restart(); };
            timer.Start();
            var clock = Stopwatch.StartNew();
            session.Submit("open Calculator");
            var worker = session.Current;
            // As at the start of a session, the app index is still being read while the app opens.
            await Checks.Until(() => worker.Progress == "Opening Calculator" || !worker.Running, 5000);
            AppCatalog.InvalidateCache();
            await Checks.Until(() => !worker.Running, 60000);
            long replied = clock.ElapsedMilliseconds;
            timer.Stop();
            string reply = worker.Error ?? session.Reply?.Text ?? session.Status;
            if (reply.Contains("isn’t installed"))
            {
                Checks.Skip("Calculator is not installed here: " + reply);
                return;
            }
            Checks.Check(reply is "Opened Calculator" or "Switched to Calculator" or "Started Calculator. It is taking a while to show." &&
                replied < 7000, $"Opening Calculator answers within its limit ({replied} ms: {reply})");
            Checks.Check(gap < 500, $"The interface keeps running while an app opens (longest pause {gap} ms)");
        }
        finally
        {
            timer.Stop();
            bar.Dispose();
            Calculator.CloseStartedSince(began);
        }
    }
}
#endif
