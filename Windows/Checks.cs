#if DEBUG
using System.Reflection;

namespace Airglide;

/// Marks a static method with no parameters as one of the built-in checks. Features keep
/// their checks beside their code and report each result through Checks.Check.
[AttributeUsage(AttributeTargets.Method)]
sealed class CheckAttribute : Attribute
{
    public int Order { get; init; }
    /// Runs only when asked for by name with --only, never with the rest.
    public bool Explicit { get; init; }
    /// How long it may run before it fails as hung.
    public int Minutes { get; init; } = 3;
}

static class Checks
{
    static string path="";
    public static void Check(bool condition,string message)
    {
        if (!condition) throw new Exception(message);
        File.AppendAllText(path,"PASS  "+message+"\n");
    }
    /// Waits for a state the interface reaches after a transition, without assuming how long it takes.
    public static async Task<bool> Until(Func<bool> ready,int milliseconds=3000)
    {
        var clock=Stopwatch.StartNew();
        while (!ready() && clock.ElapsedMilliseconds<milliseconds) await Task.Delay(25);
        return ready();
    }
    /// Records that a check could not run here, for example without a microphone or a second display.
    public static void Skip(string reason) => File.AppendAllText(path,"SKIP  "+reason+"\n");
    static void Reject(Action test,string name)
    {
        try { test(); }
        catch { Check(true,name); return; }
        throw new Exception("Expected rejection: "+name);
    }

