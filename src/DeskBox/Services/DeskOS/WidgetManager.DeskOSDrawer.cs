using DeskBox.Models;
using DeskBox.Views;
using Windows.Graphics;

namespace DeskBox.Services;

/// <summary>
/// DeskOS widget drawer (Alt+A): lists every widget DeskOS can add, built-in feature
/// widgets first, then the built-in templates, and opens beside the widget board.
/// </summary>
public sealed partial class WidgetManager
{
    private static readonly (WidgetKind Kind, string TitleKey, string Glyph, string DescriptionKey, string Description)[] DeskOSDrawerFeatureWidgets =
    [
        (WidgetKind.Clipboard, "Clipboard.Title", "", "DeskOS.Drawer.Desc.Clipboard", "Copy history with search"),
        (WidgetKind.QuickCapture, "QuickCapture.Name", "", "DeskOS.Drawer.Desc.QuickCapture", "Notes you can jot down fast"),
        (WidgetKind.Todo, "Todo.Title", "", "DeskOS.Drawer.Desc.Todo", "Tasks with reminders"),
        (WidgetKind.Weather, "Weather.Title", "", "DeskOS.Drawer.Desc.Weather", "Now and the next few hours"),
        (WidgetKind.Glance, "Glance.Title", "", "DeskOS.Drawer.Desc.Glance", "Date, calendar and agenda"),
        (WidgetKind.Music, "Music.Title", "", "DeskOS.Drawer.Desc.Music", "What's playing, with controls"),
    ];

    /// <summary>The app's current theme, for the drawer. Set by the app at startup.</summary>
    public Func<Microsoft.UI.Xaml.ElementTheme>? DeskOSDrawerTheme { get; set; }

    /// <summary>Opens Widget Studio to build a widget from a description. Set by the app at startup.</summary>
    public Action<string>? DeskOSCreateWidgetFromIdea { get; set; }

    /// <summary>Opens the widget drawer beside the board, or closes it if it is open.</summary>
    public void ToggleDeskOSWidgetDrawer()
    {
        try
        {
            if (!TryGetPrimaryWorkArea(out RectInt32 workArea))
            {
                return;
            }

            double scale = WidgetPositioningService.GetDpiScale(workArea);
            RectInt32 beside = _deskOSBoard is { Enabled: true, Collapsed: false, MemberCount: > 0 } board
                ? board.PanelBounds
                : default;
            var actions = new DeskOSWidgetDrawerWindow.DrawerActions(
                _localizationService,
                DeskOSDrawerTheme?.Invoke() ?? Microsoft.UI.Xaml.ElementTheme.Dark,
                AddFromDeskOSDrawerAsync,
                idea => DeskOSCreateWidgetFromIdea?.Invoke(idea));
            DeskOSWidgetDrawerWindow.Toggle(beside, workArea, scale, BuildDeskOSDrawerCatalog(), actions);
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Drawer] Toggle failed: {ex}");
        }
    }

    private async Task AddFromDeskOSDrawerAsync(DeskOSWidgetDrawerWindow.DrawerEntry entry)
    {
        if (entry.FeatureKind is { } kind)
        {
            await SetFeatureWidgetEnabledAsync(kind, true, reveal: true);
        }
        else if (entry.TemplateId is { } templateId)
        {
            await CreateCustomWidgetAsync(templateId);
        }
    }

    /// <summary>The widgets the drawer can add, for the command bar's '#' prefix.</summary>
    internal IReadOnlyList<DeskOSCommandCatalog.WidgetEntry> GetDeskOSAddableWidgets() =>
        BuildDeskOSDrawerCatalog()
            .Select(entry => new DeskOSCommandCatalog.WidgetEntry(entry.Key, entry.Name, entry.Description, entry.Glyph, entry.SearchText))
            .ToList();

    /// <summary>Adds a widget by drawer id ("feature:&lt;Kind&gt;" or "template:&lt;id&gt;").</summary>
    public async Task<bool> AddDeskOSWidgetAsync(string id)
    {
        DeskOSWidgetDrawerWindow.DrawerEntry? entry = BuildDeskOSDrawerCatalog()
            .FirstOrDefault(candidate => string.Equals(candidate.Key, id, StringComparison.Ordinal));
        if (entry is null)
        {
            App.Log($"[DeskOS.Drawer] No widget {id}");
            return false;
        }

        await AddFromDeskOSDrawerAsync(entry);
        return true;
    }

    private IReadOnlyList<DeskOSWidgetDrawerWindow.DrawerEntry> BuildDeskOSDrawerCatalog()
    {
        var entries = new List<DeskOSWidgetDrawerWindow.DrawerEntry>();
        foreach ((WidgetKind kind, string titleKey, string glyph, string descriptionKey, string description) in DeskOSDrawerFeatureWidgets)
        {
            if (GetFeatureWidgetEnabledState(kind) &&
                _settingsService.Settings.WidgetLayout.Widgets.Any(widget => widget.WidgetKind == kind && !widget.IsDisabled))
            {
                // Already on the desktop: feature widgets are one of a kind.
                continue;
            }

            string name = Localized(titleKey, kind.ToString());
            string desc = Localized(descriptionKey, description);
            entries.Add(new DeskOSWidgetDrawerWindow.DrawerEntry(
                $"feature:{kind}",
                name,
                desc,
                glyph,
                $"{name} {desc} {kind}",
                kind,
                null));
        }

        foreach (CustomWidgetPresetInfo preset in CustomWidgetTemplates.Presets)
        {
            string name = Localized(preset.NameKey, preset.DefaultTitle);
            string desc = Localized(preset.DescriptionKey, string.Empty);
            string tag = string.IsNullOrWhiteSpace(preset.FeatureTagKey) ? string.Empty : Localized(preset.FeatureTagKey, string.Empty);
            entries.Add(new DeskOSWidgetDrawerWindow.DrawerEntry(
                $"template:{preset.Id}",
                name,
                desc,
                string.IsNullOrWhiteSpace(preset.MonochromeFallbackGlyph) ? "" : preset.MonochromeFallbackGlyph,
                $"{name} {desc} {tag} {preset.Id}",
                null,
                preset.Id));
        }

        return entries;
    }

    private string Localized(string key, string fallback)
    {
        string value = _localizationService.T(key);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal) ? fallback : value;
    }
}
