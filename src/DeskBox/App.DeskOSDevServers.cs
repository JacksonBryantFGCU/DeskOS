using System.Diagnostics;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Views;

namespace DeskBox;

/// <summary>
/// DeskOS dev server supervisor, app side: logs go to the data folder, a crash shows on the
/// camera island (or as a toast when the island is off) with Restart and Show log, and every
/// server DeskOS started is stopped when DeskOS exits.
/// </summary>
public partial class App
{
    private bool _deskOSServersWired;

    private void WireDeskOSDevServers()
    {
        if (_deskOSServersWired)
        {
            return;
        }

        _deskOSServersWired = true;
        DeskOSDevServerSupervisor supervisor = DeskOSDevServerSupervisor.Shared;
        supervisor.LogFolder = Path.Combine(DeskBoxDataPathService.Current.DataDirectory, "dev-servers");
        supervisor.Crashed += info => UiDispatcherQueue?.TryEnqueue(() => OnDeskOSDevServerCrashed(info));
    }

    private void OnDeskOSDevServerCrashed(DeskOSDevServers.Info info)
    {
        Log($"[DeskOS.Servers] Crash card for {info.Spec.Project}/{info.Spec.Name}: {info.LastLine}");
        if (_deskOSBarPrefs.Island && _deskOSBar is not null)
        {
            QueueDeskOSIslandCard(DeskOSIsland.ServerCrashCard(info));
            return;
        }

        string message = DeskOSFormat(LocalizationService.T("DeskOS.Servers.CrashedToast"), info.Spec.Name, info.Spec.Project);
        if (info.LastLine is { Length: > 0 } line)
        {
            message += "\n" + line;
        }

        EnsureDeskOSCommandRunner();
        DeskOSCommandRunner.Notify?.Invoke(message, false);
    }

    /// <summary>
    /// "Start dev servers": asks first whether to open the project in VS Code Insiders too and
    /// which other running dev servers to stop, then does it. When VS Code's own tasks start
    /// the project's dev server (dev-kit projects) and the editor is opened, DeskOS doesn't start
    /// a second copy.
    /// </summary>
    private async Task AskAndStartDeskOSDevServersAsync(string folder)
    {
        string project = Path.GetFileName(folder.TrimEnd('\\', '/'));
        try
        {
            (List<DeskOSDevServers.Spec> specs, bool editorStartsServers, string? editorName,
             List<DeskOSDevServers.Info> otherDeskOS, List<DeskOSDevStatus.DevServer> otherPorts) = await Task.Run(() =>
            {
                List<DeskOSDevServers.Spec> found = DeskOSDevServers.SpecsFor(folder, null, File.Exists, DeskOSCommandProvider.ReadSmall);
                bool tasksStart = DeskOSClaudeProject.HasDevServerTask(
                    DeskOSCommandProvider.ReadSmall(Path.Combine(folder, ".vscode", "tasks.json")));
                List<DeskOSDevServers.Info> running = DeskOSDevServerSupervisor.Shared.List()
                    .Where(info => info.State is DeskOSDevServers.State.Starting or DeskOSDevServers.State.Running)
                    .ToList();
                var otherRunning = running
                    .Where(info => !string.Equals(info.Spec.ProjectFolder, folder.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var deskOSPorts = running.Select(info => DeskOSDevServers.PortOf(info.Url)).Where(port => port > 0).ToHashSet();
                var ports = DeskOSDevStatus.FilterDevServers(DeskOSPortScanner.ListListeners())
                    .Where(server => !deskOSPorts.Contains(server.Port))
                    .ToList();
                return (found, tasksStart, DeskOSCommandRunner.VsCodeName(), otherRunning, ports);
            });

            if (specs.Count == 0 && !editorStartsServers)
            {
                DeskOSCommandRunner.Notify?.Invoke(DeskOSFormat(LocalizationService.T("DeskOS.Servers.NoneFound"), project), false);
                return;
            }

            var others = new List<DeskOSStartServersWindow.Other>();
            others.AddRange(otherDeskOS.Select(info => new DeskOSStartServersWindow.Other(
                $"{info.Spec.Project} · {info.Spec.Name}{(info.Url is { } url ? " · " + url : string.Empty)}",
                StopByDefault: true)));
            others.AddRange(otherPorts.Select(server => new DeskOSStartServersWindow.Other(
                DeskOSFormat(LocalizationService.T("DeskOS.Servers.AskOutside"), server.Process, server.Port),
                StopByDefault: false)));

            var request = new DeskOSStartServersWindow.Request(
                project,
                specs.Count > 0
                    ? specs.Select(spec => $"{spec.Name} · {spec.Command}").ToList()
                    : [LocalizationService.T("DeskOS.Servers.AskEditorOnly")],
                editorName,
                editorStartsServers,
                others);
            DeskOSWindowArranger.Rect work = DeskOSWindowArranger.PrimaryWorkArea();
            DeskOSStartServersWindow.Choice? choice = await await RunOnUiDispatcherAsync(() => DeskOSStartServersWindow.AskAsync(
                LocalizationService,
                ThemeService?.EffectiveTheme ?? Microsoft.UI.Xaml.ElementTheme.Dark,
                request,
                new global::Windows.Graphics.RectInt32(work.X, work.Y, work.Width, work.Height),
                Win32Helper.GetDpiScaleForPoint(work.X + (work.Width / 2), work.Y + (work.Height / 2))));
            if (choice is null)
            {
                Log($"[DeskOS.Servers] Start for {project} cancelled");
                return;
            }

            await Task.Run(async () =>
            {
                foreach (int index in choice.Stop)
                {
                    if (index < otherDeskOS.Count)
                    {
                        DeskOSDevServerSupervisor.Shared.Stop(otherDeskOS[index].Spec.ProjectFolder);
                    }
                    else if (index - otherDeskOS.Count < otherPorts.Count)
                    {
                        StopOutsideDevServer(otherPorts[index - otherDeskOS.Count]);
                    }
                }

                if (choice.Stop.Count > 0)
                {
                    // Give the old servers a moment to let go of their ports.
                    await Task.Delay(700);
                }

                bool editorRunsServers = choice.OpenEditor && editorStartsServers;
                if (!editorRunsServers && specs.Count > 0)
                {
                    DeskOSCommandRunner.StartDevServers(folder, spaceCommands: null);
                }

                if (choice.OpenEditor)
                {
                    DeskOSCommandRunner.OpenFolderInVsCodeInsiders(folder);
                }

                Log($"[DeskOS.Servers] {project}: stopped={choice.Stop.Count} editor={choice.OpenEditor} editorRunsServers={editorRunsServers}");
            });
        }
        catch (Exception ex)
        {
            Log($"[DeskOS.Servers] Start for {project} failed: {ex}");
            DeskOSCommandRunner.Notify?.Invoke(DeskOSFormat(LocalizationService.T("DeskOS.Cmd.Failed"), ex.Message), false);
        }
    }

    private static void StopOutsideDevServer(DeskOSDevStatus.DevServer server)
    {
        try
        {
            using Process process = Process.GetProcessById(server.ProcessId);
            process.Kill(entireProcessTree: true);
            Log($"[DeskOS.Servers] Stopped {server.Process} pid={server.ProcessId} port={server.Port}");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log($"[DeskOS.Servers] Could not stop {server.Process} on {server.Port}: {ex.Message}");
        }
    }

    private void StopDeskOSDevServers()
    {
        DeskOSDevServerSupervisor.Shared.StopAll();
    }
}
