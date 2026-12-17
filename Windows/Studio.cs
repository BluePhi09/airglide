using System.Runtime.CompilerServices;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Airglide;

// The Windows half of the movie editor. The editor itself (clip, edits, undo and the
// verified export) is Studio in Core/MovieStudio.cs. This file is the window it shows.

static class MovieDeskSetup
{
    [ModuleInitializer]
    internal static void Register() => Studio.Desk = studio => new MovieDesk(studio);
}

sealed class MovieDesk : IMovieDesk
{
    static readonly SolidColorBrush accent = Ink("#5CD6FF");
    readonly Studio studio;
    Window? window;
    bool closing;
    MediaElement? media;
    readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1.0 / 24) };

    readonly TextBlock title = new() { FontWeight = FontWeights.SemiBold, FontSize = 15, VerticalAlignment = VerticalAlignment.Center };
    readonly StackPanel exporting = new() { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed };
    readonly TextBlock exportingName = new() { FontSize = 12, Opacity = .7, Margin = new(8,0,8,0), VerticalAlignment = VerticalAlignment.Center };
    readonly Button reveal = new() { Visibility = Visibility.Collapsed, Padding = new(10,2,10,2) };
    readonly Grid stage = new();
    readonly Image preview = new() { Stretch = Stretch.Uniform };
    readonly Dictionary<Adjustment,(TextBlock value,Slider slider)> inspector = new();
    readonly TextBlock time = new() { FontFamily = new("Consolas"), Foreground = accent, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock status = new() { Opacity = .7, Margin = new(12,0,0,0), VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis };
    readonly Grid track = new() { Height = 100, Background = Brushes.Transparent, Cursor = System.Windows.Input.Cursors.Hand };
    readonly Image strip = new() { Stretch = Stretch.Fill, Height = 66, VerticalAlignment = VerticalAlignment.Top };
    readonly Border cut = new() { Background = Ink("#D6000000"), HorizontalAlignment = HorizontalAlignment.Left };
    readonly Border head = new() { Background = Brushes.White, Width = 2, HorizontalAlignment = HorizontalAlignment.Left };
    readonly Polygon marker = new() { Fill = Brushes.White, Points = new() { new(0,0), new(12,0), new(6,8) },
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    readonly TextBlock clip = new(), volume = new();
    byte[]? shownPreview, shownStrip;

    public MovieDesk(Studio studio)
    {
        this.studio = studio;
        studio.Changed += Changed;
        clock.Tick += (_,_) => Place();
    }

    public bool IsVisible => window?.IsVisible == true;

    public void Present(DesktopDisplay display)
    {
        if (window == null) Build();
        var screen = display.Frame is { Width: > 0, Height: > 0 } frame ? frame : Area(Forms.Screen.PrimaryScreen!.WorkingArea);
        new WindowInteropHelper(window!).EnsureHandle();
        double scale = VisualTreeHelper.GetDpi(window!).DpiScaleX;
        double wide = screen.Width / scale, tall = screen.Height / scale;
        window!.Width = Math.Max(640, Math.Min(wide - 48, 1320));
        window.Height = Math.Max(440, Math.Min(tall - 195, 900));
        window.Left = screen.X / scale + (wide - window.Width) / 2;
        window.Top = screen.Y / scale + Math.Max(0, (tall - window.Height) / 2 - 24);
        Update();
        window.Show();
        Front();
    }

    static CGRect Area(System.Drawing.Rectangle r) => new(r.X, r.Y, r.Width, r.Height);

    public void Front()
    {
        if (window == null) return;
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    public void Close()
    {
        StopMedia();
        if (window == null) return;
        closing = true;
        try { window.Close(); }
        finally { closing = false; window = null; }
    }

    public CGPoint? Locate(Edit edit)
    {
        if (window?.IsVisible != true) return null;
        window.UpdateLayout();
        try
        {
            Point spot;
            if ((edit.Control ?? (edit.IsAdjustment ? studio.State.Last : null)) is Adjustment key && inspector.TryGetValue(key, out var row))
            {
                var range = Adjustments.Range(key);
                double fraction = (studio.State[key] - range.LowerBound) / (range.UpperBound - range.LowerBound);
                spot = row.slider.PointToScreen(new(row.slider.ActualWidth * Math.Clamp(fraction, 0, 1), row.slider.ActualHeight / 2));
            }
            else
            {
                double fraction = studio.Duration > 0 ? studio.State.Position / studio.Duration : 0;
                spot = track.PointToScreen(new(track.ActualWidth * Math.Clamp(fraction, 0, 1), 33));
            }
            return new CGPoint(spot.X, spot.Y);
        }
        catch (InvalidOperationException) { return null; }
    }

    public Task<string?> Pick(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var picker = new OpenFileDialog { Filter = "Movie|*.mp4;*.mov;*.m4v;*.mkv;*.avi;*.webm" };
        return Task.FromResult(picker.ShowDialog() == true ? picker.FileName : null);
    }

    /// Plays the exported clip where the preview is. Without a system decoder it opens in a player instead.
    public MoviePlayer? Play(string url)
    {
        StopMedia();
        var element = new MediaElement { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close, Stretch = Stretch.Uniform };
        element.MediaFailed += (_,_) => { if (media == element) { StopMedia(); Launch(url); } };
        element.MediaEnded += (_,_) => { if (media == element) clock.Stop(); };
        media = element;
        stage.Children.Add(element);
        try
        {
            element.Source = new Uri(url);
            element.Play();
        }
        catch (Exception)
        {
            // Windows without its media components cannot start the element at all.
            StopMedia();
            Launch(url);
        }
        clock.Start();
        return new MoviePlayer(url, () => { if (media == element) StopMedia(); },
            () => media == element ? element.Position.TotalSeconds : 0);
    }

    /// Checks turn this off so that nothing outside Airglide opens on the desktop.
    internal static bool AllowExternalPlayer = true;

    static void Launch(string url)
    {
        if (!AllowExternalPlayer) return;
        try
        {
            string file = "ffplay.exe";
            var info = LocalProcess.Directories().Select(folder => System.IO.Path.Combine(folder, file)).FirstOrDefault(File.Exists) is string player
                ? new ProcessStartInfo(player) { CreateNoWindow = true, UseShellExecute = false, ArgumentList = { "-autoexit", url } }
                : new ProcessStartInfo(url) { UseShellExecute = true };
            Process.Start(info)?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { }
    }

    void StopMedia()
    {
        clock.Stop();
        if (media is not MediaElement element) return;
        media = null;
        try { element.Stop(); element.Close(); }
        catch (InvalidOperationException) { }
        stage.Children.Remove(element);
    }

    void Changed()
    {
        if (window == null) return;
        if (window.Dispatcher.CheckAccess()) Update();
        else window.Dispatcher.BeginInvoke(Update);
    }

    static BitmapSource? Picture(byte[]? data)
    {
        if (data == null || data.Length == 0) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(data);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is NotSupportedException or IOException or ArgumentException or InvalidOperationException) { return null; }
    }

    void Update()
    {
        if (window == null) return;
        window.Title = "Airglide Studio    /    " + studio.Title;
        title.Text = "🎞  " + studio.Title;
        if (studio.ExportStatus is ExportJobStatus.Exporting job)
        {
            exportingName.Text = $"Exporting {job.Title}…";
            exporting.Visibility = Visibility.Visible;
            reveal.Visibility = Visibility.Collapsed;
        }
        else
        {
            exporting.Visibility = Visibility.Collapsed;
            reveal.Visibility = studio.Exported == null ? Visibility.Collapsed : Visibility.Visible;
            if (studio.Exported != null) reveal.Content = $"Show {System.IO.Path.GetFileName(studio.Exported)} in File Explorer";
        }
        if (studio.ExportStatus is ExportJobStatus.Canceled canceled) status.Text = $"Canceled export \"{canceled.Title}\"";
        else if (studio.ExportStatus is ExportJobStatus.Failed failed) status.Text = failed.Reason;
        if (!ReferenceEquals(shownPreview, studio.Preview)) preview.Source = Picture(shownPreview = studio.Preview);
        if (!ReferenceEquals(shownStrip, studio.Strip)) strip.Source = Picture(shownStrip = studio.Strip);
        if (studio.Player == null || studio.Player.Paused) StopMedia();
        foreach (var (key, row) in inspector)
        {
            row.value.Text = Movie.Num(studio.State[key]) + Adjustments.Unit(key);
            row.slider.Value = studio.State[key];
        }
        clip.Text = "♪  " + studio.Title;
        volume.Text = Movie.Num(studio.State.Volume) + " dB";
        Place();
    }

    // The playhead follows the player while a clip plays, and the edit otherwise.
    void Place()
    {
        double duration = studio.Duration;
        if (duration <= 0) return;
        double seconds = media != null && studio.Player != null ? studio.Player.CurrentTime : 0;
        double position = media == null ? studio.State.Position : studio.State.Start + (double.IsFinite(seconds) ? seconds : 0);
        time.Text = FormattableString.Invariant($"{position:0.00} s  /  {duration:0.00} s");
        double width = track.ActualWidth;
        cut.Width = Math.Max(0, width * studio.State.Start / duration);
        double x = Math.Clamp(width * position / duration, 0, Math.Max(0, width - 2));
        head.Margin = new(x,0,0,0);
        marker.Margin = new(x - 5,-8,0,0);
    }

    async void Change(Edit edit)
    {
        try { status.Text = await studio.Perform(edit, default); }
        catch (OperationCanceledException) { }
        catch (Exception e) { Update(); status.Text = e.Message; }
    }

    void Build()
    {
        var white = Brushes.White;
        var header = new DockPanel { Height = 26, Margin = new(0,0,0,16) };
        var bar = new ProgressBar { IsIndeterminate = true, Width = 60, Height = 6, VerticalAlignment = VerticalAlignment.Center };
        var cancel = new Button { Content = "Cancel", Padding = new(10,2,10,2) };
        cancel.Click += (_,_) => studio.CancelExport();
        exporting.Children.Add(bar);
        exporting.Children.Add(exportingName);
        exporting.Children.Add(cancel);
        reveal.Click += (_,_) =>
        {
            if (studio.Exported is not string file) return;
            try { FileReveal.Select(file); }
            catch (UserIssue) { }
        };
        var trailing = new StackPanel { Orientation = Orientation.Horizontal, Children = { exporting, reveal } };
        DockPanel.SetDock(trailing, Dock.Right);
        header.Children.Add(trailing);
        header.Children.Add(title);

        var side = new StackPanel();
        side.Children.Add(new TextBlock { Text = "Inspector", FontSize = 19, FontWeight = FontWeights.Bold, Margin = new(0,0,0,22) });
        foreach (var key in Adjustments.AllCases)
        {
            var range = Adjustments.Range(key);
            var value = new TextBlock { Foreground = accent, FontFamily = new("Consolas") };
            var slider = new Slider { Minimum = range.LowerBound, Maximum = range.UpperBound, Margin = new(0,11,0,0) };
            AutomationProperties.SetName(slider, Adjustments.Capitalized(key));
            slider.PreviewMouseLeftButtonUp += (_,_) => Change(Edit.Adjust(key, Math.Round(slider.Value, 1), false));
            var label = new DockPanel();
            DockPanel.SetDock(value, Dock.Right);
            label.Children.Add(value);
            label.Children.Add(new TextBlock { Text = Adjustments.Capitalized(key) });
            side.Children.Add(new StackPanel { Height = 68, Children = { label, slider } });
            inspector[key] = (value, slider);
        }
        var panel = new Border { Width = 254, Padding = new(20), Margin = new(18,0,0,0), CornerRadius = new(10),
            Background = Ink("#0BFFFFFF"), Child = side };

        stage.Children.Add(preview);
        var viewer = new Border { Background = Brushes.Black, CornerRadius = new(9), ClipToBounds = true, Child = stage };
        var middle = new DockPanel { Margin = new(0,0,0,16) };
        DockPanel.SetDock(panel, Dock.Right);
        middle.Children.Add(panel);
        middle.Children.Add(viewer);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(16,0,0,0) };
        foreach (var (name, edit) in new[] { ("Cut", Edit.Cut), ("Undo", Edit.Undo), ("Play", Edit.Play), ("Export", Edit.Export("Sequence")) })
        {
            var button = Btn(name, () => Change(edit));
            button.Foreground = white;
            buttons.Children.Add(button);
        }
        var legend = new DockPanel { Margin = new(0,0,0,16) };
        DockPanel.SetDock(time, Dock.Right);
        legend.Children.Add(time);
        legend.Children.Add(new TextBlock { Text = "Sequence", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        legend.Children.Add(buttons);
        legend.Children.Add(status);

        var sound = new DockPanel { Height = 29, Margin = new(0,70,0,0), VerticalAlignment = VerticalAlignment.Top, Background = Ink("#7A30B0C7") };
        volume.Margin = clip.Margin = new(10,0,10,0);
        volume.VerticalAlignment = clip.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(volume, Dock.Right);
        sound.Children.Add(volume);
        sound.Children.Add(clip);
        cut.Height = head.Height = 100;
        cut.VerticalAlignment = head.VerticalAlignment = VerticalAlignment.Top;
        track.Children.Add(strip);
        track.Children.Add(new Border { BorderBrush = accent, BorderThickness = new(2), Height = 66, VerticalAlignment = VerticalAlignment.Top });
        track.Children.Add(sound);
        track.Children.Add(cut);
        track.Children.Add(head);
        track.Children.Add(marker);
        track.SizeChanged += (_,_) => Place();
        track.MouseLeftButtonUp += (_,e) =>
        {
            if (track.ActualWidth <= 0 || studio.Duration <= 0) return;
            double seconds = Math.Clamp(e.GetPosition(track).X / track.ActualWidth, 0, 1) * studio.Duration;
            Change(Edit.Seek(Math.Min(Math.Round(seconds, 2), Math.Max(0, studio.Duration - .05))));
        };
        var timeline = new StackPanel { Margin = new(0,8,0,0), Children = { legend, track } };

        var root = new DockPanel { Margin = new(24) };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(timeline, Dock.Bottom);
        root.Children.Add(header);
        root.Children.Add(timeline);
        root.Children.Add(middle);
        window = new Window { Background = Ink("#131518"), Foreground = white, Content = root, MinWidth = 640, MinHeight = 440,
            WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = true };
        window.Closing += (_,e) =>
        {
            if (closing) return;
            // Closing hides the editor. The clip and its edits stay until the conversation ends.
            e.Cancel = true;
            studio.Player?.Pause();
            StopMedia();
            window?.Hide();
        };
    }

#if DEBUG
    internal bool ShowsExporting => exporting.Visibility == Visibility.Visible && exportingName.Text.Length > 0;
    internal bool ShowsPreview => preview.Source != null;
    internal string RevealText => reveal.Visibility == Visibility.Visible ? reveal.Content as string ?? "" : "";
    internal string InspectorText(Adjustment key) => inspector[key].value.Text;
#if DEBUG
    /// The whole client area: the window's own visual child, so the panel's margins are inside the picture.
    internal BitmapSource Picture() => EditingPictures.Render((FrameworkElement)VisualTreeHelper.GetChild(window!, 0), window!.Background);
#endif
    internal void PressCancel() => ((Button)exporting.Children[2]).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
#endif
}

#if DEBUG
/// Stands in for ffmpeg on a desktop without media tools, so the window, undo, cancel and
/// retry are still checked there. A clip is a text file that records its length.
sealed class StandInMovieEngine : IMovieEngine
{
    public static void WriteClip(string path, double duration) =>
        File.WriteAllText(path, FormattableString.Invariant($"clip {duration}"));

    static double Length(string path)
    {
        string[] parts = File.ReadAllText(path).Split(' ');
        return parts.Length == 2 && parts[0] == "clip" && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double length)
            ? length : throw new UserIssue("ffprobe could not process the media.");
    }

    public Task<MovieProbe> Probe(string path, CancellationToken token) => Task.FromResult(new MovieProbe(Length(path), true, 320, 180, true));

    static byte[] Jpeg(int width, int height, double shade)
    {
        byte level = (byte)(40 + 180 * Math.Clamp(shade, 0, 1));
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = level; pixels[i + 1] = 90; pixels[i + 2] = 60; pixels[i + 3] = 255; }
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4)));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    public Task<byte[]> Frame(string path, Movie edit, CancellationToken token) => Task.FromResult(Jpeg(320, 180, edit.Zoom / 400));
    public Task<byte[]> Strip(string path, double length, CancellationToken token) => Task.FromResult(Jpeg(1536, 72, .4));

    public async Task Export(string source, Movie state, bool hasAudio, string destination, CancellationToken token)
    {
        double length = Length(source);
        await Task.Delay(400, token);
        WriteClip(destination, length - state.Start);
    }

    public Task<bool> Decodes(string path, CancellationToken token) => Task.FromResult(true);
}

