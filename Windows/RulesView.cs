using System.Windows.Automation;
using System.Windows.Controls.Primitives;

namespace Airglide;

/// The rules window: saved rules and preferences with their editor, and the memory of the current session.
sealed partial class RulesView : Window
{
    public enum SectionTab { Rules, Memory }
    public enum RuleFilter { All, Preferences, Triggers, SpeechMarkers }

    static readonly string[] sectionTitles = { "Rules & Preferences", "Memory" };
    static readonly string[] filterTitles = { "All", "Preferences", "Triggers", "Speech Markers" };

    readonly RuleStore store;
    readonly TaskMemoryStore memory;
    readonly SpeechMarkerEngine markers;
    readonly Action<Rule> saveRule;
    readonly Action<Rule> removeRule;

    SectionTab tab = SectionTab.Rules;
    RuleFilter filter = RuleFilter.All;
    Rule draft = new(new RuleTrigger.Instruction(), "");
    int markerConditionChoice; // 0 = none, 1 = filler+falseStart, 2 = fillers, 3 = falseStarts
    string markerAnchorText = "my head";
    bool loading;

    readonly TextBlock heading = new() { FontSize = 22, FontWeight = FontWeights.Bold, Foreground = Ink("#28303C"),
        VerticalAlignment = VerticalAlignment.Center };
    readonly List<Button> sectionButtons = new();
    readonly List<Button> filterButtons = new();
    readonly DockPanel rulesTab = new();
    readonly DockPanel memoryTab = new();
    readonly Border conflictBanner = new() { Background = Ink("#1AFF9500"), CornerRadius = new(8), Padding = new(8),
        Margin = new(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    readonly StackPanel ruleList = new();
    readonly StackPanel memoryList = new();
    readonly Dictionary<Guid, (CheckBox Toggle, Button Edit, Button Delete)> rows = new();
    readonly ComboBox whenBox = new() { MinWidth = 250 };
    readonly ComboBox scopeBox = new() { Width = 150 };
    readonly TextBox detailBox = new();
    readonly TextBlock detailHint = Hint();
    readonly Grid detailField = new();
    readonly ComboBox markerBox = new() { MinWidth = 220 };
    readonly TextBox anchorBox = new() { Width = 200 };
    readonly StackPanel markerRow = new() { Orientation = Orientation.Horizontal };
    readonly TextBlock soundNote = new() { Text = "Start Listening to detect this sound on your PC.",
        Foreground = Ink("#5C6573"), Margin = new(2, 8, 0, 0) };
    readonly TextBox taskBox = new() { TextWrapping = TextWrapping.Wrap, MinLines = 2, MaxLines = 4,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    readonly TextBlock taskHint = Hint();
    readonly TextBlock scopeNote = new() { FontSize = 12, Foreground = Ink("#5C6573"), VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap };
    readonly Button saveButton;
    readonly Button resetMemoryButton;

    public RulesView(
        RuleStore store,
        TaskMemoryStore? memory = null,
        SpeechMarkerEngine? markers = null,
        Action<Rule>? saveRule = null,
        Action<Rule>? removeRule = null)
    {
        this.store = store;
        this.memory = memory ?? store.Memory;
        this.markers = markers ?? store.Markers;
        this.saveRule = saveRule ?? (rule => store.Save(rule));
        this.removeRule = removeRule ?? (rule => store.Remove(rule.Id));

        Title = "Airglide Rules";
        Width = 640;
        Height = Math.Min(660, SystemParameters.WorkArea.Height - 60);
        MinWidth = 600;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Brushes.White;
        FontSize = 14;
        FontFamily = new("Segoe UI");
        Topmost = true;

        saveButton = Btn("Add Rule", SaveDraft);
        saveButton.Background = Ink("#15171C");
        saveButton.Foreground = Brushes.White;
        saveButton.Padding = new(14, 6, 14, 6);
        saveButton.IsDefault = true;
        resetMemoryButton = Btn("Reset Airglide’s memory", () =>
        {
            this.memory.ResetMemory();
            this.markers.ResetCounts();
        });
        resetMemoryButton.Foreground = Ink("#C62828");

        var page = new DockPanel { Margin = new(22) };
        var header = new DockPanel();
        var sections = Segmented(sectionTitles, sectionButtons, index => { tab = (SectionTab)index; Refresh(); }, "Section");
        DockPanel.SetDock(sections, Dock.Right);
        header.Children.Add(sections);
        header.Children.Add(heading);
        DockPanel.SetDock(header, Dock.Top);
        page.Children.Add(header);
        BuildRulesTab();
        BuildMemoryTab();
        var body = new Grid { Margin = new(0, 14, 0, 0) };
        body.Children.Add(rulesTab);
        body.Children.Add(memoryTab);
        page.Children.Add(body);
        Content = page;

        store.Changed += Refresh;
        // Memory and markers only change the memory list, so the rule rows and their focus stay.
        this.memory.Changed += RefreshMemory;
        this.markers.Changed += RefreshMemory;
        Closed += (_, _) =>
        {
            store.Changed -= Refresh;
            this.memory.Changed -= RefreshMemory;
            this.markers.Changed -= RefreshMemory;
        };
        Reset();
    }

    public IReadOnlyList<Rule> FilteredRules => store.Rules.Where(rule => filter switch
    {
        RuleFilter.Preferences => rule.Trigger is RuleTrigger.Instruction && !rule.IsSpeechMarker,
        RuleFilter.Triggers => rule.Trigger is not RuleTrigger.Instruction,
        RuleFilter.SpeechMarkers => rule.IsSpeechMarker,
        _ => true
    }).ToList();

    IReadOnlyList<RuleConflict> Conflicts => RuleConflictDetector.Detect(store.Rules);

    string Detail => draft.Trigger switch
    {
        RuleTrigger.Phrase phrase => phrase.Text,
        RuleTrigger.Application app => app.Name,
        _ => ""
    };

    bool CanSave
    {
        get
        {
            if (markerConditionChoice > 0) return true;
            if (draft.Task.Trim().Length == 0) return false;
            return draft.Trigger is not (RuleTrigger.Phrase or RuleTrigger.Application) || RuleTrigger.Normalized(Detail).Length > 0;
        }
    }

    string SaveTitle
    {
        get
        {
            if (store.Rules.Any(rule => rule.Id != draft.Id && rule.Trigger.Matches(draft.Trigger) &&
                    (draft.Trigger is not RuleTrigger.Instruction || rule.Task == draft.Task))) return "Replace Rule";
            return store.Rules.Any(rule => rule.Id == draft.Id) ? "Save Changes" : "Add Rule";
        }
    }

    void Reset()
    {
        draft = new Rule(new RuleTrigger.Instruction(), "");
        markerConditionChoice = 0;
        markerAnchorText = "my head";
        ShowDraft();
    }

    void LoadForEditing(Rule rule)
    {
        draft = rule;
        markerConditionChoice = rule.SpeechCondition switch
        {
            SpeechMarkerCondition.FillerOrFalseStart => 1,
            SpeechMarkerCondition.FillerWords => 2,
            SpeechMarkerCondition.FalseStarts => 3,
            _ => 0
        };
        markerAnchorText = rule.MarkerPlacement switch
        {
            MarkerPlacement.AboveSpeaker above => above.Speaker,
            MarkerPlacement.AboveTile above => above.Tile,
            MarkerPlacement.Custom custom => custom.Name,
            MarkerPlacement.TopOverlay => "top",
            _ => markerAnchorText
        };
        ShowDraft();
        taskBox.Focus();
    }

    void SaveDraft()
    {
        if (!CanSave) return;
        var toSave = draft;
        if (toSave.Trigger is RuleTrigger.Instruction && markerConditionChoice > 0)
        {
            SpeechMarkerCondition condition = markerConditionChoice switch
            {
                1 => new SpeechMarkerCondition.FillerOrFalseStart(),
                2 => new SpeechMarkerCondition.FillerWords(),
                _ => new SpeechMarkerCondition.FalseStarts()
            };
            string anchor = markerAnchorText.Trim();
            MarkerPlacement placement = anchor.Length == 0
                ? new MarkerPlacement.TopOverlay()
                : anchor.ToLowerInvariant().Contains("tile") ? new MarkerPlacement.AboveTile(anchor) : new MarkerPlacement.AboveSpeaker(anchor);
            toSave = toSave with { SpeechCondition = condition, MarkerPlacement = placement };
            if (toSave.Task.Trim().Length == 0)
                toSave = toSave with { Task = $"Mark {condition.Label.ToLowerInvariant()} ({placement.Label})" };
            if (SpeechMarkerRule.From(toSave) is SpeechMarkerRule markerRule) markers.AddRule(markerRule);
        }
        else toSave = toSave with { SpeechCondition = null, MarkerPlacement = null, Task = toSave.Task.Trim() };
        saveRule(toSave);
        Reset();
    }

    void SetEnabled(Rule rule, bool enabled)
    {
        if (draft.Id == rule.Id) draft = draft with { Enabled = enabled };
        markers.SetEnabled(enabled, rule.Id);
        saveRule(rule with { Enabled = enabled });
    }

    void Delete(Rule rule)
    {
        if (draft.Id == rule.Id) Reset();
        markers.Remove(rule.Id);
        removeRule(rule);
    }

    // Building the window

    void BuildRulesTab()
    {
        var top = new DockPanel();
        var add = Btn("+  New Rule", Reset);
        DockPanel.SetDock(add, Dock.Right);
        top.Children.Add(add);
        var filters = Segmented(filterTitles, filterButtons, index => { filter = (RuleFilter)index; Refresh(); }, "Filter");
        filters.HorizontalAlignment = HorizontalAlignment.Left;
        top.Children.Add(filters);
        DockPanel.SetDock(top, Dock.Top);
        rulesTab.Children.Add(top);
        DockPanel.SetDock(conflictBanner, Dock.Top);
        rulesTab.Children.Add(conflictBanner);

        var editor = new StackPanel { Margin = new(0, 12, 0, 0) };
        whenBox.ItemsSource = new[] { "Custom instruction (each request)", "I say or type", "I switch to an app" }
            .Concat(SoundCue.AllCases.Select(cue => $"I {cue.Name}")).ToArray();
        scopeBox.ItemsSource = new[] { "Durable", "This session" };
        markerBox.ItemsSource = new[] { "Standard preference", "Mark false starts & fillers", "Mark filler words", "Mark false starts" };
        foreach (var (control, name) in new (Control, string)[] { (whenBox, "When"), (scopeBox, "Scope"), (detailBox, "Trigger detail"),
                     (markerBox, "Speech marker"), (anchorBox, "Placement (e.g. Alex, left tile)"), (taskBox, "Rule") })
        {
            control.Padding = new(8, 6, 8, 6);
            control.BorderBrush = Ink("#D6DEE7");
            AutomationProperties.SetName(control, name);
        }
        var pickers = new DockPanel();
        var scope = Labeled("Scope", scopeBox);
        scope.Margin = new(12, 0, 0, 0);
        DockPanel.SetDock(scope, Dock.Right);
        pickers.Children.Add(scope);
        pickers.Children.Add(Labeled("When", whenBox, true));
        editor.Children.Add(pickers);

        detailField.Margin = new(0, 8, 0, 0);
        detailField.Children.Add(detailBox);
        detailField.Children.Add(detailHint);
        editor.Children.Add(detailField);
        markerRow.Margin = new(0, 8, 0, 0);
        markerRow.Children.Add(Labeled("Speech marker", markerBox));
        anchorBox.Margin = new(10, 0, 0, 0);
        anchorBox.ToolTip = "Placement (e.g. Alex, left tile)";
        markerRow.Children.Add(anchorBox);
        editor.Children.Add(markerRow);
        editor.Children.Add(soundNote);

        var taskField = new Grid { Margin = new(0, 8, 0, 0) };
        taskField.Children.Add(taskBox);
        taskField.Children.Add(taskHint);
        editor.Children.Add(taskField);

        var footer = new DockPanel { Margin = new(0, 10, 0, 0) };
        DockPanel.SetDock(saveButton, Dock.Right);
        footer.Children.Add(saveButton);
        footer.Children.Add(scopeNote);
        editor.Children.Add(footer);
        DockPanel.SetDock(editor, Dock.Bottom);
        rulesTab.Children.Add(editor);

        rulesTab.Children.Add(new Border { BorderBrush = Ink("#D6DEE7"), BorderThickness = new(1), CornerRadius = new(10),
            Margin = new(0, 10, 0, 0), Background = Ink("#F7F9FB"),
            Child = new ScrollViewer { Content = ruleList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(6) } });

        whenBox.SelectionChanged += (_, _) =>
        {
            if (loading) return;
            int index = whenBox.SelectedIndex;
            draft = draft with
            {
                Trigger = index switch
                {
                    1 => new RuleTrigger.Phrase(""),
                    2 => new RuleTrigger.Application(""),
                    >= 3 => new RuleTrigger.Sound(SoundCue.AllCases[index - 3]),
                    _ => new RuleTrigger.Instruction()
                }
            };
            if (draft.Trigger is not RuleTrigger.Instruction)
            {
                markerConditionChoice = 0;
                draft = draft with { SpeechCondition = null, MarkerPlacement = null };
            }
            ShowDraft();
        };
        scopeBox.SelectionChanged += (_, _) =>
        {
            if (loading) return;
            draft = draft with { Scope = scopeBox.SelectedIndex == 0 ? new RuleScope.Durable() : new RuleScope.Session() };
            UpdateEditor();
        };
        detailBox.TextChanged += (_, _) =>
        {
            if (loading) return;
            draft = draft with
            {
                Trigger = draft.Trigger is RuleTrigger.Phrase ? new RuleTrigger.Phrase(detailBox.Text) : new RuleTrigger.Application(detailBox.Text)
            };
            UpdateEditor();
        };
        markerBox.SelectionChanged += (_, _) =>
        {
            if (loading) return;
            markerConditionChoice = Math.Max(0, markerBox.SelectedIndex);
            UpdateEditor();
        };
        anchorBox.TextChanged += (_, _) => { if (!loading) markerAnchorText = anchorBox.Text; };
        taskBox.TextChanged += (_, _) =>
        {
            if (loading) return;
            draft = draft with { Task = taskBox.Text };
            UpdateEditor();
        };
    }

    void BuildMemoryTab()
    {
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Ink("#5C6573"),
            Text = "Retained task state (scores, drafts, and session context) stays separate from your durable preferences and clears on restart." };
        DockPanel.SetDock(note, Dock.Top);
        memoryTab.Children.Add(note);
        var footer = new DockPanel { Margin = new(0, 10, 0, 0) };
        DockPanel.SetDock(resetMemoryButton, Dock.Right);
        footer.Children.Add(resetMemoryButton);
        footer.Children.Add(new TextBlock { FontSize = 12, Foreground = Ink("#5C6573"), TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Text = "Durable preferences in Rules & Preferences are preserved when resetting memory." });
        DockPanel.SetDock(footer, Dock.Bottom);
        memoryTab.Children.Add(footer);
        memoryTab.Children.Add(new Border { BorderBrush = Ink("#D6DEE7"), BorderThickness = new(1), CornerRadius = new(10),
            Margin = new(0, 12, 0, 0), Background = Ink("#F7F9FB"),
            Child = new ScrollViewer { Content = memoryList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(6) } });
    }

    static TextBlock Hint() => new() { Foreground = Ink("#8A93A0"), IsHitTestVisible = false, Margin = new(11, 7, 8, 0),
        VerticalAlignment = VerticalAlignment.Top };

    static StackPanel Labeled(string label, Control control, bool stretch = false)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = label, Margin = new(2, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold, FontSize = 13, Foreground = Ink("#28303C") });
        row.Children.Add(control);
        if (stretch) row.HorizontalAlignment = HorizontalAlignment.Left;
        return row;
    }

