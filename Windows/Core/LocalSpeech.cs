using System.Globalization;
using System.Buffers.Binary;

namespace Airglide;

static class CommandLine
{
    public static string? Value(string option)
    {
        string[] arguments = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(arguments, option);
        return i >= 0 && i + 1 < arguments.Length ? arguments[i + 1] : null;
    }
}

// The mic and file reader feed the same detector, measured in samples, not UI ticks.
sealed class Utterance
{
    public double VoiceThreshold = 0.065;
    // The same pause ends a sentence in both speech engines.
    public double SilenceSeconds = new VoiceEndpoint.Timing().Pause.TotalSeconds;
    public double MaxSeconds = 18;
    public double MinVoicedSeconds = 0.12;
    public double LeadInSeconds = 0.18;

    List<float> samples = new();
    int voiced;
    int quiet;
    double loudest;

    /// How long the last finished utterance was voiced, and its loudest level, for judging what Whisper hears in it.
    public double LastVoicedSeconds { get; private set; }
    public double LastLoudest { get; private set; }

    public bool IsSpeaking => voiced > 0;

    public void Reset()
    {
        samples = new();
        voiced = 0;
        quiet = 0;
        loudest = 0;
    }

    public float[]? Flush(double rate)
    {
        LastVoicedSeconds = rate > 0 ? voiced / rate : 0;
        LastLoudest = loudest;
        var result = voiced > rate * MinVoicedSeconds ? samples.ToArray() : null;
        Reset();
        return result;
    }

    public float[]? Append(float[] chunk, double rate, double level)
    {
        samples.AddRange(chunk);
        if (level > VoiceThreshold)
        {
            loudest = Math.Max(loudest, level);
            voiced += chunk.Length;
            quiet = 0;
        }
        else quiet += chunk.Length;
        if (voiced == 0)
        {
            int keep = (int)(rate * LeadInSeconds);
            if (samples.Count > keep) samples.RemoveRange(0, samples.Count - keep);
            return null;
        }
        if (quiet < rate * SilenceSeconds && samples.Count < rate * MaxSeconds) return null;
        return Flush(rate);
    }
}

/// What Whisper writes that nobody said.
static class WhisperArtefacts
{
    /// On near-silence Whisper writes a stock phrase from its training subtitles.
    static readonly HashSet<string> stockPhrases = new(StringComparer.Ordinal) { "you", "thank you", "thanks for watching", "bye" };
    /// Levels from the same scale as the voice threshold: an utterance this loud was spoken.
    public const double Spoken = 0.3, Faint = 0.15, ShortSeconds = 1.5;

    /// The transcript to use, or null to drop it. A stock phrase alone is dropped when it is short and not loud,
    /// or faint at any length; a real "thank you" said clearly stays. A sentence Whisper repeats is kept once.
    public static string? Clean(string raw, double voicedSeconds, double loudest)
    {
        string text = CollapseRepeats(raw.Trim());
        if (!text.Any(char.IsLetterOrDigit)) return null;
        bool quiet = voicedSeconds < ShortSeconds ? loudest < Spoken : loudest < Faint;
        return quiet && stockPhrases.Contains(Normalized(text)) ? null : text;
    }

    /// "Speech under voice control. Speech under voice control." becomes one sentence.
    public static string CollapseRepeats(string text)
    {
        var sentences = Regex.Split(text, @"(?<=[.!?。！？])\s*", RegexOptions.CultureInvariant).Where(part => part.Trim().Length > 0).ToList();
        if (sentences.Count < 2) return text;
        var kept = new List<string>();
        foreach (string sentence in sentences)
            if (kept.Count == 0 || Normalized(kept[^1]) != Normalized(sentence) || Normalized(sentence).Length == 0) kept.Add(sentence.Trim());
        return kept.Count == sentences.Count ? text : string.Join(" ", kept);
    }

