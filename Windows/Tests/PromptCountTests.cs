using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit.Abstractions;

namespace Airglide;

/// Plays whole tasks through the session, its planner and the review policy on a fake desktop,
/// and writes down each review the person is asked to answer, in order.
sealed class PromptCounter
{
    public readonly Session Session;
    public readonly FakeDesktop Desktop;
    public readonly List<string> Asked = new();
    public readonly List<ReviewRequest> Reviews = new();
    public readonly List<string> Replies = new();
    public readonly string Folder = Path.Combine(Path.GetTempPath(), "airglide-prompts-" + Guid.NewGuid().ToString("N")[..8]);

    public PromptCounter(Profile? profile = null)
    {
        (Session, Desktop, _) = Sessions.Make(profile);
        Desktop.Tool = Perform;
    }

    // A chart keeps a real picture, so that a draft can attach it. The other tools only report.
    static Result Perform(Step command, Worker worker)
    {
        if (!Tools.Charts.Contains(command.Action)) return new(command.Action);
        var chart = worker.Tools.Chart(command);
        string shown = worker.Tools.Shown(chart);
        worker.Tools.KeepChart(command, chart, ChartArtRenderer.RenderPNG(new ChartArt(chart)).Data);
        return new(shown);
    }

    /// Says or types one line, answers each review it asks for and waits until the task has ended.
    public async Task<string> Say(string line, bool spoken = true, Action<Session>? answer = null)
    {
        Session.Submit(line, spoken);
        var worker = Session.Current;
        for (int i = 0; i < 3000 && (worker.Running || Session.Pending != null); i++)
        {
            if (Session.Pending is { } pending)
            {
                Asked.Add(pending.Message);
                if (Session.ReviewGate.ActiveRequest is { } request) Reviews.Add(request);
                (answer ?? (session => session.Approve()))(Session);
            }
            Desktop.Clock.Advance(100);
            await Task.Delay(1);
        }
        Assert.False(worker.Running, line + " · " + worker.Progress);
        string reply = Session.Reply?.Text ?? Session.Status;
        Replies.Add(line + " → " + reply);
        return reply;
    }
}

/// How many reviews each everyday task asks for, measured end to end.
public class PromptCountTests
{
    readonly ITestOutputHelper output;
    public PromptCountTests(ITestOutputHelper output) => this.output = output;

    void Report(PromptCounter counter)
    {
        foreach (string reply in counter.Replies) output.WriteLine("said: " + reply);
        foreach (var review in counter.Reviews)
            output.WriteLine($"asked: {review.ActionLabel} · {review.Scope} · " + string.Join(" / ", review.Options.Select(option => option.Title)));
        output.WriteLine("reviews: " + counter.Asked.Count);
    }

    [Fact]
    public void VoiceRepliesAskNothing() => MainActor.Run(async () =>
    {
        var counter = new PromptCounter();
        foreach (string line in new[] { "Can you hear me?", "Write that in red.", "Make it way bigger.", "Get rid of that." })
            await counter.Say(line);
        Report(counter);
        Assert.Empty(counter.Asked);
    });

    [Fact]
    public void AChartFromSpokenNumbersAndItsPieChart() => MainActor.Run(async () =>
    {
        // The labels and numbers are all in the request, so no model is needed.
        var counter = new PromptCounter();
        await counter.Say("Make a bar chart with Live 2, Fixture 44, Partial 20, Reference 3, Blocked 1.");
        await counter.Say("Make it a pie chart.");
        Report(counter);
        Assert.Equal(new[] { "Opened Overview in Airglide", "Changed Overview to a pie chart" },
            counter.Replies.Select(reply => reply[(reply.IndexOf('→') + 2)..]));
        Assert.Equal(new[] { "pie" }, new[] { counter.Session.Current.Tools.LastChart?.Action });
        Assert.Empty(counter.Asked);
    });

