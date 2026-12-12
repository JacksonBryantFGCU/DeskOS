using System.Text.RegularExpressions;

namespace DeskBox.Services;

/// <summary>
/// "Start Claude Code in &lt;project&gt;": Claude Code runs in VS Code Insiders' terminal, started
/// by a VS Code task that runs when the folder opens, the way dev-kit projects already do it.
/// This holds the pure parts: reading and extending .vscode/tasks.json, and new project names.
/// </summary>
internal static partial class DeskOSClaudeProject
{
    /// <summary>The command the task runs.</summary>
    public const string ClaudeCommand = "claude --dangerously-skip-permissions";

    /// <summary>The task DeskOS adds (the same shape as dev-kit's Claude task).</summary>
    public const string ClaudeTask = """
            {
              "label": "Claude",
              "type": "shell",
              "command": "claude --dangerously-skip-permissions",
              "isBackground": true,
              "problemMatcher": [],
              "runOptions": { "runOn": "folderOpen" },
              "presentation": { "panel": "dedicated", "reveal": "always", "focus": true }
            }
        """;

    /// <summary>True when tasks.json already starts Claude Code when the folder opens.</summary>
    public static bool HasClaudeTask(string? tasksJson) =>
        tasksJson is not null &&
        tasksJson.Contains("folderOpen", StringComparison.OrdinalIgnoreCase) &&
        ClaudeRun().IsMatch(tasksJson);

    /// <summary>True when tasks.json starts a dev server when the folder opens (dev-kit projects).</summary>
    public static bool HasDevServerTask(string? tasksJson) =>
        tasksJson is not null &&
        tasksJson.Contains("folderOpen", StringComparison.OrdinalIgnoreCase) &&
        DevRun().IsMatch(tasksJson);

    /// <summary>A tasks.json with just the Claude task, for a project that has none.</summary>
    public static string NewTasksJson() =>
        "{\r\n  // Created by DeskOS. Starts Claude Code when the folder opens in VS Code.\r\n  \"version\": \"2.0.0\",\r\n  \"tasks\": [\r\n" +
        Indent(ClaudeTask) + "\r\n  ]\r\n}\r\n";

    /// <summary>
    /// tasks.json with the Claude task added as the first task, or null when the file has no
    /// "tasks" array DeskOS can find (it is then left alone).
    /// </summary>
    public static string? AddClaudeTask(string tasksJson)
    {
        Match match = TasksArray().Match(tasksJson);
        if (!match.Success)
        {
            return null;
        }

        int insertAt = match.Index + match.Length;
        string rest = tasksJson[insertAt..];
        bool empty = rest.TrimStart().StartsWith(']');
        string newline = tasksJson.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string task = Indent(ClaudeTask).Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", newline, StringComparison.Ordinal);
        return tasksJson[..insertAt] + newline + task + (empty ? string.Empty : ",") + rest;
    }

    /// <summary>
    /// "claude new my-app" or "new project my-app": a new project to start Claude Code in.
    /// The name becomes a folder name (spaces become dashes).
    /// </summary>
    public static bool TryParseNewProject(string? query, out string name)
    {
        name = string.Empty;
        string text = (query ?? string.Empty).Trim();
        foreach (string prefix in new[] { "claude new ", "new project ", "claude new project " })
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && text.Length > prefix.Length)
            {
                name = ProjectFolderName(text[prefix.Length..]) ?? string.Empty;
            }
        }

        return name.Length > 0;
    }

    /// <summary>A safe folder name for a project, or null when nothing usable is left.</summary>
    public static string? ProjectFolderName(string? name)
    {
        string cleaned = UnsafeChars().Replace((name ?? string.Empty).Trim(), "-");
        cleaned = Dashes().Replace(cleaned, "-").Trim('-', '.', ' ');
        return cleaned.Length is 0 or > 80 ? null : cleaned;
    }

    /// <summary>True when a VS Code window title belongs to <paramref name="project"/>.</summary>
    public static bool TitleIsProject(string title, string project, string folder) =>
        DeskOSDevStatus.ProjectFromTitle(title, [(project, folder)]) is not null;

    // The raw string's lines already sit 4 spaces in, under "tasks": [ at 2.
    private static string Indent(string block) =>
        block.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);

    [GeneratedRegex(@"\bclaude\b", RegexOptions.IgnoreCase)]
    private static partial Regex ClaudeRun();

    [GeneratedRegex(@"\b(run\s+dev|run\s+start|vite|next\s+dev)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DevRun();

    [GeneratedRegex(@"""tasks""\s*:\s*\[")]
    private static partial Regex TasksArray();

    [GeneratedRegex(@"[^A-Za-z0-9._-]+")]
    private static partial Regex UnsafeChars();

    [GeneratedRegex(@"-{2,}")]
    private static partial Regex Dashes();
}
