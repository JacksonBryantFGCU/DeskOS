using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace DeskBox.Platform;

/// <summary>
/// DeskOS widget board chrome, drawn with plain Win32 layered windows (no XAML):
/// a faint glass panel that sits directly beneath the board widgets in the desktop
/// band (click-through), a small clickable tab to collapse/expand the board, and the
/// Win+` hotkey, plus a snap-layout style picker (hover or right-click the tab) for
/// choosing how the board splits its space. All windows are owned by Explorer's SHELLDLL_DefView, like the
/// widgets themselves, so they share the desktop layer.
/// </summary>
internal sealed unsafe partial class DeskOSBoardWindows : IDisposable
{
    private const string WindowClassName = "DeskOSBoardSurface";
    private const uint WmDestroy = 0x0002;
    private const uint WmSetCursor = 0x0020;
    private const uint WmMouseActivate = 0x0021;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmMouseMove = 0x0200;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmTimer = 0x0113;
    private const nuint TabHoverTimerId = 1;
    private const nuint PickerPollTimerId = 2;
    private const uint TabHoverDelayMs = 450;
    private const uint PickerPollMs = 120;
    private const uint WmHotkey = 0x0312;
    private const int MaNoActivate = 3;
    private const uint WsPopup = 0x80000000;
    private const uint WsExLayered = 0x00080000;
    private const uint WsExTransparent = 0x00000020;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExNoActivate = 0x08000000;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;
    private const int HotkeyId = 0x0D05;
    private const int DrawerHotkeyId = 0x0D06;
    private const int SettingsHotkeyId = 0x0D07;
    private const int StatusBarHotkeyId = 0x0D08;
    private const int SpacesHotkeyId = 0x0D09;
    private const int LoopsHotkeyId = 0x0D0A;
    private const uint ModShift = 0x0004;
    private const uint ModAlt = 0x0001;
    private const int IdcHand = 32649;
    private const uint UlwAlpha = 0x00000002;

    private static readonly ConcurrentDictionary<IntPtr, DeskOSBoardWindows> s_byWindow = new();
    private static readonly object s_classLock = new();
    private static bool s_classRegistered;

    private readonly IntPtr _panel;
    private readonly IntPtr _tab;
    private readonly IntPtr _picker;
    private readonly IntPtr _scrim;
    private DeskOSAppTint? _panelTintRendered;
    private RectInt32 _scrimRendered;
    private DeskOSAppTint? _scrimTintRendered;
    private bool _overApp;
    private bool _tabHoverArmed;
    private DeskOSLayoutPickerModel? _pickerModel;
    private RectInt32 _pickerBounds;
    private double _pickerScale = 1;
    private List<PickerHit> _pickerHits = [];
    private int _pickerHover = -1;
    private long _pickerLastInsideTicks;
    private RectInt32 _panelRendered;
    private RectInt32 _tabRendered;
    private bool _tabCollapsedRendered;
    private bool _disposed;

