using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeskBox.Services;

/// <summary>
/// A DeskOS Space: one project's working setup, opened from Alt+D in one go.
///
///   apps      windows to open (or reuse) and where to put them on screen
///   commands  terminal commands to start, such as "npm run dev"
///   board     which widgets the board shows, and its layout
///
/// Spaces are saved as plain JSON files in %USERPROFILE%\DeskOS\spaces, one file per Space, so
/// they can be edited by hand. "Save space &lt;name&gt;" in Alt+D writes one from the windows that are
/// open at that moment. This file holds the model, the JSON format and the geometry; it does not
/// touch windows or processes.
/// </summary>
internal static partial class DeskOSSpace
{
    public const int CurrentVersion = 1;

    /// <summary>A position as fractions (0..1) of a monitor's work area.</summary>
    public readonly record struct Zone(double X, double Y, double Width, double Height)
    {
        public bool IsFull => X <= 0.01 && Y <= 0.01 && Width >= 0.98 && Height >= 0.98;
    }

    /// <summary>A plain pixel rectangle (left, top, width, height).</summary>
    public readonly record struct Box(int X, int Y, int Width, int Height)
    {
        public int Right => X + Width;
        public int Bottom => Y + Height;
    }

    public sealed record App(
        string Name,
        string Process,
        string? Path,
        string? Launch,
        string? Args,
        string? TitleContains,
        Zone Zone,
        Box? Monitor,
        bool Maximized,
        string? Aumid = null);

    public sealed record Command(string? Dir, string Run);

    /// <summary>
    /// The board a Space shows. <paramref name="HideOthers"/> (JSON "hideOtherWidgets", default
    /// true) turns off the widgets the Space doesn't list; false only adds the Space's widgets.
    /// </summary>
    public sealed record Board(IReadOnlyList<string> Widgets, string? Layout, bool HideOthers = true);

    public sealed record Space(
        string Name,
        string? Folder,
        IReadOnlyList<App> Apps,
        IReadOnlyList<Command> Commands,
        Board? Board,
        bool ServersInTerminal = false);

    // ------------------------------------------------------------------ names and files

    /// <summary>"My Project!" becomes "my-project". Used for the file name.</summary>
    public static string Slug(string name)
    {
        string lower = name.Trim().ToLowerInvariant();
        string slug = NonSlug().Replace(lower, "-").Trim('-');
        return slug.Length == 0 ? "space" : slug.Length > 60 ? slug[..60].TrimEnd('-') : slug;
    }

    /// <summary>Parses "save space ace-ai", "new space My Project" or "space save portfolio".</summary>
    public static bool TryParseSaveQuery(string? query, out string name)
    {
        name = string.Empty;
        if (string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        Match m = SaveQuery().Match(query.Trim());
        if (!m.Success)
        {
            return false;
        }

        name = m.Groups["name"].Value.Trim();
        return name.Length > 0;
    }

    public static bool LooksLikeSaveQuery(string? query) =>
        !string.IsNullOrWhiteSpace(query) && SaveQueryStart().IsMatch(query.Trim());

    // ------------------------------------------------------------------ geometry

    public static Zone ToZone(Box window, Box workArea)
    {
        if (workArea.Width <= 0 || workArea.Height <= 0)
        {
            return new Zone(0, 0, 1, 1);
        }

        double x = Math.Clamp((window.X - workArea.X) / (double)workArea.Width, 0, 0.95);
        double y = Math.Clamp((window.Y - workArea.Y) / (double)workArea.Height, 0, 0.95);
        double w = Math.Clamp(window.Width / (double)workArea.Width, 0.05, 1 - x);
        double h = Math.Clamp(window.Height / (double)workArea.Height, 0.05, 1 - y);
        return new Zone(Round(x), Round(y), Round(w), Round(h));
    }

    public static Box FromZone(Zone zone, Box workArea)
    {
        int x = workArea.X + (int)Math.Round(zone.X * workArea.Width);
        int y = workArea.Y + (int)Math.Round(zone.Y * workArea.Height);
        int w = Math.Max(120, (int)Math.Round(zone.Width * workArea.Width));
        int h = Math.Max(80, (int)Math.Round(zone.Height * workArea.Height));
        w = Math.Min(w, workArea.Right - x);
        h = Math.Min(h, workArea.Bottom - y);
        return new Box(x, y, w, h);
    }

    private static double Clamp01(double value) => Math.Clamp(value, 0, 1);

    private static double Round(double value) => Math.Round(value, 4);

    // ------------------------------------------------------------------ launching and matching

    /// <summary>
    /// How to start an app when no window of it is open. VS Code and Windows Terminal open
    /// the Space's folder; anything else starts its saved program path.
    /// </summary>
    public static (string File, string Args)? LaunchFor(App app, string? folder)
    {
        string args = ExpandFolder(app.Args, folder);
        if (!string.IsNullOrWhiteSpace(app.Launch))
        {
            return (ExpandFolder(app.Launch, folder), args);
        }

        if (string.IsNullOrWhiteSpace(app.Path))
        {
            return AppsFolderLaunch(app.Aumid);
        }

        string file = app.Path;
        if (IsStoreAppPath(file))
        {
            // Store apps can't be started from their install folder. Use their App Execution
            // Alias when they have one (it takes arguments), else start them by their app id.
            string alias = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft",
                "WindowsApps",
                System.IO.Path.GetFileName(file));
            if (!File.Exists(alias))
            {
                return AppsFolderLaunch(app.Aumid);
            }

            file = alias;
        }

        if (args.Length == 0 && !string.IsNullOrWhiteSpace(folder) && IsVsCode(app.Process))
        {
            return (file, Quote(folder));
        }

        return (file, args);
    }

