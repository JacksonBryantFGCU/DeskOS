using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using WinRT.Interop;
using Color = Windows.UI.Color;

namespace DeskBox.Views;

/// <summary>
/// The camera island: a black pill under the webcam, in the middle of the status bar. Idle it
/// shows one line; hover or click it for a peek at the next loop (and music controls), and
/// it grows into a card when something happens (Claude finished, a dev server started, CI
/// finished, the daily loops card, a stale loop, "where did you stop?"). The window is only
/// ever as big as the pill, so it never blocks clicks around it, and it never takes focus
/// except when you click into its text box.
/// </summary>
internal sealed partial class DeskOSIslandWindow : Window
{
    public const double IdleWidthDip = 236;
    public const double IdleHeightDip = 24;
    public const double CardWidthDip = 440;
    private const double TopOffsetDip = 3;
    private const double CardPaddingDip = 14;

    private static readonly Color PillColor = Color.FromArgb(0xF5, 0x05, 0x05, 0x07);
    private static readonly TimeSpan Grow = TimeSpan.FromMilliseconds(260);
    private static readonly TimeSpan Shrink = TimeSpan.FromMilliseconds(200);

    private readonly AppWindow _appWindow;
    private readonly Callbacks _callbacks;
    private readonly Border _pill;
    private readonly StackPanel _idleRow;
    private readonly TextBlock _idleGlyph;
    private readonly TextBlock _idleText;
    private readonly Ellipse _idleDot;
    private readonly Grid _card;
    private readonly TextBlock _cardGlyph;
    private readonly TextBlock _cardTitle;
    private readonly TextBlock _cardDetail;
    private readonly TextBox _cardInput;
    private readonly StackPanel _cardButtons;
    private readonly DispatcherQueueTimer _hideTimer;
    private readonly DispatcherQueueTimer _hoverTimer;
    private readonly Queue<DeskOSIsland.Card> _queue = new();
    private readonly Storyboard _pulse;

    private DeskOSAppBar.Bounds _monitor;
    private double _scale = 1;
    private bool _activatedOnce;
    private bool _hiddenForFullScreen;
    private bool _pointerInside;
    private DeskOSIsland.Card? _current;
    private bool _currentIsPeek;
    private bool _expanded;
    private bool _typingEnabled;

    /// <summary>What the island asks of the app.</summary>
    internal sealed record Callbacks(
        Action<DeskOSIsland.Card, DeskOSIsland.IslandAction, string> ActionInvoked,
        Func<DeskOSIsland.Card?> PeekCard);

    public DeskOSIslandWindow(Callbacks callbacks)
    {
        _callbacks = callbacks;
        Title = "DeskOS Island";
        WindowHandle = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(WindowHandle));
        WindowShellState.TryHideFromSwitchers(_appWindow);
        WindowShellState.TryApplyBorderlessOverlappedPresenter(_appWindow);
        DesktopToastHudInterop.ApplyNoActivateHudWindowStyles(WindowHandle);
        int square = 1; // DWMWCP_DONOTROUND: the pill draws its own corners
        Win32Helper.TrySetDwmWindowAttribute(WindowHandle, Win32Helper.DWMWA_WINDOW_CORNER_PREFERENCE, ref square);
        SystemBackdrop = new SolidTintSystemBackdrop(Color.FromArgb(0, 0, 0, 0));
        Win32Helper.EnableTransparentWindowHost(WindowHandle);

        _hideTimer = DispatcherQueue.CreateTimer();
        _hideTimer.IsRepeating = false;
        _hideTimer.Tick += (_, _) => OnHideTimer();
        _hoverTimer = DispatcherQueue.CreateTimer();
        _hoverTimer.IsRepeating = false;
        _hoverTimer.Tick += (_, _) => OnHoverTimer();

