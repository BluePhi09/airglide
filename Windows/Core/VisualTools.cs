using System.Globalization;
using System.Security.Cryptography;

namespace Airglide;

sealed record CapturedRegion(string Url, CGRect NormalizedRect, CGSize PixelSize, uint DisplayID, string Sha256Hex, DateTimeOffset CapturedAt);

sealed record RecordedClip(string Url, CGRect NormalizedRect, double RequestedDuration, double MeasuredDuration,
    int FileSizeBytes, int FrameCount, string Sha256Hex, bool IsNewFile);

sealed record DraftTransfer(string DraftURL, string Recipient, string Subject, string Body, string AttachmentURL,
    string AttachmentContentType, string AttachmentSHA256, bool IsNewAttachment, bool IsSent);

interface ScreenCaptureProvider
{
    bool HasPermission();
    Task<(byte[] PngData, CGSize PixelSize)> CaptureRegion(CGRect normalizedRect, DesktopDisplay display, CancellationToken token);
}

interface RegionVideoRecorder
{
    Task<RecordedClip> RecordRegion(CGRect normalizedRect, double duration, DesktopDisplay display, string destination, CancellationToken token);
}

static class VisualGeometry
{
    public static CGRect ValidateNormalizedRect(CGRect rect)
    {
        if (!double.IsFinite(rect.X) || !double.IsFinite(rect.Y) || !double.IsFinite(rect.Width) || !double.IsFinite(rect.Height) ||
            rect.X < 0 || rect.Y < 0 || rect.Width < 0.01 || rect.Height < 0.01 || rect.MaxX > 1.0001 || rect.MaxY > 1.0001)
            throw new UserIssue("Capture crop region must stay within 0...1 with positive width and height.");
        return new(rect.X, rect.Y, Math.Min(rect.Width, 1.0 - rect.X), Math.Min(rect.Height, 1.0 - rect.Y));
    }

    public static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// The pixels a normalized region covers in an image of the given size.
    public static CGRect CropPixels(CGRect region, int width, int height) =>
        new CGRect(Math.Floor(region.X * width), Math.Floor(region.Y * height),
            Math.Max(1, Math.Round(region.Width * width, MidpointRounding.AwayFromZero)),
            Math.Max(1, Math.Round(region.Height * height, MidpointRounding.AwayFromZero)))
        .Intersection(new(0, 0, width, height));
}

/// The display has no capture source in tests and on systems without a desktop.
sealed class MissingScreenCaptureProvider : ScreenCaptureProvider
{
    public bool HasPermission() => false;
    public Task<(byte[] PngData, CGSize PixelSize)> CaptureRegion(CGRect normalizedRect, DesktopDisplay display, CancellationToken token) =>
        throw new UserIssue("Allow screen capture in Settings before capturing a screen region.");
}

/// Records a region as a Motion JPEG clip by capturing it frame after frame.
sealed class LiveRegionVideoRecorder : RegionVideoRecorder
{
    readonly ScreenCaptureProvider capture;
    readonly int fps;
    readonly Func<TimeSpan, CancellationToken, Task> sleep;

    public LiveRegionVideoRecorder(ScreenCaptureProvider capture, int fps = 10, Func<TimeSpan, CancellationToken, Task>? sleep = null)
    {
        this.capture = capture;
        this.fps = Math.Clamp(fps, 1, 30);
        this.sleep = sleep ?? Task.Delay;
    }

    public async Task<RecordedClip> RecordRegion(CGRect normalizedRect, double duration, DesktopDisplay display, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!(duration >= 0.5 && duration <= 30.0)) throw new UserIssue("Region recording duration must be between 0.5 and 30 seconds.");
        var region = VisualGeometry.ValidateNormalizedRect(normalizedRect);
        if (!capture.HasPermission()) throw new UserIssue("Allow screen capture in Settings before recording a region.");

        int totalFrames = Math.Max(2, (int)Math.Round(duration * fps, MidpointRounding.AwayFromZero));
        var interval = TimeSpan.FromSeconds(1.0 / fps);
        var first = await capture.CaptureRegion(region, display, token);
        int width = 0, height = 0;
        if (File.Exists(destination)) File.Delete(destination);

        var frames = new List<byte[]>();
        try
        {
            for (int frameIndex = 0; frameIndex < totalFrames; frameIndex++)
            {
                token.ThrowIfCancellationRequested();
                byte[] frameData;
                if (frameIndex == 0) frameData = first.PngData;
                else
                {
                    await sleep(interval, token);
                    token.ThrowIfCancellationRequested();
                    frameData = (await capture.CaptureRegion(region, display, token)).PngData;
                }
                // Encoding a large frame takes a moment, so it runs off the interface thread.
                byte[]? jpeg = await Task.Run(() =>
                {
                    try
                    {
                        var image = Png.Decode(frameData);
                        if (frameIndex == 0) (width, height) = (image.Width, image.Height);
                        return image.Width == width && image.Height == height ? Jpeg.Encode(image.Rgba, width, height) : null;
                    }
                    catch (UserIssue) { return null; }
                }, token);
                frames.Add(jpeg ?? throw new UserIssue($"Could not encode video frame {frameIndex + 1}."));
            }
        }
        catch
        {
            try { File.Delete(destination); } catch (IOException) { }
            throw;
        }

