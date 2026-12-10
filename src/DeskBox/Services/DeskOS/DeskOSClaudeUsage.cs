using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace DeskBox.Services;

/// <summary>
/// Real Claude plan limits for the AI usage widget. The local Claude Code logs only see Claude Code
/// on this PC, so chats in claude.ai, the desktop app and cloud sessions never counted and the widget
/// stayed near 100% left. This reads the same numbers as Claude Code's /usage command: the
/// subscription's 5-hour and 7-day utilization from Anthropic's usage endpoint, signed in with the
/// Claude Code login already on this PC (%USERPROFILE%\.claude\.credentials.json). The token never
/// leaves this process except to api.anthropic.com.
/// </summary>
internal static class DeskOSClaudeUsage
{
    public const string Endpoint = "https://api.anthropic.com/api/oauth/usage";
    private const string BetaHeader = "oauth-2025-04-20";
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan BackOffAfterFailure = TimeSpan.FromMinutes(5);

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Live? _cached;
    private static DateTimeOffset _fetchedAt = DateTimeOffset.MinValue;
    private static DateTimeOffset _failedAt = DateTimeOffset.MinValue;

    /// <summary>One window from the endpoint: percent used (0–100) and when it resets.</summary>
    public sealed record Window(double UsedPercent, DateTimeOffset? ResetsAt);

    public sealed record Live(Window? FiveHour, Window? SevenDay, string? Plan);

    public sealed record Credentials(string AccessToken, DateTimeOffset? ExpiresAt, string? Plan);

    /// <summary>Parses the usage endpoint's JSON. Null when neither window is present.</summary>
    public static Live? Parse(string json, string? plan = null)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            Window? five = ReadWindow(root, "five_hour");
            Window? week = ReadWindow(root, "seven_day");
            return five is null && week is null ? null : new Live(five, week, plan);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Window? ReadWindow(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement w) || w.ValueKind != JsonValueKind.Object ||
            !w.TryGetProperty("utilization", out JsonElement u) || u.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        double used = u.GetDouble();
        DateTimeOffset? resets = null;
        if (w.TryGetProperty("resets_at", out JsonElement r) && r.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(r.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset at))
        {
            resets = at;
        }

