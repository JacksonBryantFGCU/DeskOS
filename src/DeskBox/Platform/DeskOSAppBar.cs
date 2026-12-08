using System.Runtime.InteropServices;

namespace DeskBox.Platform;

/// <summary>
/// Registers a window as a top-edge app bar (like the taskbar, but at the top), so Windows
/// keeps maximized windows below it. Also tells whether a full-screen app is in front, so
/// the bar can step aside for videos, games and presentations.
/// </summary>
internal static unsafe class DeskOSAppBar
{
    private const uint ABM_NEW = 0x00000000;
    private const uint ABM_REMOVE = 0x00000001;
    private const uint ABM_QUERYPOS = 0x00000002;
    private const uint ABM_SETPOS = 0x00000003;
    private const uint ABE_TOP = 1;
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    public readonly record struct Bounds(int X, int Y, int Width, int Height);

    /// <summary>The primary monitor's full bounds.</summary>
    public static Bounds PrimaryMonitor()
    {
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        var point = new RECT();
        IntPtr monitor = MonitorFromRect(&point, MONITOR_DEFAULTTOPRIMARY);
        if (GetMonitorInfoW(monitor, &info) == 0)
        {
            return new Bounds(0, 0, 1920, 1080);
        }

        return new Bounds(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right - info.rcMonitor.Left, info.rcMonitor.Bottom - info.rcMonitor.Top);
    }

    /// <summary>
    /// Reserves a strip <paramref name="height"/> pixels tall at the top of the monitor for
    /// <paramref name="hwnd"/>, moves the window there and returns where it went.
    /// </summary>
    public static Bounds Dock(IntPtr hwnd, Bounds monitor, int height, ref bool registered)
    {
        var data = new APPBARDATA { cbSize = (uint)sizeof(APPBARDATA), hWnd = hwnd };
        if (!registered)
        {
            registered = SHAppBarMessage(ABM_NEW, &data) != UIntPtr.Zero;
        }

        data.uEdge = ABE_TOP;
        data.rc = new RECT { Left = monitor.X, Top = monitor.Y, Right = monitor.X + monitor.Width, Bottom = monitor.Y + height };
        if (registered)
        {
            SHAppBarMessage(ABM_QUERYPOS, &data);
            data.rc.Bottom = data.rc.Top + height;
            SHAppBarMessage(ABM_SETPOS, &data);
        }

        var bounds = new Bounds(data.rc.Left, data.rc.Top, data.rc.Right - data.rc.Left, data.rc.Bottom - data.rc.Top);
        SetWindowPos(hwnd, HWND_TOPMOST, bounds.X, bounds.Y, bounds.Width, bounds.Height, SWP_NOACTIVATE);
        return bounds;
    }

    public static void Undock(IntPtr hwnd, ref bool registered)
    {
        if (!registered)
        {
            return;
        }

        var data = new APPBARDATA { cbSize = (uint)sizeof(APPBARDATA), hWnd = hwnd };
        SHAppBarMessage(ABM_REMOVE, &data);
        registered = false;
    }

    public static void KeepOnTop(IntPtr hwnd) =>
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

    /// <summary>True when the window in front covers the whole of <paramref name="monitor"/> (a full-screen app).</summary>
    public static bool IsFullScreenAppInFront(Bounds monitor, IntPtr ownWindow)
    {
        IntPtr foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero || foreground == ownWindow || foreground == GetShellWindow() || foreground == GetDesktopWindow())
        {
            return false;
        }

        RECT r;
        if (GetWindowRect(foreground, &r) == 0)
        {
            return false;
        }

        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        if (GetMonitorInfoW(MonitorFromWindow(foreground, MONITOR_DEFAULTTONEAREST), &info) == 0 ||
            info.rcMonitor.Left != monitor.X || info.rcMonitor.Top != monitor.Y)
        {
            return false;
        }

        return r.Left <= info.rcMonitor.Left && r.Top <= info.rcMonitor.Top &&
               r.Right >= info.rcMonitor.Right && r.Bottom >= info.rcMonitor.Bottom &&
               !IsDesktopClass(foreground);
    }

    public static IntPtr ForegroundWindow() => GetForegroundWindow();

    /// <summary>The title of the window you're using, for working out which project you're on.</summary>
    public static string ForegroundTitle()
    {
        IntPtr foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero)
        {
            return string.Empty;
        }

        char* buffer = stackalloc char[512];
        int length = GetWindowTextW(foreground, buffer, 512);
        return length <= 0 ? string.Empty : new string(buffer, 0, length);
    }

    private static bool IsDesktopClass(IntPtr hwnd)
    {
        char* buffer = stackalloc char[64];
        int length = GetClassNameW(hwnd, buffer, 64);
        if (length <= 0)
        {
            return false;
        }

        string name = new(buffer, 0, length);
        return name is "Progman" or "WorkerW";
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern UIntPtr SHAppBarMessage(uint dwMessage, APPBARDATA* pData);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowRect(IntPtr hWnd, RECT* lpRect);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowTextW(IntPtr hWnd, char* lpString, int nMaxCount);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetClassNameW(IntPtr hWnd, char* lpClassName, int nMaxCount);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr MonitorFromRect(RECT* lprc, uint dwFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetMonitorInfoW(IntPtr hMonitor, MONITORINFO* lpmi);
}
