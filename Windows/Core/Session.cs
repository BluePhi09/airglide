namespace Airglide;

sealed class VoiceMeter
{
    double level;
    public event Action? Changed;
    public double Level
    {
        get => level;
        set { level = value; Changed?.Invoke(); }
    }
}

/// A piece of desktop work chosen for a request. It runs for one worker, reports what it
/// is doing through the worker's progress and stops at the next safe boundary when cancelled.
delegate Task<Result> SessionWork(Worker worker, CancellationToken token);

/// One control on screen, found through the platform's accessibility tree.
interface ISessionControl
{
    string Name { get; }
    string Role { get; }
    CGRect Frame { get; }
    /// A click at the middle of the control, in fractions of the display.
    Step Click(CGRect display);
    /// Uses the control through its own accessible action. Nothing moves the pointer.
    Task Press(int pid, CancellationToken token = default);
}

/// The selection in the field that has the keyboard focus in one app.
interface ISessionSelection
{
    (int Location, int Length) Range { get; }
    string Value { get; }
    /// Fails when the field or its selection changed since it was read.
    void Verify(int pid);
    Task Insert(string text, int pid, CancellationToken token);
}

/// The desktop as the session uses it: what is in front, the controls and selection of
/// the front app, opening apps, the local tools and the bars. The session decides what a
/// request is, reviews it and holds the input lane; these only read and act.
interface ISessionDesktop
{
    /// The display the assistants are on, in pixels.
    CGSize Size { get; }
    /// The name of the app in front, for rules that apply to one app.
    string? ActiveApp { get; }
    /// True when the app was started to edit one movie.
    bool MovieMode { get; }
    /// The movie the app was started with, or nothing.
    string? MovieFile { get; }
    /// Airglide may send input to other apps (Desktop Control).
    bool CanControl { get; }
    /// Airglide may read the screen (Screen Capture).
    bool CanCapture { get; }
    /// The display a worker works on: the one its bar is on.
    Desktop Display(Worker worker);
    /// What is in front and which windows are visible on a display, read now.
    Workspace Read(Desktop display);
    /// False once the display has moved, changed size or gone away.
    bool Unchanged(Desktop display);
    /// Gives the keyboard back to the app that had it before the bar.
    void ReleaseBar(Worker worker);
    /// Hides a worker's bar while its input goes out, and shows it again.
    void SetBarVisible(Worker worker, bool visible);
    /// True when the app already has a visible window in front on the display.
    bool InFront(AppTarget target, Desktop display);
    /// Brings an app to the front of a display, launching it when it is not running.
    Task<Result> Open(AppTarget target, Desktop display, CancellationToken token);
    /// The visible controls of an app on a display, only those named like the label when one is given.
    Task<IReadOnlyList<ISessionControl>> Scan(int pid, Desktop display, string? label, CancellationToken token);
    /// The one control a "where is …" request means, or nothing.
    Task<ISessionControl?> Locate(string prompt, Desktop display, int pid, CancellationToken token);
    /// The controls as the model reads them, numbered from one.
    string Context(IReadOnlyList<ISessionControl> controls, CGRect display);
    /// The control a proposed click or point means, by number or by position.
    ISessionControl? Target(Step step, IReadOnlyList<ISessionControl> controls, CGRect display);
    /// The state of a control and its window, compared before and after a press.
    Task<object> Observe(ISessionControl control, Workspace workspace, CancellationToken token);
    /// The selection of the focused field in an app on a display.
    ISessionSelection Selection(int pid, Desktop display);
    /// Runs one local tool command for a worker on a display.
    Task<Result> Perform(Step command, Worker worker, Desktop display, CancellationToken token);
    /// The display as the conversation tools place their windows on it.
    DesktopDisplay Placement(Desktop display);
    /// The text selected in the app in front of a display.
    Task<string> SelectedText(Desktop display, CancellationToken token);
    /// Shows a saved file in the file manager.
    void Reveal(string path);
    /// Translates one utterance with the model in use.
    Task<TranslationResult> Translate(string text, string language, Profile? config, CancellationToken token);
    SessionWork OnSide(string prompt, Reply? last, Profile? profile, DesktopDisplay display);
    /// Returns false when the front window was already in that state.
    bool SetFullScreen(bool enabled);
    /// The window in front, and a control in it, as an approval is given for them.
    TargetFingerprint Fingerprint(string? controlName = null, CGRect? controlFrame = null);
    /// The front app and what Airglide may do, for the review policy.
    ReviewContext ReviewContext(string prompt, Profile? profile, TargetFingerprint target, bool automatic);
}

/// Owns the request pipeline and everything the assistants share: the team, the status,
/// listening, the pending review, the models, the rules and the one input lane. The bar
/// windows only draw it.
sealed class Session
{
    WorkerCoordinator team = new();
    Worker Standby => team.Standby;
    public Worker Current => team.Current;
    public IReadOnlyList<Worker> Assistants => team.Assistants;
    public string Draft
    {
        get => Current.Draft;
        set => Current.Draft = value;
    }
    public Reply? Reply => Selected?.Result;
    string status = "";
    public string Status
    {
        get => status;
        set { status = value; Publish(); }
    }
    public IReadOnlyList<Worker> Workers => team.Workers;
    /// The running, finished and earlier tasks, for the task list.
    public TaskOverviewSnapshot Snapshot() => team.Snapshot();
    public Worker? Selected => team.Selected;
    public Worker? PendingWorker { get; private set; }
    readonly WorkLane inputLane;
    public WorkLane InputLane => inputLane;
    public bool Running => team.Workers.Any(worker => worker.Running);
    public bool Listening { get; private set; }
    public bool Compact { get; private set; } = true;
    public VoiceMeter Meter { get; } = new();
    public Step? Pending { get; private set; }
    readonly SpeechOutput narration;
    public SpeechOutput Narration => narration;
    public SpeechSettings Output => narration.Settings;
    public bool Speaking => narration.Speaking;
    public bool Synthesizing => narration.Synthesizing;
    public Action OpenVoice = () => { };
    public Preferences Models { get; }
    Profile? launchSettings;
    public Profile? LaunchSettings
    {
        get => launchSettings;
        set { launchSettings = value; Publish(); }
    }
    /// The model in use, or nothing for local commands only.
    public Profile? Settings => LaunchSettings ?? Models.Active;
    public string ModelTitle => Settings?.Title ?? Profile.Offline.Title;
    public Action OpenSettings = () => { };
    public Action FocusBar = () => { };
    public Action ReleaseBar = () => { };
    public Action UpdatePanels = () => { };
    public ISessionDesktop Desktop { get; }
    /// The display the bars are on. Requests for the other screen are resolved against it.
    public DesktopDisplay Display { get; set; }
    /// The displays to choose from. Tests set it; otherwise the system is asked each time.
    public DisplayTopology? Topology { get; set; }
    readonly Dictation speech;
    readonly SoundMonitor sounds;
    readonly Dictionary<Guid, EventTriggerEngine> audioTriggers = new();
    public RuleStore RuleStore { get; }
    public IReadOnlyList<Rule> Rules { get; private set; }
    public Action OpenRules = () => { };
    /// Continues a worker that paused on a usage warning. Returns false when none is waiting.
    public bool ResumeUsage(Worker worker, UsageRecoveryAction action) =>
        worker.UsageResume?.TrySetResult(action) == true;
    DateTimeOffset nextAppTrigger = DateTimeOffset.MinValue;
    readonly LocalSpeech localSpeech;
    readonly VoiceEndpoint endpoint = new();
    CancellationTokenSource? voiceTask, silence;
    Guid voiceTurn = Guid.NewGuid();
    bool freshTurn;
    /// When a pause ends an utterance and how long listening waits for the rest of a request.
    public VoiceEndpoint.Timing ListeningTiming { get => endpoint.Timings; set => endpoint.Timings = value; }
    TimeSpan VoiceNow => Now() - DateTimeOffset.UnixEpoch;
    readonly HumanTakeoverMonitor takeover;
    public HumanTakeoverMonitor Takeover => takeover;
    readonly ReviewGate reviewGate = new();
    public ReviewGate ReviewGate => reviewGate;
    /// The coaching callouts and drawings the assistants put over other apps.
    public AnnotationStore Annotations { get; } = new();

    /// Raised after anything the bars show has changed.
    public event Action? Changed;
    /// The time, and the wait between the steps of the preview. Tests replace them.
    public Func<DateTimeOffset> Now = () => DateTimeOffset.Now;
    public Func<int, CancellationToken, Task> Sleep = Task.Delay;
    /// Seconds on a clock that never goes back, for telling repeated sounds apart.
    public Func<double> Uptime = () => Environment.TickCount64 / 1000.0;

    public Session(ISessionDesktop desktop, Dictation speech, Preferences? models = null, UserDefaults? ruleDefaults = null,
        SoundMonitor? sounds = null, SpeechOutput? narration = null, LocalSpeech? localSpeech = null,
        WorkLane? inputLane = null, HumanTakeoverMonitor? takeover = null)
    {
        Desktop = desktop;
        this.inputLane = inputLane ?? new WorkLane();
        this.takeover = takeover ?? new HumanTakeoverMonitor();
        this.speech = speech;
        this.sounds = sounds ?? new SoundMonitor();
        this.narration = narration ?? new SpeechOutput();
        this.localSpeech = localSpeech ?? new LocalSpeech();
        Models = models ?? Preferences.Load();
        RuleStore = new RuleStore(ruleDefaults ?? UserDefaults.Standard);
        Rules = RuleStore.Rules.ToList();
        endpoint.Recognizes = RecognizesCommand;
        this.narration.Changed += Publish;
        this.narration.OnError = message => Status = "Voice · " + message;
        this.narration.OnLevel = level => Meter.Level = level;
        this.narration.OnListeningGateChange = GateMicrophone;
    }

