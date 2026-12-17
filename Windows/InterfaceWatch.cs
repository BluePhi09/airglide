using System.Windows.Threading;

namespace Airglide;

/// With --timings, a thread of its own notes in the log when the interface thread has not run a posted step for three
/// seconds, and when a task's step has been running for three seconds, each with the tasks and steps under way.
static class InterfaceWatch
{
    const int Limit = 3000;

    public static void Start(Dispatcher dispatcher, Session session, Timings timings)
    {
        var thread = new Thread(() =>
        {
            var noted = new HashSet<(Guid, string)>();
            var since = new Dictionary<Guid, (string Step, long At)>();
            var clock = Stopwatch.StartNew();
            while (!dispatcher.HasShutdownStarted)
            {
                var waited = Stopwatch.StartNew();
                var posted = dispatcher.InvokeAsync(() => { }, DispatcherPriority.Send);
                string? stalled = null;
                while (posted.Status != DispatcherOperationStatus.Completed && !dispatcher.HasShutdownStarted)
                {
                    Thread.Sleep(50);
                    if (stalled == null && waited.ElapsedMilliseconds >= Limit)
                        timings.Stalled("stall", waited.Elapsed, stalled = Doing(session));
                }
                if (stalled != null) timings.Stalled("stall", waited.Elapsed, stalled, ended: true);
                // A step that has been running for a while, once per step.
                foreach (var worker in Running(session))
                {
                    string step = worker.Progress;
                    if (!since.TryGetValue(worker.Id, out var known) || known.Step != step) since[worker.Id] = (step, clock.ElapsedMilliseconds);
                    else if (clock.ElapsedMilliseconds - known.At >= Limit && noted.Add((worker.Id, step)))
                        timings.Stalled("slow_step", TimeSpan.FromMilliseconds(clock.ElapsedMilliseconds - known.At), worker.Title + ": " + step);
                }
                Thread.Sleep(250);
            }
        }) { IsBackground = true, Name = "Airglide interface watch" };
        thread.Start();
    }

    // Read from this thread while the interface thread may change them, so a failed read only means nothing to say.
    static Worker[] Running(Session session)
    {
        try { return session.Workers.ToArray().Where(worker => worker.Running).ToArray(); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NullReferenceException) { return Array.Empty<Worker>(); }
    }

    static string Doing(Session session)
    {
        var running = Running(session);
        return running.Length == 0 ? "no task" : string.Join("; ", running.Select(worker => worker.Title + ": " + worker.Progress));
    }
}
