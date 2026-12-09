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
/// The DeskOS status bar: a thin, see-through strip across the top of the main screen that
/// Windows keeps clear (maximized windows sit below it). Left: the project you're on, its git
/// branch and its dev servers. Middle: room for the camera island (or the next open loop when
/// the island is off). Right: what's playing, what Claude Code is doing, memory and battery,
/// and the time. Every item opens a small menu of actions; right-click the bar for its look.
/// </summary>
internal sealed partial class DeskOSStatusBarWindow : Window
{
    public const double HeightDip = 30;

    private readonly AppWindow _appWindow;
    private readonly Grid _root;
    private readonly Grid _outer;
    private readonly DeskOSGlassBackdrop _glass;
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
        Action MusicPlayPause,
        Action MusicNext,
        Action<DeskOSGlassBackdrop.Look> SetLook,
        Action ToggleIsland,
        Func<bool> IslandEnabled,
        Action Hide);

    /// <summary>Memory in use and battery, read by the app every few seconds.</summary>
    internal sealed record SystemInfo(int MemoryPercent, int? BatteryPercent, bool Charging);

    /// <summary>Everything the bar shows.</summary>
    internal sealed record Model(
        DeskOSDevStatus.Snapshot Status,
        IReadOnlyList<(string Name, string Path)> Spaces,
        DeskOSLoops.Loop? NextLoop = null,
        string? NextLoopDue = null,
        DeskOSIsland.Music? Music = null,
        SystemInfo? System = null,
        bool ReserveIslandSpace = false);

    /// <summary>Width kept free in the middle of the bar for the island's idle pill.</summary>
    public const double IslandGapDip = 300;

    public DeskOSStatusBarWindow(Actions actions, DeskOSGlassBackdrop.Look look)
    {
        _actions = actions;
        Title = "DeskOS Status Bar";
        WindowHandle = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(WindowHandle));
        WindowShellState.TryHideFromSwitchers(_appWindow);
        StripChrome();
        int square = 1; // DWMWCP_DONOTROUND
        Win32Helper.TrySetDwmWindowAttribute(WindowHandle, Win32Helper.DWMWA_WINDOW_CORNER_PREFERENCE, ref square);

        _left = Row();
        _middle = Row();
        _middle.HorizontalAlignment = HorizontalAlignment.Center;
        _right = Row();
        _right.HorizontalAlignment = HorizontalAlignment.Right;

        _root = new Grid { Padding = new Thickness(6, 0, 6, 0), RequestedTheme = ElementTheme.Dark };
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _root.Children.Add(_left);
        Grid.SetColumn(_middle, 1);
        _root.Children.Add(_middle);
        Grid.SetColumn(_right, 2);
        _root.Children.Add(_right);

        var barMenu = new MenuFlyout();
        barMenu.Opening += (_, _) => BuildBarMenu(barMenu);
        var outer = new Grid { RequestedTheme = ElementTheme.Dark, Background = new SolidColorBrush(Colors.Transparent), Children = { _root } };
        outer.ContextFlyout = barMenu;
        if (Experiment is "tint")
        {
            outer.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x8C, 10, 12, 18));
        }

        _glass = new DeskOSGlassBackdrop(this, WindowHandle, outer, look, withAcrylic: Experiment is not ("tint" or "noglass"));
        _outer = outer;
        Content = _outer;
        Closed += (_, _) => _glass.Dispose();
        Win32Helper.SetWindowTheme(WindowHandle, true);
    }

    internal IntPtr WindowHandle { get; }

    // TEMPORARY: lets one build try transparency variants (removed before merge).
    internal static readonly string? Experiment = Environment.GetEnvironmentVariable("DESKOS_BAR_EXPERIMENT");

    /// <summary>Glass (default), Clear or Solid.</summary>
    public void ApplyLook(DeskOSGlassBackdrop.Look look) => _glass.SetLook(look);

    private void BuildBarMenu(MenuFlyout menu)
    {
        menu.Items.Clear();
        var looks = new MenuFlyoutSubItem { Text = T("DeskOS.Bar.Look", "Bar look"), Icon = new FontIcon { Glyph = "\uE790" } };
        looks.Items.Add(Item(T("DeskOS.Bar.LookGlass", "Glass"), "\uE91F", () => _actions.SetLook(DeskOSGlassBackdrop.Look.Glass)));
        looks.Items.Add(Item(T("DeskOS.Bar.LookClear", "Clear"), "\uE91F", () => _actions.SetLook(DeskOSGlassBackdrop.Look.Clear)));
        looks.Items.Add(Item(T("DeskOS.Bar.LookSolid", "Solid"), "\uE91F", () => _actions.SetLook(DeskOSGlassBackdrop.Look.Solid)));
        menu.Items.Add(looks);
        var island = new ToggleMenuFlyoutItem { Text = T("DeskOS.Bar.ShowIsland", "Camera island"), IsChecked = _actions.IslandEnabled() };
        island.Click += (_, _) => _actions.ToggleIsland();
        menu.Items.Add(island);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item(T("DeskOS.Bar.Hide", "Hide the status bar"), "\uE711", () => _actions.Hide()));
    }

    /// <summary>No title bar, border or resize frame, and no taskbar or Alt+Tab entry.</summary>
    private void StripChrome()
    {
        // The borderless overlapped presenter (as the island and drag HUD use) keeps the
        // per-pixel-alpha surface the glass needs; topmost is handled by KeepOnTop.
        WindowShellState.TryApplyBorderlessOverlappedPresenter(_appWindow);
        if (Experiment is "noactivate")
        {
            DesktopToastHudInterop.ApplyNoActivateHudWindowStyles(WindowHandle);
            return;
        }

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

        DeskOSAppBar.Bounds bounds = Experiment is "noappbar"
            ? new DeskOSAppBar.Bounds(_monitor.X, _monitor.Y, _monitor.Width, _heightPx)
            : DeskOSAppBar.Dock(WindowHandle, _monitor, _heightPx, ref _registered);
        _appWindow.MoveAndResize(new Windows.Graphics.RectInt32(bounds.X, bounds.Y, bounds.Width, bounds.Height));
        _appWindow.Show(false);
        StripChrome();
        _glass.EnsureTransparentHost();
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
        ShowLeft(model, s);
        ShowMiddle(model, s);
        ShowRight(model, s);
    }

    private void ShowLeft(Model model, DeskOSDevStatus.Snapshot s)
    {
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
                projectMenu.Items.Add(new MenuFlyoutSeparator());
                projectMenu.Items.Add(Item(T("DeskOS.Bar.OpenGitHub", "Open on GitHub"), "\uE774", () => _actions.OpenUrl($"https://github.com/{gh.Repo}")));
                string prs = string.Format(System.Globalization.CultureInfo.CurrentCulture, T("DeskOS.Bar.PullRequests", "Pull requests ({0} open)"), gh.OpenPullRequests);
                projectMenu.Items.Add(Item(prs, "\uE8F1", () => _actions.OpenUrl($"https://github.com/{gh.Repo}/pulls")));
                if (gh.LatestRun is { } run)
                {
                    string ci = string.Format(
                        System.Globalization.CultureInfo.CurrentCulture,
                        T("DeskOS.Bar.LastRun", "Last CI run: {0} {1}"),
                        DeskOSDevStatus.CiSymbol(run),
                        run.Conclusion ?? run.Status);
                    projectMenu.Items.Add(Item(ci, "\uE9D5", () => _actions.OpenUrl(run.Url ?? $"https://github.com/{gh.Repo}/actions")));
                }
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
            string text = git.Branch;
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
            _left.Children.Add(Segment("\uE8D4", text, null, dim: git.Changed == 0 && git.Ahead == 0 && git.Behind == 0, tooltip: tip));
        }

        // Dev servers sit with the project they belong to.
        foreach (DeskOSDevStatus.DevServer server in s.Servers.Take(model.ReserveIslandSpace ? 3 : 0))
        {
            _left.Children.Add(ServerSegment(server));
        }

        if (model.ReserveIslandSpace && s.Servers.Count > 3)
        {
            _left.Children.Add(Segment(null, $"+{s.Servers.Count - 3}", null, dim: true));
        }
    }

    private void ShowMiddle(Model model, DeskOSDevStatus.Snapshot s)
    {
        _middle.Children.Clear();
        if (model.ReserveIslandSpace)
        {
            // The island window sits here, under the camera.
            _middle.Children.Add(new Border { Width = IslandGapDip, Height = 1 });
            return;
        }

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
                _middle.Children.Add(ServerSegment(server));
            }

            if (s.Servers.Count > 6)
            {
                _middle.Children.Add(Segment(null, $"+{s.Servers.Count - 6}", null, dim: true));
            }
        }
    }

    private void ShowRight(Model model, DeskOSDevStatus.Snapshot s)
    {
        _right.Children.Clear();
        if (model.Music is { Title.Length: > 0 } music)
        {
            var musicMenu = new MenuFlyout();
            musicMenu.Items.Add(Item(music.Playing ? T("DeskOS.Bar.Pause", "Pause") : T("DeskOS.Bar.Play", "Play"), music.Playing ? "\uE769" : "\uE768", () => _actions.MusicPlayPause()));
            musicMenu.Items.Add(Item(T("DeskOS.Bar.NextTrack", "Next track"), "\uE893", () => _actions.MusicNext()));
            string song = music.Artist.Length > 0 ? $"{music.Title} · {music.Artist}" : music.Title;
            _right.Children.Add(Segment(music.Playing ? "\uE8D6" : "\uE769", DeskOSIsland.Short(song, 30), musicMenu, dim: !music.Playing, tooltip: song));
        }

        if (s.Claude is { } claude)
        {
            bool working = claude.State == DeskOSDevStatus.ClaudeState.Working;
            string state = working ? T("DeskOS.Bar.ClaudeWorking", "working") : T("DeskOS.Bar.ClaudeReady", "your turn");
            string text = claude.Project is { } project ? $"{project} · {state}" : $"Claude · {state}";
            MenuFlyout? claudeMenu = null;
            if (claude.Folder is { } claudeFolder && Directory.Exists(claudeFolder))
            {
                claudeMenu = new MenuFlyout();
                claudeMenu.Items.Add(Item(T("DeskOS.Bar.OpenCode", "Open in VS Code"), "\uE943", () => _actions.OpenInVsCode(claudeFolder)));
                claudeMenu.Items.Add(Item(T("DeskOS.Bar.OpenTerminal", "Open a terminal here"), "\uE756", () => _actions.OpenTerminal(claudeFolder)));
            }

            string tip = string.Join(" · ", new[] { claude.Model, claude.ContextTokens > 0 ? $"{claude.ContextTokens:N0} tokens of context" : null }.Where(p => p is not null));
            _right.Children.Add(Segment(null, "✳ " + text, claudeMenu, accent: working, success: !working, tooltip: tip.Length > 0 ? tip : null));
        }

        if (model.System is { } sys)
        {
            string text = $"RAM {sys.MemoryPercent}%";
            string tip = string.Format(System.Globalization.CultureInfo.CurrentCulture, T("DeskOS.Bar.MemoryTip", "{0}% of memory in use"), sys.MemoryPercent);
            if (sys.BatteryPercent is { } battery)
            {
                text += sys.Charging ? $" · Charging {battery}%" : $" · Battery {battery}%";
                tip += sys.Charging ? $" · battery {battery}%, charging" : $" · battery {battery}%";
            }

            _right.Children.Add(Segment(sys.MemoryPercent >= 85 ? "\uE7BA" : "\uE950", text, null, dim: sys.MemoryPercent < 85 && (sys.BatteryPercent ?? 100) > 20, tooltip: tip));
        }

        DateTime now = DateTime.Now;
        _right.Children.Add(Segment(null, now.ToString("ddd MMM d   h:mm tt", System.Globalization.CultureInfo.CurrentCulture), null, bold: true));
    }

    private FrameworkElement ServerSegment(DeskOSDevStatus.DevServer server)
    {
        var menu = new MenuFlyout();
        string url = $"http://localhost:{server.Port}";
        menu.Items.Add(Item(T("DeskOS.Bar.OpenBrowser", "Open in browser") + $"  ({url})", "\uE774", () => _actions.OpenUrl(url)));
        menu.Items.Add(Item(
            string.Format(System.Globalization.CultureInfo.CurrentCulture, T("DeskOS.Bar.Stop", "Stop {0} (process {1})"), server.Process, server.ProcessId),
            "\uE71A",
            () => _actions.StopServer(server)));
        return Segment(null, $"● :{server.Port} {server.Process}", menu, accent: true);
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
            content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 12, Opacity = dim ? 0.6 : 0.9 });
        }

        var label = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            FontFamily = new FontFamily("Segoe UI Variable Text"),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = dim ? 0.62 : 0.96,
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
                CornerRadius = new CornerRadius(7),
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
