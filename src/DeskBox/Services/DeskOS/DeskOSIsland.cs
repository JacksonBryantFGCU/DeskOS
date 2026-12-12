namespace DeskBox.Services;

/// <summary>
/// What the camera island shows. The island is a small pill under the webcam, in the middle
/// of the status bar. Idle, it shows one line (Claude working, the song playing, or the next
/// open loop). When something happens it grows for a few seconds into a card with a title,
/// a detail line and up to four buttons. Everything here is pure so it can be unit tested;
/// App.DeskOSIsland decides when events fire and DeskOSIslandWindow draws them.
/// </summary>
internal static class DeskOSIsland
{
    /// <summary>What a card's button does. The app maps each kind to an action.</summary>
    public enum ActionKind
    {
        OpenUrl,
        OpenFolderInCode,
        OpenTerminal,
        ResumeLoop,
        LoopDone,
        LoopSnooze,
        LoopPark,
        LoopDrop,
        SaveResumeNote,
        MusicPlayPause,
        MusicNext,
        RestartServers,
        OpenServerLog,
        Dismiss,
    }

    public sealed record IslandAction(string Label, ActionKind Kind, string? Argument = null);

    public enum Tone
    {
        Neutral,
        Accent,
        Success,
        Warning,
        Danger,
    }

    /// <summary>One expanded card. <see cref="AskText"/> adds a text box (used by the session-end prompt).</summary>
    public sealed record Card(
        string Key,
        string Glyph,
        string Title,
        string? Detail,
        Tone Tone,
        IReadOnlyList<IslandAction> Actions,
        TimeSpan Duration,
        string? AskText = null,
        string? LoopId = null);

    public sealed record Idle(string Glyph, string Text, Tone Tone, bool Pulse);

    public sealed record Music(string Title, string Artist, bool Playing);

    /// <summary>
    /// The one line the pill shows when nothing is happening, by priority: Claude working,
    /// Claude waiting on you (for 10 minutes after it finishes), music playing, the next loop,
    /// then the time.
    /// </summary>
    public static Idle PickIdle(
        DeskOSDevStatus.ClaudeSession? claude,
        Music? music,
        DeskOSLoops.Loop? nextLoop,
        DateTime nowLocal,
        DateTime nowUtc)
    {
        if (claude is { State: DeskOSDevStatus.ClaudeState.Working })
        {
            return new Idle("✳", Short(claude.Project ?? "Claude") + " · working", Tone.Accent, true);
        }

        if (claude is { State: DeskOSDevStatus.ClaudeState.Ready } ready && nowUtc - ready.LastActivityUtc < TimeSpan.FromMinutes(10))
        {
            return new Idle("✳", Short(ready.Project ?? "Claude") + " · your turn", Tone.Success, false);
        }

        if (music is { Playing: true } song && song.Title.Length > 0)
        {
            string text = song.Artist.Length > 0 ? $"{song.Title} · {song.Artist}" : song.Title;
            return new Idle("♪", Short(text, 34), Tone.Neutral, false);
        }

        if (nextLoop is not null)
        {
            return new Idle("●", "Next · " + DeskOSLoops.ShortTitle(nextLoop), Tone.Neutral, false);
        }

        return new Idle("", nowLocal.ToString("ddd h:mm", System.Globalization.CultureInfo.CurrentCulture), Tone.Neutral, false);
    }

    /// <summary>Dev servers that appeared or went away since the last scan, keyed by port.</summary>
    public static (List<DeskOSDevStatus.DevServer> Started, List<DeskOSDevStatus.DevServer> Stopped) DiffServers(
        IReadOnlyList<DeskOSDevStatus.DevServer>? before,
        IReadOnlyList<DeskOSDevStatus.DevServer> after)
    {
        if (before is null)
        {
            return ([], []); // first scan: nothing "happened"
        }

        var oldPorts = before.Select(s => s.Port).ToHashSet();
        var newPorts = after.Select(s => s.Port).ToHashSet();
        return (
            after.Where(s => !oldPorts.Contains(s.Port)).ToList(),
            before.Where(s => !newPorts.Contains(s.Port)).ToList());
    }

