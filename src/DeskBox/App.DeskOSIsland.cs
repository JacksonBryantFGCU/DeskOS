using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Views;

namespace DeskBox;

/// <summary>
/// The camera island's app side: turns what the status bar notices (Claude finishing, dev
/// servers starting and stopping, CI results, the daily loops card, stale loops, a Claude Code
/// session going quiet) into island cards, keeps the idle line current, and carries out the
/// cards' buttons. It also reads the two extra things the bar shows: what's playing and
/// memory/battery. Cards are queued from the refresh thread and shown on the UI thread.
/// </summary>
public partial class App
{
    private DeskOSIslandWindow? _deskOSIsland;
    private readonly List<DeskOSIsland.Card> _deskOSIslandPending = [];
    private DeskOSStatusBarWindow.Model? _deskOSLastModel;
    private string? _deskOSClaudeSawWorking;
    private readonly HashSet<string> _deskOSClaudeAsked = new(StringComparer.OrdinalIgnoreCase);
    private MusicSessionService? _deskOSMusic;
    private string? _deskOSMusicSessionId;

    // ------------------------------------------------------------------ window

    private void ShowDeskOSIsland()
    {
        if (_deskOSIsland is not null)
        {
            return;
        }

        try
        {
            _deskOSIsland = new DeskOSIslandWindow(new DeskOSIslandWindow.Callbacks(HandleDeskOSIslandAction, DeskOSIslandPeek));
            _deskOSIsland.Dock();
            Log("[DeskOS.Island] Started");
        }
        catch (Exception ex)
        {
            Log($"[DeskOS.Island] Could not start: {ex}");
            _deskOSIsland = null;
        }
    }

    private void CloseDeskOSIsland()
    {
        if (_deskOSIsland is { } island)
        {
            _deskOSIsland = null;
            try
            {
                island.Shutdown();
            }
            catch (Exception ex)
            {
                Log($"[DeskOS.Island] Close failed: {ex.Message}");
            }
        }
    }

    private void ToggleDeskOSIsland()
    {
        _deskOSBarPrefs.Island = !_deskOSBarPrefs.Island;
        WriteDeskOSBarPrefs();
        if (_deskOSBarPrefs.Island)
        {
            ShowDeskOSIsland();
        }
        else
        {
            CloseDeskOSIsland();
        }
    }

    // ------------------------------------------------------------------ cards

    /// <summary>Queues a card from any thread; it shows on the next bar refresh.</summary>
    private void QueueDeskOSIslandCard(DeskOSIsland.Card card)
    {
        lock (_deskOSIslandPending)
        {
            _deskOSIslandPending.RemoveAll(c => c.Key == card.Key);
            _deskOSIslandPending.Add(card);
        }
    }

    private List<DeskOSIsland.Card> TakeDeskOSIslandCards()
    {
        lock (_deskOSIslandPending)
        {
            List<DeskOSIsland.Card> cards = [.. _deskOSIslandPending];
            _deskOSIslandPending.Clear();
            return cards;
        }
    }

    /// <summary>On the UI thread after each refresh: the idle line, then any new cards.</summary>
    private void UpdateDeskOSIsland(DeskOSStatusBarWindow.Model model, List<DeskOSIsland.Card> cards)
    {
        _deskOSLastModel = model;
        if (_deskOSIsland is not { } island)
        {
            // Island off: important cards still reach you as toasts.
            foreach (DeskOSIsland.Card card in cards.Where(c => c.AskText is null))
            {
                DeskOSCommandRunner.Notify?.Invoke(card.Detail is { Length: > 0 } d ? $"{card.Title}: {d.Split('\n')[0]}" : card.Title, card.Tone != DeskOSIsland.Tone.Danger);
            }

            return;
        }

        island.SetIdle(DeskOSIsland.PickIdle(model.Status.Claude, model.Music, model.NextLoop, DateTime.Now, DateTime.UtcNow));
        foreach (DeskOSIsland.Card card in cards)
        {
            island.Show(card);
        }
    }

