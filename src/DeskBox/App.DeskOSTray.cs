using DeskBox.Platform;

namespace DeskBox;

/// <summary>
/// DeskOS tray additions: "Tidy up widgets" and "Lock all widgets" / "Unlock all widgets",
/// inserted right after the first block of the tray menu. Kept in its own file so
/// upstream DeskBox merges stay small.
/// </summary>
public partial class App
{
    private const int TrayCommandDeskOSTidyUp = 60;
    private const int TrayCommandDeskOSToggleLock = 61;

    private IReadOnlyList<NativeTrayMenuEntry> AddDeskOSTrayEntries(IReadOnlyList<NativeTrayMenuEntry> entries)
    {
        if (WidgetManager is not { } manager)
        {
            return entries;
        }

        var list = entries.ToList();
        int insertAt = list.FindIndex(entry => entry.IsSeparator);
        if (insertAt < 0)
        {
            insertAt = list.Count;
        }

        bool allLocked = manager.AreAllWidgetsLocked();
        list.Insert(insertAt, NativeTrayMenuEntry.Item(
            TrayCommandDeskOSToggleLock,
            LocalizationService.T(allLocked ? "DeskOS.Tray.UnlockAll" : "DeskOS.Tray.LockAll"),
            allLocked ? "" : "",
            isEnabled: true,
            () => RunTrayMenuActionAsync(() => manager.SetAllWidgetsLocked(!allLocked))));
        list.Insert(insertAt, NativeTrayMenuEntry.Item(
            TrayCommandDeskOSTidyUp,
            LocalizationService.T("DeskOS.Tray.TidyUp"),
            "",
            isEnabled: !allLocked,
            () => RunTrayMenuActionAsync(() => { manager.TidyUpWidgets(); })));
        return list;
    }
}
