using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Airglide;

/// Time that only moves when a test says so. Waits come due in order as it advances.
sealed class FakeClock
{
    public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    readonly List<(DateTimeOffset Due, TaskCompletionSource Wake)> timers = new();

    public Task Sleep(int milliseconds, CancellationToken token)
    {
        var wake = new TaskCompletionSource();
        timers.Add((Now + TimeSpan.FromMilliseconds(milliseconds), wake));
        token.Register(() => wake.TrySetCanceled(token));
        return wake.Task;
    }

    public void Advance(double milliseconds)
    {
        var target = Now + TimeSpan.FromMilliseconds(milliseconds);
        while (timers.Where(timer => timer.Due <= target).OrderBy(timer => timer.Due).ToList() is { Count: > 0 } due)
        {
            timers.Remove(due[0]);
            if (due[0].Due > Now) Now = due[0].Due;
            due[0].Wake.TrySetResult();
        }
        Now = target;
    }
}

sealed class FakeDesktop : ISessionDesktop
{
    public readonly FakeClock Clock = new();
    public readonly List<string> Calls = new();
    public TaskCompletionSource<Result>? Gate;
    public bool FullScreen;
    public string? Front { get; set; }
    public CGSize Size => new(1000, 800);
    public string? ActiveApp => Front;
    public bool MovieMode { get; set; }

    SessionWork Work(string name, string progress = "") => async (worker, token) =>
    {
        Calls.Add(name);
        if (progress.Length > 0) worker.Progress = progress;
        if (Gate != null) return await Gate.Task.WaitAsync(token);
        return new(name);
    };

    public SessionWork OnSide(string prompt, Reply? last, Profile? profile, DesktopDisplay display) =>
        Work("side " + display.Id + " " + prompt);
    public string? MovieFile => null;

    public bool CanControl { get; set; } = true;
    public bool CanCapture { get; set; }
    public Desktop Screen = new(1, new CGRect(0, 0, 1000, 800));
    public readonly List<FakeControl> Controls = new();
    public FakeSelection Field = new();
    public Desktop Display(Worker worker) => Screen;
    public string Title = "";
    public Workspace Read(Desktop display) => new(FrontProcess, Front ?? "Notes", Front,
        new[] { new AppWindowState(FrontProcess, 7, new CGRect(0, 0, 1000, 800), Title) });
    public bool Unchanged(Desktop display) => true;
    public void ReleaseBar(Worker worker) { }
    public void SetBarVisible(Worker worker, bool visible) { }
    public bool InFront(AppTarget target, Desktop display) => false;
    public Task<Result> Open(AppTarget target, Desktop display, CancellationToken token) =>
        Work("open " + target.Name)(new Worker(), token);
    /// Whether Windows starts the app at once; its window still waits for the gate.
    public bool Starts = true;
    public Task<Result> Open(AppTarget target, Desktop display, Action started, CancellationToken token)
    {
        if (Starts) started();
        return Open(target, display, token);
    }
    /// How many searches still come back empty, as a window does that could not be read in time.
    public int EmptyScans;
    public int Scans;
    public Task<IReadOnlyList<ISessionControl>> Scan(int pid, Desktop display, string? label, CancellationToken token)
    {
        Scans++;
        return Task.FromResult<IReadOnlyList<ISessionControl>>(EmptyScans-- > 0 ? new List<ISessionControl>() : Controls
            .Where(control => label == null || control.Name.Equals(label, StringComparison.OrdinalIgnoreCase)).ToList());
    }
    public Task<ISessionControl?> Locate(string prompt, Desktop display, int pid, CancellationToken token) =>
        Task.FromResult<ISessionControl?>(Controls.FirstOrDefault(control => prompt.Contains(control.Name)));
    public string Context(IReadOnlyList<ISessionControl> controls, CGRect display) =>
        string.Concat(controls.Select((control, index) => $"\n{index + 1} {control.Role} {control.Name}"));
    public ISessionControl? Target(Step step, IReadOnlyList<ISessionControl> controls, CGRect display) =>
        step.Control is int id ? controls[id - 1] : null;
    public Task<object> Observe(ISessionControl control, Workspace workspace, CancellationToken token) =>
        Task.FromResult<object>(((FakeControl)control).Presses);
    public ISessionSelection Selection(int pid, Desktop display) => Field;
    /// Runs a local tool instead of recording it, when a test needs what the tool leaves behind.
    public Func<Step, Worker, Result>? Tool;
    public Task<Result> Perform(Step command, Worker worker, Desktop display, CancellationToken token) =>
        Tool != null ? Task.FromResult(Tool(command, worker)) : Work("direct " + worker.Title)(worker, token);
    public DesktopDisplay Placement(Desktop display) => new(display.Id, display.Bounds, display.Frame);
    public string Selected = "";
    public Task<string> SelectedText(Desktop display, CancellationToken token) => Task.FromResult(Selected);
    public readonly List<string> Revealed = new();
    public void Reveal(string path) => Revealed.Add(path);
    public Task<TranslationResult> Translate(string text, string language, Profile? config, CancellationToken token) =>
        Task.FromResult(new TranslationResult(text, "English", language + ": " + text, null, null));

    public int FrontProcess = 42;
    public TargetFingerprint Fingerprint(string? controlName = null, CGRect? controlFrame = null) =>
        new(FrontProcess, Front, 7, controlName, controlFrame);
    public ReviewContext ReviewContext(string prompt, Profile? profile, TargetFingerprint target, bool automatic) =>
        new(prompt, profile?.Kind ?? ReviewPolicy.Demo, Front, Front, TargetFingerprint: target, AutomaticActionsEnabled: automatic);
    public bool SetFullScreen(bool enabled)
    {
        if (FullScreen == enabled) return false;
        FullScreen = enabled;
        return true;
    }
}

