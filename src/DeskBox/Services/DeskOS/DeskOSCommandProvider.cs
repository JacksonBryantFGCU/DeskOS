namespace DeskBox.Services;

/// <summary>
/// Finds what the DeskOS command bar can offer on this PC: projects in the dev folder,
/// script commands in the commands folder, and whether dev-kit is installed. The scan is
/// cached for a short time so typing in Alt+D never touches the disk on every key.
///
/// Folders (all overridable with environment variables):
///   projects:  %DEV_ROOT%, else %USERPROFILE%\Documents, else the Documents folder (OneDrive)
///   commands:  %DESKOS_COMMANDS%, else %USERPROFILE%\DeskOS\commands
///   dev-kit:   %DEVKIT_ROOT%, else &lt;projects&gt;\dev-kit (needs profile\devkit.ps1)
/// </summary>
internal sealed class DeskOSCommandProvider
{
    public static DeskOSCommandProvider Shared { get; } = new();

    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(20);
    private const int MaxProjects = 60;
    private const int MaxScripts = 100;

    private readonly object _gate = new();
    private DeskOSCommandCatalog.Sources? _cached;
    private DateTime _cachedAtUtc;

    /// <summary>Lists the widgets the drawer can add, for the '#' prefix. Set by the app at startup.</summary>
    public Func<IReadOnlyList<DeskOSCommandCatalog.WidgetEntry>>? WidgetSource { get; set; }