    static Border Segmented(string[] titles, List<Button> buttons, Action<int> pick, string name)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        for (int i = 0; i < titles.Length; i++)
        {
            int index = i;
            var button = Btn(titles[i], () => pick(index));
            button.FontSize = 13;
            button.Margin = new(1);
            button.Padding = new(10, 4, 10, 4);
            buttons.Add(button);
            row.Children.Add(button);
        }
        var border = new Border { Background = Ink("#EFF2F6"), CornerRadius = new(8), Padding = new(2), Child = row,
            VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(border, name);
        return border;
    }

    static void Select(List<Button> buttons, int selected)
    {
        for (int i = 0; i < buttons.Count; i++)
        {
            buttons[i].Background = i == selected ? Brushes.White : Brushes.Transparent;
            buttons[i].Foreground = Ink(i == selected ? "#171A20" : "#5C6573");
            AutomationProperties.SetItemStatus(buttons[i], i == selected ? "Selected" : "");
        }
    }

    // Showing the current state

    void ShowDraft()
    {
        loading = true;
        whenBox.SelectedIndex = draft.Trigger switch
        {
            RuleTrigger.Phrase => 1,
            RuleTrigger.Application => 2,
            RuleTrigger.Sound sound => 3 + SoundCue.AllCases.ToList().IndexOf(sound.Cue),
            _ => 0
        };
        scopeBox.SelectedIndex = draft.Scope.IsPersistent ? 0 : 1;
        detailBox.Text = Detail;
        markerBox.SelectedIndex = markerConditionChoice;
        anchorBox.Text = markerAnchorText;
        taskBox.Text = draft.Task;
        loading = false;
        Refresh();
    }