    void Publish() => Changed?.Invoke();

    public void SaveRule(Rule rule)
    {
        var saved = RuleStore.Save(rule);
        RefreshRules("Saved · " + saved.Summary);
    }

    public void RemoveRule(Rule rule)
    {
        RuleStore.Remove(rule.Id);
        RefreshRules("Removed · " + rule.Summary);
    }

    void RefreshRules(string message)
    {
        Rules = RuleStore.Rules.ToList();
        foreach (var id in audioTriggers.Keys.Where(id => !Rules.Any(rule => rule.Id == id && rule.Enabled)).ToArray())
            audioTriggers.Remove(id);
        foreach (var worker in Workers)
            worker.Waiting.RemoveAll(request => request.SourceRule is { } rule && !Rules.Contains(rule));
        foreach (var worker in Workers.Where(worker => worker.Running).ToArray())
            if (worker.SourceRule is { } source && !Rules.Contains(source))
            {
                CancelTask(worker, clearWaiting: false);
                TaskEnded(worker);
            }
        Status = message;
        ListenForSounds();
    }

    void ChangeRule(RuleDirective directive)
    {
        static string Names(IReadOnlyList<Rule> items) => string.Join(", ", items.Select(item => item.Summary));
        switch (RuleStore.Apply(directive))
        {
            case RuleDirectiveResult.Saved saved: RefreshRules("Saved · " + saved.Rule.Summary); break;
            case RuleDirectiveResult.Replaced replaced: RefreshRules("Saved · " + replaced.Rule.Summary); break;
            case RuleDirectiveResult.SavedSpeechMarker: RefreshRules("Speech marker saved"); break;
            case RuleDirectiveResult.RepositionedMarker: RefreshRules("Speech marker moved"); break;
            case RuleDirectiveResult.Paused paused: RefreshRules("Paused · " + Names(paused.Rules)); break;
            case RuleDirectiveResult.Resumed resumed: RefreshRules("Resumed · " + Names(resumed.Rules)); break;
            case RuleDirectiveResult.Deleted deleted: RefreshRules("Removed · " + Names(deleted.Rules)); break;
            case RuleDirectiveResult.StoppedMarkers: RefreshRules("Speech markers stopped"); break;
            case RuleDirectiveResult.ClearedSessionRules: RefreshRules("Session rules cleared"); break;
            case RuleDirectiveResult.MemoryUpdated memory: Status = memory.Message; break;
            default: OpenRules(); break;
        }
    }

    void ListenForSounds()
    {
        var watched = Rules.Where(rule => rule.Enabled && rule.Trigger is RuleTrigger.Sound)
            .Select(rule => AudioCueKind.From(((RuleTrigger.Sound)rule.Trigger).Cue)).Distinct().ToList();
        if (!Listening || Speaking || watched.Count == 0) { sounds.Stop(); return; }
        sounds.Start(watched, HeardEvent,
            () => Status = "Sound recognition unavailable. Restart listening to retry.");
    }

    public void HeardSound(SoundCue cue) =>
        HeardEvent(new AudioTriggerEvent(AudioCueKind.From(cue), 1, SignalCertainty.High, Uptime()));

    public void HeardEvent(AudioTriggerEvent heard)
    {
        if (!Listening || Speaking || Synthesizing || Pending != null || heard.Cue.SoundCue is not { } cue) return;
        RuleStore.FireSimultaneousTriggers(new RuleTrigger.Sound(cue), Desktop.ActiveApp, rule =>
        {
            if (!audioTriggers.TryGetValue(rule.Id, out var engine)) audioTriggers[rule.Id] = engine = new EventTriggerEngine();
            engine.Sync(new[] { rule });
            double now = Uptime();
            if (engine.Evaluate(new TriggerSignal.Audio(heard), now: now) is not TriggerDispatchDecision.Fire fire) return;
            if (fire.RequiresReview)
            {
                // Never treat a noise as authorization to start a consequential workflow.
                engine.DenyPending(heard.Id, now);
                if (Draft.Length == 0) Draft = rule.Task;
                Status = "Review the sound shortcut and submit it to continue.";
            }
            else if (NativeRuleAction.From(rule.Task) is { } action) PerformRuleAction(action);
            else RunRequest(rule.Task, true, rule);
        });
    }

    public void ActivatedApp(string name, string? bundle)
    {
        // An app launched by an automation shouldn't start a chain of switches.
        if (!Compact || Running || Pending != null || Now() < nextAppTrigger) return;
        if (Trigger(new RuleTrigger.Application(name), true)) return;
        if (bundle != null) Trigger(new RuleTrigger.Application(bundle), true);
    }

    bool Trigger(RuleTrigger trigger, bool spoken)
    {
        var matches = RuleStore.FireSimultaneousTriggers(trigger, Desktop.ActiveApp, rule =>
        {
            if (trigger is RuleTrigger.Application) nextAppTrigger = Now() + TimeSpan.FromSeconds(1);
            if (NativeRuleAction.From(rule.Task) is { } action) PerformRuleAction(action);
            else RunRequest(rule.Task, spoken, rule);
        });
        return matches.Count != 0;
    }

    void PerformRuleAction(NativeRuleAction action)
    {
        if (action == NativeRuleAction.Stop) StopVoice();
        else if (action == NativeRuleAction.Dismiss) DismissReply(Current);
        else
        {
            if (inputLane.Occupied || takeover.ExplicitHumanControl) { Status = "Desktop busy · try again"; return; }
            try
            {
                bool enter = action == NativeRuleAction.Enter;
                if (Desktop.SetFullScreen(enter))
                {
                    inputLane.DidChangeDesktop();
                    Status = "";
                }
                else Status = enter ? "Already in full screen" : "Already windowed";
            }
            catch (Exception e) { Status = e.Message; }
        }
    }

    public void SwitchModel(Profile? profile)
    {
        try
        {
            Models.Select(profile ?? Profile.Offline);
            ApplyModels();
        }
        catch (Exception e) { Status = e.Message; }
    }

    /// Starts over with the models as they were just saved, keeping what was being typed.
    public void ApplyModels()
    {
        string input = Draft;
        ResetContext();
        Draft = input;
        LaunchSettings = null;
    }

    public bool Active => Running || Listening || Speaking || Synthesizing;

    public void Expand()
    {
        Compact = false;
        FocusBar();
        Publish();
    }

    public void Fold()
    {
        Compact = true;
        ReleaseBar();
        Publish();
    }

    public void Stop()
    {
        StopVoice();
        SilenceReply();
        Annotations.DismissAll();
        team.StopAll(inputLane: inputLane);
        foreach (var pending in closing.Values) pending.Cancel();
        closing.Clear();
        closeTimes.Clear();
        keptCoaching.Clear();
        team = new WorkerCoordinator();
        UpdatePanels();
        ResolveApproval(false);
        Draft = "";
        Status = "";
        Fold();
    }

    public void Approve() => ResolveApproval(true);

    public void DenyReview()
    {
        if (PendingWorker is { } worker) CancelTask(worker);
    }

    // All requests hold the input lane until the decision and the target recheck.
    async Task Confirm(Step step, Worker worker, CancellationToken token, string? controlName = null,
        CGRect? controlFrame = null, bool required = false, Step? command = null)
    {
        token.ThrowIfCancellationRequested();
        if (takeover.ExplicitHumanControl)
            throw new UserIssue("You have control. Say “go ahead and take control” to resume.");
        bool automatic = !required && UserDefaults.Standard.Bool(AccessSetup.AutomaticKey);
        TargetFingerprint Target() => Desktop.Fingerprint(controlName, controlFrame);
        ReviewRequest request;
        if (step.Input)
        {
            var context = Desktop.ReviewContext(worker.Title, Settings, Target(), automatic) with { DraftOnly = worker.Plan.DraftOnly };
            switch (ReviewPolicy.Evaluate(step, controlName, context))
            {
                case ReviewDecision.Allow: return;
                case ReviewDecision.MissingConsent missing: throw new UserIssue(missing.Message);
                case ReviewDecision.Block block: throw new UserIssue(block.Message);
                case ReviewDecision.RequireReview needed: request = needed.Request; break;
                default: throw new UserIssue("Review dismissed.");
            }
        }
        else if (command != null)
        {
            // A local tool asks first only where the review policy says so.
            var context = Desktop.ReviewContext(worker.Title, Settings, Target(), automatic) with { DraftOnly = worker.Plan.DraftOnly };
            switch (ReviewPolicy.EvaluateCommand(command, context))
            {
                case ReviewDecision.Allow: return;
                case ReviewDecision.MissingConsent missing: throw new UserIssue(missing.Message);
                case ReviewDecision.Block block: throw new UserIssue(block.Message);
                case ReviewDecision.RequireReview needed: request = needed.Request; break;
                default: throw new UserIssue("Review dismissed.");
            }
        }
        else
        {
            if (automatic) return;
            string label = ReviewPolicy.Label(step);
            request = new ReviewRequest(ConsequenceCategory.SystemOrExportEffect, "Review action", label, label,
                DataBoundaryNotice.ActionableReview(provider: Settings?.Kind ?? ReviewPolicy.Demo),
                TargetFingerprint: Target());
        }
        worker.SetStatus(WorkerStatus.WaitingForApproval, "Needs approval");
        PendingWorker = worker;
        Pending = new Step("done", request.ActionLabel, step.X, step.Y);
        Publish();
        ApprovalResolution resolution;
        try { resolution = await reviewGate.RequestApproval(request, worker.Id, token); }
        finally
        {
            if (PendingWorker == worker)
            {
                PendingWorker = null;
                Pending = null;
            }
            Publish();
        }
        token.ThrowIfCancellationRequested();
        if (resolution is not ApprovalResolution.Approved approved) throw new UserIssue("Review dismissed.");
        reviewGate.Consume(approved.Ticket, Target());
        worker.SetStatus(WorkerStatus.Running, "Approved once");
        takeover.ResumeAssistantControl();
    }

