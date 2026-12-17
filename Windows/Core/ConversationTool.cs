namespace Airglide;

/// A request the conversation answers with its own tools, without a model reading the screen.
abstract record ConversationTool
{
    public sealed record Selection(SelectionImport Source) : ConversationTool;
    public sealed record ChartDraft(string Address) : ConversationTool;
    public sealed record History(TaskOverviewSnapshot Snapshot) : ConversationTool;
    public sealed record Productivity(ProductivityReviewDescriptor Descriptor) : ConversationTool;
    public sealed record Visual(VisualIntent Intent) : ConversationTool;
    public sealed record Playback(PlaybackCommand Command) : ConversationTool;
    public sealed record Editing : ConversationTool;
    public sealed record Translation(TranslationCommand Command) : ConversationTool;
    public sealed record Recap(RecapCommand Command) : ConversationTool;
    public sealed record Comments(CommentReadAloudRequest Request) : ConversationTool;

    static readonly Regex chartDraft = new(@"(?i)^draft (?:the )?chart (?:for|to) +");
    static readonly Regex chartTable = new(@"^chart select(?:ed)? (?:a |the )?tables?$");

    /// A spoken or typed phrase as the exact commands compare it: lowercase, single spaces and no
    /// closing punctuation, which speech recognition adds. Other near forms of the chart import, such as
    /// "chart select the tables", are read as it too, but only after a fix.
    public static string Phrase(string input)
    {
        string phrase = Words(input);
        return chartTable.IsMatch(phrase) && SelectionImport.From(phrase) == null ? SelectionImport.Chart.RawValue : phrase;
    }

    static string Words(string input) =>
        Regex.Replace(input.Trim().TrimEnd('.', ',', '!', '?', ';', ':', '。', '！', '？').Trim(), @"\s+", " ").ToLowerInvariant();

    /// The tool a request asks for, in the order the Mac checks them, or nothing.
    public static ConversationTool? From(string input, Worker current, bool spoken)
    {
        string trimmed = input.Trim();
        if (SelectionImport.From(Phrase(trimmed)) is { } selection) return new Selection(selection);
        if (chartDraft.Match(trimmed) is { Success: true } prefix) return new ChartDraft(trimmed[prefix.Length..]);
        if (TranslationCommand.Parse(input) is { } translation) return new Translation(translation);
        if (spoken && current.Translation.Active)
            return new Translation(new TranslationCommand.TranslateOnce(input, current.Translation.TargetLanguage));
        if (RecapCommand.Parse(input) is { } recap) return new Recap(recap);
        if (CommentReadAloudRequest.Parse(input) is { } comments) return new Comments(comments);
        if (VisualIntent.Parse(input) is { } intent) return new Visual(intent);
        if (ProductivityTools.ReviewDescriptor(input) is { } descriptor) return new Productivity(descriptor);
        if (current.HasEditor && current.Editor.ActiveDomain != null && current.Editor.CanContinue(input)) return new Editing();
        if (PlaybackCommand.Parse(input) is { } playback) return new Playback(playback);
        if (EditingTools.Accepts(input)) return new Editing();
        return null;
    }

    /// True when the tool works on the text selected in the app in front.
    public bool ReadsSelection => this is Selection or Comments;

    /// What the person is asked to allow first, or nothing when no review is needed.
    public string? Review => this switch
    {
        History history => $"Show {history.Snapshot.Historical.Count} earlier tasks on screen",
        Recap { Command: RecapCommand.Generate } => "Show a recap of earlier requests",
        Selection => "Read the selected text and use it locally",
        ChartDraft => "Save an unsent email with the last chart attached",
        Productivity { Descriptor: var descriptor } =>
            descriptor.IsConsequential && !descriptor.BlocksExternalTransmission ? descriptor.Summary : null,
        Visual { Intent: VisualIntent.CaptureRegion or VisualIntent.RecordRegionVideo or VisualIntent.CountdownReference } =>
            "Capture the current display and save locally",
        Playback { Command: PlaybackCommand.SelectLocalMedia or PlaybackCommand.DiscoverLocalMedia or PlaybackCommand.AnalyzeVisualClues } =>
            "Allow access to local media",
        Editing => "Edit or save locally",
        Comments => "Read selected text from the active document",
        _ => null
    };

    /// What the tool does, as a row of the review line: Airglide's own files and windows, a selection read,
    /// or something private or outside that always asks.
    public string Kind(Worker worker) => this switch
    {
        Selection => "selection",
        ChartDraft => "draft",
        History => "history",
        Recap => "recap",
        Productivity => "productivity",
        Visual { Intent: VisualIntent.CaptureRegion or VisualIntent.RecordRegionVideo or VisualIntent.CountdownReference } => "capture",
        Visual => "canvas",
        Playback => "media",
        Editing => worker.Editor.ReviewKind(worker.Title),
        Comments => "readAloud",
        _ => ""
    };