    static string Normalized(string text) =>
        Regex.Replace(Regex.Replace(text.ToLowerInvariant(), @"[^\p{L}\p{N}']+", " ", RegexOptions.CultureInvariant), @"\s+", " ").Trim();
}

/// Whisper sometimes loops on a word or a short phrase: "Draw Draw Draw Draw Draw" for "Draw a clock". Such a
/// decode failed; it is not a request. A word said twice on purpose, "that that" or "go go", is not a loop.
static class WhisperRepeats
{
    /// The most words in a phrase that counts as looping, and how many times in a row makes a loop.
    public const int LongestPhrase = 4, Times = 3;

    /// True when one word, or a phrase of up to four words, comes three or more times in a row, whatever the case
    /// and punctuation.
    public static bool Loops(string text)
    {
        var words = TaskCompleteness.Words(text);
        for (int length = 1; length <= LongestPhrase; length++)
            for (int start = 0; start + length * Times <= words.Count; start++)
                if (Repeats(words, start, length) >= Times) return true;
        return false;
    }

    /// The word or phrase the whole text repeats three or more times, or nothing.
    public static string? Unit(string text)
    {
        var words = TaskCompleteness.Words(text);
        for (int length = 1; length <= LongestPhrase && length * Times <= words.Count; length++)
            if (words.Count % length == 0 && Repeats(words, 0, length) == words.Count / length)
                return string.Join(' ', words.Take(length));
        return null;
    }

    static int Repeats(List<string> words, int start, int length)
    {
        int times = 1;
        for (int next = start + length; next + length <= words.Count; next += length, times++)
            for (int i = 0; i < length; i++)
                if (words[next + i] != words[start + i]) return times;
        return times;
    }
}

/// How whisper-cli decodes one utterance. Default is what every utterance gets. Retry decodes an utterance again
/// after a decode that looped: the whole 30-second audio window instead of one sized to the phrase, a beam search,
/// the temperature fallback on and no earlier text carried in, each of which works against a loop.
sealed record WhisperSettings(bool Beam = false, bool FullContext = false, bool Fallback = false, bool NoCarriedText = false,
    string? Prompt = null)
{
    public static readonly WhisperSettings Default = new();
    public static readonly WhisperSettings Retry = new(Beam: true, FullContext: true, Fallback: true, NoCarriedText: true);
}

/// The platform half of the local engine: the live microphone.
interface LocalSpeechMicrophone
{
    bool IsAuthorized();
    bool HasMicrophone();
    /// Starts capturing. Chunks of the first channel arrive on the interface thread. Dispose to stop.
    IDisposable Start(Action<float[], double> onChunk);
}

sealed partial class LocalSpeech
{
    public delegate Task<string> Transcriber(float[] samples, double rate, string model, string? language,
                                             CancellationToken token);

    readonly Utterance detector = new();
    IDisposable? engine;
    Task? decode;
    CancellationTokenSource decoding = new();
    Guid generation = Guid.NewGuid();
    bool active;
    public bool Muted { get; private set; }
    public VoiceInputChannel InputChannel { get; private set; } = VoiceInputChannel.Voice;
    public Locale? Locale { get; private set; }

    VoiceChannelState state = new VoiceChannelState.Idle();
    public VoiceChannelState State
    {
        get => state;
        private set
        {
            if (state == value) return;
            state = value;
            OnStateChange?.Invoke(value);
        }
    }

    public Action<VoiceChannelState>? OnStateChange { get; set; }
    public TimeSpan TypedSwitchGuard = TimeSpan.FromMilliseconds(350);
    /// Marks the end of each utterance and its transcript when Airglide runs with --timings.
    public Timings? Timing { get; set; } = Timings.Active;
    /// Called with the words of an utterance that still looped when decoded again. Nothing runs.
    public Action<string>? OnMisheard { get; set; }
    public const string SayAgain = "Didn’t catch that. Say it again.";