    [Fact]
    public void APieChartInAVisionProfileWithDesktopActions() => MainActor.Run(async () =>
    {
        var counter = new PromptCounter(new Profile { Model = "vision", Control = true, ScreenContext = true });
        var bars = new Step("bar", Title: "Status", Labels: new[] { "Live", "Fixture" }, Values: new[] { 2d, 44d });
        counter.Session.Current.Tools.KeepChart(bars, counter.Session.Current.Tools.Chart(bars), new byte[] { 1 });
        await counter.Say("Make it a pie chart.");
        Report(counter);
        // The chart is Airglide's own window and file, whichever profile is in use.
        Assert.Empty(counter.Asked);
    });

    [Fact]
    public void AnEmailDraftOfTheChart() => MainActor.Run(async () =>
    {
        var counter = new PromptCounter(Profile.Local);
        var model = counter.Session.Answering();
        model.Replies.Enqueue("""{"action":"bar","title":"Status","labels":["Live","Fixture"],"values":[2,44]}""");
        await counter.Say("Make a bar chart with Live 2, Fixture 44.");
        counter.Asked.Clear();
        string reply = await counter.Say("Draft the chart for ana@example.com");
        Report(counter);
        Assert.Equal("Saved a draft email to ana@example.com with the chart", reply);
        // The draft is an unsent file in Airglide's own folder.
        Assert.Empty(counter.Asked);
    });

    [Fact]
    public void ADiagramAsksNothing() => MainActor.Run(async () =>
    {
        var counter = new PromptCounter();
        foreach (string line in new[] { "Draw what we talk about.", "Add to diagram: speech under voice control.", "Export diagram as PNG." })
            await counter.Say(line);
        Report(counter);
        Assert.Empty(counter.Asked);
    });

    [Fact]
    public void AClockAsksNothing() => MainActor.Run(async () =>
    {
        var counter = new PromptCounter();
        await counter.Say("Draw a clock.");
        counter.Session.Current.Editor.OutputDirectory = counter.Folder;
        await counter.Say("Set the clock to 10:10.");
        string saved = await counter.Say("Save the clock as Meridian.");
        Report(counter);
        Assert.StartsWith("Saved", saved);
        // The clock is drawn in Airglide's own editor and saved into its own folder.
        Assert.Empty(counter.Asked);
    });

    [Fact]
    public void SwitchingAppsAndPressingCalculatorKeys() => MainActor.Run(async () =>
    {
        var counter = new PromptCounter();
        await counter.Say("Switch to Edge.");
        await counter.Say("Switch to Calculator.");
        counter.Desktop.Front = "Calculator";
        foreach (string digit in new[] { "7", "8", "9" }) counter.Desktop.Controls.Add(new FakeControl { Name = digit });
        foreach (string digit in new[] { "7", "8", "9" }) await counter.Say($"Click {digit} in Calculator.");
        Report(counter);
        Assert.Equal(new[] { 1, 1, 1 }, counter.Desktop.Controls.Select(control => control.Presses));
        // Each press named the key and the app, and the grammar read it without a model.
        Assert.Empty(counter.Asked);
    });

    [Fact]
    public void ChartingTheSelectedTable() => MainActor.Run(async () =>
    {
        var counter = new PromptCounter();
        counter.Desktop.Front = "Notepad";
        counter.Desktop.Selected = "Live\t2\nFixture\t44\nPartial\t20\nReference\t3\nBlocked\t1";
        string reply = await counter.Say("Chart selected table.");
        Report(counter);
        Assert.Equal("Opened Selected table in Airglide", reply);
        // The selection is the one the person just asked to use, in any of the ways the grammar reads as the
        // command, including "chart select a table", which is how Whisper hears it.
        foreach (string form in new[] { "Chart select a table.", "Chart the selected table.", "Chart selection.", "Chart the selection.", "Chart this table." })
            Assert.Equal("Opened Selected table in Airglide", await counter.Say(form));
        Assert.Empty(counter.Asked);
    });

    static PromptCounter Vision(ScreenDriver driver)
    {
        var counter = new PromptCounter(new Profile { Model = "vision", Control = true, ScreenContext = true });
        counter.Desktop.CanCapture = true;
        counter.Desktop.Front = "Notepad";
        counter.Desktop.Screen = new Desktop(1, new CGRect(0, 0, 1000, 800), driver: driver);
        return counter;
    }

