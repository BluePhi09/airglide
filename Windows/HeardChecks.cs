#if DEBUG
using System.Windows.Automation;

namespace Airglide;

/// The bar says what the recognizer wrote for each spoken request, with that request's outcome.
static class HeardChecks
{
    [Check]
    static async Task TheBarShowsTheWordsHeardWithEachOutcome()
    {
        var bar = new Bar(new());
        try
        {
            bar.Open(expand:false);
            bar.Submit("Can you hear me?");
            await Checks.Until(() => bar.Reads.Length > 0);
            Checks.Check(bar.Reads == "I can read your message" && bar.HeardShown == "", "A typed request shows no heard words");
            // Without a model these words match nothing. What was heard is shown above the way forward.
            const string words = "Tell me about the weather in Paris";
            int announced = bar.HeardAnnounced;
            bar.Submit(words,true);
            string first = bar.HeardShown;
            Checks.Check(bar.Badge == Session.NeedsModel && first.StartsWith($"Heard “{words}” · ") && bar.HeardName == $"Heard “{words}”" &&
                bar.HeardLive, $"A spoken request that matches nothing shows the words as heard with the way forward ({first})");
            // A second later the same words fail the same way.
            await Task.Delay(1100);
            bar.Submit(words,true);
            string second = bar.HeardShown;
            bool fading = bar.HeardOpacity < 1;
            bar.Session.Status = bar.Session.Status;
            Checks.Check(second.StartsWith($"Heard “{words}” · ") && second != first && fading && bar.HeardAnnounced == announced + 2,
                $"Two identical failures in a row read differently and fade in again, and a screen reader hears each once ({second})");
            // The tray's Copy Last Status puts the same words and status on the clipboard, for a bug report.
            string note = bar.CopyStatus(), pasted = "";
            try { pasted = Clipboard.GetText(); } catch (System.Runtime.InteropServices.ExternalException) { }
            Checks.Check(pasted == note && note.StartsWith("Airglide ") && note.Contains($"\nHeard “{words}”") &&
                note.Contains("\nStatus: " + Session.NeedsModel) && note.Contains("\nModel: none, local commands only") &&
                note.Contains("\nReply: I can read your message") && note.Contains("\nTime: "),
                "Copy Last Status puts the version, Windows, the model, the heard words, the status and the time on the clipboard · " +
                note.Replace(Environment.NewLine," | "));
            bar.Dismiss();
            Checks.Check(bar.HeardShown == "" && bar.Badge == "","Dismissing the status takes the heard words with it");
        }
        finally
        {
            bar.Dispose();
            bar.Hide();
        }
    }
}

static partial class ProviderChecks
{
    // Windows reads a request aloud into a recording, its recognizer hears it, and the bar shows the words it wrote:
    // once with a loopback model that replies, then again without a model, which matches nothing.
    [Check]
    static async Task TheBarShowsTheWordsTheWindowsRecognizerHeard()
    {
        if (!Speech.IsAvailable) { Checks.Skip("No Windows speech recognizer is installed here, so no heard words were shown from speech"); return; }
        const string sentence = "Please describe the weather in Paris today.";
        string? recording = VoiceChecks.Say(sentence);
        if (recording == null) { Checks.Skip("Windows has no voice to read a recording here, so no heard words were shown from speech"); return; }
        const string answer = """
            {"choices":[{"finish_reason":"stop","message":{"content":"{\"action\":\"done\",\"message\":\"A fixture reply.\"}"}}]}
            """;
        using var server = new Loopback((_,_) => (200,answer,null,0));
        var text = new Profile { Kind=Profile.Chat, Endpoint=server.Origin+"/v1/chat/completions", Model="fixture-text",
            ScreenContext=false, KeyScope=Guid.NewGuid() };
        Bar.Recording = recording;
        var bar = new Bar(new());
        Bar.Recording = null;
        var session = bar.Session;
        try
        {
            Vault.Save(text.Account,"heard-fixture-key");
            bar.Open(expand:false);
            session.LaunchSettings = text;
            session.ToggleMic();
            bool replied = await Checks.Until(() => bar.Reads.Contains("fixture reply") && bar.HeardShown.Length > 0 && !session.Running,40000);
            string heard = session.LastHeard?.Words ?? "", success = bar.HeardShown;
            await Task.Delay(300);
            if (replied) SessionPictures.Picture("heard-line-reply",bar.Team);
            Checks.Check(replied && heard.Contains("weather",StringComparison.OrdinalIgnoreCase) && success.StartsWith($"Heard “{heard}” · "),
                $"A request the Windows recognizer heard shows its words above the reply ({success} · {bar.Reads})");
            session.StopVoice();
            session.LaunchSettings = null;
            int before = session.Requests;
            session.ToggleMic();
            bool failed = await Checks.Until(() => session.Requests > before && session.LastHeard != null && !session.Running &&
                bar.Badge == Session.NeedsModel,40000);
            string failure = bar.HeardShown;
            await Task.Delay(300);
            if (failed) SessionPictures.Picture("heard-line-failure",bar.Team);
            Checks.Check(failed && failure.StartsWith($"Heard “{session.LastHeard!.Words}” · "),
                $"The same words heard without a model show what was heard above the way forward ({failure} · {bar.Badge})");
        }
        finally
        {
            session.StopVoice();
            Vault.Save(text.Account,"");
            bar.Dispose();
            bar.Hide();
            File.Delete(recording);
        }
    }
}

partial class Bar
{
    internal string HeardShown => heardLine.Visibility == Visibility.Visible ? heardLine.Text : "";
    internal string HeardName => AutomationProperties.GetName(heardLine);
    internal bool HeardLive => AutomationProperties.GetLiveSetting(heardLine) == AutomationLiveSetting.Polite;
    internal int HeardAnnounced => heardAnnounced;
    internal double HeardOpacity => heardLine.Opacity;
    internal string Badge => badge.Visibility == Visibility.Visible ? badge.Text : "";
    internal void Dismiss() => StopSelected();
}
#endif