    readonly Transcriber transcriber, retry;
    readonly bool realtimeFilePlayback;
    readonly LocalSpeechMicrophone? microphone;
    readonly TranscriptDeduplicator deduplicator;
    readonly HostPlaybackGate playbackGate;
    readonly SpeechErrorPolicy errorPolicy;
    TimeSpan? typedGuardUntil;

    public HostPlaybackState HostPlayback => playbackGate.State;

    public LocalSpeech(Transcriber? transcriber = null,
                       bool realtimeFilePlayback = true,
                       Locale? locale = null,
                       TranscriptDeduplicator? deduplicator = null,
                       HostPlaybackGate? playbackGate = null,
                       SpeechErrorPolicy? errorPolicy = null,
                       LocalSpeechMicrophone? microphone = null,
                       Transcriber? retry = null)
    {
        this.transcriber = transcriber ?? Transcribe;
        this.retry = retry ?? TranscribeAgain;
        this.realtimeFilePlayback = realtimeFilePlayback;
        Locale = locale;
        this.deduplicator = deduplicator ?? new TranscriptDeduplicator();
        this.playbackGate = playbackGate ?? new HostPlaybackGate();
        this.errorPolicy = errorPolicy ?? new SpeechErrorPolicy();
        this.microphone = microphone;
    }

    public void MuteMicrophone(bool value)
    {
        if (!active && engine == null) return;
        Muted = value;
        InputChannel = value ? VoiceInputChannel.Typing : VoiceInputChannel.Voice;
        detector.Reset();
        if (!active) return;
        if (Muted) State = new VoiceChannelState.MutedForTyping();
        else if (playbackGate.IsAudioGated()) State = new VoiceChannelState.PausedForPlayback(playbackGate.State.Source);
        else State = new VoiceChannelState.Listening();
    }

    public void SetLocale(Locale? newLocale) => Locale = newLocale;

    public void SetHostPlayback(HostPlaybackState newState)
    {
        playbackGate.Update(newState);
        if (playbackGate.IsAudioGated())
        {
            detector.Reset();
            if (active && !Muted)
                State = new VoiceChannelState.PausedForPlayback(newState.Active ? newState.Source : new PlaybackSource.None());
        }
        else if (active && !Muted) State = new VoiceChannelState.Listening();
    }

    public void NotifyTypedInput(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        typedGuardUntil = VoiceClock.Now + TypedSwitchGuard;
        DiscardPartial();
    }

    public void DiscardPartial()
    {
        detector.Reset();
        deduplicator.DiscardPartial();
    }

    public void Stop()
    {
        active = false;
        Muted = false;
        InputChannel = VoiceInputChannel.Voice;
        typedGuardUntil = null;
        generation = Guid.NewGuid();
        var device = engine;
        engine = null;
        try { device?.Dispose(); }
        catch (Exception) { }
        decoding.Cancel();
        decoding = new();
        decode = null;
        detector.Reset();
        deduplicator.Reset();
        errorPolicy.Reset();
        State = new VoiceChannelState.Idle();
    }

