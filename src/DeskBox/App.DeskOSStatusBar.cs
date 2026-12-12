using System.Diagnostics;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Views;
using Microsoft.UI.Dispatching;

namespace DeskBox;

/// <summary>
/// DeskOS status bar: keeps the bar's information fresh. Every couple of seconds it works
/// out which project you're on (from the window in front, the last Space you opened, or
/// Claude Code's folder), and reads dev servers, git, GitHub and Claude Code status.
/// Slow sources are polled less often: git every few seconds, GitHub every three minutes.
/// </summary>
public partial class App
{
    private const string DeskOSStatusBarStateFile = "deskos-statusbar.txt";
    private static readonly TimeSpan DeskOSBarTick = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DeskOSGitHubInterval = TimeSpan.FromMinutes(3);
    private const long DeskOSGitIdleTicks = 15; // ~30 s at the 2 s bar tick
    private const long DeskOSClaudeRescanTicks = 30; // ~60 s safety rescan beside the watcher
    private static readonly TimeSpan DeskOSClaudeRecent = TimeSpan.FromHours(12);

    private DeskOSStatusBarWindow? _deskOSBar;
    private DispatcherQueueTimer? _deskOSBarTimer;
    private int _deskOSBarRefreshing;
    private long _deskOSBarTicks;
    private string? _deskOSLastSpaceFolder;
    private readonly DeskOSBarState _deskOSBarState = new();

    private sealed class DeskOSBarState
    {
        public string? ProjectName;
        public string? ProjectFolder;
        public string? GitFolder;
        public DeskOSDevStatus.GitStatus? Git;
        public List<DeskOSDevStatus.DevServer> Servers = [];
        public string? GitHubFolder;
        public DateTime GitHubAtUtc;
        public DeskOSDevStatus.GitHubStatus? GitHub;
        public string? GitStamp;
        public long GitTick;
        public FileSystemWatcher? ClaudeWatcher;
        public string? ClaudeChangedFile;
        public long ClaudeScanTick;
        public string? ClaudeFile;
        public DateTime ClaudeFileWriteUtc;
        public List<string> ClaudeTail = [];
        public DeskOSDevStatus.ClaudeState? LastClaudeState;
        public DeskOSLoops.Loop? NextLoop;
        public string? NextLoopDue;
        public bool ServersSeen;
        public DeskOSIsland.Music? Music;
    }

    internal bool IsDeskOSStatusBarShown => _deskOSBar is not null;

    private void StartDeskOSStatusBar()
    {
        if (ReadDeskOSStatusBarEnabled())
        {
            ShowDeskOSStatusBar();
        }
    }

    internal void ToggleDeskOSStatusBar()
    {
        if (_deskOSBar is null)
        {
            ShowDeskOSStatusBar();
            WriteDeskOSStatusBarEnabled(true);
        }
        else
        {
            StopDeskOSStatusBar();
            WriteDeskOSStatusBarEnabled(false);
        }
    }

