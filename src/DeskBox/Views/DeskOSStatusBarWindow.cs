using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace DeskBox.Views;

/// <summary>
/// The DeskOS status bar: a thin strip across the top of the main screen that Windows keeps
/// clear (maximized windows sit below it). Left: the project you're on and its git branch.
/// Middle: dev servers listening on local ports. Right: GitHub pull requests and CI, and
/// what Claude Code is doing. Every item opens a small menu of actions.
/// </summary>
internal sealed partial class DeskOSStatusBarWindow : Window
{
    public const double HeightDip = 30;

    private readonly AppWindow _appWindow;
    private readonly Grid _root;
    private readonly StackPanel _left;
    private readonly StackPanel _middle;
    private readonly StackPanel _right;
    private readonly Actions _actions;
    private bool _registered;
    private bool _hiddenForFullScreen;
    private bool _activatedOnce;
    private DeskOSAppBar.Bounds _monitor;
    private int _heightPx;

    /// <summary>What the bar's menus do, supplied by the app.</summary>
    internal sealed record Actions(
        LocalizationService Localization,
        Action<string> OpenInVsCode,
        Action<string> OpenTerminal,
        Action<string> Pull,
        Action<string> OpenUrl,
        Action<DeskOSDevStatus.DevServer> StopServer,
        Action<string> OpenSpace,
        Action<DeskOSLoops.Loop> ResumeLoop,
        Action<string, DeskOSLoops.Loop> LoopCommand,
        Action OpenLoops,
        Action Hide);

    /// <summary>Everything the bar shows.</summary>
    internal sealed record Model(
        DeskOSDevStatus.Snapshot Status,
        IReadOnlyList<(string Name, string Path)> Spaces,
        DeskOSLoops.Loop? NextLoop = null,
        string? NextLoopDue = null);