    /// Listens. Utterances heard before `ready` completes wait for it, so speech while the model loads is kept.
    public async Task Start(string model, string? file, SoundMonitor sounds, Action<string> onText,
                            Action<double> onLevel, Action<string> onError, Action onEnd,
                            CancellationToken cancel = default, Task? ready = null)
    {
        Stop();
        cancel.ThrowIfCancellationRequested();
        var token = generation;
        var stopped = decoding.Token;
        active = true;
        State = Muted ? new VoiceChannelState.MutedForTyping()
            : playbackGate.IsAudioGated() ? new VoiceChannelState.PausedForPlayback(playbackGate.State.Source)
            : new VoiceChannelState.Listening();

        void Consume(float[] chunk, double rate)
        {
            if (token != generation || chunk.Length == 0) return;
            var now = VoiceClock.Now;
            if (Muted || playbackGate.IsAudioGated(now) || (typedGuardUntil is { } guardUntil && now < guardUntil))
            {
                if (detector.IsSpeaking) detector.Reset();
                onLevel(0);
                return;
            }
            sounds.Append(rate, () => chunk);
            double level = SoundFloor.Level(chunk);
            onLevel(level);
            if (detector.Append(chunk, rate, level) is not { } samples) return;
            double voicedSeconds = detector.LastVoicedSeconds, loudest = detector.LastLoudest;
            var heard = Timings.Heard(Timing, Timings.Recogniser(model), TimeSpan.FromSeconds(detector.SilenceSeconds), onText);
            string? language = SpeechLocale.WhisperLanguageCode(Locale);
            var pending = decode;
            decode = Next();

            async Task Next()
            {
                // Utterances decode one at a time, in the order they were spoken, once the model is ready.
                if (pending != null) await pending;
                else await Task.Yield();
                if (ready != null)
                {
                    try { await ready; }
                    catch (Exception) { return; }
                }
                if (token != generation || stopped.IsCancellationRequested) return;
                await DecodeUtterance(samples, rate, voicedSeconds, loudest, model, language, token, stopped, heard, onError);
                Timing?.Decoded(model);
            }
        }

        if (file != null)
        {
            var (audio, rate) = ReadAudio(file);
            int frames = (int)(rate * 0.032);
            if (frames <= 0) throw new UserIssue("Could not open audio.");
            var start = VoiceClock.Now;
            int position = 0;
            while (position < audio.Length)
            {
                cancel.ThrowIfCancellationRequested();
                int count = Math.Min(frames, audio.Length - position);
                var chunk = new float[count];
                Array.Copy(audio, position, chunk, 0, count);
                position += count;
                Consume(chunk, rate);
                if (realtimeFilePlayback)
                {
                    var wait = start + TimeSpan.FromSeconds(position / rate) - VoiceClock.Now;
                    if (wait > TimeSpan.Zero) await VoiceClock.Sleep(wait, cancel);
                }
                else await Task.Yield();
            }
            Consume(new float[(int)(rate * (detector.SilenceSeconds + 0.05))], rate);
            if (decode is { } last) await last;
            if (generation == token)
            {
                active = false;
                State = new VoiceChannelState.Idle();
                onEnd();
            }
            return;
        }

        if (microphone != null && !microphone.IsAuthorized())
        {
            active = false;
            State = new VoiceChannelState.Failed("Enable Microphone in Airglide → Permissions.");
            throw new UserIssue("Enable Microphone in Airglide → Permissions.");
        }
        if (microphone == null || !microphone.HasMicrophone())
        {
            active = false;
            State = new VoiceChannelState.Failed("No microphone available.");
            throw new UserIssue("No microphone available.");
        }
        cancel.ThrowIfCancellationRequested();
        try
        {
            engine = microphone.Start(Consume);
        }
        catch (Exception)
        {
            Stop();
            throw;
        }
    }