sealed class FakeControl : ISessionControl
{
    public string Name { get; init; } = "";
    public string Role { get; init; } = "Button";
    public CGRect Frame { get; init; } = new(100, 100, 80, 30);
    public int Presses;
    public Step Click(CGRect display) => new("click", X: Frame.MidX / display.Width, Y: Frame.MidY / display.Height);
    public Task Press(int pid, CancellationToken token = default)
    {
        Presses++;
        return Task.CompletedTask;
    }
}

sealed class FakeSelection : ISessionSelection
{
    public (int Location, int Length) Range { get; set; }
    public string Value { get; set; } = "";
    public readonly List<string> Inserted = new();
    public void Verify(int pid) { }
    public Task Insert(string text, int pid, CancellationToken token)
    {
        Inserted.Add(text);
        return Task.CompletedTask;
    }
}

sealed class FakeSpeech : Dictation
{
    public int Starts, Stops;
    public readonly List<string> Typed = new();
    public Locale? Locale;
    public Action<string, bool>? Hear;
    public Action<double>? Level;
    public Action<string>? Fail;
    public Task Start(Action<string, bool> onText, Action<double> onLevel, Action<string> onError, CancellationToken token = default)
    {
        Starts++;
        Hear = onText;
        Level = onLevel;
        Fail = onError;
        return Task.CompletedTask;
    }
    public void Stop() => Stops++;
    public void SetLocale(Locale? locale) => Locale = locale;
    public void NotifyTypedInput(string text) => Typed.Add(text);
}

sealed class FakeVoice : SpeechSynthesizing, AudioPlaying
{
    public readonly List<string> Spoken = new();
    public TaskCompletionSource? Playing;
    public Task<byte[]> Audio(string text, SpeechSettings settings, CancellationToken token = default)
    {
        Spoken.Add(text);
        return Task.FromResult(new byte[] { 1 });
    }
    public async Task Play(byte[] data, Action<double> onLevel, CancellationToken token = default)
    {
        onLevel(.4);
        if (Playing != null) await Playing.Task.WaitAsync(token);
    }
}

static class Sessions
{
    public static (Session session, FakeDesktop desktop, FakeSpeech speech) Make(Profile? launch = null, FakeVoice? voice = null)
    {
        var desktop = new FakeDesktop();
        var speech = new FakeSpeech();
        voice ??= new FakeVoice();
        var narration = new SpeechOutput(new SpeechSettings(), new UserDefaults(), () => Task.FromResult<SpeechSynthesizing>(voice),
            voice, cooldown: TimeSpan.Zero);
        var session = new Session(desktop, speech, new Preferences(), new UserDefaults(), narration: narration)
        {
            LaunchSettings = launch,
            Sleep = desktop.Clock.Sleep,
            Now = () => desktop.Clock.Now,
            Display = new DesktopDisplay(1, Area(0), Area(0)),
            Topology = Displays(false),
            Apps = () => AppCatalog.Merged(Array.Empty<AppEntry>(), Array.Empty<AppEntry>(), AppCatalog.BuiltInKnown)
        };
        return (session, desktop, speech);
    }

    static CGRect Area(double x) => new(x, 0, 1000, 800);

    public static DisplayTopology Displays(bool second)
    {
        var all = new List<DisplayDescriptor> { new(1, Area(0), Area(0), isMain: true) };
        if (second) all.Add(new(2, Area(1000), Area(1000)));
        return new DisplayTopology(all);
    }

    public static async Task Finished(this Worker worker)
    {
        if (worker.Task is { } task) await task.Value;
    }

    /// Lets time pass until the worker is done, for work that paces itself on the clock.
    public static async Task Settled(this Worker worker, FakeClock clock)
    {
        for (int i = 0; i < 400 && worker.Running; i++)
        {
            clock.Advance(100);
            await Task.Delay(1);
        }
        Assert.False(worker.Running, worker.Title + " · " + worker.Progress);
        await worker.Finished();
    }

    /// Answers the session's model requests with the replies queued on the model.
    public static FakeModel Answering(this Session session)
    {
        var model = new FakeModel();
        session.LoadProvider = (profile, token) => Task.FromResult(new Provider(profile, "key", new HttpClient(model)));
        return model;
    }
}

/// A chat model that answers with queued actions, or "model N" when none is queued.
sealed class FakeModel : HttpMessageHandler
{
    public readonly List<string> Asked = new();
    public readonly Queue<string> Replies = new();
    public readonly Dictionary<string, string> Headers = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Asked.Add(request.Content == null ? "" : await request.Content.ReadAsStringAsync(token));
        string action = Replies.Count > 0 ? Replies.Dequeue()
            : new JsonObject { ["action"] = "done", ["message"] = "model " + Asked.Count }.ToJsonString();
        var message = new JsonObject { ["finish_reason"] = "stop", ["message"] = new JsonObject { ["content"] = action } };
        var body = new JsonObject { ["choices"] = new JsonArray(message) };
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString()) };
        foreach (var (name, value) in Headers) response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }
}

public class SessionTests
{
    [Fact]
    public void TypedRequestClearsTheDraftAndReachesAReply() => MainActor.Run(async () =>
    {
        var (session, _, _) = Sessions.Make();
        int folds = 0, changes = 0;
        session.ReleaseBar = () => folds++;
        session.Changed += () => changes++;
        session.Draft = "Can you hear me?";
        session.Expand();
        session.Submit(" Can you hear me? ");
        await session.Current.Finished();
        Assert.Equal("", session.Draft);
        Assert.True(session.Compact);
        Assert.Equal(1, folds);
        Assert.True(changes > 0);
        Assert.Equal("I can read your message", session.Reply?.Text);
        Assert.Equal(new[] { "Can you hear me?", "I can read your message" }, session.Current.Previous);
        Assert.Equal(WorkerStatus.Completed, session.Current.Status);
        Assert.False(session.Running);
        Assert.Equal("", session.Status);
    });

