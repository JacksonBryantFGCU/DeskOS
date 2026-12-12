using System.Diagnostics;
using System.Text;

namespace DeskBox.Services;

/// <summary>
/// Runs DeskOS command-bar commands that start programs: VS Code, Windows Terminal, git,
/// script commands and dev-kit. Everything here is fire-and-forget from the search popup;
/// results come back through <see cref="Notify"/> as a short toast.
/// Window commands (drawer, board, layouts) are handled by the app, not here.
/// </summary>
internal static class DeskOSCommandRunner
{
    private static readonly TimeSpan HiddenRunTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Message, and whether it is a success (false shows a warning toast).</summary>
    public static Action<string, bool>? Notify { get; set; }

    public static Func<string, string> Text { get; set; } = key => key;

    public static async Task RunAsync(string kind, string argument)
    {
        try
        {
            switch (kind)
            {
                case DeskOSCommandCatalog.KindCode:
                    OpenInVsCode(argument);
                    break;
                case DeskOSCommandCatalog.KindTerminal:
                    OpenTerminal(argument, command: null);
                    break;
                case DeskOSCommandCatalog.KindFolder:
                    StartShell(argument);
                    break;
                case DeskOSCommandCatalog.KindPull:
                    await GitPullAsync(argument);
                    break;
                case DeskOSCommandCatalog.KindWork:
                    await WorkAsync(argument);
                    break;
                case DeskOSCommandCatalog.KindNewApp:
                    NewApp(argument);
                    break;
                case DeskOSCommandCatalog.KindScript:
                    await RunScriptAsync(argument);
                    break;
                case DeskOSCommandCatalog.KindCommandsFolder:
                    StartShell(DeskOSCommandProvider.EnsureCommandsFolder());
                    break;
                case DeskOSCommandCatalog.KindClaude:
                    StartClaudeCode(argument);
                    break;
                case DeskOSCommandCatalog.KindClaudeNew:
                    await StartClaudeCodeInNewProjectAsync(argument);
                    break;
                case DeskOSCommandCatalog.KindServersStart:
                    StartDevServers(argument, spaceCommands: null);
                    break;
                case DeskOSCommandCatalog.KindServersStop:
                    StopDevServers(argument);
                    break;
                case DeskOSCommandCatalog.KindServersRestart:
                    await RestartDevServersAsync(argument);
                    break;
                case DeskOSCommandCatalog.KindServersLog:
                    OpenDevServerLog(argument);
                    break;
                default:
                    App.Log($"[DeskOS] Unknown command kind '{kind}'");
                    break;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS] Command {kind} failed: {ex.Message}");
            Notify?.Invoke(Format(Text("DeskOS.Cmd.Failed"), ex.Message), false);
        }
    }

