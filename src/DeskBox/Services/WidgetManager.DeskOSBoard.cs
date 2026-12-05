using DeskBox.Platform;
using Microsoft.UI.Dispatching;
using Windows.Graphics;

namespace DeskBox.Services;

/// <summary>
/// DeskOS widget board: a right-side area on the primary display where every unlocked,
/// expanded widget snaps into tidy columns automatically. The board re-flows whenever a
/// widget appears, disappears or is resized; dropping a dragged widget reorders it.
/// A faint glass panel sits behind the widgets, and a small tab (or Win+Shift+D) collapses
/// the board into a slim edge tab and expands it again. Locked widgets stay free.
/// Kept in its own file so upstream DeskBox merges stay small.
/// </summary>
public sealed partial class WidgetManager
{
    private const string DeskOSBoardStateFileName = "deskos-board.txt";
    private DeskOSBoardState? _deskOSBoard;

    private sealed class DeskOSBoardState
    {
        public bool Enabled = true;
        public bool Collapsed;
        public bool Busy;
        public List<string> Order = [];
        public Dictionary<string, RectInt32> Assigned = new(StringComparer.Ordinal);
        public DeskOSBoardWindows? Chrome;
        public DispatcherQueueTimer? Timer;
        public DispatcherQueue? Queue;
    }

    public bool IsDeskOSBoardEnabled => _deskOSBoard?.Enabled == true;

    public bool IsDeskOSBoardCollapsed => _deskOSBoard?.Collapsed == true;

    public bool IsDeskOSBoardHotkeyActive => _deskOSBoard?.Chrome?.HotkeyRegistered == true;

    /// <summary>Starts the board on the UI thread. Safe to call once at startup.</summary>
    public void StartDeskOSBoard(DispatcherQueue queue)
    {
        if (_deskOSBoard is not null)
        {
            return;
        }

        var board = new DeskOSBoardState { Queue = queue };
        LoadDeskOSBoardState(board);
        _deskOSBoard = board;
        try
        {
            board.Chrome = new DeskOSBoardWindows();
            board.Chrome.ToggleRequested += () => queue.TryEnqueue(() => _ = ToggleDeskOSBoardAsync());
            App.Log($"[DeskOS.Board] Started enabled={board.Enabled} hotkey={board.Chrome.HotkeyRegistered}");
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Board] Chrome unavailable: {ex.Message}");
        }