    public static int Run(Application app,string report)
    {
        path=report;
        File.WriteAllText(path,$"Airglide  ·  {Environment.OSVersion}  ·  {DateTime.UtcNow:u}\n");
        // The checks hold the same lock as Airglide, so a running Airglide cannot take the shortcut away from them.
        using var instance=new Mutex(true,LivePermissionClient.InstanceName,out bool first);
        if (!first)
        {
            File.AppendAllText(path,"FAIL Quit the running Airglide first, then run the checks again.\n");
            return 1;
        }
        // The checks keep their settings and files in a folder of their own, never the person's.
        string home=Path.Combine(Path.GetTempPath(),"Airglide checks "+Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(home);
        AppPaths.Data=home;
        UserDefaults.Standard=new UserDefaults(Path.Combine(home,"defaults.json"));
        app.Startup+=async (_,_) =>
        {
            int code=1;
            try
            {
                await Suite();
                File.AppendAllText(path,"All selected checks passed.\n");
                code=0;
            }
            catch (Exception e) { File.AppendAllText(path,"FAIL "+e); }
            finally
            {
                try { Directory.Delete(home,true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            app.Shutdown(code);
        };
        return app.Run();
    }

    static async Task Suite()
    {
        // --only <name> runs the marked checks whose name contains it, and nothing else.
        if (Program.Option("--only") is string only)
        {
            await RunMarked(only);
            return;
        }
        Check(new Step("click",X:1,Y:0).Validate(false).Input,"Normalized screen edges");
        await CheckControls();
        Reject(()=>new Step("click",X:.1).Validate(false),"Missing coordinate");
        Reject(()=>new Step("highlight",X:.5,Y:0,Width:.7,Height:.2).Validate(false),"Highlight outside display");
        Reject(()=>new Step("scroll",X:0,Y:0,Pixels:int.MinValue).Validate(false),"Unbounded scroll");
        Reject(()=>new Step("type",Text:"test\n").Validate(false),"Multiline input");
        Reject(()=>new Step("key",Text:"ctrl").Validate(false),"Unsupported key");
        Reject(()=>new Step("click",X:.2,Y:.3).Validate(true),"Planner cannot post desktop actions");
        var profile=new Profile {Model="vision"};
        foreach (string bad in new[]{"http://remote.example","file:///local","https://u:p@example.org"})
            Reject(()=>_=(profile with {Endpoint=bad}).Url,"Invalid endpoint scheme or authority");
        string account=profile.Account;
        try
        {
            Vault.Save(account,"fixture");
            Check(Vault.Read(account)=="fixture","Credential Manager round-trip");
            Check(Vault.Read((profile with {Id=Guid.NewGuid()}).Account)=="" &&
                Vault.Read((profile with {Endpoint="https://example.org"}).Account)=="","Profile and destination isolation");
        }
        finally { Vault.Save(account,""); }
        Check(Vault.Read(account)=="","Credential removal");
        string action="""{"action":"point","x":0.5,"y":0.2,"message":"Here"}""";
        foreach (var (kind,endpoint) in Profile.Endpoints)
        {
            var p=profile with {Kind=kind,Endpoint=endpoint,Path="results.0.action"};
            using var req=Provider.Request(p,"fixture","look here","AQID");
            string body=await req.Content!.ReadAsStringAsync();
            string response=kind switch
            {
                Profile.Anthropic=>Provider.Json(new {content=new[]{new {type="thinking",text="ignore"},new {type="text",text=action}}}),
                Profile.Gemini=>Provider.Json(new {candidates=new[]{new {content=new {parts=new[]{new {text=action}}}}}}),
                Profile.Custom=>Provider.Json(new {results=new[]{new {action=JsonNode.Parse(action)}}}),
                _=>Provider.Json(new {choices=new[]{new {message=new {content=kind==Profile.Tools?"""{"action":"answer","text":"Here"}""":action}}}})
            };
            var decoded=Provider.Decode(p,response);
            Check(body.Contains("look here") && body.Contains("AQID")== (kind!=Profile.Tools) &&
                (decoded.Message=="Here" || decoded.Text=="Here"),kind+" request and response fixture");
        }
        Reject(()=>Provider.Decode(profile,"""{"choices":[{"finish_reason":"length"}]}"""),"Incomplete response");
        var voice = new Voice(new HttpClient(new Fixture()));
        var list=await voice.Voices("fixture");
        Check(list.Length==2 && list[0].StartsWith("a "),"ElevenLabs voice list pagination");
        Check((await voice.Audio("Ready",new(){Id="a"},"fixture",default)).Length==3,"ElevenLabs speech fixture");
        Reject(()=>Voice.Validate("fixture",new(){Id="../other"}),"Voice path validation");
        Check(Bar.Assignment("While you are doing that, can u calculate 5*7 too?")== (true,"calculate 5*7"),"Parallel voice cue");
        var style=new ReplyStyle().Apply(ReplyStyle.Edit("can you actually write that in red")!).Apply(ReplyStyle.Edit("can you make it way bigger")!);
        Check(style.Color=="#FF334F" && style.Scale==3,"Red survives enlargement");
        Check(ReplyStyle.Edit("don't make it bigger")==null && ReplyStyle.Edit("make the chart bigger")==null,"Conservative styling");
        var chart=Tools.Data(new Step("bar",Labels:new[]{"May","June"},Values:new[]{32d,45d}),null);
        var donut=Tools.Data(Tools.Direct("Make it a donut chart")!,chart);
        Check(donut.Values![1]==45 && Tools.Render(chart).PixelWidth==1200 && Tools.Render(donut).PixelHeight==700,"Bar + donut rendering and revision");
        Reject(()=>Tools.Data(new("bar",Values:new[]{-2d,7d},Labels:new[]{"A","B"}),null),"Negative chart values");
        Check(Tools.Calculate("4+5*6")=="34","Calculator precedence");
        Reject(()=>Tools.Calculate("1+2=3"),"Non-arithmetic syntax");
        var movie=new Movie().Apply(Edit.Parse("Zoom in a little.")!,11).Apply(Edit.Parse("Go ten more.")!,11);
        Check(movie.Zoom==125 && Edit.Parse("Don't raise the volume by two.")==null,"Relative movie edit and negation");
        Reject(()=>movie.Apply(new("zoom",500),11),"Zoom range");
        movie=movie.Apply(Edit.Parse("Put the playhead at 1 minute and 40 seconds.")!,120).Apply(new("cut"),120);
        Check(movie.Start==100,"Minute and second seek plus trim");
        Reject(()=>movie.Apply(new("seek",99),120),"Seek before cut");
        var desktop=new Desktop();
        int busy=0,peak=0;
        await Task.WhenAll(Enumerable.Range(0,4).Select(_=>desktop.Fork().Exclusive(async ()=>
        { peak=Math.Max(++busy,peak); await Task.Delay(20); busy--; },default)));
        Check(peak==1,"Serialized desktop mutations across separate Airglide windows");
        var focused = new Desktop.Target(20,42,21,default,default,1);
        var inactive = focused with { Focus=0 };
        Check(inactive.WithBackgroundFocus(focused)==focused,"Retain the editor while the bar owns focus");
        Check((focused with { Focus=22 }).WithBackgroundFocus(focused)!=focused &&
            (inactive with { Window=30 }).WithBackgroundFocus(focused).Focus==0 &&
            (inactive with { Process=43 }).WithBackgroundFocus(focused).Focus==0,
            "Reject a changed control, window or process");
        Check(Desktop.Capture(Forms.Screen.PrimaryScreen!.Bounds).jpeg.StartsWith("/9j/"),"Live display JPEG capture in memory");
        var note=SideDesk.Note(SideDesk.Request("On my second monitor, write a note saying Launch at noon")!,null);
        Check(SideDesk.Note("append Bring lunch",note)?.Text=="Launch at noon\nBring lunch","Secondary display note and append");
        Check(SideDesk.Request("Open that on the other screen.")=="Open that","Other screen placement");
        Check(Desktop.App("Open Chrome and search")==null && Desktop.App("switch to Notepad")=="notepad","Exact app routing");
        var attempt=new Attempt(new("click",X:.25,Y:.6),new byte[1024],7);
        var similar=new Attempt(new("click",X:.251,Y:.6),new byte[1024],7);
        similar.Pixels[3]=250;
        Check(attempt.Repeats(similar) && !attempt.Repeats(similar with {Process=8}),"Repeated input on near-identical display");
        using var bar=new Bar(new());
        await bar.CheckWorkers();
        if (Program.Option("--voice-file") is string wav) await bar.CheckSpeech(wav);
        if (Program.Option("--movie") is string clip)
        {
            using var editor=new Studio();
            Check((await editor.Open(clip,default)).Length>0,"Open the editor");
            foreach (var words in new[]{"Move the playhead to four seconds","Cut there","Zoom in a little",
                "Go ten more","Set saturation to 150","Set exposure to one","Actually, go back","Turn the volume up by two","Export this as Fixture"})
            {
                var result=await editor.Perform(Edit.Parse(words,editor.State.Last)!,default);
                Check(result.Length>0,words+" → "+result);
            }
        }
        await RunMarked();
    }

    // Runs every [Check] method in the app on the interface thread, in a stable order.
    static async Task RunMarked(string? only = null)
    {
        var marked = typeof(Checks).Assembly.GetTypes()
            .SelectMany(type=>type.GetMethods(BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly))
            .Select(method=>(method,check:method.GetCustomAttribute<CheckAttribute>()))
            .Where(item=>item.check!=null && item.method.GetParameters().Length==0)
            .Where(item=>only==null ? !item.check!.Explicit : (item.method.DeclaringType!.Name+"."+item.method.Name).Contains(only,StringComparison.OrdinalIgnoreCase))
            .OrderBy(item=>item.check!.Order)
            .ThenBy(item=>item.method.DeclaringType!.FullName,StringComparer.Ordinal)
            .ThenBy(item=>item.method.Name,StringComparer.Ordinal).ToList();
        foreach (var (method,check) in marked)
        {
            string name=method.DeclaringType!.Name+"."+method.Name;
            // A check that hangs fails after its time, three minutes unless it says otherwise, instead of holding the whole run.
            try
            {
                if (method.Invoke(null,null) is Task task)
                {
                    if (await Task.WhenAny(task,Task.Delay(TimeSpan.FromMinutes(check!.Minutes))) != task)
                        throw new TimeoutException($"The check did not finish within {check.Minutes} minutes.");
                    await task;
                }
            }
            catch (TargetInvocationException e) when (e.InnerException!=null) { throw new Exception(name+" · "+e.InnerException.Message,e.InnerException); }
            catch (Exception e) when (e is not TargetInvocationException) { throw new Exception(name+" · "+e.Message,e); }
        }
        File.AppendAllText(path,$"Ran {marked.Count} marked checks.\n");
    }

    static async Task CheckControls()
    {
        Check(NamedClick.Parse("Can you click on File in Notepad?")==new NamedClick("File","Notepad"),"Parse explicit local click with app");
        Check(NamedClick.Parse("click the “Save” button.")==new NamedClick("Save",null) &&
            NamedClick.Parse("click Turn on Wi-Fi")==new NamedClick("Turn on Wi-Fi",null),"A named click keeps its whole label and no app");
        Check(NamedClick.Parse("click Save and close the window")==null && NamedClick.Parse("don't click File")==null,
            "A compound or negated request goes to the model");
        var profile = new Profile {Kind=Profile.Custom};
        Check(Provider.Decode(profile,"""{"action":"click","control":1}""").Control==1,"Decode provider control ID");
        Reject(()=>new Step("click",Control:0).Validate(false),"Reject invalid control ID");
        Reject(()=>new Step("click",Control:1,X:.4,Y:.8).Validate(false),"Reject conflicting targeting modes");
        var button = Btn("File",()=>{});
        var window = new Window {Content=Row(button,Btn("Other",()=>{}),new PasswordBox{Width=100}),
            Width=400,Height=190,WindowStartupLocation=WindowStartupLocation.CenterScreen,Topmost=true};
        window.Show();
        try
        {
            var hwnd=new System.Windows.Interop.WindowInteropHelper(window).Handle;
            await Until(()=>window.IsLoaded && button.IsVisible && button.ActualWidth>0);
            var screen=Forms.Screen.FromHandle(hwnd).Bounds;
            var display=new CGRect(screen.X,screen.Y,screen.Width,screen.Height);
            var open=new OverlayExclusionPolicy(Array.Empty<int>(),Array.Empty<string>());
            // UI Automation publishes a new window's controls a moment after it is shown.
            var published=Stopwatch.StartNew();
            while ((await NativeControl.Scan(Environment.ProcessId,display,"File",hwnd,open)).Count!=1 && published.ElapsedMilliseconds<5000)
                await Task.Delay(25);
            var times=new List<double>();
            for (int i=0;i<21;i++)
            {
                var clock=Stopwatch.StartNew();
                var matches=await NativeControl.Scan(Environment.ProcessId,display,"File",hwnd,
                    open);
                times.Add(clock.Elapsed.TotalMilliseconds);
                if (i!=0) continue;
                Check(matches.Count==1 && matches[0].Role=="Button","UI Automation finds the one named button");
                var all=await NativeControl.Scan(Environment.ProcessId,display,null,hwnd,
                    open);
                int number=all.FindIndex(control=>control.Name=="File")+1;
                Check(NativeControl.Context(all,display).Contains("File") &&
                    NativeControl.Target(new("click",Control:number),all,display)?.Name=="File","Numbered provider context");
                Reject(()=>NativeControl.Target(new("click",Control:48),all,display),"Reject unknown control");
            }
            var warm=times.Skip(1).Order().ToArray();
            File.AppendAllText(path,$"UIA fixture scan and label match in ms: first {times[0]:F1}, 20 warm median {(warm[9]+warm[10])/2:F1}, p95 {warm[18]:F1}\n");
        }
        finally { window.Close(); }
    }

    sealed class Fixture:HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token)
        {
            var uri=req.RequestUri!;
            if (req.Headers.GetValues("xi-api-key").Single()!="fixture") throw new Exception("Missing voice header");
            if (uri.AbsolutePath=="/v2/voices") return new(System.Net.HttpStatusCode.OK){Content=new StringContent(
                uri.Query.Contains("next_page_token=more")?"""{"voices":[{"name":"A","voice_id":"a"}]}""":
                """{"voices":[{"name":"B","voice_id":"b"}],"next_page_token":"more"}""")};
            string body=await req.Content!.ReadAsStringAsync(token);
            Check(body=="""{"text":"Ready","model_id":"eleven_flash_v2_5"}""" && uri.AbsolutePath=="/v1/text-to-speech/a","Speech transmits only text and model");
            return new(System.Net.HttpStatusCode.OK){Content=new ByteArrayContent(new byte[]{1,2,3})};
        }
    }
}

partial class Bar
{
    public async Task CheckWorkers()
    {
        Open(expand:false);
        Checks.Check(registered,"Global Ctrl+Alt+G registration");
        Checks.Check(launcher.IsVisible && !composer.IsVisible && !status.IsVisible &&
            !answer.IsVisible && agents.Count==1 && !pointer.IsVisible,
            "Launch shows only the standalone mark");
        launcher.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        bool opened=await Checks.Until(()=>composer.IsVisible && draft.IsKeyboardFocused && composer.Clip==null);
        Checks.Check(opened,"Opening the mark focuses the unobstructed composer"+(opened ? "" :
            $" · visible {composer.IsVisible}, focused {draft.IsKeyboardFocused}, revealed {composer.Clip==null}, active {IsActive}, foreground ours {Desktop.Foreground()==handle}"));
        draft.Text = "Can you hear me?";
        SetExpanded(false);
        SetExpanded(true);
        await Checks.Until(()=>draft.IsKeyboardFocused && composer.Clip==null);
        Checks.Check(draft.Text=="Can you hear me?" && draft.IsKeyboardFocused && composer.Clip==null,
            "Rapid fold and reopen retains the draft and focus");
        Submit(draft.Text);
        await Checks.Until(()=>!composer.IsVisible && answer.Words=="I can read your message");
        Checks.Check(!composer.IsVisible && launcher.IsVisible && draft.Text=="" && answer.Words=="I can read your message",
            "Submitting folds back into the mark while retaining the reply");
        Reset();
        var display=Forms.Screen.PrimaryScreen!;
        if (Forms.Screen.AllScreens.Length==1)
        {
            Submit("Open that on the other screen.");
            Checks.Check(badge.Text.StartsWith("Connect a second"),"No fallback to primary when extended display unavailable");
            Reset();
        }
        var side=new SideDesk(display);
        var cursor=Forms.Cursor.Position;
        var foreground=Desktop.Foreground();
        side.Show(new("document",Text:"Test"));
        await Task.Delay(300);
        Checks.Check(cursor==Forms.Cursor.Position && foreground==Desktop.Foreground(),"Non-activating side panel preserves focus and cursor on test display");
        side.Close();
        Submit("Can you hear me?",true);
        Submit("make it red");
        Submit("make it way bigger");
        await Checks.Until(()=>((Border)answer.Children[0]).Clip==null);
        Checks.Check(((Border)answer.Children[0]).Clip==null,"Write-on reveal removes clip after animation");
        Reset();
        Submit("/demo");
        Submit("while you are doing that, can u /demo too");
        await Task.Delay(100);
        var clone = agents.Single(a=>a!=this);
        Checks.Check(agents.All(a=>a.logo.Busy && a.worker.Busy && a.IsVisible && a.pointer.IsVisible)
            && handle!=clone.handle && Left+Width<=clone.Left && clone.desktop!=desktop,
            "Two simultaneous jobs in distinct windows with individual marks and pointers");
        Checks.Check(Desktop.Foreground()==foreground && Forms.Cursor.Position==cursor,
            "Spawning a clone leaves Windows focus and cursor alone");
        await Task.Delay(550);
        Checks.Check(desktop.Guiding && clone.desktop.Guiding,"Independent simultaneous guidance overlays");
        clone.StopSelected();
        Checks.Check(worker.Busy && desktop.Guiding && !clone.worker.Busy && !clone.desktop.Guiding,
            "Stopping one job clears only its own pointer");
        clone.Submit("Can you hear me?",true);
        clone.Submit("make it red");
        await Task.Delay(400);
        Checks.Check(clone.answer.Words=="Yes, I can hear you" && clone.answer.StyleInfo.Color=="#FF334F" &&
            clone.pointer.IsVisible && answer.Words=="" && worker.Busy && worker.History.Count==0,
            "Clone follow-up edits only its own result and context");
        clone.Close();
        Checks.Check(agents.Count==1 && worker.Busy && !clone.IsVisible,"Dismissing clone preserves original task");
        Submit("/demo");
        Checks.Check(agents.Count==1 && worker.Busy && notice.StartsWith("Next: /demo"),
            "A request to a busy mark waits its turn instead of starting another assistant");
        ResetSession();
        await Task.Delay(50);
        Checks.Check(agents.Count==1 && !worker.Busy && answer.Words=="" && !desktop.Guiding,"Canceled results stay cleared");
    }

    public async Task CheckSpeech(string wav)
    {
        int count=0;
        await Speech.Listen(wav,()=>false,_=>{},words=>
        {
            Submit(words,true);
            bool pass=++count switch
            {
                1=>answer.Words=="Yes, I can hear you",
                2=>answer.StyleInfo.Color=="#FF334F",
                3=>answer.StyleInfo.Scale==3 && answer.StyleInfo.Color=="#FF334F",
                4=>answer.Words=="",
                _=>false
            };
            Checks.Check(pass,"Whisper → "+words);
        },default,false);
        Checks.Check(count==4,"Voice file end-to-end");
    }
}
#endif
