using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>What the camera island shows and when it speaks up.</summary>
public sealed class DeskOSIslandTests
{
    private static readonly DateTime NowUtc = new(2026, 12, 9, 18, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime NowLocal = new(2026, 12, 9, 13, 0, 0);
    private static readonly DateOnly Today = new(2026, 12, 9);

    private static DeskOSDevStatus.ClaudeSession Claude(DeskOSDevStatus.ClaudeState state, TimeSpan ago, string? folder = @"C:\Users\jackb\Documents\ace-ai") =>
        new(state, "ace-ai", folder, "Opus 5.5", 86_000, NowUtc - ago);

    private static DeskOSLoops.Loop Loop(string id, string? path = null, string status = "now", string touched = "2026-12-09", string? due = null) =>
        new(id, id + ": outcome", "Project", status, "do the " + id + " step", due is null ? null : DateOnly.Parse(due), DateOnly.Parse(touched), null, "", path is null ? Array.Empty<string>() : new[] { path });

    [Fact]
    public void PickIdle_PrefersClaudeWorking_ThenYourTurn_ThenMusic_ThenNextLoop_ThenTime()
    {
        var music = new DeskOSIsland.Music("Clair de Lune", "Debussy", true);
        DeskOSLoops.Loop loop = Loop("portfolio");

        DeskOSIsland.Idle working = DeskOSIsland.PickIdle(Claude(DeskOSDevStatus.ClaudeState.Working, TimeSpan.Zero), music, loop, NowLocal, NowUtc);
        Assert.Equal("ace-ai · working", working.Text);
        Assert.True(working.Pulse);

        Assert.Equal("ace-ai · your turn", DeskOSIsland.PickIdle(Claude(DeskOSDevStatus.ClaudeState.Ready, TimeSpan.FromMinutes(2)), music, loop, NowLocal, NowUtc).Text);
        Assert.Equal("Clair de Lune · Debussy", DeskOSIsland.PickIdle(Claude(DeskOSDevStatus.ClaudeState.Ready, TimeSpan.FromHours(1)), music, loop, NowLocal, NowUtc).Text);
        Assert.Equal("Next · portfolio", DeskOSIsland.PickIdle(null, music with { Playing = false }, loop, NowLocal, NowUtc).Text);
        Assert.Contains("1:00", DeskOSIsland.PickIdle(null, null, null, NowLocal, NowUtc).Text);
    }

    [Fact]
    public void DiffServers_ReportsStartsAndStops_ButNotTheFirstScan()
    {
        var vite = new DeskOSDevStatus.DevServer(5173, 10, "node");
        var api = new DeskOSDevStatus.DevServer(3001, 11, "node");

        Assert.Empty(DeskOSIsland.DiffServers(null, [vite]).Started);

        (List<DeskOSDevStatus.DevServer> started, List<DeskOSDevStatus.DevServer> stopped) = DeskOSIsland.DiffServers([vite], [api]);
        Assert.Equal(3001, Assert.Single(started).Port);
        Assert.Equal(5173, Assert.Single(stopped).Port);
    }

    [Fact]
    public void CiJustFinished_OnlyForNewResultsOnTheSameRepo()
    {
        var running = new DeskOSDevStatus.CiRun("in_progress", null, "ci", "https://x/1");
        var passed = new DeskOSDevStatus.CiRun("completed", "success", "ci", "https://x/1");
        var nextPassed = new DeskOSDevStatus.CiRun("completed", "failure", "ci", "https://x/2");

        Assert.True(DeskOSIsland.CiJustFinished(running, passed, sameRepo: true));
        Assert.True(DeskOSIsland.CiJustFinished(passed, nextPassed, sameRepo: true));
        Assert.False(DeskOSIsland.CiJustFinished(passed, passed, sameRepo: true));
        Assert.False(DeskOSIsland.CiJustFinished(null, passed, sameRepo: true)); // first look
        Assert.False(DeskOSIsland.CiJustFinished(running, passed, sameRepo: false));
    }

    [Fact]
    public void LoopForFolder_MatchesTheFolderFirst_ThenTheIdPrefix()
    {
        DeskOSLoops.Loop byPath = Loop("swap-services", @"C:\Users\jackb\Documents\ace-ai");
        DeskOSLoops.Loop byName = Loop("ace-ai-open-source-swap");
        DeskOSLoops.Loop done = Loop("deskos-thing", @"C:\dev\DeskOS", status: "done");

        Assert.Same(byPath, DeskOSIsland.LoopForFolder([byName, byPath], @"C:\Users\jackb\Documents\ace-ai\"));
        Assert.Same(byName, DeskOSIsland.LoopForFolder([byName], @"C:\Users\jackb\Documents\ace-ai"));
        Assert.Null(DeskOSIsland.LoopForFolder([done], @"C:\dev\DeskOS"));
        Assert.Null(DeskOSIsland.LoopForFolder([byName], null));
    }

    [Fact]
    public void ShouldAskWhereYouStopped_AfterHalfAnHourQuiet_OnceAndOnlyIfSeenWorking()
    {
        DeskOSDevStatus.ClaudeSession quiet = Claude(DeskOSDevStatus.ClaudeState.Ready, TimeSpan.FromMinutes(35));

        Assert.True(DeskOSIsland.ShouldAskWhereYouStopped(quiet, sawItWorking: true, alreadyAsked: false, NowUtc));
        Assert.False(DeskOSIsland.ShouldAskWhereYouStopped(quiet, sawItWorking: false, alreadyAsked: false, NowUtc));
        Assert.False(DeskOSIsland.ShouldAskWhereYouStopped(quiet, sawItWorking: true, alreadyAsked: true, NowUtc));
        Assert.False(DeskOSIsland.ShouldAskWhereYouStopped(Claude(DeskOSDevStatus.ClaudeState.Ready, TimeSpan.FromMinutes(10)), true, false, NowUtc));
        Assert.False(DeskOSIsland.ShouldAskWhereYouStopped(Claude(DeskOSDevStatus.ClaudeState.Ready, TimeSpan.FromHours(5)), true, false, NowUtc));
        Assert.False(DeskOSIsland.ShouldAskWhereYouStopped(Claude(DeskOSDevStatus.ClaudeState.Working, TimeSpan.FromHours(1)), true, false, NowUtc));
    }

    [Fact]
    public void Cards_CarryTheRightButtons()
    {
        DeskOSLoops.Loop portfolio = Loop("portfolio", due: "2026-12-14");
        DeskOSIsland.Card daily = DeskOSIsland.DailyCard([portfolio, Loop("ace-ai"), Loop("deskos"), Loop("extra")], Today);
        Assert.Equal(3, daily.Detail!.Split('\n').Length);
        Assert.Contains("due in 5 days", daily.Detail);
        Assert.Equal(DeskOSIsland.ActionKind.ResumeLoop, daily.Actions[0].Kind);
        Assert.Equal("portfolio", daily.Actions[0].Argument);

        DeskOSIsland.Card stale = DeskOSIsland.StaleCard(Loop("tripaint", touched: "2026-11-20"), Today);
        Assert.Contains("19 days", stale.Title);
        Assert.Equal(
            new[] { DeskOSIsland.ActionKind.ResumeLoop, DeskOSIsland.ActionKind.LoopSnooze, DeskOSIsland.ActionKind.LoopPark, DeskOSIsland.ActionKind.LoopDrop },
            stale.Actions.Select(a => a.Kind));

        DeskOSIsland.Card ask = DeskOSIsland.WhereYouStoppedCard(portfolio, "portfolio");
        Assert.NotNull(ask.AskText);
        Assert.Equal(DeskOSIsland.ActionKind.SaveResumeNote, ask.Actions[0].Kind);

        DeskOSIsland.Card ci = DeskOSIsland.CiCard("JacksonBryantFGCU/ace-ai", new("completed", "failure", "build", "https://x/run"));
        Assert.Equal("CI failed · ace-ai", ci.Title);
        Assert.Equal(DeskOSIsland.Tone.Danger, ci.Tone);
    }

    [Fact]
    public void Short_TrimsLongTextWithAnEllipsis()
    {
        Assert.Equal("short", DeskOSIsland.Short("short"));
        Assert.Equal(10, DeskOSIsland.Short("a much longer piece of text", 10).Length);
        Assert.EndsWith("…", DeskOSIsland.Short("a much longer piece of text", 10));
    }

    [Fact]
    public void GlassLooks_GoFromClearestToSolid()
    {
        var clear = DeskBox.Views.DeskOSGlassBackdrop.Recipe(DeskBox.Views.DeskOSGlassBackdrop.Look.Clear);
        var glass = DeskBox.Views.DeskOSGlassBackdrop.Recipe(DeskBox.Views.DeskOSGlassBackdrop.Look.Glass);
        var solid = DeskBox.Views.DeskOSGlassBackdrop.Recipe(DeskBox.Views.DeskOSGlassBackdrop.Look.Solid);
        Assert.True(clear.TintOpacity < glass.TintOpacity && glass.TintOpacity < solid.TintOpacity);
        Assert.True(clear.Fallback.A < glass.Fallback.A && glass.Fallback.A < solid.Fallback.A);
    }
}
