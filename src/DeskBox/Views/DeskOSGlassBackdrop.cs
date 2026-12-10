using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Color = Windows.UI.Color;

namespace DeskBox.Views;

/// <summary>
/// The status bar's see-through look: the window surface is fully transparent (the per-pixel
/// alpha host DeskOS widgets use) and the bar's root is painted with a translucent dark tint,
/// so the wallpaper shows through. Glass is the default.
///
/// Why not acrylic: the bar never takes focus, and on this window both window-level and
/// element-level desktop acrylic rendered as an opaque black strip (measured on the dev PC),
/// while the plain tint composites correctly.
/// </summary>
internal sealed class DeskOSGlassBackdrop : IDisposable
{
    public enum Look
    {
        /// <summary>About half see-through: the default.</summary>
        Glass,

        /// <summary>Mostly see-through.</summary>
        Clear,

        /// <summary>Dark and nearly opaque, for busy wallpapers.</summary>
        Solid,
    }

    private readonly SolidTintSystemBackdrop _windowBackdrop;
    private readonly Panel _root;
    private readonly IntPtr _hwnd;

    /// <summary>The tint painted behind the bar's content for each look.</summary>
    internal static Color Tint(Look look) => look switch
    {
        Look.Clear => Color.FromArgb(0x4D, 8, 10, 14),
        Look.Solid => Color.FromArgb(0xE6, 14, 16, 22),
        _ => Color.FromArgb(0x85, 10, 12, 18),
    };

    public DeskOSGlassBackdrop(Window window, IntPtr hwnd, Panel root, Look look)
    {
        _hwnd = hwnd;
        _root = root;
        _windowBackdrop = new SolidTintSystemBackdrop(Color.FromArgb(0, 0, 0, 0));
        window.SystemBackdrop = _windowBackdrop;
        EnsureTransparentHost();
        SetLook(look);
    }

    /// <summary>
    /// Per-pixel-alpha window surface. The tint backdrop only sets this up itself once the
    /// window has content, so call it explicitly, and again after any style change.
    /// </summary>
    public void EnsureTransparentHost()
    {
        if (_hwnd != IntPtr.Zero)
        {
            Win32Helper.EnableTransparentWindowHost(_hwnd);
        }
    }

    public void SetLook(Look look) => _root.Background = new SolidColorBrush(Tint(look));

    /// <summary>Paints the bar in an app's own color (0xRRGGBB), nearly opaque so it blends into the app.</summary>
    public void SetMatchedColor(uint rgb) =>
        _root.Background = new SolidColorBrush(Color.FromArgb(0xF5, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    public void Dispose() => _windowBackdrop.Dispose();
}
