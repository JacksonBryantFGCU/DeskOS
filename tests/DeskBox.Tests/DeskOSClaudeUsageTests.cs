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