        byte[] fileData = MotionJpeg.Write(frames, width, height, fps);
        await File.WriteAllBytesAsync(destination, fileData, token);
        fileData = await File.ReadAllBytesAsync(destination, token);
        if (fileData.Length == 0) throw new UserIssue("Recorded clip file is empty.");
        if (MotionJpeg.Inspect(fileData) is not { } measured)
        {
            File.Delete(destination);
            throw new UserIssue("Region recording did not complete.");
        }
        return new(destination, region, duration, measured.Duration, fileData.Length, measured.Frames, VisualGeometry.Sha256Hex(fileData), true);
    }
}

static class MailDraftBuilder
{
    /// Writes an email file that mail apps open as a draft. It is never sent from here.
    public static DraftTransfer WriteUnsentDraft(string recipient, string subject, string body, string attachmentURL,
        string contentType, bool inlineImage, IReadOnlySet<string> quotedAttachmentHashes, string draftDirectory)
    {
        recipient = SanitizeHeader(recipient);
        if (recipient.Length == 0) throw new UserIssue("Specify a recipient before creating a Mail draft.");
        subject = SanitizeHeader(subject.Length == 0 ? "Visual attachment" : subject);
        byte[] attachmentData = File.ReadAllBytes(attachmentURL);
        if (attachmentData.Length == 0) throw new UserIssue("Attachment file is empty and cannot be transferred to a draft.");

        string sha = VisualGeometry.Sha256Hex(attachmentData);
        bool isNewAttachment = !quotedAttachmentHashes.Contains(sha);
        string filename = SanitizeHeader(Path.GetFileName(attachmentURL));
        string boundary = "AirglideDraft-" + Guid.NewGuid().ToString("N")[..12];
        string contentID = $"airglide-{sha[..12]}@local";
        string base64 = Convert.ToBase64String(attachmentData, Base64FormattingOptions.InsertLineBreaks);

        var lines = new List<string>
        {
            $"To: {recipient}", $"Subject: {subject}", "MIME-Version: 1.0", "X-Unsent: 1", "X-Airglide-Review-Required: true"
        };
        if (inlineImage)
        {
            string escapedBody = body.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\n", "<br>");
            lines.AddRange(new[]
            {
                $"Content-Type: multipart/related; boundary=\"{boundary}\"", "", $"--{boundary}",
                "Content-Type: text/html; charset=utf-8", "Content-Transfer-Encoding: 8bit", "",
                $"<html><body><p>{escapedBody}</p><p><img src=\"cid:{contentID}\" alt=\"{filename}\"/></p></body></html>", "",
                $"--{boundary}", $"Content-Type: {contentType}; name=\"{filename}\"", "Content-Transfer-Encoding: base64",
                $"Content-ID: <{contentID}>", $"Content-Disposition: inline; filename=\"{filename}\"", "", base64, $"--{boundary}--"
            });
        }
        else
        {
            lines.AddRange(new[]
            {
                $"Content-Type: multipart/mixed; boundary=\"{boundary}\"", "", $"--{boundary}",
                "Content-Type: text/plain; charset=utf-8", "Content-Transfer-Encoding: 8bit", "", body, "",
                $"--{boundary}", $"Content-Type: {contentType}; name=\"{filename}\"", "Content-Transfer-Encoding: base64",
                $"Content-Disposition: attachment; filename=\"{filename}\"", "", base64, $"--{boundary}--"
            });
        }

        Directory.CreateDirectory(draftDirectory);
        string draftURL = Path.Combine(draftDirectory, $"Draft-{Guid.NewGuid().ToString("N")[..8]}.eml");
        File.WriteAllBytes(draftURL, new UTF8Encoding(false).GetBytes(string.Join("\r\n", lines)));
        return new(draftURL, recipient, subject, body, attachmentURL, contentType, sha, isNewAttachment, false);
    }

    static string SanitizeHeader(string value) => Regex.Replace(value, "[\r\n]+", " ").Trim();
}

