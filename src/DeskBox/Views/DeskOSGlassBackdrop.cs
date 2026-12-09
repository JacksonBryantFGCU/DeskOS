using DeskBox.Services;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Color = Windows.UI.Color;

namespace DeskBox.Views;

/// <summary>
/// A see-through acrylic for the DeskOS status bar: blur with only a light tint, so the
/// wallpaper shows through instead of the flat grey of the default desktop acrylic.
/// Falls back to a translucent solid tint where acrylic isn't available.
/// </summary>
internal sealed partial class DeskOSGlassBackdrop : SystemBackdrop
{
    public enum Look
    {
        /// <summary>Blurred, lightly tinted: the default.</summary>
        Glass,

        /// <summary>Blurred, barely tinted: the most see-through.</summary>
        Clear,

        /// <summary>Dark and mostly opaque, for busy wallpapers.</summary>
        Solid,
    }

    private readonly Look _look;
    private DesktopAcrylicController? _controller;

    public DeskOSGlassBackdrop(Look look)
    {
        _look = look;
    }

    internal static (Color Tint, float TintOpacity, float Luminosity, Color Fallback) Recipe(Look look) => look switch
    {
        Look.Clear => (Color.FromArgb(255, 8, 10, 14), 0.0f, 0.06f, Color.FromArgb(0x40, 8, 10, 14)),
        Look.Solid => (Color.FromArgb(255, 14, 16, 22), 0.82f, 0.9f, Color.FromArgb(0xE6, 14, 16, 22)),
        _ => (Color.FromArgb(255, 10, 12, 18), 0.18f, 0.22f, Color.FromArgb(0x73, 10, 12, 18)),
    };

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        (Color tint, float tintOpacity, float luminosity, Color fallback) = Recipe(_look);
        try
        {
            _controller = new DesktopAcrylicController
            {
                Kind = DesktopAcrylicKind.Thin,
                TintColor = tint,
                TintOpacity = tintOpacity,
                LuminosityOpacity = luminosity,
                FallbackColor = fallback,
            };

            // IsInputActive stays true: the bar never has focus, and an "inactive" acrylic
            // falls back to its flat fallback colour, which is the grey look we're replacing.
            _controller.SetSystemBackdropConfiguration(new SystemBackdropConfiguration
            {
                IsInputActive = true,
                Theme = SystemBackdropTheme.Dark,
            });
            if (!_controller.AddSystemBackdropTarget(connectedTarget))
            {
                App.Log("[DeskOS.Bar] Glass backdrop target was refused");
            }
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Bar] Glass backdrop unavailable: {ex.Message}");
            _controller?.Dispose();
            _controller = null;
        }
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        base.OnTargetDisconnected(disconnectedTarget);
        if (_controller is not null)
        {
            _controller.RemoveSystemBackdropTarget(disconnectedTarget);
            _controller.Dispose();
            _controller = null;
        }
    }

    /// <summary>Glass where acrylic works, otherwise a translucent tint.</summary>
    public static SystemBackdrop Create(Look look) =>
        DesktopAcrylicController.IsSupported()
            ? new DeskOSGlassBackdrop(look)
            : new SolidTintSystemBackdrop(Recipe(look).Fallback);
}