    public DeskOSStatusBarWindow(Actions actions)
    {
        _actions = actions;
        Title = "DeskOS Status Bar";
        WindowHandle = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(WindowHandle));
        WindowShellState.TryHideFromSwitchers(_appWindow);
        StripChrome();
        int square = 1; // DWMWCP_DONOTROUND
        Win32Helper.TrySetDwmWindowAttribute(WindowHandle, Win32Helper.DWMWA_WINDOW_CORNER_PREFERENCE, ref square);
        try
        {
            SystemBackdrop = new DesktopAcrylicBackdrop();
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Bar] Acrylic unavailable: {ex.Message}");
        }

        _left = Row();
        _middle = Row();
        _middle.HorizontalAlignment = HorizontalAlignment.Center;
        _right = Row();
        _right.HorizontalAlignment = HorizontalAlignment.Right;

        _root = new Grid { Padding = new Thickness(8, 0, 8, 0), RequestedTheme = ElementTheme.Dark };
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _root.Children.Add(_left);
        Grid.SetColumn(_middle, 1);
        _root.Children.Add(_middle);
        Grid.SetColumn(_right, 2);
        _root.Children.Add(_right);

        var hide = new MenuFlyout();
        hide.Items.Add(Item(T("DeskOS.Bar.Hide", "Hide the status bar"), "\uE711", () => _actions.Hide()));
        _root.ContextFlyout = hide;
        Content = _root;
        Win32Helper.SetWindowTheme(WindowHandle, true);
    }

    internal IntPtr WindowHandle { get; }

    /// <summary>No title bar, border or resize frame, and no taskbar or Alt+Tab entry.</summary>
    private void StripChrome()
    {
        WindowShellState.TryApplyFloatingPopupPresenter(_appWindow);
        int exStyle = Win32Helper.GetWindowLong(WindowHandle, Win32Helper.GWL_EXSTYLE);
        exStyle |= Win32Helper.WS_EX_TOOLWINDOW;
        Win32Helper.SetWindowLongPtr(WindowHandle, Win32Helper.GWL_EXSTYLE, new IntPtr(exStyle));
        int style = Win32Helper.GetWindowLong(WindowHandle, Win32Helper.GWL_STYLE);
        style &= ~(Win32Helper.WS_CAPTION | Win32Helper.WS_BORDER | Win32Helper.WS_DLGFRAME | Win32Helper.WS_THICKFRAME);
        Win32Helper.SetWindowLong(WindowHandle, Win32Helper.GWL_STYLE, style);
        Win32Helper.SetWindowPos(WindowHandle, IntPtr.Zero, 0, 0, 0, 0,
            Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE | Win32Helper.SWP_NOZORDER |
            Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_FRAMECHANGED);
    }

    /// <summary>Docks the bar at the top of the main screen (again after a display change).</summary>
    public void Dock()
    {
        _monitor = DeskOSAppBar.PrimaryMonitor();
        double scale = Win32Helper.GetDpiScaleForWindow(WindowHandle, null);
        _heightPx = (int)Math.Round(HeightDip * (scale <= 0 ? 1 : scale));
        if (!_activatedOnce)
        {
            // XAML content only renders after the window has been activated once. Give focus
            // straight back to whatever had it.
            _activatedOnce = true;
            IntPtr previous = DeskOSAppBar.ForegroundWindow();
            Activate();
            StripChrome();
            if (previous != IntPtr.Zero && previous != WindowHandle)
            {
                _ = Win32Helper.SetForegroundWindow(previous);
            }
        }

        DeskOSAppBar.Bounds bounds = DeskOSAppBar.Dock(WindowHandle, _monitor, _heightPx, ref _registered);
        _appWindow.MoveAndResize(new Windows.Graphics.RectInt32(bounds.X, bounds.Y, bounds.Width, bounds.Height));
        _appWindow.Show(false);
        StripChrome();
        DeskOSAppBar.KeepOnTop(WindowHandle);
        App.Log($"[DeskOS.Bar] Docked at {bounds.X},{bounds.Y} {bounds.Width}x{bounds.Height} registered={_registered}");
    }

    /// <summary>Re-docks after a display change, and steps aside while a full-screen app is in front.</summary>
    public void Maintain()
    {
        DeskOSAppBar.Bounds monitor = DeskOSAppBar.PrimaryMonitor();
        if (monitor != _monitor)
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
                _appWindow.Show(false);
                DeskOSAppBar.KeepOnTop(WindowHandle);
            }
        }
    }

    public void Undock()
    {
        DeskOSAppBar.Undock(WindowHandle, ref _registered);
        _appWindow.Hide();
    }

    public void Show(Model model)
    {
        DeskOSDevStatus.Snapshot s = model.Status;

        _left.Children.Clear();
        var projectMenu = new MenuFlyout();
        if (s.ProjectFolder is { } folder)
        {
            projectMenu.Items.Add(Item(T("DeskOS.Bar.OpenCode", "Open in VS Code"), "\uE943", () => _actions.OpenInVsCode(folder)));
            projectMenu.Items.Add(Item(T("DeskOS.Bar.OpenTerminal", "Open a terminal here"), "\uE756", () => _actions.OpenTerminal(folder)));
            if (s.Git is not null)
            {
                projectMenu.Items.Add(Item(T("DeskOS.Bar.Pull", "Pull"), "\uE896", () => _actions.Pull(folder)));
            }

            if (s.GitHub is { } gh)
            {
                projectMenu.Items.Add(Item(T("DeskOS.Bar.OpenGitHub", "Open on GitHub"), "\uE774", () => _actions.OpenUrl($"https://github.com/{gh.Repo}")));
            }
        }

        if (model.Spaces.Count > 0)
        {
            if (projectMenu.Items.Count > 0)
            {
                projectMenu.Items.Add(new MenuFlyoutSeparator());
            }

            var spaces = new MenuFlyoutSubItem { Text = T("DeskOS.Bar.Spaces", "Open a Space"), Icon = new FontIcon { Glyph = "\uE8A1" } };
            foreach ((string name, string path) in model.Spaces)
            {
                spaces.Items.Add(Item(name, "\uE8A1", () => _actions.OpenSpace(path)));
            }

            projectMenu.Items.Add(spaces);
        }

        _left.Children.Add(Segment(
            "\uE8B7",
            s.ProjectName ?? T("DeskOS.Bar.NoProject", "No project"),
            projectMenu.Items.Count > 0 ? projectMenu : null,
            bold: true,
            tooltip: s.ProjectFolder));

        if (s.Git is { } git)
        {
            string text = "⎇ " + git.Branch;
            if (git.Changed > 0)
            {
                text += $"  ●{git.Changed}";
            }

            if (git.Ahead > 0)
            {
                text += $"  ↑{git.Ahead}";
            }

            if (git.Behind > 0)
            {
                text += $"  ↓{git.Behind}";
            }

            string tip = string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                T("DeskOS.Bar.GitTip", "{0} changed file(s), {1} commit(s) to push, {2} to pull"),
                git.Changed,
                git.Ahead,
                git.Behind);
            _left.Children.Add(Segment(null, text, null, tooltip: tip));
        }

        _middle.Children.Clear();
        if (s.Servers.Count == 0 && model.NextLoop is { } loop)
        {
            _middle.Children.Add(LoopSegment(loop, model.NextLoopDue));
        }
        else if (s.Servers.Count == 0)
        {
            _middle.Children.Add(Segment(null, T("DeskOS.Bar.NoServers", "No dev servers running"), null, dim: true));
        }
        else
        {
            foreach (DeskOSDevStatus.DevServer server in s.Servers.Take(6))
            {
                var menu = new MenuFlyout();
                string url = $"http://localhost:{server.Port}";
                menu.Items.Add(Item(T("DeskOS.Bar.OpenBrowser", "Open in browser") + $"  ({url})", "\uE774", () => _actions.OpenUrl(url)));
                menu.Items.Add(Item(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, T("DeskOS.Bar.Stop", "Stop {0} (process {1})"), server.Process, server.ProcessId),
                    "\uE71A",
                    () => _actions.StopServer(server)));
                _middle.Children.Add(Segment(null, $"● {server.Port} {server.Process}", menu, accent: true));
            }

            if (s.Servers.Count > 6)
            {
                _middle.Children.Add(Segment(null, $"+{s.Servers.Count - 6}", null, dim: true));
            }
        }

        _right.Children.Clear();
        if (s.GitHub is { } github)
        {
            var prMenu = new MenuFlyout();
            prMenu.Items.Add(Item(T("DeskOS.Bar.OpenPulls", "Open pull requests"), "\uE774", () => _actions.OpenUrl($"https://github.com/{github.Repo}/pulls")));
            prMenu.Items.Add(Item(T("DeskOS.Bar.OpenActions", "Open Actions"), "\uE774", () => _actions.OpenUrl(github.LatestRun?.Url ?? $"https://github.com/{github.Repo}/actions")));
            string ci = github.LatestRun is null ? string.Empty : $"   CI {DeskOSDevStatus.CiSymbol(github.LatestRun)}";
            string tip = github.LatestRun is { } run
                ? $"{run.Workflow}: {run.Conclusion ?? run.Status}"
                : github.Repo;
            _right.Children.Add(Segment("\uE8F1", $"PR {github.OpenPullRequests}{ci}", prMenu, tooltip: tip));
        }

        if (s.Claude is { } claude)
        {
            bool working = claude.State == DeskOSDevStatus.ClaudeState.Working;
            string state = working ? T("DeskOS.Bar.ClaudeWorking", "working") : T("DeskOS.Bar.ClaudeReady", "your turn");
            string text = $"✳ Claude · {state}";
            if (claude.Project is { } project)
            {
                text += $" · {project}";
            }

            if (claude.ContextTokens > 0)
            {
                text += $" · {DeskOSDevStatus.FormatTokens(claude.ContextTokens)}";
            }

            MenuFlyout? claudeMenu = null;
            if (claude.Folder is { } claudeFolder && Directory.Exists(claudeFolder))
            {
                claudeMenu = new MenuFlyout();
                claudeMenu.Items.Add(Item(T("DeskOS.Bar.OpenCode", "Open in VS Code"), "\uE943", () => _actions.OpenInVsCode(claudeFolder)));
                claudeMenu.Items.Add(Item(T("DeskOS.Bar.OpenTerminal", "Open a terminal here"), "\uE756", () => _actions.OpenTerminal(claudeFolder)));
            }

            string tip = string.Join(" · ", new[] { claude.Model, claude.ContextTokens > 0 ? $"{claude.ContextTokens:N0} tokens of context" : null }.Where(p => p is not null));
            _right.Children.Add(Segment(null, text, claudeMenu, accent: working, success: !working, tooltip: tip.Length > 0 ? tip : null));
        }
    }

    /// <summary>"Next: Portfolio · Review PR #10…" with Resume, Done, Snooze and the list in its menu.</summary>
    private FrameworkElement LoopSegment(DeskOSLoops.Loop loop, string? due)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuFlyoutItem
        {
            Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, T("DeskOS.Loops.NextStep", "Next step: {0}"), loop.NextStep),
            IsEnabled = false,
        });
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item(T("DeskOS.Loops.Resume", "Resume: open its folder, chats and docs"), "\uE768", () => _actions.ResumeLoop(loop)));
        menu.Items.Add(Item(T("DeskOS.Loops.Done", "Mark done"), "\uE73E", () => _actions.LoopCommand("done", loop)));
        menu.Items.Add(Item(T("DeskOS.Loops.Snooze", "Snooze a week"), "\uE708", () => _actions.LoopCommand("snooze", loop)));
        menu.Items.Add(Item(T("DeskOS.Loops.Park", "Park until later"), "\uE7B8", () => _actions.LoopCommand("park", loop)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item(T("DeskOS.Loops.OpenList", "Open the loops repo"), "\uE8FD", () => _actions.OpenLoops()));

        string step = loop.NextStep.Length > 60 ? loop.NextStep[..59] + "…" : loop.NextStep;
        string text = string.Format(System.Globalization.CultureInfo.CurrentCulture, T("DeskOS.Loops.Next", "Next: {0}"), DeskOSLoops.ShortTitle(loop)) + " · " + step;
        if (!string.IsNullOrEmpty(due))
        {
            text += " · " + due;
        }

        return Segment("\uE7C1", text, menu, accent: due is not null, tooltip: loop.Title + "\n" + loop.NextStep);
    }

    private static StackPanel Row() => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 2,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static FrameworkElement Segment(
        string? glyph,
        string text,
        MenuFlyout? menu,
        bool bold = false,
        bool dim = false,
        bool accent = false,
        bool success = false,
        string? tooltip = null)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (glyph is not null)
        {
            content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 12, Opacity = 0.85 });
        }

        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = dim ? 0.55 : 0.95,
            FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        };
        if (accent)
        {
            label.Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
        }
        else if (success)
        {
            label.Foreground = (Brush)Application.Current.Resources["SystemFillColorSuccessBrush"];
        }

        content.Children.Add(label);
        FrameworkElement element;
        if (menu is null)
        {
            element = new Border { Padding = new Thickness(8, 0, 8, 0), Child = content, VerticalAlignment = VerticalAlignment.Center };
        }
        else
        {
            var button = new Button
            {
                Content = content,
                Padding = new Thickness(8, 2, 8, 2),
                MinHeight = 24,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Flyout = menu,
            };
            AutomationProperties.SetName(button, text);
            element = button;
        }

        if (!string.IsNullOrWhiteSpace(tooltip))
        {
            ToolTipService.SetToolTip(element, tooltip);
        }

        return element;
    }

    private static MenuFlyoutItem Item(string text, string glyph, Action action)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        item.Click += (_, _) => action();
        return item;
    }

    private string T(string key, string fallback)
    {
        string value = _actions.Localization.T(key);
        return string.IsNullOrWhiteSpace(value) || value == key ? fallback : value;
    }
}