    [Fact]
    public void SpokenRequestKeepsTheDraftAndAnswersAloud() => MainActor.Run(async () =>
    {
        var voice = new FakeVoice();
        var (session, _, _) = Sessions.Make(voice: voice);
        session.SetOutput(new SpeechSettings { Enabled = true });
        session.Draft = "half typed";
        session.Submit("Can you hear me?", true);
        await session.Narration.WaitUntilIdle();
        Assert.Equal("half typed", session.Draft);
        Assert.Equal("Yes, I can hear you", session.Reply?.Text);
        Assert.Equal(new[] { "Yes, I can hear you" }, voice.Spoken);
        session.SetOutput(new SpeechSettings { Enabled = true, Mode = SpeechSelectionMode.SelectedOnly });
        session.Submit("Can you hear me?", true);
        await session.Narration.WaitUntilIdle();
        Assert.Single(voice.Spoken);
        session.Submit("Read that aloud.");
        await session.Narration.WaitUntilIdle();
        Assert.Equal(2, voice.Spoken.Count);
        session.Stop();
        session.Submit("Read it aloud");
        Assert.Equal("Choose a reply first.", session.Status);
    });

    [Fact]
    public void RequestsAreResolvedInOrder() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        session.Topology = Sessions.Displays(true);
        desktop.Controls.Add(new FakeControl { Name = "File" });
        var expected = new (string prompt, string reply)[]
        {
            ("open notepad on the other screen", "side 2 open notepad"), ("open notepad", "open Notepad"),
            ("click File", "Pressed File · Notes changed"),
            ("calculate 2+2", "direct calculate 2+2"), ("where is File", "Located File")
        };
        foreach (var (prompt, reply) in expected)
        {
            session.Stop();
            session.Submit(prompt);
            // A press is reviewed first. Nothing is pressed until it is allowed.
            for (int i = 0; i < 50 && session.Pending == null && session.Current.Running; i++) await Task.Delay(1);
            if (session.Pending != null)
            {
                Assert.Equal(0, desktop.Controls[0].Presses);
                session.Approve();
            }
            await session.Current.Settled(desktop.Clock);
            Assert.Equal(reply, session.Reply?.Text);
        }
        Assert.Equal(1, desktop.Controls[0].Presses);
        var (vision, screen, _) = Sessions.Make(new Profile { Model = "vision" });
        var model = vision.Answering();
        vision.Submit("what is on screen");
        await vision.Current.Finished();
        Assert.Equal("model 1", vision.Reply?.Text);
        vision.Submit("and now");
        await vision.Current.Finished();
        Assert.Equal("model 2", vision.Reply?.Text);
        Assert.Contains("model 1", model.Asked[1]);
        vision.Submit("open notepad");
        await vision.Current.Finished();
        Assert.Equal("open Notepad", vision.Reply?.Text);
        vision.Submit("calculate 1+1");
        await vision.Current.Finished();
        Assert.Equal("1+1 = 2", vision.Reply?.Text);
        Assert.Equal(new[] { "open Notepad" }, screen.Calls);
    });

    [Fact]
    public void LocalProfilesPlanToolsAndTakeMovieFollowUps() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make(Profile.Local);
        var model = session.Answering();
        model.Replies.Enqueue("""{"action":"document","title":"Notes","text":"Hello"}""");
        session.Submit("write a note");
        await session.Current.Finished();
        Assert.Equal("direct write a note", session.Reply?.Text);
        Assert.Single(model.Asked);
        // A movie edit goes to the assistant's own editor, which needs a clip first.
        session.Submit("zoom in");
        var editor = session.Current;
        Assert.True(editor.Editing);
        await editor.Finished();
        Assert.Equal("Open the editor first.", session.Status);
        Assert.Equal(new[] { "direct write a note" }, desktop.Calls);
        session.Submit("Can you hear me?");
        session.Submit("Okay, get rid of that.");
        Assert.Null(session.Reply);
    });

    [Fact]
    public void OfflineRequestsThatNeedAModelAskForOne() => MainActor.Run(() =>
    {
        var (session, _, _) = Sessions.Make();
        int opened = 0;
        session.OpenSettings = () => opened++;
        session.Submit("what is on screen", true);
        Assert.Equal(Session.NeedsModel, session.Status);
        Assert.Equal(0, opened);
        Assert.Empty(session.Workers);
        session.Submit("what is on screen");
        Assert.Equal(1, opened);
        Assert.Equal("what is on screen", session.Draft);
        return Task.CompletedTask;
    });

    [Fact]
    public void OtherScreenNeedsASecondDisplay() => MainActor.Run(() =>
    {
        var (session, _, _) = Sessions.Make();
        session.Submit("Open that on the other screen.");
        Assert.StartsWith("Connect a second", session.Status);
        Assert.Empty(session.Workers);
        session.Submit(" on the other screen");
        Assert.Equal("What should I open on the other screen?", session.Status);
        return Task.CompletedTask;
    });

    [Fact]
    public void ReplyEditsStayLocal() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        session.Submit("Can you hear me?", true);
        await session.Current.Finished();
        session.Submit("make it red");
        session.Submit("make it way bigger");
        Assert.Equal("#FF334F", session.Reply!.Style.Color);
        Assert.True(session.Reply.Style.Size > 1);
        Assert.Equal(2, session.Current.Previous.Count);
        session.Submit("Okay, get rid of that.");
        Assert.Null(session.Reply);
        Assert.Empty(desktop.Calls);
    });

    [Fact]
    public void BusyAssistantForksAnotherAndKeepsWorking() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        int layouts = 0;
        session.UpdatePanels = () => layouts++;
        desktop.Gate = new();
        session.Submit("calculate 1+1");
        var first = session.Current;
        first.Previous.Add("Earlier turn");
        Assert.True(first.Running);
        Assert.Equal(Tools.Progress("calculate"), first.Progress);
        // A hearing check while busy is answered at once, without another assistant.
        session.Submit("Can you hear me?");
        Assert.Single(session.Workers);
        Assert.Equal("I can read your message", session.Status);
        // A plain request waits its turn on the busy assistant.
        session.Submit("calculate 2+2");
        Assert.Single(session.Workers);
        Assert.Equal("Next: calculate 2+2", session.Status);
        session.Submit("calculate 3+3");
        session.Submit("calculate 4+4");
        Assert.Equal("Next: calculate 2+2 · 3 waiting", session.Status);
        session.Submit("calculate 5+5");
        Assert.Equal(WorkerCoordinator.QueueFull, session.Status);
        Assert.Equal(3, first.Waiting.Count);
        // An explicit parallel cue still starts another one.
        session.Submit("While you are doing that, hear me", true);
        Assert.Equal(2, session.Workers.Count);
        Assert.Equal(2, layouts);
        Assert.DoesNotContain("Earlier turn", session.Current.Previous);
        Assert.Equal("Yes, I can hear you", session.Reply?.Text);
        session.Submit("In parallel, can you hear me");
        session.Submit("In parallel, can you hear me");
        Assert.Equal(3, session.Workers.Count);
        session.Select(session.Workers[1]);
        desktop.Gate.SetResult(new("5"));
        await first.Finished();
        // The finished task starts the next one on the same assistant, until none is waiting.
        Assert.Equal(WorkerStatus.Completed, first.History[0].Status);
        Assert.Equal(new[] { "direct calculate 1+1", "direct calculate 2+2", "direct calculate 3+3", "direct calculate 4+4" },
            desktop.Calls);
        Assert.Equal("5", first.Result?.Text);
        Assert.Empty(first.Waiting);
        session.Stop();
        Assert.Empty(session.Workers);
        Assert.Single(session.Assistants);
        Assert.Null(session.Reply);
    });

    [Fact]
    public void AtThreeAssistantsAFinishedOneIsReusedOrTheRequestIsRefused() => MainActor.Run(() =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Gate = new();
        session.Submit("calculate 1+1");
        session.Submit("in parallel, calculate 2+2");
        session.Submit("in parallel, can you hear me");
        Assert.Equal(3, session.Workers.Count);
        var idle = session.Workers[2];
        session.Submit("in parallel, calculate 3+3");
        Assert.Equal(3, session.Workers.Count);
        Assert.Same(idle, session.Current);
        Assert.True(idle.Running);
        session.Submit("in parallel, calculate 4+4");
        Assert.Equal(WorkerCoordinator.AtCapacity, session.Status);
        Assert.Equal(3, session.Workers.Count);
        session.Stop();
        return Task.CompletedTask;
    });

    [Fact]
    public void FinishedExtraAssistantsCloseThemselvesUnlessStillInUse() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        async Task Pass(int milliseconds)
        {
            for (int passed = 0; passed < milliseconds; passed += 100)
            {
                desktop.Clock.Advance(Math.Min(100, milliseconds - passed));
                await Task.Delay(1);
            }
        }
        desktop.Gate = new();
        session.Submit("calculate 1+1");
        var primary = session.Current;
        session.Submit("Meanwhile, can you hear me?");
        var extra = session.Current;
        Assert.Equal(2, session.Workers.Count);
        Assert.Equal(TimeSpan.FromSeconds(8), Session.CloseDelay(extra));
        await Pass(7900);
        Assert.Contains(extra, session.Workers);
        // The pointer over its bar keeps it, and for three seconds after it leaves.
        session.Hover(extra, true);
        await Pass(5000);
        Assert.Contains(extra, session.Workers);
        session.Hover(extra, false);
        await Pass(2000);
        Assert.Contains(extra, session.Workers);
        await Pass(2000);
        await Task.Yield();
        Assert.DoesNotContain(extra, session.Workers);
        Assert.Contains(session.Snapshot().Historical, entry => entry.Prompt.Contains("hear me"));
        // The first assistant never closes itself.
        desktop.Gate.SetResult(new("2"));
        await primary.Finished();
        await Pass(60000);
        Assert.Contains(primary, session.Workers);
        // A new task or a click on the mark cancels a pending close; a draft in the composer keeps it open.
        session.Submit("Meanwhile, can you hear me?");
        var kept = session.Current;
        session.KeepOpen(kept);
        await Pass(20000);
        Assert.Contains(kept, session.Workers);
        session.Submit("Meanwhile, can you hear me?");
        var drafting = session.Current;
        drafting.Draft = "write a";
        await Pass(20000);
        Assert.Contains(drafting, session.Workers);
        drafting.Draft = "";
        // Checked again every three seconds while something keeps it open.
        await Pass(3000);
        await Task.Yield();
        Assert.DoesNotContain(drafting, session.Workers);
        Assert.True(Session.CloseDelay(new Worker { Result = new Reply(new string('x', 1000)) }) == TimeSpan.FromSeconds(30));
        session.Stop();
    });

    static async Task Pass(FakeDesktop desktop, int milliseconds)
    {
        for (int passed = 0; passed < milliseconds; passed += 100)
        {
            desktop.Clock.Advance(Math.Min(100, milliseconds - passed));
            await Task.Delay(1);
        }
        await Task.Yield();
    }

    [Fact]
    public void AnExtraAssistantStaysOpenWhileItStillShowsOrPlaysSomething() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Gate = new();
        session.Submit("calculate 1+1");

        // Live translation keeps it open; it closes within a check once translation stops.
        session.Submit("Meanwhile, can you hear me?");
        var translating = session.Current;
        translating.Translation = translating.Translation.Apply(new TranslationCommand.Enable("Spanish"));
        Assert.True(translating.HasLiveOutput);
        await Pass(desktop, 40000);
        Assert.Contains(translating, session.Workers);
        translating.Translation = translating.Translation.Apply(new TranslationCommand.Disable());
        await Pass(desktop, 3000);
        Assert.DoesNotContain(translating, session.Workers);

        // Coaching it still shows keeps it open.
        session.Submit("Meanwhile, can you hear me?");
        var coaching = session.Current;
        session.Annotations.ShowCoaching("Press Save", workerID: coaching.Id);
        await Pass(desktop, 40000);
        Assert.Contains(coaching, session.Workers);
        session.Annotations.DismissWorker(coaching.Id);
        await Pass(desktop, 3000);
        Assert.DoesNotContain(coaching, session.Workers);

        // Media it started keeps it open while it plays.
        session.Submit("Meanwhile, can you hear me?");
        var playing = session.Current;
        var transport = new ClockMediaTransport(() => desktop.Clock.Now.ToUnixTimeMilliseconds() / 1000.0);
        playing.Media = new PlaybackTools(player: new LocalAVMediaPlayer(new LocalMediaVault(), transport));
        await transport.Open(new Uri("file:///song.mp3"), 600);
        transport.Play();
        Assert.True(playing.HasLiveOutput);
        await Pass(desktop, 40000);
        Assert.Contains(playing, session.Workers);
        transport.Pause();
        await Pass(desktop, 3000);
        Assert.DoesNotContain(playing, session.Workers);
        session.Stop();
    });

    [Fact]
    public void AtTheCapOnlyAFreeExtraIsReusedAndItStartsOver() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Gate = new();
        session.Submit("calculate 1+1");
        session.Submit("in parallel, calculate 2+2");
        session.Submit("in parallel, can you hear me");
        var extra = session.Workers[2];
        Assert.False(extra.Running);
        extra.Previous.Add("Earlier turn");

        // Spoken, so the selected field keeps its words; a typed request would take them.
        void Refused()
        {
            session.Submit("in parallel, calculate 3+3", true);
            Assert.Equal(WorkerCoordinator.AtCapacity, session.Status);
            Assert.False(extra.Running);
            Assert.Equal(3, session.Workers.Count);
        }
        // Live output, the pointer, and words in its field each keep it from being reused.
        extra.Translation = extra.Translation.Apply(new TranslationCommand.Enable("Spanish"));
        Refused();
        extra.Translation = extra.Translation.Apply(new TranslationCommand.Disable());
        session.Hover(extra, true);
        Refused();
        session.Hover(extra, false);
        session.Select(extra);
        extra.Draft = "write a";
        Refused();
        extra.Draft = "";
        session.Annotations.ShowCoaching("Press Save", workerID: extra.Id);
        Refused();
        session.Annotations.DismissWorker(extra.Id);

        // A free extra takes the request and starts over like a new assistant.
        session.Submit("in parallel, calculate 3+3");
        Assert.Same(extra, session.Current);
        Assert.True(extra.Running);
        Assert.Empty(extra.Previous);
        Assert.Null(extra.Result);
        Assert.False(extra.Translation.Active);
        Assert.Equal("calculate 3+3", extra.CorrectionTarget?.Objective);
        session.Stop();
        await Task.Yield();
    });

    [Fact]
    public void ACorrectionReplacesTheTaskAndKeepsWhatWaits() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Gate = new();
        session.Submit("calculate 1+1");
        var worker = session.Current;
        session.Submit("calculate 2+2");
        Assert.Single(worker.Waiting);
        // The correction stops the task in hand and runs in its place; the waiting request stays.
        session.Submit("actually calculate 9+9");
        Assert.True(worker.Running);
        Assert.Equal("calculate 9+9", worker.Title);
        Assert.Single(worker.Waiting);
        // A correction that starts nothing still lets the queue run.
        session.Submit("actually");
        Assert.True(worker.Running);
        Assert.Equal("calculate 2+2", worker.Title);
        Assert.Empty(worker.Waiting);
        session.Stop();
        await Task.Yield();
    });

    [Fact]
    public void AnExportGoesToTheMovieOnlyWhenOneIsMeant() => MainActor.Run(() =>
    {
        var (session, _, _) = Sessions.Make(Profile.Local);
        session.Answering();
        session.Submit("Export diagram as PINGE.");
        Assert.False(session.Current.Editing);
        session.Stop();
        session.Submit("Export the movie as Fixture");
        Assert.True(session.Current.Editing);
        session.Stop();
        return Task.CompletedTask;
    });

    [Fact]
    public void ANamedAppMatchesItsWindowTitleOrName() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Controls.Add(new FakeControl { Name = "New Tab" });
        desktop.Front = "msedge";
        desktop.Title = "Start - Microsoft Edge";
        // The app named is the one in front, so the press it spelled out needs no review.
        session.Submit("Click New Tab in Microsoft Edge");
        await session.Current.Settled(desktop.Clock);
        Assert.Equal(1, desktop.Controls[0].Presses);
        session.Stop();
        desktop.Title = "Start - Somewhere else";
        session.Submit("Click New Tab in Microsoft Edge");
        await session.Current.Finished();
        Assert.Equal("Bring Microsoft Edge to the front, then try again.", session.Status);
        session.Stop();
    });

    [Fact]
    public void EdgesNewTabButtonIsPressedOnceAmongTheShapesEdgeReports() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        // The tab of a new page, the split button around the toolbar button, the button, and the text in it.
        var tab = new FakeControl { Name = "New Tab", Role = "TabItem", Frame = new(10, 5, 220, 30) };
        var split = new FakeControl { Name = "New Tab", Role = "SplitButton", Frame = new(236, 3, 60, 34) };
        var button = new FakeControl { Name = "New Tab", Role = "Button", Frame = new(240, 5, 30, 30) };
        var text = new FakeControl { Name = "New Tab", Role = "Text", Frame = new(240, 5, 30, 30) };
        desktop.Controls.AddRange(new[] { tab, split, button, text });
        desktop.Front = "msedge";
        desktop.Title = "New Tab - Microsoft Edge";
        session.Submit("Click New tab in Microsoft Edge");
        await session.Current.Settled(desktop.Clock);
        Assert.Equal(1, button.Presses);
        Assert.Equal(0, tab.Presses + split.Presses + text.Presses);
        Assert.StartsWith("Pressed New Tab", session.Reply?.Text);
        session.Stop();
    });

    [Fact]
    public void AnAppHeardAsAndAnAppIsReadAsInIt() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Controls.Add(new FakeControl { Name = "File" });
        desktop.Front = "notepad";
        session.Submit("Click File and Notepad.");
        Assert.Equal("Click File in Notepad", session.Current.Title);
        session.Stop();
        session.Submit("click Save and close");
        Assert.NotEqual("click Save in close", session.Current.Title);
        await Task.Yield();
        session.Stop();
    });

    [Fact]
    public void TheTaskListReusesOneAssistant() => MainActor.Run(() =>
    {
        var (session, _, _) = Sessions.Make();
        session.Submit("Can you hear me?");
        session.Submit("list the current tasks");
        var report = session.Current;
        session.Submit("list the current tasks");
        Assert.Same(report, session.Current);
        Assert.Equal(2, session.Workers.Count);
        return Task.CompletedTask;
    });

    [Fact]
    public void StopVariantsAreDistinct() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Gate = new();
        session.Submit("write a note saying drawing 1");
        session.Submit("in parallel, show my files");
        session.Submit("in parallel, write a note saying drawing 3");
        var (one, two, three) = (session.Workers[0], session.Workers[1], session.Workers[2]);
        session.Submit("Stop the second task");
        Assert.Equal(WorkerStatus.Cancelled, two.Status);
        Assert.Equal("Stopped", two.Progress);
        Assert.True(one.Running && three.Running);
        session.Submit("Stop the fourth task");
        Assert.Equal("No such task.", session.Status);
        session.Submit("stop drawing");
        Assert.Equal("Select the task you want to stop.", session.Status);
        session.Submit("stop that");
        Assert.Equal(WorkerStatus.Cancelled, three.Status);
        Assert.True(one.Running);
        session.Submit("pause");
        Assert.False(one.Running);
        Assert.Equal("Stopped desktop work. Send a new request to continue.", session.Status);
        Assert.Equal(3, session.Workers.Count);
        desktop.Gate.TrySetResult(new("late"));
        await Task.Yield();
        Assert.Null(one.Result);
        session.Submit("stop");
        Assert.Empty(session.Workers);
    });

    [Fact]
    public void CorrectionCancelsTheRunningPlanAndKeepsItsWorker() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Gate = new();
        session.Submit("calculate 1+1");
        var first = session.Current;
        session.Submit("Actually, can you hear me?", true);
        Assert.Same(first, session.Current);
        Assert.Single(session.Workers);
        Assert.Equal(WorkerStatus.Cancelled, first.History[0].Status);
        Assert.Equal("Yes, I can hear you", session.Reply?.Text);
        Assert.Equal("Interrupted request: calculate 1+1", first.Previous[0]);
        desktop.Gate.TrySetResult(new("late"));
        await Task.Yield();
        Assert.Equal("Yes, I can hear you", session.Reply?.Text);
    });

    [Fact]
    public void FailureBecomesTheStatusAndRestoresTheDraft() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Gate = new();
        session.Submit("calculate 1+1");
        var worker = session.Current;
        desktop.Gate.SetException(new UserIssue("Couldn’t do that."));
        await worker.Finished();
        Assert.Equal("Couldn’t do that.", session.Status);
        Assert.Equal("Couldn’t do that.", worker.Error);
        Assert.Equal(WorkerStatus.Failed, worker.Status);
        Assert.Equal("calculate 1+1", worker.Draft);
        Assert.False(worker.Running);
    });

    [Fact]
    public void PreviewPointsThenAnswers() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        session.Submit("/demo");
        var worker = session.Current;
        Assert.Null(worker.Flight);
        desktop.Clock.Advance(600);
        Assert.NotNull(worker.Flight);
        Assert.True(worker.Running);
        desktop.Clock.Advance(3200);
        await worker.Finished();
        Assert.Equal(new CGRect(5, 758.4, 52, 40), worker.Flight?.Highlight);
        Assert.Equal("Ready when you are", session.Reply?.Text);
    });

    [Fact]
    public void ListeningRoutesSpeechAndStopsOnRequest() => MainActor.Run(async () =>
    {
        var (session, desktop, speech) = Sessions.Make();
        session.ToggleMic();
        Assert.True(session.Listening && session.Active);
        Assert.Equal(1, speech.Starts);
        speech.Level!(.5);
        Assert.True(session.Meter.Level > 0);
        speech.Hear!("Can you", false);
        Assert.Equal("Can you", session.Status);
        speech.Hear!("Can you hear me?", true);
        // A final starts a new recognizer turn but the request waits for the pause.
        Assert.Equal(2, speech.Starts);
        Assert.Null(session.Reply);
        desktop.Clock.Advance(900);
        await Task.Yield();
        Assert.Equal("Yes, I can hear you", session.Reply?.Text);
        speech.Hear!("Stop listening.", true);
        await Task.Yield();
        Assert.False(session.Listening);
        Assert.Equal(0, session.Meter.Level);
        Assert.NotNull(session.Reply);
        session.ToggleMic();
        speech.Hear!("Stop", true);
        desktop.Clock.Advance(900);
        await Task.Yield();
        Assert.False(session.Listening);
        Assert.Null(session.Reply);
    });

    [Fact]
    public void AHypothesisBecomesARequestAfterTheRoomGoesQuiet() => MainActor.Run(async () =>
    {
        var (session, desktop, speech) = Sessions.Make();
        session.ToggleMic();
        speech.Level!(.5);
        speech.Hear!("Can you hear me", false);
        desktop.Clock.Advance(300);
        speech.Level!(.5);
        desktop.Clock.Advance(600);
        Assert.Null(session.Reply);
        Assert.Equal("Can you hear me", session.Status);
        desktop.Clock.Advance(300);
        await Task.Yield();
        Assert.Equal("Yes, I can hear you", session.Reply?.Text);
        Assert.Equal(2, speech.Starts);
        desktop.Clock.Advance(46000);
        Assert.Equal(3, speech.Starts);
        speech.Hear!("  ", true);
        Assert.Equal(3, speech.Starts);
        desktop.Clock.Advance(150);
        Assert.Equal(4, speech.Starts);
        session.StopVoice();
        desktop.Clock.Advance(60000);
        Assert.Equal(4, speech.Starts);
    });

    [Fact]
    public void ShortSpokenCommandsTheSessionKnowsAreNotHeldBack() => MainActor.Run(async () =>
    {
        var (session, desktop, speech) = Sessions.Make();
        desktop.Controls.Add(new FakeControl { Name = "7" });
        session.ToggleMic();
        foreach (var words in new[] { "Open notepad", "Switch to Notepad", "Click 7" })
        {
            speech.Hear!(words, false);
            desktop.Clock.Advance(1000);
            await Task.Yield();
            Assert.Equal(words, session.Current.Title);
            session.Stop();
            session.ToggleMic();
        }
        session.StopVoice();
    });

    [Fact]
    public void ListeningGoesOnUntilTheWordsDescribeATask() => MainActor.Run(async () =>
    {
        var (session, desktop, speech) = Sessions.Make();
        session.ToggleMic();
        // A filler is dropped and does not come back as the transcript grows.
        speech.Hear!("um", false);
        desktop.Clock.Advance(1000);
        Assert.Null(session.Reply);
        Assert.Empty(session.Workers);
        // The pause after "can you" keeps listening.
        speech.Hear!("um can you", false);
        desktop.Clock.Advance(1200);
        Assert.Empty(session.Workers);
        speech.Hear!("um can you hear me", false);
        desktop.Clock.Advance(1000);
        await Task.Yield();
        Assert.Equal("Yes, I can hear you", session.Reply?.Text);
        Assert.Equal("can you hear me", session.Current.Title);
        // A final ends a recognizer turn, not the request.
        speech.Hear!("Can you", true);
        desktop.Clock.Advance(1200);
        Assert.Equal("Yes, I can hear you", session.Reply?.Text);
        speech.Hear!("hear me", false);
        desktop.Clock.Advance(1000);
        await Task.Yield();
        Assert.Equal("Can you hear me", session.Current.Title);
        // Words that never become a task move to the command field after a long silence, without running.
        speech.Hear!("write about", false);
        desktop.Clock.Advance(1000);
        Assert.Equal("", session.Draft);
        desktop.Clock.Advance(9000);
        Assert.Equal("write about", session.Draft);
        Assert.Equal("Finish the request by voice or typing", session.Status);
        Assert.Single(session.Workers);
        session.StopVoice();
    });

    [Theory]
    [InlineData("Add to the diagram, speech under voice control.", typeof(ConversationTool.Visual))]
    [InlineData("Export Diagram as PINGE.", typeof(ConversationTool.Visual))]
    [InlineData("Draw clock", typeof(ConversationTool.Editing))]
    [InlineData("Set the clock to 10/10", typeof(ConversationTool.Editing))]
    [InlineData("Chart selected table.", typeof(ConversationTool.Selection))]
    public void SpokenDiagramClockAndChartCommandsReachTheirTool(string heard, Type kind) => MainActor.Run(async () =>
    {
        var (session, desktop, speech) = Sessions.Make();
        session.ToggleMic();
        speech.Hear!(heard, true);
        desktop.Clock.Advance(1500);
        for (int i = 0; i < 5; i++) await Task.Yield();
        var worker = session.Current;
        Assert.True(session.Workers.Count == 1, session.Status);
        // Time passes until the task ends. The tool's own local review is approved; a movie export is never reviewed.
        var reviews = new List<string>();
        for (int i = 0; i < 400 && worker.Running; i++)
        {
            if (session.Pending is { } review)
            {
                reviews.Add(review.Label);
                session.Approve();
            }
            desktop.Clock.Advance(100);
            await Task.Delay(1);
        }
        Assert.False(worker.Running, worker.Progress);
        await worker.Finished();
        Assert.DoesNotContain(reviews, label => label.Contains("movie", StringComparison.OrdinalIgnoreCase) ||
            label.Contains("export", StringComparison.OrdinalIgnoreCase));
        Assert.True(reviews.Count <= 1, string.Join(" / ", reviews));
        Assert.IsType(kind, ConversationTool.From(worker.Title, worker, true));
        Assert.NotEqual(Session.NeedsModel, session.Status);
        Assert.NotEqual(Session.NeedsModel, worker.Error);
        Assert.False(worker.Editing);
        Assert.DoesNotContain(desktop.Calls, call => call.Contains("export", StringComparison.OrdinalIgnoreCase) && call.Contains("movie"));
        session.StopVoice();
        session.Stop();
    });

    [Fact]
    public void TypedInputSupersedesAHypothesisStillWaitingForSilence() => MainActor.Run(async () =>
    {
        var (session, desktop, speech) = Sessions.Make();
        session.ToggleMic();
        speech.Level!(.5);
        var early = speech.Hear!;
        early("open notepad", false);
        session.Submit("Can you hear me?");
        Assert.Equal(new[] { "Can you hear me?" }, speech.Typed);
        Assert.Equal("I can read your message", session.Reply?.Text);
        desktop.Clock.Advance(1000);
        early("open notepad", true);
        for (int i = 0; i < 5; i++) await Task.Yield();
        Assert.Single(session.Workers);
        Assert.Equal("I can read your message", session.Reply?.Text);
        speech.Fail!("Microphone unavailable.");
        Assert.False(session.Listening);
        Assert.Equal("Microphone unavailable.", session.Status);
        session.Submit("Listen in Mandarin");
        Assert.Equal("zh-CN", speech.Locale?.Identifier);
        Assert.Equal("普通话", session.Status);
    });

    [Fact]
    public void SpokenRepliesGateTheMicrophoneAndNeedAVoiceKey() => MainActor.Run(async () =>
    {
        var voice = new FakeVoice { Playing = new() };
        var (session, _, speech) = Sessions.Make(voice: voice);
        int opened = 0;
        session.OpenVoice = () => opened++;
        session.Narration.ToggleOutput(() => false, session.OpenVoice);
        Assert.Equal(1, opened);
        Assert.False(session.Output.Enabled);
        session.Narration.ToggleOutput(() => true);
        Assert.True(session.Output.Enabled);
        session.ToggleMic();
        int before = speech.Stops;
        session.Submit("Can you hear me?", true);
        for (int i = 0; i < 50 && !session.Speaking; i++) await Task.Delay(10);
        Assert.True(session.Speaking && session.Active);
        Assert.True(speech.Stops > before);
        speech.Hear!("Stop", true);
        Assert.True(session.Listening);
        voice.Playing.SetResult();
        await session.Narration.WaitUntilIdle();
        Assert.True(session.Listening);
        session.ToggleOutput();
        Assert.False(session.Output.Enabled);
        session.Stop();
    });

    [Fact]
    public void SoundRulesFireOnlyWhileListeningAndNeverApproveConsequentialWork() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        double uptime = 100;
        session.Uptime = () => uptime;
        session.SaveRule(new Rule(new RuleTrigger.Sound(SoundCue.Snap), "calculate 2+2"));
        session.HeardSound(SoundCue.Snap);
        Assert.Empty(session.Workers);
        session.ToggleMic();
        session.HeardSound(SoundCue.Clap);
        Assert.Empty(session.Workers);
        session.HeardSound(SoundCue.Snap);
        await session.Current.Finished();
        Assert.Equal("direct calculate 2+2", session.Reply?.Text);
        uptime += 30;
        session.SaveRule(new Rule(new RuleTrigger.Sound(SoundCue.Clap), "send the email to everyone"));
        session.HeardSound(SoundCue.Clap);
        Assert.Single(session.Workers);
        Assert.Equal("Review the sound shortcut and submit it to continue.", session.Status);
        Assert.Equal("send the email to everyone", session.Draft);
        Assert.Single(desktop.Calls);
        session.Stop();
    });

    [Fact]
    public void SwitchingModelsStartsOverAndKeepsTheDraft() => MainActor.Run(async () =>
    {
        var (session, _, _) = Sessions.Make(Profile.Local);
        session.Submit("Can you hear me?");
        await session.Current.Finished();
        var profile = new Profile { Model = "vision" };
        session.Models.Profiles.Add(profile);
        session.Draft = "next";
        session.SwitchModel(profile);
        Assert.Same(profile, session.Settings);
        Assert.Equal("vision", session.ModelTitle);
        Assert.Empty(session.Workers);
        Assert.Equal("next", session.Draft);
        session.SwitchModel(null);
        Assert.Null(session.Settings);
    });

    [Fact]
    public void RulesAreSavedTriggeredAndRemovedByVoice() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        session.Submit("When I say lights, calculate 2+2");
        Assert.StartsWith("Saved · ", session.Status);
        Assert.Single(session.Rules);
        session.Submit("lights", true);
        await session.Current.Finished();
        Assert.Equal("direct calculate 2+2", session.Reply?.Text);
        desktop.Gate = new();
        session.Submit("lights", true);
        var running = session.Workers.Last();
        Assert.True(running.Running);
        session.RemoveRule(session.Rules[0]);
        Assert.StartsWith("Removed · ", session.Status);
        Assert.False(running.Running);
        Assert.Empty(session.Rules);
        int opened = 0;
        session.OpenRules = () => opened++;
        session.Submit("show my rules");
        Assert.Equal(1, opened);
    });

    [Fact]
    public void AppRulesFireOnceWhileTheBarIsIdle() => MainActor.Run(() =>
    {
        var (session, desktop, _) = Sessions.Make();
        var now = desktop.Clock.Now;
        session.Now = () => now;
        session.SaveRule(new Rule(new RuleTrigger.Application("Notepad"), NativeRuleAction.Enter.RawValue));
        session.ActivatedApp("Notepad", null);
        Assert.True(desktop.FullScreen);
        Assert.Equal("", session.Status);
        desktop.FullScreen = false;
        session.ActivatedApp("Notepad", null);
        Assert.False(desktop.FullScreen);
        now += TimeSpan.FromSeconds(2);
        session.Expand();
        session.ActivatedApp("Notepad", null);
        Assert.False(desktop.FullScreen);
        session.Fold();
        session.ActivatedApp("Notepad", null);
        Assert.True(desktop.FullScreen);
        now += TimeSpan.FromSeconds(2);
        session.ActivatedApp("Notepad", null);
        Assert.Equal("Already in full screen", session.Status);
        return Task.CompletedTask;
    });

    [Fact]
    public void HandingBackControlBlocksReviewedWorkUntilResumed() => MainActor.Run(async () =>
    {
        var (session, _, _) = Sessions.Make();
        session.Submit("Can you hear me?");
        session.Submit("I'll take over");
        Assert.Equal("Stopped desktop work. Send a new request to continue.", session.Status);
        session.Submit("Show my task history");
        var blocked = session.Current;
        await blocked.Finished();
        Assert.Equal("You have control.", blocked.Error);
        session.Submit("Go ahead and take control.");
        Assert.Equal("Ready for your next request", session.Status);
        session.Submit("Show my task history");
        for (int i = 0; i < 100 && session.Pending == null; i++) await Task.Delay(10);
        Assert.NotNull(session.Pending);
        session.Stop();
        Assert.Null(session.Pending);
    });

    [Fact]
    public void ContextCheckRecallsTheLastRequest() => MainActor.Run(async () =>
    {
        var (session, _, _) = Sessions.Make();
        session.Submit("What were we talking about?");
        Assert.Equal("I don’t have a prior turn here. Please restate the task.", session.Status);
        session.Submit("Can you hear me?");
        await session.Current.Finished();
        session.Submit("What were we talking about?");
        Assert.Equal("Last request · Can you hear me?", session.Status);
    });
}
