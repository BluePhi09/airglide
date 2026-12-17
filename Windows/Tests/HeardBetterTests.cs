using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Airglide;

public class HeardBetterTests
{
    [Theory]
    [InlineData("Draw Draw Draw Draw Draw")]
    [InlineData("the the the the")]
    [InlineData("Draw. Draw. Draw.")]
    [InlineData("DRAW draw, Draw!")]
    [InlineData("Draw a clock clock clock clock")]
    [InlineData("draw a clock draw a clock draw a clock")]
    [InlineData("Open a new tab. Open a new tab. Open a new tab.")]
    [InlineData("Chart select, chart select, chart select a table")]
    [InlineData("go go go")]
    // Said on purpose or not, "no no no" is no command: it is decoded once more and then said again, never run.
    [InlineData("No, no, no.")]
    public void AWordOrShortPhraseThreeTimesInARowIsALoop(string heard) => Assert.True(WhisperRepeats.Loops(heard));

    [Theory]
    [InlineData("Draw a clock.")]
    [InlineData("I said that that was fine")]
    [InlineData("go go")]
    [InlineData("Close this tab, close this tab.")]
    [InlineData("Speech under voice control. Speech under voice control.")]
    [InlineData("Set the clock to 10:10.")]
    [InlineData("Click 7 in Calculator.")]
    [InlineData("Chart selected table.")]
    [InlineData("")]
    public void AnythingElseIsNot(string heard) => Assert.False(WhisperRepeats.Loops(heard));

    [Fact]
    public void TheRepeatedUnitIsKnownOnlyWhenItIsTheWholeDecode()
    {
        Assert.Equal("stop", WhisperRepeats.Unit("Stop. Stop. Stop. Stop."));
        Assert.Equal("stop listening", WhisperRepeats.Unit("stop listening stop listening stop listening"));
        Assert.Equal("draw", WhisperRepeats.Unit("Draw Draw Draw Draw Draw"));
        Assert.Null(WhisperRepeats.Unit("Draw a clock clock clock"));
        Assert.Null(WhisperRepeats.Unit("go go"));
    }

    [Fact]
    public void EveryUtteranceKeepsItsQuickSettingsAndOnlyTheSecondDecodeChangesThem()
    {
        var first = LocalSpeech.WhisperArguments("model.bin", "clip.wav", 512, "en");
        Assert.Equal(new[] { "-m", "model.bin", "-ng", "-np", "-nt", "-nf", "-bs", "1", "-bo", "1", "-t", LocalSpeech.Threads.ToString(),
            "-ac", "512", "-l", "en", "clip.wav" }, first);
        var again = LocalSpeech.WhisperArguments("model.bin", "clip.wav", 512, "en", WhisperSettings.Retry);
        Assert.Equal(new[] { "-m", "model.bin", "-ng", "-np", "-nt", "-bs", "5", "-bo", "5", "-t", LocalSpeech.Threads.ToString(),
            "-mc", "0", "-l", "en", "clip.wav" }, again);
        var prompted = LocalSpeech.WhisperArguments("model.bin", "clip.wav", 512, null, new WhisperSettings(Prompt: "Draw a clock."));
        Assert.Equal("Draw a clock.", prompted[prompted.IndexOf("--prompt") + 1]);
    }

    // One tone stands in for one spoken utterance.
    static string Tone()
    {
        string wav = Path.Combine(Path.GetTempPath(), $"airglide-voice-{Guid.NewGuid()}.wav");
        var samples = new float[16000 * 2];
        for (int index = 3200; index < 9600; index++) samples[index] = (float)Math.Sin(2 * Math.PI * 440 * index / 16000) * 0.35f;
        LocalSpeech.WriteAudio(wav, samples, 16000);
        return wav;
    }

    sealed record Heard(List<string> Text, List<string> Misheard, int Retries);

    static async Task<Heard> Listen(string first, string? second)
    {
        string wav = Tone();
        try
        {
            int retries = 0;
            var local = new LocalSpeech((_, _, _, _, _) => Task.FromResult(first), realtimeFilePlayback: false,
                retry: (_, _, _, _, _) =>
                {
                    retries++;
                    return Task.FromResult(second ?? throw new InvalidOperationException("No second decode was expected"));
                });
            var text = new List<string>();
            var misheard = new List<string>();
            local.OnMisheard = misheard.Add;
            await local.Start("fixture.bin", wav, new SoundMonitor(), text.Add, _ => { }, message => throw new Exception(message), () => { });
            return new Heard(text, misheard, retries);
        }
        finally { File.Delete(wav); }
    }

    [Fact]
    public void ALoopIsDecodedOnceMoreAndTheSecondReadingRuns() => VoiceTestThread.Run(async () =>
    {
        var heard = await Listen("Draw Draw Draw Draw Draw", "Draw a clock.");
        Assert.Equal(new[] { "Draw a clock." }, heard.Text);
        Assert.Empty(heard.Misheard);
        Assert.Equal(1, heard.Retries);
    });

