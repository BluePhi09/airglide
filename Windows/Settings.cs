using System.Windows.Automation;
using System.Windows.Threading;

namespace Airglide;

// The Settings window: saved models on the left and one model on the right. Voice has its own page.
// A model is set up by entering a key and letting discovery fill in the rest. The fields stay
// editable for custom and local endpoints and for anything a provider does not list.
sealed class Settings : Window
{
    public static bool NeedsModelSetup(Preferences library) => ProfileSetupModel.NeedsModelSetup(library);

    readonly Preferences prefs;
    readonly UserDefaults defaults;
    readonly Action<Preferences?>? close;
    readonly ProfileSetupModel model;
    readonly PermissionsCoordinator permissions;
    readonly StackPanel fields = new();
    readonly StackPanel sidebar = new();
    readonly DockPanel footer = new() { LastChildFill = true, Margin = new(26,10,26,14) };
    readonly DispatcherTimer discoverSoon = new() { Interval = TimeSpan.FromMilliseconds(750) };
    bool syncing, reported;

    // The parts of the model page that keep their text while everything around them is redrawn.
    readonly TextBlock heading = new(), subheading = new(), keyLabel = new(), keyStatus = new(), failure = new();
    readonly TextBox name = new(), endpoint = new(), modelID = new(), authHeader = new(), template = new(), responsePath = new();
    readonly ComboBox kind = new();
    readonly PasswordBox key = new();
    readonly CheckBox removeKey = new() { Content = "Remove saved key", Margin = new(0,8,0,0) };
    readonly CheckBox bearer = new() { Content = "Prefix key with Bearer", Margin = new(0,8,0,0) };
    readonly StackPanel discoveryPanel = new(), adapterPanel = new(), capabilitiesPanel = new(), testPanel = new();
    readonly Button delete, skip;

    public bool ModelChanged {get;private set;}
    public ProfileSetupModel Model => model;
    /// Asks before a model and its key are deleted. Checks answer for the person.
    public Func<bool> ConfirmDelete { get; set; } = () =>
        MessageBox.Show("Delete this model and its saved API key?","Airglide",MessageBoxButton.OKCancel,MessageBoxImage.Warning) == MessageBoxResult.OK;

    /// `close` receives the saved library, or nothing when the window closes without a change to the models.
    public Settings(Preferences prefs, Voice voice, bool audio, Profile? launchSettings = null, Action<Preferences?>? close = null,
        ProfileSetupModel? model = null, PermissionsCoordinator? permissions = null, UserDefaults? defaults = null)
    {
        this.prefs=prefs;
        this.close=close;
        this.defaults=defaults ?? UserDefaults.Standard;
        this.model=model ?? new ProfileSetupModel(prefs,launchSettings);
        this.permissions=permissions ?? new PermissionsCoordinator(defaults:this.defaults);
        Title="Airglide Settings";
        Width=812;
        Height=Math.Min(675,SystemParameters.WorkArea.Height-60);
        MinWidth=670;
        MinHeight=420;
        WindowStartupLocation=WindowStartupLocation.CenterScreen;
        Background=Brushes.White;
        FontSize=14;
        Topmost=true;
        var grid = new DockPanel();
        var rail = new Border { Background=Ink("#EFF2F6"), Width=217, Padding=new(14),
            Child=new ScrollViewer { Content=sidebar,VerticalScrollBarVisibility=ScrollBarVisibility.Auto } };
        DockPanel.SetDock(rail,Dock.Left);
        grid.Children.Add(rail);
        DockPanel.SetDock(footer,Dock.Bottom);
        grid.Children.Add(footer);
        grid.Children.Add(new ScrollViewer { Content=fields, Padding=new(26,18,26,18),
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto });
        Content=grid;

        delete=Btn("",Delete,"Delete model");
        delete.FontFamily=new("Segoe MDL2 Assets");
        AutomationProperties.SetName(delete,"Delete model");
        skip=Btn("Skip for now",Cancel,"Keep the compact mark accessible in Offline preview mode.");
        BuildFooter();
        Wire();

        Activated += (_,_) => this.permissions.Refresh();
        Action refreshed = () => this.permissions.Refresh();
        LivePermissionClient.Updated += refreshed;
        Closed += (_,_) => LivePermissionClient.Updated -= refreshed;
        this.model.Changed += Refresh;
        this.permissions.Changed += Refresh;
        discoverSoon.Tick += (_,_) =>
        {
            discoverSoon.Stop();
            if (this.model.Key.Length != 0 && this.model.Discovery is DiscoveryState.Idle) this.model.StartDiscovery();
        };
        Closed += (_,_) =>
        {
            discoverSoon.Stop();
            this.model.Changed -= Refresh;
            this.permissions.Changed -= Refresh;
            this.model.CancelAsyncWork();
            Report(null);
        };
        ModelPage();
        if (audio) Dispatcher.BeginInvoke(() => OpenVoice());
    }

