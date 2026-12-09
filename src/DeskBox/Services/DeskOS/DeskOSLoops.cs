using System.Globalization;
using System.Text.Json;

namespace DeskBox.Services;

/// <summary>
/// Reads the open-loops list (loops.json in the "loops" repo clone) for the status bar:
/// the next loop to work on, the daily "3 things today" card and the stale-loop nudge.
/// Ranking matches loops.py and the Loops widget: due within 7 days first, then loops
/// touched in the last 3 days, then the oldest; ties go to the sooner due date, then id.
///
/// Folder: %LOOPS_DIR%, else %USERPROFILE%\Documents\loops.
/// Parsed with JsonDocument so it stays trim- and AOT-safe.
/// </summary>
internal static class DeskOSLoops
{
    public const int StaleDays = 7;

    public sealed record Loop(
        string Id,
        string Title,
        string Area,
        string Status,
        string NextStep,
        DateOnly? Due,
        DateOnly LastTouched,
        DateOnly? SnoozedUntil,
        string ResumeNote,
        IReadOnlyList<string> Opens);

    public static string FilePath()
    {
        string? dir = Environment.GetEnvironmentVariable("LOOPS_DIR");
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "loops");
        }

        return Path.Combine(dir, "loops.json");
    }

    /// <summary>Parses loops.json; returns an empty list for anything it can't read.</summary>
    public static List<Loop> Parse(string? json)
    {
        var loops = new List<Loop>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return loops;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json.TrimStart('﻿'));
            if (!doc.RootElement.TryGetProperty("loops", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
            {
                return loops;
            }

            foreach (JsonElement item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string id = Str(item, "id");
                DateOnly? touched = Date(item, "last_touched");
                if (id.Length == 0 || touched is null)
                {
                    continue;
                }

                string note = string.Empty;
                var opens = new List<string>();
                string projectPath = Str(item, "project_path");
                if (projectPath.Length > 0)
                {
                    opens.Add(projectPath);
                }

                if (item.TryGetProperty("resume", out JsonElement resume) && resume.ValueKind == JsonValueKind.Object)
                {
                    note = Str(resume, "note");
                    AddStrings(resume, "open", opens);
                }

                if (opens.Count == 0)
                {
                    AddStrings(item, "source", opens);
                }

                loops.Add(new Loop(
                    id,
                    Str(item, "title"),
                    Str(item, "area"),
                    Str(item, "status"),
                    Str(item, "next_step"),
                    Date(item, "due"),
                    touched.Value,
                    Date(item, "snoozed_until"),
                    note,
                    opens));
            }
        }
        catch (JsonException)
        {
            loops.Clear();
        }

        return loops;
    }

    /// <summary>Active ("now", not snoozed) loops in the order to work on them.</summary>
    public static List<Loop> Rank(IEnumerable<Loop> loops, DateOnly today)
    {
        List<Loop> active = loops
            .Where(l => l.Status == "now" && !(l.SnoozedUntil > today))
            .ToList();

        int Age(Loop l) => today.DayNumber - l.LastTouched.DayNumber;
        static string DueKey(Loop l) => l.Due?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "9999-12-31";

        List<Loop> first = active
            .Where(l => l.Due is { } due && due.DayNumber - today.DayNumber <= 7)
            .OrderBy(DueKey, StringComparer.Ordinal).ThenBy(l => l.Id, StringComparer.Ordinal)
            .ToList();
        List<Loop> second = active
            .Where(l => !first.Contains(l) && Age(l) <= 3)
            .OrderBy(Age).ThenBy(DueKey, StringComparer.Ordinal).ThenBy(l => l.Id, StringComparer.Ordinal)
            .ToList();
        List<Loop> rest = active
            .Where(l => !first.Contains(l) && !second.Contains(l))
            .OrderByDescending(Age).ThenBy(DueKey, StringComparer.Ordinal).ThenBy(l => l.Id, StringComparer.Ordinal)
            .ToList();

        return [.. first, .. second, .. rest];
    }

    /// <summary>Active loops untouched for <see cref="StaleDays"/> or more, oldest first.</summary>
    public static List<Loop> Stale(IEnumerable<Loop> loops, DateOnly today) =>
        loops
            .Where(l => l.Status == "now" && !(l.SnoozedUntil > today) && today.DayNumber - l.LastTouched.DayNumber >= StaleDays)
            .OrderBy(l => l.LastTouched)
            .ThenBy(l => l.Id, StringComparer.Ordinal)
            .ToList();

    public static int DaysUntouched(Loop loop, DateOnly today) => today.DayNumber - loop.LastTouched.DayNumber;

    /// <summary>"Portfolio · ace-ai · DeskOS": the part of a title before its colon, for short lines.</summary>
    public static string ShortTitle(Loop loop)
    {
        int colon = loop.Title.IndexOf(':');
        string text = colon > 0 ? loop.Title[..colon] : loop.Title;
        return text.Length <= 40 ? text : text[..39] + "…";
    }

    /// <summary>"due today", "due in 3 days", "2 days overdue", or null when nothing is due within a week.</summary>
    public static string? DueText(Loop loop, DateOnly today)
    {
        if (loop.Due is not { } due)
        {
            return null;
        }

        int left = due.DayNumber - today.DayNumber;
        return left switch
        {
            < -1 => $"{-left} days overdue",
            -1 => "1 day overdue",
            0 => "due today",
            1 => "due tomorrow",
            <= 7 => $"due in {left} days",
            _ => null,
        };
    }

    /// <summary>True for entries the bar can open: web links and local folders or files.</summary>
    public static bool IsUrl(string target) =>
        target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
        target.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    private static string Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static DateOnly? Date(JsonElement obj, string name) =>
        DateOnly.TryParseExact(Str(obj, name), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d) ? d : null;

    private static void AddStrings(JsonElement obj, string name, List<string> into)
    {
        if (!obj.TryGetProperty(name, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement e in arr.EnumerateArray())
        {
            if (e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } s && !into.Contains(s, StringComparer.OrdinalIgnoreCase))
            {
                into.Add(s);
            }
        }
    }
}
