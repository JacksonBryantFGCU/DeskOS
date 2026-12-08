using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// The board side of DeskOS Spaces: which widgets a Space shows, and its board layout.
/// Widgets are named "custom:&lt;id&gt;" (a widget you made or added from a template) or
/// "feature:&lt;Kind&gt;" (Clipboard, Todo, Music and the other built-in widgets). Opening a Space
/// turns its widgets on and the other custom and built-in widgets off, the same as switching
/// them in Settings; other kinds of widget (file boxes, capsules) are left alone.
/// </summary>
public sealed partial class WidgetManager
{
    internal const string DeskOSSpaceCustomPrefix = "custom:";
    internal const string DeskOSSpaceFeaturePrefix = "feature:";

    /// <summary>The board's widgets right now, in board order, plus its layout for that count.</summary>
    internal List<string> CaptureDeskOSSpaceBoard(out string? layout)
    {
        layout = null;
        // Shown widgets, by their settings rather than on-screen visibility: widgets on the
        // desktop layer can be covered or tucked away while an app is in front.
        List<IDesktopWidgetWindow> visible = GetLoadedDesktopWindows()
            .Where(IsDeskOSSpaceShown)
            .ToList();
        List<string> order = _deskOSBoard?.Order ?? [];
        var entries = visible
            .OrderBy(window =>
            {
                int index = order.IndexOf(window.Config.Id);
                return index < 0 ? int.MaxValue : index;
            })
            .ThenBy(window => window.CoordinatedMoveBounds.X)
            .ThenBy(window => window.CoordinatedMoveBounds.Y)
            .Select(window => DeskOSSpaceEntry(window.Config))
            .Where(entry => entry is not null)
            .Select(entry => entry!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (_deskOSBoard is { } board && board.Layouts.TryGetValue(entries.Count, out string? saved))
        {
            layout = saved;
        }

        return entries;
    }

    private bool IsDeskOSSpaceShown(IDesktopWidgetWindow window) =>
        window.WindowHandle != IntPtr.Zero &&
        window.Config.IsVisible &&
        !window.Config.IsDisabled &&
        !IsDeleted(window.Config.Id);

    private static string? DeskOSSpaceEntry(WidgetConfig config)
    {
        if (config.WidgetKind == WidgetKind.Custom)
        {
            return DeskOSSpaceCustomPrefix + config.Id;
        }

        return FeatureWidgetSettings.IsFeatureWidget(config.WidgetKind)
            ? DeskOSSpaceFeaturePrefix + config.WidgetKind
            : null;
    }

    /// <summary>What opening a Space did to the board: how many widgets changed, and the names it hid.</summary>
    internal sealed record DeskOSSpaceBoardResult(int Changes, IReadOnlyList<string> Hidden);

    /// <summary>
    /// Shows the Space's widgets, hides the other custom and built-in widgets (unless
    /// <paramref name="hideOthers"/> is false), and sets the layout.
    /// </summary>
    internal async Task<DeskOSSpaceBoardResult> ApplyDeskOSSpaceBoardAsync(IReadOnlyList<string> entries, string? layout, bool hideOthers = true)
    {
        if (!HasUiThreadAccess())
        {
            return await RunOnUiThreadAsync(() => ApplyDeskOSSpaceBoardAsync(entries, layout, hideOthers));
        }

        var wanted = new HashSet<string>(entries, StringComparer.Ordinal);
        int changes = 0;
        var hidden = new List<string>();

        // Hide what the Space doesn't use.
        foreach (IDesktopWidgetWindow window in GetLoadedDesktopWindows()
                     .Where(IsDeskOSSpaceShown)
                     .ToList())
        {
            if (!hideOthers)
            {
                break;
            }

            string? entry = DeskOSSpaceEntry(window.Config);
            if (entry is null || wanted.Contains(entry))
            {
                continue;
            }

            if (await SetDeskOSSpaceEntryEnabledAsync(entry, enabled: false))
            {
                hidden.Add(DeskOSSpaceWidgetName(window.Config));
            }

            changes++;
        }

        // Show what it does.
        var visibleNow = GetLoadedDesktopWindows()
            .Where(IsDeskOSSpaceShown)
            .Select(window => DeskOSSpaceEntry(window.Config))
            .Where(entry => entry is not null)
            .ToHashSet(StringComparer.Ordinal);
        foreach (string entry in entries)
        {
            if (!visibleNow.Contains(entry) && await SetDeskOSSpaceEntryEnabledAsync(entry, enabled: true))
            {
                changes++;
            }
        }

        if (_deskOSBoard is { } board)
        {
            // Board order follows the Space's list; ids for built-in widgets resolve once they load.
            board.Order = entries
                .Select(ResolveDeskOSSpaceEntryId)
                .Where(id => id is not null)
                .Select(id => id!)
                .ToList();
            if (!string.IsNullOrWhiteSpace(layout) &&
                (layout == DeskOSBoardLayout.Natural || DeskOSBoardLayout.TryParse(layout, out _)))
            {
                int count = layout == DeskOSBoardLayout.Natural ? entries.Count : DeskOSBoardLayout.CountOf(layout);
                if (count > 0)
                {
                    board.Layouts[count] = layout;
                }
            }

            board.Assigned.Clear();
            board.Collapsed = false;
            SaveDeskOSBoardState(board);
        }

        App.Log($"[DeskOS.Spaces] Board applied widgets={entries.Count} changes={changes} hidden={hidden.Count} layout={layout ?? "(unchanged)"}");
        DeskOSBoardTick();
        return new DeskOSSpaceBoardResult(changes, hidden.Distinct(StringComparer.Ordinal).ToList());
    }

    private string DeskOSSpaceWidgetName(WidgetConfig config)
    {
        if (config.WidgetKind != WidgetKind.Custom)
        {
            foreach ((WidgetKind kind, string titleKey, _, _, _) in DeskOSDrawerFeatureWidgets)
            {
                if (kind == config.WidgetKind)
                {
                    return Localized(titleKey, kind.ToString());
                }
            }

            return config.WidgetKind.ToString();
        }

        return string.IsNullOrWhiteSpace(config.Name) ? Localized("DeskOS.Space.UnnamedWidget", "Custom widget") : config.Name;
    }

    private string? ResolveDeskOSSpaceEntryId(string entry)
    {
        if (entry.StartsWith(DeskOSSpaceCustomPrefix, StringComparison.Ordinal))
        {
            return entry[DeskOSSpaceCustomPrefix.Length..];
        }

        if (entry.StartsWith(DeskOSSpaceFeaturePrefix, StringComparison.Ordinal) &&
            Enum.TryParse(entry[DeskOSSpaceFeaturePrefix.Length..], ignoreCase: true, out WidgetKind kind))
        {
            return _settingsService.Settings.WidgetLayout.Widgets
                .FirstOrDefault(config => config.WidgetKind == kind && !IsDeleted(config.Id))?.Id;
        }

        return null;
    }

    private async Task<bool> SetDeskOSSpaceEntryEnabledAsync(string entry, bool enabled)
    {
        try
        {
            if (entry.StartsWith(DeskOSSpaceCustomPrefix, StringComparison.Ordinal))
            {
                string id = entry[DeskOSSpaceCustomPrefix.Length..];
                if (FindConfig(id) is null || IsDeleted(id))
                {
                    return false;
                }

                await SetCustomWidgetInstanceEnabledAsync(id, enabled);
                return true;
            }

            if (entry.StartsWith(DeskOSSpaceFeaturePrefix, StringComparison.Ordinal) &&
                Enum.TryParse(entry[DeskOSSpaceFeaturePrefix.Length..], ignoreCase: true, out WidgetKind kind) &&
                FeatureWidgetSettings.IsFeatureWidget(kind) &&
                kind != WidgetKind.Custom)
            {
                await SetFeatureWidgetEnabledAsync(kind, enabled, reveal: enabled);
                return true;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Spaces] Could not {(enabled ? "show" : "hide")} {entry}: {ex.Message}");
        }

        return false;
    }
}