    async Task DecodeUtterance(float[] samples, double rate, double voicedSeconds, double loudest, string model, string? language, Guid token,
                               CancellationToken stopped, Action<string> onText, Action<string> onError)
    {
        while (token == generation && !stopped.IsCancellationRequested)
        {
            try
            {
                string raw = await transcriber(samples, rate, model, language, stopped);
                if (token != generation || stopped.IsCancellationRequested) return;
                Timing?.Recognised(raw);
                errorPolicy.RecordSuccess();
                // A decode that only repeats a word or a short phrase is decoded once more with settings that break
                // the loop. A loop again runs nothing. A repeated stop word still stops.
                if (WhisperRepeats.Loops(raw))
                {
                    if (WhisperRepeats.Unit(raw) is { } unit && TaskCompleteness.IsStopPhrase(unit)) raw = unit;
                    else
                    {
                        Timing?.Decoded(model);
                        raw = await retry(samples, rate, model, language, stopped);
                        if (token != generation || stopped.IsCancellationRequested) return;
                        Timing?.Recognised(raw);
                        if (WhisperRepeats.Loops(raw))
                        {
                            if (!(typedGuardUntil is { } typed && VoiceClock.Now < typed)) OnMisheard?.Invoke(raw.Trim());
                            return;
                        }
                    }
                }
                string trimmed = WhisperArtefacts.Clean(raw, voicedSeconds, loudest) ?? "";
                if (trimmed.Length == 0) return;

                var now = VoiceClock.Now;
                if (typedGuardUntil is { } guardUntil && now < guardUntil) return;
                if (playbackGate.Evaluate(trimmed, now) is PlaybackDecision.SuppressEcho or PlaybackDecision.SuppressHostPlayback)
                    return;

                deduplicator.BeginTurn();
                if (deduplicator.Accept(trimmed, true, now) is TranscriptDecision.Emit { Text.Length: > 0 } emit)
                {
                    if (!Muted && !playbackGate.IsAudioGated(now)) State = new VoiceChannelState.Listening();
                    onText(emit.Text);
                }
                return;
            }
            catch (Exception error)
            {
                if (token != generation || stopped.IsCancellationRequested) return;
                switch (SpeechErrorPolicy.Classify(error))
                {
                    case SpeechErrorClass.Cancelled or SpeechErrorClass.IdleNoSpeech:
                        return;
                    case SpeechErrorClass.Transient:
                        if (errorPolicy.NextRetryDelay() is { } delay)
                        {
                            State = new VoiceChannelState.Recovering(errorPolicy.ConsecutiveFailures);
                            try { await Task.Delay(delay, stopped); }
                            catch (OperationCanceledException) { }
                            continue;
                        }
                        State = new VoiceChannelState.Failed(error.Message);
                        onError(error.Message);
                        return;
                    case SpeechErrorClass.Fatal fatal:
                        State = new VoiceChannelState.Failed(fatal.Message);
                        onError(fatal.Message);
                        return;
                }
            }
        }
    }

    /// One decoding thread per processor, as many as Whisper uses well.
    public static int Threads => Math.Clamp(Environment.ProcessorCount, 1, 16);

    /// Whisper's audio context for an utterance: a short phrase needs only a fraction of the 30-second window
    /// (1500), which is most of what makes each decode slow. A floor of 384 keeps accuracy for short words.
    public static int AudioContext(int sampleCount, double rate) =>
        Math.Min(1500, Math.Max(384, (int)(sampleCount / rate * 50) + 120));

    public static List<string> WhisperArguments(string model, string audioPath, int context, string? language = null,
                                                WhisperSettings? settings = null)
    {
        settings ??= WhisperSettings.Default;
        var args = new List<string> { "-m", model, "-ng", "-np", "-nt" };
        if (!settings.Fallback) args.Add("-nf");
        string beam = settings.Beam ? "5" : "1";
        args.AddRange(new[] { "-bs", beam, "-bo", beam, "-t", Threads.ToString(CultureInfo.InvariantCulture) });
        if (!settings.FullContext) args.AddRange(new[] { "-ac", context.ToString(CultureInfo.InvariantCulture) });
        if (settings.NoCarriedText) args.AddRange(new[] { "-mc", "0" });
        if (settings.Prompt is { Length: > 0 } prompt) args.AddRange(new[] { "--prompt", prompt });
        if (!string.IsNullOrEmpty(language)) args.AddRange(new[] { "-l", language });
        args.Add(audioPath);
        return args;
    }

    public static Task<string> Transcribe(float[] samples, double rate, string model, CancellationToken token = default) =>
        Transcribe(samples, rate, model, null, token);

    /// The second decode of an utterance whose first decode looped.
    public static Task<string> TranscribeAgain(float[] samples, double rate, string model, string? language,
                                               CancellationToken token = default) =>
        Transcribe(samples, rate, model, language, WhisperSettings.Retry, token);

    public static Task<string> Transcribe(float[] samples, double rate, string model, string? language,
                                          CancellationToken token = default) =>
        Transcribe(samples, rate, model, language, WhisperSettings.Default, token);

