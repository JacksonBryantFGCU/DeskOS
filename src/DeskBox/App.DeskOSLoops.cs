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
            if (_deskOSBarPrefs.Island && _deskOSBar is not null)
            {
                QueueDeskOSIslandCard(DeskOSIsland.DailyCard(ranked, today));
            }
            else
            {
                DeskOSCommandRunner.Notify?.Invoke(DeskOSFormat(LocalizationService.T("DeskOS.Loops.Today"), three), true);
            }

            state.CardShownLocal = now;
            WriteDeskOSLoopsState(state);
            Log($"[DeskOS.Loops] Daily card: {three}");
            return;
        }

        if (state.StaleShownOn != today && now - card >= DeskOSLoopsStaleDelay &&
            DeskOSLoops.Stale(state.Loops, today).FirstOrDefault() is { } stale)
        {
            if (_deskOSBarPrefs.Island && _deskOSBar is not null)
            {
                QueueDeskOSIslandCard(DeskOSIsland.StaleCard(stale, today));
            }
            else
            {
                DeskOSCommandRunner.Notify?.Invoke(
                    DeskOSFormat(LocalizationService.T("DeskOS.Loops.Stale"), DeskOSLoops.ShortTitle(stale), DeskOSLoops.DaysUntouched(stale, today)),
                    true);
            }
            state.StaleShownOn = today;
            WriteDeskOSLoopsState(state);
            Log($"[DeskOS.Loops] Stale nudge: {stale.Id}");
        }
    }

    /// <summary>Alt+L: reopens the top-ranked open loop, or says there's nothing open.</summary>
    private void ResumeTopDeskOSLoop()
    {
        DeskOSLoops.Loop? top = RefreshDeskOSLoops(DateOnly.FromDateTime(DateTime.Now)).FirstOrDefault();
        if (top is null)
        {
            DeskOSCommandRunner.Notify?.Invoke(LocalizationService.T("DeskOS.Loops.NoneOpen"), false);
            return;
        }

        Log($"[DeskOS.Loops] Alt+L resume: {top.Id}");
        ResumeDeskOSLoop(top);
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
            if (_deskOSBarPrefs.Island && _deskOSBar is not null)
            {
                QueueDeskOSIslandCard(DeskOSIsland.MessageCard("↩", "Where you stopped", loop.ResumeNote, DeskOSIsland.Tone.Accent) with { Duration = TimeSpan.FromSeconds(10) });
            }
            else
            {
                DeskOSCommandRunner.Notify?.Invoke(DeskOSFormat(LocalizationService.T("DeskOS.Loops.WhereYouStopped"), loop.ResumeNote), true);
            }
        }
    }

    /// <summary>Runs "loop.ps1 &lt;command&gt; &lt;id&gt;" in the loops repo (snooze adds a date a week out).</summary>
    private void RunDeskOSLoopCommand(string command, DeskOSLoops.Loop loop)
    {
        var args = new List<string> { command, loop.Id };
        if (command == "snooze")
        {
            args.Add(DateOnly.FromDateTime(DateTime.Now).AddDays(7).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        }

        string label = command switch
        {
            "done" => $"Done: {DeskOSLoops.ShortTitle(loop)}",
            "snooze" => $"Snoozed a week: {DeskOSLoops.ShortTitle(loop)}",
            "park" => $"Parked: {DeskOSLoops.ShortTitle(loop)}",
            "drop" => $"Dropped: {DeskOSLoops.ShortTitle(loop)}",
            _ => DeskOSLoops.ShortTitle(loop),
        };
        RunDeskOSLoopScript(args, label);
    }

    /// <summary>Runs deskos\loop.ps1 with these arguments, then re-reads the list and reports back.</summary>
    private void RunDeskOSLoopScript(IReadOnlyList<string> loopArgs, string doneLabel)
    {
        string? repo = Path.GetDirectoryName(_deskOSLoops.Path ?? DeskOSLoops.FilePath());
        string script = repo is null ? string.Empty : Path.Combine(repo, "deskos", "loop.ps1");
        if (!File.Exists(script))
        {
            DeskOSCommandRunner.Notify?.Invoke(DeskOSFormat(LocalizationService.T("DeskOS.Cmd.Failed"), "deskos\\loop.ps1 not found"), false);
            return;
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
                foreach (string a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script }.Concat(loopArgs))
                {
                    psi.ArgumentList.Add(a);
                }

                using Process process = Process.Start(psi)!;
                string output = await process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();
                _deskOSLoops.WriteUtc = default; // re-read on the next tick
                bool ok = process.ExitCode == 0;
                string? summary = DeskOSCommandCatalog.SummarizeOutput(output);
                if (_deskOSBarPrefs.Island && _deskOSBar is not null)
                {
                    QueueDeskOSIslandCard(ok
                        ? DeskOSIsland.MessageCard("✓", doneLabel, summary, DeskOSIsland.Tone.Success)
                        : DeskOSIsland.MessageCard("✗", "Couldn't save the change", summary, DeskOSIsland.Tone.Danger));
                }
                else
                {
                    DeskOSCommandRunner.Notify?.Invoke(ok ? doneLabel : summary ?? doneLabel, ok);
                }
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
