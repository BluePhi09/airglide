using System.IO;

namespace Airglide;

public class ReplyWordingTests
{
    // A press waits on the test's clock while it looks for a change, so the clock is moved until the task is done.
    static async Task Run(Session session, FakeDesktop desktop, string request)
    {
        session.Submit(request, true);
        for (int i = 0; i < 100 && session.Pending == null && session.Current.Running; i++) await Task.Delay(10);
        if (session.Pending != null) session.Approve();
        await session.Current.Settled(desktop.Clock);
        Assert.Null(session.Current.Error);
    }

    [Fact]
    public void BuiltInRepliesReadLikeAPersonSaidThem()
    {
        var replies = new Dictionary<string, string>
        {
            ["Drew a clock"] = Wording.ClockDrawn,
            ["Set the clock to 10:10"] = Wording.ClockSet(10, 10),
            ["Added fine ticks"] = Wording.ClockTicks,
            ["Moved the seconds hand 9 seconds"] = Wording.SecondsHandMoved(9),
            ["Moved the seconds hand one second"] = Wording.SecondsHandMoved(1),
            ["Saved the clock as Meridian"] = Wording.ClockSaved("Meridian"),
            ["Started a live diagram"] = Wording.DiagramStarted,
            ["Added speech under voice control"] = Wording.DiagramAdded("speech", "voice control"),
            ["Added Latency"] = Wording.DiagramAdded("Latency", null),
            ["Added the summary Latency budget"] = Wording.DiagramSummary("Latency budget"),
            ["Renamed speech to speech input"] = Wording.DiagramRenamed("speech", "speech input"),
            ["Saved the diagram as a picture"] = Wording.DiagramPicture,
            ["Pressed 7 in Calculator"] = Wording.Pressed("7", "Calculator"),
            ["Pressed 7 in Calculator, but nothing seemed to change"] = Wording.PressedUnchanged("7", "Calculator"),
            ["Typed “hello world” in Notepad"] = Wording.Typed("hello world", "Notepad"),
            ["Typed the text in Notepad"] = Wording.Typed(new string('a', 41), "Notepad"),
            ["Saved a draft email to ana@example.com with the chart"] = Wording.ChartDrafted("ana@example.com"),
            ["Recorded 3 seconds of the screen"] = Wording.Recorded(3.02),
            ["Recorded 1 second of the screen"] = Wording.Recorded(1),
            ["Read 1 event from the selection"] = Wording.RowsRead(1, "event", "events"),
            ["Moved the playhead to 4 seconds"] = Wording.Playhead(4),
            ["Moved the playhead to 1 second"] = Wording.Playhead(1),
            ["Set saturation to 150%"] = Wording.Adjusted("saturation", "150%"),
            ["Saved the movie as Solar Flare"] = Wording.MovieSaved("Solar Flare"),
            ["Yes, I can hear you"] = Wording.HearYou
        };
        foreach (var (said, made) in replies) Assert.Equal(said, made);
        // No log words, measurements or full stop at the end.
        foreach (string reply in replies.Values)
        {
            Assert.False(reply.EndsWith('.'), reply);
            foreach (string log in new[] { "°", "rev ", " nodes", "objects", "numerals", " · ", "bytes", "editable", "once. Check" })
                Assert.DoesNotContain(log, reply);
        }
    }

    [Fact]
    public void TheClockTimeIsSaidAsTheFaceShowsIt()
    {
        Assert.Equal("Set the clock to 10:10", Wording.ClockSet(22, 10));
        Assert.Equal("Set the clock to 12:05", Wording.ClockSet(0, 5));
        Assert.Equal("Set the clock to 12:00", Wording.ClockSet(12, 0));
        Assert.Equal("Set the clock to 10:10:30", Wording.ClockSet(10, 10, 30));
    }

    [Fact]
    public void SeveralEditsInOneRequestReadAsOneSentence()
    {
        Assert.Equal("Moved the playhead to 4 seconds, set saturation to 150%",
            Wording.Joined(new[] { Wording.Playhead(4), Wording.Adjusted("saturation", "150%") }));
        Assert.Equal("Set zoom to 115%", Wording.Joined(new[] { Wording.Adjusted("zoom", "115%") }));
    }

    [Fact]
    public void WhatAReplyLeavesOutGoesToTheTimingsLog() => MainActor.Run(async () =>
    {
        foreach (bool text in new[] { false, true })
        {
            var (session, desktop, _) = Sessions.Make();
            var log = new StringWriter();
            session.Timing = new Timings(log, text: text);
            try
            {
                await Run(session, desktop, "draw a clock");
                await Run(session, desktop, "set the clock to 10:10");
                Assert.Equal("Set the clock to 10:10", session.Reply?.Text);
                desktop.Controls.Add(new FakeControl { Name = "File" });
                await Run(session, desktop, "click File");
                Assert.Equal("Pressed File in Notes", session.Reply?.Text);
                string[] replies = log.ToString().Split('\n').Where(line => line.Contains(" mark=reply ")).ToArray();
                Assert.Equal(3, replies.Length);
                Assert.Contains(text ? "detail=\"17 objects, 12 numerals · Untitled.svg*\"" : "detail=\"17 objects, 12 numerals\"", replies[0]);
                Assert.Contains(text ? "detail=\"hour 305.0°, minute 60.0°, second 0.0° · Untitled.svg*\"" : "detail=\"hour 305.0°, minute 60.0°, second 0.0°\"",
                    replies[1]);
                Assert.Contains("detail=\"Button changed after 1 of 6 looks\"", replies[2]);
                Assert.Equal(text, log.ToString().Contains("Untitled.svg"));
            }
            finally { session.Stop(); }
        }
        // Outside a timed task a detail goes nowhere.
        Timings.Detail("nothing to keep");
    });
}