abstract record VisualIntent
{
    public sealed record ApplyRouteOverlay(string Summary) : VisualIntent;
    public sealed record ClearRouteOverlay : VisualIntent;
    public sealed record ValidateRouteOverlay : VisualIntent;
    public sealed record CaptureRegion(CGRect Rect, string? Recipient, string? Body) : VisualIntent;
    public sealed record TransferLastCaptureToMail(string Recipient, string? Body) : VisualIntent;
    public sealed record RecordRegionVideo(CGRect Rect, double Duration, string? Recipient) : VisualIntent;
    public sealed record StartLiveDiagram(string? Title) : VisualIntent;
    public sealed record StopLiveDiagram : VisualIntent;
    public sealed record AddDiagramTopic(string Label, string? Parent, bool IsSummary) : VisualIntent;
    public sealed record ReviseDiagramTopic(string From, string To) : VisualIntent;
    public sealed record ExportDiagram(DiagramExportFormat Format) : VisualIntent;
    public sealed record CountdownReference(string Subject, int Seconds, CGRect Region) : VisualIntent;
    public sealed record DrawPortrait(string? Subject) : VisualIntent;
    public sealed record RevisePortrait(IReadOnlyList<PortraitFeatureKind> Add, IReadOnlyList<PortraitFeatureKind> Remove) : VisualIntent
    {
        public bool Equals(RevisePortrait? other) => other != null && Add.SequenceEqual(other.Add) && Remove.SequenceEqual(other.Remove);
        public override int GetHashCode() => HashCode.Combine(Add.Count, Remove.Count);
    }
    public sealed record UndoPortrait : VisualIntent;
    public sealed record AddAnnotation(string Text, CanvasAnnotation.AnnotationKind Kind) : VisualIntent;
    public sealed record StopAnnotationCapture : VisualIntent;

    static readonly CGRect wholeChart = new(0.05, 0.10, 0.90, 0.78);
    const RegexOptions Plain = RegexOptions.CultureInvariant;

    public static VisualIntent? Parse(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length == 0) return null;
        string lower = trimmed.ToLowerInvariant();
        string cleaned = lower.Trim('.', '!', '?', ' ');

        // Stop drawing is checked first and only matches the exact phrases.
        if (cleaned is "stop drawing" or "stop drawing in excalidraw" or "stop live diagram" or "stop diagramming")
            return new StopLiveDiagram();
        if (cleaned is "stop portrait transcription" or "stop canvas annotations" or "stop transcribing annotations")
            return new StopAnnotationCapture();

        // Route and elevation overlay
        if (cleaned is "clear elevation overlay" or "clear route overlay" or "remove elevation overlay") return new ClearRouteOverlay();
        if (cleaned is "validate elevation overlay" or "check elevation overlay" or "check route overlay") return new ValidateRouteOverlay();
        if (lower.Contains("overlay") && (lower.Contains("elevation") || lower.Contains("route profile") || lower.Contains("terrain")) ||
            lower.StartsWith("route overlay", StringComparison.Ordinal))
            return new ApplyRouteOverlay(trimmed);

        // Region video recording
        if (ParseRecordIntent(trimmed, lower) is { } record) return record;

        // Region capture and transfer to an email draft
        if (lower.StartsWith("transfer screenshot to mail", StringComparison.Ordinal) || lower.StartsWith("attach screenshot to mail", StringComparison.Ordinal))
            return new TransferLastCaptureToMail(ExtractRecipient(trimmed) ?? "Draft", ExtractBody(trimmed));
        if (lower.Contains("take a screenshot of") || lower.StartsWith("screenshot this chart", StringComparison.Ordinal) ||
            lower.StartsWith("capture region", StringComparison.Ordinal) || lower.StartsWith("capture screenshot of", StringComparison.Ordinal))
            return new CaptureRegion(ExtractNormalizedRect(trimmed) ?? wholeChart, ExtractRecipient(trimmed), ExtractBody(trimmed));

        // Live diagramming
        if (lower.Contains("draw what we talk about") || lower.StartsWith("start live diagram", StringComparison.Ordinal) ||
            lower.StartsWith("start diagram in excalidraw", StringComparison.Ordinal) || lower.StartsWith("open live diagram", StringComparison.Ordinal))
            return new StartLiveDiagram(ExtractLiveDiagramTitle(trimmed));
        var prefix = Regex.Match(trimmed, @"(?i)^add (?:red )?summary to (?:the )?diagram(?:\s*[:,.]\s*|\s+)", Plain);
        if (prefix.Success && trimmed[prefix.Length..].Trim().TrimEnd('.', '!', '?', ' ') is { Length: > 0 } summary)
            return new AddDiagramTopic(summary, null, true);
        // Whisper writes "Add to the diagram, speech under voice control." and "diagram topics, …". The lead-in
        // needs "to", so typed requests such as "Add a diagram of the release flow" are not taken for topics.
        prefix = Regex.Match(trimmed, @"(?i)^(?:add\s+to(?:\s+the)?\s+diagram|diagram\s+topics?)(?:\s*[:,.]\s*|\s+)", Plain);
        if (prefix.Success)
        {
            string rest = trimmed[prefix.Length..].Trim().TrimEnd('.', '!', '?', ' ');
            var under = Regex.Match(rest, @"(?i)\s+under\s+", Plain);
            if (under.Success)
            {
                string label = rest[..under.Index].Trim(), parent = rest[(under.Index + under.Length)..].Trim();
                if (label.Length > 0) return new AddDiagramTopic(label, parent.Length == 0 ? null : parent, false);
            }
            else if (rest.Length > 0) return new AddDiagramTopic(rest, null, false);
        }
        var revise = Regex.Match(trimmed, @"(?i)^(?:revise|update) diagram(?: node)?\s+(.+?)\s+to\s+(.+)$", Plain);
        if (revise.Success)
        {
            string from = revise.Groups[1].Value.Trim(), to = revise.Groups[2].Value.Trim();
            if (from.Length > 0 && to.Length > 0) return new ReviseDiagramTopic(from, to);
        }
        if (cleaned is "export diagram" or "export excalidraw" or "save excalidraw") return new ExportDiagram(DiagramExportFormat.Excalidraw);
        // Whisper hears "PNG" as "ping" or "pinge".
        if (Regex.IsMatch(cleaned, @"^(?:export|save)\s+(?:the\s+)?diagram\s+(?:as|to)\s+(?:an?\s+)?(?:png|pinge?|p\.?\s?n\.?\s?g|image|picture)$", Plain))
            return new ExportDiagram(DiagramExportFormat.Png);

