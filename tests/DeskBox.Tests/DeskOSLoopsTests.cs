using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>The open-loops reader behind the status bar's "Next" segment and daily toasts.</summary>
public sealed class DeskOSLoopsTests
{
    private static readonly DateOnly Today = new(2026, 12, 9);

    private static string Json(params string[] loops) => "{\"version\":1,\"loops\":[" + string.Join(",", loops) + "]}";

    private static string L(string id, string status = "now", string touched = "2026-12-09", string? due = null, string? snoozed = null, string extra = "") =>
        $"{{\"id\":\"{id}\",\"title\":\"{id}: outcome\",\"area\":\"Project\",\"status\":\"{status}\",\"next_step\":\"do {id}\"," +
        $"\"created\":\"2026-12-01\",\"last_touched\":\"{touched}\"" +
        (due is null ? "" : $",\"due\":\"{due}\"") +
        (snoozed is null ? "" : $",\"snoozed_until\":\"{snoozed}\"") + extra + "}";

    [Fact]
    public void Parse_ReadsFieldsAndResumeTargets()
    {
        List<DeskOSLoops.Loop> loops = DeskOSLoops.Parse("\uFEFF" + Json(
            L("ace-ai", due: "2026-12-21", extra: ",\"project_path\":\"C:\\\\dev\\\\ace-ai\",\"resume\":{\"note\":\"Listed 5 services\",\"open\":[\"https://claude.ai/chat/1\",\"C:\\\\dev\\\\ace-ai\"]}"),
            L("piano", extra: ",\"source\":[\"https://claude.ai/chat/2\"]")));

        Assert.Equal(2, loops.Count);
        DeskOSLoops.Loop ace = loops[0];
        Assert.Equal("ace-ai", ace.Id);
        Assert.Equal(new DateOnly(2026, 12, 21), ace.Due);
        Assert.Equal("Listed 5 services", ace.ResumeNote);
        Assert.Equal(new[] { @"C:\dev\ace-ai", "https://claude.ai/chat/1" }, ace.Opens); // folder first, no duplicates
        Assert.Equal(new[] { "https://claude.ai/chat/2" }, loops[1].Opens); // falls back to source links
    }

    [Fact]
    public void Parse_IgnoresBrokenFilesAndEntries()
    {
        Assert.Empty(DeskOSLoops.Parse(null));
        Assert.Empty(DeskOSLoops.Parse("not json"));
        Assert.Empty(DeskOSLoops.Parse("{\"loops\":5}"));
        Assert.Single(DeskOSLoops.Parse(Json(L("ok"), "{\"id\":\"no-date\"}", "7")));
    }

    [Fact]
    public void Rank_MatchesLoopsPy_DueSoonThenRecentThenOldest_WithStableTies()
    {
        List<DeskOSLoops.Loop> loops = DeskOSLoops.Parse(Json(
            L("old", touched: "2026-11-01"),
            L("recent-later", touched: "2026-12-08", due: "2027-01-04"),
            L("recent-sooner", touched: "2026-12-08", due: "2026-12-21"),
            L("due-soon", touched: "2026-11-25", due: "2026-12-12"),
            L("snoozed", snoozed: "2026-12-20"),
            L("parked", status: "parked"),
            L("finished", status: "done")));

        Assert.Equal(
            new[] { "due-soon", "recent-sooner", "recent-later", "old" },
            DeskOSLoops.Rank(loops, Today).Select(l => l.Id));

        loops.Reverse();
        Assert.Equal("recent-sooner", DeskOSLoops.Rank(loops, Today)[1].Id);
    }

    [Fact]
    public void Stale_IsActiveLoopsUntouchedForAWeek_OldestFirst()
    {
        List<DeskOSLoops.Loop> loops = DeskOSLoops.Parse(Json(
            L("week", touched: "2026-12-02"),
            L("month", touched: "2026-11-09"),
            L("fresh", touched: "2026-12-05"),
            L("parked-old", status: "parked", touched: "2026-10-01"),
            L("snoozed-old", touched: "2026-10-01", snoozed: "2026-12-31")));

        Assert.Equal(new[] { "month", "week" }, DeskOSLoops.Stale(loops, Today).Select(l => l.Id));
        Assert.Equal(30, DeskOSLoops.DaysUntouched(loops[1], Today));
    }

    [Theory]
    [InlineData("2026-12-09", "due today")]
    [InlineData("2026-12-10", "due tomorrow")]
    [InlineData("2026-12-14", "due in 5 days")]
    [InlineData("2026-12-08", "1 day overdue")]
    [InlineData("2026-12-01", "8 days overdue")]
    [InlineData("2026-12-30", null)]
    public void DueText_SaysWhenSomethingIsDue(string due, string? expected)
    {
        DeskOSLoops.Loop loop = DeskOSLoops.Parse(Json(L("x", due: due)))[0];
        Assert.Equal(expected, DeskOSLoops.DueText(loop, Today));
    }

    [Fact]
    public void ShortTitle_KeepsThePartBeforeTheColon()
    {
        DeskOSLoops.Loop loop = DeskOSLoops.Parse(Json(L("portfolio")))[0];
        Assert.Equal("portfolio", DeskOSLoops.ShortTitle(loop));
    }
}