    public static async Task<string> Transcribe(float[] samples, double rate, string model, string? language,
                                                WhisperSettings settings, CancellationToken token = default)
    {
        // Writing the audio, finding the decoder and starting it all happen off the caller's thread.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        string url = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav");
        try
        {
            if (!(rate > 0)) throw new UserIssue("Unsupported sound format.");
            WriteAudio(url, samples, rate);
            // Short utterances need only a fraction of Whisper's 30-second context.
            int context = AudioContext(samples.Length, rate);
            var args = WhisperArguments(model, url, context, language, settings);
            byte[] output = await LocalProcess.Whisper.Run(args, token).ConfigureAwait(false);
            string text = Encoding.UTF8.GetString(output).Trim();
            // The decoder labels a sound that is not speech in brackets, such as [BLANK_AUDIO].
            return text.StartsWith('[') && text.EndsWith(']') ? "" : text;
        }
        finally
        {
            try { File.Delete(url); }
            catch (IOException) { }
        }
    }

    /// Writes one channel as a 16-bit PCM WAV file.
    public static void WriteAudio(string path, float[] samples, double rate)
    {
        int sampleRate = (int)Math.Round(rate);
        var bytes = new byte[44 + samples.Length * 2];
        var span = bytes.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], bytes.Length - 8);
        "WAVEfmt "u8.CopyTo(span[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(span[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[34..], 16);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], samples.Length * 2);
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(span[(44 + i * 2)..],
                (short)Math.Round(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue));
        File.WriteAllBytes(path, bytes);
    }

    /// Reads the first channel of a PCM or floating-point WAV file at its own sample rate.
    public static (float[] Samples, double Rate) ReadAudio(string path)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new UserIssue("Could not open audio.", error);
        }
        if (bytes.Length < 12 || !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new UserIssue("Could not open audio.");
        int tag = 0, channels = 0, rate = 0, bits = 0, align = 0;
        int offset = 12;
        while (offset + 8 <= bytes.Length)
        {
            var id = bytes.AsSpan(offset, 4);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4));
            int body = offset + 8;
            if (id.SequenceEqual("fmt "u8) && size >= 16 && body + 16 <= bytes.Length)
            {
                tag = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body + 2));
                rate = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(body + 4));
                align = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body + 12));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body + 14));
                // The extensible layout keeps the real sample type at the start of its subformat.
                if (tag == 0xFFFE && size >= 26 && body + 26 <= bytes.Length)
                    tag = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body + 24));
            }
            else if (id.SequenceEqual("data"u8))
            {
                long length = Math.Min(size, bytes.Length - body);
                int width = bits / 8;
                bool known = (tag == 1 && width is 1 or 2 or 3 or 4) || (tag == 3 && width is 4 or 8);
                if (!known || channels <= 0 || rate <= 0 || align < width * channels)
                    throw new UserIssue("Could not open audio.");
                var samples = new float[length / align];
                for (int i = 0; i < samples.Length; i++)
                {
                    var frame = bytes.AsSpan(body + i * align, width);
                    samples[i] = (tag, width) switch
                    {
                        (1, 1) => (frame[0] - 128) / 128f,
                        (1, 2) => BinaryPrimitives.ReadInt16LittleEndian(frame) / 32768f,
                        (1, 3) => ((frame[0] | frame[1] << 8 | (sbyte)frame[2] << 16)) / 8388608f,
                        (1, 4) => BinaryPrimitives.ReadInt32LittleEndian(frame) / 2147483648f,
                        (3, 4) => BinaryPrimitives.ReadSingleLittleEndian(frame),
                        _ => (float)BinaryPrimitives.ReadDoubleLittleEndian(frame)
                    };
                }
                return (samples, rate);
            }
            offset = body + (int)Math.Min(size + (size & 1), int.MaxValue - body);
        }
        throw new UserIssue("Could not open audio.");
    }
}