    /// True when a phrase names the chart import only after the fix for how speech recognition often hears it,
    /// not by one of the forms the grammar reads as the import itself.
    public static bool Fixed(string input) => Phrase(input) == SelectionImport.Chart.RawValue && SelectionImport.From(Words(input)) == null;

    /// Keeps the reply out of model context and synthesized speech.
    public bool LocalOnly => this is History or Recap;

    public async Task<Step> Perform(string prompt, Worker worker, Desktop display, ISessionDesktop desktop, Profile? config,
        string selection = "", CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var host = desktop.Placement(display);
        string message;
        switch (this)
        {
            case History history:
                message = history.Snapshot.FormattedReport(includeHistory: true);
                break;
            case Selection { Source: var source }:
                message = await source.Load(selection, worker.Productivity,
                    async step => (await desktop.Perform(step, worker, display, token)).Message);
                break;
            case ChartDraft { Address: var address }:
                if (!SelectionImport.IsEmail(address)) throw new UserIssue("Specify one recipient email address.");
                var draft = worker.Tools.DraftChart(address);
                desktop.Reveal(draft.DraftURL);
                Timings.Detail($"unsent draft {Path.GetFileName(draft.DraftURL)}");
                message = Wording.ChartDrafted(draft.Recipient);
                break;
            case Productivity { Descriptor: var descriptor }:
                if (descriptor.BlocksExternalTransmission) throw new UserIssue(descriptor.Summary);
                message = "Local · " + await worker.Productivity.Perform(prompt, host, token);
                break;
            case Visual:
                message = await worker.Visual.Perform(prompt, host, token);
                break;
            case Editing:
                message = await worker.Editor.Perform(prompt, host, token);
                break;
            case Playback { Command: var command }:
                string? media = command switch
                {
                    PlaybackCommand.SelectLocalMedia select => select.Path,
                    PlaybackCommand.DiscoverLocalMedia discover => discover.Path,
                    PlaybackCommand.AnalyzeVisualClues clues => clues.Path,
                    _ => null
                };
                if (media != null) worker.Media.AuthorizeLocalMedia(new Uri(Expanded(media)));
                switch (command)
                {
                    case PlaybackCommand.RestoreMIDIPermission or PlaybackCommand.HitKeys or PlaybackCommand.PlayInstrumentPiece
                        or PlaybackCommand.PlayAndWinGame or PlaybackCommand.CheckAudioRouting:
                        throw new UserIssue("Connect a live player or browser instrument to use this command.");
                }
                message = await worker.Media.Perform(prompt, host, token);
                break;
            case Translation { Command: var command }:
                switch (command)
                {
                    case TranslationCommand.Enable enable:
                        worker.Translation = worker.Translation.Apply(command);
                        message = $"Translating speech into {enable.TargetLanguage}";
                        break;
                    case TranslationCommand.Disable:
                        worker.Translation = worker.Translation.Apply(command);
                        message = "Translation stopped";
                        break;
                    case TranslationCommand.ClearText:
                        worker.Translation = worker.Translation.Apply(command);
                        return new Step("done", Dismiss: true);
                    case TranslationCommand.TranslateOnce once:
                        var result = await desktop.Translate(once.Text, once.TargetLanguage, config, token);
                        token.ThrowIfCancellationRequested();
                        worker.Translation = worker.Translation.Record(result);
                        message = result.TranslatedText;
                        break;
                    default: throw new UserIssue("That request isn’t available here.");
                }
                break;
            case Recap { Command: var command }:
                switch (command)
                {
                    case RecapCommand.Generate generate:
                        var turns = worker.History.SkipLast(1).Select(entry => entry.Prompt).ToList();
                        if (turns.Count == 0) throw new UserIssue("Ask for a recap after your first task.");
                        worker.Recap = worker.Recap.BuildPrimary(turns, largeText: generate.LargeText);
                        break;
                    case RecapCommand.AppendItem append: worker.Recap = worker.Recap.RevisePrimary(append: new[] { append.Item }); break;
                    case RecapCommand.ClearPanel clear: worker.Recap = worker.Recap.Clear(clear.PanelID); break;
                    case RecapCommand.ClearAll: worker.Recap = worker.Recap.ClearAll(); break;
                }
                var panels = worker.Recap.Replies();
                if (panels.Count == 0) return new Step("done", Dismiss: true);
                return new Step("done", string.Join("\n\n", panels.Select(panel => panel.Text)), Style: panels[0].Style);
            case Comments { Request: var request }:
                var comments = selection.Split('\n', '\r').Where(line => line.Length > 0)
                    .Select(line => new AudienceComment("", line)).ToList();
                message = CommentReadAloud.Select(comments, request.Count, "").SpokenScript;
                break;
            default:
                throw new UserIssue("That request isn’t available here.");
        }
        worker.Tools.Show(LiveDrawing.After(this, worker), display);
        return new Step("done", message);
    }

    static string Expanded(string path) =>
        path.StartsWith('~') ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..] : path;
}
