#if DEBUG
using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;

namespace Airglide;

static class FileRevealChecks
{
    // The File Explorer windows open now, each with its folder and selected files, from the shell's own list.
    internal static List<(dynamic Window, string Folder, string[] Selected)> Explorers()
    {
        var found = new List<(dynamic, string, string[])>();
        if (Type.GetTypeFromProgID("Shell.Application") is not { } type) return found;
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic windows = shell.Windows();
        for (int i = 0, count = windows.Count; i < count; i++)
            try
            {
                dynamic window = windows.Item(i);
                if (window == null) continue;
                dynamic document = window.Document;
                string folder = document.Folder.Self.Path;
                dynamic items = document.SelectedItems();
                var selected = new string[(int)items.Count];
                for (int j = 0; j < selected.Length; j++) selected[j] = items.Item(j).Path;
                found.Add((window, folder, selected));
            }
            catch (Exception e) when (e is COMException or RuntimeBinderException or InvalidCastException or NullReferenceException) { }
        return found;
    }

    static async Task<(string[] Selected, int Windows)> Showing(string file, int milliseconds = 10000)
    {
        string folder = Path.GetDirectoryName(file)!;
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var open = Explorers().Where(item => string.Equals(Path.TrimEndingDirectorySeparator(item.Folder), folder,
                StringComparison.OrdinalIgnoreCase)).ToList();
            var selected = open.SelectMany(item => item.Selected).ToArray();
            if (selected.Contains(file, StringComparer.OrdinalIgnoreCase) || clock.ElapsedMilliseconds > milliseconds)
                return (selected, open.Count);
            await Task.Delay(200);
        }
    }

    // Closes the File Explorer windows that show a folder inside the scratch folder.
    internal static void CloseUnder(string scratch)
    {
        foreach (var (window, folder, _) in Explorers())
            if (folder.StartsWith(scratch, StringComparison.OrdinalIgnoreCase))
                try { window.Quit(); } catch (Exception e) when (e is COMException or RuntimeBinderException) { }
    }

    static Step Bars => new("bar", Title: "Visitors", Labels: new[] { "Mon", "Tue" }, Values: new[] { 40d, 90d });

    /// After an email draft, File Explorer shows its folder with the .eml selected, and a second file of the
    /// same folder is selected in that same window.
    [Check]
    static async Task AnEmailDraftIsSelectedInFileExplorer()
    {
        string scratch = Path.Combine(Path.GetTempPath(), "airglide-reveal-" + Guid.NewGuid().ToString("N"));
        string? before = Tools.OutputFolder;
        Tools.OutputFolder = scratch;
        try
        {
            var tools = new Tools();
            var chart = tools.Chart(Bars);
            string picture = tools.KeepChart(Bars, chart, ChartArtRenderer.RenderPNG(new ChartArt(chart)).Data);
            var draft = tools.DraftChart("reviewer@example.test");
            // What the conversation does once a chart draft is saved.
            Tools.RevealFile(draft.DraftURL);
            var (selected, windows) = await Showing(draft.DraftURL);
            Checks.Check(selected.Contains(draft.DraftURL, StringComparer.OrdinalIgnoreCase),
                $"After an email draft, File Explorer shows its folder with {Path.GetFileName(draft.DraftURL)} selected " +
                $"({windows} windows, selected: {string.Join(", ", selected.Select(Path.GetFileName))})");
            Tools.RevealFile(picture);
            (selected, windows) = await Showing(picture);
            Checks.Check(selected.Contains(picture, StringComparer.OrdinalIgnoreCase) && windows == 1,
                $"Another file of that folder is selected in the same File Explorer window ({windows} windows)");
        }
        finally
        {
            Tools.OutputFolder = before;
            CloseUnder(scratch);
            await Task.Delay(300);
            try { Directory.Delete(scratch, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// "Show my diagrams" selects the newest diagram, "show my files" the newest file of all, and a kind with
    /// nothing saved says so.
    [Check]
    static async Task ShowMyFilesSelectsTheNewestFileOfTheKindAskedFor()
    {
        string scratch = Path.Combine(Path.GetTempPath(), "airglide-show-" + Guid.NewGuid().ToString("N"));
        string? before = Tools.OutputFolder;
        Tools.OutputFolder = scratch;
        var bar = new Bar(new());
        try
        {
            var session = bar.Session;
            bar.Display.Screen = Forms.Screen.PrimaryScreen!.Bounds;
            var tools = new Tools();
            var chart = tools.Chart(Bars);
            byte[] png = ChartArtRenderer.RenderPNG(new ChartArt(chart)).Data;
            string picture = tools.KeepChart(Bars, chart, png);
            string visual = Path.Combine(scratch, "Visual-0a1b2c");
            Directory.CreateDirectory(visual);
            string older = Path.Combine(visual, "Live-Diagram-1a2b3c.png"), diagram = Path.Combine(visual, "Live-Diagram-4d5e6f.png");
            File.WriteAllBytes(older, png);
            File.WriteAllBytes(diagram, png);
            File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddMinutes(-3));
            File.SetLastWriteTimeUtc(diagram, DateTime.UtcNow.AddMinutes(-2));
            File.SetLastWriteTimeUtc(picture, DateTime.UtcNow.AddMinutes(-1));

            async Task<string> Say(string words)
            {
                session.Submit(words);
                await Checks.Until(() => session.Pending != null || !session.Running, 15000);
                return session.Current.Error ?? session.Reply?.Text ?? session.Status;
            }
            string reply = await Say("show my diagrams");
            var (selected, _) = await Showing(diagram);
            Checks.Check(reply == "Here are your diagrams" && selected.Contains(diagram, StringComparer.OrdinalIgnoreCase),
                $"“Show my diagrams” selects the newest diagram in File Explorer ({reply} · {string.Join(", ", selected.Select(Path.GetFileName))})");
            reply = await Say("show my files");
            (selected, _) = await Showing(picture);
            Checks.Check(reply == "Here are your files" && selected.Contains(picture, StringComparer.OrdinalIgnoreCase),
                $"“Show my files” selects the newest file of all ({reply} · {string.Join(", ", selected.Select(Path.GetFileName))})");
            reply = await Say("show my clocks");
            Checks.Check(reply == "No clocks yet. Say “draw a clock”, then “save the clock”.", $"A kind with nothing saved says so ({reply})");
        }
        finally
        {
            Tools.OutputFolder = before;
            bar.Dispose();
            CloseUnder(scratch);
            await Task.Delay(300);
            try { Directory.Delete(scratch, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
#endif
