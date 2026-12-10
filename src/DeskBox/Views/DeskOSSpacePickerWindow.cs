using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;
using VirtualKey = Windows.System.VirtualKey;

namespace DeskBox.Views;

/// <summary>
/// DeskOS "Save Space" picker: lists the open windows with a check box each (all ticked),
/// plus one for the board's widgets, so you can leave out a stray window before saving.
/// Enter saves, Escape cancels. Returns the chosen window indexes, or null when cancelled.
/// </summary>
internal sealed partial class DeskOSSpacePickerWindow : Window
{
    private const double WidthDip = 460;
    private const double HeightDip = 540;

    private readonly AppWindow _appWindow;
    private readonly Grid _root;
    private readonly List<CheckBox> _windowBoxes = [];
    private readonly CheckBox? _widgetsBox;
    private readonly Button _save;
    private readonly TaskCompletionSource<Choice?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly LocalizationService _loc;

    /// <summary>One open window: its app name and title.</summary>
    internal sealed record Item(string AppName, string Title);

    /// <summary>What to save: the ticked windows (by index) and whether to keep the widgets.</summary>
    internal sealed record Choice(IReadOnlyList<int> Windows, bool IncludeWidgets);

    private DeskOSSpacePickerWindow(LocalizationService loc, ElementTheme theme, string spaceName, IReadOnlyList<Item> items, int widgetCount)
    {
        _loc = loc;
        Title = "DeskOS Save Space";
        IntPtr hwnd = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
        WindowShellState.TryApplyBorderlessOverlappedPresenter(_appWindow);
        int round = 2; // DWMWCP_ROUND
        Win32Helper.TrySetDwmWindowAttribute(hwnd, Win32Helper.DWMWA_WINDOW_CORNER_PREFERENCE, ref round);
        Win32Helper.SetWindowTheme(hwnd, theme == ElementTheme.Dark);
        try
        {
            SystemBackdrop = new MicaBackdrop();
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Spaces] Mica unavailable: {ex.Message}");
        }

        var heading = new TextBlock
        {
            Text = Format(T("DeskOS.Space.PickTitle", "Save Space \"{0}\""), spaceName),
            FontSize = 18,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var hint = new TextBlock
        {
            Text = T("DeskOS.Space.PickHint", "Untick anything this Space shouldn't open or arrange."),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75,
            Margin = new Thickness(0, 4, 0, 12),
        };

        var list = new StackPanel { Spacing = 2 };
        for (int i = 0; i < items.Count; i++)
        {
            Item item = items[i];
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = item.AppName, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            text.Children.Add(new TextBlock { Text = item.Title, FontSize = 12, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis });
            var box = new CheckBox { IsChecked = true, Content = text, HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(box, $"{item.AppName}: {item.Title}");
            box.Checked += (_, _) => UpdateSave();
            box.Unchecked += (_, _) => UpdateSave();
            _windowBoxes.Add(box);
            list.Children.Add(box);
        }

        if (items.Count == 0)
        {
            list.Children.Add(new TextBlock { Text = T("DeskOS.Space.PickNoWindows", "No open windows. The Space will keep just the widgets."), Opacity = 0.75, TextWrapping = TextWrapping.Wrap });
        }

        if (widgetCount > 0)
        {
            _widgetsBox = new CheckBox
            {
                IsChecked = true,
                Content = Format(T("DeskOS.Space.PickWidgets", "The board's widgets ({0})"), widgetCount),
                Margin = new Thickness(0, 10, 0, 0),
            };
            _widgetsBox.Checked += (_, _) => UpdateSave();
            _widgetsBox.Unchecked += (_, _) => UpdateSave();
            list.Children.Add(new Border
            {
                Height = 1,
                Margin = new Thickness(0, 10, 0, 0),
                Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
            });
            list.Children.Add(_widgetsBox);
        }

        var scroller = new ScrollViewer
        {
            Content = list,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        _save = new Button
        {
            Content = T("DeskOS.Space.PickSave", "Save Space"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            MinWidth = 110,
        };
        _save.Click += (_, _) => Finish(save: true);
        var cancel = new Button { Content = T("DeskOS.Space.PickCancel", "Cancel"), MinWidth = 90 };
        cancel.Click += (_, _) => Finish(save: false);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(_save);

        _root = new Grid { Padding = new Thickness(20, 18, 20, 18), RequestedTheme = theme };
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.Children.Add(heading);
        Grid.SetRow(hint, 1);
        _root.Children.Add(hint);
        Grid.SetRow(scroller, 2);
        _root.Children.Add(scroller);
        Grid.SetRow(buttons, 3);
        _root.Children.Add(buttons);
        _root.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                Finish(save: false);
            }
            else if (e.Key == VirtualKey.Enter && _save.IsEnabled)
            {
                e.Handled = true;
                Finish(save: true);
            }
        };
        Content = _root;
        Closed += (_, _) => _result.TrySetResult(null);
        UpdateSave();
    }

    /// <summary>Shows the picker centred on the primary display and waits for Save or Cancel.</summary>
    internal static Task<Choice?> PickAsync(
        LocalizationService loc,
        ElementTheme theme,
        string spaceName,
        IReadOnlyList<Item> items,
        int widgetCount,
        RectInt32 workArea,
        double scale)
    {
        var window = new DeskOSSpacePickerWindow(loc, theme, spaceName, items, widgetCount);
        int width = (int)Math.Round(WidthDip * scale);
        int height = (int)Math.Round(Math.Min(HeightDip, 170 + (items.Count * 46) + (widgetCount > 0 ? 50 : 0)) * scale);
        height = Math.Min(height, workArea.Height - 40);
        window._appWindow.MoveAndResize(new RectInt32(
            workArea.X + ((workArea.Width - width) / 2),
            workArea.Y + ((workArea.Height - height) / 2),
            width,
            height));
        window.Activate();
        _ = Win32Helper.SetForegroundWindow(WindowNative.GetWindowHandle(window));
        window.DispatcherQueue.TryEnqueue(() => window._save.Focus(FocusState.Programmatic));
        return window._result.Task;
    }

    private void UpdateSave() =>
        _save.IsEnabled = _windowBoxes.Any(box => box.IsChecked == true) || _widgetsBox?.IsChecked == true;

    private void Finish(bool save)
    {
        Choice? choice = null;
        if (save)
        {
            var picked = new List<int>();
            for (int i = 0; i < _windowBoxes.Count; i++)
            {
                if (_windowBoxes[i].IsChecked == true)
                {
                    picked.Add(i);
                }
            }

            choice = new Choice(picked, _widgetsBox?.IsChecked == true);
        }

        _result.TrySetResult(choice);
        try
        {
            Close();
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Spaces] Picker close failed: {ex.Message}");
        }
    }

    private string T(string key, string fallback)
    {
        string value = _loc.T(key);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal) ? fallback : value;
    }

    private static string Format(string format, params object[] args)
    {
        try
        {
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, format, args);
        }
        catch (FormatException)
        {
            return format;
        }
    }
}
