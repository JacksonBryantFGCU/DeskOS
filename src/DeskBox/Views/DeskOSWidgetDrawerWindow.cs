using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Models;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;
using VirtualKey = Windows.System.VirtualKey;

namespace DeskBox.Views;

/// <summary>
/// DeskOS widget drawer (Alt+A): a borderless acrylic panel that slides in next to the
/// widget board. A search box filters every widget DeskOS can add (built-in feature
/// widgets and built-in templates); Add puts one on the board. When nothing matches,
/// it offers to create the widget from the search text in Widget Studio.
/// One instance is kept and hidden between uses.
/// </summary>
internal sealed partial class DeskOSWidgetDrawerWindow : Window
{
    private const double WidthDip = 360;
    private const long AddDismissGraceMs = 2500;

    private static DeskOSWidgetDrawerWindow? s_instance;

    private readonly AppWindow _appWindow;
    private readonly Grid _root;
    private readonly TextBox _search;
    private readonly StackPanel _results;
    private readonly Border _createCard;
    private readonly TextBlock _noMatchText;
    private readonly Button _createButton;
    private readonly TextBlock _createLabel;
    private readonly LocalizationService _loc;
    private readonly HashSet<string> _addedThisSession = new(StringComparer.Ordinal);
    private IReadOnlyList<DrawerEntry> _catalog = [];
    private DrawerActions? _actions;
    private long _suppressDismissUntil;
    private bool _isShown;

    internal sealed record DrawerEntry(
        string Key,
        string Name,
        string Description,
        string Glyph,
        string SearchText,
        WidgetKind? FeatureKind,
        string? TemplateId,
        string? PackagePath = null);

    /// <summary>What the drawer does, supplied by the widget manager.</summary>
    internal sealed record DrawerActions(
        LocalizationService Localization,
        ElementTheme Theme,
        Func<DrawerEntry, Task> Add,
        Action<string> CreateInStudio);