        // Countdown reference, freehand portrait, live revision, annotations
        var countdown = Regex.Match(trimmed, @"(?i)^(?:give\s+([a-z0-9 _'-]+?)\s+a\s+countdown(?:\s+of\s+(\d+))?|countdown(?:\s+(\d+))?\s+(?:for\s+)?([a-z0-9 _'-]+)|(?:capture|replace)\s+reference(?:\s+for\s+([a-z0-9 _'-]+))?)", Plain);
        if (countdown.Success)
        {
            static int Count(Group group) => group.Success && int.TryParse(group.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 3;
            string subject = "Subject";
            int seconds = 0;
            if (countdown.Groups[1].Success) (subject, seconds) = (countdown.Groups[1].Value.Trim(), Count(countdown.Groups[2]));
            else if (countdown.Groups[4].Success) (subject, seconds) = (countdown.Groups[4].Value.Trim(), Count(countdown.Groups[3]));
            else if (countdown.Groups[5].Success) subject = countdown.Groups[5].Value.Trim();
            return new CountdownReference(subject, Math.Clamp(seconds, 0, 10), ExtractNormalizedRect(trimmed) ?? new(0.04, 0.12, 0.34, 0.48));
        }

        if (cleaned is "undo portrait" or "undo portrait revision") return new UndoPortrait();
        if (lower.Contains("freehand portrait") || lower.StartsWith("draw a portrait", StringComparison.Ordinal) || lower.StartsWith("draw portrait", StringComparison.Ordinal))
            return new DrawPortrait(ExtractPortraitSubject(trimmed));
        if (lower.Contains("portrait") && (lower.Contains("add ") || lower.Contains("give ") || lower.Contains("remove ") || lower.Contains("revise ")))
        {
            var (added, removed) = ExtractPortraitRevisions(lower);
            if (added.Count > 0 || removed.Count > 0) return new RevisePortrait(added, removed);
        }

        prefix = Regex.Match(trimmed, @"(?i)^add canvas (note|task)(?:\s*[:,]\s*|\s+)", Plain);
        if (prefix.Success && trimmed[prefix.Length..].Trim() is { Length: > 0 } text)
            return new AddAnnotation(text, prefix.Value.ToLowerInvariant().Contains("task")
                ? CanvasAnnotation.AnnotationKind.Task : CanvasAnnotation.AnnotationKind.Note);
        prefix = Regex.Match(trimmed, @"(?i)^transcribe to canvas(?:\s*[:,]\s*|\s+)", Plain);
        if (prefix.Success && trimmed[prefix.Length..].Trim() is { Length: > 0 } transcript)
            return new AddAnnotation(transcript, CanvasAnnotation.AnnotationKind.Transcript);

        return null;
    }

    static VisualIntent? ParseRecordIntent(string trimmed, string lower)
    {
        if (!(lower.Contains("record ") && (lower.Contains("region") || lower.Contains("video") || lower.Contains("animation") || lower.Contains("second"))))
            return null;
        var match = Regex.Match(trimmed, @"(?i)(\d+(?:\.\d+)?)\s*[-]?\s*(?:second|sec|s\b)", Plain);
        double duration = match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : 3.0;
        return new RecordRegionVideo(ExtractNormalizedRect(trimmed) ?? wholeChart, duration, ExtractRecipient(trimmed));
    }