    /// <summary>A finished CI run worth a card: a run that just completed, or a new run's result.</summary>
    public static bool CiJustFinished(DeskOSDevStatus.CiRun? before, DeskOSDevStatus.CiRun? after, bool sameRepo)
    {
        if (!sameRepo || after is not { Status: "completed" } || after.Conclusion is null or "skipped" or "neutral")
        {
            return false;
        }

        if (before is null)
        {
            return false; // first look at this repo: old news
        }

        return before.Status != "completed" ||
               !string.Equals(before.Url, after.Url, StringComparison.Ordinal);
    }

    /// <summary>The loop a Claude Code session belongs to: same folder, or a loop id that starts with the folder name.</summary>
    public static DeskOSLoops.Loop? LoopForFolder(IEnumerable<DeskOSLoops.Loop> loops, string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return null;
        }

        string trimmed = folder.TrimEnd('\\', '/');
        string name = Path.GetFileName(trimmed).ToLowerInvariant();
        List<DeskOSLoops.Loop> active = loops.Where(l => l.Status is "now" or "parked").ToList();
        return active.FirstOrDefault(l => l.Opens.Any(o => string.Equals(o.TrimEnd('\\', '/'), trimmed, StringComparison.OrdinalIgnoreCase)))
            ?? (name.Length >= 3 ? active.FirstOrDefault(l => l.Id.StartsWith(name, StringComparison.OrdinalIgnoreCase)) : null);
    }

    /// <summary>
    /// Whether to ask "where did you stop?": the session was seen working in this run of DeskOS,
    /// has been quiet for 30 minutes (but not more than 3 hours), and hasn't been asked about yet.
    /// </summary>
    public static bool ShouldAskWhereYouStopped(
        DeskOSDevStatus.ClaudeSession? claude,
        bool sawItWorking,
        bool alreadyAsked,
        DateTime nowUtc)
    {
        if (claude is not { State: DeskOSDevStatus.ClaudeState.Ready } || !sawItWorking || alreadyAsked)
        {
            return false;
        }

        TimeSpan quiet = nowUtc - claude.LastActivityUtc;
        return quiet >= TimeSpan.FromMinutes(30) && quiet <= TimeSpan.FromHours(3);
    }

    /// <summary>"Today: Portfolio · ace-ai · DeskOS" card, with Resume for the first one.</summary>
    public static Card DailyCard(IReadOnlyList<DeskOSLoops.Loop> ranked, DateOnly today)
    {
        DeskOSLoops.Loop first = ranked[0];
        string detail = string.Join("\n", ranked.Take(3).Select((l, i) =>
        {
            string due = DeskOSLoops.DueText(l, today) is { } d ? $"  ({d})" : string.Empty;
            return $"{i + 1}. {DeskOSLoops.ShortTitle(l)}: {Short(l.NextStep, 60)}{due}";
        }));
        return new Card(
            "loops-daily",
            "☀",
            "3 things today",
            detail,
            Tone.Accent,
            [new IslandAction("Start #1", ActionKind.ResumeLoop, first.Id), new IslandAction("Later", ActionKind.Dismiss)],
            TimeSpan.FromSeconds(14),
            LoopId: first.Id);
    }

    public static Card StaleCard(DeskOSLoops.Loop loop, DateOnly today) => new(
        "loops-stale-" + loop.Id,
        "⏳",
        $"{DeskOSLoops.ShortTitle(loop)}: untouched {DeskOSLoops.DaysUntouched(loop, today)} days",
        "Next step: " + Short(loop.NextStep, 80),
        Tone.Warning,
        [
            new IslandAction("Do it now", ActionKind.ResumeLoop, loop.Id),
            new IslandAction("Snooze", ActionKind.LoopSnooze, loop.Id),
            new IslandAction("Park", ActionKind.LoopPark, loop.Id),
            new IslandAction("Drop", ActionKind.LoopDrop, loop.Id),
        ],
        TimeSpan.FromSeconds(20),
        LoopId: loop.Id);

    public static Card ClaudeFinishedCard(DeskOSDevStatus.ClaudeSession claude)
    {
        var actions = new List<IslandAction>();
        if (claude.Folder is { } folder)
        {
            actions.Add(new IslandAction("Terminal", ActionKind.OpenTerminal, folder));
            actions.Add(new IslandAction("VS Code", ActionKind.OpenFolderInCode, folder));
        }

        string detail = claude.ContextTokens > 0
            ? $"{claude.Model ?? "Claude"} · {DeskOSDevStatus.FormatTokens(claude.ContextTokens)} of context"
            : claude.Model ?? "It's your turn";
        return new Card("claude-done", "✳", $"Claude finished in {claude.Project ?? "your project"}", detail, Tone.Success, actions, TimeSpan.FromSeconds(8));
    }

    public static Card ServerCard(DeskOSDevStatus.DevServer server, bool started) => started
        ? new Card(
            "server-" + server.Port,
            "●",
            $"{server.Process} is running on :{server.Port}",
            $"http://localhost:{server.Port}",
            Tone.Success,
            [new IslandAction("Open", ActionKind.OpenUrl, $"http://localhost:{server.Port}")],
            TimeSpan.FromSeconds(6))
        : new Card(
            "server-" + server.Port,
            "○",
            $"{server.Process} on :{server.Port} stopped",
            null,
            Tone.Neutral,
            [],
            TimeSpan.FromSeconds(4));

    public static Card CiCard(string repo, DeskOSDevStatus.CiRun run)
    {
        bool passed = run.Conclusion == "success";
        var actions = new List<IslandAction>();
        if (run.Url is { } url)
        {
            actions.Add(new IslandAction("Open run", ActionKind.OpenUrl, url));
        }

        return new Card(
            "ci-" + repo,
            passed ? "✓" : "✗",
            passed ? $"CI passed · {RepoName(repo)}" : $"CI failed · {RepoName(repo)}",
            run.Workflow,
            passed ? Tone.Success : Tone.Danger,
            actions,
            TimeSpan.FromSeconds(passed ? 6 : 12));
    }

    public static Card WhereYouStoppedCard(DeskOSLoops.Loop loop, string project) => new(
        "session-end-" + loop.Id,
        "✎",
        $"Done with {project} for now?",
        $"Save where you stopped on \"{DeskOSLoops.ShortTitle(loop)}\" so it's easy to pick up.",
        Tone.Accent,
        [new IslandAction("Save", ActionKind.SaveResumeNote, loop.Id), new IslandAction("Not now", ActionKind.Dismiss)],
        TimeSpan.FromSeconds(60),
        AskText: "Where did you stop? What's next?",
        LoopId: loop.Id);

    /// <summary>A dev server DeskOS started stopped without being asked: why, with Restart and Show log.</summary>
    public static Card ServerCrashCard(DeskOSDevServers.Info info) => new(
        "server-crash-" + info.Spec.Key,
        "!",
        $"{info.Spec.Name} crashed in {Short(info.Spec.Project)}",
        info.LastLine ?? info.Spec.Command,
        Tone.Danger,
        [
            new IslandAction("Restart", ActionKind.RestartServers, info.Spec.ProjectFolder),
            new IslandAction("Show log", ActionKind.OpenServerLog, info.LogPath),
        ],
        TimeSpan.FromSeconds(12));

    public static Card MessageCard(string glyph, string title, string? detail, Tone tone) =>
        new("message-" + title, glyph, title, detail, tone, [], TimeSpan.FromSeconds(4));

    public static string Short(string text, int max = 28) =>
        text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";

    private static string RepoName(string repo)
    {
        int slash = repo.LastIndexOf('/');
        return slash >= 0 ? repo[(slash + 1)..] : repo;
    }
}