    [Fact]
    public void ALoopTwiceRunsNothingAndShowsWhatWasHeard() => VoiceTestThread.Run(async () =>
    {
        var heard = await Listen("Draw Draw Draw Draw Draw", "Draw, draw, draw.");
        Assert.Empty(heard.Text);
        Assert.Equal(new[] { "Draw, draw, draw." }, heard.Misheard);
        Assert.Equal(1, heard.Retries);
    });

    [Fact]
    public void AnOrdinaryDecodeIsNeverDecodedTwiceAndARepeatedStopStillStops() => VoiceTestThread.Run(async () =>
    {
        var plain = await Listen("Draw a clock.", null);
        Assert.Equal(new[] { "Draw a clock." }, plain.Text);
        Assert.Equal(0, plain.Retries);
        var doubled = await Listen("Go go.", null);
        Assert.Equal(new[] { "Go go." }, doubled.Text);
        var stop = await Listen("Stop! Stop! Stop!", null);
        Assert.Equal(new[] { "stop" }, stop.Text);
        Assert.Equal(0, stop.Retries);
    });

    [Fact]
    public void BothLoopedDecodesAreNotedWithTheWordsFlag() => VoiceTestThread.Run(async () =>
    {
        string wav = Tone();
        try
        {
            var log = new StringWriter();
            var timings = new Timings(log, text: true);
            var local = new LocalSpeech((_, _, _, _, _) => Task.FromResult("the the the the"), realtimeFilePlayback: false,
                retry: (_, _, _, _, _) => Task.FromResult("the the the")) { Timing = timings };
            await local.Start("ggml-base.en.bin", wav, new SoundMonitor(), _ => { }, _ => { }, _ => { }, () => { });
            var dropped = log.ToString().Split('\n').Where(line => line.Contains("mark=heard_dropped")).ToList();
            Assert.Equal(2, dropped.Count);
            Assert.Contains("heard=\"the the the the\"", dropped[0]);
            Assert.Contains("heard=\"the the the\"", dropped[1]);
        }
        finally { File.Delete(wav); }
    });

    [Fact]
    public void ASessionSaysAgainAndRunsNothingForALoopThatStayed() => MainActor.Run(() =>
    {
        var local = new LocalSpeech();
        var desktop = new FakeDesktop();
        var voice = new FakeVoice();
        var narration = new SpeechOutput(new SpeechSettings(), new UserDefaults(), () => Task.FromResult<SpeechSynthesizing>(voice),
            voice, cooldown: TimeSpan.Zero);
        var session = new Session(desktop, new FakeSpeech(), new Preferences(), new UserDefaults(), narration: narration, localSpeech: local);
        local.OnMisheard!("Draw, draw, draw.");
        Assert.Equal("Didn’t catch that. Say it again.", session.Status);
        Assert.Equal("Heard “Draw, draw, draw.”", session.LastHeard?.Text());
        Assert.Empty(session.Workers);
        Assert.Empty(desktop.Calls);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("Chart selected table.")]
    [InlineData("Chart select a table.")]
    [InlineData("chart the selected table")]
    [InlineData("Chart selection.")]
    [InlineData("Chart the selection!")]
    [InlineData("Chart this table.")]
    public void TheGrammarReadsEachNearFormAsTheChartImportItself(string said)
    {
        Assert.Equal(new ConversationTool.Selection(SelectionImport.Chart), ConversationTool.From(said, new Worker(), true));
        Assert.False(ConversationTool.Fixed(said));
    }

    [Theory]
    [InlineData("Chart select the table.")]
    [InlineData("chart select table")]
    [InlineData("Chart selected tables.")]
    public void OtherNearFormsAreStillReadOnlyAfterAFix(string said)
    {
        Assert.Equal(new ConversationTool.Selection(SelectionImport.Chart), ConversationTool.From(said, new Worker(), true));
        Assert.True(ConversationTool.Fixed(said));
    }

    [Fact]
    public void NearFormsAreAddedOnlyToTheChartImport()
    {
        Assert.Equal(new[] { "chart selected table", "chart select a table", "chart the selected table", "chart selection",
            "chart the selection", "chart this table" }, SelectionImport.Chart.Forms);
        Assert.All(SelectionImport.AllCases.Where(import => import != SelectionImport.Chart),
            import => Assert.Equal(new[] { import.RawValue }, import.Forms));
        Assert.Null(ConversationTool.From("use select a contacts", new Worker(), true));
        Assert.Null(ConversationTool.From("chart the selected tablet sales", new Worker(), true));
    }

    [Fact]
    public void AChartSaidInANearFormIsDrawnWithoutAReviewAndAFixedOneAsksOnce() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        desktop.Selected = "Live\t2\nFixture\t44";
        session.Submit("Chart select a table.", true);
        await session.Current.Finished();
        Assert.Null(session.Pending);
        Assert.Equal(new[] { "direct Chart select a table." }, desktop.Calls);
        desktop.Calls.Clear();
        session.Submit("Chart select the table.", true);
        for (int i = 0; i < 100 && session.Pending == null; i++) await Task.Delay(1);
        Assert.Equal("Read the selected text and use it locally · Chart select the table.", session.Pending?.Message);
        Assert.Empty(desktop.Calls);
        session.Approve();
        await session.Current.Finished();
        Assert.Equal(new[] { "direct Chart select the table." }, desktop.Calls);
    });
}