    /// Opens the voice page. The app sets it to the speech output's own preferences.
    public Action OpenVoice = () => { };

    void Report(Preferences? updated)
    {
        if (reported) return;
        reported = true;
        close?.Invoke(updated);
    }

    // Shared building blocks

    void Label(string text,int size=13)
    {
        fields.Children.Add(new TextBlock {Text=text,FontSize=size,Margin=new(2,10,2,6),TextWrapping=TextWrapping.Wrap,
            FontWeight=size>16?FontWeights.Bold:FontWeights.SemiBold,Foreground=Ink("#28303C")});
    }
    T Field<T>(string label,T control) where T:Control
    {
        if (label!="") Label(label);
        control.Padding=new(8,6,8,6);
        control.BorderBrush=Ink("#D6DEE7");
        fields.Children.Add(control);
        return control;
    }
    static void Try(Action action)
    {
        try { action(); } catch (Exception e) { MessageBox.Show(e.Message,"Airglide"); }
    }
    void Actions(Action save,Action? remove=null)
    {
        var confirm = Btn("Save and use",()=>Try(save));
        confirm.Background=Ink("#15171C"); confirm.Foreground=Brushes.White;
        var row = Row(Btn("Cancel",Close),confirm);
        if (remove!=null) row.Children.Insert(0,Btn("Delete",()=>Try(remove)));
        row.Margin=new(0,18,0,0);
        row.HorizontalAlignment=HorizontalAlignment.Right;
        fields.Children.Add(row);
    }

    static TextBlock Words(string text,double size=13,string color="#5C6573",FontWeight? weight=null) =>
        new() { Text=text,FontSize=size,Foreground=Ink(color),FontWeight=weight ?? FontWeights.Normal,
            TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center,Margin=new(0,3,0,3) };

    static Button Push(string text,Action action,string? tip=null)
    {
        var button=Btn(text,action,tip);
        button.BorderThickness=new(1);
        button.BorderBrush=Ink("#C9D1DB");
        button.Padding=new(12,5,12,5);
        button.Margin=new(0,0,8,0);
        AutomationProperties.SetName(button,text);
        return button;
    }

    static StackPanel Line(params UIElement[] items)
    {
        var row=Row(items);
        row.HorizontalAlignment=HorizontalAlignment.Left;
        row.Margin=new(0,4,0,4);
        return row;
    }

    static TextBlock Badge(string title,bool enabled) =>
        Words((enabled?"✓ ":"– ")+title+"   ",12,enabled?"#1B7F3B":"#5C6573",FontWeights.SemiBold);

    /// A titled group of settings. The caller fills the panel it returns.
    StackPanel Section(string title,StackPanel? content=null)
    {
        content ??= new StackPanel();
        var card=new StackPanel();
        card.Children.Add(Words(title,13,"#28303C",FontWeights.SemiBold));
        card.Children.Add(content);
        fields.Children.Add(new Border { Child=card,BorderBrush=Ink("#E3E8EE"),BorderThickness=new(1),CornerRadius=new(10),
            Padding=new(14,8,14,12),Margin=new(0,10,0,0) });
        return content;
    }