    static CGRect? ExtractNormalizedRect(string text)
    {
        var match = Regex.Match(text, @"(?<!\d)(0?\.\d+|1(?:\.0+)?|0)\s*,\s*(0?\.\d+|1(?:\.0+)?|0)\s*,\s*(0?\.\d+|1(?:\.0+)?)\s*,\s*(0?\.\d+|1(?:\.0+)?)", Plain);
        if (!match.Success) return null;
        var n = new double[4];
        for (int i = 0; i < 4; i++)
            if (!double.TryParse(match.Groups[i + 1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out n[i])) return null;
        return new(n[0], n[1], n[2], n[3]);
    }

    static string? ExtractRecipient(string text)
    {
        foreach (string pattern in new[]
        {
            @"(?i)(?:reply to|email to|mail to|for)\s+([A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,})",
            @"(?i)(?:reply to|email to|mail to|for)\s+([A-Z][A-Za-z0-9' -]{1,32}?)(?=\s+(?:saying|with|about)\b|[.!?]|$)"
        })
        {
            var match = Regex.Match(text, pattern, Plain);
            if (match.Success && match.Groups[1].Value.Trim() is { Length: > 0 } candidate) return candidate;
        }
        return null;
    }

    static string? ExtractBody(string text)
    {
        var match = Regex.Match(text, @"(?i)\bsaying\s+(.+)$", Plain);
        return match.Success && match.Groups[1].Value.Trim() is { Length: > 0 } body ? body : null;
    }

    // A title follows the colon, or the comma a speech recognizer writes in its place right after the lead-in:
    // "Start live diagram, Roadmap". Other commas stay part of the request, so "draw what we talk about in a
    // graphical way, live" keeps the default title.
    static string? ExtractLiveDiagramTitle(string text)
    {
        if (text.Contains(':')) return ExtractAfterColon(text);
        var lead = Regex.Match(text, @"(?i)^(?:start live diagram|start diagram in excalidraw|open live diagram)\s*,", Plain);
        return lead.Success && text[lead.Length..].Trim() is { Length: > 0 } tail ? tail : null;
    }

    static string? ExtractAfterColon(string text)
    {
        int index = text.IndexOf(':');
        return index >= 0 && text[(index + 1)..].Trim() is { Length: > 0 } tail ? tail : null;
    }

    static string? ExtractPortraitSubject(string text)
    {
        var match = Regex.Match(text, @"(?i)portrait\s+of\s+([A-Za-z0-9 _'-]{1,32})", Plain);
        return match.Success && match.Groups[1].Value.Trim() is { Length: > 0 } subject ? subject : null;
    }

    static (List<PortraitFeatureKind> Add, List<PortraitFeatureKind> Remove) ExtractPortraitRevisions(string lower)
    {
        bool isRemove = lower.Contains("remove ") || lower.Contains("without ");
        var kinds = new List<PortraitFeatureKind>();
        if (lower.Contains("moustache") || lower.Contains("mustache")) kinds.Add(PortraitFeatureKind.Moustache);
        if (lower.Contains("dark glasses") || lower.Contains("sunglasses")) kinds.Add(PortraitFeatureKind.DarkGlasses);
        else if (lower.Contains("glasses")) kinds.Add(PortraitFeatureKind.Glasses);
        if (lower.Contains("collar")) kinds.Add(PortraitFeatureKind.Collar);
        if (lower.Contains("hair")) kinds.Add(PortraitFeatureKind.Hair);
        return isRemove ? (new(), kinds) : (kinds, new());
    }
}

/// Captures, overlays, the live diagram and the freehand canvas for one conversation.
/// Used from the interface thread, one request at a time.
sealed partial class VisualTools
{
    /// The capture source a plain `new VisualTools()` uses. The Windows app installs the real screen here.
    public static Func<ScreenCaptureProvider> LiveCapture { get; set; } = () => new MissingScreenCaptureProvider();

    readonly ScreenCaptureProvider captureProvider;
    readonly RegionVideoRecorder videoRecorder;
    readonly string? customOutputDirectory;
    readonly Func<TimeSpan, CancellationToken, Task> sleep;
    string? sessionFolder;

    public RouteOverlayData? RouteOverlay { get; private set; }
    public OverlayValidation? LastValidation { get; private set; }
    public LiveDiagram Diagram { get; private set; } = new();
    public PortraitCanvas Portrait { get; private set; } = new();
    public CapturedRegion? LastCapture { get; private set; }
    public RecordedClip? LastClip { get; private set; }
    public DraftTransfer? LastDraft { get; private set; }
    public string? LastArtifactURL { get; private set; }
    readonly HashSet<string> quotedAttachmentHashes = new();
    public IReadOnlySet<string> QuotedAttachmentHashes => quotedAttachmentHashes;

    public VisualTools()
    {
        captureProvider = LiveCapture();
        videoRecorder = new LiveRegionVideoRecorder(captureProvider);
        sleep = Task.Delay;
    }

    public VisualTools(ScreenCaptureProvider capture, RegionVideoRecorder recorder, string? outputDirectory = null,
        Func<TimeSpan, CancellationToken, Task>? sleep = null)
    {
        captureProvider = capture;
        videoRecorder = recorder;
        customOutputDirectory = outputDirectory;
        this.sleep = sleep ?? Task.Delay;
    }

    public VisualTools Fork()
    {
        var copy = new VisualTools(captureProvider, videoRecorder, customOutputDirectory, sleep)
        {
            sessionFolder = sessionFolder,
            RouteOverlay = RouteOverlay,
            LastValidation = LastValidation,
            Diagram = Diagram with { },
            Portrait = Portrait with { },
            LastCapture = LastCapture,
            LastClip = LastClip,
            LastDraft = LastDraft,
            LastArtifactURL = LastArtifactURL
        };
        copy.quotedAttachmentHashes.UnionWith(quotedAttachmentHashes);
        return copy;
    }

    public static bool Accepts(string input) => VisualIntent.Parse(input) != null;

    // A portrait or reference with no subject named keeps the placeholder "Subject", which a reply leaves out.
    static string? Named(string subject) => subject.Trim() is { Length: > 0 } named && named != "Subject" ? named : null;