    private DeskOSWidgetDrawerWindow(LocalizationService loc)
    {
        _loc = loc;
        Title = "DeskOS Widget Drawer";
        WindowHandle = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(WindowHandle));
        WindowShellState.TryHideFromSwitchers(_appWindow);
        WindowShellState.TryApplyBorderlessOverlappedPresenter(_appWindow);
        int round = 2; // DWMWCP_ROUND
        Win32Helper.TrySetDwmWindowAttribute(WindowHandle, Win32Helper.DWMWA_WINDOW_CORNER_PREFERENCE, ref round);
        try
        {
            SystemBackdrop = new DesktopAcrylicBackdrop();
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Drawer] Acrylic unavailable: {ex.Message}");
        }

        var title = new TextBlock
        {
            Text = T("DeskOS.Drawer.Title", "Widgets"),
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var shortcut = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = (Brush)Application.Current.Resources["ControlFillColorSecondaryBrush"],
            Child = new TextBlock { Text = "Alt+A", FontSize = 11, Opacity = 0.75 }
        };
        var close = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 12 },
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        AutomationProperties.SetName(close, T("DeskOS.Drawer.Close", "Close"));
        close.Click += (_, _) => HideDrawer();
        var header = new Grid { ColumnSpacing = 0 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(title);
        titleRow.Children.Add(shortcut);
        header.Children.Add(titleRow);
        Grid.SetColumn(close, 2);
        header.Children.Add(close);

        _search = new TextBox
        {
            PlaceholderText = T("DeskOS.Drawer.SearchPlaceholder", "Search widgets, or describe a new one"),
            Margin = new Thickness(0, 12, 0, 10)
        };
        AutomationProperties.SetName(_search, T("DeskOS.Drawer.SearchLabel", "Search widgets"));
        _search.TextChanged += (_, _) => Refresh();
        _search.KeyDown += Search_KeyDown;

        _results = new StackPanel { Spacing = 6 };

        _noMatchText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        _createLabel = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var createContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        createContent.Children.Add(new FontIcon { Glyph = "", FontSize = 14 });
        createContent.Children.Add(_createLabel);
        _createButton = new Button
        {
            Content = createContent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 40,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        _createButton.Click += (_, _) => CreateFromSearch();
        var createPanel = new StackPanel { Spacing = 10 };
        createPanel.Children.Add(_noMatchText);
        createPanel.Children.Add(_createButton);
        createPanel.Children.Add(new TextBlock
        {
            Text = T("DeskOS.Drawer.CreateHint", "Opens Widget Studio and builds it from your description."),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.7
        });
        _createCard = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14),
            BorderThickness = new Thickness(1),
            BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
            Child = createPanel,
            Visibility = Visibility.Collapsed
        };

        var list = new StackPanel { Spacing = 10 };
        list.Children.Add(_results);
        list.Children.Add(_createCard);
        var scroller = new ScrollViewer
        {
            Content = list,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        _root = new Grid { Padding = new Thickness(16, 12, 16, 16) };
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _root.Children.Add(header);
        Grid.SetRow(_search, 1);
        _root.Children.Add(_search);
        Grid.SetRow(scroller, 2);
        _root.Children.Add(scroller);
        _root.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                HideDrawer();
            }
        };
        Content = _root;

        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated &&
                _isShown &&
                Environment.TickCount64 > _suppressDismissUntil)
            {
                HideDrawer();
            }
        };
        Closed += (_, _) => s_instance = null;
    }

    internal IntPtr WindowHandle { get; }

    internal static bool IsOpen => s_instance is { _isShown: true };

    /// <summary>Opens the drawer next to <paramref name="besideBounds"/> (the board), or closes it if open.</summary>
    internal static void Toggle(
        RectInt32 besideBounds,
        RectInt32 workArea,
        double scale,
        IReadOnlyList<DrawerEntry> catalog,
        DrawerActions actions)
    {
        if (s_instance is { _isShown: true } open)
        {
            open.HideDrawer();
            return;
        }

        s_instance ??= new DeskOSWidgetDrawerWindow(actions.Localization);
        s_instance.ShowDrawer(besideBounds, workArea, scale, catalog, actions);
    }

    private void ShowDrawer(RectInt32 besideBounds, RectInt32 workArea, double scale, IReadOnlyList<DrawerEntry> catalog, DrawerActions actions)
    {
        _catalog = catalog;
        _actions = actions;
        _addedThisSession.Clear();
        _root.RequestedTheme = actions.Theme;
        Win32Helper.SetWindowTheme(WindowHandle, actions.Theme == ElementTheme.Dark);

        int width = (int)Math.Round(WidthDip * scale);
        int gap = (int)Math.Round(10 * scale);
        int margin = (int)Math.Round(10 * scale);
        int x = besideBounds.Width > 0 ? besideBounds.X - gap - width : workArea.X + workArea.Width - margin - width;
        x = Math.Max(workArea.X + margin, x);
        int y = workArea.Y + margin;
        int height = workArea.Height - 2 * margin;
        _appWindow.MoveAndResize(new RectInt32(x, y, width, height));
        _search.Text = string.Empty;
        Refresh();
        _appWindow.Show();
        _ = Win32Helper.SetWindowPos(
            WindowHandle,
            Win32Helper.HWND_TOPMOST,
            0,
            0,
            0,
            0,
            Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE | Win32Helper.SWP_SHOWWINDOW);
        Activate();
        _ = Win32Helper.SetForegroundWindow(WindowHandle);
        _isShown = true;
        DispatcherQueue.TryEnqueue(() => _search.Focus(FocusState.Programmatic));
        App.Log($"[DeskOS.Drawer] Opened entries={catalog.Count}");
    }

    private void HideDrawer()
    {
        if (!_isShown)
        {
            return;
        }

        _isShown = false;
        _appWindow.Hide();
    }

    private void Search_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        e.Handled = true;
        DrawerEntry? first = Filter(_search.Text).FirstOrDefault(entry => !_addedThisSession.Contains(entry.Key));
        if (first is not null)
        {
            _ = AddAsync(first);
        }
        else if (!string.IsNullOrWhiteSpace(_search.Text))
        {
            CreateFromSearch();
        }
    }

    internal static IEnumerable<DrawerEntry> FilterCatalog(IReadOnlyList<DrawerEntry> catalog, string? query)
    {
        string[] words = (query ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return words.Length == 0
            ? catalog
            : catalog.Where(entry => words.All(word => entry.SearchText.Contains(word, StringComparison.OrdinalIgnoreCase)));
    }

    private IEnumerable<DrawerEntry> Filter(string? query) => FilterCatalog(_catalog, query);

    private void Refresh()
    {
        _results.Children.Clear();
        string query = _search.Text.Trim();
        List<DrawerEntry> hits = Filter(query).ToList();
        foreach (DrawerEntry entry in hits)
        {
            _results.Children.Add(BuildRow(entry));
        }

        bool noMatch = hits.Count == 0 && query.Length > 0;
        _createCard.Visibility = noMatch ? Visibility.Visible : Visibility.Collapsed;
        if (noMatch)
        {
            _noMatchText.Text = Format("DeskOS.Drawer.NoMatch", "No widget matches “{0}”.", query);
            _createLabel.Text = Format("DeskOS.Drawer.Create", "Create “{0}” as a widget", query);
        }
    }

    private FrameworkElement BuildRow(DrawerEntry entry)
    {
        var icon = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(8),
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
            Child = new FontIcon { Glyph = entry.Glyph, FontSize = 16 }
        };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        text.Children.Add(new TextBlock
        {
            Text = entry.Name,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (!string.IsNullOrWhiteSpace(entry.Description))
        {
            text.Children.Add(new TextBlock
            {
                Text = entry.Description,
                FontSize = 12,
                Opacity = 0.7,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 2,
                TextWrapping = TextWrapping.Wrap
            });
        }

        bool added = _addedThisSession.Contains(entry.Key);
        var add = new Button
        {
            Content = added ? T("DeskOS.Drawer.Added", "Added") : T("DeskOS.Drawer.Add", "Add"),
            IsEnabled = !added,
            MinWidth = 64,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(add, $"{T("DeskOS.Drawer.Add", "Add")} {entry.Name}");
        add.Click += (_, _) => _ = AddAsync(entry);

        var row = new Grid
        {
            ColumnSpacing = 12,
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(10),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"]
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(icon);
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        Grid.SetColumn(add, 2);
        row.Children.Add(add);
        return row;
    }

    private async Task AddAsync(DrawerEntry entry)
    {
        if (_actions is not { } actions || _addedThisSession.Contains(entry.Key))
        {
            return;
        }

        _suppressDismissUntil = Environment.TickCount64 + AddDismissGraceMs;
        _addedThisSession.Add(entry.Key);
        Refresh();
        try
        {
            await actions.Add(entry);

            App.Log($"[DeskOS.Drawer] Added {entry.Key}");
        }
        catch (Exception ex)
        {
            _addedThisSession.Remove(entry.Key);
            Refresh();
            App.Log($"[DeskOS.Drawer] Add failed {entry.Key}: {ex.Message}");
        }

        // Adding a widget can move focus to it; bring the drawer back so more can be added.
        _suppressDismissUntil = Environment.TickCount64 + 600;
        if (_isShown)
        {
            _ = Win32Helper.SetForegroundWindow(WindowHandle);
            _search.Focus(FocusState.Programmatic);
        }
    }

    private void CreateFromSearch()
    {
        string idea = _search.Text.Trim();
        if (idea.Length == 0)
        {
            return;
        }

        HideDrawer();
        App.Log("[DeskOS.Drawer] Create in Widget Studio");
        _actions?.CreateInStudio(idea);
    }

    private string T(string key, string fallback)
    {
        string value = _loc.T(key);
        return string.IsNullOrWhiteSpace(value) || value == key ? fallback : value;
    }

    private string Format(string key, string fallback, string arg)
    {
        string pattern = T(key, fallback);
        return pattern.Replace("{0}", arg, StringComparison.Ordinal);
    }
}