    /// <summary>Hover or click on the idle pill: a closer look at whatever it's showing.</summary>
    private DeskOSIsland.Card? DeskOSIslandPeek()
    {
        if (_deskOSLastModel is not { } model)
        {
            return null;
        }

        if (model.Status.Claude is { } claude &&
            (claude.State == DeskOSDevStatus.ClaudeState.Working || DateTime.UtcNow - claude.LastActivityUtc < TimeSpan.FromMinutes(10)))
        {
            DeskOSIsland.Card card = DeskOSIsland.ClaudeFinishedCard(claude);
            string title = claude.State == DeskOSDevStatus.ClaudeState.Working
                ? $"Claude is working in {claude.Project ?? "your project"}"
                : $"Claude is waiting for you in {claude.Project ?? "your project"}";
            return card with { Key = "peek", Title = title, Tone = claude.State == DeskOSDevStatus.ClaudeState.Working ? DeskOSIsland.Tone.Accent : DeskOSIsland.Tone.Success };
        }

        var actions = new List<DeskOSIsland.IslandAction>();
        if (model.Music is { Title.Length: > 0 } music && music.Playing)
        {
            actions.Add(new DeskOSIsland.IslandAction("Pause", DeskOSIsland.ActionKind.MusicPlayPause));
            actions.Add(new DeskOSIsland.IslandAction("Next", DeskOSIsland.ActionKind.MusicNext));
            return new DeskOSIsland.Card("peek", "♪", music.Title, music.Artist, DeskOSIsland.Tone.Neutral, actions, TimeSpan.Zero);
        }

        if (model.NextLoop is { } loop)
        {
            DateOnly today = DateOnly.FromDateTime(DateTime.Now);
            string? due = DeskOSLoops.DueText(loop, today);
            actions.Add(new DeskOSIsland.IslandAction("Resume", DeskOSIsland.ActionKind.ResumeLoop, loop.Id));
            actions.Add(new DeskOSIsland.IslandAction("Done", DeskOSIsland.ActionKind.LoopDone, loop.Id));
            actions.Add(new DeskOSIsland.IslandAction("Snooze", DeskOSIsland.ActionKind.LoopSnooze, loop.Id));
            return new DeskOSIsland.Card(
                "peek",
                "●",
                "Next: " + loop.Title,
                loop.NextStep + (due is null ? string.Empty : $"  ·  {due}"),
                due is null ? DeskOSIsland.Tone.Neutral : DeskOSIsland.Tone.Warning,
                actions,
                TimeSpan.Zero,
                LoopId: loop.Id);
        }

        return new DeskOSIsland.Card(
            "peek",
            "✓",
            "Nothing waiting",
            "No active loops. Add one from the Loops widget or the command bar.",
            DeskOSIsland.Tone.Success,
            [],
            TimeSpan.Zero);
    }

    private void HandleDeskOSIslandAction(DeskOSIsland.Card card, DeskOSIsland.IslandAction action, string text)
    {
        DeskOSLoops.Loop? loop = action.Argument is { } id ? _deskOSLoops.Loops.FirstOrDefault(l => l.Id == id) : null;
        switch (action.Kind)
        {
            case DeskOSIsland.ActionKind.OpenUrl when action.Argument is { } url:
                OpenDeskOSUrl(url);
                break;
            case DeskOSIsland.ActionKind.OpenFolderInCode when action.Argument is { } folder:
                _ = Task.Run(() => DeskOSCommandRunner.RunAsync(DeskOSCommandCatalog.KindCode, folder));
                break;
            case DeskOSIsland.ActionKind.OpenTerminal when action.Argument is { } folder:
                _ = Task.Run(() => DeskOSCommandRunner.RunAsync(DeskOSCommandCatalog.KindTerminal, folder));
                break;
            case DeskOSIsland.ActionKind.ResumeLoop when loop is not null:
                ResumeDeskOSLoop(loop);
                break;
            case DeskOSIsland.ActionKind.LoopDone when loop is not null:
                RunDeskOSLoopCommand("done", loop);
                break;
            case DeskOSIsland.ActionKind.LoopSnooze when loop is not null:
                RunDeskOSLoopCommand("snooze", loop);
                break;
            case DeskOSIsland.ActionKind.LoopPark when loop is not null:
                RunDeskOSLoopCommand("park", loop);
                break;
            case DeskOSIsland.ActionKind.LoopDrop when loop is not null:
                RunDeskOSLoopCommand("drop", loop);
                break;
            case DeskOSIsland.ActionKind.SaveResumeNote when loop is not null && text.Length > 0:
                RunDeskOSLoopScript(["touch", loop.Id, "--resume", text], "Saved where you stopped");
                break;
            case DeskOSIsland.ActionKind.MusicPlayPause:
                _ = DeskOSMusicAsync(next: false);
                break;
            case DeskOSIsland.ActionKind.MusicNext:
                _ = DeskOSMusicAsync(next: true);
                break;
            default:
                Log($"[DeskOS.Island] Nothing to do for {action.Kind} on {card.Key}");
                break;
        }
    }

    // ------------------------------------------------------------------ events

    private void NoteDeskOSServerChanges(IReadOnlyList<DeskOSDevStatus.DevServer>? before, IReadOnlyList<DeskOSDevStatus.DevServer> after)
    {
        if (!_deskOSBarPrefs.Island)
        {
            return;
        }

        (List<DeskOSDevStatus.DevServer> started, List<DeskOSDevStatus.DevServer> stopped) = DeskOSIsland.DiffServers(before, after);
        foreach (DeskOSDevStatus.DevServer server in started.Take(2))
        {
            QueueDeskOSIslandCard(DeskOSIsland.ServerCard(server, started: true));
        }

        foreach (DeskOSDevStatus.DevServer server in stopped.Take(2))
        {
            QueueDeskOSIslandCard(DeskOSIsland.ServerCard(server, started: false));
        }
    }