    public void RegisterQuotedAttachmentHash(string sha256Hex) => quotedAttachmentHashes.Add(sha256Hex);

    public async Task<string> Perform(string input, DesktopDisplay display, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        switch (VisualIntent.Parse(input))
        {
            case VisualIntent.ClearRouteOverlay:
                return ClearRouteOverlay();

            case VisualIntent.ValidateRouteOverlay:
                if (RouteOverlay == null) throw new UserIssue("No active route overlay to validate.");
                LastValidation = RouteOverlay.Validate();
                return LastValidation.Summary;

            case VisualIntent.ApplyRouteOverlay:
            {
                if (RouteOverlay == null)
                    throw new UserIssue("Provide elevation profile points and itinerary bands before rendering the route overlay.");
                var result = ApplyRouteOverlay(RouteOverlay, token);
                return $"Rendered {RouteOverlay.Title} to {Path.GetFileName(result.Url)}. {result.Validation.Summary}";
            }

            case VisualIntent.CaptureRegion capture:
            {
                var captured = await CaptureRegion(capture.Rect, display, 1, token);
                string size = $"{(int)captured.PixelSize.Width}×{(int)captured.PixelSize.Height}";
                if (capture.Recipient == null)
                {
                    Timings.Detail($"{size} pixels to {Path.GetFileName(captured.Url)}");
                    return Wording.Screenshot;
                }
                var draft = TransferCaptureToDraft(captured, capture.Recipient, RouteOverlay?.Title ?? "Captured chart",
                    capture.Body ?? "Attached captured region for review.", token);
                Timings.Detail($"{size} pixels to {Path.GetFileName(captured.Url)}, unsent draft {Path.GetFileName(draft.DraftURL)}");
                return Wording.ScreenshotDrafted(draft.Recipient);
            }

            case VisualIntent.TransferLastCaptureToMail transfer:
            {
                if (LastCapture == null) throw new UserIssue("Capture a screen region before transferring it to a Mail draft.");
                var draft = TransferCaptureToDraft(LastCapture, transfer.Recipient, RouteOverlay?.Title ?? "Captured chart",
                    transfer.Body ?? "Attached captured region for review.", token);
                Timings.Detail($"unsent draft {Path.GetFileName(draft.DraftURL)}, inline image verified");
                return Wording.ScreenshotDrafted(draft.Recipient);
            }

            case VisualIntent.RecordRegionVideo record:
            {
                var result = await RecordRegionVideo(record.Rect, record.Duration, display, record.Recipient, "Region recording", token);
                string measured = result.Clip.MeasuredDuration.ToString("0.00", CultureInfo.InvariantCulture);
                Timings.Detail($"{measured}s clip, {result.Clip.FileSizeBytes} bytes, {Path.GetFileName(result.Clip.Url)}" +
                    (result.Draft != null ? $", unsent draft {Path.GetFileName(result.Draft.DraftURL)}" : ""));
                return result.Draft != null ? Wording.RecordedDrafted(result.Clip.MeasuredDuration, result.Draft.Recipient)
                    : Wording.Recorded(result.Clip.MeasuredDuration);
            }

            case VisualIntent.StartLiveDiagram start:
                return StartLiveDiagram(start.Title);

            case VisualIntent.StopLiveDiagram:
                return StopLiveDiagram();

            case VisualIntent.AddDiagramTopic topic:
            {
                var rev = IngestDiscussionTopic(topic.Label, topic.Parent, null, topic.IsSummary, token);
                Timings.Detail($"rev {rev.Revision}, {Diagram.Nodes.Count} nodes, {Diagram.Edges.Count} edges");
                string label = topic.Label.Trim();
                if (!rev.AddedNodes.Contains(LiveDiagram.NodeID(label))) return Wording.DiagramUpdated(label);
                return topic.IsSummary ? Wording.DiagramSummary(label) : Wording.DiagramAdded(label, topic.Parent?.Trim());
            }

            case VisualIntent.ReviseDiagramTopic revise:
            {
                var rev = Diagram.ReviseNode(revise.From, revise.To);
                Timings.Detail($"rev {rev.Revision}");
                return Wording.DiagramRenamed(revise.From, revise.To);
            }

            case VisualIntent.ExportDiagram export:
            {
                string url = ExportDiagram(export.Format, token);
                Timings.Detail($"{Diagram.Nodes.Count} nodes, rev {Diagram.Revision}, {Path.GetFileName(url)}");
                return export.Format == DiagramExportFormat.Png ? Wording.DiagramPicture : Wording.DiagramExcalidraw;
            }

            case VisualIntent.CountdownReference countdown:
            {
                var snapshot = await RunCountdownAndCaptureReference(countdown.Subject, countdown.Seconds, countdown.Region, display, null, token);
                Timings.Detail($"{(int)snapshot.PixelSize.Width}×{(int)snapshot.PixelSize.Height} pixels after a {snapshot.CountdownSeconds}s countdown");
                return Wording.Reference(Named(snapshot.Subject));
            }

            case VisualIntent.DrawPortrait draw:
            {
                string url = DrawPortrait(draw.Subject, PortraitFeature.BasePortrait, token);
                Timings.Detail($"{Portrait.Features.Count} layers, {Path.GetFileName(url)}");
                return Wording.PortraitDrawn(Named(Portrait.Subject));
            }

            case VisualIntent.RevisePortrait revise:
            {
                string url = RevisePortrait(revise.Add.Select(PortraitFeature.Preset).ToList(), revise.Remove, token);
                Timings.Detail($"rev {Portrait.Revision}, {Portrait.Features.Count} layers, {Portrait.Annotations.Count} notes, {Path.GetFileName(url)}");
                return Wording.PortraitChanged(Named(Portrait.Subject));
            }

            case VisualIntent.UndoPortrait:
            {
                if (!Portrait.UndoDrawing()) throw new UserIssue("No earlier portrait revision to undo.");
                string url = RenderPortraitArtifacts();
                Timings.Detail($"rev {Portrait.Revision}, {Path.GetFileName(url)}");
                return Wording.PortraitUndone;
            }

            case VisualIntent.AddAnnotation annotation:
            {
                var item = AddAnnotation(annotation.Text, annotation.Kind, token);
                Timings.Detail($"{Portrait.Annotations.Count} notes in all");
                return Wording.NoteAdded(item.Kind);
            }

            case VisualIntent.StopAnnotationCapture:
                return SetAnnotationCapture(false);

            default:
                throw new UserIssue("VisualTools did not recognize an actionable visual command.");
        }
    }

