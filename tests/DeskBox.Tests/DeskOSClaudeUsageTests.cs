using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>The AI usage widget's Claude row uses the plan's real limits when Claude Code is signed in.</summary>
public sealed class DeskOSClaudeUsageTests
{
    private const string Body = """
        {"five_hour":{"utilization":37.0,"resets_at":"2026-12-10T22:00:00+00:00"},
         "seven_day":{"utilization":82.0,"resets_at":"2026-12-13T05:00:00+00:00"},
         "seven_day_opus":null}
        """;

    [Fact]
    public void ReadsBothWindows()
    {
        DeskOSClaudeUsage.Live live = DeskOSClaudeUsage.Parse(Body, "pro")!;
        Assert.Equal(37.0, live.FiveHour!.UsedPercent);
        Assert.Equal(82.0, live.SevenDay!.UsedPercent);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 5, 0, 0, TimeSpan.Zero), live.SevenDay.ResetsAt);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("{\"error\":{\"message\":\"nope\"}}")]
    public void NothingUsableMeansNoLiveData(string body) => Assert.Null(DeskOSClaudeUsage.Parse(body));

    [Fact]
    public void ReadsClaudeCodeLogin()
    {
        DeskOSClaudeUsage.Credentials login = DeskOSClaudeUsage.ParseCredentials(
            """{"claudeAiOauth":{"accessToken":"tok","refreshToken":"r","expiresAt":1797000000000,"subscriptionType":"pro"}}""")!;
        Assert.Equal("tok", login.AccessToken);
        Assert.Equal("pro", login.Plan);
        Assert.NotNull(login.ExpiresAt);
    }

    [Fact]
    public void NoLoginWithoutAToken() =>
        Assert.Null(DeskOSClaudeUsage.ParseCredentials("""{"claudeAiOauth":{"refreshToken":"r"}}"""));

    [Fact]
    public void LiveNumbersReplaceTheEstimate()
    {
        DateTimeOffset now = new(2026, 12, 10, 20, 0, 0, TimeSpan.Zero);
        var estimate = new CustomWidgetAiProviderSnapshot(
            "claude", "Claude Code", "Claude", "C", "#D97757", AiProviderBillingKind.WindowQuota, true, true, true, "Pro",
            AiQuotaHealth.Healthy,
            new CustomWidgetAiWindowQuota("5h Session Window", 0, null, "", AiQuotaHealth.Healthy),
            new CustomWidgetAiWindowQuota("7d Weekly Quota", 0, null, "", AiQuotaHealth.Healthy),
            "$", 0, "", "", null, "100%", "", null, now);

        CustomWidgetAiProviderSnapshot shown = DeskOSClaudeUsage.Apply(estimate, DeskOSClaudeUsage.Parse(Body, "max"), now, "en-US");

        Assert.Equal(18.0, shown.SecondaryWindow!.RemainingPercent);
        Assert.Equal(63.0, shown.PrimaryWindow!.RemainingPercent);
        Assert.Equal(AiQuotaHealth.Warning, shown.Health);
        Assert.Equal("Max", shown.PlanBadge);
    }

    [Fact]
    public void EstimateStaysWithoutLiveData()
    {
        var estimate = new CustomWidgetAiProviderSnapshot(
            "claude", "Claude Code", "Claude", "C", "#D97757", AiProviderBillingKind.WindowQuota, true, true, true, "Pro",
            AiQuotaHealth.Healthy, null, null, "$", 0, "", "", null, "100%", "", null, DateTimeOffset.Now);
        Assert.Same(estimate, DeskOSClaudeUsage.Apply(estimate, null, DateTimeOffset.Now, "en-US"));
    }
}

/// <summary>Claude Code's /usage text is the first source for the widget's Claude row.</summary>
public sealed class DeskOSClaudeUsageCliTests
{
    private const string Output = """
        You are currently using your subscription to power your Claude Code usage

        Current session: 3% used · resets Dec 10, 9:50pm (America/New_York)
        Current week (all models): 82% used · resets Dec 13, 11pm (America/New_York)
        """;

    [Fact]
    public void ReadsSessionAndWeek()
    {
        var now = new DateTimeOffset(2026, 12, 10, 17, 0, 0, TimeSpan.FromHours(-5));
        DeskOSClaudeUsage.Live live = DeskOSClaudeUsage.ParseCliUsage(Output, now)!;
        Assert.Equal(3, live.FiveHour!.UsedPercent);
        Assert.Equal(82, live.SevenDay!.UsedPercent);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 21, 50, 0, TimeSpan.FromHours(-5)), live.FiveHour.ResetsAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 23, 0, 0, TimeSpan.FromHours(-5)), live.SevenDay.ResetsAt);
    }

    [Fact]
    public void ResetEarlyNextYearRollsTheYear()
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.FromHours(-5));
        Assert.Equal(2027, DeskOSClaudeUsage.ParseReset("Jan 2, 9am", "America/New_York", now)!.Value.Year);
    }

    [Fact]
    public void NotSignedInMeansNothing() =>
        Assert.Null(DeskOSClaudeUsage.ParseCliUsage("Invalid API key · Please run /login", DateTimeOffset.Now));
}