    void UpdateEditor()
    {
        bool phrase = draft.Trigger is RuleTrigger.Phrase, app = draft.Trigger is RuleTrigger.Application;
        bool instruction = draft.Trigger is RuleTrigger.Instruction;
        detailField.Visibility = phrase || app ? Visibility.Visible : Visibility.Collapsed;
        detailHint.Text = phrase ? "Exact phrase, e.g. focus mode" : "App name or process name, e.g. Notepad";
        detailHint.Visibility = detailBox.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        markerRow.Visibility = instruction ? Visibility.Visible : Visibility.Collapsed;
        anchorBox.Visibility = markerConditionChoice > 0 ? Visibility.Visible : Visibility.Collapsed;
        soundNote.Visibility = draft.Trigger is RuleTrigger.Sound ? Visibility.Visible : Visibility.Collapsed;
        taskHint.Text = instruction ? "Use Outlook for email." : "What should Airglide do?";
        taskHint.Visibility = taskBox.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        scopeNote.Text = draft.Scope.IsPersistent
            ? "Saved across restarts."
            : "Active only until Airglide restarts or session rules are cleared.";
        saveButton.Content = SaveTitle;
        saveButton.IsEnabled = CanSave;
        saveButton.Foreground = CanSave ? Brushes.White : Ink("#8A93A0");
    }

