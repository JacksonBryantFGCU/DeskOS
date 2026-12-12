using DeskBox.Services;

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

    private void StopDeskOSDevServers()
    {
        DeskOSDevServerSupervisor.Shared.StopAll();
    }
}