    /// <summary>Starts a packaged app by its AppUserModelID, the way the Start menu does.</summary>
    public static (string File, string Args)? AppsFolderLaunch(string? aumid) =>
        string.IsNullOrWhiteSpace(aumid) || aumid.IndexOfAny(['"', ' ']) >= 0
            ? null
            : ("explorer.exe", @"shell:AppsFolder\" + aumid);

    public static bool IsStoreAppPath(string path) =>
        path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) &&
        !path.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase);

    public static bool IsVsCode(string process) =>
        process.Equals("Code", StringComparison.OrdinalIgnoreCase) ||
        process.Equals("Code - Insiders", StringComparison.OrdinalIgnoreCase) ||
        process.Equals("Cursor", StringComparison.OrdinalIgnoreCase);

    public static bool IsTerminal(string process) =>
        process.Equals("WindowsTerminal", StringComparison.OrdinalIgnoreCase);

    private static string ExpandFolder(string? value, string? folder) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Replace("{folder}", folder ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    private static string Quote(string value) => value.Contains(' ') ? $"\"{value}\"" : value;

    /// <summary>A window a Space can use: its process name and title.</summary>
    public readonly record struct WindowInfo(IntPtr Handle, string Process, string Title);

    /// <summary>
    /// Picks the open window for each app: same process, and the title hint when the app has one
    /// (a VS Code window with the project's folder open, say). Each window is used once.
    /// </summary>
    public static Dictionary<int, IntPtr> MatchWindows(IReadOnlyList<App> apps, IReadOnlyList<WindowInfo> windows, string? folder)
    {
        var used = new HashSet<IntPtr>();
        var matches = new Dictionary<int, IntPtr>();
        string? folderName = string.IsNullOrWhiteSpace(folder) ? null : System.IO.Path.GetFileName(folder.TrimEnd('\\', '/'));

        // Two passes: apps with a title hint first, so a generic match can't take their window.
        foreach (bool hinted in new[] { true, false })
        {
            for (int i = 0; i < apps.Count; i++)
            {
                if (matches.ContainsKey(i))
                {
                    continue;
                }

                App app = apps[i];
                string? hint = app.TitleContains;
                if (string.IsNullOrWhiteSpace(hint) && IsVsCode(app.Process))
                {
                    hint = folderName;
                }

                if (hinted != !string.IsNullOrWhiteSpace(hint))
                {
                    continue;
                }

                foreach (WindowInfo window in windows)
                {
                    if (used.Contains(window.Handle) ||
                        !window.Process.Equals(app.Process, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(hint) &&
                        !window.Title.Contains(hint, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    matches[i] = window.Handle;
                    used.Add(window.Handle);
                    break;
                }
            }
        }

        return matches;
    }

    /// <summary>
    /// Guesses the project folder from window titles ("file - project - Visual Studio Code") or the
    /// Space's own name, using the list of known projects.
    /// </summary>
    public static string? GuessFolder(string spaceName, IEnumerable<string> titles, IReadOnlyList<(string Name, string Path)> projects)
    {
        foreach ((string name, string path) in projects)
        {
            if (Slug(name) == Slug(spaceName))
            {
                return path;
            }
        }

        foreach (string title in titles)
        {
            foreach (string part in title.Split(" - ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                foreach ((string name, string path) in projects)
                {
                    if (part.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        return path;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Dev server commands for a folder: none when VS Code tasks already start them on folder
    /// open (dev-kit projects, unless <paramref name="ignoreVsCodeTasks"/>), otherwise
    /// "npm run dev" (or pnpm) where package.json has a dev script, in the folder itself or in
    /// frontend/ and backend/.
    /// </summary>
    public static List<Command> DetectCommands(
        Func<string, bool> fileExists,
        Func<string, string?> readFile,
        string folder,
        bool ignoreVsCodeTasks = false)
    {
        string? tasks = ignoreVsCodeTasks ? null : readFile(System.IO.Path.Combine(folder, ".vscode", "tasks.json"));
        if (tasks is not null && tasks.Contains("folderOpen", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var commands = new List<Command>();
        foreach (string dir in new[] { string.Empty, "frontend", "backend" })
        {
            string root = dir.Length == 0 ? folder : System.IO.Path.Combine(folder, dir);
            string? package = readFile(System.IO.Path.Combine(root, "package.json"));
            if (package is null || !HasDevScript(package))
            {
                continue;
            }

            string manager = fileExists(System.IO.Path.Combine(root, "pnpm-lock.yaml")) ? "pnpm" : "npm";
            commands.Add(new Command(dir.Length == 0 ? null : dir, $"{manager} run dev"));
            if (dir.Length == 0)
            {
                break;
            }
        }

        return commands;
    }

    private static bool HasDevScript(string packageJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(packageJson, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return doc.RootElement.TryGetProperty("scripts", out JsonElement scripts) &&
                   scripts.ValueKind == JsonValueKind.Object &&
                   scripts.TryGetProperty("dev", out JsonElement dev) &&
                   dev.ValueKind == JsonValueKind.String;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ JSON

    public static string ToJson(Space space)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", CurrentVersion);
            w.WriteString("name", space.Name);
            WriteOptional(w, "folder", space.Folder);
            w.WriteStartArray("apps");
            foreach (App app in space.Apps)
            {
                w.WriteStartObject();
                w.WriteString("name", app.Name);
                w.WriteString("process", app.Process);
                WriteOptional(w, "path", app.Path);
                WriteOptional(w, "aumid", app.Aumid);
                WriteOptional(w, "launch", app.Launch);
                WriteOptional(w, "args", app.Args);
                WriteOptional(w, "titleContains", app.TitleContains);
                if (app.Maximized)
                {
                    w.WriteBoolean("maximized", true);
                }

                w.WriteStartObject("zone");
                w.WriteNumber("x", app.Zone.X);
                w.WriteNumber("y", app.Zone.Y);
                w.WriteNumber("width", app.Zone.Width);
                w.WriteNumber("height", app.Zone.Height);
                w.WriteEndObject();
                if (app.Monitor is { } monitor)
                {
                    w.WriteStartObject("monitor");
                    w.WriteNumber("x", monitor.X);
                    w.WriteNumber("y", monitor.Y);
                    w.WriteNumber("width", monitor.Width);
                    w.WriteNumber("height", monitor.Height);
                    w.WriteEndObject();
                }

                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteStartArray("commands");
            foreach (Command command in space.Commands)
            {
                w.WriteStartObject();
                WriteOptional(w, "dir", command.Dir);
                w.WriteString("run", command.Run);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            if (space.ServersInTerminal)
            {
                w.WriteString("servers", "terminal");
            }

            if (space.Board is { } board)
            {
                w.WriteStartObject("board");
                w.WriteStartArray("widgets");
                foreach (string widget in board.Widgets)
                {
                    w.WriteStringValue(widget);
                }

                w.WriteEndArray();
                WriteOptional(w, "layout", board.Layout);
                if (!board.HideOthers)
                {
                    w.WriteBoolean("hideOtherWidgets", false);
                }

                w.WriteEndObject();
            }

            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static Space FromJson(string json, string fallbackName)
    {
        using JsonDocument doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        JsonElement root = doc.RootElement;
        string name = String(root, "name") ?? fallbackName;
        var apps = new List<App>();
        if (root.TryGetProperty("apps", out JsonElement appsEl) && appsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement a in appsEl.EnumerateArray())
            {
                string? process = String(a, "process");
                if (string.IsNullOrWhiteSpace(process))
                {
                    continue;
                }

                Zone zone = new(0, 0, 1, 1);
                if (a.TryGetProperty("zone", out JsonElement z) && z.ValueKind == JsonValueKind.Object)
                {
                    zone = new Zone(
                        Clamp01(Number(z, "x") ?? 0),
                        Clamp01(Number(z, "y") ?? 0),
                        Math.Clamp(Number(z, "width") ?? 1, 0.05, 1),
                        Math.Clamp(Number(z, "height") ?? 1, 0.05, 1));
                }

                Box? monitor = null;
                if (a.TryGetProperty("monitor", out JsonElement m) && m.ValueKind == JsonValueKind.Object)
                {
                    monitor = new Box((int)(Number(m, "x") ?? 0), (int)(Number(m, "y") ?? 0), (int)(Number(m, "width") ?? 0), (int)(Number(m, "height") ?? 0));
                }

                apps.Add(new App(
                    String(a, "name") ?? process,
                    process,
                    String(a, "path"),
                    String(a, "launch"),
                    String(a, "args"),
                    String(a, "titleContains"),
                    zone,
                    monitor,
                    a.TryGetProperty("maximized", out JsonElement max) && max.ValueKind == JsonValueKind.True,
                    String(a, "aumid")));
            }
        }

        var commands = new List<Command>();
        if (root.TryGetProperty("commands", out JsonElement cmds) && cmds.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement c in cmds.EnumerateArray())
            {
                string? run = c.ValueKind == JsonValueKind.String ? c.GetString() : String(c, "run");
                if (!string.IsNullOrWhiteSpace(run))
                {
                    commands.Add(new Command(c.ValueKind == JsonValueKind.Object ? String(c, "dir") : null, run));
                }
            }
        }

        Board? board = null;
        if (root.TryGetProperty("board", out JsonElement b) && b.ValueKind == JsonValueKind.Object)
        {
            var widgets = new List<string>();
            if (b.TryGetProperty("widgets", out JsonElement ws) && ws.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement wEl in ws.EnumerateArray())
                {
                    if (wEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(wEl.GetString()))
                    {
                        widgets.Add(wEl.GetString()!);
                    }
                }
            }

            bool hideOthers = !(b.TryGetProperty("hideOtherWidgets", out JsonElement h) && h.ValueKind == JsonValueKind.False);
            board = new Board(widgets, String(b, "layout"), hideOthers);
        }

        bool serversInTerminal = string.Equals(String(root, "servers"), "terminal", StringComparison.OrdinalIgnoreCase);
        return new Space(name, String(root, "folder"), apps, commands, board, serversInTerminal);
    }

    private static void WriteOptional(Utf8JsonWriter w, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            w.WriteString(name, value);
        }
    }

    private static string? String(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static double? Number(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    public static string Describe(Space space)
    {
        var parts = new List<string>();
        if (space.Apps.Count > 0)
        {
            parts.Add(string.Join(", ", space.Apps.Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase)));
        }

        if (space.Commands.Count > 0)
        {
            parts.Add(string.Join(", ", space.Commands.Select(c => c.Run)));
        }

        if (space.Board is { } board)
        {
            parts.Add(string.Format(CultureInfo.InvariantCulture, "{0} widget(s)", board.Widgets.Count));
        }

        return parts.Count == 0 ? "Empty Space" : string.Join(" · ", parts);
    }

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonSlug();

    [GeneratedRegex(@"^(?:save|new|create)\s+space\s+(?<name>.+)$|^space\s+(?:save|new)\s+(?<name>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex SaveQuery();

    [GeneratedRegex(@"^(?:save|new|create)\s+spa|^space\s+(?:save|new)", RegexOptions.IgnoreCase)]
    private static partial Regex SaveQueryStart();
}