    /// <summary>
    /// Opens the project in VS Code Insiders with Claude Code running in its terminal
    /// ("claude --dangerously-skip-permissions"), started by a VS Code task that runs when the
    /// folder opens, as dev-kit projects do. The task is added to .vscode/tasks.json if missing.
    /// </summary>
    internal static void StartClaudeCode(string folder)
    {
        string project = Path.GetFileName(folder.TrimEnd('\\', '/'));
        if (!Directory.Exists(folder))
        {
            Notify?.Invoke(Format(Text("DeskOS.Cmd.Failed"), folder), false);
            return;
        }

        if (DeskOSClaudeSubscription.FindClaude() is null)
        {
            Notify?.Invoke(Text("DeskOS.Cmd.NoClaude"), false);
            return;
        }

        string? editor = FindVsCodeInsiders();
        if (editor is null)
        {
            Notify?.Invoke(Text("DeskOS.Cmd.NoVsCode"), false);
            return;
        }

        string tasksPath = Path.Combine(folder, ".vscode", "tasks.json");
        string? tasks = DeskOSCommandProvider.ReadSmall(tasksPath);
        if (!DeskOSClaudeProject.HasClaudeTask(tasks))
        {
            string? updated = tasks is null ? DeskOSClaudeProject.NewTasksJson() : DeskOSClaudeProject.AddClaudeTask(tasks);
            if (updated is null)
            {
                Notify?.Invoke(Format(Text("DeskOS.Claude.TasksUnreadable"), project), false);
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(tasksPath)!);
                File.WriteAllText(tasksPath, updated);
                App.Log($"[DeskOS] Added the Claude task to {tasksPath}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Notify?.Invoke(Format(Text("DeskOS.Cmd.Failed"), ex.Message), false);
                return;
            }
        }

        // An open window doesn't run folder-open tasks again, so say how to start Claude there.
        bool alreadyOpen = Platform.DeskOSWindowArranger.ListAppWindows(includeMinimized: true)
            .Any(window => window.Process.Contains("Code", StringComparison.OrdinalIgnoreCase) &&
                           DeskOSClaudeProject.TitleIsProject(window.Title, project, folder));
        App.Log($"[DeskOS] Claude Code in {folder} (VS Code open already={alreadyOpen})");
        OpenFolderInVsCodeInsiders(folder);
        Notify?.Invoke(Format(Text(alreadyOpen ? "DeskOS.Claude.AlreadyOpen" : "DeskOS.Claude.Opening"), project), true);
    }

    /// <summary>Makes a new project folder (with git) in the projects folder and starts Claude Code there.</summary>
    internal static async Task StartClaudeCodeInNewProjectAsync(string name)
    {
        string? folderName = DeskOSClaudeProject.ProjectFolderName(name);
        if (folderName is null)
        {
            Notify?.Invoke(Format(Text("DeskOS.Cmd.Failed"), name), false);
            return;
        }

        string folder = Path.Combine(DeskOSCommandProvider.ProjectsRoot, folderName);
        if (!Directory.Exists(folder))
        {
            Directory.CreateDirectory(folder);
            if (FindOnPath("git.exe") is { } git)
            {
                RunResult init = await RunHiddenAsync(git, ["init", "-q"], folder);
                App.Log($"[DeskOS] git init {folder}: {init.ExitCode}");
            }

            DeskOSCommandProvider.Shared.Invalidate();
            Notify?.Invoke(Format(Text("DeskOS.Claude.Created"), folderName), true);
        }

        StartClaudeCode(folder);
    }

    /// <summary>Opens a folder in VS Code Insiders (or VS Code when Insiders isn't installed).</summary>
    internal static bool OpenFolderInVsCodeInsiders(string folder)
    {
        string? editor = FindVsCodeInsiders();
        if (editor is null)
        {
            Notify?.Invoke(Text("DeskOS.Cmd.NoVsCode"), false);
            return false;
        }

        var info = new ProcessStartInfo(editor) { UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add(folder);
        using Process? _ = Process.Start(info);
        return true;
    }

    /// <summary>VS Code Insiders' command, else VS Code's; null when neither is installed.</summary>
    internal static string? FindVsCodeInsiders()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (string candidate in new[]
                 {
                     Path.Combine(local, "Programs", "Microsoft VS Code Insiders", "bin", "code-insiders.cmd"),
                     Path.Combine(programFiles, "Microsoft VS Code Insiders", "bin", "code-insiders.cmd"),
                 })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return FindOnPath("code-insiders.cmd") ?? FindVsCode();
    }

    /// <summary>"VS Code Insiders" or "VS Code", for labels.</summary>
    internal static string? VsCodeName() =>
        FindVsCodeInsiders() is { } path
            ? path.Contains("insiders", StringComparison.OrdinalIgnoreCase) ? "VS Code Insiders" : "VS Code"
            : null;

