using System.Globalization;
using System.Text.Encodings.Web;

namespace Airglide;

/// The tokens one model response cost, as its provider reports them. A count the provider left out is null.
/// OpenAI-compatible servers count cached tokens inside the input and reasoning inside the output. Anthropic
/// counts cache reads and writes apart from its input. Gemini counts cached tokens inside the prompt and
/// thoughts apart from the candidates.
sealed record ModelUsage(long? Input, long? Output, long? Cached = null, long? CacheWrite = null, long? Thinking = null,
    bool CachedInInput = true, bool ThinkingInOutput = true)
{
    /// The counts in a response body, or null when the provider reports none. A Custom JSON reply is never read:
    /// its fields mean whatever the server says they mean.
    public static ModelUsage? Read(string kind, byte[] body)
    {
        try
        {
            var root = JsonNode.Parse(body.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? body[3..] : body);
            ModelUsage? usage = kind switch
            {
                Profile.Chat or Profile.Tools => At(root, "usage") is { } open ? new(Count(At(open, "prompt_tokens")),
                    Count(At(open, "completion_tokens")), Count(At(open, "prompt_tokens_details", "cached_tokens")),
                    Thinking: Count(At(open, "completion_tokens_details", "reasoning_tokens"))) : null,
                Profile.Anthropic => At(root, "usage") is { } messages ? new(Count(At(messages, "input_tokens")),
                    Count(At(messages, "output_tokens")), Count(At(messages, "cache_read_input_tokens")),
                    Count(At(messages, "cache_creation_input_tokens")), CachedInInput: false) : null,
                Profile.Gemini => At(root, "usageMetadata") is { } gemini ? new(Count(At(gemini, "promptTokenCount")),
                    Count(At(gemini, "candidatesTokenCount")), Count(At(gemini, "cachedContentTokenCount")),
                    Thinking: Count(At(gemini, "thoughtsTokenCount")), ThinkingInOutput: false) : null,
                _ => null
            };
            return usage is { Input: null, Output: null } ? null : usage;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or FormatException) { return null; }
    }

    static JsonNode? At(JsonNode? node, params string[] path)
    {
        foreach (string name in path) node = node is JsonObject item && item.TryGetPropertyValue(name, out var child) ? child : null;
        return node;
    }

    static long? Count(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.Number &&
        value.TryGetValue(out long count) && count >= 0 ? count : null;
}

/// One model request of a timed request: who answered, how long the round trip took and what went over the wire.
sealed record ModelCall(string Provider, string Model, int Status, TimeSpan Http, long Sent, long Received, long Jpeg, ModelUsage? Usage,
    string? Failure = null);

/// Writes how long each request takes and what its model requests cost when Airglide runs with --timings: one
/// line per mark and a summary line per request. Durations come from a clock that never goes back, and every line
/// also carries its UTC wall time. Keys and headers are never written. Words (what was typed or heard, and the
/// reply) are written only with --timings-text; otherwise only their lengths are.
sealed class Timings : IDisposable
{
    /// The recorder of this run, or nothing when Airglide runs without --timings.
    public static Timings? Active { get; set; }
    public static string DefaultFile => Path.Combine(AppPaths.Data, "timings.log");

    // Where a request's clock starts: the end of speech the pause detector decided on, typed text being sent,
    // or a queued request or a rule starting by itself.
    const string SpeechEnd = "speech_end", Sent = "sent", Start = "start";

    sealed class Request
    {
        public int Id;
        public string Origin = Sent;
        public TimeSpan At;
        public Guid? Worker;
        public TimeSpan? Transcript, Task, Plan, Review, Asking, Action, End;
        public string? Route, ActionKind, Outcome, Detail;
        public int Reviews, Approvals, Actions;
        public TimeSpan Waited;
        public readonly List<ModelCall> Calls = new();
    }

    sealed record Hearing(TimeSpan Ended, TimeSpan At, string Recogniser, TimeSpan Pause, string Raw);
    sealed record Flow(Timings Recorder, Request Request);

    /// The request whose work runs in this flow, so a model request made anywhere in it is counted there.
    static readonly AsyncLocal<Flow?> flow = new();
    static readonly HttpRequestOptionsKey<int> jpegKey = new("Airglide.Timings.Jpeg");
    static readonly JsonSerializerOptions Quoted = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    readonly object gate = new();
    readonly TextWriter writer;
    readonly Func<TimeSpan> clock;
    readonly DateTime wall;
    readonly TimeSpan opened;
    readonly TimeSpan? process;
    readonly Dictionary<Guid, Request> working = new();
    Scope? current;
    Hearing? heard;
    string? raw;
    TimeSpan? micOn;
    string micRecogniser = "";
    int count;
    bool visible, broken;

    /// True when words are written, not only their lengths.
    public bool Text { get; }

    public sealed record Options(string File, bool Text);

    /// What --timings asks for: its file, the default one when none follows the flag, and whether --timings-text
    /// adds the words. Nothing when neither flag is given.
    public static Options? Parse(IReadOnlyList<string> args)
    {
        int at = -1;
        for (int i = 0; i < args.Count && at < 0; i++) if (args[i] == "--timings") at = i;
        bool text = args.Contains("--timings-text");
        if (at < 0 && !text) return null;
        string? file = at >= 0 && at + 1 < args.Count && !args[at + 1].StartsWith("--", StringComparison.Ordinal) ? args[at + 1] : null;
        return new(file ?? DefaultFile, text);
    }

    /// The recorder the launch options ask for, appending to its file, or nothing without the flag.
    public static Timings? Open(IReadOnlyList<string> args)
    {
        if (Parse(args) is not { } options) return null;
        string path = Path.GetFullPath(options.File);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Another program may read the file while Airglide writes it. A new file starts with a byte order mark
        // so Windows PowerShell reads the arrows in the summaries.
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        TimeSpan? sinceStart = null;
        try
        {
            using var self = Process.GetCurrentProcess();
            sinceStart = DateTime.Now - self.StartTime;
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { }
        return new Timings(new StreamWriter(stream, new UTF8Encoding(true)) { AutoFlush = true }, text: options.Text, sinceProcessStart: sinceStart);
    }

    /// Tests pass a clock of their own and the wall time it starts at.
    public Timings(TextWriter writer, Func<TimeSpan>? clock = null, DateTime? wallStart = null, bool text = false, TimeSpan? sinceProcessStart = null)
    {
        this.writer = writer;
        if (clock == null)
        {
            var watch = Stopwatch.StartNew();
            clock = () => watch.Elapsed;
        }
        this.clock = clock;
        opened = clock();
        wall = (wallStart ?? DateTime.UtcNow) - opened;
        Text = text;
        process = sinceProcessStart;
        string version = typeof(Timings).Assembly.GetName().Version?.ToString(3) ?? "";
        Line(opened, null, "session_start", $"version={Value(version)} os={Value(Environment.OSVersion.VersionString)} " +
            $"cpus={Environment.ProcessorCount} text={(text ? "on" : "off")}" + (process is { } since ? $" ms_since_process_start={Ms(since)}" : ""));
    }

    /// The recogniser named in the lines: the Whisper model by its file name, or the Windows recognizer.
    public static string Recogniser(string? model)
    {
        if (model == null) return "windows-speech";
        string name = model.Split('/', '\\')[^1];
        if (name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.StartsWith("ggml-", StringComparison.Ordinal)) name = name[5..];
        return "whisper:" + name;
    }

    public static string Provider(string kind) => kind switch
    {
        Profile.Chat => "openai-compatible",
        Profile.Tools => "windows-tools",
        Profile.Anthropic => "anthropic",
        Profile.Gemini => "gemini",
        Profile.Custom => "custom-json",
        _ => Regex.Replace(kind.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-')
    };

    /// Wraps what hears a finished utterance. Called when the pause detector decides speech has ended; the wrapper
    /// marks the transcript when the words arrive. Without a recorder the words go straight on.
    public static Action<string> Heard(Timings? timing, string recogniser, TimeSpan pause, Action<string> next) =>
        timing == null ? next : timing.Utterance(recogniser, pause, next);

    Action<string> Utterance(string recogniser, TimeSpan pause, Action<string> next)
    {
        var ended = clock();
        return words =>
        {
            lock (gate)
            {
                heard = new(ended, clock(), recogniser, pause, raw ?? words);
                raw = null;
            }
            // A request submitted while the words are handed on is the one they started.
            try { next(words); }
            finally
            {
                lock (gate)
                {
                    // Words that start no request, such as "stop" or Airglide's own voice, are still noted.
                    if (heard is { } unused)
                        Line(unused.At, null, "heard_not_run", $"recogniser={Value(unused.Recogniser)} chars={words.Length} " +
                            $"ms_since_speech_end={Ms(unused.At - unused.Ended)}" + Words("heard", unused.Raw));
                    heard = null;
                }
            }
        };
    }

    /// The words a recogniser returned for one utterance, before anything cleans them up or routes them.
    public void Recognised(string words)
    {
        lock (gate) raw = words;
    }

    /// A decode ended. Words it returned that never reached the session, because they were empty once cleaned up,
    /// a repeat, or heard while Airglide spoke or right after typing, are noted as dropped.
    public void Decoded(string model)
    {
        lock (gate)
        {
            if (raw is { } words && words.Trim().Length > 0)
                Line(clock(), null, "heard_dropped", $"recogniser={Value(Recogniser(model))} chars={words.Length}" + Words("heard", words));
            raw = null;
        }
    }

    /// Starts timing a submitted request. Disposing the scope closes the request when it started no task.
    public IDisposable Submit(string input, bool spoken)
    {
        lock (gate)
        {
            var now = clock();
            Request request;
            if (spoken && heard is { } words)
            {
                heard = null;
                request = New(SpeechEnd, words.Ended);
                Line(words.Ended, request, "speech_end", $"recogniser={Value(words.Recogniser)} pause_ms={Ms(words.Pause)}");
                request.Transcript = words.At;
                Line(words.At, request, "transcript", $"recogniser={Value(words.Recogniser)} chars={input.Length}" +
                    Words("heard", words.Raw) + (words.Raw != input ? Words("text", input) : ""));
            }
            else
            {
                request = New(Sent, now);
                Line(now, request, "sent", $"chars={input.Length}" + (spoken ? " spoken=true" : "") + Words("text", input));
            }
            return current = new Scope(this, request, current);
        }
    }

    sealed class Scope : IDisposable
    {
        public readonly Timings Owner;
        public readonly Request Request;
        public readonly Scope? Previous;
        public Scope(Timings owner, Request request, Scope? previous) { Owner = owner; Request = request; Previous = previous; }
        public void Dispose() => Owner.Close(this);
    }

    void Close(Scope scope)
    {
        lock (gate)
        {
            if (current == scope) current = scope.Previous;
            if (scope.Request.Worker == null) Finish(scope.Request, clock(), "no_task");
        }
    }

    /// An assistant starts the task of the request being submitted, or of a queued request or a rule.
    public void Begin(Guid worker)
    {
        lock (gate)
        {
            var now = clock();
            if (working.Remove(worker, out var earlier)) Finish(earlier, now, "superseded");
            Request request;
            if (current is { Request: { Worker: null } submitted }) request = submitted;
            else
            {
                request = New(Start, now);
                Line(now, request, "start", "");
            }
            request.Worker = worker;
            request.Task = now;
            working[worker] = request;
            Line(now, request, "task", "");
        }
    }

    /// Called first in an assistant's task, so its model requests are counted for its request.
    public void Enter(Guid worker)
    {
        lock (gate) flow.Value = working.TryGetValue(worker, out var request) ? new Flow(this, request) : null;
    }

    /// The clock reading a model request starts at, or nothing when no timed request waits for it.
    public static TimeSpan? Started() => flow.Value is { } timed ? timed.Recorder.clock() : null;

    /// Notes the size of the JPEG a model request carries.
    public static void Tag(HttpRequestMessage message, int jpeg)
    {
        if (flow.Value != null) message.Options.Set(jpegKey, jpeg);
    }

    /// A model response arrived for a timed request. Only sizes, timing and the provider's token counts are kept.
    public static void Exchange(Profile settings, HttpRequestMessage message, byte[] body, int status, TimeSpan? started)
    {
        if (started is not { } from || flow.Value is not { } timed) return;
        timed.Recorder.Model(timed.Request, settings, message, body, status, from);
    }

    /// A model request that ended without a response, such as one past its time limit.
    public static void Failed(Profile settings, HttpRequestMessage message, string why, TimeSpan? started)
    {
        if (started is not { } from || flow.Value is not { } timed) return;
        timed.Recorder.Model(timed.Request, settings, message, Array.Empty<byte>(), 0, from, why);
    }

    void Model(Request request, Profile settings, HttpRequestMessage message, byte[] body, int status, TimeSpan from, string? failure = null)
    {
        var usage = failure == null ? ModelUsage.Read(settings.Kind, body) : null;
        message.Options.TryGetValue(jpegKey, out int jpeg);
        long sent;
        try { sent = message.Content?.Headers.ContentLength ?? 0; }
        catch (ObjectDisposedException) { sent = 0; }
        lock (gate)
        {
            if (request.End != null) return;
            var now = clock();
            var call = new ModelCall(Provider(settings.Kind), settings.Model, status, now - from, sent, body.Length, jpeg, usage, failure);
            request.Calls.Add(call);
            string who = $"provider={Value(call.Provider)} model={Value(call.Model)}";
            Line(now, request, "model_call", $"call={request.Calls.Count} {who} status={failure ?? status.ToString(CultureInfo.InvariantCulture)} http_ms={Ms(call.Http)} " +
                $"request_bytes={sent} response_bytes={body.Length} jpeg_bytes={jpeg} {Tokens(usage)}");
            if (request.Route != null) return;
            request.Route = "model";
            request.Plan = now;
            Line(now, request, "plan", $"route=model {who} http_ms={Ms(call.Http)}");
        }
    }

    static string Tokens(ModelUsage? usage)
    {
        if (usage == null) return "tokens=not_reported";
        var fields = new List<string>();
        void Add(string name, long? value) { if (value is { } count) fields.Add($"{name}={count}"); }
        Add("in_tok", usage.Input);
        Add("out_tok", usage.Output);
        Add("cached_tok", usage.Cached);
        Add("cache_write_tok", usage.CacheWrite);
        Add("thinking_tok", usage.Thinking);
        return string.Join(' ', fields);
    }

    /// What the reply of the request whose task runs here leaves out, such as a clock's hand angles or the name of a
    /// file, written as detail= on its reply line. Words a person chose, such as a label or a name, go in `words` and
    /// are written only with --timings-text. Without a recorder, or outside a timed task, nothing is kept.
    public static void Detail(string detail, string? words = null)
    {
        if (flow.Value is not { } timed) return;
        var recorder = timed.Recorder;
        lock (recorder.gate)
        {
            string note = recorder.Text && !string.IsNullOrEmpty(words) ? detail + " · " + words : detail;
            timed.Request.Detail = timed.Request.Detail == null ? note : timed.Request.Detail + " | " + note;
        }
    }

    /// A review is on screen. Each one is a line; the summary keeps the first.
    public void Review(Guid worker)
    {
        lock (gate)
        {
            if (!working.TryGetValue(worker, out var request)) return;
            var now = clock();
            Planned(request, now);
            request.Reviews++;
            request.Asking = now;
            request.Review ??= now;
            Line(now, request, "review", $"n={request.Reviews}");
        }
    }

    /// The person allowed the review once. The wait is their time, not Airglide's.
    public void Approved(Guid worker)
    {
        lock (gate)
        {
            if (!working.TryGetValue(worker, out var request)) return;
            var now = clock();
            var wait = request.Asking is { } asked ? now - asked : TimeSpan.Zero;
            request.Asking = null;
            request.Approvals++;
            request.Waited += wait;
            Line(now, request, "approved", $"n={request.Approvals} wait_ms={Ms(wait)}");
        }
    }

    /// An action starts on the desktop: a press, input, an app opening, an edit or a local tool.
    public void Action(Guid worker, string kind)
    {
        lock (gate)
        {
            if (!working.TryGetValue(worker, out var request)) return;
            var now = clock();
            Planned(request, now);
            request.Actions++;
            if (request.Action == null)
            {
                request.Action = now;
                request.ActionKind = kind;
            }
            Line(now, request, "action", $"n={request.Actions} kind={Value(kind)}");
        }
    }

    /// An assistant's task ended: its reply or error is on screen, or it was stopped.
    public void End(Worker worker)
    {
        if (worker.Running) return;
        string outcome = worker.Status == WorkerStatus.Cancelled ? "stopped" : worker.Error != null ? "error"
            : worker.Result != null ? "reply" : "no_reply";
        End(worker.Id, outcome, worker.Error ?? worker.Result?.Text);
    }

    public void End(Guid worker, string outcome, string? words = null)
    {
        lock (gate)
        {
            if (!working.TryGetValue(worker, out var request)) return;
            var now = clock();
            if (outcome is "reply" or "no_reply") Planned(request, now);
            Finish(request, now, outcome, words);
        }
    }

    /// Stopping the session stops every request still open.
    public void Stopped()
    {
        lock (gate)
        {
            var now = clock();
            foreach (var request in working.Values.ToList()) Finish(request, now, "stopped");
        }
    }

    /// Listening was switched on. With Whisper the bar shows "Preparing speech" until it listens.
    public void MicOn(string? model)
    {
        lock (gate)
        {
            raw = null;
            var now = clock();
            micOn = now;
            micRecogniser = Recogniser(model);
            Line(now, null, "mic_on", $"recogniser={Value(micRecogniser)}");
        }
    }

    public void Listening()
    {
        lock (gate)
        {
            if (micOn is not { } from) return;
            var now = clock();
            micOn = null;
            Line(now, null, "listening", $"ms_since_mic_on={Ms(now - from)} recogniser={Value(micRecogniser)}");
        }
    }

    /// Opening the microphone failed. The screen says it in plain words; the code Windows gave is kept here.
    public void MicrophoneFailed(string detail)
    {
        lock (gate) Line(clock(), null, "mic_error", $"detail={Value(detail)}");
    }

    /// The first frame of the mark is on screen.
    public void Visible()
    {
        lock (gate)
        {
            if (visible) return;
            visible = true;
            var now = clock();
            Line(now, null, "visible", process is { } since ? $"ms_since_process_start={Ms(since + now - opened)}" : "");
        }
    }

    // An offline request is understood when its task starts: no model is asked.
    void Planned(Request request, TimeSpan now)
    {
        if (request.Route != null) return;
        request.Route = "offline";
        request.Plan = request.Task ?? now;
        Line(request.Plan.Value, request, "plan", "route=offline");
    }

    Request New(string origin, TimeSpan at) => new() { Id = ++count, Origin = origin, At = at };

    void Finish(Request request, TimeSpan now, string outcome, string? words = null)
    {
        if (request.End != null) return;
        request.End = now;
        request.Outcome = outcome;
        if (request.Worker is { } worker && working.TryGetValue(worker, out var bound) && bound == request) working.Remove(worker);
        string fields = outcome == "reply" ? $"chars={words?.Length ?? 0}" : $"outcome={outcome}";
        Line(now, request, outcome == "reply" ? "reply" : "end", fields + (words != null ? Words("text", words) : "") +
            (request.Detail is { } detail ? " detail=" + JsonSerializer.Serialize(detail, Quoted) : ""));
        Write(Stamp(now) + " " + Summary(request));
    }

    /// One line a person can paste into a report. Every time after the first counts from the same start.
    static string Summary(Request request)
    {
        var parts = new List<string>();
        void Add(string name, TimeSpan at, string detail = "") =>
            parts.Add((parts.Count == 0 ? request.Origin : "") + "→" + name + " " + Ms(at - request.At) + " ms" + detail);
        if (request.Transcript is { } transcript) Add("transcript", transcript);
        if (request.Plan is { } plan) Add("plan", plan, " (" + Detail(request) + ")");
        if (request.Review is { } review) Add("first review", review);
        if (request.Approvals > 0)
            parts.Add($"approval wait {Ms(request.Waited)} ms" + (request.Approvals > 1 ? $" over {request.Approvals} approvals" : ""));
        if (request.Action is { } action) Add("first action", action, request.ActionKind is { } kind ? $" ({kind})" : "");
        var end = request.End!.Value;
        switch (request.Outcome)
        {
            case "reply": Add("reply", end); break;
            case "error": Add("error", end); break;
            case "no_reply": Add("done", end, " (no reply)"); break;
            case "no_task": Add("handled", end, ", no task started"); break;
            default: Add(request.Outcome ?? "end", end); break;
        }
        return $"req={request.Id} " + string.Join(", ", parts);
    }

    static string Detail(Request request)
    {
        var calls = request.Calls;
        if (calls.Count == 0) return request.Route ?? "offline";
        var first = calls[0];
        var parts = new List<string>
        {
            (request.Route == "offline" ? "offline, then " : "") + (first.Provider + " " + first.Model).Trim(),
            calls.Count == 1 ? "1 call" : $"{calls.Count} calls"
        };
        var failed = calls.Where(call => call.Failure == null && call.Status is < 200 or > 299).Select(call => call.Status).Distinct().ToList();
        if (failed.Count > 0) parts.Add("HTTP " + string.Join("/", failed));
        foreach (string failure in calls.Select(call => call.Failure).OfType<string>().Distinct()) parts.Add(failure);
        var reported = calls.Where(call => call.Usage != null).Select(call => call.Usage!).ToList();
        if (reported.Count == 0) parts.Add("tokens not reported");
        else
        {
            long? Sum(Func<ModelUsage, long?> field)
            {
                var values = reported.Select(field).OfType<long>().ToList();
                return values.Count == 0 ? null : values.Sum();
            }
            long? input = Sum(usage => usage.Input), output = Sum(usage => usage.Output), cached = Sum(usage => usage.Cached),
                written = Sum(usage => usage.CacheWrite), thinking = Sum(usage => usage.Thinking);
            var rules = reported[0];
            if (input != null) parts.Add($"in {input} tok" + (cached > 0 && rules.CachedInInput ? $" ({cached} cached)" : ""));
            if (output != null) parts.Add($"out {output} tok" + (thinking > 0 && rules.ThinkingInOutput ? $" ({thinking} thinking)" : ""));
            if (cached > 0 && !rules.CachedInInput) parts.Add($"cache read {cached} tok");
            if (written > 0) parts.Add($"cache write {written} tok");
            if (thinking > 0 && !rules.ThinkingInOutput) parts.Add($"thinking {thinking} tok");
            if (reported.Count < calls.Count) parts.Add($"tokens reported by {reported.Count} of {calls.Count} calls");
        }
        parts.Add($"http {Ms(TimeSpan.FromTicks(calls.Sum(call => call.Http.Ticks)))} ms");
        long jpeg = calls.Sum(call => call.Jpeg);
        parts.Add("sent " + Kb(calls.Sum(call => call.Sent)) + (jpeg > 0 ? " incl. JPEG " + Kb(jpeg) : ""));
        parts.Add("received " + Kb(calls.Sum(call => call.Received)));
        return string.Join(", ", parts);
    }

    string Words(string key, string words) => Text ? $" {key}={JsonSerializer.Serialize(words, Quoted)}" : "";

    void Line(TimeSpan at, Request? request, string mark, string fields)
    {
        var line = new StringBuilder(Stamp(at));
        if (request != null) line.Append(" req=").Append(request.Id);
        line.Append(" mark=").Append(mark);
        if (request != null) line.Append(" ms_since_").Append(request.Origin).Append('=').Append(Ms(at - request.At));
        if (fields.Length > 0) line.Append(' ').Append(fields);
        Write(line.ToString());
    }

    // A file that cannot be written any more stops the recording, never the app.
    void Write(string line)
    {
        if (broken) return;
        try { writer.WriteLine(line); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or UnauthorizedAccessException) { broken = true; }
    }

    string Stamp(TimeSpan at) => (wall + at).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    static string Ms(TimeSpan span) =>
        ((long)Math.Round(span.TotalMilliseconds, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);

    static string Kb(long bytes) => (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";

    // Plain names stay as they are; anything with spaces or quotes is written as a JSON string.
    static string Value(string value) =>
        value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || "._:/+-@".Contains(c)) ? value : JsonSerializer.Serialize(value, Quoted);

    public void Dispose()
    {
        lock (gate)
        {
            broken = true;
            writer.Dispose();
        }
    }
}