        return new Window(Math.Clamp(used, 0, 100), resets);
    }

    /// <summary>Reads Claude Code's login: claudeAiOauth.accessToken, expiresAt (ms) and subscriptionType.</summary>
    public static Credentials? ParseCredentials(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("claudeAiOauth", out JsonElement o) || o.ValueKind != JsonValueKind.Object ||
                !o.TryGetProperty("accessToken", out JsonElement t) || t.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(t.GetString()))
            {
                return null;
            }

            DateTimeOffset? expires = o.TryGetProperty("expiresAt", out JsonElement e) && e.ValueKind == JsonValueKind.Number
                ? DateTimeOffset.FromUnixTimeMilliseconds(e.GetInt64())
                : null;
            string? plan = o.TryGetProperty("subscriptionType", out JsonElement s) && s.ValueKind == JsonValueKind.String
                ? s.GetString()
                : null;
            return new Credentials(t.GetString()!, expires, plan);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>"pro" → "Pro", "max" → "Max"; anything else passes through.</summary>
    public static string? PlanBadge(string? plan) => plan?.ToLowerInvariant() switch
    {
        null or "" => null,
        "pro" => "Pro",
        "max" => "Max",
        "team" => "Team",
        "enterprise" => "Enterprise",
        _ => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(plan),
    };

    /// <summary>Latest live numbers, fetched at most every 90 seconds; null if there's no login or the call fails.</summary>
    public static async Task<Live?> GetAsync(HttpClient http, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (_cached is not null && now - _fetchedAt < CacheFor)
        {
            return _cached;
        }

        if (now - _failedAt < BackOffAfterFailure)
        {
            return _cached is not null && now - _fetchedAt < TimeSpan.FromMinutes(15) ? _cached : null;
        }

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cached is not null && now - _fetchedAt < CacheFor)
            {
                return _cached;
            }

            Live? live = await FetchAsync(http, cancellationToken).ConfigureAwait(false);
            if (live is null)
            {
                _failedAt = now;
                return _cached is not null && now - _fetchedAt < TimeSpan.FromMinutes(15) ? _cached : null;
            }

            _cached = live;
            _fetchedAt = now;
            return live;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<Live?> FetchAsync(HttpClient http, CancellationToken cancellationToken)
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", ".credentials.json");
        Credentials? login;
        try
        {
            login = File.Exists(path) ? ParseCredentials(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)) : null;
        }
        catch (IOException)
        {
            login = null;
        }

        if (login is null)
        {
            return null;
        }

        if (login.ExpiresAt is { } expires && expires < DateTimeOffset.UtcNow)
        {
            // Claude Code refreshes the token the next time it runs; until then use the estimate.
            App.Log("[DeskOS.ClaudeUsage] Claude Code login has expired; open Claude Code once to refresh it");
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
            request.Headers.TryAddWithoutValidation("anthropic-beta", BetaHeader);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using HttpResponseMessage response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                App.Log($"[DeskOS.ClaudeUsage] Usage endpoint answered {(int)response.StatusCode}");
                return null;
            }

            string body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return Parse(body, login.Plan);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            App.Log($"[DeskOS.ClaudeUsage] Usage endpoint unreachable: {ex.Message}");
            return null;
        }
    }

    /// <summary>Puts the live numbers into the widget's Claude row; keeps the estimate when there are none.</summary>
    public static CustomWidgetAiProviderSnapshot Apply(CustomWidgetAiProviderSnapshot estimate, Live? live, DateTimeOffset now, string? culture)
    {
        if (live is null)
        {
            return estimate;
        }

        CustomWidgetAiWindowQuota? primary = live.FiveHour is { } five
            ? new CustomWidgetAiWindowQuota(
                Label: estimate.PrimaryWindow?.Label ?? LocalizationService.TranslateForCulture(culture ?? "en-US", "CustomWidget.AiMonitor.Window5hLabel"),
                UsedPercent: five.UsedPercent,
                ResetsAt: five.ResetsAt,
                ResetText: CustomWidgetAiMonitorEngine.FormatResetCountdown(five.ResetsAt, now, culture),
                Health: CustomWidgetAiMonitorEngine.EvaluateWindowHealth(five.UsedPercent))
            : estimate.PrimaryWindow;
        CustomWidgetAiWindowQuota? secondary = live.SevenDay is { } week
            ? new CustomWidgetAiWindowQuota(
                Label: estimate.SecondaryWindow?.Label ?? LocalizationService.TranslateForCulture(culture ?? "en-US", "CustomWidget.AiMonitor.Window7dQuotaLabel"),
                UsedPercent: week.UsedPercent,
                ResetsAt: week.ResetsAt,
                ResetText: CustomWidgetAiMonitorEngine.FormatResetCountdown(week.ResetsAt, now, culture),
                Health: CustomWidgetAiMonitorEngine.EvaluateWindowHealth(week.UsedPercent))
            : estimate.SecondaryWindow;

        AiQuotaHealth health = (AiQuotaHealth)Math.Max((int)(primary?.Health ?? AiQuotaHealth.Healthy), (int)(secondary?.Health ?? AiQuotaHealth.Healthy));
        CustomWidgetAiWindowQuota? radar = primary ?? secondary;
        return estimate with
        {
            IsConfigured = true,
            HasLiveData = true,
            PlanBadge = PlanBadge(live.Plan) ?? estimate.PlanBadge,
            Health = health,
            PrimaryWindow = primary,
            SecondaryWindow = secondary,
            RadarValueText = radar is null ? estimate.RadarValueText : FormattableString.Invariant($"{Math.Round(radar.RemainingPercent):0}%"),
            RadarSubtext = radar?.ResetsAt is not null ? $"{radar.Label} · {radar.ResetText}" : estimate.RadarSubtext,
            ErrorMessage = null,
            IsPaceHot = live.FiveHour is { } hot && CustomWidgetAiMonitorEngine.EvaluateWindowPaceIsHot(hot.UsedPercent, hot.ResetsAt, now, TimeSpan.FromHours(5)),
        };
    }
}