    private void NoteDeskOSCiChange(DeskOSDevStatus.GitHubStatus? before, DeskOSDevStatus.GitHubStatus? after, bool sameRepo)
    {
        if (after is { LatestRun: { } run } &&
            DeskOSIsland.CiJustFinished(before?.LatestRun, run, sameRepo && before?.Repo == after.Repo))
        {
            QueueDeskOSIslandCard(DeskOSIsland.CiCard(after.Repo, run));
        }
    }

    /// <summary>"Done with ace-ai for now?" once a Claude Code session in a loop's project goes quiet.</summary>
    private void CheckDeskOSSessionEnd(DeskOSDevStatus.ClaudeSession? claude)
    {
        string? file = _deskOSBarState.ClaudeFile;
        if (claude is null || file is null)
        {
            return;
        }

        if (claude.State == DeskOSDevStatus.ClaudeState.Working)
        {
            _deskOSClaudeSawWorking = file;
            return;
        }

        string askedKey = file + "|" + claude.LastActivityUtc.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
        if (!DeskOSIsland.ShouldAskWhereYouStopped(
                claude,
                sawItWorking: string.Equals(_deskOSClaudeSawWorking, file, StringComparison.OrdinalIgnoreCase),
                alreadyAsked: _deskOSClaudeAsked.Contains(askedKey),
                DateTime.UtcNow))
        {
            return;
        }

        _deskOSClaudeAsked.Add(askedKey);
        if (DeskOSIsland.LoopForFolder(_deskOSLoops.Loops, claude.Folder) is { } loop && _deskOSBarPrefs.Island)
        {
            QueueDeskOSIslandCard(DeskOSIsland.WhereYouStoppedCard(loop, claude.Project ?? DeskOSLoops.ShortTitle(loop)));
            Log($"[DeskOS.Island] Asked where you stopped on {loop.Id}");
        }
    }

    // ------------------------------------------------------------------ system and music

    private static DeskOSStatusBarWindow.SystemInfo? ReadDeskOSSystemInfo()
    {
        try
        {
            var memory = new CustomWidgetNativeMetrics.MemoryStatusEx { dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<CustomWidgetNativeMetrics.MemoryStatusEx>() };
            int memoryPercent = CustomWidgetNativeMetrics.GlobalMemoryStatusEx(ref memory) ? (int)memory.dwMemoryLoad : 0;
            int? battery = null;
            bool charging = false;
            if (CustomWidgetNativeMetrics.GetSystemPowerStatus(out CustomWidgetNativeMetrics.SystemPowerStatus power) &&
                (power.BatteryFlag & 128) == 0 && power.BatteryFlag != 255 && power.BatteryLifePercent <= 100)
            {
                battery = power.BatteryLifePercent;
                charging = power.ACLineStatus == 1;
            }

            return new DeskOSStatusBarWindow.SystemInfo(memoryPercent, battery, charging);
        }
        catch (Exception ex)
        {
            Log($"[DeskOS.Bar] System info failed: {ex.Message}");
            return null;
        }
    }

    private async Task<DeskOSIsland.Music?> ReadDeskOSMusicAsync()
    {
        try
        {
            _deskOSMusic ??= new MusicSessionService();
            Task<MusicSessionInfo?> read = _deskOSMusic.GetCurrentSessionInfoAsync();
            if (await Task.WhenAny(read, Task.Delay(1500)) != read)
            {
                return _deskOSBarState.Music;
            }

            MusicSessionInfo? info = await read;
            _deskOSMusicSessionId = info?.SessionId;
            return info is null || info.Title.Length == 0
                ? null
                : new DeskOSIsland.Music(info.Title, info.Artist, info.PlaybackState == MusicPlaybackState.Playing);
        }
        catch (Exception ex)
        {
            Log($"[DeskOS.Bar] Music read failed: {ex.Message}");
            return null;
        }
    }

    private async Task DeskOSMusicAsync(bool next)
    {
        try
        {
            if (_deskOSMusic is not { } music)
            {
                return;
            }

            _ = next
                ? await music.TryNextAsync(_deskOSMusicSessionId)
                : await music.TryTogglePlayPauseAsync(_deskOSMusicSessionId);
        }
        catch (Exception ex)
        {
            Log($"[DeskOS.Bar] Music control failed: {ex.Message}");
        }
    }

    private void StopDeskOSMusic()
    {
        try
        {
            _deskOSMusic?.Dispose();
        }
        catch
        {
        }

        _deskOSMusic = null;
    }
}
