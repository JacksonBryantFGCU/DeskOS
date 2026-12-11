using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeskBox.Services;

/// <summary>
/// What the DeskOS status bar shows, and the parsers behind it: git status, dev servers on
/// local ports, GitHub pull requests and CI runs (through the gh CLI), and the state of the
/// latest Claude Code session (read from its transcript, so no Claude Code settings change).
/// Everything here is pure so it can be unit tested; DeskOSDevStatusProvider does the I/O.
/// </summary>
internal static partial class DeskOSDevStatus
{
    public sealed record GitStatus(string Branch, int Ahead, int Behind, int Changed);

    public sealed record DevServer(int Port, int ProcessId, string Process);

    public sealed record CiRun(string Status, string? Conclusion, string Workflow, string? Url);

    /// <summary>
    /// Open pull requests and the latest CI run. <paramref name="CheckedAtUtc"/> is when gh last
    /// answered; <paramref name="Stale"/> marks a result kept from an earlier check because gh failed.
    /// </summary>
    public sealed record GitHubStatus(string Repo, int OpenPullRequests, CiRun? LatestRun, DateTime CheckedAtUtc = default, bool Stale = false);

    /// <summary>
    /// Merges a new GitHub check into the last one for the same folder: a failed check keeps the
    /// previous result marked stale instead of blanking the segment.
    /// </summary>
    public static GitHubStatus? MergeGitHub(GitHubStatus? previous, GitHubStatus? current, bool failed) =>
        !failed ? current
        : previous is null ? null
        : previous with { Stale = true };

    /// <summary>
    /// A cheap stamp of a repository's .git folder (HEAD, index, refs) so git status only runs
    /// again after a commit, stage, checkout or fetch. Null when the folder can't be read.
    /// </summary>
    public static string? GitStamp(string projectFolder)
    {
        try
        {
            string gitDir = System.IO.Path.Combine(projectFolder, ".git");
            if (!System.IO.Directory.Exists(gitDir))
            {
                return null;
            }

            var parts = new System.Text.StringBuilder();
            foreach (string name in new[] { "HEAD", "index", "FETCH_HEAD", "ORIG_HEAD", "packed-refs" })
            {
                string path = System.IO.Path.Combine(gitDir, name);
                parts.Append(System.IO.File.Exists(path) ? System.IO.File.GetLastWriteTimeUtc(path).Ticks : 0).Append('|');
            }

            return parts.ToString();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public enum ClaudeState
    {
        /// <summary>Claude is replying or running a tool.</summary>
        Working,

        /// <summary>Claude finished; it's your turn.</summary>
        Ready,
    }

    public sealed record ClaudeSession(
        ClaudeState State,
        string? Project,
        string? Folder,
        string? Model,
        int ContextTokens,
        DateTime LastActivityUtc);

    public sealed record Snapshot(
        string? ProjectName,
        string? ProjectFolder,
        GitStatus? Git,
        IReadOnlyList<DevServer> Servers,
        GitHubStatus? GitHub,
        ClaudeSession? Claude);

    // ------------------------------------------------------------------ git

    /// <summary>Reads <c>git status --porcelain=v2 --branch</c> output.</summary>
    public static GitStatus? ParseGitStatus(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        string branch = "?";
        int ahead = 0;
        int behind = 0;
        int changed = 0;
        string? oid = null;
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                branch = line["# branch.head ".Length..].Trim();
            }
            else if (line.StartsWith("# branch.oid ", StringComparison.Ordinal))
            {
                oid = line["# branch.oid ".Length..].Trim();
            }
            else if (line.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                Match m = AheadBehind().Match(line);
                if (m.Success)
                {
                    ahead = int.Parse(m.Groups["a"].Value, CultureInfo.InvariantCulture);
                    behind = int.Parse(m.Groups["b"].Value, CultureInfo.InvariantCulture);
                }
            }
            else if (line.Length > 0 && line[0] != '#')
            {
                changed++;
            }
        }

        if (branch == "(detached)" && oid is { Length: >= 7 })
        {
            branch = oid[..7];
        }

        return new GitStatus(branch, ahead, behind, changed);
    }

    /// <summary>"https://github.com/o/r.git" or "git@github.com:o/r.git" becomes "o/r".</summary>
    public static string? ParseGitHubRemote(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        Match m = GitHubRemote().Match(url.Trim());
        return m.Success ? $"{m.Groups["owner"].Value}/{m.Groups["repo"].Value}" : null;
    }

    // ------------------------------------------------------------------ GitHub (gh --json)

    public static int ParsePullRequestCount(string? json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json ?? "[]");
            return doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.GetArrayLength() : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    public static CiRun? ParseLatestRun(string? json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json ?? "[]");
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            {
                return null;
            }

