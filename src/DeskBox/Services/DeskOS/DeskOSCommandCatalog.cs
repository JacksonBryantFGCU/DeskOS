using System.Text.RegularExpressions;

namespace DeskBox.Services;

/// <summary>
/// The DeskOS command bar: commands that show up in the Alt+D search popup next to
/// apps and files. Commands come from four places:
///   1. built-in DeskOS actions (widget drawer, board, board layouts, commands folder);
///   2. your projects (open in VS Code, open a terminal there, git pull);
///   3. script commands: any .ps1, .cmd or .bat file in the commands folder;
///   4. dev-kit, when installed (work on a project, new-app).
/// Every command is a search result whose ActionId starts with "deskos:". This file is
/// pure (no disk, no processes) so matching and parsing can be unit tested; the disk
/// scan lives in DeskOSCommandProvider and running a command in DeskOSCommandRunner.
/// </summary>
internal static partial class DeskOSCommandCatalog
{
    public const string ActionPrefix = "deskos:";

    public const string KindDrawer = "drawer";
    public const string KindBoard = "board";
    public const string KindLayouts = "layouts";
    public const string KindCommandsFolder = "commands-folder";
    public const string KindCode = "code";
    public const string KindTerminal = "terminal";
    public const string KindPull = "pull";
    public const string KindFolder = "folder";
    public const string KindWork = "work";
    public const string KindScript = "script";
    public const string KindNewApp = "new-app";
    public const string KindSpaceOpen = "space";
    public const string KindSpaceEdit = "space-edit";
    public const string KindSpaceSave = "space-save";
    public const string KindSpaceSaveHint = "space-save-hint";
    public const string KindSpacesFolder = "spaces-folder";
    public const string KindStatusBar = "status-bar";
    public const string KindAddWidget = "add-widget";
    public const string KindClaude = "claude";
    public const string KindClaudeNew = "claude-new";
    public const string KindClaudeNewHint = "claude-new-hint";
    public const string KindServersStart = "servers-start";
    public const string KindServersStop = "servers-stop";
    public const string KindServersRestart = "servers-restart";
    public const string KindServersLog = "servers-log";

    public static readonly string[] NewAppTemplates = ["vite", "fullstack", "next"];

    public sealed record Command(
        string ActionId,
        string Title,
        string? Subtitle,
        string Glyph,
        string Keywords,
        bool ListedWhenEmpty);

    /// <summary>A project folder. <paramref name="HasDevServers"/>: a package.json with a "dev" script was found.</summary>
    public sealed record Project(string Name, string Path, bool HasGit, bool HasDevServers = false);

    public sealed record Script(string Path, ScriptHeader Header);

    public sealed record ScriptHeader(string? Title, string? Description, bool UseTerminal);

    public sealed record SpaceEntry(string Name, string Path, string Description);

    /// <summary>A widget the drawer can add: id is "feature:&lt;Kind&gt;" or "template:&lt;id&gt;".</summary>
    public sealed record WidgetEntry(string Id, string Title, string Description, string Glyph, string Keywords);

    public sealed record Sources(
        IReadOnlyList<Project> Projects,
        IReadOnlyList<Script> Scripts,
        bool DevKitInstalled,
        string CommandsFolder,
        IReadOnlyList<SpaceEntry>? Spaces = null,
        string? SpacesFolder = null,
        IReadOnlyCollection<string>? RunningServers = null);

    /// <summary>True when DeskOS is running dev servers for <paramref name="projectFolder"/>.</summary>
    public static bool ServersRunning(Sources sources, string projectFolder) =>
        sources.RunningServers is { } running &&
        running.Any(folder => string.Equals(folder.TrimEnd('\\', '/'), projectFolder.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));

    public static string ActionId(string kind, string? argument = null) =>
        string.IsNullOrEmpty(argument) ? ActionPrefix + kind : $"{ActionPrefix}{kind}:{argument}";