    void Refresh()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(Refresh)); return; }
        heading.Text = sectionTitles[(int)tab];
        Select(sectionButtons, (int)tab);
        Select(filterButtons, (int)filter);
        rulesTab.Visibility = tab == SectionTab.Rules ? Visibility.Visible : Visibility.Collapsed;
        memoryTab.Visibility = tab == SectionTab.Memory ? Visibility.Visible : Visibility.Collapsed;
        saveButton.IsDefault = tab == SectionTab.Rules;
        ShowConflicts();
        ShowRules();
        ShowMemory();
        UpdateEditor();
    }

    void RefreshMemory()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(RefreshMemory)); return; }
        ShowMemory();
    }

    void ShowConflicts()
    {
        var conflicts = Conflicts;
        conflictBanner.Visibility = conflicts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (conflicts.Count == 0) { conflictBanner.Child = null; return; }
        var lines = new StackPanel();
        lines.Children.Add(new TextBlock { FontSize = 12, FontWeight = FontWeights.Bold, Foreground = Ink("#C76A00"),
            Text = $"⚠ {conflicts.Count} conflicting rule{(conflicts.Count == 1 ? "" : "s")} detected" });
        foreach (var conflict in conflicts.Take(2))
            lines.Children.Add(new TextBlock { FontSize = 12, Foreground = Ink("#5C6573"), Text = conflict.Reason,
                TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0) });
        conflictBanner.Child = lines;
    }

    /// One row of the rule list and the parts that change with its rule.
    sealed class RuleRow
    {
        public Rule Rule = null!;
        public bool Updating;
        public Border Frame = null!;
        public CheckBox Toggle = null!;
        public TextBlock Trigger = null!, Scope = null!, Placement = null!, Task = null!;
    }

    readonly Dictionary<Guid, RuleRow> ruleRows = new();
    FrameworkElement? emptyRules;

    // Rows are kept by rule, like the Mac's list, so a change elsewhere never takes keyboard focus away.
    void ShowRules()
    {
        var rules = FilteredRules;
        if (rules.Count == 0)
        {
            ruleList.Children.Clear();
            rows.Clear();
            ruleRows.Clear();
            emptyRules = Unavailable("No saved rules", "Add a custom instruction, shortcut, or speech marker below.");
            ruleList.Children.Add(emptyRules);
            return;
        }
        if (emptyRules != null) { ruleList.Children.Remove(emptyRules); emptyRules = null; }
        var wanted = rules.Select(rule => rule.Id).ToHashSet();
        foreach (var gone in ruleRows.Keys.Where(id => !wanted.Contains(id)).ToList())
        {
            ruleList.Children.Remove(ruleRows[gone].Frame);
            ruleRows.Remove(gone);
            rows.Remove(gone);
        }
        for (int index = 0; index < rules.Count; index++)
        {
            var rule = rules[index];
            if (!ruleRows.TryGetValue(rule.Id, out var row)) ruleRows[rule.Id] = row = NewRow(rule);
            Update(row, rule);
            int at = ruleList.Children.IndexOf(row.Frame);
            if (at == index) continue;
            if (at >= 0) ruleList.Children.RemoveAt(at);
            ruleList.Children.Insert(index, row.Frame);
        }
    }

    RuleRow NewRow(Rule rule)
    {
        var row = new RuleRow { Rule = rule };
        row.Toggle = new CheckBox { VerticalAlignment = VerticalAlignment.Center, Margin = new(4, 0, 12, 0), ToolTip = "Enabled" };
        AutomationProperties.SetName(row.Toggle, "Enabled");
        row.Toggle.Checked += (_, _) => { if (!row.Updating) SetEnabled(row.Rule, true); };
        row.Toggle.Unchecked += (_, _) => { if (!row.Updating) SetEnabled(row.Rule, false); };

        var caption = new StackPanel { Orientation = Orientation.Horizontal };
        row.Trigger = new TextBlock { FontSize = 12, Foreground = Ink("#5C6573"), VerticalAlignment = VerticalAlignment.Center };
        row.Scope = new TextBlock { FontSize = 11, Foreground = Ink("#28303C") };
        row.Placement = new TextBlock { FontSize = 11, Foreground = Ink("#5C6573"), VerticalAlignment = VerticalAlignment.Center };
        caption.Children.Add(row.Trigger);
        caption.Children.Add(new Border { Background = Ink("#E4E8EE"), CornerRadius = new(8), Padding = new(5, 1, 5, 1),
            Margin = new(6, 0, 6, 0), Child = row.Scope });
        caption.Children.Add(row.Placement);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(caption);
        row.Task = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxHeight = 40, TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new(0, 3, 0, 0), Foreground = Ink("#171A20") };
        text.Children.Add(row.Task);

        var edit = Btn("Edit", () => LoadForEditing(row.Rule));
        var delete = Glyph("\uE74D", () => Delete(row.Rule), "Delete rule");
        edit.VerticalAlignment = delete.VerticalAlignment = VerticalAlignment.Center;
        var line = new DockPanel { Margin = new(2, 4, 2, 4) };
        DockPanel.SetDock(row.Toggle, Dock.Left);
        DockPanel.SetDock(delete, Dock.Right);
        DockPanel.SetDock(edit, Dock.Right);
        line.Children.Add(row.Toggle);
        line.Children.Add(delete);
        line.Children.Add(edit);
        line.Children.Add(text);
        row.Frame = new Border { Background = Brushes.White, CornerRadius = new(8), Padding = new(6, 4, 4, 4),
            Margin = new(0, 0, 0, 4), Child = line, BorderThickness = new(1) };
        rows[rule.Id] = (row.Toggle, edit, delete);
        return row;
    }

    void Update(RuleRow row, Rule rule)
    {
        row.Rule = rule;
        row.Updating = true;
        try { if (row.Toggle.IsChecked != rule.Enabled) row.Toggle.IsChecked = rule.Enabled; }
        finally { row.Updating = false; }
        row.Trigger.Text = rule.IsSpeechMarker ? "Speech marker" : rule.Trigger.Label;
        row.Scope.Text = rule.Scope.Label;
        row.Placement.Text = rule.MarkerPlacement?.Label ?? "";
        row.Placement.Visibility = rule.MarkerPlacement == null ? Visibility.Collapsed : Visibility.Visible;
        row.Task.Text = rule.Task;
        row.Task.ToolTip = rule.Task;
        row.Task.Opacity = rule.Enabled ? 1 : .55;
        row.Frame.BorderBrush = Ink(draft.Id == rule.Id ? "#15171C" : "#E4E8EE");
    }

    void ShowMemory()
    {
        memoryList.Children.Clear();
        var active = markers.ActiveMarkers.Values.ToList();
        resetMemoryButton.IsEnabled = !(memory.IsEmpty && active.Count == 0);
        resetMemoryButton.Opacity = resetMemoryButton.IsEnabled ? 1 : .45;
        if (memory.IsEmpty && active.Count == 0)
        {
            memoryList.Children.Add(Unavailable("No retained session memory",
                "Scores, temporary drafts, and live markers for active tasks appear here."));
            return;
        }
        if (memory.Items.Count > 0)
        {
            memoryList.Children.Add(Section("Retained Task State"));
            foreach (var item in memory.Items)
                memoryList.Children.Add(Entry(item.Key, $"{item.Kind.Label} · Round {item.Round} · {item.TaskID}", item.Value, false));
        }
        if (active.Count > 0)
        {
            memoryList.Children.Add(Section("Active Speech Markers"));
            foreach (var hit in active)
                memoryList.Children.Add(Entry(hit.BadgeText, hit.Placement.Label, $"×{hit.Count}", true));
        }
    }

    static TextBlock Section(string title) => new() { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold,
        Foreground = Ink("#5C6573"), Margin = new(6, 8, 6, 6) };

    static Border Entry(string title, string caption, string value, bool bold)
    {
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = title, FontWeight = bold ? FontWeights.Bold : FontWeights.Medium, Foreground = Ink("#171A20"),
            TextWrapping = TextWrapping.Wrap });
        text.Children.Add(new TextBlock { Text = caption, FontSize = 12, Foreground = Ink("#5C6573"), Margin = new(0, 2, 0, 0) });
        var trailing = new TextBlock { Text = value, Foreground = Ink("#5C6573"), VerticalAlignment = VerticalAlignment.Center,
            Margin = new(12, 0, 4, 0), MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = value };
        var row = new DockPanel();
        DockPanel.SetDock(trailing, Dock.Right);
        row.Children.Add(trailing);
        row.Children.Add(text);
        return new Border { Background = Brushes.White, CornerRadius = new(8), Padding = new(10, 6, 8, 6), Margin = new(0, 0, 0, 4),
            Child = row, BorderBrush = Ink("#E4E8EE"), BorderThickness = new(1) };
    }

    static StackPanel Unavailable(string title, string description)
    {
        var panel = new StackPanel { Margin = new(20, 48, 20, 48), HorizontalAlignment = HorizontalAlignment.Center };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = Ink("#28303C"),
            HorizontalAlignment = HorizontalAlignment.Center });
        panel.Children.Add(new TextBlock { Text = description, Foreground = Ink("#5C6573"), Margin = new(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center });
        return panel;
    }
}