    /// <summary>The addable widgets, or none when the app has not wired a source.</summary>
    public IReadOnlyList<DeskOSCommandCatalog.WidgetEntry> GetWidgets()
    {
        try
        {
            return WidgetSource?.Invoke() ?? [];
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Cmd] Widget list failed: {ex.Message}");
            return [];
        }
    }

    public static string ProjectsRoot
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("DEV_ROOT");
            if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env))
            {
                return env;
            }

            // %USERPROFILE%\Documents first: when OneDrive backs up Documents, MyDocuments points
            // into OneDrive, but code usually stays in the local folder (dev-kit uses it too).
            string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents");
            return Directory.Exists(local) ? local : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }
    }

    public static string CommandsFolder
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("DESKOS_COMMANDS");
            if (!string.IsNullOrWhiteSpace(env))
            {
                return env;
            }

            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "DeskOS", "commands");
        }
    }

    public static string SpacesFolder
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("DESKOS_SPACES");
            if (!string.IsNullOrWhiteSpace(env))
            {
                return env;
            }

            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "DeskOS", "spaces");
        }
    }

    public static string SpacePath(string name) => Path.Combine(SpacesFolder, DeskOSSpace.Slug(name) + ".json");

    public static string? DevKitScript
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("DEVKIT_ROOT");
            string root = !string.IsNullOrWhiteSpace(env) ? env : Path.Combine(ProjectsRoot, "dev-kit");
            string script = Path.Combine(root, "profile", "devkit.ps1");
            return File.Exists(script) ? script : null;
        }
    }

    public DeskOSCommandCatalog.Sources GetSources()
    {
        lock (_gate)
        {
            if (_cached is not null && DateTime.UtcNow - _cachedAtUtc < CacheLifetime)
            {
                return WithRunningServers(_cached);
            }
        }

        DeskOSCommandCatalog.Sources fresh = Scan();
        lock (_gate)
        {
            _cached = fresh;
            _cachedAtUtc = DateTime.UtcNow;
        }

        return WithRunningServers(fresh);
    }

    /// <summary>Which projects have DeskOS-run dev servers changes by the second, so it isn't cached.</summary>
    private static DeskOSCommandCatalog.Sources WithRunningServers(DeskOSCommandCatalog.Sources sources) =>
        sources with
        {
            RunningServers = DeskOSDevServerSupervisor.Shared.List()
                .Where(info => info.State is DeskOSDevServers.State.Starting or DeskOSDevServers.State.Running)
                .Select(info => info.Spec.ProjectFolder)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
        };

    public void Invalidate()
    {
        lock (_gate)
        {
            _cached = null;
        }
    }

    private static DeskOSCommandCatalog.Sources Scan()
    {
        return new DeskOSCommandCatalog.Sources(
            ScanProjects(ProjectsRoot),
            ScanScripts(CommandsFolder),
            DevKitScript is not null,
            CommandsFolder,
            ScanSpaces(SpacesFolder),
            SpacesFolder);
    }

    /// <summary>Same rule as dev-kit: a folder with package.json, .git or frontend/, not starting with _ or .</summary>
    /// <summary>Reads a small text file (package.json, tasks.json); null when missing, large or unreadable.</summary>
    internal static string? ReadSmall(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length < 256 * 1024 ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static List<DeskOSCommandCatalog.Project> ScanProjects(string root)
    {
        var projects = new List<(DeskOSCommandCatalog.Project Project, DateTime Touched)>();
        try
        {
            if (!Directory.Exists(root))
            {
                return [];
            }

            foreach (string dir in Directory.EnumerateDirectories(root))
            {
                string name = Path.GetFileName(dir);
                if (name.Length == 0 || name[0] is '_' or '.' ||
                    name.Equals("dev-kit", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool hasGit = Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git"));
                bool isProject = hasGit ||
                                 File.Exists(Path.Combine(dir, "package.json")) ||
                                 Directory.Exists(Path.Combine(dir, "frontend"));
                if (!isProject)
                {
                    continue;
                }

                DateTime touched;
                try
                {
                    touched = Directory.GetLastWriteTimeUtc(dir);
                }
                catch
                {
                    touched = DateTime.MinValue;
                }

                bool hasDevServers = DeskOSSpace.DetectCommands(File.Exists, ReadSmall, dir, ignoreVsCodeTasks: true).Count > 0;
                projects.Add((new DeskOSCommandCatalog.Project(name, dir, hasGit, hasDevServers), touched));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.Log($"[DeskOS] Project scan failed: {ex.Message}");
        }

        return projects
            .OrderByDescending(p => p.Touched)
            .Take(MaxProjects)
            .Select(p => p.Project)
            .ToList();
    }

    internal static List<DeskOSCommandCatalog.SpaceEntry> ScanSpaces(string folder)
    {
        var spaces = new List<DeskOSCommandCatalog.SpaceEntry>();
        try
        {
            if (!Directory.Exists(folder))
            {
                return spaces;
            }

            foreach (string file in Directory.EnumerateFiles(folder, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(MaxScripts))
            {
                try
                {
                    DeskOSSpace.Space space = DeskOSSpace.FromJson(File.ReadAllText(file), Path.GetFileNameWithoutExtension(file));
                    spaces.Add(new DeskOSCommandCatalog.SpaceEntry(space.Name, file, DeskOSSpace.Describe(space)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    App.Log($"[DeskOS] Skipping Space file {Path.GetFileName(file)}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.Log($"[DeskOS] Spaces folder scan failed: {ex.Message}");
        }

        return spaces;
    }

    internal static List<DeskOSCommandCatalog.Script> ScanScripts(string folder)
    {
        var scripts = new List<DeskOSCommandCatalog.Script>();
        try
        {
            if (!Directory.Exists(folder))
            {
                return scripts;
            }

            foreach (string file in Directory.EnumerateFiles(folder).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                if (!DeskOSCommandCatalog.IsScriptFile(file))
                {
                    continue;
                }

                string? head = null;
                try
                {
                    using var reader = new StreamReader(file);
                    char[] buffer = new char[4096];
                    int read = reader.Read(buffer, 0, buffer.Length);
                    head = new string(buffer, 0, read);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }

                scripts.Add(new DeskOSCommandCatalog.Script(file, DeskOSCommandCatalog.ParseScriptHeader(head)));
                if (scripts.Count >= MaxScripts)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.Log($"[DeskOS] Commands folder scan failed: {ex.Message}");
        }

        return scripts;
    }

    /// <summary>Creates the commands folder with a short README and an example the first time it's opened.</summary>
    public static string EnsureCommandsFolder()
    {
        string folder = CommandsFolder;
        try
        {
            Directory.CreateDirectory(folder);
            string readme = Path.Combine(folder, "README.txt");
            if (!File.Exists(readme))
            {
                File.WriteAllText(readme,
                    "DeskOS script commands\r\n" +
                    "======================\r\n\r\n" +
                    "Every .ps1, .cmd or .bat file in this folder shows up in the Alt+D search as a command.\r\n" +
                    "Type its name and press Enter to run it. It runs hidden, and its last line of output\r\n" +
                    "is shown in a toast.\r\n\r\n" +
                    "Optional lines at the top of a script:\r\n" +
                    "  # @title Deploy portfolio          name shown in the search (default: the file name)\r\n" +
                    "  # @description Build and push      second line in the search\r\n" +
                    "  # @terminal                        run in a visible Windows Terminal window instead\r\n\r\n" +
                    "In .cmd and .bat files, start those lines with rem or :: instead of #.\r\n" +
                    "PowerShell scripts run with pwsh (PowerShell 7) when installed, otherwise Windows PowerShell.\r\n" +
                    "The working folder is this folder.\r\n");
            }

            string example = Path.Combine(folder, "example-free-ports.ps1");
            if (!File.Exists(example) && !Directory.EnumerateFiles(folder).Any(DeskOSCommandCatalog.IsScriptFile))
            {
                File.WriteAllText(example,
                    "# @title Show dev ports in use\r\n" +
                    "# @description Lists what is listening on common dev server ports\r\n" +
                    "$ports = 3000,3001,4000,5000,5173,5174,8000,8080\r\n" +
                    "$used = Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Where-Object { $ports -contains $_.LocalPort } |\r\n" +
                    "  ForEach-Object { \"$($_.LocalPort) $((Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue).ProcessName)\" } | Sort-Object -Unique\r\n" +
                    "if ($used) { \"In use: \" + ($used -join ', ') } else { 'No dev ports in use' }\r\n");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.Log($"[DeskOS] Could not create the commands folder: {ex.Message}");
        }

        Shared.Invalidate();
        return folder;
    }
}
