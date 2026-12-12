using System.Text.RegularExpressions;

namespace DeskBox.Services;

/// <summary>
/// The pure half of the DeskOS dev server supervisor: which servers a project has, a small
/// log buffer, and reading a server's output (its URL, the line that explains a crash).
/// DeskOSDevServerSupervisor starts and watches the processes.
/// </summary>
internal static partial class DeskOSDevServers
{
    /// <summary>Lines of output kept in memory for each server.</summary>
    public const int LogLines = 200;

    /// <summary>One dev server: the project it belongs to, a short name, its folder and command.</summary>
    public sealed record Spec(string Project, string ProjectFolder, string Name, string Folder, string Command)
    {
        /// <summary>Identifies the server across restarts.</summary>
        public string Key => ProjectFolder.TrimEnd('\\', '/').ToLowerInvariant() + "|" + Name.ToLowerInvariant();
    }

    public enum State
    {
        Starting,
        Running,
        Stopped,
        Crashed,
    }

    /// <summary>What the bar and command bar show for a supervised server.</summary>
    public sealed record Info(Spec Spec, State State, int? ProcessId, string? Url, string? LastLine, string LogPath, DateTime ChangedUtc);

    /// <summary>
    /// A project's dev servers: a Space's commands when given, else what DetectCommands finds
    /// (npm or pnpm "dev" scripts in the folder, frontend/ or backend/). VS Code tasks that start
    /// servers on folder open are ignored here, because DeskOS is asked to start them.
    /// </summary>
    public static List<Spec> SpecsFor(
        string projectFolder,
        IReadOnlyList<DeskOSSpace.Command>? spaceCommands,
        Func<string, bool> fileExists,
        Func<string, string?> readFile)
    {
        string folder = projectFolder.TrimEnd('\\', '/');
        string project = System.IO.Path.GetFileName(folder);
        IReadOnlyList<DeskOSSpace.Command> commands = spaceCommands is { Count: > 0 }
            ? spaceCommands
            : DeskOSSpace.DetectCommands(fileExists, readFile, folder, ignoreVsCodeTasks: true);
        var specs = new List<Spec>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DeskOSSpace.Command command in commands)
        {
            if (string.IsNullOrWhiteSpace(command.Run))
            {
                continue;
            }

            string dir = string.IsNullOrWhiteSpace(command.Dir)
                ? folder
                : System.IO.Path.IsPathRooted(command.Dir) ? command.Dir : System.IO.Path.Combine(folder, command.Dir);
            string name = string.IsNullOrWhiteSpace(command.Dir)
                ? "dev"
                : System.IO.Path.GetFileName(command.Dir.TrimEnd('\\', '/'));
            string unique = name;
            for (int n = 2; !names.Add(unique); n++)
            {
                unique = name + n;
            }

            specs.Add(new Spec(project, folder, unique, dir, command.Run.Trim()));
        }

        return specs;
    }

    /// <summary>Drops terminal colour codes and carriage-return redraws from a line of output.</summary>
    public static string Clean(string line)
    {
        string text = Ansi().Replace(line, string.Empty);
        int cr = text.LastIndexOf('\r');
        if (cr >= 0 && cr < text.Length - 1)
        {
            text = text[(cr + 1)..];
        }

        return text.TrimEnd('\r', '\n');
    }

    /// <summary>The first local URL a server printed, such as Vite's "Local: http://localhost:5173/".</summary>
    public static string? FindUrl(IEnumerable<string> lines)
    {
        foreach (string line in lines)
        {
            Match match = LocalUrl().Match(line);
            if (match.Success)
            {
                return match.Value.TrimEnd('/', '.', ',', ')');
            }
        }

        return null;
    }

    /// <summary>
    /// The line that best explains why a server stopped: the last line that mentions an error,
    /// else the last non-empty line. Null when there was no output.
    /// </summary>
    public static string? ExplainExit(IReadOnlyList<string> lines)
    {
        string? lastText = null;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            string line = lines[i].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            lastText ??= line;
            if (ErrorLine().IsMatch(line))
            {
                return Shorten(line);
            }

            if (lines.Count - i > 40)
            {
                break;
            }
        }

        return lastText is null ? null : Shorten(lastText);
    }

    /// <summary>A short status for menus: "Running · http://localhost:5173", "Crashed (exit 1)".</summary>
    public static string Describe(Info info, Func<string, string> t) => info.State switch
    {
        State.Starting => t("DeskOS.Servers.Starting"),
        State.Running => info.Url is { } url ? t("DeskOS.Servers.Running") + " · " + url : t("DeskOS.Servers.Running"),
        State.Crashed => t("DeskOS.Servers.Crashed"),
        _ => t("DeskOS.Servers.Stopped"),
    };

    /// <summary>The port in a server's URL ("http://localhost:5173" gives 5173), or 0.</summary>
    public static int PortOf(string? url) =>
        url is not null && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && !uri.IsDefaultPort ? uri.Port : 0;

    /// <summary>"ace-ai-frontend.log": the file a server's output goes to.</summary>
    public static string LogFileName(Spec spec) =>
        DeskOSSpace.Slug(spec.Project) + "-" + DeskOSSpace.Slug(spec.Name) + ".log";

    private static string Shorten(string line) => line.Length <= 160 ? line : line[..157] + "...";

    /// <summary>Keeps the last <see cref="LogLines"/> lines. Thread-safe.</summary>
    public sealed class LogBuffer
    {
        private readonly Queue<string> _lines = new();
        private readonly object _gate = new();
        private readonly int _capacity;

        public LogBuffer(int capacity = LogLines) => _capacity = capacity;

        public void Add(string line)
        {
            lock (_gate)
            {
                _lines.Enqueue(line);
                while (_lines.Count > _capacity)
                {
                    _lines.Dequeue();
                }
            }
        }

        public List<string> Snapshot()
        {
            lock (_gate)
            {
                return [.. _lines];
            }
        }
    }

    [GeneratedRegex(@"\x1B(\[[0-9;?]*[ -/]*[@-~]|\][^\x07\x1B]*(\x07|\x1B\\)|[@-Z\\-_])")]
    private static partial Regex Ansi();

    [GeneratedRegex(@"https?://(localhost|127\.0\.0\.1|\[::1\]|0\.0\.0\.0)(:\d+)?(/[^\s'""<>]*)?", RegexOptions.IgnoreCase)]
    private static partial Regex LocalUrl();

    [GeneratedRegex(@"\b(error|err!|exception|failed|fatal|cannot|eaddrinuse|enoent|panic)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorLine();
}