        board.Timer = queue.CreateTimer();
        board.Timer.Interval = TimeSpan.FromMilliseconds(900);
        board.Timer.Tick += (_, _) => DeskOSBoardTick();
        board.Timer.Start();
    }

    public void SetDeskOSBoardEnabled(bool enabled)
    {
        if (_deskOSBoard is not { } board)
        {
            return;
        }

        board.Enabled = enabled;
        board.Collapsed = false;
        board.Assigned.Clear();
        if (!enabled)
        {
            board.Chrome?.HidePanel();
            board.Chrome?.HideTab();
        }

        SaveDeskOSBoardState(board);
        DeskOSBoardTick();
    }

    /// <summary>Collapses the board (hides its widgets behind an edge tab) or expands it.</summary>
    public async Task ToggleDeskOSBoardAsync()
    {
        if (_deskOSBoard is not { } board)
        {
            return;
        }

        if (!board.Enabled)
        {
            SetDeskOSBoardEnabled(true);
        }

        bool anyVisible = GetLoadedDesktopWindows().Any(window => window.Visible);
        board.Collapsed = anyVisible;
        if (board.Collapsed)
        {
            board.Chrome?.HidePanel();
        }

        board.Busy = true;
        try
        {
            await RunOnUiThreadAsync(() => ExecuteTrayVisibilityOperationAsync(
                board.Collapsed ? "deskos-board-collapse" : "deskos-board-expand",
                () => SetAllWidgetsVisibleCoreAsync(!board.Collapsed)));
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Board] Toggle failed: {ex.Message}");
        }
        finally
        {
            board.Busy = false;
        }

        board.Assigned.Clear();
        DeskOSBoardTick();
    }

    private void DeskOSBoardTick()
    {
        if (_deskOSBoard is not { } board || board.Busy)
        {
            return;
        }

        try
        {
            DeskOSBoardTickCore(board);
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Board] Tick failed: {ex.Message}");
        }
    }

    private void DeskOSBoardTickCore(DeskOSBoardState board)
    {
        if (!board.Enabled || board.Chrome is not { } chrome)
        {
            return;
        }

        if (!TryGetPrimaryWorkArea(out RectInt32 workArea))
        {
            return;
        }

        double scale = WidgetPositioningService.GetDpiScale(workArea);
        chrome.EnsureDesktopOwner(FindDeskOSDesktopIconView());

        List<IDesktopWidgetWindow> visible = GetLoadedDesktopWindows()
            .Where(window => window.Visible && window.WindowHandle != IntPtr.Zero)
            .ToList();

        if (board.Collapsed || visible.Count == 0)
        {
            chrome.HidePanel();
            chrome.ShowTab(EdgeTabBounds(workArea, scale), scale, collapsed: true, IntPtr.Zero);
            if (visible.Count > 0 && board.Collapsed)
            {
                // Widgets were brought back some other way (F7, tray, double-click).
                board.Collapsed = false;
            }

            return;
        }

        // Never fight an interaction in progress.
        if (_coordinatedMoveSession is not null ||
            (Win32Helper.GetAsyncKeyState(0x01) & 0x8000) != 0 ||
            visible.Any(window => window.IsBoundsTransitionActive || window.IsTitleBarDragTransitionActive))
        {
            return;
        }

        List<IDesktopWidgetWindow> members = visible
            .Where(window =>
                window.CanParticipateInCoordinatedMove &&
                !window.IsCompactArrangementActive &&
                CenterInside(window.CoordinatedMoveBounds, workArea))
            .ToList();
        if (members.Count == 0)
        {
            chrome.HidePanel();
            chrome.ShowTab(EdgeTabBounds(workArea, scale), scale, collapsed: false, IntPtr.Zero);
            return;
        }

        var byId = new Dictionary<string, IDesktopWidgetWindow>(StringComparer.Ordinal);
        foreach (IDesktopWidgetWindow window in members)
        {
            byId.TryAdd(window.Config.Id, window);
        }

        // Order: remembered order first, then newcomers by where they currently sit.
        List<string> order = board.Order.Where(byId.ContainsKey).ToList();
        foreach (IDesktopWidgetWindow newcomer in members
                     .Where(window => !order.Contains(window.Config.Id))
                     .OrderByDescending(window => window.CoordinatedMoveBounds.X + window.CoordinatedMoveBounds.Width)
                     .ThenBy(window => window.CoordinatedMoveBounds.Y))
        {
            order.Add(newcomer.Config.Id);
        }

        // A member that was dragged (same size, different spot than its slot) gets reordered.
        string? dragged = null;
        int bestShift = 0;
        foreach (string id in order)
        {
            if (board.Assigned.TryGetValue(id, out RectInt32 slot))
            {
                RectInt32 now = byId[id].CoordinatedMoveBounds;
                int shift = Math.Abs(now.X - slot.X) + Math.Abs(now.Y - slot.Y);
                if (now.Width == slot.Width && now.Height == slot.Height && shift > bestShift && shift > 8)
                {
                    dragged = id;
                    bestShift = shift;
                }
            }
        }

        if (dragged is not null)
        {
            order.Remove(dragged);
            RectInt32 drop = byId[dragged].CoordinatedMoveBounds;
            Dictionary<string, RectInt32> without = ComputeDeskOSBoardLayout(order, byId, workArea, scale);
            int insertAt = order.Count;
            double best = double.MaxValue;
            for (int index = 0; index < order.Count; index++)
            {
                if (!without.TryGetValue(order[index], out RectInt32 slot))
                {
                    continue;
                }

                double dx = (drop.X + drop.Width / 2.0) - (slot.X + slot.Width / 2.0);
                double dy = (drop.Y + drop.Height / 2.0) - (slot.Y + slot.Height / 2.0);
                double distance = dx * dx + dy * dy;
                if (distance < best)
                {
                    best = distance;
                    // Dropping on the lower half of a slot places the widget after it.
                    insertAt = dy > 0 ? index + 1 : index;
                }
            }

            order.Insert(Math.Clamp(insertAt, 0, order.Count), dragged);
        }

        Dictionary<string, RectInt32> layout = ComputeDeskOSBoardLayout(order, byId, workArea, scale);
        var targets = new List<CoordinatedMoveTarget>();
        foreach ((string id, RectInt32 slot) in layout)
        {
            IDesktopWidgetWindow window = byId[id];
            RectInt32 now = window.CoordinatedMoveBounds;
            if (Math.Abs(now.X - slot.X) > 1 || Math.Abs(now.Y - slot.Y) > 1)
            {
                targets.Add(new CoordinatedMoveTarget(new CoordinatedMoveEntry(window, now, IsSource: false), slot));
            }
        }

        if (targets.Count > 0)
        {
            ApplyDeskOSTargets(targets, "Board");
        }

        // Remember order (keep widgets that are currently hidden at the end) and slots.
        List<string> remembered = order.Concat(board.Order.Where(id => !order.Contains(id))).ToList();
        bool orderChanged = !remembered.SequenceEqual(board.Order);
        board.Order = remembered;
        board.Assigned = layout;
        if (orderChanged)
        {
            SaveDeskOSBoardState(board);
        }

        // Panel: full-height sidebar from the left-most column to the right edge.
        if (layout.Count > 0)
        {
            int pad = WidgetPositioningService.ToPhysicalPixels(12, scale);
            int margin = WidgetPositioningService.ToPhysicalPixels(10, scale);
            int left = layout.Values.Min(rect => rect.X) - pad;
            int right = workArea.X + workArea.Width - margin;
            var panel = new RectInt32(left, workArea.Y + margin, right - left, workArea.Height - 2 * margin);
            IntPtr below = LowestWindow(layout.Keys.Select(id => byId[id].WindowHandle));
            chrome.ShowPanel(panel, scale, below);
            int tabW = WidgetPositioningService.ToPhysicalPixels(16, scale);
            int tabH = WidgetPositioningService.ToPhysicalPixels(72, scale);
            chrome.ShowTab(
                new RectInt32(panel.X - tabW - WidgetPositioningService.ToPhysicalPixels(2, scale), panel.Y + (panel.Height - tabH) / 2, tabW, tabH),
                scale,
                collapsed: false,
                below);
        }
    }

    /// <summary>Right-aligned masonry columns, filling top to bottom, then leftward.</summary>
    private Dictionary<string, RectInt32> ComputeDeskOSBoardLayout(
        IReadOnlyList<string> order,
        IReadOnlyDictionary<string, IDesktopWidgetWindow> byId,
        RectInt32 workArea,
        double scale)
    {
        var layout = new Dictionary<string, RectInt32>(StringComparer.Ordinal);
        int margin = WidgetPositioningService.ToPhysicalPixels(10, scale);
        int pad = WidgetPositioningService.ToPhysicalPixels(12, scale);
        int gap = DeskOSGap(scale);
        int top = workArea.Y + margin + pad;
        int bottom = workArea.Y + workArea.Height - margin - pad;
        int minLeft = workArea.X + margin;
        int columnRight = workArea.X + workArea.Width - margin - pad;
        int y = top;
        int columnWidth = 0;
        foreach (string id in order)
        {
            RectInt32 size = byId[id].CoordinatedMoveBounds;
            if (y + size.Height > bottom && y > top)
            {
                columnRight -= columnWidth + gap;
                y = top;
                columnWidth = 0;
            }

            if (columnRight - size.Width < minLeft)
            {
                break;
            }

            layout[id] = new RectInt32(columnRight - size.Width, y, size.Width, size.Height);
            y += size.Height + gap;
            columnWidth = Math.Max(columnWidth, size.Width);
        }

        return layout;
    }

    private void ApplyDeskOSTargets(List<CoordinatedMoveTarget> targets, string reason)
    {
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
                App.Log($"[DeskOS.{reason}] Complete failed hwnd=0x{target.Entry.Window.WindowHandle.ToInt64():X}: {ex.Message}");
            }
        }

        _settingsService.UpdateWidgetsBatch(targets.Select(target => target.Entry.Window.Config), notifySubscribers: false);
        NoteWidgetWindowsMoved();
        RefreshCapsuleBarLayout();
        App.Log($"[DeskOS.{reason}] Arranged {targets.Count} widget(s)");
    }

    private static RectInt32 EdgeTabBounds(RectInt32 workArea, double scale)
    {
        int tabW = WidgetPositioningService.ToPhysicalPixels(16, scale);
        int tabH = WidgetPositioningService.ToPhysicalPixels(72, scale);
        return new RectInt32(
            workArea.X + workArea.Width - tabW - WidgetPositioningService.ToPhysicalPixels(2, scale),
            workArea.Y + (workArea.Height - tabH) / 2,
            tabW,
            tabH);
    }

    private static bool TryGetPrimaryWorkArea(out RectInt32 workArea)
    {
        // The primary display always contains the virtual-screen origin.
        if (Win32Helper.TryGetMonitorWorkArea(0, 0, out _, out var native))
        {
            workArea = new RectInt32(native.Left, native.Top, native.Right - native.Left, native.Bottom - native.Top);
            return workArea.Width > 0 && workArea.Height > 0;
        }

        workArea = default;
        return false;
    }

    private static bool CenterInside(RectInt32 rect, RectInt32 area)
    {
        int cx = rect.X + rect.Width / 2;
        int cy = rect.Y + rect.Height / 2;
        return cx >= area.X && cx < area.X + area.Width && cy >= area.Y && cy < area.Y + area.Height;
    }

    /// <summary>The member window with no other member below it in the Z order.</summary>
    private static IntPtr LowestWindow(IEnumerable<IntPtr> handles)
    {
        var set = handles.Where(handle => handle != IntPtr.Zero).ToHashSet();
        foreach (IntPtr handle in set)
        {
            bool memberBelow = false;
            IntPtr next = handle;
            for (int step = 0; step < 512; step++)
            {
                next = Win32Helper.GetWindow(next, Win32Helper.GW_HWNDNEXT);
                if (next == IntPtr.Zero)
                {
                    break;
                }

                if (set.Contains(next))
                {
                    memberBelow = true;
                    break;
                }
            }

            if (!memberBelow)
            {
                return handle;
            }
        }

        return set.FirstOrDefault();
    }

    private static IntPtr FindDeskOSDesktopIconView()
    {
        IntPtr progman = Win32Helper.FindWindow("Progman", null);
        IntPtr view = progman == IntPtr.Zero
            ? IntPtr.Zero
            : Win32Helper.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (view != IntPtr.Zero)
        {
            return view;
        }

        IntPtr worker = IntPtr.Zero;
        for (int guard = 0; guard < 64; guard++)
        {
            worker = Win32Helper.FindWindowEx(IntPtr.Zero, worker, "WorkerW", null);
            if (worker == IntPtr.Zero)
            {
                break;
            }

            view = Win32Helper.FindWindowEx(worker, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (view != IntPtr.Zero)
            {
                return view;
            }
        }

        return IntPtr.Zero;
    }

    private static string DeskOSBoardStatePath() =>
        Path.Combine(DeskBoxDataPathService.Current.DataDirectory, DeskOSBoardStateFileName);

    private static void LoadDeskOSBoardState(DeskOSBoardState board)
    {
        try
        {
            string path = DeskOSBoardStatePath();
            if (!File.Exists(path))
            {
                return;
            }

            foreach (string line in File.ReadAllLines(path))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                string key = line[..eq].Trim();
                string value = line[(eq + 1)..].Trim();
                if (key == "enabled")
                {
                    board.Enabled = value != "0";
                }
                else if (key == "order")
                {
                    board.Order = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Board] Load state failed: {ex.Message}");
        }
    }

    private static void SaveDeskOSBoardState(DeskOSBoardState board)
    {
        try
        {
            string path = DeskOSBoardStatePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path, [
                $"enabled={(board.Enabled ? 1 : 0)}",
                $"order={string.Join(',', board.Order)}",
            ]);
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Board] Save state failed: {ex.Message}");
        }
    }
}