    /// <summary>Starts a project's dev servers in the background. Returns how many started.</summary>
    internal static int StartDevServers(string folder, IReadOnlyList<DeskOSSpace.Command>? spaceCommands)
    {
        List<DeskOSDevServers.Spec> specs = DeskOSDevServers.SpecsFor(folder, spaceCommands, File.Exists, DeskOSCommandProvider.ReadSmall);
        string project = Path.GetFileName(folder.TrimEnd('\\', '/'));
        if (specs.Count == 0)
        {
            Notify?.Invoke(Format(Text("DeskOS.Servers.NoneFound"), project), false);
            return 0;
        }

        int started = DeskOSDevServerSupervisor.Shared.Start(specs);
        Notify?.Invoke(
            started == 0
                ? Format(Text("DeskOS.Servers.AlreadyRunning"), project)
                : Format(Text("DeskOS.Servers.StartedToast"), started, project),
            true);
        return started;
    }

    private static void StopDevServers(string folder)
    {
        int stopped = DeskOSDevServerSupervisor.Shared.Stop(folder);
        Notify?.Invoke(Format(Text("DeskOS.Servers.StoppedToast"), stopped, Path.GetFileName(folder.TrimEnd('\\', '/'))), true);
    }

    internal static async Task RestartDevServersAsync(string folder)
    {
        List<DeskOSDevServers.Spec> fallback = DeskOSDevServers.SpecsFor(folder, null, File.Exists, DeskOSCommandProvider.ReadSmall);
        int started = await DeskOSDevServerSupervisor.Shared.RestartAsync(folder, fallback);
        Notify?.Invoke(Format(Text("DeskOS.Servers.RestartedToast"), started, Path.GetFileName(folder.TrimEnd('\\', '/'))), started > 0);
    }

    internal static void OpenDevServerLog(string folderOrLog)
    {
        string? log = folderOrLog.EndsWith(".log", StringComparison.OrdinalIgnoreCase) && File.Exists(folderOrLog)
            ? folderOrLog
            : DeskOSDevServerSupervisor.Shared.LogPathFor(folderOrLog);
        if (log is null)
        {
            Notify?.Invoke(Text("DeskOS.Servers.NoLog"), false);
            return;
        }

        StartShell(log);
    }

