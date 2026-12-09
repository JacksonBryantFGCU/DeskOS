using System.Diagnostics;
using DeskBox.Services;

namespace DeskBox;

/// <summary>
/// Open loops in the DeskOS status bar. Reads loops.json from the loops repo clone when it
/// changes, shows the next loop in the middle of the bar when no dev server is running,
/// and sends two toasts a day at most: "3 things today" at the first refresh of the day,
/// and, an hour later, one loop that has gone untouched for a week.
/// Done and Snooze run deskos\loop.ps1 in the repo, which commits and pushes the change.
/// </summary>
public partial class App
{
    private const string DeskOSLoopsStateFile = "deskos-loops.txt";
    private static readonly TimeSpan DeskOSLoopsStaleDelay = TimeSpan.FromHours(1);

    private sealed class DeskOSLoopsState
    {
        public string? Path;
        public DateTime WriteUtc;
        public List<DeskOSLoops.Loop> Loops = [];
        public DateTime? CardShownLocal;
        public DateOnly? StaleShownOn;
        public bool StateLoaded;
    }

    private readonly DeskOSLoopsState _deskOSLoops = new();

    /// <summary>Re-reads loops.json if it changed; returns the ranked active loops.</summary>
    private List<DeskOSLoops.Loop> RefreshDeskOSLoops(DateOnly today)
    {
        DeskOSLoopsState state = _deskOSLoops;
        try
        {
            string path = DeskOSLoops.FilePath();
            if (!File.Exists(path))
            {
                state.Loops = [];
                return [];
            }

            DateTime written = File.GetLastWriteTimeUtc(path);
            if (!string.Equals(path, state.Path, StringComparison.OrdinalIgnoreCase) || written != state.WriteUtc)
            {
                state.Path = path;
                state.WriteUtc = written;
                state.Loops = DeskOSLoops.Parse(File.ReadAllText(path));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"[DeskOS.Loops] Could not read loops.json: {ex.Message}");
        }

        List<DeskOSLoops.Loop> ranked = DeskOSLoops.Rank(state.Loops, today);
        NotifyDeskOSLoops(state, ranked, today);
        return ranked;
    }

    private void NotifyDeskOSLoops(DeskOSLoopsState state, List<DeskOSLoops.Loop> ranked, DateOnly today)
    {
        if (ranked.Count == 0)
        {
            return;
        }

        if (!state.StateLoaded)
        {
            ReadDeskOSLoopsState(state);
            state.StateLoaded = true;
        }

        DateTime now = DateTime.Now;
        if (state.CardShownLocal is not { } card || DateOnly.FromDateTime(card) != today)
        {
            string three = string.Join(" · ", ranked.Take(3).Select(DeskOSLoops.ShortTitle));
            DeskOSCommandRunner.Notify?.Invoke(DeskOSFormat(LocalizationService.T("DeskOS.Loops.Today"), three), true);
            state.CardShownLocal = now;
            WriteDeskOSLoopsState(state);
            Log($"[DeskOS.Loops] Daily card: {three}");
            return;
        }

        if (state.StaleShownOn != today && now - card >= DeskOSLoopsStaleDelay &&
            DeskOSLoops.Stale(state.Loops, today).FirstOrDefault() is { } stale)
        {
            DeskOSCommandRunner.Notify?.Invoke(
                DeskOSFormat(LocalizationService.T("DeskOS.Loops.Stale"), DeskOSLoops.ShortTitle(stale), DeskOSLoops.DaysUntouched(stale, today)),
                true);
            state.StaleShownOn = today;
            WriteDeskOSLoopsState(state);
            Log($"[DeskOS.Loops] Stale nudge: {stale.Id}");
        }
    }

