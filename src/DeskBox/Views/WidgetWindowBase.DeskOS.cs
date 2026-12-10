using Windows.Graphics;

namespace DeskBox.Views;

/// <summary>
/// DeskOS board hooks: lets the widget board size a widget to its layout slot the same
/// way a finished manual resize does (content re-flows and the new size is saved).
/// Kept in its own file so upstream DeskBox merges stay small.
/// </summary>
public abstract partial class WidgetWindowBase
{
    /// <summary>The smallest physical size this widget allows at its current position.</summary>
    public SizeInt32 DeskOSMinimumSize
    {
        get
        {
            RectInt32 bounds = GetActualWindowBounds();
            return GetPhysicalMinimumWindowSize(bounds.X, bounds.Y, Math.Max(1, bounds.Width), Math.Max(1, bounds.Height));
        }
    }

    /// <summary>
    /// False for size-locked widgets and collapsed capsules, which the board only moves.
    /// Widgets that expand from a capsule can be resized: a finished resize already
    /// handles their capsule anchor.
    /// </summary>
    public bool CanDeskOSResize =>
        !IsSizeLocked &&
        !IsClosing &&
        !IsCompactBoundsStateActive;

    public void ApplyDeskOSBoardBounds(RectInt32 bounds)
    {
        if (IsClosing || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        SimplifyBackdropForInteraction();
        BeginWidgetBoundsInteraction();
        DisplayChangeWatcher?.SuppressRestore();
        try
        {
            ApplyWindowBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height, persist: false, updateConfig: false);
            PersistCompletedWidgetResize(GetActualWindowBounds());
        }
        finally
        {
            EndWidgetBoundsInteraction();
            DisplayChangeWatcher?.ResumeRestore();
            OnResizeEnd();
            RestoreBackdropAfterInteraction();
            QueueBackdropRefresh();
        }
    }

    /// <summary>Set by the DeskOS board when it starts: a manual edge resize began (hwnd, still resizing?).</summary>
    internal static Action<IntPtr, Func<bool>>? DeskOSResizeStarted { get; set; }

    /// <summary>Set by the DeskOS board when it starts: a manual edge resize finished.</summary>
    internal static Action<IntPtr>? DeskOSResizeEnded { get; set; }

    /// <summary>Tells the DeskOS board a manual edge resize began, so neighbours can follow live.</summary>
    private void NotifyDeskOSResizeStarted()
    {
        try
        {
            DeskOSResizeStarted?.Invoke(HWnd, () => IsResizing && !IsClosing);
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Board] Live resize start failed: {ex.Message}");
        }
    }

    /// <summary>Tells the DeskOS board the resize finished, so it can snap the split right away.</summary>
    private void NotifyDeskOSResizeEnded()
    {
        try
        {
            DeskOSResizeEnded?.Invoke(HWnd);
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Board] Live resize end failed: {ex.Message}");
        }
    }
}