    private static void OpenInVsCode(string path)
    {
        string? code = FindVsCode();
        if (code is null)
        {
            Notify?.Invoke(Text("DeskOS.Cmd.NoVsCode"), false);
            return;
        }

        var info = new ProcessStartInfo(code) { UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add(path);
        using Process? _ = Process.Start(info);
    }

    /// <summary>Opens Windows Terminal in <paramref name="folder"/>, optionally running a PowerShell command there.</summary>
    private static void OpenTerminal(string folder, string? command)
    {
        string? wt = FindOnPath("wt.exe");
        string shell = FindPowerShell();
        if (wt is not null)
        {
            var info = new ProcessStartInfo(wt) { UseShellExecute = false };
            info.ArgumentList.Add("-d");
            info.ArgumentList.Add(folder);
            if (command is not null)
            {
                // -EncodedCommand keeps wt from splitting the command on ';'.
                info.ArgumentList.Add(shell);
                info.ArgumentList.Add("-NoExit");
                info.ArgumentList.Add("-EncodedCommand");
                info.ArgumentList.Add(Encode(command));
            }

            using Process? _ = Process.Start(info);
            return;
        }

        var fallback = new ProcessStartInfo(shell) { UseShellExecute = true, WorkingDirectory = folder };
        if (command is not null)
        {
            fallback.ArgumentList.Add("-NoExit");
            fallback.ArgumentList.Add("-EncodedCommand");
            fallback.ArgumentList.Add(Encode(command));
        }

        using Process? started = Process.Start(fallback);
    }

    /// <summary>Starts a program for a Space. Returns false if it could not be started.</summary>
    internal static bool StartProgram(string file, string arguments, string? workingDirectory)
    {
        try
        {
            bool isScript = file.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                            file.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
            var info = new ProcessStartInfo(isScript || Path.IsPathRooted(file) ? file : FindOnPath(file + ".exe") ?? FindOnPath(file + ".cmd") ?? file)
            {
                Arguments = arguments,
                UseShellExecute = !isScript,
                CreateNoWindow = isScript,
            };
            if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
            {
                info.WorkingDirectory = workingDirectory;
            }

            using Process? _ = Process.Start(info);
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS] Could not start {file}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Opens one new Windows Terminal window with a tab per command, each in its folder.</summary>
    internal static bool StartTerminalCommands(IReadOnlyList<(string Folder, string Command)> commands)
    {
        if (commands.Count == 0)
        {
            return false;
        }

        string shell = FindPowerShell();
        string? wt = FindOnPath("wt.exe");
        try
        {
            if (wt is null)
            {
                foreach ((string folder, string command) in commands)
                {
                    var single = new ProcessStartInfo(shell) { UseShellExecute = true, WorkingDirectory = folder };
                    single.ArgumentList.Add("-NoExit");
                    single.ArgumentList.Add("-EncodedCommand");
                    single.ArgumentList.Add(Encode(command));
                    using Process? started = Process.Start(single);
                }

                return true;
            }

            var info = new ProcessStartInfo(wt) { UseShellExecute = false };
            info.ArgumentList.Add("-w");
            info.ArgumentList.Add("new");
            for (int i = 0; i < commands.Count; i++)
            {
                if (i > 0)
                {
                    info.ArgumentList.Add(";");
                    info.ArgumentList.Add("new-tab");
                }

                info.ArgumentList.Add("-d");
                info.ArgumentList.Add(commands[i].Folder);
                info.ArgumentList.Add(shell);
                info.ArgumentList.Add("-NoExit");
                info.ArgumentList.Add("-EncodedCommand");
                info.ArgumentList.Add(Encode(commands[i].Command));
            }

            using Process? _ = Process.Start(info);
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS] Could not start terminal commands: {ex.Message}");
            return false;
        }
    }

    private static void StartShell(string target)
    {
        using Process? _ = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }

    private static async Task GitPullAsync(string path)
    {
        string name = Path.GetFileName(path.TrimEnd('\\', '/'));
        string git = FindOnPath("git.exe") ?? "git";
        RunResult result = await RunHiddenAsync(git, ["-C", path, "pull", "--ff-only"], path);
        string detail = DeskOSCommandCatalog.SummarizeOutput(result.ExitCode == 0 ? result.Output : result.Error + "\n" + result.Output)
                        ?? string.Empty;
        Notify?.Invoke(
            Format(Text(result.ExitCode == 0 ? "DeskOS.Cmd.PullDone" : "DeskOS.Cmd.PullFailed"), name, detail),
            result.ExitCode == 0);
    }

    private static async Task WorkAsync(string projectName)
    {
        string? devKit = DeskOSCommandProvider.DevKitScript;
        if (devKit is null)
        {
            Notify?.Invoke(Text("DeskOS.Cmd.NoDevKit"), false);
            return;
        }

        Notify?.Invoke(Format(Text("DeskOS.Cmd.WorkStarting"), projectName), true);
        string command = $". '{Quote(devKit)}'; work '{Quote(projectName)}'";
        RunResult result = await RunHiddenAsync(
            FindPowerShell(),
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command],
            DeskOSCommandProvider.ProjectsRoot);
        if (result.ExitCode != 0)
        {
            Notify?.Invoke(Format(Text("DeskOS.Cmd.Failed"), DeskOSCommandCatalog.SummarizeOutput(result.Error + "\n" + result.Output) ?? "work"), false);
        }
    }

    /// <summary>Runs dev-kit's new-app in a visible terminal, since it prints progress and can take a minute.</summary>
    private static void NewApp(string argument)
    {
        string? devKit = DeskOSCommandProvider.DevKitScript;
        if (devKit is null)
        {
            Notify?.Invoke(Text("DeskOS.Cmd.NoDevKit"), false);
            return;
        }

        string[] parts = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 ||
            Array.IndexOf(DeskOSCommandCatalog.NewAppTemplates, parts[0]) < 0 ||
            !DeskOSCommandCatalog.IsValidProjectName(parts[1]))
        {
            return;
        }

