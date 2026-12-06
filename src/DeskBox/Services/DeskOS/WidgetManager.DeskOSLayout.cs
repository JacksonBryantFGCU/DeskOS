using DeskBox.Models;
using DeskBox.Platform;
using Windows.Graphics;

namespace DeskBox.Services;

/// <summary>
/// DeskOS: keeps the desktop organized.
/// <list type="bullet">
/// <item>New widgets land in the first free slot (right-aligned columns from the
/// right edge of the work area) instead of cascading 24 px over existing ones.</item>
/// <item><see cref="TidyUpWidgets"/> lines every unlocked, expanded widget up into
/// tidy columns per display; locked widgets and capsules stay put and are avoided.</item>
/// <item><see cref="SetAllWidgetsLocked"/> locks or unlocks position and size of
/// every enabled widget in one step.</item>
/// </list>
/// Kept in its own file so upstream DeskBox merges stay small.
/// </summary>
public sealed partial class WidgetManager
{
    private const double DeskOSEdgeMarginDips = 24;

    /// <summary>
    /// Finds a free slot on <paramref name="workArea"/> for a brand-new widget of the
    /// given size. Falls back to the upstream cascade when the display is full.
    /// </summary>
    private RectInt32 PlaceNewWidgetInFreeSlot(
        string newWidgetId,
        RectInt32 preferred,
        RectInt32 workArea,
        double scale,
        WidgetScreenInfo target)
    {
        var occupied = new List<RectInt32>();
        foreach (WidgetConfig widget in _settingsService.Settings.WidgetLayout.Widgets)
        {
            if (widget.IsDisabled || string.Equals(widget.Id, newWidgetId, StringComparison.Ordinal))
            {
                continue;
            }

            RectInt32 bounds;
            try
            {
                bounds = WidgetPositioningService.ResolveBounds(widget, workArea);
            }
            catch (Exception)
            {
                continue;
            }

            if (bounds.Width > 0 && bounds.Height > 0 && Intersects(bounds, workArea))
            {
                occupied.Add(bounds);
            }
        }

        foreach (IDesktopWidgetWindow window in GetLoadedDesktopWindows())
        {
            if (window.Visible && Intersects(window.CoordinatedMoveBounds, workArea))
            {
                occupied.Add(window.CoordinatedMoveBounds);
            }
        }

        RectInt32? slot = FindDeskOSColumnSlot(
            preferred.Width,
            preferred.Height,
            workArea,
            occupied,
            DeskOSGap(scale),
            WidgetPositioningService.ToPhysicalPixels(DeskOSEdgeMarginDips, scale),
            Math.Max(0, preferred.Y - workArea.Y));
        return slot ?? CascadeAwayFromExistingWidgets(newWidgetId, preferred, workArea, scale, target);
    }

    /// <summary>
    /// Arranges every visible, unlocked, expanded widget into right-aligned columns on
    /// its current display. Returns the number of widgets moved.
    /// </summary>
    public int TidyUpWidgets()
    {
        if (_coordinatedMoveSession is not null)
        {
            return 0;
        }

        IReadOnlyList<IDesktopWidgetWindow> all = GetLoadedDesktopWindows()
            .Where(window => window.Visible && window.WindowHandle != IntPtr.Zero)
            .ToList();
        var movable = all
            .Where(window => window.CanParticipateInCoordinatedMove && !window.IsCompactArrangementActive)
            .ToList();
        if (movable.Count == 0)
        {
            return 0;
        }

        var targets = new List<CoordinatedMoveTarget>();
        foreach (IGrouping<IntPtr, IDesktopWidgetWindow> monitorGroup in movable.GroupBy(window =>
                     Win32Helper.MonitorFromWindow(window.WindowHandle, Win32Helper.MONITOR_DEFAULTTONEAREST)))
        {
            RectInt32 first = monitorGroup.First().CoordinatedMoveBounds;
            if (!Win32Helper.TryGetMonitorWorkArea(
                    first.X + first.Width / 2,
                    first.Y + first.Height / 2,
                    out _,
                    out var nativeWorkArea))
            {
                continue;
            }

            var workArea = new RectInt32(
                nativeWorkArea.Left,
                nativeWorkArea.Top,
                nativeWorkArea.Right - nativeWorkArea.Left,
                nativeWorkArea.Bottom - nativeWorkArea.Top);
            double scale = WidgetPositioningService.GetDpiScale(workArea);
            int gap = DeskOSGap(scale);
            int margin = WidgetPositioningService.ToPhysicalPixels(DeskOSEdgeMarginDips, scale);

            // Locked widgets and capsules on this display are obstacles, never moved.
            var occupied = all
                .Where(window => !movable.Contains(window) && Intersects(window.CoordinatedMoveBounds, workArea))
                .Select(window => window.CoordinatedMoveBounds)
                .ToList();

            // Keep the user's rough order: rightmost first, then top to bottom.
            foreach (IDesktopWidgetWindow window in monitorGroup
                         .OrderByDescending(window => window.CoordinatedMoveBounds.X + window.CoordinatedMoveBounds.Width)
                         .ThenBy(window => window.CoordinatedMoveBounds.Y))
            {
                RectInt32 start = window.CoordinatedMoveBounds;
                RectInt32? slot = FindDeskOSColumnSlot(start.Width, start.Height, workArea, occupied, gap, margin, margin);
                RectInt32 chosen = slot ?? start;
                occupied.Add(chosen);
                if (chosen.X != start.X || chosen.Y != start.Y)
                {
                    targets.Add(new CoordinatedMoveTarget(new CoordinatedMoveEntry(window, start, IsSource: false), chosen));
                }
            }
        }

        if (targets.Count == 0)
        {
            return 0;
        }

        foreach (CoordinatedMoveTarget target in targets)
        {
            target.Entry.Window.BeginCoordinatedMoveParticipation(isSource: false);
            target.Entry.Window.PrepareCoordinatedMoveBounds(target.Bounds);
        }

        bool committed;
        try
        {
            committed = TryCommitCoordinatedMoveBatch(targets);
        }
        finally
        {
            foreach (CoordinatedMoveTarget target in targets)
            {
                target.Entry.Window.CompleteCoordinatedMoveBoundsPreview();
            }
        }

        if (!committed)
        {
            foreach (CoordinatedMoveTarget target in targets)
            {
                target.Entry.Window.ApplyCoordinatedMoveBoundsFallback(target.Bounds);
            }
        }

        foreach (CoordinatedMoveTarget target in targets)
        {
            try
            {
                target.Entry.Window.CompleteCoordinatedMoveParticipation(hasMoved: true, isSource: false);
            }
            catch (Exception ex)
            {
                App.Log($"[DeskOS.Tidy] Complete failed hwnd=0x{target.Entry.Window.WindowHandle.ToInt64():X}: {ex.Message}");
            }
        }

        _settingsService.UpdateWidgetsBatch(targets.Select(target => target.Entry.Window.Config), notifySubscribers: false);
        NoteWidgetWindowsMoved();
        RefreshCapsuleBarLayout();
        App.Log($"[DeskOS.Tidy] Arranged {targets.Count} widget(s)");
        return targets.Count;
    }

