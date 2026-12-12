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
/// DeskOS "Start dev servers" question: which servers will start, whether to open the project
/// in VS Code Insiders too, and which other dev servers to stop first so two projects don't
/// fight over the same ports. Enter starts, Escape cancels.
/// </summary>
internal sealed partial class DeskOSStartServersWindow : Window
{
    private const double WidthDip = 480;

    private readonly AppWindow _appWindow;
    private readonly CheckBox? _openEditor;
    private readonly List<CheckBox> _stopBoxes = [];
    private readonly Button _start;
    private readonly TaskCompletionSource<Choice?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly LocalizationService _loc;

    /// <summary>Another running dev server: its label, and whether it is ticked to stop at first.</summary>
    internal sealed record Other(string Label, bool StopByDefault);

    /// <summary>The answer: open the editor, and which of the other servers (by index) to stop.</summary>
    internal sealed record Choice(bool OpenEditor, IReadOnlyList<int> Stop);

    /// <summary>What the question is about.</summary>
    internal sealed record Request(
        string Project,
        IReadOnlyList<string> Servers,
        string? EditorName,
        bool EditorStartsServers,
        IReadOnlyList<Other> Others);

    private DeskOSStartServersWindow(LocalizationService loc, ElementTheme theme, Request request)
    {
        _loc = loc;
        Title = "DeskOS Start dev servers";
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
            App.Log($"[DeskOS.Servers] Mica unavailable: {ex.Message}");
        }

        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock
        {
            Text = Format(T("DeskOS.Servers.AskTitle", "Start dev servers for {0}"), request.Project),
            FontSize = 18,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        foreach (string server in request.Servers)
        {
            panel.Children.Add(new TextBlock { Text = server, Opacity = 0.75, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
        }

        if (request.EditorName is { } editor)
        {
            _openEditor = new CheckBox
            {
                IsChecked = true,
                Content = Format(T("DeskOS.Servers.AskOpenEditor", "Also open {0} in {1}"), request.Project, editor),
                Margin = new Thickness(0, 10, 0, 0),
            };
            panel.Children.Add(_openEditor);
            if (request.EditorStartsServers)
            {
                var editorNote = new TextBlock
                {
                    Text = Format(T("DeskOS.Servers.AskEditorStarts", "{0}'s tasks start this project's dev server, so DeskOS won't start a second copy."), editor),
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.7,
                    FontSize = 12,
                    Margin = new Thickness(28, -2, 0, 0),
                };
                panel.Children.Add(editorNote);
                _openEditor.Checked += (_, _) => editorNote.Visibility = Visibility.Visible;
                _openEditor.Unchecked += (_, _) => editorNote.Visibility = Visibility.Collapsed;
            }
        }

        if (request.Others.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = T("DeskOS.Servers.AskOthers", "Other dev servers are running. Tick the ones to stop first:"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 12, 0, 0),
            });
            foreach (Other other in request.Others)
            {
                var box = new CheckBox { IsChecked = other.StopByDefault, Content = other.Label };
                AutomationProperties.SetName(box, other.Label);
                _stopBoxes.Add(box);
                panel.Children.Add(box);
            }
        }

        var scroller = new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        _start = new Button
        {
            Content = T("DeskOS.Servers.AskStart", "Start"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            MinWidth = 100,
        };
        _start.Click += (_, _) => Finish(start: true);
        var cancel = new Button { Content = T("DeskOS.Space.PickCancel", "Cancel"), MinWidth = 90 };
        cancel.Click += (_, _) => Finish(start: false);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(_start);

        var root = new Grid { Padding = new Thickness(20, 18, 20, 18), RequestedTheme = theme };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(scroller);
        Grid.SetRow(buttons, 1);
        root.Children.Add(buttons);
        root.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                Finish(start: false);
            }
            else if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                Finish(start: true);
            }
        };
        Content = root;
        Closed += (_, _) => _result.TrySetResult(null);
    }

    /// <summary>Shows the question centred on the primary display and waits for Start or Cancel.</summary>
    internal static Task<Choice?> AskAsync(LocalizationService loc, ElementTheme theme, Request request, RectInt32 workArea, double scale)
    {
        var window = new DeskOSStartServersWindow(loc, theme, request);
        int width = (int)Math.Round(WidthDip * scale);
        double heightDip = 150 + (request.Servers.Count * 22) +
                           (request.EditorName is null ? 0 : request.EditorStartsServers ? 70 : 44) +
                           (request.Others.Count == 0 ? 0 : 40 + (request.Others.Count * 34));
        int height = Math.Min((int)Math.Round(heightDip * scale), workArea.Height - 40);
        window._appWindow.MoveAndResize(new RectInt32(
            workArea.X + ((workArea.Width - width) / 2),
            workArea.Y + ((workArea.Height - height) / 2),
            width,
            height));
        window.Activate();
        _ = Win32Helper.SetForegroundWindow(WindowNative.GetWindowHandle(window));
        window.DispatcherQueue.TryEnqueue(() => window._start.Focus(FocusState.Programmatic));
        return window._result.Task;
    }

    private void Finish(bool start)
    {
        Choice? choice = null;
        if (start)
        {
            var stop = new List<int>();
            for (int i = 0; i < _stopBoxes.Count; i++)
            {
                if (_stopBoxes[i].IsChecked == true)
                {
                    stop.Add(i);
                }
            }

            choice = new Choice(_openEditor?.IsChecked == true, stop);
        }

        _result.TrySetResult(choice);
        try
        {
            Close();
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Servers] Question close failed: {ex.Message}");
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