    public DeskOSBoardWindows()
    {
        EnsureWindowClassRegistered();
        IntPtr instance = GetModuleHandleW(null);
        _panel = CreateWindowExW(
            WsExLayered | WsExTransparent | WsExToolWindow | WsExNoActivate,
            WindowClassName, "DeskOS Board", WsPopup, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        _tab = CreateWindowExW(
            WsExLayered | WsExToolWindow | WsExNoActivate,
            WindowClassName, "DeskOS Board Tab", WsPopup, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        _scrim = CreateWindowExW(
            WsExLayered | WsExTransparent | WsExToolWindow | WsExNoActivate,
            WindowClassName, "DeskOS Board Scrim", WsPopup, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        _picker = CreateWindowExW(
            WsExLayered | WsExToolWindow | WsExNoActivate,
            WindowClassName, "DeskOS Board Layouts", WsPopup, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (_panel != IntPtr.Zero)
        {
            s_byWindow[_panel] = this;
        }

        if (_picker != IntPtr.Zero)
        {
            s_byWindow[_picker] = this;
        }

        if (_scrim != IntPtr.Zero)
        {
            s_byWindow[_scrim] = this;
        }

        if (_tab != IntPtr.Zero)
        {
            s_byWindow[_tab] = this;
            HotkeyRegistered = Win32Helper.RegisterHotKey(_tab, HotkeyId, ModWin | ModNoRepeat, 0xC0 /* ` (VK_OEM_3) */);
            DrawerHotkeyRegistered = Win32Helper.RegisterHotKey(_tab, DrawerHotkeyId, ModAlt | ModNoRepeat, 0x41 /* A */);
            SettingsHotkeyRegistered = Win32Helper.RegisterHotKey(_tab, SettingsHotkeyId, ModAlt | ModNoRepeat, 0xBC /* , (VK_OEM_COMMA) */);
            StatusBarHotkeyRegistered = Win32Helper.RegisterHotKey(_tab, StatusBarHotkeyId, ModAlt | ModNoRepeat, 0x42 /* B */);
            // Alt+Shift+S, not Alt+S: a global Alt+S swallows Outlook's Send and Word's References tab.
            SpacesHotkeyRegistered = Win32Helper.RegisterHotKey(_tab, SpacesHotkeyId, ModAlt | ModShift | ModNoRepeat, 0x53 /* S */);
            LoopsHotkeyRegistered = Win32Helper.RegisterHotKey(_tab, LoopsHotkeyId, ModAlt | ModNoRepeat, 0x4C /* L */);
        }
    }

    /// <summary>Raised (on the window's thread) when the tab is clicked or Win+` is pressed.</summary>
    public event Action? ToggleRequested;

    /// <summary>Raised when the layout picker should open (hover = opened by hovering the tab).</summary>
    public event Action<bool>? PickerRequested;

    /// <summary>Raised when a layout tile is chosen in the picker.</summary>
    public event Action<string>? LayoutChosen;

    /// <summary>Raised when a board-width tile is chosen in the picker (percent of the screen).</summary>
    public event Action<int>? WidthChosen;

    public bool HotkeyRegistered { get; }

    /// <summary>Alt+A, which opens the widget drawer.</summary>
    public bool DrawerHotkeyRegistered { get; }

    /// <summary>True when Alt+, (open Settings) is registered.</summary>
    public bool SettingsHotkeyRegistered { get; }

    /// <summary>True when Alt+B (show or hide the status bar) is registered.</summary>
    public bool StatusBarHotkeyRegistered { get; }

    /// <summary>True when Alt+Shift+S (list Spaces) is registered.</summary>
    public bool SpacesHotkeyRegistered { get; }

    /// <summary>True when Alt+L (pick up the top open loop) is registered.</summary>
    public bool LoopsHotkeyRegistered { get; }

    /// <summary>Raised when Alt+, is pressed.</summary>
    public event Action? SettingsRequested;

    /// <summary>Raised when Alt+B is pressed.</summary>
    public event Action? StatusBarRequested;

    /// <summary>Raised when Alt+Shift+S is pressed.</summary>
    public event Action? SpacesRequested;

    /// <summary>Raised when Alt+L is pressed.</summary>
    public event Action? LoopsRequested;

    /// <summary>Raised when Alt+A is pressed.</summary>
    public event Action? DrawerRequested;

    public bool IsPickerOpen => _picker != IntPtr.Zero && Win32Helper.IsWindowVisible(_picker);

    /// <summary>When true, hovering the tab does not open the picker (the board is collapsed).</summary>
    public bool TabHoverDisabled { get; set; }

    public IntPtr PanelHandle => _panel;

    public IntPtr TabHandle => _tab;

    /// <summary>Owns both surfaces by the desktop icon view so they live in the desktop band.</summary>
    public void EnsureDesktopOwner(IntPtr desktopIconView)
    {
        if (desktopIconView == IntPtr.Zero || _overApp)
        {
            // Raised over an app the chrome is unowned, so the desktop band can't hold it down.
            return;
        }

        foreach (IntPtr hwnd in new[] { _panel, _tab, _picker, _scrim })
        {
            if (hwnd != IntPtr.Zero &&
                Win32Helper.GetWindowLongPtr(hwnd, Win32Helper.GWLP_HWNDPARENT) != desktopIconView)
            {
                _ = Win32Helper.SetWindowLongPtr(hwnd, Win32Helper.GWLP_HWNDPARENT, desktopIconView);
            }
        }
    }

    /// <summary>
    /// Shows the panel. With a tint the board is raised over an app: the panel is drawn
    /// nearly solid in the app's colors instead of the faint desktop glass.
    /// </summary>
    public void ShowPanel(RectInt32 bounds, double scale, IntPtr insertBelow, DeskOSAppTint? tint = null)
    {
        if (_disposed || _panel == IntPtr.Zero || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        if (!bounds.Equals(_panelRendered) || !Nullable.Equals(tint, _panelTintRendered))
        {
            int radius = (int)Math.Round(14 * scale);
            float s = Math.Max(1f, (float)scale);
            if (tint is { } t)
            {
                RenderLayered(_panel, bounds, (x, y, w, h) => SolidPanelPixel(x, y, w, h, radius, s, t));
            }
            else
            {
                RenderLayered(_panel, bounds, (x, y, w, h) => PanelPixel(x, y, w, h, radius, s));
            }

            _panelRendered = bounds;
            _panelTintRendered = tint;
        }

        Place(_panel, insertBelow);
    }

    /// <summary>Dims the app behind the raised board (click-through).</summary>
    public void ShowScrim(RectInt32 area, DeskOSAppTint tint, IntPtr insertBelow)
    {
        if (_disposed || _scrim == IntPtr.Zero || area.Width <= 0 || area.Height <= 0)
        {
            return;
        }

        if (!area.Equals(_scrimRendered) || !Nullable.Equals(tint, _scrimTintRendered))
        {
            uint color = Premultiplied(tint.ScrimAlpha, tint.ScrimR, tint.ScrimG, tint.ScrimB);
            RenderLayered(_scrim, area, (_, _, _, _) => color);
            global::DeskBox.App.Log($"[DeskOS.Board] Scrim drawn {area.Width}x{area.Height} alpha={tint.ScrimAlpha:0.00}");
            _scrimRendered = area;
            _scrimTintRendered = tint;
        }

        Place(_scrim, insertBelow);
    }

    public void HideScrim()
    {
        if (_scrim != IntPtr.Zero && Win32Helper.IsWindowVisible(_scrim))
        {
            Win32Helper.ShowWindow(_scrim, Win32Helper.SW_HIDE);
        }
    }

    /// <summary>
    /// Raised over apps the chrome follows the raised widgets above other windows; back on
    /// the desktop it drops out of the topmost band again.
    /// </summary>
    public void SetOverApp(bool overApp)
    {
        if (_overApp == overApp)
        {
            return;
        }

        _overApp = overApp;
        if (overApp)
        {
            foreach (IntPtr hwnd in new[] { _panel, _tab, _scrim })
            {
                if (hwnd != IntPtr.Zero)
                {
                    _ = Win32Helper.SetWindowLongPtr(hwnd, Win32Helper.GWLP_HWNDPARENT, IntPtr.Zero);
                }
            }
        }
        else
        {
            HideScrim();
            const uint flags = Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE | Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_NOOWNERZORDER;
            foreach (IntPtr hwnd in new[] { _panel, _tab, _scrim })
            {
                if (hwnd != IntPtr.Zero)
                {
                    _ = Win32Helper.SetWindowPos(hwnd, Win32Helper.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
                }
            }
        }
    }

    public void HidePanel()
    {
        if (_panel != IntPtr.Zero && Win32Helper.IsWindowVisible(_panel))
        {
            Win32Helper.ShowWindow(_panel, Win32Helper.SW_HIDE);
        }
    }

    public void ShowTab(RectInt32 bounds, double scale, bool collapsed, IntPtr insertBelow)
    {
        if (_disposed || _tab == IntPtr.Zero || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        if (!bounds.Equals(_tabRendered) || collapsed != _tabCollapsedRendered)
        {
            float s = Math.Max(1f, (float)scale);
            RenderLayered(_tab, bounds, (x, y, w, h) => TabPixel(x, y, w, h, s, collapsed));
            _tabRendered = bounds;
            _tabCollapsedRendered = collapsed;
        }

        Place(_tab, insertBelow);
    }

    public void HideTab()
    {
        if (_tab != IntPtr.Zero && Win32Helper.IsWindowVisible(_tab))
        {
            Win32Helper.ShowWindow(_tab, Win32Helper.SW_HIDE);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_tab != IntPtr.Zero)
        {
            _ = Win32Helper.UnregisterHotKey(_tab, HotkeyId);
            _ = Win32Helper.UnregisterHotKey(_tab, DrawerHotkeyId);
            _ = Win32Helper.UnregisterHotKey(_tab, SettingsHotkeyId);
            _ = Win32Helper.UnregisterHotKey(_tab, StatusBarHotkeyId);
            _ = Win32Helper.UnregisterHotKey(_tab, SpacesHotkeyId);
            _ = Win32Helper.UnregisterHotKey(_tab, LoopsHotkeyId);
        }

        foreach (IntPtr hwnd in new[] { _panel, _tab, _picker, _scrim })
        {
            if (hwnd != IntPtr.Zero)
            {
                s_byWindow.TryRemove(hwnd, out _);
                _ = DestroyWindow(hwnd);
            }
        }
    }

    private void Place(IntPtr hwnd, IntPtr insertBelow)
    {
        const uint flags = Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE | Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_NOOWNERZORDER;
        if (_overApp)
        {
            // Raised widgets sit in the topmost band; the chrome joins them there.
            _ = Win32Helper.SetWindowPos(hwnd, Win32Helper.HWND_TOPMOST, 0, 0, 0, 0, flags);
        }

        if (insertBelow != IntPtr.Zero)
        {
            _ = Win32Helper.SetWindowPos(hwnd, insertBelow, 0, 0, 0, 0, flags);
        }

        if (!Win32Helper.IsWindowVisible(hwnd))
        {
            Win32Helper.ShowWindow(hwnd, Win32Helper.SW_SHOWNOACTIVATE);
        }
    }

    // ---- pixels (premultiplied BGRA) ----

    private static float RoundedRectDistance(float px, float py, float w, float h, float r)
    {
        float qx = Math.Abs(px - w / 2f) - (w / 2f - r);
        float qy = Math.Abs(py - h / 2f) - (h / 2f - r);
        float ox = Math.Max(qx, 0f);
        float oy = Math.Max(qy, 0f);
        return MathF.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0f) - r;
    }

    private static uint Premultiplied(float alpha, byte r, byte g, byte b)
    {
        alpha = Math.Clamp(alpha, 0f, 1f);
        uint a = (uint)(alpha * 255f + 0.5f);
        uint pr = (uint)(r * alpha + 0.5f);
        uint pg = (uint)(g * alpha + 0.5f);
        uint pb = (uint)(b * alpha + 0.5f);
        return (a << 24) | (pr << 16) | (pg << 8) | pb;
    }

    private static uint PanelPixel(int x, int y, int w, int h, int radius, float scale)
    {
        float d = RoundedRectDistance(x + 0.5f, y + 0.5f, w, h, radius);
        float inside = Math.Clamp(0.5f - d, 0f, 1f);
        if (inside <= 0f)
        {
            return 0;
        }

        float borderWidth = scale;
        float border = inside * Math.Clamp(d + borderWidth + 0.5f, 0f, 1f);
        // Faint frosted glass: soft white wash, slightly stronger toward the top, thin light rim.
        float wash = 0.07f + 0.04f * (1f - (float)y / Math.Max(1, h));
        float alpha = inside * wash * (1f - border) + border * 0.28f;
        return Premultiplied(alpha, 255, 255, 255);
    }

    private static uint SolidPanelPixel(int x, int y, int w, int h, int radius, float scale, DeskOSAppTint tint)
    {
        float d = RoundedRectDistance(x + 0.5f, y + 0.5f, w, h, radius);
        float inside = Math.Clamp(0.5f - d, 0f, 1f);
        if (inside <= 0f)
        {
            return 0;
        }

        float border = inside * Math.Clamp(d + scale + 0.5f, 0f, 1f);
        float fillAlpha = inside * tint.PanelAlpha * (1f - border);
        float borderAlpha = border * Math.Max(tint.BorderAlpha, 0.12f);
        float alpha = fillAlpha + borderAlpha;
        if (alpha <= 0f)
        {
            return 0;
        }

        byte r = (byte)((tint.PanelR * fillAlpha + tint.BorderR * borderAlpha) / alpha);
        byte g = (byte)((tint.PanelG * fillAlpha + tint.BorderG * borderAlpha) / alpha);
        byte b = (byte)((tint.PanelB * fillAlpha + tint.BorderB * borderAlpha) / alpha);
        return Premultiplied(alpha, r, g, b);
    }

    private static uint TabPixel(int x, int y, int w, int h, float scale, bool collapsed)
    {
        // Pill with a dark outline so it reads on both light and dark wallpapers.
        float pillW = 6f * scale;
        float pillH = h - 8f * scale;
        float px = x + 0.5f - (w - pillW) / 2f;
        float py = y + 0.5f - 4f * scale;
        float d = RoundedRectDistance(px, py, pillW, pillH, pillW / 2f);
        float outline = Math.Clamp(1.5f * scale + 0.5f - d, 0f, 1f);
        float fill = Math.Clamp(0.5f - d, 0f, 1f);
        if (outline <= 0f)
        {
            // Keep the whole tab rect barely hit-testable (alpha 1/255) so clicks land.
            return Premultiplied(1f / 255f, 0, 0, 0);
        }

        float fillAlpha = collapsed ? 0.92f : 0.70f;
        float a = fill * fillAlpha + (outline - fill) * 0.35f;
        byte shade = (byte)(fill > 0.5f ? 255 : 20);
        return Premultiplied(Math.Max(a, 1f / 255f), shade, shade, shade);
    }

    private delegate uint PixelShader(int x, int y, int width, int height);

    private static void RenderLayered(IntPtr hwnd, RectInt32 bounds, PixelShader shader)
    {
        int width = bounds.Width;
        int height = bounds.Height;
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        BITMAPINFOHEADER header = new()
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER),
            biWidth = width,
            biHeight = -height,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0,
        };
        IntPtr bits;
        IntPtr bitmap = CreateDIBSection(memDc, &header, 0, &bits, IntPtr.Zero, 0);
        if (bitmap == IntPtr.Zero || bits == IntPtr.Zero)
        {
            _ = DeleteDC(memDc);
            _ = ReleaseDC(IntPtr.Zero, screenDc);
            return;
        }

        IntPtr old = SelectObject(memDc, bitmap);
        uint* pixels = (uint*)bits;
        for (int y = 0; y < height; y++)
        {
            uint* row = pixels + (long)y * width;
            for (int x = 0; x < width; x++)
            {
                row[x] = shader(x, y, width, height);
            }
        }

        POINT dst = new() { X = bounds.X, Y = bounds.Y };
        SIZE size = new() { Cx = width, Cy = height };
        POINT src = default;
        BLENDFUNCTION blend = new() { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
        _ = UpdateLayeredWindow(hwnd, screenDc, &dst, &size, memDc, &src, 0, &blend, UlwAlpha);

        _ = SelectObject(memDc, old);
        _ = DeleteObject(bitmap);
        _ = DeleteDC(memDc);
        _ = ReleaseDC(IntPtr.Zero, screenDc);
    }

    // ---- window class ----

    private static void EnsureWindowClassRegistered()
    {
        lock (s_classLock)
        {
            if (s_classRegistered)
            {
                return;
            }

            IntPtr instance = GetModuleHandleW(null);
            fixed (char* className = WindowClassName)
            {
                WNDCLASSEXW wc = new()
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, UIntPtr, IntPtr, IntPtr>)&BoardWindowProc,
                    hInstance = instance,
                    lpszClassName = (IntPtr)className,
                };
                ushort atom = RegisterClassExW(&wc);
                s_classRegistered = atom != 0 || Marshal.GetLastWin32Error() == 1410;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static IntPtr BoardWindowProc(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (s_byWindow.TryGetValue(hWnd, out DeskOSBoardWindows? owner))
            {
                switch (msg)
                {
                    case WmMouseActivate:
                        return MaNoActivate;
                    case WmSetCursor when hWnd == owner._tab:
                        _ = SetCursor(LoadCursorW(IntPtr.Zero, IdcHand));
                        return 1;
                    case WmLButtonUp when hWnd == owner._tab:
                        owner.HidePicker();
                        owner.ToggleRequested?.Invoke();
                        return IntPtr.Zero;
                    case WmRButtonUp when hWnd == owner._tab:
                        owner.PickerRequested?.Invoke(false);
                        return IntPtr.Zero;
                    case WmMouseMove when hWnd == owner._tab:
                        owner.ArmTabHover();
                        return IntPtr.Zero;
                    case WmTimer when hWnd == owner._tab && wParam == TabHoverTimerId:
                        owner.OnTabHoverTimer();
                        return IntPtr.Zero;
                    case WmSetCursor when hWnd == owner._picker:
                        _ = SetCursor(LoadCursorW(IntPtr.Zero, IdcHand));
                        return 1;
                    case WmMouseMove when hWnd == owner._picker:
                        owner.OnPickerMouseMove(LowWord(lParam), HighWord(lParam));
                        return IntPtr.Zero;
                    case WmLButtonUp when hWnd == owner._picker:
                        owner.OnPickerClick(LowWord(lParam), HighWord(lParam));
                        return IntPtr.Zero;
                    case WmTimer when hWnd == owner._picker && wParam == PickerPollTimerId:
                        owner.OnPickerPoll();
                        return IntPtr.Zero;
                    case WmHotkey when (int)(ulong)wParam == HotkeyId:
                        owner.ToggleRequested?.Invoke();
                        return IntPtr.Zero;
                    case WmHotkey when (int)(ulong)wParam == DrawerHotkeyId:
                        owner.DrawerRequested?.Invoke();
                        return IntPtr.Zero;
                    case WmHotkey when (int)(ulong)wParam == SettingsHotkeyId:
                        owner.SettingsRequested?.Invoke();
                        return IntPtr.Zero;
                    case WmHotkey when (int)(ulong)wParam == StatusBarHotkeyId:
                        owner.StatusBarRequested?.Invoke();
                        return IntPtr.Zero;
                    case WmHotkey when (int)(ulong)wParam == SpacesHotkeyId:
                        owner.SpacesRequested?.Invoke();
                        return IntPtr.Zero;
                    case WmHotkey when (int)(ulong)wParam == LoopsHotkeyId:
                        owner.LoopsRequested?.Invoke();
                        return IntPtr.Zero;
                    case WmDestroy:
                        s_byWindow.TryRemove(hWnd, out _);
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            global::DeskBox.App.Log($"[DeskOS.Board] WndProc error: {ex.Message}");
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public IntPtr lpszMenuName;
        public IntPtr lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int Cx;
        public int Cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nuint SetTimer(IntPtr hWnd, nuint nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int KillTimer(IntPtr hWnd, nuint uIDEvent);

    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", ExactSpelling = true, SetLastError = true)]
    private static extern ushort RegisterClassExW(WNDCLASSEXW* lpwcx);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW", ExactSpelling = true)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int DestroyWindow(IntPtr hWnd);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", EntryPoint = "LoadCursorW", ExactSpelling = true)]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, int lpCursorName);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, BITMAPINFOHEADER* pbmi, uint usage, IntPtr* ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int DeleteDC(IntPtr hdc);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int UpdateLayeredWindow(
        IntPtr hwnd, IntPtr hdcDst, POINT* pptDst, SIZE* psize, IntPtr hdcSrc, POINT* pptSrc,
        uint crKey, BLENDFUNCTION* pblend, uint dwFlags);
}
