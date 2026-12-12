using DeskBox.Services;

namespace DeskBox;

/// <summary>
/// DeskOS command bar: handles "deskos:" actions picked in the Alt+D search popup.
/// Board and drawer commands run here; commands that start programs go to
/// DeskOSCommandRunner, which reports back through a desktop toast.
/// </summary>
public partial class App
{
    private bool _deskOSCommandRunnerConfigured;

    private async Task<bool> TryHandleDeskOSCommandAsync(string actionId)
    {
        if (!DeskOSCommandCatalog.TryParseActionId(actionId, out string kind, out string argument))
        {
            return false;
        }

        EnsureDeskOSCommandRunner();
        Log($"[DeskOS.Cmd] Run {kind}");
        switch (kind)
        {
            case DeskOSCommandCatalog.KindDrawer:
                // Let the search popup finish hiding so the drawer keeps focus.
                await Task.Delay(120);
                WidgetManager?.ToggleDeskOSWidgetDrawer();
                break;

            case DeskOSCommandCatalog.KindBoard:
                if (WidgetManager is { } manager)
                {
                    await Task.Delay(120);
                    if (!manager.IsDeskOSBoardEnabled)
                    {
                        manager.SetDeskOSBoardEnabled(true);
                    }
                    else
                    {
                        await manager.ToggleDeskOSBoardAsync();
                    }
                }

                break;

            case DeskOSCommandCatalog.KindLayouts:
                if (WidgetManager is { } layoutManager)
                {
                    await Task.Delay(120);
                    if (!layoutManager.IsDeskOSBoardEnabled)
                    {
                        layoutManager.SetDeskOSBoardEnabled(true);
                    }

                    layoutManager.ShowDeskOSLayoutPicker(openedByHover: false);
                }

                break;

            case DeskOSCommandCatalog.KindAddWidget:
                if (WidgetManager is { } widgetManager)
                {
                    await Task.Delay(120);
                    if (!await widgetManager.AddDeskOSWidgetAsync(argument))
                    {
                        widgetManager.ToggleDeskOSWidgetDrawer();
                    }
                }

                break;

            case DeskOSCommandCatalog.KindStatusBar:
                ToggleDeskOSStatusBar();
                break;

            case DeskOSCommandCatalog.KindSpaceOpen:
                await Task.Delay(150);
                _ = OpenDeskOSSpaceAsync(argument);
                break;

            case DeskOSCommandCatalog.KindSpaceSave:
                _ = SaveDeskOSSpaceAsync(argument);
                break;

            case DeskOSCommandCatalog.KindSpaceEdit:
                OpenDeskOSSpaceFile(argument);
                break;

            case DeskOSCommandCatalog.KindClaudeNewHint:
                DeskOSCommandRunner.Notify?.Invoke(LocalizationService.T("DeskOS.Cmd.ClaudeNewHint"), true);
                break;

            case DeskOSCommandCatalog.KindServersStart:
                // Let the search popup close first so the question has focus.
                await Task.Delay(150);
                await AskAndStartDeskOSDevServersAsync(argument);
                break;

            case DeskOSCommandCatalog.KindSpaceSaveHint:
                DeskOSCommandRunner.Notify?.Invoke(LocalizationService.T("DeskOS.Space.SaveHint"), true);
                break;

            case DeskOSCommandCatalog.KindSpacesFolder:
                Directory.CreateDirectory(DeskOSCommandProvider.SpacesFolder);
                OpenDeskOSSpaceFile(DeskOSCommandProvider.SpacesFolder);
                break;

            default:
                // Process work stays off the UI thread.
                _ = Task.Run(() => DeskOSCommandRunner.RunAsync(kind, argument));
                break;
        }

        return true;
    }

    private static void LogDeskOSToast(bool success, string message, bool shown) =>
        Log($"[DeskOS.Cmd] {(success ? "ok" : "failed")} shown={shown}: {message}");

    private void EnsureDeskOSCommandRunner()
    {
        if (_deskOSCommandRunnerConfigured)
        {
            return;
        }

        _deskOSCommandRunnerConfigured = true;
        DeskOSCommandRunner.Text = key => LocalizationService.T(key);
        DeskOSCommandRunner.Notify = (message, success) =>
            UiDispatcherQueue.TryEnqueue(() => LogDeskOSToast(success, message, DesktopToastHudService.Shared.TryShow(
                new DesktopToastRequest(
                    HintId: string.Empty,
                    Message: message,
                    Severity: success ? DesktopToastSeverity.Success : DesktopToastSeverity.Warning,
                    Priority: DesktopToastPriority.ContextualGuide,
                    ShowDismissButton: true,
                    DurationMs: success ? 4200 : 7000),
                SettingsService)));
    }
}
