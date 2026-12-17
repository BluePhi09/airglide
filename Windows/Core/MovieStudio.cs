using System.Globalization;

namespace Airglide;

sealed record ExportReport(string Url, string Title, long FileSizeBytes, double Duration, double? ExpectedDuration,
    bool HasVideo, int VideoWidth, int VideoHeight, bool HasAudio, bool IsPlayable, string? CanceledPriorTitle,
    double? MissingRenderInterval)
{
    public string Summary
    {
        get
        {
            var parts = new List<string>
            {
                "Verified " + Path.GetFileName(Url),
                Duration.ToString("0.00", CultureInfo.InvariantCulture) + "s",
                HasVideo ? $"{VideoWidth}x{VideoHeight}" : "no video",
                HasAudio ? "audio ok" : "no audio track"
            };
            if (MissingRenderInterval is double gap && Math.Abs(gap) > 0.25)
                parts.Add("render delta " + gap.ToString("0.00", CultureInfo.InvariantCulture) + "s");
            if (CanceledPriorTitle is string prior) parts.Add($"replaced canceled \"{prior}\"");
            return string.Join(" · ", parts);
        }
    }
}

abstract record ExportJobStatus
{
    public sealed record Idle : ExportJobStatus;
    public sealed record Exporting(string Title) : ExportJobStatus;
    public sealed record Canceled(string Title) : ExportJobStatus;
    public sealed record Completed(ExportReport Report) : ExportJobStatus;
    public sealed record Failed(string Title, string Reason) : ExportJobStatus;
}

/// What the media tools report about a file.
sealed record MovieProbe(double Duration, bool HasVideo, int Width, int Height, bool HasAudio);

/// The media work behind the editor. The app uses ffmpeg and ffprobe from the runtime folder.
interface IMovieEngine
{
    Task<MovieProbe> Probe(string path, CancellationToken token);
    /// One edited frame at the playhead, as JPEG data.
    Task<byte[]> Frame(string path, Movie edit, CancellationToken token);
    /// Twelve thumbnails across the clip in one JPEG.
    Task<byte[]> Strip(string path, double length, CancellationToken token);
    Task Export(string source, Movie state, bool hasAudio, string destination, CancellationToken token);
    /// True when the start of the file really decodes.
    Task<bool> Decodes(string path, CancellationToken token);
}

