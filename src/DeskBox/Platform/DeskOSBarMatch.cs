using System.Runtime.InteropServices;

namespace DeskBox.Platform;

/// <summary>
/// "Match the app underneath" for the status bar: when an app's window sits right under the bar
/// (a maximized window, or one pushed up against it), the bar takes that window's color at its top
/// edge, so the bar reads as the app's own title strip. Over the desktop it stays glass.
/// </summary>
internal static class DeskOSBarMatch
{
    /// <summary>What the bar should look like: Over = an app is under it; Color = its top-edge color (0xRRGGBB).</summary>
    public readonly record struct Result(bool OverApp, uint Color, bool Light);

    /// <summary>One probe point under the bar: is it an app window, and the pixel there (0xRRGGBB) if so.</summary>
    public readonly record struct Probe(bool App, uint? Pixel);

    private const int Points = 9;

    /// <summary>
    /// Pure decision from the probe points: an app needs a clear majority of the points; its color is
    /// the per-channel median of their pixels, so a tab, icon or button under one point doesn't win.
    /// </summary>
    public static Result Decide(IReadOnlyList<Probe> probes)
    {
        var pixels = probes.Where(p => p.App && p.Pixel is not null).Select(p => p.Pixel!.Value).ToList();
        if (pixels.Count * 3 < probes.Count * 2 || pixels.Count == 0)
        {
            return new Result(false, 0, false);
        }

        byte r = Median(pixels.Select(p => (byte)(p >> 16)));
        byte g = Median(pixels.Select(p => (byte)(p >> 8)));
        byte b = Median(pixels.Select(p => (byte)p));
        double luminance = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
        return new Result(true, ((uint)r << 16) | ((uint)g << 8) | b, luminance >= 0.6);
    }

    private static byte Median(IEnumerable<byte> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[sorted.Count / 2];
    }

    /// <summary>Probes the row just below the bar on screen (physical pixels).</summary>
    public static Result Sample(int left, int width, int barBottom)
    {
        try
        {
            int y = barBottom + 3;
            uint self = (uint)Environment.ProcessId;
            var probes = new List<Probe>(Points);
            IntPtr screen = GetDC(IntPtr.Zero);
            try
            {
                for (int i = 1; i <= Points; i++)
                {
                    int x = left + width * i / (Points + 1);
                    IntPtr hit = WindowFromPoint(new POINT { X = x, Y = y });
                    IntPtr root = hit == IntPtr.Zero ? IntPtr.Zero : GetAncestor(hit, 2 /* GA_ROOT */);
                    if (root == IntPtr.Zero || IsDesktop(root) || Owner(root) == self)
                    {
                        probes.Add(new Probe(false, null));
                        continue;
                    }

                    uint colorRef = GetPixel(screen, x, y);
                    probes.Add(colorRef == 0xFFFFFFFF
                        ? new Probe(true, null)
                        : new Probe(true, ((colorRef & 0xFF) << 16) | (colorRef & 0xFF00) | ((colorRef >> 16) & 0xFF)));
                }
            }
            finally
            {
                _ = ReleaseDC(IntPtr.Zero, screen);
            }

            return Decide(probes);
        }
        catch (Exception ex)
        {
            global::DeskBox.App.Log($"[DeskOS.Bar] Match sample failed: {ex.Message}");
            return new Result(false, 0, false);
        }
    }

    private static uint Owner(IntPtr hwnd)
    {
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        return pid;
    }

    private static unsafe bool IsDesktop(IntPtr hwnd)
    {
        char* name = stackalloc char[64];
        int length = GetClassNameW(hwnd, name, 64);
        if (length <= 0)
        {
            return false;
        }

        var cls = new string(name, 0, length);
        return cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern unsafe int GetClassNameW(IntPtr hwnd, char* name, int max);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern uint GetPixel(IntPtr hdc, int x, int y);
}