    private void ShowDeskOSStatusBar()
    {
        if (_deskOSBar is not null)
        {
            return;
        }

        try
        {
            EnsureDeskOSCommandRunner();
            var actions = new DeskOSStatusBarWindow.Actions(
                LocalizationService,
                folder => _ = Task.Run(() => DeskOSCommandRunner.RunAsync(DeskOSCommandCatalog.KindCode, folder)),
                folder => _ = Task.Run(() => DeskOSCommandRunner.RunAsync(DeskOSCommandCatalog.KindTerminal, folder)),
                folder => _ = Task.Run(async () =>
                {
                    await DeskOSCommandRunner.RunAsync(DeskOSCommandCatalog.KindPull, folder);
                    _deskOSBarState.GitFolder = null;
                }),
                OpenDeskOSUrl,
                StopDeskOSDevServer,
                path => _ = OpenDeskOSSpaceAsync(path),
                ResumeDeskOSLoop,
                RunDeskOSLoopCommand,
                OpenDeskOSLoopsFolder,
                () => _ = DeskOSMusicAsync(next: false),
                () => _ = DeskOSMusicAsync(next: true),
                SetDeskOSBarLook,
                ToggleDeskOSIsland,
                () => _deskOSBarPrefs.Island,
                () =>
                {
                    StopDeskOSStatusBar();
                    WriteDeskOSStatusBarEnabled(false);
                    DeskOSCommandRunner.Notify?.Invoke(LocalizationService.T("DeskOS.Bar.HiddenHint"), true);
                },
                version => OpenAppReleaseNotesWindow(version),
                () => _deskOSNewVersion = null,
                ToggleDeskOSBarMatch,
                () => _deskOSBarPrefs.MatchApp,
                (kind, folder) => _ = TryHandleDeskOSCommandAsync(DeskOSCommandCatalog.ActionId(kind, folder)),
                folder => DeskOSDevServerSupervisor.Shared.ForProject(folder));
            _deskOSBar = new DeskOSStatusBarWindow(actions, _deskOSBarPrefs.Look, _deskOSBarPrefs.MatchApp);
            _deskOSBar.Dock();
            _deskOSBar.Show(new DeskOSStatusBarWindow.Model(
                new DeskOSDevStatus.Snapshot(null, null, null, [], null, null),
                [],
                ReserveIslandSpace: _deskOSBarPrefs.Island));
            if (_deskOSBarPrefs.Island)
            {
                ShowDeskOSIsland();
            }

            _deskOSBarTimer = UiDispatcherQueue.CreateTimer();
            _deskOSBarTimer.Interval = DeskOSBarTick;
            _deskOSBarTimer.Tick += (_, _) => TickDeskOSStatusBar();
            _deskOSBarTimer.Start();
            TickDeskOSStatusBar();
            Log("[DeskOS.Bar] Started");
        }
        catch (Exception ex)
        {
            Log($"[DeskOS.Bar] Could not start: {ex}");
            StopDeskOSStatusBar();
        }
    }

    private void StopDeskOSStatusBar()
    {
        _deskOSBarTimer?.Stop();
        _deskOSBarTimer = null;
        CloseDeskOSIsland();
        StopDeskOSMusic();
        if (_deskOSBarState.ClaudeWatcher is { } watcher)
        {
            _deskOSBarState.ClaudeWatcher = null;
            watcher.Dispose();
        }
        if (_deskOSBar is { } bar)
        {
            _deskOSBar = null;
            try
            {
                bar.Undock();
                bar.Close();
            }
            catch (Exception ex)
            {
                Log($"[DeskOS.Bar] Close failed: {ex.Message}");
            }
        }
    }