            JsonElement run = doc.RootElement[0];
            return new CiRun(
                Str(run, "status") ?? "unknown",
                Str(run, "conclusion") is { Length: > 0 } c ? c : null,
                Str(run, "workflowName") ?? Str(run, "name") ?? "CI",
                Str(run, "url"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The last CI run in a word: passed, failed, running, skipped, or none.</summary>
    public static string CiSymbol(CiRun? run) => run switch
    {
        null => "none",
        { Status: not "completed" } => "running",
        { Conclusion: "success" } => "passed",
        { Conclusion: "skipped" or "neutral" } => "skipped",
        _ => "failed",
    };

    // ------------------------------------------------------------------ dev servers

    private static readonly HashSet<string> DevProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "node", "bun", "deno", "python", "python3", "pythonw", "py", "uvicorn", "dotnet", "java",
        "ruby", "php", "go", "air", "hugo", "postgres", "redis-server", "mongod", "mysqld",
        "ollama", "com.docker.backend", "wslrelay", "vite", "esbuild", "caddy", "nginx",
    };

    public static bool IsDevServerProcess(string process) => DevProcesses.Contains(process);

    /// <summary>Listening ports owned by dev tools, one entry per port, lowest first.</summary>
    public static List<DevServer> FilterDevServers(IEnumerable<(int Port, int ProcessId, string Process)> listeners) =>
        listeners
            .Where(l => l.Port >= 1024 && IsDevServerProcess(l.Process))
            .GroupBy(l => l.Port)
            .Select(g => new DevServer(g.Key, g.First().ProcessId, FriendlyProcess(g.First().Process)))
            .OrderBy(s => s.Port)
            .ToList();

    private static string FriendlyProcess(string process) => process switch
    {
        "com.docker.backend" or "wslrelay" => "docker",
        _ => process,
    };

    // ------------------------------------------------------------------ Claude Code

    /// <summary>A transcript written to this recently means Claude is still working.</summary>
    public static readonly TimeSpan WorkingWindow = TimeSpan.FromSeconds(8);

    /// <summary>A reply or tool run still in progress counts as working for this long.</summary>
    public static readonly TimeSpan UnfinishedWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Reads the tail of a Claude Code transcript (~/.claude/projects/*/*.jsonl): the last
    /// assistant message gives the model, the context size and why it stopped.
    /// </summary>
    public static ClaudeSession? ParseClaudeTranscriptTail(IReadOnlyList<string> lines, DateTime lastWriteUtc, DateTime nowUtc)
    {
        string? model = null;
        string? cwd = null;
        string? stopReason = null;
        int context = 0;
        bool sawAssistant = false;
        bool userAfterAssistant = false;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            string line = lines[i];
            if (line.Length == 0 || line[0] != '{')
            {
                continue;
            }

            if (!sawAssistant && line.Contains("\"type\":\"user\"", StringComparison.Ordinal))
            {
                userAfterAssistant = true;
                cwd ??= TryCwd(line);
                continue;
            }

            if (!line.Contains("\"type\":\"assistant\"", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(line);
                JsonElement root = doc.RootElement;
                cwd ??= Str(root, "cwd");
                if (root.TryGetProperty("message", out JsonElement message))
                {
                    model = Str(message, "model");
                    stopReason = Str(message, "stop_reason");
                    if (message.TryGetProperty("usage", out JsonElement usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        context = Int(usage, "input_tokens") + Int(usage, "cache_read_input_tokens") + Int(usage, "cache_creation_input_tokens");
                    }
                }

                sawAssistant = true;
                break;
            }
            catch (JsonException)
            {
            }
        }

        if (!sawAssistant && !userAfterAssistant)
        {
            return null;
        }

        TimeSpan idle = nowUtc - lastWriteUtc;
        bool unfinished = userAfterAssistant || stopReason == "tool_use";
        ClaudeState state = idle <= WorkingWindow || (unfinished && idle <= UnfinishedWindow)
            ? ClaudeState.Working
            : ClaudeState.Ready;

        string? project = string.IsNullOrWhiteSpace(cwd) ? null : Path.GetFileName(cwd.TrimEnd('\\', '/'));
        return new ClaudeSession(state, project, cwd, ShortModel(model), context, lastWriteUtc);
    }

    private static string? TryCwd(string line)
    {
        Match m = CwdField().Match(line);
        return m.Success ? Regex.Unescape(m.Groups["cwd"].Value) : null;
    }

    /// <summary>"claude-opus-5-5" becomes "Opus 5.5".</summary>
    public static string? ShortModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        Match m = ModelName().Match(model);
        if (!m.Success)
        {
            return model;
        }

        string family = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(m.Groups["family"].Value);
        string version = m.Groups["minor"].Success ? $"{m.Groups["major"].Value}.{m.Groups["minor"].Value}" : m.Groups["major"].Value;
        return $"{family} {version}";
    }

    /// <summary>87,450 becomes "87k"; 1,250,000 becomes "1.3M".</summary>
    public static string FormatTokens(int tokens) => tokens switch
    {
        < 1000 => tokens.ToString(CultureInfo.InvariantCulture),
        < 1_000_000 => (tokens / 1000).ToString(CultureInfo.InvariantCulture) + "k",
        _ => (tokens / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M",
    };

    // ------------------------------------------------------------------ which project you're on

    /// <summary>
    /// Finds the project named in a window title, such as "App.tsx - ace-ai - Visual Studio Code"
    /// or a terminal titled with the folder.
    /// </summary>
    public static (string Name, string Path)? ProjectFromTitle(string? title, IReadOnlyList<(string Name, string Path)> projects)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        foreach (string part in TitleSeparators().Split(title))
        {
            string trimmed = part.Trim().TrimEnd('\\', '/');
            string leaf = trimmed.Contains('\\') || trimmed.Contains('/') ? Path.GetFileName(trimmed) : trimmed;
            foreach ((string name, string path) in projects)
            {
                if (leaf.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return (name, path);
                }
            }
        }

        return null;
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int Int(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : 0;

    [GeneratedRegex(@"\+(?<a>\d+)\s+-(?<b>\d+)")]
    private static partial Regex AheadBehind();

    [GeneratedRegex(@"github\.com[:/](?<owner>[A-Za-z0-9_.-]+)/(?<repo>[A-Za-z0-9_.-]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubRemote();

    [GeneratedRegex(@"""cwd"":""(?<cwd>(?:[^""\\]|\\.)*)""")]
    private static partial Regex CwdField();

    [GeneratedRegex(@"claude-(?<family>[a-z]+)-(?<major>\d+)(?:-(?<minor>\d{1,2}))?(?:-|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ModelName();

    [GeneratedRegex(@"\s[-–—|]\s|[:]\s")]
    private static partial Regex TitleSeparators();
}