    static void ThreeSteps(FakeModel model)
    {
        model.Replies.Enqueue("""{"action":"click","x":0.5,"y":0.5,"message":"Put the cursor in the page"}""");
        model.Replies.Enqueue("""{"action":"type","text":"Shopping list"}""");
        model.Replies.Enqueue("""{"action":"key","text":"return"}""");
        model.Replies.Enqueue("""{"action":"done","message":"Wrote the heading"}""");
    }

    [Fact]
    public void AModelPlanningThreeStepsInAVisionProfile() => MainActor.Run(async () =>
    {
        var driver = new ScreenDriver();
        var counter = Vision(driver);
        var model = counter.Session.Answering();
        ThreeSteps(model);
        string reply = await counter.Say("In Notepad, write Shopping list as a heading.");
        Report(counter);
        Assert.Equal("Wrote the heading", reply);
        Assert.Equal(new[] { "click 500,400", "text Shopping list", "key " }, driver.Sent);
        // One review covers the request's next steps in the same app.
        Assert.Equal(new[] { "Click at the pointer" }, counter.Asked);
        var review = counter.Reviews[0];
        Assert.Equal("Allowing covers this request’s next clicks, typing, keys and scrolls in Notepad, ten steps at most. " +
            "Sending, deleting, passwords and terminals still ask.", review.Scope);
        Assert.Equal(new ReviewOption[] { new ReviewOption.ApproveOnce(), new ReviewOption.AllowForApp(), new ReviewOption.Dismiss() },
            review.Options);
        Assert.Empty(counter.Session.Approvals.Grants);

        // Allow once was for that request only: the next request in Notepad asks again.
        ThreeSteps(model);
        await counter.Say("In Notepad, write Shopping list as a heading.");
        Assert.Equal(2, counter.Asked.Count);
    });

    [Fact]
    public void AllowingAnAppUntilQuitCoversItsLaterRequestsOnly() => MainActor.Run(async () =>
    {
        var driver = new ScreenDriver();
        var counter = Vision(driver);
        var model = counter.Session.Answering();
        ThreeSteps(model);
        await counter.Say("In Notepad, write Shopping list as a heading.", answer: session => session.ApproveForApp());
        Assert.Equal(new[] { "Click at the pointer" }, counter.Asked);
        Assert.Equal(new AppGrant("Notepad", "Notepad", ActionEffect.ChangesContent), Assert.Single(counter.Session.Approvals.Grants));

        // A later request in the same app asks nothing.
        ThreeSteps(model);
        await counter.Say("In Notepad, write Shopping list as a heading.");
        Assert.Single(counter.Asked);

        // A step that could send still asks, every time, with no choice to allow it for longer.
        model.Replies.Enqueue("""{"action":"click","x":0.5,"y":0.5,"message":"Send the list"}""");
        model.Replies.Enqueue("""{"action":"done","message":"Sent"}""");
        await counter.Say("In Notepad, send the list.");
        Assert.Equal("Click at the pointer", counter.Asked[^1]);
        Assert.Equal("Asks every time: it can send something.", counter.Reviews[^1].Scope);
        Assert.DoesNotContain(new ReviewOption.AllowForApp(), counter.Reviews[^1].Options);

        // Another app asks again.
        counter.Desktop.Front = "Calculator";
        ThreeSteps(model);
        await counter.Say("In Calculator, write Shopping list as a heading.");
        Assert.Equal(3, counter.Asked.Count);

        // A request that names no app asks once and cannot allow the app for longer.
        counter.Desktop.Front = "Notepad";
        ThreeSteps(model);
        await counter.Say("Write Shopping list as a heading.");
        Assert.Equal(4, counter.Asked.Count);
        Assert.Equal("Allowing covers this request’s next clicks, typing, keys and scrolls in Notepad, ten steps at most. " +
            "Sending, deleting, passwords and terminals still ask.", counter.Reviews[^1].Scope);
        Assert.DoesNotContain(new ReviewOption.AllowForApp(), counter.Reviews[^1].Options);

        // Switching models forgets every app allowed until quit.
        counter.Session.SwitchModel(null);
        Assert.Empty(counter.Session.Approvals.Grants);
        Report(counter);
    });