    /// <summary>Opens what the loop's resume note lists: folders in VS Code, links in the browser.</summary>
    private void ResumeDeskOSLoop(DeskOSLoops.Loop loop)
    {
        foreach (string target in loop.Opens.Take(5))
        {
            if (DeskOSLoops.IsUrl(target))
            {
                OpenDeskOSUrl(target);
            }
            else if (Directory.Exists(target))
            {
                string folder = target;
                _ = Task.Run(() => DeskOSCommandRunner.RunAsync(DeskOSCommandCatalog.KindCode, folder));
            }
            else if (File.Exists(target))
            {
                OpenDeskOSUrl(target);
            }
        }

        if (loop.ResumeNote.Length > 0)
        {
            DeskOSCommandRunner.Notify?.Invoke(DeskOSFormat(LocalizationService.T("DeskOS.Loops.WhereYouStopped"), loop.ResumeNote), true);
        }
    }

    /// <summary>Runs "loop.ps1 &lt;command&gt; &lt;id&gt; [args]" in the loops repo, then re-reads the list.</summary>
    private void RunDeskOSLoopCommand(string command, DeskOSLoops.Loop loop)
    {
        string? path = _deskOSLoops.Path ?? DeskOSLoops.FilePath();
        string? repo = Path.GetDirectoryName(path);
        string script = repo is null ? string.Empty : Path.Combine(repo, "deskos", "loop.ps1");
        if (!File.Exists(script))
        {
            DeskOSCommandRunner.Notify?.Invoke(DeskOSFormat(LocalizationService.T("DeskOS.Cmd.Failed"), "deskos\\loop.ps1 not found"), false);
            return;
        }

        var args = new List<string> { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, command, loop.Id };
        if (command == "snooze")
        {
            args.Add(DateOnly.FromDateTime(DateTime.Now).AddDays(7).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var psi = new ProcessStartInfo("powershell.exe")
                {
                    WorkingDirectory = repo!,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                foreach (string a in args)
                {
                    psi.ArgumentList.Add(a);
                }

                using Process process = Process.Start(psi)!;
                string output = await process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();
                string? summary = DeskOSCommandCatalog.SummarizeOutput(output);
                DeskOSCommandRunner.Notify?.Invoke(
                    string.IsNullOrWhiteSpace(summary) ? DeskOSLoops.ShortTitle(loop) : summary,
                    process.ExitCode == 0);
                _deskOSLoops.WriteUtc = default; // re-read on the next tick
            }
            catch (Exception ex)
            {
                DeskOSCommandRunner.Notify?.Invoke(DeskOSFormat(LocalizationService.T("DeskOS.Cmd.Failed"), ex.Message), false);
            }
        });
    }

    private void OpenDeskOSLoopsFolder()
    {
        string? repo = Path.GetDirectoryName(_deskOSLoops.Path ?? DeskOSLoops.FilePath());
        if (repo is not null && Directory.Exists(repo))
        {
            _ = Task.Run(() => DeskOSCommandRunner.RunAsync(DeskOSCommandCatalog.KindCode, repo));
        }
    }

    private static string DeskOSLoopsStatePath() =>
        Path.Combine(DeskBoxDataPathService.Current.DataDirectory, DeskOSLoopsStateFile);

    private static void ReadDeskOSLoopsState(DeskOSLoopsState state)
    {
        try
        {
            string path = DeskOSLoopsStatePath();
            if (!File.Exists(path))
            {
                return;
            }

            foreach (string line in File.ReadAllLines(path))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                string key = line[..eq].Trim();
                string value = line[(eq + 1)..].Trim();
                if (key == "card" && DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime card))
                {
                    state.CardShownLocal = card;
                }
                else if (key == "stale" && DateOnly.TryParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateOnly stale))
                {
                    state.StaleShownOn = stale;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void WriteDeskOSLoopsState(DeskOSLoopsState state)
    {
        try
        {
            File.WriteAllText(
                DeskOSLoopsStatePath(),
                $"card={state.CardShownLocal?.ToString("o", System.Globalization.CultureInfo.InvariantCulture)}\n" +
                $"stale={state.StaleShownOn?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"[DeskOS.Loops] Could not save state: {ex.Message}");
        }
    }
}
