using DeskBox.Services;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Color = Windows.UI.Color;

namespace DeskBox.Views;

/// <summary>
/// The status bar's see-through glass: a lightly tinted acrylic, so the wallpaper shows
/// through instead of a flat grey.
///
/// Window-level acrylic follows the window's activation, and the bar never takes focus, so
/// it sat in its flat fallback colour (the old grey). Like the drag HUD, the window surface
/// is made fully transparent and the acrylic lives on a <see cref="SystemBackdropElement"/>
/// behind the bar's content, with a controller that is always "active". Where acrylic isn't
/// available the window gets a translucent tint instead.
/// </summary>
internal sealed class DeskOSGlassBackdrop : IDisposable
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

    private readonly SolidTintSystemBackdrop _windowBackdrop;
    private readonly ElementBackdropTargetBridge? _bridge;
    private DesktopAcrylicController? _controller;
    private SystemBackdropConfiguration? _configuration;
    private readonly IntPtr _hwnd;
    private Look _look;
    private bool _disposed;

    internal static (Color Tint, float TintOpacity, float Luminosity, Color Fallback) Recipe(Look look) => look switch
    {
        Look.Clear => (Color.FromArgb(255, 8, 10, 14), 0.05f, 0.10f, Color.FromArgb(0x47, 8, 10, 14)),
        Look.Solid => (Color.FromArgb(255, 14, 16, 22), 0.85f, 0.92f, Color.FromArgb(0xE8, 14, 16, 22)),
        _ => (Color.FromArgb(255, 10, 12, 18), 0.30f, 0.38f, Color.FromArgb(0x8C, 10, 12, 18)),
    };

    /// <summary>Puts the glass behind <paramref name="root"/>'s other children and makes the window see-through.</summary>
    public DeskOSGlassBackdrop(Window window, IntPtr hwnd, Panel root, Look look, bool withAcrylic = true)
    {
        _look = look;
        _hwnd = hwnd;
        bool acrylic = withAcrylic && WindowsCompatibilityService.SupportsDesktopAcrylic;
        _windowBackdrop = new SolidTintSystemBackdrop(acrylic || !withAcrylic ? Color.FromArgb(0, 0, 0, 0) : Recipe(look).Fallback);
        window.SystemBackdrop = _windowBackdrop;
        EnsureTransparentHost();
        if (!acrylic)
        {
            return;
        }

        var element = new SystemBackdropElement
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        _bridge = new ElementBackdropTargetBridge(onTargetChanged: Attach, onTargetDisconnecting: _ => DisposeController());
        element.SystemBackdrop = _bridge;
        root.Children.Insert(0, element);
    }

    /// <summary>
    /// Per-pixel-alpha window surface (what DeskOS widgets use). The tint backdrop only does
    /// this itself once the window has content, so call it explicitly, and again after any
    /// style change that rebuilds the frame.
    /// </summary>
    public void EnsureTransparentHost()
    {
        if (_hwnd != IntPtr.Zero)
        {
            DeskBox.Platform.Win32Helper.EnableTransparentWindowHost(_hwnd);
        }
    }

    public void SetLook(Look look)
    {
        _look = look;
        if (_bridge is null)
        {
            _windowBackdrop.TintColor = Recipe(look).Fallback;
            return;
        }

        Apply();
    }

    private void Attach()
    {
        if (_disposed || _bridge?.Target is not { } target)
        {
            return;
        }

        try
        {
            DisposeController();
            // Always "active": the bar is WS_EX_TOOLWINDOW and never focused.
            _configuration ??= new SystemBackdropConfiguration { IsInputActive = true, Theme = SystemBackdropTheme.Dark };
            var controller = new DesktopAcrylicController();
            controller.SetSystemBackdropConfiguration(_configuration);
            if (!controller.AddSystemBackdropTarget(target))
            {
                controller.Dispose();
                App.Log("[DeskOS.Bar] Glass target refused; using a translucent tint");
                _windowBackdrop.TintColor = Recipe(_look).Fallback;
                return;
            }

            _controller = controller;
            Apply();
            App.Log($"[DeskOS.Bar] Glass attached ({_look})");
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Bar] Glass unavailable, using a translucent tint: {ex.Message}");
            DisposeController();
            _windowBackdrop.TintColor = Recipe(_look).Fallback;
        }
    }

    private void Apply()
    {
        if (_controller is not { } controller)
        {
            return;
        }

        (Color tint, float tintOpacity, float luminosity, Color fallback) = Recipe(_look);
        controller.Kind = DesktopAcrylicKind.Thin;
        controller.TintColor = tint;
        controller.TintOpacity = tintOpacity;
        controller.LuminosityOpacity = luminosity;
        controller.FallbackColor = Color.FromArgb(255, fallback.R, fallback.G, fallback.B);
    }

    private void DisposeController()
    {
        if (_controller is null)
        {
            return;
        }

        try
        {
            _controller.RemoveAllSystemBackdropTargets();
            _controller.Dispose();
        }
        catch
        {
        }

        _controller = null;
    }

    public void Dispose()
    {
        _disposed = true;
        DisposeController();
        _bridge?.Dispose();
        _windowBackdrop.Dispose();
    }
}