    [Fact]
    public void RequestsThatNameNoAppOrWereHeardAfterAFix() => MainActor.Run(async () =>
    {
        var counter = new PromptCounter();
        counter.Desktop.Front = "Calculator";
        counter.Desktop.Controls.Add(new FakeControl { Name = "7" });
        await counter.Say("Click 7.");
        await counter.Say("Click 7 and Calculator.");
        await counter.Say("Type 42");
        counter.Desktop.Front = "Notepad";
        counter.Desktop.Selected = "Live\t2\nFixture\t44";
        await counter.Say("Chart select the table.");
        Report(counter);
        Assert.Equal(new[]
        {
            "Click “7” in Calculator", "Click “7” in Calculator", "Insert “42” in Calculator",
            "Read the selected text and use it locally · Chart select the table."
        }, counter.Asked);
        Assert.Equal(new[]
        {
            "Asks because you didn't name the app.", "Asks because it was heard only after a fix.",
            "Asks because you didn't name the app.", "Asks because it was heard only after a fix."
        }, counter.Reviews.Select(review => review.Scope));
        Assert.All(counter.Reviews, review => Assert.DoesNotContain(new ReviewOption.AllowForApp(), review.Options));
    });

    // The everyday requests on the request matrix's desktop, which records every key, window change and tool.
    static async Task<List<ReviewRequest>> Drive(Session session, FakeClock clock, string line)
    {
        var reviews = new List<ReviewRequest>();
        session.Submit(line);
        var worker = session.Current;
        for (int i = 0; i < 600 && (worker.Running || session.Pending != null); i++)
        {
            if (session.ReviewGate.ActiveRequest is { } request && session.Pending != null)
            {
                reviews.Add(request);
                session.Approve();
            }
            clock.Advance(100);
            await Task.Delay(1);
        }
        return reviews;
    }

    void Report(IEnumerable<ReviewRequest> reviews)
    {
        foreach (var review in reviews)
            output.WriteLine($"asked: {review.ActionLabel} · {review.Scope} · " + string.Join(" / ", review.Options.Select(option => option.Title)));
    }

    [Fact]
    public void EverydayKeysInABrowserWithNoModel() => MainActor.Run(async () =>
    {
        var (session, desktop, model) = EverydayRequests.Make(null, "Microsoft Edge");
        var asked = new List<ReviewRequest>();
        foreach (string line in new[] { "open a new tab", "close this tab", "scroll down", "refresh the page" })
            asked.AddRange(await Drive(session, desktop.Clock, line));
        Report(asked);
        Assert.Equal(new[] { "keys ctrl+t", "keys ctrl+w", "scroll -360", "keys f5" }, desktop.Driver.Sent);
        // Only closing the tab can lose something; no app was named, so it cannot be allowed for longer.
        Assert.Equal(new[] { "Press Ctrl+W in Microsoft Edge to close this tab" }, asked.Select(review => review.ActionLabel));
        Assert.Equal(new[] { "Asks because it can lose work." }, asked.Select(review => review.Scope));
        Assert.All(asked, review => Assert.DoesNotContain(new ReviewOption.AllowForApp(), review.Options));
        Assert.Empty(model.Asked);
    });