    void ResolveApproval(bool accepted)
    {
        if (reviewGate.ActiveRequest is { } request)
            reviewGate.Resolve(request.Id, accepted ? new ReviewResolutionInput.ExplicitApprove(ApprovalSource.ButtonClick)
                : new ReviewResolutionInput.Cancel());
        Pending = null;
        PendingWorker = null;
        Publish();
    }

    /// Starts listening, or stops if it already is.
    public void ToggleMic()
    {
        if (Listening) { StopVoice(); return; }
        SilenceReply();
        status = "";
        Listening = true;
        ListenForSounds();
        Fold();
        localModel = SpeechModel();
        if (localModel is { } model)
        {
            Status = "Preparing speech";
            var run = voiceTask = new CancellationTokenSource();
            _ = ListenLocally(model, run.Token);
            return;
        }
        StartDictation();
    }

    /// Picks the Whisper model for a listen, or nothing for the desktop recognizer. The app passes LocalSpeech.Model,
    /// which falls back to the bundled model on a computer with no desktop recognizer.
    public Func<string?> SpeechModel { get; init; } = () => CommandLine.Value("--whisper");

    // The Whisper model the current listen uses, chosen when listening starts.
    string? localModel;

    Task? warmUp;

    /// Loads the local speech model once, in the background, so the first listen does not wait for it.
    public Task WarmUpSpeech(string model)
    {
        var started = warmUp;
        if (started is { IsFaulted: false, IsCanceled: false }) return started;
        return warmUp = Task.Run(() => LocalSpeech.Transcribe(new float[16000], 16000, model, CancellationToken.None));
    }

    async Task ListenLocally(string model, CancellationToken token)
    {
        try
        {
            // Resolve model access and first-launch checks before starting the audio clock.
            await WarmUpSpeech(model).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            Status = "";
            await localSpeech.Start(model, CommandLine.Value("--voice-file"), sounds, VoiceCommand, UpdateLevel,
                VoiceError, StopVoice, token);
        }
        catch (Exception e)
        {
            if (!token.IsCancellationRequested) VoiceError(e.Message);
        }
    }

    void StartDictation(bool afterIdle = false)
    {
        voiceTask?.Cancel();
        var turn = voiceTurn = Guid.NewGuid();
        var run = voiceTask = new CancellationTokenSource();
        _ = Dictate(turn, afterIdle, run.Token);
    }

    async Task Dictate(Guid turn, bool afterIdle, CancellationToken token)
    {
        try
        {
            if (afterIdle) await Sleep(150, token);
            token.ThrowIfCancellationRequested();
            if (!Listening || Speaking) return;
            await speech.Start((words, final) =>
            {
                if (voiceTurn == turn) Heard(words, final);
            }, level =>
            {
                if (voiceTurn == turn) UpdateLevel(level);
            }, message =>
            {
                if (voiceTurn == turn) VoiceError(message);
            }, token);
            // Renew an idle recognition task without disturbing a live utterance.
            await Sleep(45000, token);
            while (endpoint.IsOpen || endpoint.HeardSound(TimeSpan.FromSeconds(1), VoiceNow)) await Sleep(1000, token);
            if (Listening && !Speaking && !token.IsCancellationRequested) StartDictation();
        }
        catch (Exception e)
        {
            if (!token.IsCancellationRequested) VoiceError(e.Message);
        }
    }

    void UpdateLevel(double input)
    {
        endpoint.HeardLevel(input, VoiceNow);
        double level = Meter.Level;
        double next = level + (input - level) * (input > level ? 0.48 : 0.16);
        if (Math.Abs(next - level) > 0.002) Meter.Level = next;
    }

    // Words keep coming in until they describe a task. A recognizer final ends its own task, not the request.
    void Heard(string words, bool final)
    {
        if (!Listening || Speaking) return;
        bool changed = endpoint.Heard(words, final, VoiceNow);
        if (TaskCompleteness.IsStopListening(words) && !narration.ShouldIgnoreHeardInput(words))
        {
            StopVoice();
            return;
        }
        if (changed && !Running && Reply == null) Status = endpoint.Text;
        if (final)
        {
            bool open = endpoint.IsOpen || endpoint.Draft.Length > 0;
            StartDictation(afterIdle: !open);
            freshTurn = true;
        }
        else if (changed) freshTurn = false;
        if (changed) WaitForEnd();
    }

    // Judges the words each time they stop changing, until they describe a task or are held as a draft.
    void WaitForEnd()
    {
        silence?.Cancel();
        var source = silence = new CancellationTokenSource();
        _ = Wait(source.Token);
    }

    async Task Wait(CancellationToken token)
    {
        try
        {
            while (endpoint.Deadline is { } due)
            {
                var wait = due - VoiceNow;
                if (wait > TimeSpan.Zero)
                {
                    await Sleep(Math.Max(1, (int)Math.Ceiling(wait.TotalMilliseconds)), token);
                    continue;
                }
                if (token.IsCancellationRequested) return;
                if (Decide(endpoint.Evaluate(VoiceNow))) return;
            }
        }
        catch (OperationCanceledException) { }
    }

    // Acts on a decision. Returns false while the words stay open.
    bool Decide(VoiceEndpoint.Decision decision)
    {
        switch (decision)
        {
            case VoiceEndpoint.Decision.Submit submit:
                bool fresh = freshTurn;
                freshTurn = false;
                VoiceCommand(submit.Text);
                if (Listening && !fresh) StartDictation();
                return true;
            case VoiceEndpoint.Decision.Drop:
                if (!Running && Reply == null) Status = "";
                return true;
            case VoiceEndpoint.Decision.Hold hold:
                Draft = hold.Draft;
                Status = "Finish the request by voice or typing";
                return true;
            default:
                return false;
        }
    }

    /// True when the words are a request on their own, by the same parsers a request goes through.
    bool RecognizesCommand(string words)
    {
        string text = TrimPunctuation(words.ToLowerInvariant(), true);
        if (text.Length == 0) return false;
        if (TaskCompleteness.IsStopPhrase(words) || text is "read that aloud" or "read it aloud" or "read last reply" or
            "emergency stop" or "listen in mandarin" or "listen in english" or "go ahead and take control" or
            "can you hear me" or "hey airglide, can you hear me" or "hey airglide can you hear me") return true;
        if (TaskListQuery.Parse(words) != null || Interruption.Parse(words) != null || RuleDirective.Parse(words) != null) return true;
        if (Reply is { } shown && shown.Edit(words) != null) return true;
        var request = new Assignment(words);
        string prompt = InApp(new DisplayRequest(request.Prompt).Prompt);
        if (prompt.Length == 0) return false;
        if (NamedClick.Parse(prompt) != null || TargetQuery.Parse(prompt)?.Intent == TargetQuery.IntentKind.Locate ||
            FocusedEdit.Parse(prompt) != null || Tools.Direct(prompt) != null || Edit.Parse(prompt, null) != null) return true;
        if (ConversationTool.From(prompt, Current, true) != null) return true;
        try { return AppTarget.ResolveResult(prompt, Apps?.Invoke()).Target != null; }
        catch (Exception) { return false; }
    }

    void VoiceCommand(string words)
    {
        if (narration.ShouldIgnoreHeardInput(words)) return;
        string normalized = TrimPunctuation(words.ToLowerInvariant(), false);
        if (normalized is "stop listening" or "停止监听" or "停止聆听") { StopVoice(); return; }
        if (normalized is "stop" or "disconnect" or "停止" or "取消") { Stop(); return; }
        Submit(words, true);
    }

    void VoiceError(string message)
    {
        StopVoice();
        Status = message;
    }

    public void StopVoice()
    {
        voiceTurn = Guid.NewGuid();
        sounds.Stop();
        endpoint.Reset();
        freshTurn = false;
        voiceTask?.Cancel();
        silence?.Cancel();
        speech.Stop();
        localSpeech.Stop();
        if (Listening) status = "";
        Listening = false;
        Meter.Level = 0;
        Publish();
    }

    static string TrimPunctuation(string text, bool whitespace)
    {
        bool Cut(char c) => char.IsPunctuation(c) || whitespace && char.IsWhiteSpace(c);
        int start = 0, end = text.Length;
        while (start < end && Cut(text[start])) start++;
        while (end > start && Cut(text[end - 1])) end--;
        return text[start..end];
    }

    public void Submit(string input, bool spoken = false)
    {
        if (string.IsNullOrWhiteSpace(input)) return;
        if (!spoken)
        {
            if (Listening)
            {
                speech.NotifyTypedInput(input);
                localSpeech.NotifyTypedInput(input);
            }
            // A typed correction supersedes a recognition hypothesis still
            // waiting for silence. Its late final must never execute too.
            if (Listening && (endpoint.IsOpen || endpoint.Draft.Length > 0))
            {
                silence?.Cancel();
                endpoint.Cancel();
                StartDictation();
            }
            Draft = "";
            Fold();
        }
        Status = "";
        if (HandleSessionCommand(input)) return;
        if (RuleDirective.Parse(input) is { } command)
        {
            ChangeRule(command);
            return;
        }
        if (spoken && RuleStore.Markers.Rules.Count != 0)
        {
            var hits = RuleStore.Markers.Evaluate(new SpeechUtterance(input, "me", true));
            if (hits.Count != 0)
            {
                Status = string.Join(" · ", hits.Select(hit => hit.BadgeText));
                return;
            }
        }
        if (Rules.Count != 0 && Trigger(new RuleTrigger.Phrase(input), spoken)) return;
        RunRequest(input, spoken);
    }