static class StudioChecks
{
    static async Task<T> Soon<T>(Task<T> work, string what)
    {
        try { return await work.WaitAsync(TimeSpan.FromSeconds(90)); }
        catch (TimeoutException) { throw new Exception("Timed out: " + what); }
    }

    static async Task Settle()
    {
        for (int i = 0; i < 3; i++) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    [Check]
    static async Task MovieEditingUndoCancelRenameRetryAndReopen()
    {
        bool real = FfmpegEngine.Installed;
        if (real) Checks.Check(true, "Movie checks use ffmpeg and ffprobe from this system");
        else Checks.Skip("ffmpeg and ffprobe are not installed: encoding and playback of a real clip are not checked, the editor runs on a stand-in encoder");
        string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "airglide-studio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string clipPath = System.IO.Path.Combine(folder, "Fixture Clip.mp4");
        const double length = 20;
        if (real)
            await Soon(LocalProcess.Ffmpeg.Run(new[] { "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc=duration=20:size=640x360:rate=24",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=20", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-shortest", clipPath }), "generating the test clip");
        else StandInMovieEngine.WriteClip(clipPath, length);

        var display = SystemDisplays.Host();
        IMovieEngine? engine = real ? null : new StandInMovieEngine();
        var tools = new EditingTools(folder, movieEngine: engine);
        var studio = tools.Studio;
        MovieDesk? desk = null;
        var previous = Studio.Desk;
        Studio.Desk = owner => desk = new MovieDesk(owner);
        MovieDesk.AllowExternalPlayer = false;
        try
        {
            var clock = Stopwatch.StartNew();
            string opened = await Soon(tools.Perform($"open clip \"{clipPath}\"", display), "opening the clip");
            EditingPictures.Note($"Movie desk: opened a {length:0} s clip of {new FileInfo(clipPath).Length:N0} bytes in {clock.ElapsedMilliseconds} ms on the {(real ? "ffmpeg" : "stand-in")} encoder, display {display.Id} {display.Frame.Width:0}x{display.Frame.Height:0}");
            await Settle();
            Checks.Check(opened == "Opened Fixture Clip" && studio.IsOpen && desk is { IsVisible: true, ShowsPreview: true } &&
                Math.Abs(studio.Duration - length) < .5 && tools.ActiveDomain == EditingDomain.Movie,
                "A quoted clip path opens the editor window with its first frame");

            clock.Restart();
            await Soon(tools.Perform("Put the playhead at four seconds", display), "seek");
            await Soon(tools.Perform("Cut there", display), "cut");
            await Soon(tools.Perform("Zoom in a little", display), "zoom");
            string more = await Soon(tools.Perform("Go ten more", display), "follow-up");
            EditingPictures.Note($"Movie desk: seek, cut and two zoom edits took {clock.ElapsedMilliseconds} ms");
            await Settle();
            var desk0 = desk!.Picture();
            EditingPictures.Save(desk0, "editing-studio");
            EditingPictures.Note($"Movie desk: window picture {desk0.PixelWidth}x{desk0.PixelHeight} px");
            Checks.Check(studio.State is { Start: 4, Zoom: 125, Last: Adjustment.Zoom } && more == "Set zoom to 125%" &&
                desk!.InspectorText(Adjustment.Zoom) == "125%", "Seek, trim and a relative follow-up reach the inspector");

            await Soon(tools.Perform("saturation 130 and exposure one", display), "compound edit");
            int depth = studio.HistoryCount;
            string undone = await Soon(tools.Perform("Actually, go back.", display), "undo");
            Checks.Check(undone == "Undid the last edit" && studio.State is { Exposure: 0, Saturation: 130 } && studio.HistoryCount == depth - 1,
                "Undo steps back one edit and keeps the one before it");

            Step? pointed = null;
            await Soon(studio.Perform(Edit.Adjust(Adjustment.Volume, 2, true), display, step => pointed = step), "pointing");
            Checks.Check(pointed is { Action: "point", X: >= 0 and <= 1, Y: >= 0 and <= 1 } && studio.State.Volume == 2,
                "An edit points at the control it changed");

            var premature = tools.Perform("Export as Premature Draft", display);
            await Task.Delay(40);
            await Settle();
            Checks.Check(studio.ExportStatus == new ExportJobStatus.Exporting("Premature Draft") && desk!.ShowsExporting,
                "The window shows the export in progress with a way to cancel");
            string canceled = await Soon(studio.Perform(Edit.Parse("cancel export", null)!, display), "cancel");
            bool stopped = false;
            try { await Soon(premature, "the canceled export"); }
            catch (OperationCanceledException) { stopped = true; }
            await Settle();
            Checks.Check(stopped && canceled == "Canceled export \"Premature Draft\"" &&
                studio.ExportStatus == new ExportJobStatus.Canceled("Premature Draft") && !desk!.ShowsExporting &&
                Directory.GetFiles(folder, "*.mp4").Select(System.IO.Path.GetFileName).SequenceEqual(new[] { "Fixture Clip.mp4" }),
                "Canceling an export in progress stops it and leaves no file behind");

            clock.Restart();
            string saved = await Soon(tools.Perform("Let's export this and title it I Love Me", display), "retry with the corrected name");
            long exportMs = clock.ElapsedMilliseconds;
            await Settle();
            string output = System.IO.Path.Combine(folder, "I Love Me.mp4");
            Checks.Check(saved == "Saved the movie as I Love Me" && studio.LastExportReport?.CanceledPriorTitle == "Premature Draft" && File.Exists(output) &&
                Directory.GetFiles(folder, "*.mp4").Length == 2 &&
                studio.Exported == output && desk!.RevealText == "Show I Love Me.mp4 in File Explorer",
                "Retrying with the corrected name saves that file → " + saved);

            // Reopen the output with a separate editor, as a person would to make sure it is really there.
            using var second = new Studio(engine);
            var report = await Soon(second.VerifyExport(output, length - 4), "reopening the export");
            string verified = await Soon(tools.Perform("verify export", display), "verify export");
            EditingPictures.Note($"Movie desk: export of {length - 4:0} s took {exportMs} ms, {report.FileSizeBytes:N0} bytes · {report.Summary}");
            Checks.Check(report is { IsPlayable: true, HasVideo: true, FileSizeBytes: > 0 } && Math.Abs(report.Duration - (length - 4)) < .5 &&
                verified.StartsWith("Verified I Love Me.mp4") && (!real || report is { HasAudio: true, VideoWidth: 640, VideoHeight: 360 }),
                "The exported file reopens and decodes with the trimmed length → " + report.Summary);

            string again = await Soon(tools.Perform("Export as I Love Me", display), "exporting the same name again");
            Checks.Check(studio.Exported != output && File.Exists(studio.Exported) && File.Exists(output) &&
                System.IO.Path.GetFileName(studio.Exported!).StartsWith("I Love Me "), "A second export never overwrites the first → " + again);

            string playing = await Soon(tools.Perform("Play it", display), "play");
            await Task.Delay(300);
            Checks.Check(playing.StartsWith("Playing I Love Me ") && studio.Player is { Paused: false }, "The export plays in the editor → " + playing);

            desk!.PressCancel();
            Checks.Check(studio.CancelExport() == null, "Cancel with nothing exporting changes nothing");
            tools.Close();
            await Settle();
            Checks.Check(!studio.IsOpen && studio.Player == null && !desk.IsVisible && tools.ActiveDomain == null,
                "Closing the conversation closes the editor and stops playback");
        }
        finally
        {
            tools.Close();
            Studio.Desk = previous;
            MovieDesk.AllowExternalPlayer = true;
            for (int i = 0; i < 20; i++)
            {
                try { Directory.Delete(folder, true); break; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(100); }
            }
        }
    }
}
#endif