    [Fact]
    public void EverydayEditsInNotepadWithNoModel() => MainActor.Run(async () =>
    {
        var (session, desktop, model) = EverydayRequests.Make(null, "Notepad");
        var asked = new List<ReviewRequest>();
        foreach (string line in new[] { "type hello world", "select all", "copy that", "paste", "press enter", "undo" })
            asked.AddRange(await Drive(session, desktop.Clock, line));
        Report(asked);
        Assert.Equal(new[] { "hello world" }, desktop.Field.Inserted);
        Assert.Equal(new[] { "keys ctrl+a", "keys ctrl+c", "keys ctrl+v", "keys return", "keys ctrl+z" }, desktop.Driver.Sent);
        // Selecting and copying change nothing. Typing, pasting and Enter change the text in an app no one named,
        // and undo can lose work.
        Assert.Equal(new[]
        {
            "Insert “hello world” in Notepad", "Press Ctrl+V in Notepad to paste", "Press Enter in Notepad",
            "Press Ctrl+Z in Notepad to undo the last change"
        }, asked.Select(review => review.ActionLabel));
        Assert.Equal(new[]
        {
            "Asks because you didn't name the app.", "Asks because you didn't name the app.", "Asks because you didn't name the app.",
            "Asks because it can lose work."
        }, asked.Select(review => review.Scope));
        Assert.All(asked, review => Assert.DoesNotContain(new ReviewOption.AllowForApp(), review.Options));
        Assert.Empty(model.Asked);
    });

    [Theory]
    [InlineData("none", 0)]
    [InlineData("vision", 0)]
    [InlineData("text", 1)]
    public void ASumThatNamesTheCalculator(string profile, int reviews) => MainActor.Run(async () =>
    {
        var chosen = profile switch
        {
            "vision" => new Profile { Kind = Profile.Chat, Model = "gpt-4o", ScreenContext = true, Control = true },
            "text" => new Profile { Kind = Profile.Chat, Model = "gpt-4o" },
            _ => null
        };
        var (session, desktop, model) = EverydayRequests.Make(chosen, "Microsoft Edge");
        var asked = await Drive(session, desktop.Clock, "Open Calculator and add 2 and 2");
        Report(asked);
        Assert.Equal(new[] { "tool calculate 2+2" }, desktop.Effects);
        Assert.Equal(reviews, asked.Count);
        // A model whose desktop actions are off asks before the sum is entered in Calculator.
        if (reviews == 1) Assert.Equal("Asks because desktop actions are off for this model.", asked[0].Scope);
        Assert.Empty(model.Asked);
    });

    [Fact]
    public void AShortcutATextOnlyModelChooses() => MainActor.Run(async () =>
    {
        var (session, desktop, model) = EverydayRequests.Make(new Profile { Kind = Profile.Chat, Model = "gpt-4o" }, "Microsoft Edge");
        model.Replies.Enqueue("""{"action":"shortcut","text":"close tab"}""");
        var asked = await Drive(session, desktop.Clock, "please close the tab I'm looking at");
        Report(asked);
        Assert.Equal(new[] { "keys ctrl+w" }, desktop.Driver.Sent);
        Assert.Equal(new[] { "Press Ctrl+W in Microsoft Edge to close this tab" }, asked.Select(review => review.ActionLabel));
        Assert.Equal("Asks because desktop actions are off for this model.", Assert.Single(asked).Scope);
        Assert.DoesNotContain(new ReviewOption.AllowForApp(), asked[0].Options);
    });

    [Fact]
    public void AGuideOnlyOrTextOnlyModelKeepsAskingForSpelledOutCommands() => MainActor.Run(async () =>
    {
        foreach (var profile in new[]
        {
            new Profile { Kind = Profile.Chat, Model = "gpt-4o" },
            new Profile { Kind = Profile.Chat, Model = "gpt-4o", ScreenContext = true, Control = false }
        })
        {
            var (session, desktop, model) = EverydayRequests.Make(profile, "Notepad");
            var asked = new List<ReviewRequest>();
            foreach (string line in new[] { "click File in Notepad", "select all", "scroll down" })
                asked.AddRange(await Drive(session, desktop.Clock, line));
            Assert.Equal(new[] { "Click “File” in Notepad", "Press Ctrl+A in Notepad to select everything", "Scroll down 3 notches in Notepad" },
                asked.Select(review => review.ActionLabel));
            Assert.All(asked, review => Assert.Equal("Asks because desktop actions are off for this model.", review.Scope));
            Assert.Empty(model.Asked);
        }
    });
}
