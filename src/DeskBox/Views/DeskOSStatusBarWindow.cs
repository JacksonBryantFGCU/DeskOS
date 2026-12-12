using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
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
/// the island is off). Right: what's playing and what Claude Code is doing. Every item opens a small menu of actions; right-click the bar for its look.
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
    private DeskOSGlassBackdrop.Look _look;
    private bool _matchApp;
    private DispatcherQueueTimer? _matchTimer;
    private DeskOSBarMatch.Result _matched;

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
        Action Hide,
        Action<string> OpenReleaseNotes,
        Action DismissNewVersion,
        Action ToggleMatchApp,
        Func<bool> MatchAppEnabled,
        Action<string, string> RunCommand,
        Func<string, IReadOnlyList<DeskOSDevServers.Info>> ServersFor);


    /// <summary>Everything the bar shows.</summary>
    internal sealed record Model(
        DeskOSDevStatus.Snapshot Status,
        IReadOnlyList<(string Name, string Path)> Spaces,
        DeskOSLoops.Loop? NextLoop = null,
        string? NextLoopDue = null,
        DeskOSIsland.Music? Music = null,
        bool ReserveIslandSpace = false,
        string? NewVersion = null);

    /// <summary>Width kept free in the middle of the bar for the island's idle pill.</summary>
    public const double IslandGapDip = 300;

    public DeskOSStatusBarWindow(Actions actions, DeskOSGlassBackdrop.Look look, bool matchApp = true)
    {
        _actions = actions;
        _look = look;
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
        var outer = new Grid { RequestedTheme = ElementTheme.Dark, Children = { _root } };
        outer.ContextFlyout = barMenu;
        _glass = new DeskOSGlassBackdrop(this, WindowHandle, outer, look);
        _outer = outer;
        Content = _outer;
        Closed += (_, _) =>
        {
            _matchTimer?.Stop();
            _glass.Dispose();
        };
        SetMatchApp(matchApp);
        Win32Helper.SetWindowTheme(WindowHandle, true);
    }

    internal IntPtr WindowHandle { get; }

    /// <summary>Glass (default), Clear or Solid: the look over the desktop.</summary>
    public void ApplyLook(DeskOSGlassBackdrop.Look look)
    {
        _look = look;
        if (!_matched.OverApp)
        {
            _glass.SetLook(look);
        }
    }

    /// <summary>On: the bar takes the color of the app right under it, and goes back to glass over the desktop.</summary>
    public void SetMatchApp(bool on)
    {
        _matchApp = on;
        if (on)
        {
            _matchTimer ??= CreateMatchTimer();
            _matchTimer.Start();
            MatchTick();
        }
        else
        {
            _matchTimer?.Stop();
            ShowMatch(default);
        }
    }

    private DispatcherQueueTimer CreateMatchTimer()
    {
        DispatcherQueueTimer timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(400);
        timer.Tick += (_, _) => MatchTick();
        return timer;
    }

    private void MatchTick()
    {
        if (!_matchApp || _hiddenForFullScreen || _heightPx <= 0 || _monitor.Width <= 0)
        {
            return;
        }

        DeskOSBarMatch.Result result = DeskOSBarMatch.Sample(_monitor.X, _monitor.Width, _monitor.Y + _heightPx);
        if (result != _matched)
        {
            ShowMatch(result);
        }
    }

    private void ShowMatch(DeskOSBarMatch.Result result)
    {
        _matched = result;
        ElementTheme theme = result.OverApp && result.Light ? ElementTheme.Light : ElementTheme.Dark;
        _outer.RequestedTheme = theme;
        _root.RequestedTheme = theme;
        if (result.OverApp)
        {
            _glass.SetMatchedColor(result.Color);
        }
        else
        {
            _glass.SetLook(_look);
        }
    }

    private void BuildBarMenu(MenuFlyout menu)
    {
        menu.Items.Clear();
        var looks = new MenuFlyoutSubItem { Text = T("DeskOS.Bar.Look", "Bar look"), Icon = new FontIcon { Glyph = "\uE790" } };
        looks.Items.Add(Item(T("DeskOS.Bar.LookGlass", "Glass"), "\uE91F", () => _actions.SetLook(DeskOSGlassBackdrop.Look.Glass)));
        looks.Items.Add(Item(T("DeskOS.Bar.LookClear", "Clear"), "\uE91F", () => _actions.SetLook(DeskOSGlassBackdrop.Look.Clear)));
        looks.Items.Add(Item(T("DeskOS.Bar.LookSolid", "Solid"), "\uE91F", () => _actions.SetLook(DeskOSGlassBackdrop.Look.Solid)));
        menu.Items.Add(looks);
        var match = new ToggleMenuFlyoutItem { Text = T("DeskOS.Bar.MatchApp", "Match the app underneath"), IsChecked = _actions.MatchAppEnabled() };
        match.Click += (_, _) => _actions.ToggleMatchApp();
        menu.Items.Add(match);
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
            projectMenu.Items.Add(Item(T("DeskOS.Bar.Claude", "Start Claude Code here"), "\uE99A", () => _actions.RunCommand(DeskOSCommandCatalog.KindClaude, folder)));
            projectMenu.Items.Add(Item(T("DeskOS.Bar.ClaudeContinue", "Continue the last Claude Code session"), "\uE99A", () => _actions.RunCommand(DeskOSCommandCatalog.KindClaudeContinue, folder)));
            projectMenu.Items.Add(ServersMenu(folder));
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
                        string.Empty);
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
                text += $" · {git.Changed} changed";
            }

            if (git.Ahead > 0)
            {
                text += $" · {git.Ahead} ahead";
            }

            if (git.Behind > 0)
            {
                text += $" · {git.Behind} behind";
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
            _right.Children.Add(Segment(null, text, claudeMenu, accent: working, success: !working, tooltip: tip.Length > 0 ? tip : null));
        }

        // After an update: the new version number in the corner instead of a release-notes window.
        if (model.NewVersion is { Length: > 0 } version)
        {
            var versionMenu = new MenuFlyout();
            versionMenu.Items.Add(Item(T("DeskOS.Bar.WhatsNew", "What's new"), "\uE789", () => _actions.OpenReleaseNotes(version)));
            versionMenu.Items.Add(Item(T("DeskOS.Bar.DismissVersion", "Dismiss"), "\uE711", () => _actions.DismissNewVersion()));
            _right.Children.Add(Segment(null, "v" + version, versionMenu, accent: true,
                tooltip: string.Format(System.Globalization.CultureInfo.CurrentCulture, T("DeskOS.Bar.UpdatedTo", "Updated to DeskOS {0}. Click for what's new."), version)));
        }
    }

    /// <summary>"Dev servers" submenu: what DeskOS runs for the project, with Start, Stop, Restart and the log.</summary>
    private MenuFlyoutSubItem ServersMenu(string folder)
    {
        var menu = new MenuFlyoutSubItem { Text = T("DeskOS.Bar.Servers", "Dev servers"), Icon = new FontIcon { Glyph = "\uE768" } };
        IReadOnlyList<DeskOSDevServers.Info> servers = _actions.ServersFor(folder);
        bool running = false;
        foreach (DeskOSDevServers.Info info in servers)
        {
            bool alive = info.State is DeskOSDevServers.State.Starting or DeskOSDevServers.State.Running;
            running |= alive;
            string text = info.Spec.Name + " · " + DeskOSDevServers.Describe(info, key => T(key, key));
            if (info.State == DeskOSDevServers.State.Crashed && info.LastLine is { } line)
            {
                text += " · " + DeskOSIsland.Short(line, 60);
            }

            var item = new MenuFlyoutItem { Text = text, IsEnabled = alive && info.Url is not null };
            if (info.Url is { } url)
            {
                item.Click += (_, _) => _actions.OpenUrl(url);
            }

            menu.Items.Add(item);
        }

        if (servers.Count > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        if (running)
        {
            menu.Items.Add(Item(T("DeskOS.Bar.ServersStop", "Stop all"), "\uE71A", () => _actions.RunCommand(DeskOSCommandCatalog.KindServersStop, folder)));
            menu.Items.Add(Item(T("DeskOS.Bar.ServersRestart", "Restart"), "\uE72C", () => _actions.RunCommand(DeskOSCommandCatalog.KindServersRestart, folder)));
        }
        else
        {
            menu.Items.Add(Item(T("DeskOS.Bar.ServersStart", "Start dev servers"), "\uE768", () => _actions.RunCommand(DeskOSCommandCatalog.KindServersStart, folder)));
        }

        if (servers.Count > 0)
        {
            menu.Items.Add(Item(T("DeskOS.Bar.ServersLog", "Show log"), "\uE9F9", () => _actions.RunCommand(DeskOSCommandCatalog.KindServersLog, folder)));
        }

        return menu;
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
        return Segment(null, $":{server.Port} {server.Process}", menu, accent: true);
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
