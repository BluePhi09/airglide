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

        if (!Speech.IsAvailable) { Checks.Skip("No Windows speech recognizer is installed here, so no heard words were shown from speech"); return; }
        string? recording = VoiceChecks.Say("Can you hear me?","Please describe the weather in Paris today.");
        if (recording == null) { Checks.Skip("Windows has no voice to read a recording here, so no heard words were shown from speech"); return; }
        Bar.Recording = recording;
        var listening = new Bar(new());
        Bar.Recording = null;
        var session = listening.Session;
        try
        {
            listening.Open(expand:false);
            session.ToggleMic();
            bool replied = await Checks.Until(() => listening.Reads == "Yes, I can hear you" && listening.HeardShown.Length > 0,40000);
            string heard = session.LastHeard?.Words ?? "", success = listening.HeardShown;
            await Task.Delay(300);
            if (replied) SessionPictures.Picture("heard-line-reply",listening.Team);
            Checks.Check(replied && heard.Contains("hear me",StringComparison.OrdinalIgnoreCase) && success.StartsWith($"Heard “{heard}” · "),
                $"A request the Windows recognizer heard shows its words above the reply ({success} · {listening.Reads})");
            bool failed = await Checks.Until(() => session.LastHeard is { } next && next.Words != heard && !session.Running &&
                listening.Badge.Length > 0 && listening.Badge != "Listening",40000);
            string failure = listening.HeardShown;
            await Task.Delay(300);
            if (failed) SessionPictures.Picture("heard-line-failure",listening.Team);
            Checks.Check(failed && failure.StartsWith($"Heard “{session.LastHeard!.Words}” · ") && listening.Badge == Session.NeedsModel,
                $"A request the Windows recognizer heard that matches nothing shows its words above the failure ({failure} · {listening.Badge})");
        }
        finally
        {
            session.StopVoice();
            listening.Dispose();
            listening.Hide();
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