    /// <summary>True when every enabled widget has both position and size locked.</summary>
    public bool AreAllWidgetsLocked()
    {
        var enabled = _settingsService.Settings.WidgetLayout.Widgets.Where(widget => !widget.IsDisabled).ToList();
        return enabled.Count > 0 && enabled.All(widget => widget.IsPositionLocked && widget.IsSizeLocked);
    }

    /// <summary>Locks or unlocks position and size of every enabled widget.</summary>
    public void SetAllWidgetsLocked(bool locked)
    {
        foreach (string id in _settingsService.Settings.WidgetLayout.Widgets
                     .Where(widget => !widget.IsDisabled)
                     .Select(widget => widget.Id)
                     .ToList())
        {
            SetWidgetPositionLocked(id, locked);
            SetWidgetSizeLocked(id, locked);
        }

        App.Log($"[DeskOS.Lock] All widgets {(locked ? "locked" : "unlocked")}");
    }

    private int DeskOSGap(double scale) =>
        WidgetPositioningService.ToPhysicalPixels(
            Math.Clamp(_settingsService.Settings.WidgetShell.WidgetSnapSpacing, 4, 48) + 8,
            scale);

    /// <summary>
    /// Column flow: try the right-most column top to bottom, then step left past
    /// whatever blocked it. Returns null when nothing fits.
    /// </summary>
    internal static RectInt32? FindDeskOSColumnSlot(
        int width,
        int height,
        RectInt32 workArea,
        IReadOnlyList<RectInt32> occupied,
        int gap,
        int edgeMargin,
        int topMargin)
    {
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        int left = workArea.X + edgeMargin;
        int top = workArea.Y + topMargin;
        int bottom = workArea.Y + workArea.Height - edgeMargin;
        int x = workArea.X + workArea.Width - edgeMargin - width;
        int guard = 0;
        while (x >= left && guard++ < 64)
        {
            int y = top;
            while (y + height <= bottom)
            {
                var candidate = new RectInt32(x, y, width, height);
                int blockedUntil = int.MinValue;
                foreach (RectInt32 other in occupied)
                {
                    if (OverlapsWithGap(candidate, other, gap))
                    {
                        blockedUntil = Math.Max(blockedUntil, other.Y + other.Height);
                    }
                }

                if (blockedUntil == int.MinValue)
                {
                    return candidate;
                }

                y = blockedUntil + gap;
            }

            // Next column: just left of the left-most widget that sits in this column's band.
            int nextX = x - width - gap;
            foreach (RectInt32 other in occupied)
            {
                if (other.X < x + width && other.X + other.Width > x)
                {
                    nextX = Math.Min(nextX, other.X - gap - width);
                }
            }

            x = Math.Min(nextX, x - 1);
        }

        return null;
    }

    private static bool OverlapsWithGap(RectInt32 a, RectInt32 b, int gap) =>
        a.X < b.X + b.Width + gap &&
        b.X < a.X + a.Width + gap &&
        a.Y < b.Y + b.Height + gap &&
        b.Y < a.Y + a.Height + gap;

    private static bool Intersects(RectInt32 a, RectInt32 b) =>
        a.X < b.X + b.Width &&
        b.X < a.X + a.Width &&
        a.Y < b.Y + b.Height &&
        b.Y < a.Y + a.Height;
}