    bool HandleSessionCommand(string input)
    {
        string text = TrimPunctuation(input.ToLowerInvariant(), true);
        if (text is "read that aloud" or "read it aloud" or "read last reply")
        {
            if (Reply is not { } reply) { Status = "Choose a reply first."; return true; }
            if (!narration.SpeakSelected(reply.Text, owner: Selected?.Id)) OpenVoice();
            return true;
        }
        if (TaskListQuery.Parse(input) is { } query)
        {
            var snapshot = team.Snapshot();
            if (query == TaskListQuery.FullHistory && snapshot.Historical.Count != 0)
            {
                // One report assistant shows the history too.
                if (ReportWorker is { } report) RunRequest("task history", false, history: snapshot, on: report);
                else RunRequest("In parallel, task history", false, history: snapshot);
                return true;
            }
            ShowTaskList(snapshot.FormattedReport(query == TaskListQuery.FullHistory));
            return true;
        }
        if (text is "stop" or "disconnect" or "emergency stop") { Stop(); return true; }
        if (text is "listen in mandarin" or "listen in english" or "用英语听" or "用中文听")
        {
            bool chinese = text.Contains("mandarin") || text.Contains("中文");
            var locale = new Locale(chinese ? "zh-CN" : "en-US");
            speech.SetLocale(locale);
            localSpeech.SetLocale(locale);
            Status = chinese ? "普通话" : "English";
            return true;
        }
        if (text == "go ahead and take control")
        {
            takeover.ResumeAssistantControl();
            Status = "Ready for your next request";
            return true;
        }
        int index = Array.FindIndex(new[] { "first", "second", "third", "fourth" }, ordinal =>
            text == "stop the " + ordinal || text == "stop the " + ordinal + " task" || text == "cancel the " + ordinal + " task");
        if (index >= 0)
        {
            if (index >= Workers.Count) { Status = "No such task."; return true; }
            CancelTask(Workers[index]);
            return true;
        }
        var interruption = Interruption.Parse(input);
        switch (interruption)
        {
            case null: return false;
            case Interruption.EndVoice:
                StopVoice();
                SilenceReply();
                break;
            case Interruption.EmergencyStop: Stop(); break;
            case Interruption.Pause or Interruption.HandBack or Interruption.StopAll:
                if (interruption is Interruption.HandBack) takeover.MarkHumanControl();
                SilenceReply();
                foreach (var worker in Workers.Where(worker => worker.Running).ToArray()) CancelTask(worker);
                Status = "Stopped desktop work. Send a new request to continue.";
                break;
            case Interruption.StopTask stop:
                if (stop.Target is { } target)
                {
                    var matches = Workers.Where(worker => worker.Running &&
                        worker.Title.Contains(target, StringComparison.CurrentCultureIgnoreCase)).ToList();
                    if (matches.Count != 1)
                    {
                        Status = "Select the task you want to stop.";
                        return true;
                    }
                    CancelTask(matches[0]);
                }
                else if (Selected is { } selected) CancelTask(selected);
                break;
            case Interruption.ContextCheck:
                var previous = Current.Previous;
                Status = previous.Count >= 2 ? "Last request · " + previous[^2]
                    : "I don’t have a prior turn here. Please restate the task.";
                break;
        }
        return true;
    }

    /// Stops one task at its next safe boundary and leaves the others alone.
    public void CancelTask(Worker worker, bool clearWaiting = true)
    {
        keptCoaching.Remove(worker.Id);
        if (clearWaiting) worker.Waiting.Clear();
        if (PendingWorker == worker) ResolveApproval(false);
        if (Selected == worker) SilenceReply();
        Annotations.DismissWorker(worker.Id);
        team.CancelWorker(worker.Id, "Stopped by user", inputLane);
        worker.Progress = "Stopped";
        Publish();
        if (clearWaiting) ScheduleClose(worker);
    }

    static readonly Regex correction = new(@"(?i)^(?:actually\b|no,|instead\b|wait,|correction\b|i meant\b|不要|改成)[,:\s]*");

    /// Runs a request on the selected assistant, or on the one given: a queued request on the
    /// assistant it waited for, or the task history on the report assistant.
    void RunRequest(string input, bool spoken, Rule? sourceRule = null, TaskOverviewSnapshot? history = null,
        Worker? on = null, bool fromQueue = false)
    {
        // An assistant whose task a correction stopped. When the correction starts no task on it,
        // as when it is empty or fails at once, what waits behind runs now, or the assistant may close.
        Worker? corrected = null;
        try { StartRequest(input, spoken, sourceRule, history, on, fromQueue, ref corrected); }
        finally
        {
            if (corrected is { Running: false }) TaskEnded(corrected);
        }
    }