    static T Labeled<T>(StackPanel parent,string label,T control) where T:Control
    {
        if (label!="") parent.Children.Add(Words(label,13,"#28303C"));
        control.Padding=new(8,6,8,6);
        control.BorderBrush=Ink("#D6DEE7");
        AutomationProperties.SetName(control,label.Split(" · ")[0]);
        parent.Children.Add(control);
        return control;
    }

    // Sidebar

    void DrawSidebar()
    {
        sidebar.Children.Clear();
        sidebar.Children.Add(Row(new Mark(35),new TextBlock {Text="Models",FontSize=21,FontWeight=FontWeights.SemiBold,Margin=new(8)}));
        sidebar.Children.Add(new Separator {Margin=new(0,12,0,8)});
        Button Entry(string title,string caption,bool current,Action action)
        {
            var text=new StackPanel();
            text.Children.Add(new TextBlock { Text=title,FontWeight=FontWeights.Medium,TextTrimming=TextTrimming.CharacterEllipsis });
            if (caption!="") text.Children.Add(new TextBlock { Text=caption,FontSize=12,Foreground=Ink("#5C6573"),
                TextTrimming=TextTrimming.CharacterEllipsis });
            var button=Btn("",action);
            button.Content=text;
            button.HorizontalContentAlignment=HorizontalAlignment.Left;
            button.Padding=new(10,7,10,7);
            button.FontWeight=FontWeights.Normal;
            if (current) button.Background=Ink("#26306BFF");
            AutomationProperties.SetName(button,title);
            return button;
        }
        foreach (var p in model.Library.Profiles)
        {
            var saved=p;
            sidebar.Children.Add(Entry((model.Library.Selected==p.Id?"✓ ":"")+p.Title,p.Kind,model.Draft.Id==p.Id,()=>
            {
                model.SelectProfile(saved);
                ModelPage();
            }));
        }
        sidebar.Children.Add(Entry("+  Add Model","",model.Original==null,()=>
        {
            model.BeginNewProfile();
            ModelPage();
        }));
        sidebar.Children.Add(new Separator {Margin=new(0,12,0,12)});
        sidebar.Children.Add(Entry("Voice","",false,()=>OpenVoice()));
    }

    // Model page

    void BuildFooter()
    {
        failure.Foreground=Ink("#C62828");
        failure.TextWrapping=TextWrapping.Wrap;
        failure.VerticalAlignment=VerticalAlignment.Center;
        AutomationProperties.SetName(failure,"Model error");
        var save=Btn("Save and Use",Save);
        save.Background=Ink("#15171C"); save.Foreground=Brushes.White; save.Padding=new(14,6,14,6);
        save.IsDefault=true;
        var cancel=Btn("Cancel",Cancel);
        cancel.IsCancel=true;
        foreach (var button in new[]{skip,cancel,save}) AutomationProperties.SetName(button,(string)button.Content);
        var buttons=Row(skip,cancel,save);
        DockPanel.SetDock(buttons,Dock.Right);
        footer.Children.Add(buttons);
        footer.Children.Add(failure);
    }

    void Edit(Func<Profile,Profile> change)
    {
        if (syncing) return;
        model.Draft=change(model.Draft);
    }