    private void TickDeskOSStatusBar()
    {
        if (_deskOSBar is not { } bar)
        {
            return;
        }

        try
        {
            bar.Maintain();
            _deskOSIsland?.Maintain();
        }
        catch (Exception ex)
        {
            Log($"[DeskOS.Bar] Maintain failed: {ex.Message}");
        }

        if (Interlocked.Exchange(ref _deskOSBarRefreshing, 1) == 1)
        {
            return;
        }

        long tick = ++_deskOSBarTicks;
        string title = DeskOSAppBar.ForegroundTitle();
        _ = Task.Run(async () =>
        {
            try
            {
                DeskOSStatusBarWindow.Model model = await RefreshDeskOSStatusAsync(title, tick);
                List<DeskOSIsland.Card> cards = TakeDeskOSIslandCards();
                UiDispatcherQueue.TryEnqueue(() =>
                {
                    _deskOSBar?.Show(model);
                    UpdateDeskOSIsland(model, cards);
                });
            }
            catch (Exception ex)
            {
                Log($"[DeskOS.Bar] Refresh failed: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _deskOSBarRefreshing, 0);
            }
        });
    }

    private async Task<DeskOSStatusBarWindow.Model> RefreshDeskOSStatusAsync(string foregroundTitle, long tick)
    {
        DeskOSBarState state = _deskOSBarState;
        DeskOSCommandCatalog.Sources sources = DeskOSCommandProvider.Shared.GetSources();
        var projects = sources.Projects.Select(p => (p.Name, p.Path)).ToList();

        // Claude Code first: its folder is a fallback for the current project.
        RefreshDeskOSClaude(state, tick);
        DeskOSDevStatus.ClaudeSession? claude = state.ClaudeTail.Count > 0
            ? DeskOSDevStatus.ParseClaudeTranscriptTail(state.ClaudeTail, state.ClaudeFileWriteUtc, DateTime.UtcNow)
            : null;
        if (claude is not null && DateTime.UtcNow - claude.LastActivityUtc > DeskOSClaudeRecent)
        {
            claude = null;
        }

        NotifyDeskOSClaudeFinished(state, claude);
        CheckDeskOSSessionEnd(claude);

        // Which project you're on.
        if (DeskOSDevStatus.ProjectFromTitle(foregroundTitle, projects) is { } fromTitle)
        {
            state.ProjectName = fromTitle.Name;
            state.ProjectFolder = fromTitle.Path;
        }
        else if (state.ProjectFolder is null)
        {
            string? folder = _deskOSLastSpaceFolder ?? claude?.Folder ?? projects.FirstOrDefault().Path;
            if (folder is not null)
            {
                state.ProjectFolder = folder;
                state.ProjectName = Path.GetFileName(folder.TrimEnd('\\', '/'));
            }
        }

        if (tick % 2 == 1)
        {
            List<DeskOSDevStatus.DevServer> servers = DeskOSDevStatus.FilterDevServers(DeskOSPortScanner.ListListeners());
            NoteDeskOSServerChanges(state.ServersSeen ? state.Servers : null, servers);
            state.Servers = servers;
            state.ServersSeen = true;
        }

        string? project = state.ProjectFolder;
        bool projectChanged = !string.Equals(project, state.GitFolder, StringComparison.OrdinalIgnoreCase);
        // git status runs when the project changes, when .git changes (commit, stage,
        // checkout, fetch), and otherwise every ~30 seconds for edits in the working tree.
        string? stamp = project is null ? null : DeskOSDevStatus.GitStamp(project);
        bool gitDue = projectChanged ||
                      tick - state.GitTick >= DeskOSGitIdleTicks ||
                      (stamp is not null && !string.Equals(stamp, state.GitStamp, StringComparison.Ordinal));
        if (project is not null && gitDue)
        {
            state.GitFolder = project;
            state.GitStamp = stamp;
            state.GitTick = tick;
            state.Git = Directory.Exists(Path.Combine(project, ".git")) || File.Exists(Path.Combine(project, ".git"))
                ? await ReadDeskOSGitAsync(project)
                : null;
        }

        bool sameGitHubFolder = string.Equals(project, state.GitHubFolder, StringComparison.OrdinalIgnoreCase);
        if (project is not null &&
            (!sameGitHubFolder || DateTime.UtcNow - state.GitHubAtUtc > DeskOSGitHubInterval))
        {
            DeskOSDevStatus.GitHubStatus? before = state.GitHub;
            state.GitHubFolder = project;
            state.GitHubAtUtc = DateTime.UtcNow;
            if (state.Git is null)
            {
                state.GitHub = null;
            }
            else
            {
                (DeskOSDevStatus.GitHubStatus? github, bool failed) = await ReadDeskOSGitHubAsync(project);
                state.GitHub = DeskOSDevStatus.MergeGitHub(sameGitHubFolder ? state.GitHub : null, github, failed);
                if (failed)
                {
                    // Try again in a minute rather than waiting the full interval.
                    state.GitHubAtUtc = DateTime.UtcNow - DeskOSGitHubInterval + TimeSpan.FromMinutes(1);
                }
            }

            NoteDeskOSCiChange(before, state.GitHub, sameGitHubFolder);
        }

        var spaces = (sources.Spaces ?? []).Select(s => (s.Name, s.Path)).ToList();
        DeskOSLoops.Loop? nextLoop = null;
        if (tick % 5 == 1 || _deskOSLoops.Path is null || _deskOSLoops.WriteUtc == default)
        {
            DateOnly today = DateOnly.FromDateTime(DateTime.Now);
            state.NextLoop = RefreshDeskOSLoops(today).FirstOrDefault();
            state.NextLoopDue = state.NextLoop is null ? null : DeskOSLoops.DueText(state.NextLoop, today);
        }

        nextLoop = state.NextLoop;
        if (tick % 2 == 0)
        {
            state.Music = await ReadDeskOSMusicAsync();
        }

        return new DeskOSStatusBarWindow.Model(
            new DeskOSDevStatus.Snapshot(state.ProjectName, state.ProjectFolder, state.Git, state.Servers, state.GitHub, claude),
            spaces,
            nextLoop,
            state.NextLoopDue,
            state.Music,
            _deskOSBarPrefs.Island,
            _deskOSNewVersion);
    }

    /// <summary>Set for this session after an update; the bar shows it in the corner until dismissed.</summary>
    private string? _deskOSNewVersion;

    /// <summary>
    /// After an update: no release-notes window. The status bar shows the new version number in its
    /// corner (click it for the notes); without the bar, one quiet toast says it instead.
    /// </summary>
    private void NoteDeskOSUpdated(string version)
    {
        _deskOSNewVersion = version;
        if (!_deskOSBarPrefs.Enabled)
        {
            EnsureDeskOSCommandRunner();
            DeskOSCommandRunner.Notify?.Invoke(DeskOSFormat(LocalizationService.T("DeskOS.Bar.UpdatedTo"), version), false);
        }

        Log($"[Update] Updated to {version}; shown as the status bar version badge");
    }

    /// <summary>Remembers this version, saved right away when it changed so a quick restart doesn't see it as new again.</summary>
    private void SaveDeskOSLastRunVersion(string version)
    {
        bool changed = !string.Equals(SettingsService.Settings.Core.LastRunVersion, version, StringComparison.Ordinal);
        SettingsService.Settings.Core.LastRunVersion = version;
        if (changed)
        {
            _ = SettingsService.SaveAsync(notifySubscribers: false);
        }
        else
        {
            SettingsService.SaveDebounced(notifySubscribers: false);
        }
    }

    private static async Task<DeskOSDevStatus.GitStatus?> ReadDeskOSGitAsync(string folder)
    {
        string git = DeskOSCommandRunner.FindOnPath("git.exe") ?? "git";
        DeskOSCommandRunner.RunResult result = await DeskOSCommandRunner.RunHiddenAsync(
            git,
            ["--no-optional-locks", "-C", folder, "status", "--porcelain=v2", "--branch"],
            folder);
        return result.ExitCode == 0 ? DeskOSDevStatus.ParseGitStatus(result.Output) : null;
    }

    private static async Task<(DeskOSDevStatus.GitHubStatus? Status, bool Failed)> ReadDeskOSGitHubAsync(string folder)
    {
        string git = DeskOSCommandRunner.FindOnPath("git.exe") ?? "git";
        DeskOSCommandRunner.RunResult remote = await DeskOSCommandRunner.RunHiddenAsync(git, ["-C", folder, "remote", "get-url", "origin"], folder);
        string? repo = remote.ExitCode == 0 ? DeskOSDevStatus.ParseGitHubRemote(remote.Output) : null;
        string? gh = DeskOSCommandRunner.FindOnPath("gh.exe");
        if (repo is null || gh is null)
        {
            return (null, false);
        }

        DeskOSCommandRunner.RunResult prs = await DeskOSCommandRunner.RunHiddenAsync(
            gh,
            ["pr", "list", "--repo", repo, "--state", "open", "--limit", "100", "--json", "number"],
            folder);
        DeskOSCommandRunner.RunResult runs = await DeskOSCommandRunner.RunHiddenAsync(
            gh,
            ["run", "list", "--repo", repo, "--limit", "1", "--json", "status,conclusion,workflowName,url"],
            folder);
        if (prs.ExitCode != 0 && runs.ExitCode != 0)
        {
            Log($"[DeskOS.Bar] gh failed for {repo}: {DeskOSCommandCatalog.SummarizeOutput(prs.Error)}");
            return (null, true);
        }

        return (new DeskOSDevStatus.GitHubStatus(
            repo,
            prs.ExitCode == 0 ? DeskOSDevStatus.ParsePullRequestCount(prs.Output) : 0,
            runs.ExitCode == 0 ? DeskOSDevStatus.ParseLatestRun(runs.Output) : null,
            DateTime.UtcNow), false);
    }

    /// <summary>Finds the newest Claude Code transcript and reads its last lines when it changes.</summary>
    private static void RefreshDeskOSClaude(DeskOSBarState state, long tick)
    {
        try
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
            EnsureDeskOSClaudeWatcher(state, root);
            if (Interlocked.Exchange(ref state.ClaudeChangedFile, null) is { } changed && File.Exists(changed))
            {
                // The watcher saw a transcript being written: it is the newest one.
                state.ClaudeFile = changed;
            }
            else if (state.ClaudeFile is null ||
                     state.ClaudeWatcher is null ||
                     tick - state.ClaudeScanTick >= DeskOSClaudeRescanTicks)
            {
                state.ClaudeScanTick = tick;
                if (!Directory.Exists(root))
                {
                    return;
                }

                FileInfo? newest = new DirectoryInfo(root)
                    .EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
                    .Where(f => !f.FullName.Contains(Path.DirectorySeparatorChar + "subagents" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .FirstOrDefault();
                state.ClaudeFile = newest?.FullName;
            }

            if (state.ClaudeFile is null)
            {
                return;
            }

            DateTime written = File.GetLastWriteTimeUtc(state.ClaudeFile);
            if (written == state.ClaudeFileWriteUtc && state.ClaudeTail.Count > 0)
            {
                return;
            }

            state.ClaudeFileWriteUtc = written;
            state.ClaudeTail = ReadDeskOSTail(state.ClaudeFile, 256 * 1024);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Watches Claude Code's transcripts so the bar doesn't rescan the folder every tick.</summary>
    private static void EnsureDeskOSClaudeWatcher(DeskOSBarState state, string root)
    {
        if (state.ClaudeWatcher is not null || !Directory.Exists(root))
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(root, "*.jsonl")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                InternalBufferSize = 16 * 1024,
            };
            void OnChanged(object? sender, FileSystemEventArgs e)
            {
                if (!e.FullPath.Contains(Path.DirectorySeparatorChar + "subagents" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    Volatile.Write(ref state.ClaudeChangedFile, e.FullPath);
                }
            }

            watcher.Changed += OnChanged;
            watcher.Created += OnChanged;
            watcher.Error += (_, _) =>
            {
                // Overflow or the folder went away: fall back to scanning until rebuilt.
                if (Interlocked.Exchange(ref state.ClaudeWatcher, null) is { } broken)
                {
                    broken.Dispose();
                }
            };
            watcher.EnableRaisingEvents = true;
            state.ClaudeWatcher = watcher;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Log($"[DeskOS.Bar] Claude watcher unavailable: {ex.Message}");
        }
    }

    private static List<string> ReadDeskOSTail(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long start = Math.Max(0, stream.Length - maxBytes);
        stream.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(stream);
        string text = reader.ReadToEnd();
        List<string> lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (start > 0 && lines.Count > 0)
        {
            lines.RemoveAt(0); // partial first line
        }

        return lines;
    }

    /// <summary>A toast when Claude finishes, so you can look away while it works.</summary>
    private void NotifyDeskOSClaudeFinished(DeskOSBarState state, DeskOSDevStatus.ClaudeSession? claude)
    {
        DeskOSDevStatus.ClaudeState? now = claude?.State;
        DeskOSDevStatus.ClaudeState? before = state.LastClaudeState;
        state.LastClaudeState = now;
        if (before == DeskOSDevStatus.ClaudeState.Working &&
            now == DeskOSDevStatus.ClaudeState.Ready &&
            claude is not null &&
            DateTime.UtcNow - claude.LastActivityUtc < TimeSpan.FromMinutes(2))
        {
            if (_deskOSBarPrefs.Island)
            {
                QueueDeskOSIslandCard(DeskOSIsland.ClaudeFinishedCard(claude));
            }
            else
            {
                DeskOSCommandRunner.Notify?.Invoke(
                    DeskOSFormat(LocalizationService.T("DeskOS.Bar.ClaudeDone"), claude.Project ?? "Claude Code"),
                    true);
            }
        }
    }

    private static void OpenDeskOSUrl(string url)
    {
        try
        {
            using Process? _ = Process.Start(new ProcessStartInfo(DeskOSClaudeLinks.Route(url)) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log($"[DeskOS.Bar] Could not open {url}: {ex.Message}");
        }
    }

    private void StopDeskOSDevServer(DeskOSDevStatus.DevServer server)
    {
        try
        {
            using Process process = Process.GetProcessById(server.ProcessId);
            process.Kill(entireProcessTree: true);
            Log($"[DeskOS.Bar] Stopped {server.Process} pid={server.ProcessId} port={server.Port}");
            DeskOSCommandRunner.Notify?.Invoke(DeskOSFormat(LocalizationService.T("DeskOS.Bar.Stopped"), server.Process, server.Port), true);
        }
        catch (Exception ex)
        {
            DeskOSCommandRunner.Notify?.Invoke(DeskOSFormat(LocalizationService.T("DeskOS.Cmd.Failed"), ex.Message), false);
        }
    }

    private static string DeskOSStatusBarStatePath() =>
        Path.Combine(DeskBoxDataPathService.Current.DataDirectory, DeskOSStatusBarStateFile);

    /// <summary>The bar's saved choices: shown or hidden, its look, and the camera island.</summary>
    private sealed class DeskOSBarPrefs
    {
        public bool Enabled = true;
        public DeskOSGlassBackdrop.Look Look = DeskOSGlassBackdrop.Look.Glass;
        public bool Island = true;

        /// <summary>Take the color of the app under the bar; glass over the desktop. On by default.</summary>
        public bool MatchApp = true;
    }

    private DeskOSBarPrefs? _deskOSBarPrefsCache;

    // Read on first use: the data folder isn't known yet when App is constructed.
    private DeskOSBarPrefs _deskOSBarPrefs => _deskOSBarPrefsCache ??= ReadDeskOSBarPrefs();

    private static DeskOSBarPrefs ReadDeskOSBarPrefs()
    {
        var prefs = new DeskOSBarPrefs();
        try
        {
            string path = DeskOSStatusBarStatePath();
            if (!File.Exists(path))
            {
                return prefs;
            }

            foreach (string line in File.ReadAllLines(path))
            {
                string[] parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
                if (parts.Length != 2)
                {
                    continue;
                }

                switch (parts[0].ToLowerInvariant())
                {
                    case "enabled":
                        prefs.Enabled = !string.Equals(parts[1], "false", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "look" when Enum.TryParse(parts[1], ignoreCase: true, out DeskOSGlassBackdrop.Look look):
                        prefs.Look = look;
                        break;
                    case "island":
                        prefs.Island = !string.Equals(parts[1], "false", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "match":
                        prefs.MatchApp = !string.Equals(parts[1], "false", StringComparison.OrdinalIgnoreCase);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return prefs;
    }

    private void WriteDeskOSBarPrefs()
    {
        try
        {
            DeskOSBarPrefs p = _deskOSBarPrefs;
            File.WriteAllText(
                DeskOSStatusBarStatePath(),
                $"enabled={(p.Enabled ? "true" : "false")}\nlook={p.Look.ToString().ToLowerInvariant()}\nisland={(p.Island ? "true" : "false")}\nmatch={(p.MatchApp ? "true" : "false")}\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"[DeskOS.Bar] Could not save state: {ex.Message}");
        }
    }

    private bool ReadDeskOSStatusBarEnabled() => _deskOSBarPrefs.Enabled;

    private void WriteDeskOSStatusBarEnabled(bool enabled)
    {
        _deskOSBarPrefs.Enabled = enabled;
        WriteDeskOSBarPrefs();
    }

    private void ToggleDeskOSBarMatch()
    {
        _deskOSBarPrefs.MatchApp = !_deskOSBarPrefs.MatchApp;
        WriteDeskOSBarPrefs();
        _deskOSBar?.SetMatchApp(_deskOSBarPrefs.MatchApp);
    }

    private void SetDeskOSBarLook(DeskOSGlassBackdrop.Look look)
    {
        _deskOSBarPrefs.Look = look;
        WriteDeskOSBarPrefs();
        _deskOSBar?.ApplyLook(look);
    }
}