    void StartRequest(string input, bool spoken, Rule? sourceRule, TaskOverviewSnapshot? history, Worker? on,
        bool fromQueue, ref Worker? corrected)
    {
        var request = new Assignment(input);
        string goal = request.Prompt;
        var owner = on ?? Selected;
        if (!request.Parallel && owner is { Running: true } interrupted && correction.Match(goal) is { Success: true } prefix)
        {
            string previousGoal = interrupted.Title;
            // The correction replaces the task in hand; what waits behind it still runs after.
            CancelTask(interrupted, clearWaiting: false);
            corrected = interrupted;
            interrupted.Previous.Add("Interrupted request: " + Prefix(previousGoal));
            goal = goal[prefix.Length..];
        }
        var placement = new DisplayRequest(goal);
        bool secondary = placement.Secondary;
        string prompt = InApp(placement.Prompt);
        if (prompt.Length == 0)
        {
            if (secondary) Status = "What should I open on the other screen?";
            return;
        }
        // A queued request starting by itself leaves the status and the reply being read alone.
        if (!fromQueue)
        {
            if (!Running) SilenceReply();
            Status = "";
        }
        bool preview = prompt.ToLowerInvariant() == "/demo";
        if (!request.Parallel && owner is { Running: true, HasEditor: true } exporting &&
            Edit.Parse(prompt, exporting.Editor.Studio.State.Last) == Edit.CancelExport)
        {
            Status = exporting.Editor.Studio.CancelExport() ?? "No export in progress.";
            return;
        }

        if (!secondary && !request.Parallel && owner is { Result: { } shown } && shown.Edit(prompt) is { } edited)
        {
            Annotations.ApplyLocalEdit(prompt, workerID: owner.Id);
            if (edited.Dismiss == true) DismissReply(owner);
            else
            {
                owner.ClearCursor();
                owner.Result = shown.Styled(Drawn(edited.Style ?? new ReplyStyle()));
            }
            return;
        }
        string check = TrimPunctuation(prompt.ToLowerInvariant(), false);
        bool hearingCheck = check is "can you hear me" or "hey airglide, can you hear me" or "hey airglide can you hear me"
            || request.Parallel && check == "hear me";
        DesktopDisplay? sideDisplay = null;
        if (secondary)
        {
            try { sideDisplay = DisplayRequest.ResolveSecondary(Display, Topology, placement.Preference).Display; }
            catch (Exception e)
            {
                Status = e.Message;
                return;
            }
        }
        var config = Settings;
        var direct = preview ? null : Tools.Direct(prompt);
        bool local = config == null || config.Kind == Profile.Tools;
        bool nativeActions = local || config!.UsesScreen && config.AllowActions;
        var edit = secondary || preview ? null : FocusedEdit.Parse(prompt);
        // A named local press can use Desktop Control alone. A guide-only
        // profile must still review the exact control before any input.
        var click = secondary || preview ? null : NamedClick.Parse(prompt);
        var controlQuery = secondary || preview ? null : TargetQuery.Parse(prompt);
        bool locate = controlQuery?.Intent == TargetQuery.IntentKind.Locate && Desktop.CanControl;
        var conversation = request.Parallel ? Standby : owner ?? Standby;
        var tool = secondary || preview || click != null || edit != null || hearingCheck ? null
            : ConversationTool.From(prompt, conversation, spoken);
        if (history != null) tool = new ConversationTool.History(history);
        if (tool is ConversationTool.Editing && (!conversation.HasEditor || conversation.Editor.ActiveDomain == null) &&
            !prompt.Contains('/') && Edit.ParseSequence(prompt, conversation.HasEditor ? conversation.Editor.Studio.State.Last : null) is { Count: 1 } &&
            Edit.Parse(prompt, conversation.HasEditor ? conversation.Editor.Studio.State.Last : null) != null) tool = null;
        // An explicit app name is a local request. It needs neither a screenshot
        // nor a model's permission to synthesize keyboard input.
        AppTarget? target;
        try
        {
            target = !secondary && !preview && tool == null && direct == null && click == null && edit == null
                ? AppTarget.ResolveOrFail(prompt, Apps?.Invoke()) : null;
        }
        catch (Exception e)
        {
            Status = e.Message;
            return;
        }
        bool movieMode = local && tool == null && !secondary && !preview && !hearingCheck && target == null &&
            direct == null && (Desktop.MovieMode || IsMovieEdit(prompt, owner ?? Current));
        if (config == null && !(hearingCheck || secondary || preview || movieMode || tool != null || locate ||
            direct != null || target != null || click != null || edit != null))
        {
            Status = "Choose a model in Settings to continue.";
            if (!spoken)
            {
                Draft = prompt;
                OpenSettings();
            }
            return;
        }

        if (movieMode && !request.Parallel && owner is { Editing: true, Running: true } editor)
        {
            editor.FollowUps.Add(prompt);
            return;
        }

        // A request without a parallel cue waits for the busy assistant instead of starting another one.
        if (!request.Parallel && owner is { Running: true } busy)
        {
            if (hearingCheck && !secondary)
            {
                string answer = spoken ? "Yes, I can hear you" : "I can read your message";
                Status = answer;
                if (spoken) narration.SpeakReply(answer, busy.Id);
                return;
            }
            if (busy.Waiting.Count >= WorkerCoordinator.MaxWaiting)
            {
                Status = WorkerCoordinator.QueueFull;
                return;
            }
            busy.Waiting.Add(new WaitingRequest(input, spoken, sourceRule));
            ShowWaiting(busy);
            return;
        }
        Worker worker;
        if (!request.Parallel && owner != null) worker = owner;
        else if (ParallelAssistant() is { } opened)
        {
            worker = opened.Worker;
            if (opened.Spawned) UpdatePanels();
        }
        else
        {
            Status = WorkerCoordinator.AtCapacity;
            return;
        }
        // A queued request that starts by itself keeps the reply before it on screen until it has its own,
        // so each answer can be read. A private reply stays private: it never becomes the next request's context.
        var kept = fromQueue ? worker.Result : null;
        bool keptPrivate = worker.LocalOnlyReply;
        var last = worker.LocalOnlyReply ? null : worker.Result ?? (secondary && !Current.LocalOnlyReply ? Reply : null);
        worker.LocalOnlyReply = false;
        if (!fromQueue)
        {
            if (secondary && !Compact) Fold();
            if (!Compact && worker != Selected) Fold();
            team.Select(worker);
        }
        // A new task keeps the assistant open, and only the task history keeps it the report assistant.
        CancelClose(worker);
        if (history != null) MarkReport(worker);
        else worker.IsTaskList = false;
        // The pointer and coaching of the task before stay too, the coaching until this task has its own reply.
        if (fromQueue)
            keptCoaching[worker.Id] = Annotations.Annotations.Where(item => item.WorkerID == worker.Id).Select(item => item.Id).ToList();
        else
        {
            keptCoaching.Remove(worker.Id);
            Annotations.DismissWorker(worker.Id);
            worker.ClearCursor();
        }
        ulong generation = worker.BeginTask(prompt);
        if (kept != null)
        {
            worker.Result = kept;
            worker.LocalOnlyReply = keptPrivate;
        }
        worker.SourceRule = sourceRule;
        worker.Editing = movieMode;
        if (hearingCheck && !secondary)
        {
            Finish(worker, new("done", spoken ? "Yes, I can hear you" : "I can read your message"), null);
            TaskEnded(worker);
            return;
        }

        var begin = new TaskCompletionSource();
        worker.Task = WorkerTask.Run(async token =>
        {
            await begin.Task;
            try
            {
                var display = Desktop.Display(worker);
                Step step;
                if (sideDisplay is { } side)
                {
                    worker.Progress = "Working on other screen";
                    step = Done(await Desktop.OnSide(prompt, last, config, side)(worker, token));
                }
                else if (preview) step = Done(await Preview(worker, token));
                else if (tool is ConversationTool.Translation)
                    step = await tool.Perform(prompt, worker, display, Desktop, config, token: token);
                else if (tool != null) step = await PerformTool(tool, worker, display, config, token);
                else if (edit != null) step = await InsertText(edit, worker, display, token);
                else if (click != null) step = await ClickControl(click, worker, display, !nativeActions, token);
                else if (target != null) step = Done(await OpenApp(target, worker, display, token));
                else if (locate && await LocateControl(worker, display, token) is { } guidance) step = guidance;
                else if (locate && config == null)
                    throw new UserIssue("Couldn’t identify a unique visible control. Try the exact label.");
                else if (!local && direct is { Action: "calculate" } sum) step = new("done", Calculator.Evaluate(sum.Text));
                else if (local) step = await RunTool(worker, config, display, token);
                else if (direct != null && nativeActions) step = new("done", await Execute(direct, worker, display, token));
                else step = await RunVision(worker, config!, display, last, token);
                token.ThrowIfCancellationRequested();
                if (!worker.IsCurrent(generation)) return;
                if (tool is { LocalOnly: true })
                {
                    // Keep private history out of model context and synthesized speech.
                    worker.LocalOnlyReply = true;
                    DropKeptCoaching(worker);
                    worker.Complete(new Reply(step.Message) { Style = new ReplyStyle().Apply(step.Style ?? new()) }, generation, "");
                    if (step.Dismiss == true) worker.Result = null;
                    Publish();
                }
                else Finish(worker, step, last);
            }
            catch (Exception e)
            {
                if (token.IsCancellationRequested || !worker.Fail(e.Message, generation)) return;
                if (Selected == worker)
                {
                    Status = e.Message;
                    if (worker.Draft.Length == 0) worker.Draft = prompt;
                }
                Publish();
            }
            TaskEnded(worker);
        });
        begin.SetResult();
    }

    readonly Dictionary<Guid, CancellationTokenSource> closing = new();
    readonly Dictionary<Guid, DateTimeOffset> closeTimes = new();
    /// Coaching from the task before a queued request, kept on screen until that request has its own reply.
    readonly Dictionary<Guid, List<Guid>> keptCoaching = new();
    /// Whether the pointer is over an assistant's bar, or null when its bar is not on screen.
    /// The app reads the pointer; tests leave it unknown.
    public Func<Worker, bool?> PointerOver = _ => null;
    /// How long a bar stays after the pointer leaves it, and between checks while something keeps it open.
    public static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(3);

    /// How long a finished extra assistant stays open: longer for a longer reply or error,
    /// and at least 12 seconds after a failed or stopped task.
    public static TimeSpan CloseDelay(Worker worker)
    {
        string text = worker.Error ?? worker.Result?.Text ?? "";
        double seconds = Math.Clamp(5 + 0.05 * text.Length, 8, 30);
        if (worker.Error != null || worker.Status is WorkerStatus.Failed or WorkerStatus.Cancelled) seconds = Math.Max(12, seconds);
        return TimeSpan.FromSeconds(seconds);
    }

    /// The pointer entered or left an assistant's bar. Once it leaves, a finished extra assistant
    /// stays at least a few more seconds.
    public void Hover(Worker worker, bool over)
    {
        worker.Hovered = over;
        if (over || !closeTimes.TryGetValue(worker.Id, out var due)) return;
        var grace = Now() + CloseGrace;
        closeTimes[worker.Id] = due > grace ? due : grace;
        ArmClose(worker);
    }

    /// A click on an assistant's mark keeps it open until its next task ends.
    public void KeepOpen(Worker worker) => CancelClose(worker);

    /// The assistant showing the task list, while it has no other task.
    Worker? ReportWorker => Workers.FirstOrDefault(worker => worker.IsTaskList && !worker.Running);

    void MarkReport(Worker report)
    {
        foreach (var worker in Workers) worker.IsTaskList = worker == report;
    }

    /// Shows the task list in one report assistant: the one already showing it, or another opened
    /// under the same limit as parallel requests. With three assistants at work, the list shows in the status.
    void ShowTaskList(string text)
    {
        var opened = ReportWorker == null ? ParallelAssistant() : null;
        if ((ReportWorker ?? opened?.Worker) is not { } report)
        {
            Status = text;
            return;
        }
        MarkReport(report);
        keptCoaching.Remove(report.Id);
        Annotations.DismissWorker(report.Id);
        report.ClearCursor();
        report.Title = "Tasks";
        report.Progress = "";
        report.Error = null;
        // A finished report, whatever the assistant did before: it closes like a completed task.
        report.SetStatus(WorkerStatus.Idle);
        report.CorrectionTarget = null;
        report.LocalOnlyReply = true;
        report.Result = new Reply(text);
        UpdatePanels();
        Select(report);
        ScheduleClose(report);
    }

    /// An assistant for a parallel request or the task list: a new one below the limit of three, otherwise
    /// the free extra one used longest ago, never one still in use or one that shows something elsewhere.
    (Worker Worker, bool Spawned)? ParallelAssistant()
    {
        if (Workers.Count < WorkerCoordinator.MaxAssistants) return (team.SpawnWorker(select: false), true);
        var free = Workers.Skip(1).Where(worker => IsFree(worker) && !InUse(worker))
            .MinBy(worker => worker.UpdatedAt ?? DateTimeOffset.MinValue);
        if (free == null) return null;
        // A reused assistant starts like a new one.
        CancelClose(free);
        keptCoaching.Remove(free.Id);
        Annotations.DismissWorker(free.Id);
        free.StartOver(team.FocusMode);
        return (free, false);
    }

    static bool Busy(Worker worker) => worker.Running || WorkerStatusText.IsActive(worker.Status);

    /// Finished, with nothing waiting, not under the pointer, not selected with words in its field,
    /// and showing nothing outside its bar.
    bool IsFree(Worker worker) => !Busy(worker) && worker.Waiting.Count == 0 && !worker.Hovered &&
        !worker.HasLiveOutput && !(worker == Selected && worker.Draft.Length > 0);

    /// True for a finished assistant other than the first, with nothing waiting on it.
    /// The last one left is always the first, so it never closes by itself either.
    bool ClosesItself(Worker worker) =>
        Workers.Count > 0 && Workers[0] != worker && Workers.Contains(worker) && !Busy(worker) && worker.Waiting.Count == 0;

