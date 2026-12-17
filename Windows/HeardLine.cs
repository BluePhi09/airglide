using System.Windows.Automation;
using System.Windows.Automation.Peers;

namespace Airglide;

// What the recognizer wrote for the last spoken request is a small line in the status strip, above the outcome of
// that request, until the next request replaces it. It stays on this PC, in the bar, like the rest of the status.
sealed partial class Bar
{
    readonly TextBlock heardLine = new() { FontSize = 12, Foreground = Ink("#4D5663"), TextWrapping = TextWrapping.Wrap,
        Margin = new(7,3,6,2), Visibility = Visibility.Collapsed };
    // The request whose words were last said to a screen reader, and how many times they were, for the checks.
    int heardRequest;
    int heardAnnounced;

    /// A recording the next bar made hears through the Windows recognizer in place of the microphone. Checks set it.
    internal static string? Recording { get; set; }

    // The status strip: the heard words above the status, with the stop button beside both.
    StackPanel StatusLines()
    {
        AutomationProperties.SetLiveSetting(heardLine,AutomationLiveSetting.Polite);
        // Closing the reply takes the words it answered with it.
        answer.Dismissed += () => { if (heardLine.Visibility == Visibility.Visible) session.LastHeard = null; };
        return new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { heardLine, badge } };
    }

    /// Shows the heard words on the bar of the assistant whose request they were, or of the current one when they
    /// started no task. Returns true the first time a request's words are shown.
    bool ShowHeard()
    {
        var heard = session.LastHeard;
        bool mine = heard != null && agents.Contains(this) && (heard.Worker is { } id ? id == assistant.Id : session.Current == assistant);
        string line = mine ? heard!.Line(assistant.Title) : "";
        heardLine.Text = line;
        heardLine.MaxWidth = badge.MaxWidth;
        heardLine.Visibility = line.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (!mine) return false;
        // A screen reader hears the words once for each request, without the time.
        AutomationProperties.SetName(heardLine,heard!.Text(assistant.Title));
        if (heard.Request == heardRequest) return false;
        heardRequest = heard.Request;
        if (IsVisible && (UIElementAutomationPeer.FromElement(heardLine) ?? UIElementAutomationPeer.CreatePeerForElement(heardLine)) is { } peer)
        {
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            heardAnnounced++;
        }
        return true;
    }

    /// Copies a short note of what Airglide did last, for a bug report: the version, Windows, the kind of model
    /// without its key, the heard words, the status or reply and the time.
    internal string CopyStatus()
    {
        var current = session.Current;
        string status = session.Status.Length > 0 ? session.Status : current.Error ?? current.Progress;
        string? reply = session.Selected is { LocalOnlyReply: true } ? null : session.Reply?.Text;
        string note = StatusNote.Text(typeof(Bar).Assembly.GetName().Version?.ToString(3) ?? "",Environment.OSVersion.Version.ToString(),
            session.Settings,session.LastHeard,status,reply,DateTimeOffset.Now);
        try { Clipboard.SetText(note); }
        catch (System.Runtime.InteropServices.ExternalException) { session.Status = "Couldn’t copy the status. Try again."; }
        return note;
    }
}
