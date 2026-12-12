using DeskBox.Platform;

namespace DeskBox;

/// <summary>
/// DeskOS tray additions, inserted after the first block of the tray menu:
/// widget board collapse/expand, board layouts and on/off, plus "Tidy up widgets" and
/// "Lock all widgets" for when the board is off. Also starts the board at launch.
/// Kept in its own file so upstream DeskBox merges stay small.
/// </summary>
public partial class App
{
    private const int TrayCommandDeskOSTidyUp = 60;
    private const int TrayCommandDeskOSToggleLock = 61;
    private const int TrayCommandDeskOSBoardToggle = 62;
    private const int TrayCommandDeskOSBoardEnable = 63;
    private const int TrayCommandDeskOSBoardLayouts = 64;
    private const int TrayCommandDeskOSDrawer = 65;

    private void StartDeskOSBoard()
    {
        ApplyDeskOSShortcutLayout();
        WireDeskOSDevServers();
        if (WidgetManager is { } manager)
        {
            WireDeskOSShortcuts(manager);
            manager.DeskOSDrawerTheme = () => ThemeService?.EffectiveTheme ?? Microsoft.UI.Xaml.ElementTheme.Dark;
            manager.DeskOSCreateWidgetFromIdea = idea => ShowCustomWidgetStudio(widgetId: null, initialIdea: idea, autoStartGeneration: true);
            manager.StartDeskOSBoard(UiDispatcherQueue);
            manager.SeedDeskOSWidgetLibrary();
        }

        StartDeskOSStatusBar();
    }

    private IReadOnlyList<NativeTrayMenuEntry> AddDeskOSTrayEntries(IReadOnlyList<NativeTrayMenuEntry> entries)
    {
        if (WidgetManager is not { } manager)
        {
            return entries;
        }

        var added = new List<NativeTrayMenuEntry>
        {
            NativeTrayMenuEntry.Item(
                TrayCommandDeskOSDrawer,
                LocalizationService.T("DeskOS.Tray.AddWidgets") + (manager.IsDeskOSDrawerHotkeyActive ? "    Alt+A" : string.Empty),
                "\uE710",
                isEnabled: true,
                () => RunTrayMenuActionAsync(manager.ToggleDeskOSWidgetDrawer)),
        };
        if (manager.IsDeskOSBoardEnabled)
        {
            bool collapsed = !manager.HasVisibleWidgets;
            string shortcut = manager.IsDeskOSBoardHotkeyActive ? "    Win+`" : string.Empty;
            added.Add(NativeTrayMenuEntry.Item(
                TrayCommandDeskOSBoardToggle,
                LocalizationService.T(collapsed ? "DeskOS.Tray.ExpandBoard" : "DeskOS.Tray.CollapseBoard") + shortcut,
                collapsed ? "" : "",
                isEnabled: true,
                () => RunTrayMenuActionAsync(manager.ToggleDeskOSBoardAsync)));
            added.Add(NativeTrayMenuEntry.Item(
                TrayCommandDeskOSBoardLayouts,
                LocalizationService.T("DeskOS.Tray.BoardLayouts"),
                "",
                isEnabled: !collapsed,
                () => RunTrayMenuActionAsync(() => manager.ShowDeskOSLayoutPicker(openedByHover: false))));
            added.Add(NativeTrayMenuEntry.Item(
                TrayCommandDeskOSBoardEnable,
                LocalizationService.T("DeskOS.Tray.BoardOff"),
                "",
                isEnabled: true,
                () => RunTrayMenuActionAsync(() => manager.SetDeskOSBoardEnabled(false))));
        }
        else
        {
            bool allLocked = manager.AreAllWidgetsLocked();
            added.Add(NativeTrayMenuEntry.Item(
                TrayCommandDeskOSBoardEnable,
                LocalizationService.T("DeskOS.Tray.BoardOn"),
                "",
                isEnabled: true,
                () => RunTrayMenuActionAsync(() => manager.SetDeskOSBoardEnabled(true))));
            added.Add(NativeTrayMenuEntry.Item(
                TrayCommandDeskOSTidyUp,
                LocalizationService.T("DeskOS.Tray.TidyUp"),
                "",
                isEnabled: !allLocked,
                () => RunTrayMenuActionAsync(() => { manager.TidyUpWidgets(); })));
            added.Add(NativeTrayMenuEntry.Item(
                TrayCommandDeskOSToggleLock,
                LocalizationService.T(allLocked ? "DeskOS.Tray.UnlockAll" : "DeskOS.Tray.LockAll"),
                allLocked ? "" : "",
                isEnabled: true,
                () => RunTrayMenuActionAsync(() => manager.SetAllWidgetsLocked(!allLocked))));
        }

        var list = entries.ToList();
        int insertAt = list.FindIndex(entry => entry.IsSeparator);
        list.InsertRange(insertAt < 0 ? list.Count : insertAt, added);
        return list;
    }
}
