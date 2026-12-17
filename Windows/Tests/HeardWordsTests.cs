using System.Globalization;

namespace Airglide;

/// The bar shows what the recognizer wrote for each spoken request, with the outcome of that request.
public class HeardWordsTests
{
    static readonly CultureInfo Clock = CultureInfo.InvariantCulture;

    static (Session, FakeDesktop, FakeSpeech) Calculator(string labels)
    {
        var (session, desktop, speech) = Sessions.Make();
        desktop.Controls.AddRange(labels.Split('|').Select((label, index) =>
            new FakeControl { Name = label, Frame = new(100 + index * 120, 100, 80, 30) }));
        desktop.Front = "Calculator";
        return (session, desktop, speech);
    }

    [Fact]
    public void ASpokenRequestShowsTheWordsAsHeardWithItsReply() => MainActor.Run(async () =>
    {
        var (session, desktop, speech) = Sessions.Make();
        session.ToggleMic();
        speech.Hear!("Hey Airglide, can you hear me?", true);
        desktop.Clock.Advance(1500);
        for (int i = 0; i < 5; i++) await Task.Yield();
        Assert.Equal("Yes, I can hear you", session.Reply?.Text);
        // The words are exactly what the recognizer wrote, with the wake word the request leaves out.
        var heard = session.LastHeard!;
        Assert.Equal("Hey Airglide, can you hear me?", heard.Words);
        Assert.Null(heard.Reading);
        Assert.Equal(session.Current.Id, heard.Worker);
        Assert.Equal("Heard “Hey Airglide, can you hear me?”", heard.Text(session.Current.Title));
        // Heard when the pause ended the words, 800 ms after the clock started.
        Assert.Equal("Heard “Hey Airglide, can you hear me?” · 00:00:00", heard.Line(session.Current.Title, Clock));
        session.StopVoice();
    });