    // Route and elevation overlay

    public (string Url, OverlayValidation Validation) ApplyRouteOverlay(RouteOverlayData overlay, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var validation = overlay.Validate();
        var rendered = ChartArtRenderer.RenderPNG(new RouteOverlayArt(overlay));
        string url = WriteArtifact(rendered.Data, "Route-Overlay", "png");
        // The new overlay replaces the previous one, so revisions never pile up.
        RouteOverlay = overlay;
        LastValidation = validation;
        LastArtifactURL = url;
        return (url, validation);
    }

    public string ClearRouteOverlay()
    {
        RouteOverlay = null;
        LastValidation = null;
        return Wording.RouteCleared;
    }

    // Region capture, recording and controlled transfer to a draft

    public async Task<CapturedRegion> CaptureRegion(CGRect normalizedRect, DesktopDisplay display, int retries = 1, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var region = VisualGeometry.ValidateNormalizedRect(normalizedRect);
        if (!captureProvider.HasPermission()) throw new UserIssue("Allow screen capture in Settings before capturing a screen region.");

        int maxAttempts = Math.Max(1, retries + 1);
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var result = await captureProvider.CaptureRegion(region, display, token);
                if (result.PngData.Length == 0 || result.PixelSize.Width < 1 || result.PixelSize.Height < 1)
                    throw new UserIssue("Captured region returned empty image data.");
                string url = WriteArtifact(result.PngData, "Region-Capture", "png");
                var captured = new CapturedRegion(url, region, result.PixelSize, display.Id, VisualGeometry.Sha256Hex(result.PngData), DateTimeOffset.Now);
                LastCapture = captured;
                LastArtifactURL = url;
                return captured;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                string message = error.Message.ToLowerInvariant();
                // Never retry a refused capture, an invalid crop or a display that changed.
                if (message.Contains("permission") || message.Contains("screen capture") || message.Contains("display") ||
                    message.Contains("crop") || attempt == maxAttempts - 1) throw;
                await sleep(TimeSpan.FromMilliseconds(50), token);
            }
        }
    }

    public DraftTransfer TransferCaptureToDraft(CapturedRegion capture, string recipient, string subject, string body, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var draft = MailDraftBuilder.WriteUnsentDraft(recipient, subject, body, capture.Url, "image/png", true,
            quotedAttachmentHashes, Path.Combine(EnsureOutputFolder(), "Drafts"));
        LastDraft = draft;
        LastArtifactURL = draft.DraftURL;
        return draft;
    }

    public async Task<(RecordedClip Clip, DraftTransfer? Draft)> RecordRegionVideo(CGRect normalizedRect, double duration, DesktopDisplay display,
        string? recipient = null, string? subject = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var region = VisualGeometry.ValidateNormalizedRect(normalizedRect);
        if (!captureProvider.HasPermission()) throw new UserIssue("Allow screen capture in Settings before recording a region.");
        string folder = EnsureOutputFolder();
        string destination = Path.Combine(folder, $"Region-Clip-{Guid.NewGuid().ToString("N")[..6]}.avi");
        var clip = await videoRecorder.RecordRegion(region, duration, display, destination, token);
        if (!File.Exists(clip.Url) || clip.FileSizeBytes <= 0 || !(clip.MeasuredDuration > 0))
            throw new UserIssue("Recorded clip could not be verified on disk.");
        LastClip = clip;
        LastArtifactURL = clip.Url;

        DraftTransfer? draft = null;
        if (recipient != null)
        {
            draft = MailDraftBuilder.WriteUnsentDraft(recipient, subject ?? "Region recording",
                $"Attached {clip.MeasuredDuration.ToString("0.00", CultureInfo.InvariantCulture)}s screen recording for review.",
                clip.Url, "video/x-msvideo", false, quotedAttachmentHashes, Path.Combine(folder, "Drafts"));
            LastDraft = draft;
        }
        return (clip, draft);
    }

    // Live discussion diagram

    public string StartLiveDiagram(string? title = null)
    {
        Diagram.Start(title);
        Timings.Detail("live diagram", Diagram.Title);
        return Wording.DiagramStarted;
    }

    public string StopLiveDiagram()
    {
        Diagram.Stop();
        Timings.Detail($"rev {Diagram.Revision}, {Diagram.Nodes.Count} nodes");
        return Wording.DiagramStopped;
    }

    public DiagramRevision IngestDiscussionTopic(string label, string? parent = null, string? colorHex = null, bool isSummary = false,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return Diagram.Ingest(label, parent, colorHex, isSummary);
    }

    public string ExportDiagram(DiagramExportFormat format, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string url = format == DiagramExportFormat.Excalidraw
            ? WriteArtifact(Diagram.ExcalidrawJSON(), "Live-Diagram", "excalidraw")
            : WriteArtifact(ChartArtRenderer.RenderPNG(new DiagramArt(Diagram)).Data, "Live-Diagram", "png");
        LastArtifactURL = url;
        return url;
    }

    // Countdown reference, freehand drawing and annotations that stay put

    public async Task<ReferenceSnapshot> RunCountdownAndCaptureReference(string subject, int seconds, CGRect region, DesktopDisplay display,
        Action<int>? onTick = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        int count = Math.Clamp(seconds, 0, 10);
        var intervals = new List<double>();
        var watch = Stopwatch.StartNew();
        for (int remaining = count; remaining >= 1; remaining--)
        {
            token.ThrowIfCancellationRequested();
            onTick?.Invoke(remaining);
            await sleep(TimeSpan.FromSeconds(1), token);
            intervals.Add(watch.Elapsed.TotalSeconds);
            watch.Restart();
        }
        var captured = await CaptureRegion(region, display, 0, token);
        var snapshot = new ReferenceSnapshot(Guid.NewGuid(), subject.Trim().Length == 0 ? "Subject" : subject, captured.CapturedAt,
            captured.Url, captured.PixelSize, count, intervals);
        Portrait.SetReference(snapshot);
        return snapshot;
    }

    public string DrawPortrait(string? subject = null, IReadOnlyList<PortraitFeature>? features = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Portrait.SetPortrait(subject, features ?? PortraitFeature.BasePortrait);
        return RenderPortraitArtifacts();
    }

    public string RevisePortrait(IReadOnlyList<PortraitFeature>? add = null, IReadOnlyList<PortraitFeatureKind>? remove = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Portrait.Revise(add, remove);
        return RenderPortraitArtifacts();
    }

    public CanvasAnnotation AddAnnotation(string text, CanvasAnnotation.AnnotationKind kind = CanvasAnnotation.AnnotationKind.Note, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return Portrait.AddAnnotation(text, kind);
    }

    public string SetAnnotationCapture(bool enabled)
    {
        Portrait.SetAnnotationCapture(enabled);
        Timings.Detail($"{Portrait.Annotations.Count} notes kept");
        return enabled ? Wording.NotesResumed : Wording.NotesStopped;
    }

    public string ExportPortraitSVG()
    {
        string url = WriteArtifact(Portrait.SvgData(), "Portrait-Vector", "svg");
        LastArtifactURL = url;
        return url;
    }

    /// Draws a clock on the freehand canvas with its hands at the given time and saves it as
    /// a picture and as an editable vector file. Returns the vector file.
    public string DrawClock(int hour = 10, int minute = 10, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Portrait.SetPortrait("Clock", PortraitFeature.ClockFace(hour, minute));
        RenderPortraitArtifacts();
        return ExportPortraitSVG();
    }

    string RenderPortraitArtifacts()
    {
        string url = WriteArtifact(ChartArtRenderer.RenderPNG(new PortraitArt(Portrait)).Data, "Portrait-Canvas", "png");
        LastArtifactURL = url;
        return url;
    }

    string EnsureOutputFolder()
    {
        if (customOutputDirectory != null)
        {
            Directory.CreateDirectory(customOutputDirectory);
            return customOutputDirectory;
        }
        if (sessionFolder != null) return sessionFolder;
        string directory = Path.Combine(Tools.AirglideOutputFolder(), "Visual-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(directory);
        return sessionFolder = directory;
    }

    string WriteArtifact(byte[] data, string prefix, string ext)
    {
        string url = Path.Combine(EnsureOutputFolder(), $"{prefix}-{Guid.NewGuid().ToString("N")[..6]}.{ext}");
        File.WriteAllBytes(url + ".tmp", data);
        File.Move(url + ".tmp", url, true);
        return url;
    }
}