        string supabase = parts.Length > 2 && parts[2].Equals("-Supabase", StringComparison.OrdinalIgnoreCase) ? " -Supabase" : string.Empty;
        OpenTerminal(DeskOSCommandProvider.ProjectsRoot, $". '{Quote(devKit)}'; new-app {parts[0]} {parts[1]}{supabase}");
        DeskOSCommandProvider.Shared.Invalidate();
    }

    private static async Task RunScriptAsync(string path)
    {
        if (!File.Exists(path) || !DeskOSCommandCatalog.IsScriptFile(path))
        {
            Notify?.Invoke(Format(Text("DeskOS.Cmd.Failed"), Path.GetFileName(path)), false);
            DeskOSCommandProvider.Shared.Invalidate();
            return;
        }

        string folder = Path.GetDirectoryName(path) ?? DeskOSCommandProvider.CommandsFolder;
        DeskOSCommandCatalog.ScriptHeader header;
        try
        {
            header = DeskOSCommandCatalog.ParseScriptHeader(File.ReadAllText(path));
        }
        catch (IOException)
        {
            header = new DeskOSCommandCatalog.ScriptHeader(null, null, false);
        }

        string title = header.Title ?? DeskOSCommandCatalog.TitleFromFileName(path);
        bool isPowerShell = Path.GetExtension(path).Equals(".ps1", StringComparison.OrdinalIgnoreCase);

        if (header.UseTerminal)
        {
            // PowerShell runs .ps1, .cmd and .bat files the same way.
            OpenTerminal(folder, $"& '{Quote(path)}'");
            return;
        }

        RunResult result = isPowerShell
            ? await RunHiddenAsync(FindPowerShell(), ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", path], folder)
            : await RunHiddenAsync(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", path], folder);

        string? summary = DeskOSCommandCatalog.SummarizeOutput(result.ExitCode == 0 ? result.Output : result.Error + "\n" + result.Output);
        if (result.ExitCode == 0)
        {
            Notify?.Invoke(summary is null ? Format(Text("DeskOS.Cmd.ScriptDone"), title) : $"{title}: {summary}", true);
        }
        else
        {
            Notify?.Invoke(Format(Text("DeskOS.Cmd.ScriptFailed"), title, summary ?? $"exit code {result.ExitCode}"), false);
        }
    }

    internal readonly record struct RunResult(int ExitCode, string Output, string Error);

    internal static async Task<RunResult> RunHiddenAsync(string file, IEnumerable<string> args, string workingDirectory)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDirectory,
        };
        foreach (string arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {file}");
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(HiddenRunTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
            }

            return new RunResult(-1, string.Empty, "Timed out after 5 minutes");
        }

        return new RunResult(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    internal static string? FindOnPath(string exe)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        foreach (string dir in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim().Trim('"'), exe);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (ArgumentException)
            {
            }
        }

        return null;
    }

    private static string FindPowerShell()
    {
        string? pwsh = FindOnPath("pwsh.exe");
        if (pwsh is not null)
        {
            return pwsh;
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string seven = Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe");
        if (File.Exists(seven))
        {
            return seven;
        }

        return Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    }

    private static string? FindVsCode()
    {
        string? code = FindOnPath("code.cmd");
        if (code is not null)
        {
            return code;
        }

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (string candidate in new[]
                 {
                     Path.Combine(local, "Programs", "Microsoft VS Code", "bin", "code.cmd"),
                     Path.Combine(programFiles, "Microsoft VS Code", "bin", "code.cmd"),
                     Path.Combine(local, "Programs", "Microsoft VS Code Insiders", "bin", "code-insiders.cmd"),
                 })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return FindOnPath("code-insiders.cmd");
    }

    /// <summary>Escapes a value for a single-quoted PowerShell string.</summary>
    internal static string Quote(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    internal static string Encode(string command) => Convert.ToBase64String(Encoding.Unicode.GetBytes(command));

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
}