    public static bool TryParseActionId(string? actionId, out string kind, out string argument)
    {
        kind = string.Empty;
        argument = string.Empty;
        if (string.IsNullOrEmpty(actionId) || !actionId.StartsWith(ActionPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string rest = actionId[ActionPrefix.Length..];
        int colon = rest.IndexOf(':');
        if (colon < 0)
        {
            kind = rest;
        }
        else
        {
            kind = rest[..colon];
            argument = rest[(colon + 1)..];
        }

        return kind.Length > 0;
    }

    /// <summary>Builds every command. <paramref name="t"/> looks up a localized string.</summary>
    public static List<Command> Build(Sources sources, Func<string, string> t)
    {
        var commands = new List<Command>
        {
            new(ActionId(KindDrawer), t("DeskOS.Cmd.AddWidgets"), t("DeskOS.Cmd.AddWidgetsHint"), "\uE710", "widget drawer add new", true),
            new(ActionId(KindBoard), t("DeskOS.Cmd.Board"), t("DeskOS.Cmd.BoardHint"), "\uE8A9", "board widgets panel show hide raise", true),
            new(ActionId(KindLayouts), t("DeskOS.Cmd.Layouts"), t("DeskOS.Cmd.LayoutsHint"), "\uE80A", "board layout snap columns grid", true),
            new(ActionId(KindCommandsFolder), t("DeskOS.Cmd.CommandsFolder"), sources.CommandsFolder, "\uE8B7", "script commands folder custom ps1", true),
            new(ActionId(KindStatusBar), t("DeskOS.Cmd.StatusBar"), t("DeskOS.Cmd.StatusBarHint"), "\uE8A0", "status bar top git ports servers claude github hud show hide", true),
            new(ActionId(KindClaudeNewHint), t("DeskOS.Cmd.ClaudeNewHintTitle"), t("DeskOS.Cmd.ClaudeNewHint"), "\uE99A", "claude code new project start create agent", false),
            new(ActionId(KindSpaceSaveHint), t("DeskOS.Space.SaveHintTitle"), t("DeskOS.Space.SaveHint"), "\uE74E", "space save new windows layout workspace", true),
            new(ActionId(KindSpacesFolder), t("DeskOS.Space.Folder"), sources.SpacesFolder, "\uE8B7", "spaces folder workspace layouts json", true),
        };

        foreach (SpaceEntry space in sources.Spaces ?? [])
        {
            commands.Add(new Command(
                ActionId(KindSpaceOpen, space.Path),
                Format(t("DeskOS.Space.Open"), space.Name),
                space.Description,
                "\uE8A1",
                "space open switch workspace project " + space.Name,
                true));
            commands.Add(new Command(
                ActionId(KindSpaceEdit, space.Path),
                Format(t("DeskOS.Space.Edit"), space.Name),
                space.Path,
                "\uE70F",
                "space edit change json workspace " + space.Name,
                false));
        }

        foreach (Script script in sources.Scripts)
        {
            string name = script.Header.Title ?? TitleFromFileName(script.Path);
            commands.Add(new Command(
                ActionId(KindScript, script.Path),
                name,
                script.Header.Description ?? t("DeskOS.Cmd.ScriptHint"),
                "\uE756",
                "script command run " + System.IO.Path.GetFileNameWithoutExtension(script.Path),
                true));
        }

        foreach (Project project in sources.Projects)
        {
            if (sources.DevKitInstalled)
            {
                commands.Add(new Command(
                    ActionId(KindWork, project.Name),
                    Format(t("DeskOS.Cmd.Work"), project.Name),
                    t("DeskOS.Cmd.WorkHint"),
                    "\uE943",
                    "work start project dev-kit open " + project.Name,
                    false));
            }

            commands.Add(new Command(
                ActionId(KindCode, project.Path),
                Format(t("DeskOS.Cmd.Code"), project.Name),
                project.Path,
                "\uE943",
                "code vscode vs editor open project " + project.Name,
                false));
            commands.Add(new Command(
                ActionId(KindTerminal, project.Path),
                Format(t("DeskOS.Cmd.Terminal"), project.Name),
                project.Path,
                "\uE756",
                "terminal shell console wt cmd project " + project.Name,
                false));
            commands.Add(new Command(
                ActionId(KindClaude, project.Path),
                Format(t("DeskOS.Cmd.Claude"), project.Name),
                t("DeskOS.Cmd.ClaudeHint"),
                "\uE99A",
                "claude code ai agent start here terminal project " + project.Name,
                false));
            if (ServersRunning(sources, project.Path))
            {
                commands.Add(new Command(
                    ActionId(KindServersStop, project.Path),
                    Format(t("DeskOS.Cmd.ServersStop"), project.Name),
                    t("DeskOS.Cmd.ServersStopHint"),
                    "\uE71A",
                    "dev servers stop kill npm vite project " + project.Name,
                    true));
                commands.Add(new Command(
                    ActionId(KindServersRestart, project.Path),
                    Format(t("DeskOS.Cmd.ServersRestart"), project.Name),
                    t("DeskOS.Cmd.ServersRestartHint"),
                    "\uE72C",
                    "dev servers restart reload npm vite project " + project.Name,
                    false));
                commands.Add(new Command(
                    ActionId(KindServersLog, project.Path),
                    Format(t("DeskOS.Cmd.ServersLog"), project.Name),
                    t("DeskOS.Cmd.ServersLogHint"),
                    "\uE9F9",
                    "dev servers log output errors npm vite project " + project.Name,
                    false));
            }
            else if (project.HasDevServers)
            {
                commands.Add(new Command(
                    ActionId(KindServersStart, project.Path),
                    Format(t("DeskOS.Cmd.ServersStart"), project.Name),
                    t("DeskOS.Cmd.ServersStartHint"),
                    "\uE768",
                    "dev servers start run npm vite serve project " + project.Name,
                    false));
            }

            if (project.HasGit)
            {
                commands.Add(new Command(
                    ActionId(KindPull, project.Path),
                    Format(t("DeskOS.Cmd.Pull"), project.Name),
                    t("DeskOS.Cmd.PullHint"),
                    "\uE896",
                    "git pull update sync project " + project.Name,
                    false));
            }
        }

        return commands;
    }

    /// <summary>True for the commands the '@' prefix lists: Spaces and their helpers.</summary>
    public static bool IsSpaceCommand(Command command) =>
        TryParseActionId(command.ActionId, out string kind, out _) &&
        kind is KindSpaceOpen or KindSpaceEdit or KindSpaceSaveHint or KindSpacesFolder;

    /// <summary>The commands for the '@' prefix: Spaces first, then save and folder helpers.</summary>
    public static List<Command> BuildSpaces(Sources sources, Func<string, string> t) =>
        Build(sources, t)
            .Where(IsSpaceCommand)
            .OrderBy(command => command.ActionId.StartsWith(ActionId(KindSpaceOpen) + ":", StringComparison.Ordinal) ? 0 : 1)
            .ToList();

    /// <summary>"@save Work" or "@new Work" saves the current windows as a Space.</summary>
    public static bool TryParseSpaceShortSave(string? body, out string name)
    {
        name = string.Empty;
        string text = (body ?? string.Empty).Trim();
        foreach (string verb in new[] { "save ", "new ", "create " })
        {
            if (text.StartsWith(verb, StringComparison.OrdinalIgnoreCase))
            {
                name = text[verb.Length..].Trim();
                return name.Length > 0;
            }
        }

        return false;
    }

    /// <summary>The commands for the '#' prefix: the drawer, then one "Add" command per widget.</summary>
    public static List<Command> BuildWidgets(IReadOnlyList<WidgetEntry> widgets, Func<string, string> t)
    {
        var commands = new List<Command>
        {
            new(ActionId(KindDrawer), t("DeskOS.Cmd.AddWidgets"), t("DeskOS.Cmd.AddWidgetsHint"), "\uE710", "widget drawer add new all", true),
        };
        foreach (WidgetEntry widget in widgets)
        {
            commands.Add(new Command(
                ActionId(KindAddWidget, widget.Id),
                Format(t("DeskOS.Cmd.AddWidget"), widget.Title),
                widget.Description,
                string.IsNullOrEmpty(widget.Glyph) ? "\uE710" : widget.Glyph,
                "add widget " + widget.Title + " " + widget.Keywords,
                true));
        }

        return commands;
    }

    /// <summary>
    /// Scores commands against a query. Every word of the query must appear in the
    /// title or keywords. Titles that start with the query rank first.
    /// An empty query lists the commands marked ListedWhenEmpty (for the "&gt;" scope).
    /// </summary>
    public static List<(Command Command, double Score)> Match(IReadOnlyList<Command> commands, string? query)
    {
        var results = new List<(Command, double)>();
        string q = (query ?? string.Empty).Trim();
        if (q.Length == 0)
        {
            int rank = 0;
            foreach (Command command in commands)
            {
                if (command.ListedWhenEmpty)
                {
                    results.Add((command, 90 - rank++));
                }
            }

            return results;
        }

        string[] words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (Command command in commands)
        {
            string haystack = command.Title + " " + command.Keywords;
            bool all = true;
            foreach (string word in words)
            {
                if (!haystack.Contains(word, StringComparison.OrdinalIgnoreCase))
                {
                    all = false;
                    break;
                }
            }

            if (!all)
            {
                continue;
            }

            double score = 35;
            if (command.Title.StartsWith(q, StringComparison.OrdinalIgnoreCase))
            {
                score = 80;
            }
            else if (command.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                score = 55;
            }

            // Shorter titles are closer matches.
            score -= Math.Min(10, command.Title.Length / 8.0);
            results.Add((command, score));
        }

        results.Sort((a, b) => b.Item2.CompareTo(a.Item2));
        return results;
    }

    /// <summary>
    /// Reads optional metadata from the top of a script:
    ///   # @title Deploy portfolio
    ///   # @description Builds and pushes the site
    ///   # @terminal        (run in a visible Windows Terminal window instead of hidden)
    /// "rem" and "::" comments work for .cmd and .bat files.
    /// </summary>
    public static ScriptHeader ParseScriptHeader(string? text)
    {
        string? title = null;
        string? description = null;
        bool terminal = false;
        if (string.IsNullOrEmpty(text))
        {
            return new ScriptHeader(null, null, false);
        }

        int lines = 0;
        foreach (string raw in text.Split('\n'))
        {
            if (++lines > 30)
            {
                break;
            }

            Match m = HeaderLine().Match(raw);
            if (!m.Success)
            {
                continue;
            }

            string key = m.Groups["key"].Value.ToLowerInvariant();
            string value = m.Groups["value"].Value.Trim();
            switch (key)
            {
                case "title" when value.Length > 0:
                    title = value;
                    break;
                case "description" when value.Length > 0:
                    description = value;
                    break;
                case "terminal":
                    terminal = value.Length == 0 || !value.Equals("false", StringComparison.OrdinalIgnoreCase);
                    break;
            }
        }

        return new ScriptHeader(title, description, terminal);
    }

    /// <summary>
    /// Parses "new-app vite my-site", "new app next my-saas" or "new-app vite my-site -supabase".
    /// Returns false until the template and a valid name are both typed.
    /// </summary>
    public static bool TryParseNewApp(string? query, out string template, out string name, out bool supabase)
    {
        template = string.Empty;
        name = string.Empty;
        supabase = false;
        if (string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        Match m = NewAppQuery().Match(query.Trim());
        if (!m.Success)
        {
            return false;
        }

        template = m.Groups["template"].Value.ToLowerInvariant();
        name = m.Groups["name"].Value.ToLowerInvariant();
        supabase = m.Groups["supabase"].Success;
        return Array.IndexOf(NewAppTemplates, template) >= 0 && ValidProjectName().IsMatch(name);
    }

    /// <summary>"Start Claude Code in a new project: my-app".</summary>
    public static Command NewClaudeProjectCommand(string name, Func<string, string> t) => new(
        ActionId(KindClaudeNew, name),
        Format(t("DeskOS.Cmd.ClaudeNew"), name),
        t("DeskOS.Cmd.ClaudeNewDetail"),
        "\uE99A",
        "claude new project",
        false);

    public static Command SaveSpaceCommand(string name, Func<string, string> t) => new(
        ActionId(KindSpaceSave, name),
        Format(t("DeskOS.Space.Save"), name),
        t("DeskOS.Space.SaveDetail"),
        "\uE74E",
        "space save",
        false);

    public static Command NewAppCommand(string template, string name, bool supabase, Func<string, string> t)
    {
        string argument = supabase ? $"{template} {name} -Supabase" : $"{template} {name}";
        return new Command(
            ActionId(KindNewApp, argument),
            Format(t("DeskOS.Cmd.NewApp"), name, template + (supabase ? " + Supabase" : string.Empty)),
            t("DeskOS.Cmd.NewAppHint"),
            "\uE710",
            "new app create project",
            false);
    }

    public static bool IsValidProjectName(string? name) =>
        !string.IsNullOrEmpty(name) && ValidProjectName().IsMatch(name);

    public static bool IsScriptFile(string path)
    {
        string ext = System.IO.Path.GetExtension(path);
        return ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".bat", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>"deploy-portfolio.ps1" becomes "Deploy portfolio".</summary>
    public static string TitleFromFileName(string path)
    {
        string stem = System.IO.Path.GetFileNameWithoutExtension(path).Replace('-', ' ').Replace('_', ' ').Trim();
        if (stem.Length == 0)
        {
            return path;
        }

        return char.ToUpperInvariant(stem[0]) + stem[1..];
    }

    /// <summary>Last non-empty line of a script's output, shortened for a toast.</summary>
    public static string? SummarizeOutput(string? output, int maxLength = 140)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        string[] lines = output.Replace("\r", string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string line = lines[i].Trim();
            if (line.Length > 0)
            {
                return line.Length <= maxLength ? line : line[..(maxLength - 1)] + "…";
            }
        }

        return null;
    }

    private static string Format(string format, params object[] args)
    {
        try
        {
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, format, args);
        }
        catch (FormatException)
        {
            return format;
        }
    }

    [GeneratedRegex(@"^\s*(?:#|rem\s|::)\s*@(?<key>title|description|terminal)\b(?<value>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderLine();

    [GeneratedRegex(@"^new[- ]?app\s+(?<template>[a-z]+)\s+(?<name>[A-Za-z0-9][A-Za-z0-9-]*)(?:\s+(?<supabase>-?-?supabase))?$", RegexOptions.IgnoreCase)]
    private static partial Regex NewAppQuery();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]*$")]
    private static partial Regex ValidProjectName();
}