    /// True while the assistant is still in use: under the pointer, waiting for a review, reading its reply
    /// aloud, selected with the field open or words in it, or showing something outside its bar that
    /// closing it would take away: a side panel, the editor or an export, media, translation or coaching.
    bool InUse(Worker worker)
    {
        if (worker.Hovered || PointerOver(worker) == true || PendingWorker == worker) return true;
        if (narration.Reads(worker.Id) || Selected == worker && (!Compact || worker.Draft.Length > 0)) return true;
        return worker.HasLiveOutput || Annotations.Annotations.Any(item => item.WorkerID == worker.Id);
    }

    // The pointer itself decides while the bar is on screen: a bar that appears under a resting pointer
    // gets no hover start, and one that hides gets no hover end.
    bool KeepsOpen(Worker worker)
    {
        var over = PointerOver(worker);
        if (worker.Hovered || over == true)
        {
            worker.Hovered = over ?? true;
            return true;
        }
        return InUse(worker);
    }

    void ScheduleClose(Worker worker)
    {
        if (!ClosesItself(worker))
        {
            CancelClose(worker);
            return;
        }
        closeTimes[worker.Id] = Now() + CloseDelay(worker);
        ArmClose(worker);
    }

    void ArmClose(Worker worker)
    {
        if (closing.Remove(worker.Id, out var previous)) previous.Cancel();
        if (!closeTimes.TryGetValue(worker.Id, out var due)) return;
        var source = closing[worker.Id] = new CancellationTokenSource();
        _ = Wait();

        async Task Wait()
        {
            int wait = (int)Math.Ceiling((due - Now()).TotalMilliseconds);
            try
            {
                if (wait > 0) await Sleep(wait, source.Token);
                else await Task.Yield();
            }
            catch (OperationCanceledException) { return; }
            if (source.IsCancellationRequested || !closing.TryGetValue(worker.Id, out var current) || current != source) return;
            CloseIfDue(worker);
        }
    }

    void CloseIfDue(Worker worker)
    {
        closing.Remove(worker.Id);
        if (!closeTimes.TryGetValue(worker.Id, out var due) || !ClosesItself(worker))
        {
            CancelClose(worker);
            return;
        }
        var now = Now();
        if (now < due) ArmClose(worker);
        else if (KeepsOpen(worker))
        {
            // Checked again a little later, so it closes soon after the last thing that keeps it open ends.
            closeTimes[worker.Id] = now + CloseGrace;
            ArmClose(worker);
        }
        else Remove(worker, byItself: true);
    }

    void CancelClose(Worker worker)
    {
        if (closing.Remove(worker.Id, out var pending)) pending.Cancel();
        closeTimes.Remove(worker.Id);
    }

    /// Starts what waits on an assistant once its task has ended, or else lets it close by itself.
    void TaskEnded(Worker worker)
    {
        while (!worker.Running && Workers.Contains(worker) && worker.Waiting.Count > 0)
        {
            var next = worker.Waiting[0];
            worker.Waiting.RemoveAt(0);
            RunRequest(next.Input, next.Spoken, next.SourceRule, on: worker, fromQueue: true);
        }
        // The note of what waits follows the queue, and any other status stays.
        if (worker.Waiting.Count > 0 && Selected == worker && status.StartsWith("Next: ")) ShowWaiting(worker);
        else Publish();
        if (!worker.Running) ScheduleClose(worker);
    }

    /// A queued request has its own reply, so the coaching kept from the reply before it goes.
    void DropKeptCoaching(Worker worker)
    {
        if (keptCoaching.Remove(worker.Id, out var ids))
            foreach (var id in ids) Annotations.Dismiss(id);
    }

    void ShowWaiting(Worker worker)
    {
        var first = worker.Waiting[0].Input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string words = string.Join(' ', first.Take(5)) + (first.Length > 5 ? "…" : "");
        string note = "Next: " + words + (worker.Waiting.Count > 1 ? $" · {worker.Waiting.Count} waiting" : "");
        if (Selected == worker) Status = note;
        Publish();
    }

