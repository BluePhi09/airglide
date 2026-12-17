using System.Globalization;

namespace Airglide;

/// What Airglide says after a built-in request, kept in one place so a change of wording is one edit and a check of
/// a spoken demo reads the same words. A reply is a short sentence a person would say, with no full stop at the end.
/// What it leaves out, such as counts, angles, sizes and file names, goes to the --timings log through Timings.Detail.
/// Errors are UserIssue messages and stay where they are thrown.
static class Wording
{
    // Voice

    public const string HearYou = "Yes, I can hear you";
    public const string ReadYou = "I can read your message";
    public const string Ready = "Ready when you are";

    // Click, point and type by name

    /// A control was pressed and the app was seen to change.
    public static string Pressed(string control, string app) => $"Pressed {control} in {app}";

    /// A control was pressed and nothing in the app was seen to change.
    public static string PressedUnchanged(string control, string app) => $"Pressed {control} in {app}, but nothing seemed to change";

    /// Text went into the focused field. Long text is not repeated.
    public static string Typed(string text, string app) => text.Length <= 40 ? $"Typed “{text}” in {app}" : $"Typed the text in {app}";

    // Live diagram

    public const string DiagramStarted = "Started a live diagram";
    public static string DiagramAdded(string label, string? parent) => parent == null ? $"Added {label}" : $"Added {label} under {parent}";
    public static string DiagramSummary(string label) => $"Added the summary {label}";
    /// A topic that was already in the diagram.
    public static string DiagramUpdated(string label) => $"Updated {label}";
    public static string DiagramRenamed(string from, string to) => $"Renamed {from} to {to}";
    public const string DiagramPicture = "Saved the diagram as a picture";
    public const string DiagramExcalidraw = "Saved the diagram as an Excalidraw file";
    public const string DiagramStopped = "Stopped the live diagram";

    // Clock

    public const string SquareDocument = "Made a new square document";
    public const string ClockDrawn = "Drew a clock";

    /// The time as the clock face shows it: twelve hours, with seconds only when there are some.
    public static string ClockSet(int hour, int minute, int second = 0) =>
        $"Set the clock to {(hour % 12 == 0 ? 12 : hour % 12)}:{minute:00}" + (second > 0 ? $":{second:00}" : "");

    public const string ClockTicks = "Added fine ticks";
    public static string SecondsHandMoved(int steps) => steps == 1 ? "Moved the seconds hand one second" : $"Moved the seconds hand {steps} seconds";
    public static string ClockSaved(string name) => $"Saved the clock as {name}";
    public const string ClockUnsaved = "The clock is not saved yet";
    public static string ClockReopened(string name, bool newer) => newer ? $"Reopened {name}, and the clock has newer changes" : $"Reopened {name}, and it matches the clock";
    public const string ClockUndone = "Undid the last change to the clock";

    // Email drafts, screenshots and recordings

    public static string ChartDrafted(string recipient) => $"Saved a draft email to {recipient} with the chart";
    public static string ScreenshotDrafted(string recipient) => $"Saved a draft email to {recipient} with the screenshot";
    public const string Screenshot = "Saved a screenshot of that part of the screen";
    public static string Recorded(double seconds) => $"Recorded {Seconds(seconds)} of the screen";
    public static string RecordedDrafted(double seconds, string recipient) => $"Recorded {Seconds(seconds)} of the screen and saved a draft email to {recipient}";
    public static string Reference(string? subject) => subject == null ? "Took a reference picture" : $"Took a reference picture of {subject}";

    // Portrait canvas

    public static string PortraitDrawn(string? subject) => subject == null ? "Drew a portrait" : $"Drew a portrait of {subject}";
    public static string PortraitChanged(string? subject) => subject == null ? "Changed the portrait" : $"Changed the portrait of {subject}";
    public const string PortraitUndone = "Undid the last portrait change";
    public static string NoteAdded(CanvasAnnotation.AnnotationKind kind) => kind switch
    {
        CanvasAnnotation.AnnotationKind.Task => "Added the task",
        CanvasAnnotation.AnnotationKind.Transcript => "Added the transcript line",
        _ => "Added the note"
    };
    public const string NotesStopped = "Stopped adding transcript lines and kept the notes so far";
    public const string NotesResumed = "Started adding transcript lines again";
    public const string RouteCleared = "Cleared the route overlay";

    // Selected text

    public const string RecipeRead = "Read the recipe from the selection. Say “list all the ingredients” to list them";
    public static string RowsRead(int count, string one, string many) => $"Read {count} {(count == 1 ? one : many)} from the selection";

    // Movie editor

    public static string Playhead(double seconds) => $"Moved the playhead to {Movie.Num(seconds)} {(seconds == 1 ? "second" : "seconds")}";
    public static string Trimmed(double seconds) => $"Trimmed the clip to {Movie.Num(Math.Round(seconds, 1))} seconds";
    public static string Adjusted(string setting, string value) => $"Set {setting} to {value}";
    public const string EditUndone = "Undid the last edit";
    public static string MovieSaved(string title) => $"Saved the movie as {title}";

    /// Several replies to one request as one sentence: "Moved the playhead to 4 seconds, set saturation to 150%".
    public static string Joined(IEnumerable<string> replies) =>
        string.Join(", ", replies.Where(reply => reply.Length > 0).Select((reply, index) => index == 0 || reply.Length < 2 || char.IsUpper(reply[1])
            ? reply : char.ToLowerInvariant(reply[0]) + reply[1..]));

    static string Seconds(double seconds)
    {
        double rounded = Math.Round(seconds, 1);
        return rounded == 1 ? "1 second" : rounded.ToString("0.#", CultureInfo.InvariantCulture) + " seconds";
    }
}
