using System.Runtime.InteropServices;
using System.Text;

namespace DeskBox.Platform;

/// <summary>
/// Finds app windows and moves them, for DeskOS Spaces. Works with the visible frame of a
/// window (what you see on screen), not its larger invisible resize border.
/// </summary>
internal static unsafe class DeskOSWindowArranger
{
    internal readonly record struct Rect(int X, int Y, int Width, int Height);

    internal sealed record AppWindow(
        IntPtr Handle,
        uint ProcessId,
        string ExePath,
        string Process,
        string Title,
        Rect Frame,
        Rect MonitorWorkArea,
        bool Maximized,
        bool Minimized);

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const long WS_CHILD = 0x40000000L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_APPWINDOW = 0x00040000L;
    private const long WS_EX_NOACTIVATE = 0x08000000L;
    private const uint GW_OWNER = 4;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;
    private const int SW_RESTORE = 9;
    private const int SW_MAXIMIZE = 3;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    private static readonly HashSet<string> IgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "TextInputHost",
        "LockApp", "SystemSettingsBroker", "ApplicationFrameHost", "DeskBox", "DeskBox.Updater",
    };

    /// <summary>Top-level app windows you can see on screen, in z-order (topmost first).</summary>
    public static List<AppWindow> ListAppWindows(bool includeMinimized = false)
    {
        var handles = new List<IntPtr>();
        Win32Helper.EnumWindows((hwnd, _) =>
        {
            handles.Add(hwnd);
            return true;
        }, IntPtr.Zero);

        uint self = (uint)Environment.ProcessId;
        var result = new List<AppWindow>();
        foreach (IntPtr hwnd in handles)
        {
            AppWindow? window = Describe(hwnd, self, includeMinimized);
            if (window is not null)
            {
                result.Add(window);
            }
        }

        return result;
    }

    private static AppWindow? Describe(IntPtr hwnd, uint self, bool includeMinimized)
    {
        if (!Win32Helper.IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != IntPtr.Zero)
        {
            return null;
        }

        long style = GetWindowLongPtrW(hwnd, GWL_STYLE).ToInt64();
        long exStyle = GetWindowLongPtrW(hwnd, GWL_EXSTYLE).ToInt64();
        if ((style & WS_CHILD) != 0 ||
            ((exStyle & WS_EX_TOOLWINDOW) != 0 && (exStyle & WS_EX_APPWINDOW) == 0) ||
            ((exStyle & WS_EX_NOACTIVATE) != 0 && (exStyle & WS_EX_APPWINDOW) == 0))
        {
            return null;
        }

        int cloaked = 0;
        if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, &cloaked, sizeof(int)) == 0 && cloaked != 0)
        {
            return null;
        }

        bool minimized = IsIconic(hwnd) != 0;
        if (minimized && !includeMinimized)
        {
            return null;
        }

        string title = GetTitle(hwnd);
        if (title.Length == 0)
        {
            return null;
        }

        Win32Helper.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == self)
        {
            return null;
        }

        string exe = ProcessImageNameResolver.GetProcessExecutablePath(pid);
        string process = string.IsNullOrEmpty(exe) ? string.Empty : Path.GetFileNameWithoutExtension(exe);
        if (process.Length == 0 || IgnoredProcesses.Contains(process))
        {
            return null;
        }

        Rect frame = GetFrame(hwnd);
        if (frame.Width < 50 || frame.Height < 50)
        {
            return null;
        }

        return new AppWindow(hwnd, pid, exe, process, title, frame, GetWorkArea(hwnd), IsZoomed(hwnd) != 0, minimized);
    }

    /// <summary>
    /// The AppUserModelID of a packaged app's process (Store apps such as Windows Terminal or
    /// WhatsApp), so a Space can start it again from shell:AppsFolder. Null for ordinary apps.
    /// </summary>
    public static string? GetAppUserModelId(uint processId)
    {
        IntPtr process = OpenProcess(ProcessQueryLimitedInformation, 0, processId);
        if (process == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            uint length = 0;
            int status = GetApplicationUserModelId(process, &length, null);
            if (status != ErrorInsufficientBuffer || length == 0 || length > 512)
            {
                return null;
            }

            char* buffer = stackalloc char[(int)length];
            status = GetApplicationUserModelId(process, &length, buffer);
            if (status != 0)
            {
                return null;
            }

            string id = new string(buffer, 0, (int)Math.Max(0, length - 1));
            return id.Length == 0 ? null : id;
        }
        finally
        {
            _ = CloseHandle(process);
        }
    }

    /// <summary>Puts a window's visible frame at <paramref name="target"/>, or maximizes it.</summary>
    public static bool Place(IntPtr hwnd, Rect target, bool maximize)
    {
        if (IsIconic(hwnd) != 0 || IsZoomed(hwnd) != 0)
        {
            ShowWindow(hwnd, SW_RESTORE);
        }

        if (!maximize)
        {
            // The window rect includes an invisible border around the visible frame; add it back.
            RECT outer;
            if (GetWindowRect(hwnd, &outer) == 0)
            {
                return false;
            }

            Rect frame = GetFrame(hwnd);
            int left = frame.X - outer.Left;
            int top = frame.Y - outer.Top;
            int right = outer.Right - (frame.X + frame.Width);
            int bottom = outer.Bottom - (frame.Y + frame.Height);
            return SetWindowPos(
                hwnd,
                IntPtr.Zero,
                target.X - left,
                target.Y - top,
                target.Width + left + right,
                target.Height + top + bottom,
                SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER) != 0;
        }

        // Move onto the right monitor first, then maximize there.
        SetWindowPos(hwnd, IntPtr.Zero, target.X, target.Y, Math.Max(200, target.Width / 2), Math.Max(200, target.Height / 2),
            SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        return ShowWindow(hwnd, SW_MAXIMIZE) != 0 || IsZoomed(hwnd) != 0;
    }

    /// <summary>The work area of the monitor nearest to <paramref name="area"/>.</summary>
    public static Rect WorkAreaNear(Rect area)
    {
        var rect = new RECT { Left = area.X, Top = area.Y, Right = area.X + Math.Max(1, area.Width), Bottom = area.Y + Math.Max(1, area.Height) };
        IntPtr monitor = MonitorFromRect(&rect, MONITOR_DEFAULTTONEAREST);
        return WorkAreaOf(monitor);
    }

    public static Rect PrimaryWorkArea()
    {
        var rect = new RECT { Left = 0, Top = 0, Right = 1, Bottom = 1 };
        return WorkAreaOf(MonitorFromRect(&rect, MONITOR_DEFAULTTONEAREST));
    }

    public static bool IsWindowAlive(IntPtr hwnd) => IsWindow(hwnd) != 0;

    private static Rect GetWorkArea(IntPtr hwnd) => WorkAreaOf(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST));

    private static Rect WorkAreaOf(IntPtr monitor)
    {
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        if (monitor == IntPtr.Zero || GetMonitorInfoW(monitor, &info) == 0)
        {
            return new Rect(0, 0, 1920, 1040);
        }

        return new Rect(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right - info.rcWork.Left, info.rcWork.Bottom - info.rcWork.Top);
    }

    private static Rect GetFrame(IntPtr hwnd)
    {
        RECT r;
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, &r, sizeof(RECT)) != 0 &&
            GetWindowRect(hwnd, &r) == 0)
        {
            return default;
        }

        return new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
    }

    private static string GetTitle(IntPtr hwnd)
    {
        int length = GetWindowTextLengthW(hwnd);
        if (length <= 0)
        {
            return string.Empty;
        }

        char[] buffer = new char[Math.Min(length + 1, 1024)];
        fixed (char* p = buffer)
        {
            int copied = GetWindowTextW(hwnd, p, buffer.Length);
            return copied <= 0 ? string.Empty : new string(buffer, 0, copied);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorInsufficientBuffer = 122;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, int bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(IntPtr hProcess, uint* applicationUserModelIdLength, char* applicationUserModelId);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowTextW(IntPtr hWnd, char* lpString, int nMaxCount);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowRect(IntPtr hWnd, RECT* lpRect);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr MonitorFromRect(RECT* lprc, uint dwFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetMonitorInfoW(IntPtr hMonitor, MONITORINFO* lpmi);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, void* pvAttribute, int cbAttribute);
}
