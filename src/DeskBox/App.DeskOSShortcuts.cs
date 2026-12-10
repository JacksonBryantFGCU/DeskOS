using DeskBox.Services;

namespace DeskBox;

/// <summary>
/// DeskOS shortcut layout (2.1): moves the command bar to double-tap Ctrl and show/hide
/// widgets to Alt+W once per install, and wires the board's extra hotkeys:
/// Alt+, opens Settings, Alt+B shows or hides the status bar, Alt+Shift+S lists Spaces,
/// Alt+L picks up the top open loop.
/// Runs before the hotkey services start, so they register the new layout directly.
/// </summary>
public partial class App
{
    private const string DeskOSShortcutsStateFile = "deskos-shortcuts.txt";

    private void ApplyDeskOSShortcutLayout()
    {
        string path = Path.Combine(DeskBoxDataPathService.Current.DataDirectory, DeskOSShortcutsStateFile);
        try
        {
            if (File.Exists(path) &&
                File.ReadAllText(path).Contains("layout=" + DeskOSShortcutMigration.Version, StringComparison.Ordinal))
            {
                return;
            }

            DeskOSShortcutMigration.Result result = DeskOSShortcutMigration.Apply(SettingsService.Settings);
            Log($"[DeskOS.Shortcuts] Layout {DeskOSShortcutMigration.Version} search={result.SearchMoved} widgets={result.WidgetsMoved}");
            File.WriteAllText(path, "layout=" + DeskOSShortcutMigration.Version + "\n");
            if (!result.Changed)
            {
                return;
            }

            _ = SettingsService.SaveAsync();
            _searchHotkeyService?.RefreshRegistration();
            GlobalHotkeyService?.RefreshRegistration();
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(8));
                EnsureDeskOSCommandRunner();
                DeskOSCommandRunner.Notify?.Invoke(LocalizationService.T("DeskOS.Shortcuts.Moved"), true);
            });
        }
        catch (Exception ex)
        {
            Log($"[DeskOS.Shortcuts] Layout update failed: {ex.Message}");
        }
    }

    private void WireDeskOSShortcuts(WidgetManager manager)
    {
        manager.DeskOSOpenSettings = ShowSettings;
        manager.DeskOSToggleStatusBar = ToggleDeskOSStatusBar;
        manager.DeskOSOpenSpaces = () => OpenSearchPopupWithQuery("@");
        manager.DeskOSResumeTopLoop = ResumeTopDeskOSLoop;
        DeskOSCommandProvider.Shared.WidgetSource = manager.GetDeskOSAddableWidgets;
    }
}