    [Fact]
    public void ACorrectedRequestShowsTheWordsAsHeardAndTheReadingUsed() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Calculator("7|8");
        session.Submit("Click 7 and Calculator", true);
        for (int i = 0; i < 50 && session.Pending == null && session.Current.Running; i++) await Task.Yield();
        Assert.NotNull(session.Pending);
        Assert.Equal("Heard “Click 7 and Calculator” · read as “Click 7 in Calculator”", session.LastHeard!.Text(session.Current.Title));
        session.Approve();
        await session.Current.Settled(desktop.Clock);
        Assert.StartsWith("Pressed 7", session.Reply?.Text);
        Assert.Equal("Heard “Click 7 and Calculator” · read as “Click 7 in Calculator”", session.LastHeard!.Text(session.Current.Title));
    });

    [Fact]
    public void AControlLabelledAsHeardIsPressedWithoutAReading() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Calculator("7 and Calculator|7");
        session.Submit("Click 7 and Calculator", true);
        for (int i = 0; i < 50 && session.Pending == null && session.Current.Running; i++) await Task.Yield();
        session.Approve();
        await session.Current.Settled(desktop.Clock);
        Assert.StartsWith("Pressed 7 and Calculator", session.Reply?.Text);
        Assert.Equal("Heard “Click 7 and Calculator”", session.LastHeard!.Text(session.Current.Title));
    });

    [Fact]
    public void ATypedRequestShowsNoHeardWords() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        session.Submit("Can you hear me?", true);
        Assert.NotNull(session.LastHeard);
        session.Submit("Can you hear me?");
        await session.Current.Settled(desktop.Clock);
        Assert.Equal("I can read your message", session.Reply?.Text);
        Assert.Null(session.LastHeard);
    });

    [Fact]
    public void AFailureKeepsTheWordsAsHeard() => MainActor.Run(async () =>
    {
        var (session, desktop, _) = Sessions.Make();
        // Words that match nothing without a model still show what was heard beside the way forward.
        session.Submit("Tell me about the weather in Paris", true);
        Assert.Equal(Session.NeedsModel, session.Status);
        Assert.Null(session.LastHeard!.Worker);
        Assert.Equal("Heard “Tell me about the weather in Paris”", session.LastHeard.Text());
        // A click on an app that is not in front fails after the words were read another way.
        desktop.Front = "notepad";
        desktop.Controls.Add(new FakeControl { Name = "7" });
        session.Submit("Click 7 and Calculator", true);
        await session.Current.Settled(desktop.Clock);
        Assert.Equal("Bring Calculator to the front, then try again.", session.Status);
        Assert.Equal("Heard “Click 7 and Calculator” · read as “Click 7 in Calculator”", session.LastHeard!.Text(session.Current.Title));
    });

    [Fact]
    public void TheNextRequestReplacesTheWordsAndTwoIdenticalFailuresReadDifferently() => MainActor.Run(() =>
    {
        var (session, desktop, _) = Sessions.Make();
        session.Submit("Tell me about the weather in Paris", true);
        var first = session.LastHeard!;
        string line = first.Line(culture: Clock);
        desktop.Clock.Advance(4000);
        session.Submit("Tell me about the weather in Paris", true);
        var second = session.LastHeard!;
        Assert.Equal(Session.NeedsModel, session.Status);
        Assert.Equal(first.Words, second.Words);
        Assert.Equal(first.Request + 1, second.Request);
        Assert.Equal(second.Request, session.Requests);
        Assert.NotEqual(line, second.Line(culture: Clock));
        session.Submit("Open Notepad", true);
        Assert.Equal("Open Notepad", session.LastHeard!.Words);
        session.Submit("Can you hear me?");
        Assert.Null(session.LastHeard);
        Assert.Equal(second.Request + 2, session.Requests);
        return Task.CompletedTask;
    });

    [Fact]
    public void StopForgetsTheWordsAndUnfinishedWordsAreShownWhileHeld() => MainActor.Run(async () =>
    {
        var (session, desktop, speech) = Sessions.Make();
        session.Submit("Can you hear me?", true);
        session.Stop();
        Assert.Null(session.LastHeard);
        session.ToggleMic();
        speech.Hear!("write about", false);
        desktop.Clock.Advance(10000);
        await Task.Yield();
        Assert.Equal("Finish the request by voice or typing", session.Status);
        Assert.Equal("Heard “write about”", session.LastHeard!.Text());
        session.StopVoice();
    });

    [Fact]
    public void VeryLongWordsAreCutOnTheBar()
    {
        var heard = new HeardWords(new string('a', 500), DateTimeOffset.UnixEpoch, 1);
        Assert.Equal(HeardWords.Longest + "Heard “”".Length, heard.Text().Length);
        Assert.EndsWith("…”", heard.Text());
    }

    [Fact]
    public void TheStatusNoteNamesTheModelWithoutKeysPathsOrQueries()
    {
        var model = new Profile { Kind = Profile.Gemini, Model = "gemini-2.5-flash",
            Endpoint = "https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key=AIzaSecret" };
        var heard = new HeardWords("Click 7 and Calculator", DateTimeOffset.UnixEpoch, 3) { Reading = "Click 7 in Calculator" };
        var at = new DateTimeOffset(2026, 12, 17, 14, 3, 12, TimeSpan.Zero);
        string note = StatusNote.Text("0.1.1", "10.0.20348.0", model, heard, "Bring Calculator to the front, then try again.", null, at);
        Assert.Equal(string.Join(Environment.NewLine,
            "Airglide 0.1.1 for Windows",
            "Windows 10.0.20348.0",
            "Model: Gemini · gemini-2.5-flash · generativelanguage.googleapis.com",
            "Heard “Click 7 and Calculator” · read as “Click 7 in Calculator”",
            "Status: Bring Calculator to the front, then try again.",
            "Time: 2026-12-17 14:03:12 +00:00"), note);
        Assert.DoesNotContain("Secret", note);
        Assert.DoesNotContain("secret", note);
        string local = StatusNote.Text("0.1.1", "10.0.26100.0", null, null, "", "Yes,\n I can hear you", at);
        Assert.Contains("Model: none, local commands only", local);
        Assert.Contains("Reply: Yes, I can hear you", local);
        Assert.DoesNotContain("Heard", local);
        Assert.DoesNotContain("Status:", local);
        Assert.Contains("127.0.0.1:8080", StatusNote.Text("0.1.1", "10", Profile.Local, null, "", null, at));
    }
}
