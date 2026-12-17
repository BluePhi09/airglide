#if DEBUG
using System.Speech.AudioFormat;
using System.Speech.Synthesis;

namespace Airglide;

/// Decodes phrases Windows reads aloud with each candidate Whisper setting and writes what each heard and how long
/// each decode took. The voices are synthetic: the table compares the settings with each other on the same audio
/// and says nothing about how a person's voice is heard.
static class SpeechTable
{
    // The built-in commands, then requests that are not commands, so a prompt made of the commands is seen both
    // where it should help and where it could hurt.
    static readonly string[] Commands =
        { "Chart selected table.", "Draw a clock.", "Set the clock to 10:10.", "Click 7 in Calculator.", "Open a new tab.",
          "Close this tab.", "Scroll down." };
    static readonly string[] Others = { "Open Notepad.", "What is on my screen?", "Write a note saying hello." };
    static readonly int[] Rates = { -2, 0, 3 };

    static readonly (string Name, WhisperSettings Settings)[] Candidates =
    {
        ("app", WhisperSettings.Default),
        ("prompt", WhisperSettings.Default with { Prompt = string.Join(" ", Commands) }),
        ("mc0", WhisperSettings.Default with { NoCarriedText = true }),
        ("fullctx", WhisperSettings.Default with { FullContext = true }),
        ("beam5", WhisperSettings.Default with { Beam = true }),
        ("retry", WhisperSettings.Retry)
    };

    public static int Run(string report)
    {
        File.WriteAllText(report,"");
        void Say(string line) => File.AppendAllText(report,line+Environment.NewLine);
        try
        {
            string model = Path.Combine(AppContext.BaseDirectory,"runtime","ggml-base.en.bin");
            if (!File.Exists(model) || LocalProcess.Whisper.Executable() == null) { Say("FAIL Whisper is not installed beside the app"); return 1; }
            // The language the app passes when no listening language is chosen.
            string? language = SpeechLocale.WhisperLanguageCode(null);
            using var voice = new SpeechSynthesizer();
            var voices = voice.GetInstalledVoices().Where(installed => installed.Enabled).Select(installed => installed.VoiceInfo.Name).ToList();
            Say($"# Synthetic speech from the Windows voices, not a person's voice. Voices: {string.Join(", ",voices)}. Rates: {string.Join(", ",Rates)}.");
            Say($"# {Path.GetFileName(model)}, {LocalSpeech.Threads} threads, language {language}. Each decode is timed as the app runs it: write the audio, start whisper-cli, read its words.");
            foreach (var (name,settings) in Candidates)
                Say($"# {name}: whisper-cli {string.Join(' ',LocalSpeech.WhisperArguments("model","clip.wav",LocalSpeech.AudioContext(16000*2,16000),language,settings).Select(Quote))}");
            // The first decode loads the files from disk; it is not counted.
            LocalSpeech.Transcribe(new float[16000],16000,model,language).GetAwaiter().GetResult();
            var results = Candidates.ToDictionary(candidate => candidate.Name,_ => new List<(bool Command, bool Exact, bool Loop, double Ms)>());
            foreach (string name in voices)
            foreach (int rate in Rates)
            foreach (string phrase in Commands.Concat(Others))
            {
                var samples = Cut(Synthesize(voice,name,rate,phrase),out int parts);
                var row = new List<string>();
                foreach (var (setting,settings) in Candidates)
                {
                    var clock = Stopwatch.StartNew();
                    string heard = LocalSpeech.Transcribe(samples,16000,model,language,settings).GetAwaiter().GetResult();
                    double ms = clock.Elapsed.TotalMilliseconds;
                    bool exact = Same(heard,phrase);
                    results[setting].Add((Commands.Contains(phrase),exact,WhisperRepeats.Loops(heard),ms));
                    row.Add($"{setting} {(exact ? "=" : "“"+heard+"”")} {ms:F0} ms");
                }
                Say($"{name}, rate {rate}, “{phrase}”{(parts == 1 ? "" : $" ({parts} parts)")}: {string.Join(" · ",row)}");
            }
            Say("");
            Say("setting | commands heard exactly | other requests heard exactly | loops | mean ms | 90th percentile ms");
            foreach (var (setting,_) in Candidates)
            {
                var all = results[setting];
                var times = all.Select(result => result.Ms).Order().ToList();
                int commands = all.Count(result => result.Command), others = all.Count - commands;
                Say($"{setting} | {all.Count(result => result.Command && result.Exact)}/{commands} | {all.Count(result => !result.Command && result.Exact)}/{others} | " +
                    $"{all.Count(result => result.Loop)} | {times.Average():F0} | {times[(int)Math.Ceiling(times.Count*0.9)-1]:F0}");
            }
            return 0;
        }
        catch (Exception e) { Say("FAIL "+e); return 1; }
    }

    static string Quote(string argument) => argument.Contains(' ') ? "\""+argument+"\"" : argument;

    static float[] Synthesize(SpeechSynthesizer voice, string name, int rate, string phrase)
    {
        string path = Path.Combine(Path.GetTempPath(),$"airglide-table-{Guid.NewGuid()}.wav");
        try
        {
            voice.SelectVoice(name);
            voice.Rate = rate;
            voice.SetOutputToWaveFile(path,new SpeechAudioFormatInfo(16000,AudioBitsPerSample.Sixteen,AudioChannel.Mono));
            voice.Speak(phrase);
            voice.SetOutputToNull();
            return LocalSpeech.ReadAudio(path).Samples;
        }
        finally { File.Delete(path); }
    }

    // The phrase cut out by the same pause detector, in the same 32 ms chunks, as the app cuts a voice file.
    static float[] Cut(float[] spoken, out int parts)
    {
        var detector = new Utterance();
        var audio = new float[4800].Concat(spoken).Concat(new float[(int)(16000*(detector.SilenceSeconds+0.4))]).ToArray();
        var found = new List<float[]>();
        for (int position = 0; position < audio.Length; position += 512)
        {
            var chunk = audio[position..Math.Min(audio.Length,position+512)];
            if (detector.Append(chunk,16000,SoundFloor.Level(chunk)) is { } utterance) found.Add(utterance);
        }
        parts = found.Count;
        return found.Count == 0 ? audio : found.SelectMany(utterance => utterance).ToArray();
    }

    // Heard exactly: the same words, whatever the case and punctuation, so "10:10" and "10.10" are the same.
    static bool Same(string heard, string phrase)
    {
        static string Words(string text) =>
            Regex.Replace(Regex.Replace(text.ToLowerInvariant(),@"[^\p{L}\p{N}\s]",""),@"\s+"," ").Trim();
        return Words(heard) == Words(phrase);
    }
}
#endif