sealed class FfmpegEngine : IMovieEngine
{
    static string Num(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// ffprobe ships beside ffmpeg. It is found the same way and only ever asked to describe one file.
    public static string? Ffprobe()
    {
        string file = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        return LocalProcess.Directories().Select(folder => Path.Combine(folder, file)).FirstOrDefault(File.Exists);
    }

    public static bool Installed => LocalProcess.Ffmpeg.Executable() != null && Ffprobe() != null;

    public async Task<MovieProbe> Probe(string path, CancellationToken token)
    {
        string executable = Ffprobe() ?? throw new UserIssue("Install ffprobe to use this feature.");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = true, StandardOutputEncoding = Encoding.UTF8
        };
        foreach (string argument in new[] { "-v", "error", "-show_entries", "stream=codec_type,width,height:format=duration",
            "-of", "json", path }) info.ArgumentList.Add(argument);
        token.ThrowIfCancellationRequested();
        using var task = new Process { StartInfo = info };
        task.Start();
        using var stop = token.Register(() =>
        {
            try { if (!task.HasExited) task.Kill(true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        task.StandardInput.Close();
        var errors = task.StandardError.ReadToEndAsync();
        string json = await task.StandardOutput.ReadToEndAsync();
        await errors;
        await task.WaitForExitAsync();
        token.ThrowIfCancellationRequested();
        if (task.ExitCode != 0) throw new UserIssue("ffprobe could not process the media.");
        try
        {
            var root = JsonNode.Parse(json);
            double duration = double.TryParse(root?["format"]?["duration"]?.ToString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double seconds) ? seconds : 0;
            var streams = root?["streams"] as JsonArray ?? new JsonArray();
            var video = streams.FirstOrDefault(stream => stream?["codec_type"]?.ToString() == "video");
            return new MovieProbe(duration, video != null, Math.Abs(video?["width"]?.GetValue<int>() ?? 0),
                Math.Abs(video?["height"]?.GetValue<int>() ?? 0), streams.Any(stream => stream?["codec_type"]?.ToString() == "audio"));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            throw new UserIssue("ffprobe could not process the media.");
        }
    }

    public Task<byte[]> Frame(string path, Movie edit, CancellationToken token) =>
        LocalProcess.Ffmpeg.Run(new[] { "-v", "error", "-ss", Num(edit.Position), "-i", path, "-frames:v", "1",
            "-vf", edit.Filter + ",scale=1280:-2", "-q:v", "2", "-f", "image2pipe", "-strict", "unofficial", "-vcodec", "mjpeg", "-" }, token);

    public Task<byte[]> Strip(string path, double length, CancellationToken token) =>
        LocalProcess.Ffmpeg.Run(new[] { "-v", "error", "-skip_frame", "nokey", "-i", path, "-vf",
            $"fps=12/{Num(length)},scale=128:72,tile=12x1", "-frames:v", "1", "-f", "image2pipe", "-strict", "unofficial",
            "-vcodec", "mjpeg", "-" }, token);

    public async Task Export(string source, Movie state, bool hasAudio, string destination, CancellationToken token)
    {
        var arguments = new List<string> { "-v", "error", "-n", "-ss", Num(state.Start), "-i", source, "-vf", state.Filter };
        if (hasAudio) arguments.AddRange(new[] { "-af", $"volume={Num(state.Volume)}dB", "-c:a", "aac" });
        else arguments.Add("-an");
        arguments.AddRange(new[] { "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-crf", "18",
            "-movflags", "+faststart", destination });
        await LocalProcess.Ffmpeg.Run(arguments, token);
    }

    public async Task<bool> Decodes(string path, CancellationToken token)
    {
        try
        {
            await LocalProcess.Ffmpeg.Run(new[] { "-v", "error", "-xerror", "-i", path, "-t", "1", "-f", "null", "-" }, token);
            return true;
        }
        catch (UserIssue) { return false; }
    }
}

/// A clip that is playing. The window that shows it supplies the controls.
sealed class MoviePlayer
{
    public string Url { get; }
    readonly Action? pause;
    readonly Func<double>? currentTime;
    public MoviePlayer(string url, Action? pause = null, Func<double>? currentTime = null)
    {
        Url = url;
        this.pause = pause;
        this.currentTime = currentTime;
    }
    public bool Paused { get; private set; }
    public double CurrentTime => currentTime?.Invoke() ?? 0;
    public void Pause()
    {
        if (Paused) return;
        Paused = true;
        pause?.Invoke();
    }
}

/// The editor window. The Windows app registers one through Studio.Desk.
interface IMovieDesk
{
    bool IsVisible { get; }
    /// Shows the window on this display, or on the primary display when it is the default one.
    void Present(DesktopDisplay display);
    void Front();
    void Close();
    /// Where the control or playhead that shows this edit is on screen, in pixels.
    CGPoint? Locate(Edit edit);
    /// Asks for a movie file. Nothing when the person cancels.
    Task<string?> Pick(CancellationToken token);
    MoviePlayer? Play(string url);
}

/// The movie editor: one open clip, its edits with undo, and a verified export that can be canceled.
sealed class Studio : IDisposable
{
    /// Builds the editor window for a studio. Without one every clip opens headless.
    public static Func<Studio, IMovieDesk>? Desk { get; set; }

    public Movie State { get; private set; } = new();
    public byte[]? Preview { get; private set; }
    public byte[]? Strip { get; private set; }
    public double Duration { get; private set; }
    public MoviePlayer? Player { get; private set; }
    public string? Exported { get; private set; }
    public ExportJobStatus ExportStatus { get; private set; } = new ExportJobStatus.Idle();
    public ExportReport? LastExportReport { get; private set; }
    public string? OutputDirectory;
    /// Raised after anything a window shows has changed.
    public event Action? Changed;

    readonly IMovieEngine engine;
    readonly List<Movie> history = new();
    readonly CancellationTokenSource lifetime = new();
    IMovieDesk? desk;
    string? source;
    bool headless;
    CancellationTokenSource? activeExportTask;
    string? activeExportTitle;
    string? lastCanceledExportTitle;

    public Studio() : this(null) { }
    public Studio(IMovieEngine? engine) => this.engine = engine ?? new FfmpegEngine();

    public string Title => source == null ? "" : Path.GetFileNameWithoutExtension(source);
    public bool IsOpen => source != null && (headless || desk?.IsVisible == true);
    /// The editor is open or an export is running. Closing the editor ends both.
    public bool IsLive => IsOpen || activeExportTask != null;
    public bool CanUndo => history.Count > 0;
    public int HistoryCount => history.Count;
    public string? CurrentSource => source;

    /// Where exports go when no folder was chosen: an Airglide folder in the person's profile.
    public static string AirglideOutputFolder()
    {
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Airglide");
        Directory.CreateDirectory(directory);
        return directory;
    }

    void Publish() => Changed?.Invoke();

    void Pause()
    {
        Player?.Pause();
        Player = null;
    }

    public void Close()
    {
        CancelExport();
        Pause();
        desk?.Close();
        headless = false;
        Publish();
    }

    public void Dispose()
    {
        if (lifetime.IsCancellationRequested) return;
        Close();
        lifetime.Cancel();
    }

    public string? CancelExport()
    {
        if (activeExportTask is not CancellationTokenSource task) return null;
        string canceledTitle = activeExportTitle ?? "Sequence";
        activeExportTask = null;
        activeExportTitle = null;
        try { task.Cancel(); } catch (ObjectDisposedException) { }
        lastCanceledExportTitle = canceledTitle;
        ExportStatus = new ExportJobStatus.Canceled(canceledTitle);
        Publish();
        return canceledTitle;
    }

    public async Task<string> Open(string url, DesktopDisplay display, bool headless = false, CancellationToken token = default)
    {
        if (!Readable(url)) throw new UserIssue($"Could not read clip at {Path.GetFileName(url)}.");
        url = Path.GetFullPath(url);
        MovieProbe probe;
        try { probe = await engine.Probe(url, token); }
        catch (UserIssue issue) when (!issue.Message.StartsWith("Install ", StringComparison.Ordinal))
        {
            throw new UserIssue("Select a playable movie.");
        }
        double length = probe.Duration;
        if (!double.IsFinite(length) || length <= 0) throw new UserIssue("Select a playable movie.");
        var timeline = Thumbnails(url, length, token);
        byte[] first;
        try { first = await Frame(url, new Movie(), token); }
        finally { await timeline; }
        byte[]? thumbnails = await timeline;
        token.ThrowIfCancellationRequested();
        CancelExport();
        Pause();
        source = url;
        this.headless = headless || Desk == null;
        Duration = length;
        State = new();
        Exported = null;
        LastExportReport = null;
        ExportStatus = new ExportJobStatus.Idle();
        lastCanceledExportTitle = null;
        history.Clear();
        Preview = first;
        Strip = thumbnails;
        if (!this.headless)
        {
            desk ??= Desk!(this);
            desk.Present(display);
        }
        Publish();
        return $"Opened {Title}";
    }

    public async Task<string> Perform(Edit edit, DesktopDisplay display, Action<Step>? point = null, CancellationToken token = default)
    {
        if (edit == Edit.Open)
        {
            if (desk?.IsVisible == true)
            {
                desk.Front();
                return "Editor open";
            }
            if (headless && source != null) return "Editor open";
            return await Open(display, token);
        }
        if (edit == Edit.CancelExport)
        {
            if (CancelExport() is string canceled) return $"Canceled export \"{canceled}\"";
            throw new UserIssue("No export in progress.");
        }
        if (source is not string clip || !IsOpen) throw new UserIssue("Open the editor first.");
        Pause();
        switch (edit.Name)
        {
            case "export":
                var report = await ExportAndVerify(clip, edit.Title, token);
                Exported = report.Url;
                LastExportReport = report;
                ExportStatus = new ExportJobStatus.Completed(report);
                Publish();
                string folder = OutputDirectory == null ? "Airglide" : Path.GetFileName(Path.GetDirectoryName(report.Url) ?? "");
                Timings.Detail(report.Duration.ToString("0.00", CultureInfo.InvariantCulture) + "s, " +
                    (report.HasVideo ? $"{report.VideoWidth}x{report.VideoHeight}" : "no video") + (report.HasAudio ? ", audio ok" : ", no audio track"),
                    $"{folder}{Path.DirectorySeparatorChar}{Path.GetFileName(report.Url)}");
                return Wording.MovieSaved(report.Title);
            case "verifyExport":
                if (Exported == null) throw new UserIssue("Export the sequence first.");
                var verified = await VerifyExport(Exported, Math.Max(0, Duration - State.Start), LastExportReport?.CanceledPriorTitle, token);
                LastExportReport = verified;
                Publish();
                return verified.Summary;
            case "play":
                if (Exported == null) throw new UserIssue("Export the sequence first.");
                if (!Readable(Exported)) throw new UserIssue("Exported clip is missing.");
                Player = desk?.IsVisible == true ? desk.Play(Exported) ?? new MoviePlayer(Exported) : new MoviePlayer(Exported);
                Publish();
                return $"Playing {Path.GetFileName(Exported)}";
        }
        Movie updated;
        string message;
        if (edit == Edit.Undo)
        {
            if (history.Count == 0) throw new UserIssue("Nothing to undo.");
            updated = history[^1];
            message = Wording.EditUndone;
        }
        else updated = State.Apply(edit, Duration, out message);
        byte[] image = await Frame(clip, updated, token);
        token.ThrowIfCancellationRequested();
        if (edit == Edit.Undo) history.RemoveAt(history.Count - 1);
        else history.Add(State);
        State = updated;
        Preview = image;
        Exported = null;
        Publish();
        if (point != null && display.Frame is { Width: > 0, Height: > 0 } screen && desk?.IsVisible == true && desk.Locate(edit) is CGPoint location &&
            screen.Contains(location) && screen.Width > 0 && screen.Height > 0)
            point(new Step("point", X: (location.X - screen.MinX) / screen.Width, Y: (location.Y - screen.MinY) / screen.Height));
        return message;
    }


    public async Task<ExportReport> VerifyExport(string url, double? expectedDuration = null, string? canceledPriorTitle = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string name = Path.GetFileName(url);
        if (!Readable(url)) throw new UserIssue($"Exported file not found at {name}.");
        long size = new FileInfo(url).Length;
        if (size <= 0) throw new UserIssue($"Exported file {name} is empty.");
        MovieProbe probe;
        bool playable;
        try
        {
            probe = await engine.Probe(url, token);
            playable = await engine.Decodes(url, token);
        }
        catch (UserIssue issue) when (!issue.Message.StartsWith("Install ", StringComparison.Ordinal))
        {
            throw new UserIssue($"Exported file {name} is not playable.");
        }
        if (!playable || !double.IsFinite(probe.Duration) || probe.Duration <= 0)
            throw new UserIssue($"Exported file {name} is not playable.");
        return new ExportReport(url, Path.GetFileNameWithoutExtension(url), size, probe.Duration, expectedDuration,
            probe.HasVideo, probe.Width, probe.Height, probe.HasAudio, playable, canceledPriorTitle,
            expectedDuration is double expected ? expected - probe.Duration : null);
    }

    static bool Readable(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    static string? Option(string key)
    {
        string[] arguments = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(arguments, key);
        return i >= 0 && i + 1 < arguments.Length ? arguments[i + 1] : null;
    }

    async Task<string> Open(DesktopDisplay display, CancellationToken token)
    {
        string? url = Option("--movie");
        if (url == null)
        {
            var picker = desk ?? Desk?.Invoke(this);
            desk ??= picker;
            url = picker == null ? null : await picker.Pick(token);
            if (url == null) throw new UserIssue("No clip selected.");
        }
        return await Open(url, display, false, token);
    }

    async Task<byte[]> Frame(string clip, Movie edit, CancellationToken token)
    {
        byte[] bytes = await engine.Frame(clip, edit, token);
        if (bytes.Length == 0) throw new UserIssue("Could not read this frame.");
        return bytes;
    }

    // The strip only decorates the timeline, so a clip without one still opens.
    async Task<byte[]?> Thumbnails(string clip, double length, CancellationToken token)
    {
        try
        {
            byte[] bytes = await engine.Strip(clip, length, token);
            return bytes.Length == 0 ? null : bytes;
        }
        catch (UserIssue) { return null; }
        catch (OperationCanceledException) { return null; }
    }

    async Task<ExportReport> ExportAndVerify(string clip, string name, CancellationToken token)
    {
        if (activeExportTask != null) CancelExport();
        string title = name.Length == 0 ? "Sequence" : name;
        string? priorCanceled = lastCanceledExportTitle;
        var snapshotState = State;
        double expected = Math.Max(0, Duration - snapshotState.Start);
        string destinationFolder = ResolveOutputFolder();
        var task = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        activeExportTask = task;
        activeExportTitle = title;
        ExportStatus = new ExportJobStatus.Exporting(title);
        Publish();
        string? written = null;
        try
        {
            written = await RunFfmpegExport(clip, title, snapshotState, destinationFolder, task.Token);
            task.Token.ThrowIfCancellationRequested();
            var report = await VerifyExport(written, expected, priorCanceled, task.Token);
            task.Token.ThrowIfCancellationRequested();
            if (activeExportTask == task)
            {
                activeExportTask = null;
                activeExportTitle = null;
            }
            lastCanceledExportTitle = null;
            return report;
        }
        catch (OperationCanceledException)
        {
            // A canceled export leaves nothing behind, even when the file was already in place.
            if (written != null) try { File.Delete(written); } catch (IOException) { }
            bool superseded = activeExportTask != null && activeExportTask != task;
            if (activeExportTask == task)
            {
                activeExportTask = null;
                activeExportTitle = null;
            }
            if (!superseded)
            {
                lastCanceledExportTitle = title;
                ExportStatus = new ExportJobStatus.Canceled(title);
                Publish();
            }
            throw;
        }
        catch (Exception e)
        {
            bool superseded = activeExportTask != null && activeExportTask != task;
            if (activeExportTask == task)
            {
                activeExportTask = null;
                activeExportTitle = null;
            }
            if (!superseded)
            {
                ExportStatus = new ExportJobStatus.Failed(title, e.Message);
                Publish();
            }
            throw;
        }
        finally { task.Dispose(); }
    }

    string ResolveOutputFolder()
    {
        if (OutputDirectory == null) return AirglideOutputFolder();
        Directory.CreateDirectory(OutputDirectory);
        return OutputDirectory;
    }

    async Task<string> RunFfmpegExport(string clip, string title, Movie state, string directory, CancellationToken token)
    {
        string temporary = Path.Combine(directory, $".{Guid.NewGuid()}.mp4");
        try
        {
            bool hasAudio = (await engine.Probe(clip, token)).HasAudio;
            await engine.Export(clip, state, hasAudio, temporary, token);
            token.ThrowIfCancellationRequested();
            // Windows keeps a few device names for itself.
            if (Regex.IsMatch(title, @"^(con|nul|aux|prn|com\d|lpt\d)$", RegexOptions.IgnoreCase)) title += " movie";
            string url = Path.Combine(directory, title + ".mp4");
            if (File.Exists(url)) url = Path.Combine(directory, title + " " + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant() + ".mp4");
            File.Move(temporary, url);
            return url;
        }
        finally
        {
            try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