#if DEBUG
partial class RulesView
{
    static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    IEnumerable<string> ShownText(DependencyObject? root = null)
    {
        root ??= (DependencyObject)Content;
        if (root is TextBlock { IsVisible: true } block) yield return block.Text;
        foreach (object child in LogicalTreeHelper.GetChildren(root))
            if (child is DependencyObject node)
                foreach (string text in ShownText(node)) yield return text;
    }

    bool Shows(string text)
    {
        // A section that was hidden joins the visible tree at its first layout.
        UpdateLayout();
        return ShownText().Any(shown => shown.Contains(text));
    }

    // Saves a picture of the window's content beside the check report, so the look can be reviewed.
    void Snapshot(string name)
    {
        UpdateLayout();
        var content = (FrameworkElement)Content;
        const double scale = 2;
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            var area = new Rect(0, 0, content.ActualWidth, content.ActualHeight);
            context.DrawRectangle(Background, null, area);
            context.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None }, null, area);
        }
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth * scale),
            (int)Math.Ceiling(content.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        string folder = Path.Combine(Path.GetDirectoryName(Program.Option("--test")) is { Length: > 0 } beside ? beside : ".", "artifacts");
        Directory.CreateDirectory(folder);
        using var file = File.Create(Path.Combine(folder, name));
        encoder.Save(file);
    }

    [Check]
    static async Task RulesSaveThroughTheViewAndSurviveAReload()
    {
        string file = Path.Combine(AppPaths.Data, "rules-check-" + Guid.NewGuid().ToString("N") + ".json");
        var store = new RuleStore(new UserDefaults(file));
        var saved = new List<string>();
        var view = new RulesView(store, saveRule: rule => saved.Add(store.Save(rule).Summary));
        RulesView? reopened = null;
        try
        {
            view.Show();
            await Task.Delay(200);
            Checks.Check(view.Title == "Airglide Rules" && view.Shows("No saved rules") && !view.saveButton.IsEnabled &&
                (string)view.saveButton.Content == "Add Rule", "The rules window opens empty and cannot save an empty rule");

            view.taskBox.Text = "Use Outlook for email.";
            Checks.Check(view.saveButton.IsEnabled && view.Shows("Saved across restarts."), "Typing an instruction enables Add Rule");
            Click(view.saveButton);
            var preference = store.Rules.Single();
            Checks.Check(preference.Task == "Use Outlook for email." && preference.Scope is RuleScope.Durable &&
                view.rows.ContainsKey(preference.Id) && view.taskBox.Text == "" && saved.Count == 1,
                "Add Rule saves a durable preference and clears the editor");

            view.whenBox.SelectedIndex = 1;
            view.taskBox.Text = "Open Notepad";
            Checks.Check(view.detailField.IsVisible && !view.saveButton.IsEnabled, "A phrase rule needs its phrase before it can be saved");
            view.detailBox.Text = "focus mode";
            Click(view.saveButton);
            var phrase = store.Rules.Single(rule => rule.Trigger is RuleTrigger.Phrase);
            Checks.Check(phrase.Trigger.Matches(new RuleTrigger.Phrase("Focus mode!")) && phrase.Task == "Open Notepad" &&
                view.Shows("Say “focus mode”"), "A phrase trigger is saved and listed with its trigger");

            view.whenBox.SelectedIndex = 3;
            Checks.Check(view.soundNote.IsVisible && !view.markerRow.IsVisible, "A sound trigger explains that listening must be on");
            view.whenBox.SelectedIndex = 0;
            view.scopeBox.SelectedIndex = 1;
            view.taskBox.Text = "Keep answers brief for this demo";
            Checks.Check(view.Shows("Active only until Airglide restarts or session rules are cleared."), "A session rule says how long it lasts");
            Click(view.saveButton);
            Checks.Check(store.SessionRules.Count == 1 && view.Shows("This session"), "A session rule is saved for this session only");

            view.taskBox.Text = "Use Gmail for email.";
            Click(view.saveButton);
            var rival = store.Rules.Single(rule => rule.Task == "Use Gmail for email.");
            Checks.Check(view.conflictBanner.IsVisible && view.Shows("1 conflicting rule detected") &&
                view.Shows("“Gmail” overrides “Outlook” for email."), "Contradictory preferences are shown as a conflict");
            view.rows[phrase.Id].Toggle.IsChecked = false;
            await Task.Delay(50);
            view.Snapshot("rules-window-list.png");
            view.rows[phrase.Id].Toggle.IsChecked = true;
            Click(view.rows[rival.Id].Delete);
            Checks.Check(!view.conflictBanner.IsVisible && store.Rules.All(rule => rule.Id != rival.Id) && !view.rows.ContainsKey(rival.Id),
                "Deleting a rule removes it and clears the conflict");

            var paused = view.rows[preference.Id].Toggle;
            view.Activate();
            paused.Focus();
            paused.IsChecked = false;
            Checks.Check(!store.Rules.Single(rule => rule.Id == preference.Id).Enabled &&
                !store.ModelRequest("Draft an email").Contains("Use Outlook for email.") &&
                view.rows[preference.Id].Toggle.IsChecked == false, "Pausing a rule in the list keeps it saved but out of requests");
            Checks.Check(ReferenceEquals(view.rows[preference.Id].Toggle, paused) && (!view.IsActive || paused.IsKeyboardFocused),
                "The row keeps its place and the keyboard focus after its rule changes");

            Click(view.rows[phrase.Id].Edit);
            Checks.Check(view.taskBox.Text == "Open Notepad" && view.detailBox.Text == "focus mode" && view.whenBox.SelectedIndex == 1 &&
                (string)view.saveButton.Content == "Save Changes", "Edit loads a rule into the editor");
            await Task.Delay(50);
            view.Snapshot("rules-window-editor.png");
            view.taskBox.Text = "Open Calculator";
            Click(view.saveButton);
            Checks.Check(store.Rules.Single(rule => rule.Id == phrase.Id).Task == "Open Calculator" && store.Rules.Count == 3,
                "Save Changes edits the rule in place");

            view.markerBox.SelectedIndex = 1;
            Checks.Check(view.anchorBox.IsVisible && view.saveButton.IsEnabled, "A speech marker can be saved without its own text");
            view.anchorBox.Text = "Alex";
            Click(view.saveButton);
            var marker = store.Rules.Single(rule => rule.IsSpeechMarker);
            Checks.Check(marker.Task == "Mark false starts or filler words (Above Alex)" && store.Markers.Rules.Any(rule => rule.Id == marker.Id),
                "A speech marker rule starts marking live speech");
            Click(view.filterButtons[(int)RuleFilter.SpeechMarkers]);
            Checks.Check(view.rows.Count == 1 && view.rows.ContainsKey(marker.Id) && view.Shows("Above Alex"), "The filter narrows the list to speech markers");
            Click(view.filterButtons[(int)RuleFilter.All]);

            store.Markers.Evaluate(new SpeechUtterance("Um, I was— I mean, um, let's check the layout"));
            store.Memory.SetScore("Player 1", 2);
            Click(view.sectionButtons[(int)SectionTab.Memory]);
            Checks.Check(view.Shows("Um ×2 · false start") && view.memoryTab.IsVisible && !view.rulesTab.IsVisible &&
                view.Shows("Score · Round 1 · default") && view.resetMemoryButton.IsEnabled, "Memory lists task state and live speech markers");
            view.Snapshot("rules-window-memory.png");
            Click(view.resetMemoryButton);
            Checks.Check(store.Memory.IsEmpty && store.Markers.ActiveMarkers.Count == 0 && view.Shows("No retained session memory") &&
                store.DurableRules.Count == 3, "Resetting memory keeps durable rules");
            Click(view.rows[marker.Id].Delete);
            Checks.Check(store.Markers.Rules.Count == 0 && store.Rules.Count == 3, "Deleting a speech marker stops it");
            view.Close();

            var reloaded = new RuleStore(new UserDefaults(file));
            reopened = new RulesView(reloaded);
            reopened.Show();
            await Task.Delay(150);
            var kept = reloaded.Rules.ToDictionary(rule => rule.Id);
            Checks.Check(reloaded.Rules.Count == 2 && reloaded.SessionRules.Count == 0 && reopened.rows.Count == 2 &&
                kept[preference.Id] is { Enabled: false, Task: "Use Outlook for email." } &&
                kept[phrase.Id] is { Enabled: true, Task: "Open Calculator" } &&
                reopened.rows[preference.Id].Toggle.IsChecked == false && reopened.Shows("Open Calculator") &&
                !reopened.Shows("Keep answers brief for this demo"),
                "Saved, paused and edited rules survive a reload, and session rules do not");
            reopened.rows[preference.Id].Toggle.IsChecked = true;
            Click(reopened.rows[phrase.Id].Delete);
            Checks.Check(new RuleStore(new UserDefaults(file)).Rules is [{ Enabled: true, Task: "Use Outlook for email." }],
                "Resuming and deleting after a reload are saved too");
        }
        finally
        {
            view.Close();
            reopened?.Close();
            try { File.Delete(file); } catch (IOException) { }
        }
    }
}
#endif