    void Wire()
    {
        kind.ItemsSource=Profile.Kinds.Where(k=>k!=Profile.Demo).ToArray();
        // The stored kind stays the item; the picker shows the name the Mac uses.
        var label=new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty,new System.Windows.Data.Binding { Converter=new KindName() });
        kind.ItemTemplate=new DataTemplate { VisualTree=label };
        name.TextChanged+=(_,_)=>Edit(d=>d with {Name=name.Text});
        kind.SelectionChanged+=(_,_)=>{ if (!syncing && kind.SelectedItem is string provider) model.SelectProvider(provider); };
        endpoint.TextChanged+=(_,_)=>
        {
            if (syncing) return;
            model.Draft=model.Draft with {Endpoint=endpoint.Text};
            model.EndpointChanged();
        };
        key.PasswordChanged+=(_,_)=>
        {
            if (syncing) return;
            model.Key=key.Password;
            model.CredentialsChanged();
            // Discovery starts by itself once the key has stopped changing.
            discoverSoon.Stop();
            if (model.Key.Length!=0) discoverSoon.Start();
        };
        removeKey.Click+=(_,_)=>model.Remove=removeKey.IsChecked==true;
        modelID.TextChanged+=(_,_)=>Edit(d=>d with {Model=modelID.Text});
        authHeader.TextChanged+=(_,_)=>Edit(d=>d with {AuthHeader=authHeader.Text});
        bearer.Click+=(_,_)=>Edit(d=>d with {Bearer=bearer.IsChecked==true});
        template.TextChanged+=(_,_)=>Edit(d=>d with {Template=template.Text});
        responsePath.TextChanged+=(_,_)=>Edit(d=>d with {ResponsePath=responsePath.Text});
        template.AcceptsReturn=true;
        template.TextWrapping=TextWrapping.Wrap;
        template.FontFamily=new("Consolas");
        template.MinHeight=76;
    }

    void ModelPage()
    {
        fields.Children.Clear();
        footer.Visibility=Visibility.Visible;
        heading.FontSize=22; heading.FontWeight=FontWeights.Bold; heading.Foreground=Ink("#28303C");
        subheading.Foreground=Ink("#5C6573"); subheading.TextWrapping=TextWrapping.Wrap;
        var titles=new StackPanel();
        Detach(heading);
        Detach(subheading);
        titles.Children.Add(heading);
        titles.Children.Add(subheading);
        var top=new DockPanel { LastChildFill=true };
        Detach(delete);
        DockPanel.SetDock(delete,Dock.Right);
        top.Children.Add(delete);
        top.Children.Add(titles);
        fields.Children.Add(top);

        foreach (var kept in new FrameworkElement[]{name,kind,endpoint,keyLabel,key,removeKey,keyStatus,discoveryPanel,modelID,
            authHeader,bearer,template,responsePath,adapterPanel,capabilitiesPanel,testPanel}) Detach(kept);

        var connection=Section("Provider and key");
        Labeled(connection,"Display name · optional",name);
        Labeled(connection,"Provider",kind);
        Labeled(connection,"POST endpoint",endpoint);
        keyLabel.Foreground=Ink("#28303C"); keyLabel.Margin=new(0,3,0,3);
        connection.Children.Add(keyLabel);
        Labeled(connection,"",key);
        AutomationProperties.SetName(key,"API key");
        connection.Children.Add(removeKey);
        keyStatus.Foreground=Ink("#5C6573"); keyStatus.Margin=new(0,8,0,0); keyStatus.TextWrapping=TextWrapping.Wrap;
        AutomationProperties.SetName(keyStatus,"Key status");
        connection.Children.Add(keyStatus);

        var discovery=Section("Model and tool discovery");
        discovery.Children.Add(discoveryPanel);
        Labeled(discovery,"Model ID · from your provider",modelID);

        adapterPanel.Children.Clear();
        Labeled(adapterPanel,"Authentication header",authHeader);
        adapterPanel.Children.Add(bearer);
        Labeled(adapterPanel,"Request body · use $prompt, $model, $jpeg or $dataURL as JSON string values.",template);
        Labeled(adapterPanel,"Response path · blank for root or e.g. results.0.text",responsePath);
        var adapter=Section("JSON adapter",adapterPanel);
        adapterPanel.Tag=((FrameworkElement)adapter.Parent).Parent;

        Section("Capabilities and permissions",capabilitiesPanel);
        Section("Connection check",testPanel);
        Refresh();
    }

    static void Detach(FrameworkElement element)
    {
        if (element.Parent is Panel panel) panel.Children.Remove(element);
    }

    void Put(TextBox box,string text) { if (box.Text!=text) box.Text=text; }

    /// Brings every part of the window in line with the model.
    void Refresh()
    {
        if (syncing) return;
        syncing=true;
        try
        {
            DrawSidebar();
            var draft=model.Draft;
            bool original=model.Original!=null, fresh=model.IsFreshInstall;
            heading.Text=original?"Edit model":fresh?"Set up your first model":"Add model";
            subheading.Text=fresh?"Enter a provider key, discover compatible models, then save and test.":"";
            subheading.Visibility=fresh?Visibility.Visible:Visibility.Collapsed;
            delete.Visibility=original?Visibility.Visible:Visibility.Collapsed;
            skip.Visibility=fresh?Visibility.Visible:Visibility.Collapsed;

            Put(name,draft.Name);
            if (!Equals(kind.SelectedItem,draft.Kind)) kind.SelectedItem=draft.Kind;
            Put(endpoint,draft.Endpoint);
            if (key.Password!=model.Key) key.Password=model.Key;
            bool stored=model.KeepsAccount && model.HasStoredKey;
            keyLabel.Text="API key · "+(stored?"blank keeps saved key":"optional for local models");
            key.IsEnabled=!model.Remove;
            removeKey.Visibility=stored?Visibility.Visible:Visibility.Collapsed;
            removeKey.IsChecked=model.Remove;
            keyStatus.Text="🔒  "+model.KeyStatusLabel;
            Put(modelID,draft.Model);
            Put(authHeader,draft.AuthHeader);
            bearer.IsChecked=draft.Bearer;
            Put(template,draft.Template);
            Put(responsePath,draft.ResponsePath);
            if (adapterPanel.Tag is UIElement card)
                card.Visibility=draft.Kind==Profile.Custom?Visibility.Visible:Visibility.Collapsed;

            DrawDiscovery();
            DrawCapabilities();
            DrawTest();
            failure.Text=model.Error;
        }
        finally { syncing=false; }
    }

    void DrawDiscovery()
    {
        var panel=discoveryPanel;
        panel.Children.Clear();
        var candidates=model.DiscoveredCandidates;
        if (model.Discovery is DiscoveryState.Discovering)
            panel.Children.Add(Line(Words("Discovering available models and tools…"),Push("Cancel",()=>model.CancelDiscovery())));
        else
        {
            var row=Line(Push("Discover models",model.StartDiscovery));
            if (candidates.Count!=0) row.Children.Add(Words($"{candidates.Count} found",12));
            panel.Children.Add(row);
        }

        switch (model.Discovery)
        {
            case DiscoveryState.Idle:
                if (model.Draft.Discovery is { } saved) panel.Children.Add(SavedDiscoverySummary(saved));
                break;
            case DiscoveryState.Cancelled:
                panel.Children.Add(Words("Discovery cancelled. Enter a Model ID manually or retry."));
                break;
            case DiscoveryState.Failed failed:
                var message=Words(failed.Message,13,"#C62828");
                AutomationProperties.SetName(message,"Discovery error");
                panel.Children.Add(message);
                foreach (string gap in failed.Gaps) panel.Children.Add(Words("• "+gap,12));
                var retry=Line();
                if (failed.Retryable) retry.Children.Add(Push("Retry discovery",model.StartDiscovery));
                retry.Children.Add(Words("Enter a Model ID manually below if needed.",12));
                panel.Children.Add(retry);
                break;
            case DiscoveryState.Loaded loaded:
                DrawCatalog(panel,loaded.Catalog);
                break;
        }
    }

    void DrawCatalog(StackPanel panel,ModelCatalog catalog)
    {
        var draft=model.Draft;
        if (model.UnlistedModelID is string unlisted)
            panel.Children.Add(Words($"⚠  “{unlisted}” wasn’t listed. Choose a discovered model or use Test request to check this ID.",13,"#B26A00"));
        if (catalog.Summary!="") panel.Children.Add(Words(catalog.Summary));
        if (catalog.Recommendation is { } recommendation)
        {
            var text=new StackPanel();
            text.Children.Add(Words("✦  Recommended: "+recommendation.ModelID,13,"#28303C",FontWeights.Medium));
            text.Children.Add(Words(recommendation.Reason,12));
            // The gaps say what this choice cannot do, before it is taken.
            foreach (string gap in recommendation.Gaps) text.Children.Add(Words("• "+gap,12,"#B26A00"));
            var row=new DockPanel { LastChildFill=true,Margin=new(0,4,0,4) };
            if (draft.Model!=recommendation.ModelID || recommendation.ScreenContext!=draft.UsesScreen ||
                recommendation.AllowActions!=draft.AllowActions)
            {
                var use=Push(recommendation.AllowActions?"Use with screen and actions":
                    recommendation.ScreenContext?"Use with screen":"Use text only",()=>model.ApplyRecommendation(recommendation));
                use.VerticalAlignment=VerticalAlignment.Top;
                DockPanel.SetDock(use,Dock.Right);
                row.Children.Add(use);
            }
            row.Children.Add(text);
            panel.Children.Add(row);
        }
        if (catalog.Candidates.Count!=0)
        {
            var picker=new ComboBox { Padding=new(8,6,8,6),BorderBrush=Ink("#D6DEE7") };
            AutomationProperties.SetName(picker,"Discovered model");
            if (model.SelectedCandidate==null)
                picker.Items.Add(new ComboBoxItem { Content=draft.Model==""?"Choose a model":draft.Model+" (unlisted)",Tag=draft.Model });
            foreach (var candidate in catalog.Candidates)
                picker.Items.Add(new ComboBoxItem { Tag=candidate.Id,
                    Content=catalog.Recommendation?.ModelID==candidate.Id?candidate.DisplayName+" (Recommended)":candidate.DisplayName });
            picker.SelectedItem=picker.Items.Cast<ComboBoxItem>().FirstOrDefault(item=>(string)item.Tag==draft.Model);
            picker.SelectionChanged+=(_,_)=>
            {
                if (syncing || picker.SelectedItem is not ComboBoxItem { Tag: string id }) return;
                if (catalog.Candidate(id) is { } candidate) model.SelectCandidate(candidate);
                else model.Draft=model.Draft with {Model=id};
            };
            panel.Children.Add(Words("Discovered model",13,"#28303C"));
            panel.Children.Add(picker);
            if (model.SelectedCandidate is { } chosen)
            {
                var badges=Line(Badge("Vision",chosen.Capabilities.Vision.IsSupported),
                    Badge("Tools",chosen.Capabilities.Tools.IsSupported),
                    Badge("Actions",chosen.Capabilities.DesktopActions.IsSupported),
                    Words(CapabilityProvenances.RawValue(chosen.Provenance),12));
                if (chosen.Capabilities.Pace.Recommended!=ModelPace.Unavailable)
                    badges.Children.Add(Words(" · "+ModelPaces.RawValue(chosen.Capabilities.Pace.Recommended),12));
                panel.Children.Add(badges);
                foreach (string note in chosen.Notes) panel.Children.Add(Words("• "+note,12));
            }
        }
        if (catalog.Tools.Count!=0)
        {
            panel.Children.Add(Words("Account tools",12,"#5C6573",FontWeights.SemiBold));
            foreach (var tool in catalog.Tools)
                panel.Children.Add(Words((tool.Available?"✓ ":"– ")+tool.Title+" — "+tool.Detail,12,tool.Available?"#28303C":"#5C6573"));
        }
        foreach (string gap in catalog.Gaps) panel.Children.Add(Words("• "+gap,12,"#B26A00"));
    }

    static UIElement SavedDiscoverySummary(ProfileDiscoverySnapshot saved)
    {
        var panel=new StackPanel();
        var row=Line(Words("Saved metadata: "+CapabilityProvenances.RawValue(saved.Provenance)+"   ",12));
        if (saved.LastProbe is { } last)
            row.Children.Add(Words(last.IsUsable?"✓ Verified":"⚠ Last test failed",12,last.IsUsable?"#1B7F3B":"#B26A00"));
        panel.Children.Add(row);
        if (saved.Capabilities is { } caps)
            panel.Children.Add(Line(Badge("Vision",caps.Vision.IsSupported),Badge("Tools",caps.Tools.IsSupported),
                Badge("Actions",caps.DesktopActions.IsSupported)));
        return panel;
    }

    void DrawCapabilities()
    {
        var panel=capabilitiesPanel;
        panel.Children.Clear();
        var draft=model.Draft;
        if (draft.Kind==Profile.Tools)
        {
            panel.Children.Add(Words("Windows tools run immediately. The planner receives text and recent output. Video edits run on your PC.",13,"#28303C"));
            return;
        }
        var screen=new CheckBox { Content="Use screen context",IsChecked=draft.UsesScreen,Margin=new(0,6,0,0) };
        screen.Click+=(_,_)=>Edit(d=>d with {ScreenContext=screen.IsChecked==true});
        panel.Children.Add(screen);
        if (draft.UsesScreen)
        {
            panel.Children.Add(Words("Each step sends your display to this model. Without Screen Capture, Airglide uses text only."));
            // Approval inside Airglide is separate from anything Windows grants, and automatic approval is its own choice.
            var actions=new CheckBox { IsChecked=draft.AllowActions,Margin=new(0,6,0,0),
                Content=AccessSetup.Automatic(defaults)?"Allow automatic desktop actions":"Allow desktop actions with individual approval" };
            actions.Click+=(_,_)=>Edit(d=>d with {AllowActions=actions.IsChecked==true});
            panel.Children.Add(actions);
            panel.Children.Add(Words("Manage Screen Capture and Desktop Control from the tray icon under Permissions."));
        }
        var warnings=model.PermissionWarnings(permissions.Snapshot);
        if (warnings.Count==0) return;
        foreach (string warning in warnings) panel.Children.Add(Words("⚠  "+warning,13,"#B26A00"));
        var fixes=Line();
        if (!permissions.Snapshot.ScreenRecording && draft.UsesScreen)
            fixes.Children.Add(Push("Screen Capture Settings",()=>permissions.OpenSettings(PermissionKind.ScreenRecording)));
        if (!permissions.Snapshot.Accessibility && draft.UsesScreen && draft.AllowActions)
            fixes.Children.Add(Push("Desktop Control Settings",()=>permissions.OpenSettings(PermissionKind.Accessibility)));
        panel.Children.Add(fixes);
    }

    void DrawTest()
    {
        var panel=testPanel;
        panel.Children.Clear();
        if (model.Probe is ProbeRunState.Probing)
            panel.Children.Add(Line(Words("Sending safe text test request…"),Push("Cancel",()=>model.CancelProbe())));
        else
            panel.Children.Add(Line(Push("Test request",model.StartProbe),
                Words("Sends a text-only check without screenshots or desktop actions.",12)));
        TextBlock? result=model.Probe switch
        {
            ProbeRunState.Succeeded done=>Words("✓  "+done.Result.Message+(done.Result.LatencyMs is int ms?$" ({ms} ms)":"")+
                " · "+CapabilityProvenances.RawValue(done.Result.Provenance),13,"#1B7F3B"),
            ProbeRunState.Failed failed=>Words("✕  "+failed.Message,13,"#C62828"),
            ProbeRunState.Cancelled=>Words("Test request cancelled."),
            _=>null
        };
        if (result==null) return;
        AutomationProperties.SetName(result,"Test result");
        panel.Children.Add(result);
    }

    /// The window keeps the library it was opened with, so a saved copy is written back into it.
    void Adopt(Preferences updated)
    {
        prefs.Profiles=updated.Profiles;
        prefs.Selected=updated.Selected;
        ModelChanged=true;
        Report(prefs);
        Close();
    }

    void Save()
    {
        try { Adopt(model.Save()); }
        catch (Exception e) { model.Error=e.Message; }
    }

    void Delete()
    {
        if (!ConfirmDelete()) return;
        try { if (model.Delete() is { } updated) Adopt(updated); }
        catch (Exception e) { model.Error=e.Message; }
    }

    void Cancel()
    {
        model.CancelAsyncWork();
        Close();
    }
}

sealed class KindName : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type target, object parameter, System.Globalization.CultureInfo culture) =>
        value is string kind ? Profile.DisplayName(kind) : value;
    public object ConvertBack(object value, Type target, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}
