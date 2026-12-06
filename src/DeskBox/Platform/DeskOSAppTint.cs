using System.Runtime.InteropServices;

namespace DeskBox.Platform;

/// <summary>
/// Colors for the DeskOS board when it is raised over an app: sampled from the app's
/// window on screen so the board reads as part of it (dark panel over dark apps, light
/// panel over light apps, the app's title-bar color as the accent when it has one).
/// </summary>
internal readonly record struct DeskOSAppTint(
    byte PanelR,
    byte PanelG,
    byte PanelB,
    float PanelAlpha,
    byte BorderR,
    byte BorderG,
    byte BorderB,
    float BorderAlpha,
    byte ScrimR,
    byte ScrimG,
    byte ScrimB,
    float ScrimAlpha,
    bool IsLight)
{
    public static DeskOSAppTint Dark { get; } = FromSample(30, 30, 34, accent: null);

    /// <summary>Samples the window's pixels on screen. Call before anything is drawn over it.</summary>
    public static DeskOSAppTint Sample(IntPtr window)
    {
        try
        {
            if (window == IntPtr.Zero || !Win32Helper.GetWindowRect(window, out Win32Helper.RECT rect))
            {
                return Dark;
            }

            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            if (width < 80 || height < 80)
            {
                return Dark;
            }

            IntPtr screen = GetDC(IntPtr.Zero);
            try
            {
                long r = 0, g = 0, b = 0, n = 0;
                for (int row = 1; row <= 4; row++)
                {
                    for (int column = 1; column <= 5; column++)
                    {
                        uint color = GetPixel(screen, rect.Left + width * column / 6, rect.Top + 48 + (height - 60) * row / 5);
                        if (color == 0xFFFFFFFF)
                        {
                            continue;
                        }

                        r += color & 0xFF;
                        g += (color >> 8) & 0xFF;
                        b += (color >> 16) & 0xFF;
                        n++;
                    }
                }

                long tr = 0, tg = 0, tb = 0, tn = 0;
                for (int column = 1; column <= 7; column++)
                {
                    uint color = GetPixel(screen, rect.Left + width * column / 8, rect.Top + 12);
                    if (color == 0xFFFFFFFF)
                    {
                        continue;
                    }

                    tr += color & 0xFF;
                    tg += (color >> 8) & 0xFF;
                    tb += (color >> 16) & 0xFF;
                    tn++;
                }

                if (n == 0)
                {
                    return Dark;
                }

                (byte, byte, byte)? accent = null;
                if (tn > 0)
                {
                    var title = ((byte)(tr / tn), (byte)(tg / tn), (byte)(tb / tn));
                    if (Saturation(title.Item1, title.Item2, title.Item3) > 0.35f)
                    {
                        accent = title;
                    }
                }

                return FromSample((byte)(r / n), (byte)(g / n), (byte)(b / n), accent);
            }
            finally
            {
                _ = ReleaseDC(IntPtr.Zero, screen);
            }
        }
        catch (Exception ex)
        {
            global::DeskBox.App.Log($"[DeskOS.Board] Tint sample failed: {ex.Message}");
            return Dark;
        }
    }

    internal static DeskOSAppTint FromSample(byte r, byte g, byte b, (byte R, byte G, byte B)? accent)
    {
        float luminance = (0.2126f * r + 0.7152f * g + 0.0722f * b) / 255f;
        bool light = luminance >= 0.5f;
        (byte, byte, byte) baseColor = light ? ((byte)248, (byte)249, (byte)252) : ((byte)22, (byte)24, (byte)32);
        byte pr = Mix(r, baseColor.Item1, light ? 0.6f : 0.55f);
        byte pg = Mix(g, baseColor.Item2, light ? 0.6f : 0.55f);
        byte pb = Mix(b, baseColor.Item3, light ? 0.6f : 0.55f);
        (byte br, byte bg, byte bb, float ba) = accent is { } a
            ? (a.R, a.G, a.B, 0.65f)
            : light ? ((byte)20, (byte)24, (byte)40, 0.14f) : ((byte)255, (byte)255, (byte)255, 0.16f);
        return light
            ? new DeskOSAppTint(pr, pg, pb, 0.94f, br, bg, bb, ba, 30, 34, 50, 0.22f, true)
            : new DeskOSAppTint(pr, pg, pb, 0.92f, br, bg, bb, ba, 4, 6, 12, 0.40f, false);
    }

    private static byte Mix(byte sample, byte target, float towardTarget) =>
        (byte)Math.Clamp(sample + (target - sample) * towardTarget + 0.5f, 0f, 255f);

    private static float Saturation(byte r, byte g, byte b)
    {
        float max = Math.Max(r, Math.Max(g, b)) / 255f;
        float min = Math.Min(r, Math.Min(g, b)) / 255f;
        return max <= 0f ? 0f : (max - min) / max;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern uint GetPixel(IntPtr hdc, int x, int y);
}