        // Idle row: a status dot (pulses while Claude works), a glyph and one line of text.
        _idleDot = new Ellipse { Width = 6, Height = 6, Fill = new SolidColorBrush(Colors.White), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        _idleGlyph = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Colors.White) };
        _idleText = new TextBlock
        {
            FontSize = 12,
            FontFamily = new FontFamily("Segoe UI Variable Text"),
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = IdleWidthDip - 48,
            Foreground = new SolidColorBrush(Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF)),
        };
        _idleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _idleDot, _idleGlyph, _idleText },
        };

        // Card: glyph, title, detail, optional text box, buttons.
        _cardGlyph = new TextBlock { FontSize = 22, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 12, 0), Foreground = new SolidColorBrush(Colors.White) };
        _cardTitle = new TextBlock
        {
            FontSize = 14.5,
            FontFamily = new FontFamily("Segoe UI Variable Display"),
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            Foreground = new SolidColorBrush(Colors.White),
        };
        _cardDetail = new TextBlock
        {
            FontSize = 12.5,
            FontFamily = new FontFamily("Segoe UI Variable Text"),
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 4,
            Margin = new Thickness(0, 3, 0, 0),
            Foreground = new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)),
        };
        _cardInput = new TextBox
        {
            Margin = new Thickness(0, 10, 0, 0),
            AcceptsReturn = false,
            TextWrapping = TextWrapping.Wrap,
            MaxLength = 300,
            Visibility = Visibility.Collapsed,
            CornerRadius = new CornerRadius(8),
        };
        _cardInput.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => EnableTyping()), handledEventsToo: true);
        _cardInput.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter && _current?.Actions.FirstOrDefault() is { } first)
            {
                Invoke(first);
            }
            else if (e.Key == Windows.System.VirtualKey.Escape)
            {
                Collapse();
            }
        };
        _cardButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 12, 0, 0) };

        var text = new StackPanel { Children = { _cardTitle, _cardDetail, _cardInput, _cardButtons } };
        _card = new Grid { Opacity = 0, Visibility = Visibility.Collapsed, Padding = new Thickness(CardPaddingDip, 12, CardPaddingDip, 14) };
        _card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _card.Children.Add(_cardGlyph);
        Grid.SetColumn(text, 1);
        _card.Children.Add(text);

        _pill = new Border
        {
            Width = IdleWidthDip,
            Height = IdleHeightDip,
            CornerRadius = new CornerRadius(IdleHeightDip / 2),
            Background = new SolidColorBrush(PillColor),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new Grid { Children = { _idleRow, _card } },
        };
        _pill.PointerEntered += (_, _) => OnPointerEntered();
        _pill.PointerExited += (_, _) => OnPointerExited();
        _pill.Tapped += (_, _) => OnTapped();

        _pulse = new Storyboard { RepeatBehavior = RepeatBehavior.Forever, AutoReverse = true };
        var fade = new DoubleAnimation { From = 1, To = 0.25, Duration = TimeSpan.FromMilliseconds(700) };
        Storyboard.SetTarget(fade, _idleDot);
        Storyboard.SetTargetProperty(fade, "Opacity");
        _pulse.Children.Add(fade);

        Content = new Grid
        {
            Background = new SolidColorBrush(Colors.Transparent),
            RequestedTheme = ElementTheme.Dark,
            Children = { _pill },
        };
        Win32Helper.SetWindowTheme(WindowHandle, true);
    }

    internal IntPtr WindowHandle { get; }

    public bool IsShowingCard => _expanded && !_currentIsPeek;

    /// <summary>Places the idle pill under the camera: top centre of the main screen.</summary>
    public void Dock()
    {
        _monitor = DeskOSAppBar.PrimaryMonitor();
        _scale = Win32Helper.GetDpiScaleForWindow(WindowHandle, null);
        if (_scale <= 0)
        {
            _scale = 1;
        }

        if (!_activatedOnce)
        {
            // XAML content renders only after one activation; hand focus straight back.
            _activatedOnce = true;
            IntPtr previous = DeskOSAppBar.ForegroundWindow();
            Activate();
            DesktopToastHudInterop.ApplyNoActivateHudWindowStyles(WindowHandle);
            if (previous != IntPtr.Zero && previous != WindowHandle)
            {
                _ = Win32Helper.SetForegroundWindow(previous);
            }
        }

        if (_expanded)
        {
            ResizeWindow(CardWidthDip, MeasureCardHeight());
        }
        else
        {
            ResizeWindow(IdleWidthDip, IdleHeightDip);
        }

        ShowUncloaked();
        DeskOSAppBar.KeepOnTop(WindowHandle);
    }

    /// <summary>
    /// Shows without taking focus. WinUI creates windows cloaked and only uncloaks them on a
    /// normal activation, which a no-activate window never gets, so uncloak explicitly.
    /// </summary>
    private void ShowUncloaked()
    {
        _appWindow.Show(false);
        _ = Win32Helper.ShowWindow(WindowHandle, DesktopToastHudInterop.SwShowNoActivate);
        Win32Helper.EnableTransparentWindowHost(WindowHandle);
        DesktopToastHudInterop.SetCloaked(WindowHandle, cloaked: false);
    }

    /// <summary>Re-docks after a display change and hides while a full-screen app is in front.</summary>
    public void Maintain()
    {
        if (DeskOSAppBar.PrimaryMonitor() != _monitor)
        {
            Dock();
            return;
        }

        bool fullScreen = DeskOSAppBar.IsFullScreenAppInFront(_monitor, WindowHandle);
        if (fullScreen != _hiddenForFullScreen)
        {
            _hiddenForFullScreen = fullScreen;
            if (fullScreen)
            {
                _appWindow.Hide();
            }
            else
            {
                ShowUncloaked();
            }
        }

        if (!fullScreen)
        {
            DeskOSAppBar.KeepOnTop(WindowHandle);
        }
    }

    public void Shutdown()
    {
        _hideTimer.Stop();
        _hoverTimer.Stop();
        _appWindow.Hide();
        Close();
    }

    /// <summary>Updates the idle line.</summary>
    public void SetIdle(DeskOSIsland.Idle idle)
    {
        _idleGlyph.Text = idle.Glyph;
        // Names only: the island shows no symbols.
        _idleGlyph.Visibility = Visibility.Collapsed;
        _idleText.Text = idle.Text;
        Brush tone = ToneBrush(idle.Tone);
        _idleGlyph.Foreground = tone;
        _idleDot.Fill = tone;
        if (idle.Pulse)
        {
            if (_idleDot.Visibility != Visibility.Visible)
            {
                _idleDot.Visibility = Visibility.Visible;
                _pulse.Begin();
            }
        }
        else if (_idleDot.Visibility == Visibility.Visible)
        {
            _pulse.Stop();
            _idleDot.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Queues a card. Cards with the same key replace a queued one instead of stacking.</summary>
    public void Show(DeskOSIsland.Card card)
    {
        if (_current is { } current && !_currentIsPeek && current.Key == card.Key)
        {
            Expand(card, peek: false);
            return;
        }

        if (_queue.Any(c => c.Key == card.Key))
        {
            var kept = _queue.Where(c => c.Key != card.Key).ToList();
            _queue.Clear();
            kept.ForEach(_queue.Enqueue);
        }

        _queue.Enqueue(card);
        if (!_expanded || _currentIsPeek)
        {
            ShowNext();
        }
    }

    private void ShowNext()
    {
        if (_queue.Count == 0)
        {
            Collapse();
            return;
        }

        Expand(_queue.Dequeue(), peek: false);
    }

    private void Expand(DeskOSIsland.Card card, bool peek)
    {
        _current = card;
        _currentIsPeek = peek;
        _cardGlyph.Text = card.Glyph;
        _cardGlyph.Visibility = Visibility.Collapsed;
        _cardGlyph.Foreground = ToneBrush(card.Tone);
        _cardTitle.Text = card.Title;
        _cardDetail.Text = card.Detail ?? string.Empty;
        _cardDetail.Visibility = string.IsNullOrEmpty(card.Detail) ? Visibility.Collapsed : Visibility.Visible;
        _cardInput.Text = string.Empty;
        _cardInput.PlaceholderText = card.AskText ?? string.Empty;
        _cardInput.Visibility = card.AskText is null ? Visibility.Collapsed : Visibility.Visible;

        _cardButtons.Children.Clear();
        bool primary = true;
        foreach (DeskOSIsland.IslandAction action in card.Actions.Take(4))
        {
            var button = new Button
            {
                Content = action.Label,
                FontSize = 12.5,
                Padding = new Thickness(12, 4, 12, 5),
                CornerRadius = new CornerRadius(14),
                MinHeight = 28,
            };
            if (primary && action.Kind != DeskOSIsland.ActionKind.Dismiss)
            {
                button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            }

            primary = false;
            DeskOSIsland.IslandAction captured = action;
            button.Click += (_, _) => Invoke(captured);
            _cardButtons.Children.Add(button);
        }

        _cardButtons.Visibility = _cardButtons.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _card.Visibility = Visibility.Visible;
        double height = MeasureCardHeight();

        bool wasExpanded = _expanded;
        _expanded = true;
        ResizeWindow(CardWidthDip, height);
        _pill.CornerRadius = new CornerRadius(22);
        Animate(_pill, "Width", wasExpanded ? _pill.ActualWidth : IdleWidthDip, CardWidthDip, Grow, back: !wasExpanded);
        Animate(_pill, "Height", wasExpanded ? _pill.ActualHeight : IdleHeightDip, height, Grow, back: !wasExpanded);
        Animate(_idleRow, "Opacity", _idleRow.Opacity, 0, TimeSpan.FromMilliseconds(90));
        Animate(_card, "Opacity", wasExpanded ? 0.4 : 0, 1, TimeSpan.FromMilliseconds(220), delay: TimeSpan.FromMilliseconds(wasExpanded ? 0 : 90));

        _hideTimer.Stop();
        if (!peek)
        {
            _hideTimer.Interval = card.Duration;
            if (!_pointerInside)
            {
                _hideTimer.Start();
            }
        }
    }

    public void Collapse()
    {
        _hideTimer.Stop();
        if (!_expanded)
        {
            return;
        }

        _expanded = false;
        _current = null;
        _currentIsPeek = false;
        DisableTyping();
        Animate(_card, "Opacity", _card.Opacity, 0, TimeSpan.FromMilliseconds(90));
        Animate(_pill, "Width", _pill.ActualWidth, IdleWidthDip, Shrink);
        Storyboard height = Animate(_pill, "Height", _pill.ActualHeight, IdleHeightDip, Shrink);
        Animate(_idleRow, "Opacity", 0, 1, TimeSpan.FromMilliseconds(160), delay: TimeSpan.FromMilliseconds(120));
        height.Completed += (_, _) =>
        {
            if (_expanded)
            {
                return; // a new card arrived while shrinking
            }

            _card.Visibility = Visibility.Collapsed;
            _pill.CornerRadius = new CornerRadius(IdleHeightDip / 2);
            ResizeWindow(IdleWidthDip, IdleHeightDip);
            if (_queue.Count > 0)
            {
                ShowNext();
            }
        };
    }

    private void Invoke(DeskOSIsland.IslandAction action)
    {
        if (_current is not { } card)
        {
            return;
        }

        string text = _cardInput.Text.Trim();
        if (action.Kind == DeskOSIsland.ActionKind.SaveResumeNote && text.Length == 0)
        {
            _cardInput.PlaceholderText = "Type a sentence first, or choose Not now";
            EnableTyping();
            return;
        }

        try
        {
            if (action.Kind != DeskOSIsland.ActionKind.Dismiss)
            {
                _callbacks.ActionInvoked(card, action, text);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Island] Action failed: {ex.Message}");
        }

        if (_queue.Count > 0)
        {
            ShowNext();
        }
        else
        {
            Collapse();
        }
    }

    private void OnPointerEntered()
    {
        _pointerInside = true;
        _hideTimer.Stop();
        if (!_expanded)
        {
            _hoverTimer.Interval = TimeSpan.FromMilliseconds(380);
            _hoverTimer.Start();
        }
    }

    private void OnPointerExited()
    {
        _pointerInside = false;
        _hoverTimer.Stop();
        if (!_expanded || _typingEnabled)
        {
            return;
        }

        // Give the pointer a moment to come back; cards finish their own time.
        _hideTimer.Interval = _currentIsPeek ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(3);
        _hideTimer.Start();
    }

    private void OnTapped()
    {
        if (!_expanded)
        {
            _hoverTimer.Stop();
            OnHoverTimer();
        }
    }

    private void OnHoverTimer()
    {
        if (_expanded)
        {
            return;
        }

        if (_callbacks.PeekCard() is { } peek)
        {
            Expand(peek, peek: true);
        }
    }

    private void OnHideTimer()
    {
        if (_pointerInside || _typingEnabled)
        {
            return;
        }

        if (_queue.Count > 0)
        {
            ShowNext();
        }
        else
        {
            Collapse();
        }
    }

    /// <summary>Lets the window take keyboard focus, only after a click into the text box.</summary>
    private void EnableTyping()
    {
        if (_typingEnabled)
        {
            return;
        }

        _typingEnabled = true;
        _hideTimer.Stop();
        int ex = Win32Helper.GetWindowLong(WindowHandle, Win32Helper.GWL_EXSTYLE);
        Win32Helper.SetWindowLongPtr(WindowHandle, Win32Helper.GWL_EXSTYLE, new IntPtr(ex & ~Win32Helper.WS_EX_NOACTIVATE));
        _ = Win32Helper.SetForegroundWindow(WindowHandle);
        _cardInput.Focus(FocusState.Programmatic);
    }

    private void DisableTyping()
    {
        if (!_typingEnabled)
        {
            return;
        }

        _typingEnabled = false;
        DesktopToastHudInterop.ApplyNoActivateHudWindowStyles(WindowHandle);
    }

    private double MeasureCardHeight()
    {
        _card.Measure(new Size(CardWidthDip - 2, double.PositiveInfinity));
        return Math.Clamp(Math.Ceiling(_card.DesiredSize.Height) + 2, 64, 260);
    }

    /// <summary>The window is exactly the pill's final size, centred at the top of the main screen.</summary>
    private void ResizeWindow(double widthDip, double heightDip)
    {
        int width = (int)Math.Ceiling(widthDip * _scale);
        int height = (int)Math.Ceiling(heightDip * _scale);
        int x = _monitor.X + (_monitor.Width - width) / 2;
        int y = _monitor.Y + (int)Math.Round(TopOffsetDip * _scale);
        _appWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, width, height));
    }

    private static Storyboard Animate(DependencyObject target, string property, double from, double to, TimeSpan duration, bool back = false, TimeSpan? delay = null)
    {
        var animation = new DoubleAnimation
        {
            From = double.IsNaN(from) || from <= 0 && property != "Opacity" ? to : from,
            To = to,
            Duration = duration,
            EnableDependentAnimation = true,
            EasingFunction = back
                ? new BackEase { Amplitude = 0.25, EasingMode = EasingMode.EaseOut }
                : new ExponentialEase { Exponent = 5, EasingMode = EasingMode.EaseOut },
        };
        if (delay is { } d)
        {
            animation.BeginTime = d;
        }

        var storyboard = new Storyboard();
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        storyboard.Children.Add(animation);
        storyboard.Begin();
        return storyboard;
    }

    private static Brush ToneBrush(DeskOSIsland.Tone tone) => tone switch
    {
        DeskOSIsland.Tone.Accent => new SolidColorBrush(Color.FromArgb(0xFF, 0x7C, 0xB8, 0xFF)),
        DeskOSIsland.Tone.Success => new SolidColorBrush(Color.FromArgb(0xFF, 0x6C, 0xD9, 0x8A)),
        DeskOSIsland.Tone.Warning => new SolidColorBrush(Color.FromArgb(0xFF, 0xF7, 0xC9, 0x48)),
        DeskOSIsland.Tone.Danger => new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0x6B, 0x6B)),
        _ => new SolidColorBrush(Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF)),
    };
}
