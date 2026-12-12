using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace DeskBox.Services;

/// <summary>
/// Runs a project's dev servers in the background for DeskOS: no terminal windows, the last
/// 200 lines of each server's output kept (and written to a log file), and an event when a
/// server stops without being asked to, so the island can show the crash with a Restart button.
/// Servers started here are stopped when DeskOS exits, so none are left running without a log.
/// </summary>
internal sealed class DeskOSDevServerSupervisor
{
    public static DeskOSDevServerSupervisor Shared { get; } = new();

    private readonly ConcurrentDictionary<string, Running> _servers = new(StringComparer.Ordinal);

    /// <summary>Where server logs go. Set by the app at startup.</summary>
    public string LogFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskBox", "dev-servers");

    /// <summary>A server stopped on its own: its info (state Crashed) and the line that explains it.</summary>
    public event Action<DeskOSDevServers.Info>? Crashed;

    /// <summary>Any server started, printed its URL, stopped or crashed.</summary>
    public event Action? Changed;

    /// <summary>Every server DeskOS has run since it started, newest change first.</summary>
    public List<DeskOSDevServers.Info> List() =>
        _servers.Values.Select(server => server.Info()).OrderByDescending(info => info.ChangedUtc).ToList();

    /// <summary>The servers of one project folder.</summary>
    public List<DeskOSDevServers.Info> ForProject(string projectFolder)
    {
        string key = projectFolder.TrimEnd('\\', '/');
        return List()
            .Where(info => string.Equals(info.Spec.ProjectFolder, key, StringComparison.OrdinalIgnoreCase))
            .OrderBy(info => info.Spec.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool IsRunning(string projectFolder) =>
        ForProject(projectFolder).Any(info => info.State is DeskOSDevServers.State.Starting or DeskOSDevServers.State.Running);

    /// <summary>Starts each server that isn't already running. Returns how many were started.</summary>
    public int Start(IReadOnlyList<DeskOSDevServers.Spec> specs)
    {
        int started = 0;
        foreach (DeskOSDevServers.Spec spec in specs)
        {
            if (_servers.TryGetValue(spec.Key, out Running? existing) && existing.IsAlive)
            {
                continue;
            }

            try
            {
                var server = new Running(this, spec);
                _servers[spec.Key] = server;
                server.Begin();
                started++;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
            {
                App.Log($"[DeskOS.Servers] Could not start {spec.Project}/{spec.Name}: {ex.Message}");
            }
        }

        Changed?.Invoke();
        return started;
    }

    /// <summary>Stops a project's servers (the whole process tree). Returns how many were running.</summary>
    public int Stop(string projectFolder)
    {
        int stopped = 0;
        foreach (Running server in Matching(projectFolder))
        {
            if (server.Stop())
            {
                stopped++;
            }
        }

        Changed?.Invoke();
        return stopped;
    }

    /// <summary>Stops a project's servers and starts them again with the same commands.</summary>
    public async Task<int> RestartAsync(string projectFolder, IReadOnlyList<DeskOSDevServers.Spec>? fallback = null)
    {
        List<DeskOSDevServers.Spec> specs = Matching(projectFolder).Select(server => server.Spec).ToList();
        if (specs.Count == 0 && fallback is not null)
        {
            specs = [.. fallback];
        }

        Stop(projectFolder);
        await Task.Delay(800);
        return Start(specs);
    }

    /// <summary>Stops every server DeskOS started. Called when DeskOS exits.</summary>
    public void StopAll()
    {
        foreach (Running server in _servers.Values)
        {
            server.Stop();
        }
    }

    /// <summary>The log file of a project's first server, for "Show log".</summary>
    public string? LogPathFor(string projectFolder) =>
        ForProject(projectFolder).OrderByDescending(info => info.ChangedUtc).Select(info => info.LogPath).FirstOrDefault(File.Exists);

    private IEnumerable<Running> Matching(string projectFolder)
    {
        string key = projectFolder.TrimEnd('\\', '/');
        return _servers.Values
            .Where(server => string.Equals(server.Spec.ProjectFolder, key, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private sealed class Running
    {
        private readonly DeskOSDevServerSupervisor _owner;
        private readonly DeskOSDevServers.LogBuffer _log = new();
        private readonly object _gate = new();
        private Process? _process;
        private StreamWriter? _file;
        private DeskOSDevServers.State _state = DeskOSDevServers.State.Starting;
        private string? _url;
        private string? _lastLine;
        private bool _stopRequested;
        private DateTime _changedUtc = DateTime.UtcNow;

        public Running(DeskOSDevServerSupervisor owner, DeskOSDevServers.Spec spec)
        {
            _owner = owner;
            Spec = spec;
            LogPath = Path.Combine(owner.LogFolder, DeskOSDevServers.LogFileName(spec));
        }

        public DeskOSDevServers.Spec Spec { get; }

        public string LogPath { get; }

        public bool IsAlive
        {
            get
            {
                lock (_gate)
                {
                    return _state is DeskOSDevServers.State.Starting or DeskOSDevServers.State.Running;
                }
            }
        }

        public DeskOSDevServers.Info Info()
        {
            lock (_gate)
            {
                int? pid = null;
                try
                {
                    pid = _process is { HasExited: false } p ? p.Id : null;
                }
                catch (InvalidOperationException)
                {
                }

                return new DeskOSDevServers.Info(Spec, _state, pid, _url, _lastLine, LogPath, _changedUtc);
            }
        }

        public void Begin()
        {
            Directory.CreateDirectory(_owner.LogFolder);
            _file = new StreamWriter(new FileStream(LogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false))
            {
                AutoFlush = true,
            };
            _file.WriteLine($"# DeskOS started '{Spec.Command}' in {Spec.Folder} at {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

            string comspec = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } c ? c : "cmd.exe";
            var info = new ProcessStartInfo(comspec)
            {
                Arguments = "/d /s /c \"" + Spec.Command + "\"",
                WorkingDirectory = Directory.Exists(Spec.Folder) ? Spec.Folder : Spec.ProjectFolder,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            info.Environment["FORCE_COLOR"] = "0";
            info.Environment["NO_COLOR"] = "1";
            info.Environment["BROWSER"] = "none";

            var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => OnLine(e.Data);
            process.ErrorDataReceived += (_, e) => OnLine(e.Data);
            process.Exited += (_, _) => OnExited();
            if (!process.Start())
            {
                throw new InvalidOperationException("The process did not start.");
            }

            lock (_gate)
            {
                _process = process;
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            App.Log($"[DeskOS.Servers] Started {Spec.Project}/{Spec.Name} pid={process.Id}: {Spec.Command}");
        }

        public bool Stop()
        {
            Process? process;
            lock (_gate)
            {
                if (_state is not (DeskOSDevServers.State.Starting or DeskOSDevServers.State.Running))
                {
                    return false;
                }

                _stopRequested = true;
                process = _process;
            }

            try
            {
                if (process is { HasExited: false })
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                App.Log($"[DeskOS.Servers] Stop {Spec.Project}/{Spec.Name}: {ex.Message}");
            }

            return true;
        }

        private void OnLine(string? data)
        {
            if (data is null)
            {
                return;
            }

            string line = DeskOSDevServers.Clean(data);
            _log.Add(line);
            bool changed = false;
            lock (_gate)
            {
                try
                {
                    _file?.WriteLine(line);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                }

                if (_url is null && DeskOSDevServers.FindUrl([line]) is { } url)
                {
                    _url = url;
                    _state = DeskOSDevServers.State.Running;
                    _changedUtc = DateTime.UtcNow;
                    changed = true;
                }
            }

            if (changed)
            {
                _owner.Changed?.Invoke();
            }
        }

        private void OnExited()
        {
            Process? process;
            lock (_gate)
            {
                process = _process;
            }

            int code = -1;
            try
            {
                // Let the output readers finish so the last lines are in the log, but don't wait
                // forever if a child process still holds the pipes open.
                if (process is not null)
                {
                    _ = Task.Run(process.WaitForExit).Wait(TimeSpan.FromSeconds(3));
                    code = process.ExitCode;
                }
            }
            catch (InvalidOperationException)
            {
            }

            bool crashed;
            lock (_gate)
            {
                crashed = !_stopRequested;
                _state = crashed ? DeskOSDevServers.State.Crashed : DeskOSDevServers.State.Stopped;
                _lastLine = crashed ? DeskOSDevServers.ExplainExit(_log.Snapshot()) : null;
                _changedUtc = DateTime.UtcNow;
                try
                {
                    _file?.WriteLine($"# exited with code {code} at {DateTime.Now:HH:mm:ss}{(crashed ? string.Empty : " (stopped by DeskOS)")}");
                    _file?.Dispose();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                }

                _file = null;
                process?.Dispose();
                _process = null;
            }

            App.Log($"[DeskOS.Servers] {Spec.Project}/{Spec.Name} exited code={code} crashed={crashed}");
            if (crashed)
            {
                _owner.Crashed?.Invoke(Info());
            }

            _owner.Changed?.Invoke();
        }
    }
}