    static readonly Regex andApp = new(@"^(?<head>(?:(?:please|can you|could you) )?(?:click|press|tap|point to|where is|find|locate|show me|highlight)\b.*\S) and (?<app>[^,]+?)[.!?]*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Speech recognition often hears "in Calculator" as "and Calculator". When the words after the last
    // "and" of a click or point name an app, they are read as the app. "click Save and close" stays as it is.
    string InApp(string prompt)
    {
        if (andApp.Match(prompt) is not { Success: true } match || match.Groups["head"].Value.Contains(" in ", StringComparison.OrdinalIgnoreCase))
            return prompt;
        string app = match.Groups["app"].Value.Trim();
        AppTarget? named;
        try { named = AppTarget.ResolveResult("open " + app, Apps?.Invoke()).Target; }
        catch (Exception) { return prompt; }
        return named == null ? prompt : match.Groups["head"].Value + " in " + app;
    }

    static readonly Regex namesMovie = new(@"(?i)\b(movie|video|clip|film|sequence)\b");

    // A movie edit, but an export only goes to the movie when a clip is open or the words name one,
    // so "export the diagram as PNG" is never taken for a movie export.
    bool IsMovieEdit(string prompt, Worker worker)
    {
        var last = worker.HasEditor ? worker.Editor.Studio.State.Last : Adjustment.Zoom;
        if (Edit.Parse(prompt, last) is not { } edit) return false;
        if (edit.Name is not ("export" or "verifyExport" or "cancelExport")) return true;
        return Desktop.MovieMode || worker.HasEditor && worker.Editor.Studio.IsOpen || namesMovie.IsMatch(prompt);
    }

    static Step Done(Result result) => new("done", result.Message, Style: result.Style);

    // A named color is kept as the hex value the bubble draws, the way the bars compare it.
    static ReplyStyle Drawn(ReplyStyle style) => ReplyStyle.Rgb(style.Color) is uint rgb && style.Color?.StartsWith('#') != true
        ? style with { Color = $"#{rgb:X6}" } : style;

    /// Loads the model client for a request. Tests replace it.
    public Func<Profile, CancellationToken, Task<Provider>> LoadProvider = (profile, token) => Provider.Load(profile, token);
    /// The apps a request can name. Tests set it; otherwise the installed and running apps are read.
    public Func<AppCatalog>? Apps { get; set; }

    // Every response this client reads first reports its limits for this worker only.
    async Task<Provider> Client(Worker worker, Profile config, CancellationToken token)
    {
        ulong generation = worker.Generation;
        var client = await LoadProvider(config, token);
        client.OnUsage = metadata =>
        {
            if (!worker.IsCurrent(generation)) throw new OperationCanceledException();
            return HandleUsage(metadata, worker, token);
        };
        return client;
    }

    /// Reads the limits a provider reported with a response. Past the warning threshold the
    /// worker pauses here, before the response is interpreted, until the person continues.
    public async Task HandleUsage(ProviderLimitMetadata metadata, Worker worker, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var tracker = worker.Allowance;
        if (metadata.HighestReportedUsage is { } usage && usage.Percent < 50 &&
            tracker.Snapshots.TryGetValue(usage.Bucket, out var previous) && previous.UsagePercent >= 50)
            tracker.RecordReset(usage.Bucket);
        // Failed requests surface the provider's retry or billing instructions through the client.
        if (metadata.StatusCode is < 200 or > 299)
        {
            if (metadata.StatusCode == 402 || metadata.IsQuotaExhaustedCode) StopVoice();
            return;
        }
        var result = tracker.Ingest(metadata, worker.Draft, Listening);
        if (result?.Kind != ProviderLimitState.StateKind.ThresholdPaused || tracker.ActivePause is not { } pause)
        {
            if (tracker.ActiveNotice is { } notice)
            {
                worker.Progress = notice.Message;
                tracker.ClearNotice();
            }
            return;
        }
        StopVoice();
        ulong generation = worker.Generation;
        var resume = new TaskCompletionSource<UsageRecoveryAction>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.UsageResume = resume;
        worker.SetStatus(WorkerStatus.Paused, $"{pause.Bucket.RawValue} at {pause.UsagePercent}% · Paused");
        Publish();
        // A worker that is stopped or redirected while it waits never resumes.
        void Watch() { if (!worker.IsCurrent(generation)) resume.TrySetCanceled(); }
        worker.Changed += Watch;
        try
        {
            // Suspend before interpreting the response. Continuing must never replay a request.
            var action = await resume.Task.WaitAsync(token);
            if (!worker.IsCurrent(generation) || tracker.Recover(action) is not UsageRecoveryOutcome.Resumed resumed)
                throw new OperationCanceledException();
            token.ThrowIfCancellationRequested();
            if (worker.Draft.Length == 0) worker.Draft = resumed.Draft;
            worker.SetStatus(WorkerStatus.Running, "Working");
            if (resumed.ResumeListening && !Listening) ToggleMic();
        }
        finally
        {
            worker.Changed -= Watch;
            worker.UsageResume = null;
            tracker.Recover(UsageRecoveryAction.ContinueWork);
            Publish();
        }
    }

    static string Prefix(string text) => text.Length > 800 ? text[..800] : text;

    async Task<Result> Preview(Worker worker, CancellationToken token)
    {
        await Sleep(550, token);
        worker.Fly(new("highlight", "Start menu", .005, .948, .052, .05), Desktop.Size);
        await Sleep(3200, token);
        return new("Ready when you are");
    }

    Task<Step> PerformTool(ConversationTool tool, Worker worker, Desktop display, Profile? config, CancellationToken token) =>
        inputLane.Run(worker.Id, async () =>
        {
            if (takeover.ExplicitHumanControl) throw new UserIssue("You have control.");
            // The selection is read before the review and must be the same once it is allowed.
            string? selection = tool.ReadsSelection ? await Desktop.SelectedText(display, token) : null;
            if (tool.Review is { } label)
                await Confirm(new("done", label + " · " + worker.Title), worker, token, required: true);
            if (!Desktop.Unchanged(display)) throw new UserIssue("Display changed. Try again.");
            try
            {
                string text = "";
                if (selection != null)
                {
                    if (await Desktop.SelectedText(display, token) != selection)
                        throw new UserIssue("The selection changed. Check the document and try again.");
                    if (selection.Length is < 1 or > 200_000)
                        throw new UserIssue("Select between 1 and 200,000 characters in an editable document.");
                    text = selection;
                }
                return await tool.Perform(worker.Title, worker, display, Desktop, config, text, token);
            }
            finally { inputLane.DidChangeDesktop(worker.Id); }
        }, token);

    public void Select(Worker worker)
    {
        if (!Workers.Contains(worker) || Selected == worker) return;
        if (!Compact) Fold();
        team.Select(worker);
        Status = worker.Error ?? "";
    }

    /// Closes an assistant and everything it opened, as its × does. Closing the first makes the next one first.
    public void Remove(Worker worker) => Remove(worker, byItself: false);

    // An assistant that closes by itself has nothing open elsewhere and nothing of its own being read, so it
    // takes nothing else with it: another assistant's reply keeps being read, and the status stays unless it
    // shows this assistant's own error. When it was selected, the first assistant that is not busy takes the
    // selection, or else the first one.
    void Remove(Worker worker, bool byItself)
    {
        CancelClose(worker);
        keptCoaching.Remove(worker.Id);
        worker.IsTaskList = false;
        Annotations.DismissWorker(worker.Id);
        if (worker.HasEditor) worker.Editor.Close();
        bool wasSelected = Selected == worker;
        if (wasSelected)
        {
            if (!byItself)
            {
                Fold();
                SilenceReply();
                status = "";
            }
            else if (worker.Error is { } error && status == error) status = "";
        }
        if (PendingWorker == worker) ResolveApproval(false);
        team.RemoveWorker(worker.Id, inputLane: inputLane);
        if (byItself && wasSelected && (Workers.FirstOrDefault(other => !Busy(other)) ?? Workers.FirstOrDefault()) is { } next)
            team.Select(next);
        UpdatePanels();
        Publish();
    }

    void Finish(Worker worker, Step step, Reply? last)
    {
        // The task's own result replaces any private reply kept on screen while it ran, and its coaching.
        worker.LocalOnlyReply = false;
        DropKeptCoaching(worker);
        string text = step.Message.Length == 0 && step.Action != "done" ? step.Label : step.Message;
        if (step.Dismiss == true) worker.Result = null;
        else if (step.Restyle == true && last != null) worker.Result = last with { Style = last.Style.Apply(step.Style ?? new()) };
        else
        {
            var answer = new Reply(text.Length == 0 ? "Done" : text) { Style = new ReplyStyle().Apply(step.Style ?? new()) };
            worker.Result = answer;
            if (Selected == worker && !step.NeedsInput)
            {
                if (CommentReadAloudRequest.Parse(worker.Title)?.SpeakAloud == true)
                {
                    if (!narration.SpeakSelected(answer.Text, SpeechSource.CommentSummary, owner: worker.Id)) OpenVoice();
                }
                else narration.SpeakReply(answer.Text, worker.Id);
            }
        }
        worker.Complete(worker.Result, worker.Generation, "");
        string reply = worker.Result?.Text ?? "";
        worker.Previous = worker.Previous.Append(Prefix(worker.Title)).Append(Prefix(reply)).TakeLast(6).ToList();
        if (Selected == worker) status = "";
        Publish();
    }

    Task<Result> OpenApp(AppTarget target, Worker worker, Desktop display, CancellationToken token) =>
        inputLane.Run(worker.Id, async () =>
        {
            if (takeover.ExplicitHumanControl) throw new UserIssue("You have control.");
            Desktop.ReleaseBar(worker);
            if (Desktop.InFront(target, display)) return new Result($"{target.Name} is already in front");
            worker.Progress = $"Opening {target.Name}";
            token.ThrowIfCancellationRequested();
            try
            {
                var opened = await Desktop.Open(target, display, token);
                token.ThrowIfCancellationRequested();
                if (!Desktop.Unchanged(display)) throw new UserIssue("The display changed. Try again on the current screen.");
                return opened;
            }
            finally { inputLane.DidChangeDesktop(); }
        }, token);

    async Task<Step> InsertText(FocusedEdit edit, Worker worker, Desktop display, CancellationToken token)
    {
        var state = Desktop.Read(display);
        var selection = Desktop.Selection(state.Front, display);
        var action = new Step("type", Text: edit.Text).Validated();
        return await inputLane.Run(worker.Id, async () =>
        {
            await Confirm(new Step("done", edit.Review(selection.Range.Length, state.FrontName)), worker, token, required: true);
            if (!Desktop.Unchanged(display) || !state.Matches(Desktop.Read(display), action, display.Bounds))
                throw new UserIssue("The target window changed. Try again.");
            try { await selection.Insert(edit.Text, state.Front, token); }
            finally { inputLane.DidChangeDesktop(); }
            return new Step("done", $"Edited {state.FrontName}");
        }, token);
    }

    async Task<Step> ClickControl(NamedClick request, Worker worker, Desktop display, bool review, CancellationToken token)
    {
        if (!Desktop.CanControl) throw new UserIssue("Turn on Desktop Control in Airglide → Permissions.");
        // The app the person was using gets the keyboard back from the bar before its control is found.
        Desktop.ReleaseBar(worker);
        var state = Desktop.Read(display);
        if (request.App is { } app && !NamesFrontApp(app, state, display))
            throw new UserIssue($"Bring {app} to the front, then try again.");
        worker.Progress = $"Finding {request.Label}";
        // The label names one control the same way pointing at it does: a tab, the text in a button or
        // a split button around it never competes with the button itself.
        var matches = ControlGrounder.OneTarget(await Desktop.Scan(state.Front, display, request.Label, token),
            control => control.Frame, control => control.Role, control => control.Role != "Text");
        token.ThrowIfCancellationRequested();
        if (matches.Count != 1)
            throw new UserIssue($"Couldn’t identify one visible “{request.Label}” control in {state.FrontName}.");
        var control = matches[0];
        var click = control.Click(display.Bounds);
        return await inputLane.Run(worker.Id, async () =>
        {
            if (!state.Matches(Desktop.Read(display), click, display.Bounds))
                throw new UserIssue("The target window changed. Try again.");
            worker.Fly(click, display.Bounds.Size);
            await Confirm(click, worker, token, control.Name, control.Frame, required: review);
            await ActionPace.Current.BeforeInput(token, (wait, cancel) => Sleep((int)wait.TotalMilliseconds, cancel));
            if (!Desktop.Unchanged(display) || !state.Matches(Desktop.Read(display), click, display.Bounds))
                throw new UserIssue("The target window changed. Try again.");
            var before = await Desktop.Observe(control, state, token);
            try
            {
                await control.Press(state.Front, token);
                worker.ExpireCursor(1.2);
                worker.Progress = $"Checking {control.Name}";
                for (int i = 0; i < 6; i++)
                {
                    await Sleep(110, token);
                    var after = await Desktop.Observe(control, Desktop.Read(display), token);
                    if (!Equals(before, after)) return new Step("done", $"Pressed {control.Name} · {state.FrontName} changed");
                }
                return new Step("done", $"Pressed {control.Name} once. Check {state.FrontName} for the result.");
            }
            finally { inputLane.DidChangeDesktop(); }
        }, token);
    }

    /// True when the app a request names is the one in front: by its identity, its name, or the
    /// " - App" ending of its window title, so "Microsoft Edge" matches msedge.
    bool NamesFrontApp(string app, Workspace state, Desktop display)
    {
        string spoken = app.Trim();
        bool Same(string? name) => name != null && string.Equals(name.Trim(), spoken, StringComparison.CurrentCultureIgnoreCase);
        if (Same(state.FrontName)) return true;
        string? title = state.Windows.FirstOrDefault(window => window.Pid == state.Front)?.Title;
        if (title != null && title.EndsWith(" - " + spoken, StringComparison.CurrentCultureIgnoreCase)) return true;
        AppTarget? named;
        try { named = AppTarget.ResolveResult("open " + spoken, Apps?.Invoke()).Target; }
        catch (Exception) { return false; }
        return named != null && (state.IsFrontmost(named.Bundle) || Desktop.InFront(named, display) ||
            string.Equals(state.FrontName, named.Name, StringComparison.CurrentCultureIgnoreCase));
    }

    async Task<Step?> LocateControl(Worker worker, Desktop display, CancellationToken token)
    {
        var state = Desktop.Read(display);
        var control = await Desktop.Locate(worker.Title, display, state.Front, token);
        token.ThrowIfCancellationRequested();
        if (control == null) return null;
        var click = control.Click(display.Bounds);
        if (!state.Matches(Desktop.Read(display), click, display.Bounds) || click.X is not { } x || click.Y is not { } y)
            throw new UserIssue("Target moved. Try again.");
        var anchor = new ControlAnchor(new CGPoint(x, y))
            { ControlName = control.Name, ControlRole = control.Role, AppBundleID = state.FrontBundle };
        Annotations.ShowCoaching(control.Name, state.FrontName, anchor: anchor, workerID: worker.Id);
        var point = new Step("point", $"Located {control.Name}", x, y);
        worker.Fly(point, display.Bounds.Size, 5);
        return point;
    }

    async Task<string> Execute(Step command, Worker worker, Desktop display, CancellationToken token)
    {
        worker.Progress = Tools.Progress(command.Action);
        if (command.Action == "answer") return (await Desktop.Perform(command, worker, display, token)).Message;
        return await inputLane.Run(worker.Id, async () =>
        {
            if (takeover.ExplicitHumanControl) throw new UserIssue("You have control.");
            await Confirm(new Step("done", Tools.Progress(command.Action)), worker, token, command: command);
            try { return (await Desktop.Perform(command, worker, display, token)).Message; }
            finally { inputLane.DidChangeDesktop(); }
        }, token);
    }

    async Task<Step> RunTool(Worker worker, Profile? config, Desktop display, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            string prompt = worker.Title;
            string message;
            var studio = worker.Editor.Studio;
            if (IsMovieEdit(prompt, worker) || worker.Editing)
            {
                worker.Progress = "Editing movie";
                message = await inputLane.Run(worker.Id, async () =>
                {
                    var edit = Edit.Parse(prompt, studio.State.Last) ?? throw new UserIssue("The current edit changed. Try again.");
                    if (edit.Name == "export") await Confirm(new Step("done", prompt), worker, token, required: true);
                    var placement = Desktop.Placement(display);
                    if (Desktop.MovieFile is { } movie && !studio.IsOpen && edit != Edit.Open)
                        await studio.Open(movie, placement, token: token);
                    return await studio.Perform(edit, placement, step =>
                    {
                        if (!token.IsCancellationRequested) worker.Fly(step, display.Bounds.Size, 3);
                    }, token);
                }, token);
            }
            else
            {
                Step command;
                if (Tools.Direct(prompt) is { } native) command = native;
                else if (config != null)
                {
                    string request = RuleStore.ModelRequest(prompt, taskID: worker.Id.ToString());
                    command = await (await Client(worker, config, token)).Plan(request, worker.Tools.Context, token);
                }
                else throw new UserIssue("Choose a model in Settings to continue.");
                token.ThrowIfCancellationRequested();
                message = await Execute(command, worker, display, token);
            }
            token.ThrowIfCancellationRequested();
            if (worker.FollowUps.Count == 0) return new Step("done", message);
            worker.Title = worker.FollowUps[0];
            worker.FollowUps.RemoveAt(0);
        }
    }

    async Task<Step> RunVision(Worker worker, Profile config, Desktop display, Reply? last, CancellationToken token)
    {
        var capabilities = PlannerCapabilities.From(config, Desktop.CanCapture, Desktop.CanControl);
        var decision = IntentPlanner.Plan(worker.Title, worker.Plan, capabilities, lastReply: last?.Text);
        string prompt = worker.Title;
        switch (decision)
        {
            case PlanDecision.Clarify clarify: return new Step("done", clarify.Request.Question);
            case PlanDecision.Guide: prompt = "Explain or point only. " + prompt; break;
            case PlanDecision.RecoverMishearing recovery: prompt = recovery.Recovery.Acknowledgement + " " + recovery.Recovery.Query; break;
            case PlanDecision.HoldForReview hold: prompt += "\nKeep as an unsent draft. " + hold.Reason; break;
            case PlanDecision.Revise revise: prompt = revise.Revision.Prompt; break;
            case PlanDecision.RedirectAroundWait redirect: prompt = redirect.Redirect.AlternateGoal; break;
            case PlanDecision.DeferCancellation: throw new UserIssue("Stopped.");
        }
        string request = RuleStore.ModelRequest(prompt, Desktop.ActiveApp, worker.Id.ToString());
        if (!config.UsesScreen || !Desktop.CanCapture)
        {
            var client = await Client(worker, config, token);
            var answer = await client.Next(request, Array.Empty<byte>(), worker.Previous, Array.Empty<Step>(), last, token: token);
            if (answer.Action != "done")
                throw new UserIssue("Turn on screen context in Manage Models and Screen Capture in Permissions.");
            return answer;
        }
        var effective = config with { Control = config.AllowActions && Desktop.CanControl };
        var vision = await Client(worker, effective, token);
        var steps = new List<Step>();
        var guardrail = new PlanLoopGuard();
        bool allowInput = effective.AllowActions;
        for (int i = 0; i < 10; i++)
        {
            token.ThrowIfCancellationRequested();
            int revision = inputLane.Revision;
            var state = Desktop.Read(display);
            var scan = allowInput ? Desktop.Scan(state.Front, display, null, token)
                : Task.FromResult<IReadOnlyList<ISessionControl>>(Array.Empty<ISessionControl>());
            var image = await display.Screenshot(token);
            var controls = await scan;
            token.ThrowIfCancellationRequested();
            if (revision != inputLane.Revision) continue;
            string context = state.Summary + Desktop.Context(controls, display.Bounds);
            var proposed = await vision.Next(request, image.Jpeg, worker.Previous, steps, last, context, token);
            token.ThrowIfCancellationRequested();
            if (revision != inputLane.Revision) continue;
            var control = Desktop.Target(proposed, controls, display.Bounds);
            var snapshot = new WorkspaceSnapshot(state.Front, state.FrontName, state.FrontBundle, pixels: image.Pixels);
            Step step;
            switch (guardrail.Evaluate(control?.Click(display.Bounds) ?? proposed, snapshot, worker.Plan, capabilities))
            {
                case LoopGuardVerdict.Allow allow: step = allow.Step; break;
                case LoopGuardVerdict.DowngradeToGuidance guide: step = guide.Step; break;
                case LoopGuardVerdict.Retry retry:
                    request += "\n" + retry.PromptHint;
                    continue;
                case LoopGuardVerdict.BlockUnrelatedEdit block: throw new UserIssue(block.Reason);
                case LoopGuardVerdict.Pause pause: throw new UserIssue(pause.Reason);
                default: throw new UserIssue("Paused. Send a new request to continue.");
            }
            if (!step.NeedsInput)
            {
                if (step.Action is "point" or "highlight") worker.Fly(step, display.Bounds.Size, 5);
                return step;
            }
            if (!effective.AllowActions || !Desktop.CanControl)
            {
                if (step.X != null) worker.Fly(step, display.Bounds.Size, 5);
                return step with { Message = "Guide only · " + step.Label };
            }
            worker.Progress = "Waiting for desktop";
            await inputLane.Run(worker.Id, async () =>
            {
                // Another worker changed the display after capture. Plan again on a fresh image.
                if (inputLane.Revision != revision)
                {
                    worker.Progress = "Reading updated screen";
                    return;
                }
                if (!state.Matches(Desktop.Read(display), step, display.Bounds))
                    throw new UserIssue($"Couldn’t verify the target in {state.FrontName}. Bring the intended window forward.");
                if (step.X != null) worker.Fly(step, display.Bounds.Size);
                await Confirm(step, worker, token, control?.Name, control?.Frame, required: control == null && step.Action != "scroll");
                var pace = ActionPace.Current;
                await pace.BeforeInput(token, (wait, cancel) => Sleep((int)wait.TotalMilliseconds, cancel));
                Desktop.SetBarVisible(worker, false);
                try
                {
                    await Task.Yield();
                    token.ThrowIfCancellationRequested();
                    if (!Desktop.Unchanged(display) || !state.Matches(Desktop.Read(display), step, display.Bounds))
                    {
                        worker.ClearCursor();
                        throw new UserIssue("The target window changed. Try again.");
                    }
                    if (control != null) await control.Press(state.Front, token);
                    else
                    {
                        try
                        {
                            var result = await display.ExecuteAndObserve(step, state.Front, image.Pixels, takeover: takeover, token: token);
                            if (result.Observation.Outcome == ObservationOutcome.HumanTakeover) throw new UserIssue("You have control.");
                            if (result.Observation.Outcome == ObservationOutcome.Stalled)
                                throw new UserIssue("Input attempted once. Check the window before retrying.");
                        }
                        finally { inputLane.DidChangeDesktop(worker.Id); }
                    }
                }
                finally { Desktop.SetBarVisible(worker, true); }
                if (control != null) inputLane.DidChangeDesktop(worker.Id);
                steps.Add(step);
                if (step.X != null) worker.ExpireCursor(0.8);
                worker.Progress = "Checking result";
                if (control != null) await Sleep((int)pace.ObservationDelay(step).TotalMilliseconds, token);
            }, token);
        }
        throw new UserIssue("Paused after ten actions. Send a new request to continue.");
    }

    public void DismissReply(Worker worker)
    {
        Annotations.DismissWorker(worker.Id);
        if (worker == Selected) SilenceReply();
        worker.ClearCursor();
        worker.Result = null;
    }

    public void ToggleOutput()
    {
        try { narration.ToggleOutput(openVoice: OpenVoice); }
        catch (Exception e) { Status = e.Message; }
    }

    public void SetOutput(SpeechSettings settings)
    {
        narration.Stop();
        narration.SetSettings(settings);
    }

    void SilenceReply() => narration.Stop();

    void GateMicrophone(bool gated)
    {
        if (!Listening) return;
        bool local = localModel != null;
        if (gated)
        {
            sounds.Stop();
            silence?.Cancel();
            endpoint.Cancel();
            if (local) localSpeech.MuteMicrophone(true);
            else
            {
                voiceTurn = Guid.NewGuid();
                voiceTask?.Cancel();
                speech.Stop();
            }
        }
        else
        {
            ListenForSounds();
            if (local) localSpeech.MuteMicrophone(false);
            else StartDictation();
        }
    }

    public void ResetContext() => Stop();
}
