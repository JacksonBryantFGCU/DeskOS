using DeskBox.Platform;
using Microsoft.UI.Dispatching;
using Windows.Graphics;

namespace DeskBox.Services;

/// <summary>
/// DeskOS widget board: a right-side area on the primary display where every unlocked,
/// expanded widget snaps into tidy columns automatically. The board re-flows whenever a
/// widget appears, disappears or is resized; dropping a dragged widget reorders it.
/// A faint glass panel sits behind the widgets, and a small tab (or Win+`) collapses
/// the board into a slim edge tab and expands it again. Locked widgets stay free.
/// Board layouts (hover or right-click the tab) size the widgets to fill the board, like
/// Windows snap layouts: for example with three widgets, one full-height column on the
/// left and two stacked on the right. The chosen layout is remembered per widget count.
/// Resize a board widget, or drag it up or down within its own column, and the split
/// between it and its neighbour moves there: it snaps to a half, third or quarter when
/// you let go close to one, and otherwise stays exactly where you dropped it.
/// Kept in its own file so upstream DeskBox merges stay small.
/// </summary>
public sealed partial class WidgetManager
{
    private const string DeskOSBoardStateFileName = "deskos-board.txt";
    private DeskOSBoardState? _deskOSBoard;
    private const int DefaultDeskOSBoardWidthPercent = 34;
    private static readonly int[] DeskOSBoardWidths = [25, 34, 42, 50];

    private sealed class DeskOSBoardState
    {
        public bool Enabled = true;
        public bool Collapsed;
        public bool Busy;
        public List<string> Order = [];
        public Dictionary<string, RectInt32> Assigned = new(StringComparer.Ordinal);
        public Dictionary<string, RectInt32> Settled = new(StringComparer.Ordinal);
        public Dictionary<int, string> Layouts = [];

        /// <summary>Custom row heights per widget count: one fraction list per column.</summary>
        public Dictionary<int, List<double[]>> Rows = [];

        /// <summary>The widget whose edge is being dragged right now, for the live preview.</summary>
        public IntPtr LiveHandle;
        public Func<bool>? LiveStillResizing;
        public DispatcherQueueTimer? LiveTimer;
        public int WidthPercent = DefaultDeskOSBoardWidthPercent;
        public string ActiveLayout = DeskOSBoardLayout.Natural;
        public int MemberCount;
        public RectInt32 TabBounds;
        public RectInt32 PanelBounds;
        public RectInt32 WorkArea;
        public double Scale = 1;
        public bool Raised;
        public IntPtr RaisedOverWindow;
        public DeskOSAppTint Tint = DeskOSAppTint.Dark;
        public DeskOSBoardWindows? Chrome;
        public DispatcherQueueTimer? Timer;
        public DispatcherQueue? Queue;
    }

    /// <summary>True while startup is still recreating widgets; the board holds off until they're all back.</summary>
    private volatile bool _deskOSWidgetRestoreRunning;

    public bool IsDeskOSBoardEnabled => _deskOSBoard?.Enabled == true;

    public bool IsDeskOSBoardCollapsed => _deskOSBoard?.Collapsed == true;

    public bool IsDeskOSBoardHotkeyActive => _deskOSBoard?.Chrome?.HotkeyRegistered == true;

    public bool IsDeskOSDrawerHotkeyActive => _deskOSBoard?.Chrome?.DrawerHotkeyRegistered == true;

    public bool IsDeskOSSettingsHotkeyActive => _deskOSBoard?.Chrome?.SettingsHotkeyRegistered == true;

    public bool IsDeskOSStatusBarHotkeyActive => _deskOSBoard?.Chrome?.StatusBarHotkeyRegistered == true;

    public bool IsDeskOSSpacesHotkeyActive => _deskOSBoard?.Chrome?.SpacesHotkeyRegistered == true;

    /// <summary>Alt+, opens Settings. Set by the app at startup.</summary>
    public Action? DeskOSOpenSettings { get; set; }

    /// <summary>Alt+B shows or hides the status bar. Set by the app at startup.</summary>
    public Action? DeskOSToggleStatusBar { get; set; }

    /// <summary>Alt+S lists Spaces in the command bar. Set by the app at startup.</summary>
    public Action? DeskOSOpenSpaces { get; set; }

    /// <summary>Alt+L: reopen the top open loop (its chat, folder and where you stopped).</summary>
    public Action? DeskOSResumeTopLoop { get; set; }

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
        DeskBox.Views.WidgetWindowBase.DeskOSResizeStarted = NotifyDeskOSResizeStarted;
        DeskBox.Views.WidgetWindowBase.DeskOSResizeEnded = NotifyDeskOSResizeEnded;
        try
        {
            board.Chrome = new DeskOSBoardWindows();
            board.Chrome.ToggleRequested += () => queue.TryEnqueue(() => _ = ToggleDeskOSBoardAsync());
            board.Chrome.PickerRequested += hover => queue.TryEnqueue(() => ShowDeskOSLayoutPicker(hover));
            board.Chrome.LayoutChosen += layout => queue.TryEnqueue(() => SetDeskOSBoardLayout(layout));
            board.Chrome.WidthChosen += percent => queue.TryEnqueue(() => SetDeskOSBoardWidth(percent));
            board.Chrome.DrawerRequested += () => queue.TryEnqueue(ToggleDeskOSWidgetDrawer);
            board.Chrome.SettingsRequested += () => queue.TryEnqueue(() => DeskOSOpenSettings?.Invoke());
            board.Chrome.StatusBarRequested += () => queue.TryEnqueue(() => DeskOSToggleStatusBar?.Invoke());
            board.Chrome.SpacesRequested += () => queue.TryEnqueue(() => DeskOSOpenSpaces?.Invoke());
            board.Chrome.LoopsRequested += () => queue.TryEnqueue(() => DeskOSResumeTopLoop?.Invoke());
            App.Log(
                $"[DeskOS.Board] Started enabled={board.Enabled} hotkey={board.Chrome.HotkeyRegistered} " +
                $"drawerHotkey={board.Chrome.DrawerHotkeyRegistered} settingsHotkey={board.Chrome.SettingsHotkeyRegistered} " +
                $"statusBarHotkey={board.Chrome.StatusBarHotkeyRegistered} spacesHotkey={board.Chrome.SpacesHotkeyRegistered} " +
                $"loopsHotkey={board.Chrome.LoopsHotkeyRegistered}");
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
        board.Settled.Clear();
        if (!enabled)
        {
            board.Chrome?.HidePanel();
            board.Chrome?.HideTab();
            board.Chrome?.HidePicker();
        }

        SaveDeskOSBoardState(board);
        DeskOSBoardTick();
    }

    /// <summary>
    /// Win+` and the tab. With an app in front, brings the board up over the app
    /// (tinted to match it); pressed again, sends it back to the desktop. On the desktop
    /// itself it collapses the board to its edge tab or expands it.
    /// </summary>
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

        board.Chrome?.HidePicker();
        if (_widgetsRaisedFromTray)
        {
            App.Log("[DeskOS.Board] Sending the raised board back to the desktop");
            IntPtr app = board.RaisedOverWindow;
            RestoreRaisedWidgetsToDesktopLayer(force: true);
            EndDeskOSBoardOverApp(board);
            // Hand the screen back to the app the board was raised over, which puts it
            // in front of the desktop-layer widgets again.
            if (app != IntPtr.Zero && Win32Helper.IsWindow(app))
            {
                _ = Win32Helper.SetForegroundWindow(app);
            }

            DeskOSBoardTick();
            return;
        }

        IntPtr foreground = Win32Helper.GetForegroundWindow();
        bool desktopInFront = foreground == IntPtr.Zero ||
                              IsDeskBoxForegroundWindow(foreground) ||
                              IsDesktopShellWindow(foreground) ||
                              IsTaskbarWindow(foreground);
        if (!desktopInFront && !WidgetLayerService.UsesDesktopPinnedMode())
        {
            // Sample the app before anything is drawn over it.
            board.Tint = DeskOSAppTint.Sample(foreground);
            board.RaisedOverWindow = foreground;
            board.Collapsed = false;
            board.Busy = true;
            try
            {
                await RaiseWidgetsFromTrayAsync();
            }
            catch (Exception ex)
            {
                App.Log($"[DeskOS.Board] Raise failed: {ex.Message}");
            }
            finally
            {
                board.Busy = false;
            }

            board.Raised = _widgetsRaisedFromTray;
            App.Log($"[DeskOS.Board] Raised over app raised={board.Raised} light={board.Tint.IsLight}");
            board.Assigned.Clear();
            DeskOSBoardTick();
            return;
        }

        bool anyVisible = GetLoadedDesktopWindows().Any(window => window.Visible);
        board.Collapsed = anyVisible;
        if (board.Collapsed)
        {
            board.Chrome?.HidePanel();
            board.Chrome?.HidePicker();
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
        if (!board.Enabled || board.Chrome is not { } chrome || _deskOSWidgetRestoreRunning)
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

        board.WorkArea = workArea;
        board.Scale = scale;
        if (board.Raised && !_widgetsRaisedFromTray)
        {
            // The raised session ended some other way (clicked back into the app, F7, tray).
            EndDeskOSBoardOverApp(board);
        }

        chrome.SetOverApp(board.Raised);
        if (board.Collapsed || visible.Count == 0)
        {
            chrome.HidePanel();
            chrome.HidePicker();
            chrome.TabHoverDisabled = true;
            board.TabBounds = EdgeTabBounds(workArea, scale);
            chrome.ShowTab(board.TabBounds, scale, collapsed: true, IntPtr.Zero);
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
        board.MemberCount = members.Count;
        if (members.Count == 0)
        {
            chrome.HidePanel();
            chrome.HidePicker();
            chrome.TabHoverDisabled = true;
            board.TabBounds = EdgeTabBounds(workArea, scale);
            chrome.ShowTab(board.TabBounds, scale, collapsed: false, IntPtr.Zero);
            return;
        }

        chrome.TabHoverDisabled = false;
        var byId = new Dictionary<string, IDesktopWidgetWindow>(StringComparer.Ordinal);
        foreach (IDesktopWidgetWindow window in members)
        {
            byId.TryAdd(window.Config.Id, window);
        }

        // Order: remembered order first, then newcomers by where they currently sit.
        List<string> order = board.Order.Where(byId.ContainsKey).ToList();
        foreach (IDesktopWidgetWindow newcomer in members
                     .Where(window => !order.Contains(window.Config.Id))
                     .OrderBy(window => window.CoordinatedMoveBounds.X)
                     .ThenBy(window => window.CoordinatedMoveBounds.Y))
        {
            order.Add(newcomer.Config.Id);
        }

        // A widget resized, or nudged up or down inside its own column, moves the split
        // next to it instead of being put back to an equal share.
        bool splitMoved = TryMoveDeskOSSplits(board, order, byId, workArea, scale);

        // A member that was dragged (same size, different spot than where it settled) gets reordered.
        string? dragged = null;
        int bestShift = 0;
        foreach (string id in order)
        {
            if (board.Settled.TryGetValue(id, out RectInt32 settled))
            {
                RectInt32 now = byId[id].CoordinatedMoveBounds;
                int shift = Math.Abs(now.X - settled.X) + Math.Abs(now.Y - settled.Y);
                if (!splitMoved && now.Width == settled.Width && now.Height == settled.Height && shift > bestShift && shift > 8)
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
            Dictionary<string, RectInt32> without = PlanDeskOSBoard(board, order, byId, workArea, scale, out _, out _);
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

        Dictionary<string, RectInt32> layout = PlanDeskOSBoard(board, order, byId, workArea, scale, out RectInt32 panel, out string activeLayout);
        board.ActiveLayout = activeLayout;
        bool fill = activeLayout != DeskOSBoardLayout.Natural;
        var moves = new List<CoordinatedMoveTarget>();
        var resizes = new List<(IDesktopWidgetWindow Window, RectInt32 Target)>();
        var assigned = new Dictionary<string, RectInt32>(StringComparer.Ordinal);
        foreach ((string id, RectInt32 slot) in layout)
        {
            IDesktopWidgetWindow window = byId[id];
            RectInt32 now = window.CoordinatedMoveBounds;
            RectInt32 target = fill && window.CanDeskOSResize
                ? slot
                : new RectInt32(slot.X, slot.Y, now.Width, now.Height);
            assigned[id] = target;

            // Already tried this exact target and the widget settled where it is (for example
            // its minimum size is larger than the slot): leave it alone instead of retrying.
            if (board.Assigned.TryGetValue(id, out RectInt32 previous) && previous.Equals(target) &&
                board.Settled.TryGetValue(id, out RectInt32 settled) && settled.Equals(now))
            {
                continue;
            }

            bool sizeDiffers = Math.Abs(now.Width - target.Width) > 1 || Math.Abs(now.Height - target.Height) > 1;
            bool positionDiffers = Math.Abs(now.X - target.X) > 1 || Math.Abs(now.Y - target.Y) > 1;
            if (sizeDiffers)
            {
                resizes.Add((window, target));
            }
            else if (positionDiffers)
            {
                moves.Add(new CoordinatedMoveTarget(new CoordinatedMoveEntry(window, now, IsSource: false), target));
            }
        }

        if (moves.Count > 0)
        {
            ApplyDeskOSTargets(moves, "Board");
        }

        if (resizes.Count > 0)
        {
            foreach ((IDesktopWidgetWindow window, RectInt32 target) in resizes)
            {
                try
                {
                    window.ApplyDeskOSBoardBounds(target);
                }
                catch (Exception ex)
                {
                    App.Log($"[DeskOS.Board] Resize failed hwnd=0x{window.WindowHandle.ToInt64():X}: {ex.Message}");
                }
            }

            _settingsService.UpdateWidgetsBatch(resizes.Select(entry => entry.Window.Config), notifySubscribers: false);
            NoteWidgetWindowsMoved();
            RefreshCapsuleBarLayout();
            App.Log($"[DeskOS.Board] Sized {resizes.Count} widget(s) to layout {activeLayout}");
        }

        // Remember order (keep widgets that are currently hidden at the end), targets and where each settled.
        List<string> remembered = order.Concat(board.Order.Where(id => !order.Contains(id))).ToList();
        bool orderChanged = !remembered.SequenceEqual(board.Order);
        board.Order = remembered;
        board.Assigned = assigned;
        board.Settled = layout.Keys.ToDictionary(id => id, id => byId[id].CoordinatedMoveBounds, StringComparer.Ordinal);
        if (orderChanged)
        {
            SaveDeskOSBoardState(board);
        }

        if (layout.Count > 0)
        {
            IntPtr below = LowestWindow(layout.Keys.Select(id => byId[id].WindowHandle));
            chrome.ShowPanel(panel, scale, below, board.Raised ? board.Tint : null);
            board.PanelBounds = panel;
            if (board.Raised)
            {
                chrome.ShowScrim(workArea, board.Tint, chrome.PanelHandle);
            }

            int tabW = WidgetPositioningService.ToPhysicalPixels(16, scale);
            int tabH = WidgetPositioningService.ToPhysicalPixels(72, scale);
            board.TabBounds = new RectInt32(
                panel.X - tabW - WidgetPositioningService.ToPhysicalPixels(2, scale),
                panel.Y + (panel.Height - tabH) / 2,
                tabW,
                tabH);
            chrome.ShowTab(board.TabBounds, scale, collapsed: false, below);
        }
    }

    private static void EndDeskOSBoardOverApp(DeskOSBoardState board)
    {
        board.Raised = false;
        board.Chrome?.SetOverApp(false);
        board.Assigned.Clear();
    }

    /// <summary>
    /// Where every board widget goes. With a fill layout the board is a fixed-width sidebar and
    /// the widgets are sized to its slots; with the natural layout widgets keep their sizes and
    /// stack in right-aligned columns. Also returns the glass panel rectangle and the layout used.
    /// </summary>
    private Dictionary<string, RectInt32> PlanDeskOSBoard(
        DeskOSBoardState board,
        IReadOnlyList<string> order,
        IReadOnlyDictionary<string, IDesktopWidgetWindow> byId,
        RectInt32 workArea,
        double scale,
        out RectInt32 panel,
        out string activeLayout)
    {
        int margin = WidgetPositioningService.ToPhysicalPixels(10, scale);
        int pad = WidgetPositioningService.ToPhysicalPixels(12, scale);
        int gap = DeskOSGap(scale);
        RectInt32 area = DeskOSBoardArea(board, workArea, scale, out panel);

        int floorW = WidgetPositioningService.ToPhysicalPixels(160, scale);
        int floorH = WidgetPositioningService.ToPhysicalPixels(100, scale);
        var minimums = order.Select(id =>
        {
            IDesktopWidgetWindow window = byId[id];
            if (!window.CanDeskOSResize)
            {
                RectInt32 own = window.CoordinatedMoveBounds;
                return new SizeInt32(own.Width, own.Height);
            }

            SizeInt32 min = window.DeskOSMinimumSize;
            return new SizeInt32(Math.Max(min.Width, floorW), Math.Max(min.Height, floorH));
        }).ToList();

        board.Layouts.TryGetValue(order.Count, out string? preferred);
        activeLayout = DeskOSBoardLayout.Resolve(preferred, area, gap, minimums);
        if (activeLayout != DeskOSBoardLayout.Natural)
        {
            board.Rows.TryGetValue(order.Count, out List<double[]>? rows);
            RectInt32[] slots = DeskOSBoardLayout.Compute(area, activeLayout, gap, rows);
            if (rows is not null && !DeskOSBoardLayout.Fits(slots, minimums))
            {
                slots = DeskOSBoardLayout.Compute(area, activeLayout, gap); // custom heights no longer fit
            }

            var fillLayout = new Dictionary<string, RectInt32>(StringComparer.Ordinal);
            for (int index = 0; index < order.Count && index < slots.Length; index++)
            {
                fillLayout[order[index]] = slots[index];
            }

            return fillLayout;
        }

        Dictionary<string, RectInt32> natural = ComputeDeskOSBoardLayout(order, byId, workArea, scale);
        if (natural.Count > 0)
        {
            int left = natural.Values.Min(rect => rect.X) - pad;
            int right = workArea.X + workArea.Width - margin;
            panel = new RectInt32(left, workArea.Y + margin, right - left, workArea.Height - 2 * margin);
        }

        return natural;
    }

    /// <summary>The board's glass panel and the area inside its padding that fill layouts use.</summary>
    private static RectInt32 DeskOSBoardArea(DeskOSBoardState board, RectInt32 workArea, double scale, out RectInt32 panel)
    {
        int margin = WidgetPositioningService.ToPhysicalPixels(10, scale);
        int pad = WidgetPositioningService.ToPhysicalPixels(12, scale);
        int panelWidth = Math.Max(
            WidgetPositioningService.ToPhysicalPixels(280, scale),
            (int)Math.Round(workArea.Width * board.WidthPercent / 100.0));
        panelWidth = Math.Min(panelWidth, workArea.Width - 2 * margin);
        panel = new RectInt32(
            workArea.X + workArea.Width - margin - panelWidth,
            workArea.Y + margin,
            panelWidth,
            workArea.Height - 2 * margin);
        return new RectInt32(panel.X + pad, panel.Y + pad, panel.Width - 2 * pad, panel.Height - 2 * pad);
    }

    /// <summary>
    /// Looks for a fill-layout widget the user resized, or dragged up or down inside its own
    /// column, since the last layout pass, and moves the split next to it to the new edge
    /// (snapping to a half, third or quarter within 24 px). Returns true when a split moved.
    /// Dragging a widget further than half its height, or sideways, is still a reorder.
    /// </summary>
    private bool TryMoveDeskOSSplits(
        DeskOSBoardState board,
        List<string> order,
        Dictionary<string, IDesktopWidgetWindow> byId,
        RectInt32 workArea,
        double scale) =>
        TryComputeDeskOSSplits(board, order, byId, workArea, scale, onlyId: null, preview: false, out _, out _);

    /// <summary>
    /// The split logic behind <see cref="TryMoveDeskOSSplits"/>. With <paramref name="preview"/>
    /// (a resize still in progress) it only looks at <paramref name="onlyId"/>, doesn't snap and
    /// doesn't save: it hands back the rows and layout so the neighbours can follow live.
    /// </summary>
    private bool TryComputeDeskOSSplits(
        DeskOSBoardState board,
        List<string> order,
        Dictionary<string, IDesktopWidgetWindow> byId,
        RectInt32 workArea,
        double scale,
        string? onlyId,
        bool preview,
        out List<double[]> rowsOut,
        out string layoutOut)
    {
        rowsOut = [];
        layoutOut = board.ActiveLayout;
        if (!DeskOSBoardLayout.TryParse(board.ActiveLayout, out DeskOSBoardLayout.Column[] columns) ||
            columns.Sum(column => column.Count) != order.Count)
        {
            return false;
        }

        RectInt32 area = DeskOSBoardArea(board, workArea, scale, out _);
        int gap = DeskOSGap(scale);
        double snap = preview ? 0 : WidgetPositioningService.ToPhysicalPixels(24, scale);
        int floorW = WidgetPositioningService.ToPhysicalPixels(160, scale);
        int floorH = WidgetPositioningService.ToPhysicalPixels(100, scale);
        int nudge = WidgetPositioningService.ToPhysicalPixels(6, scale);
        board.Rows.TryGetValue(order.Count, out List<double[]>? saved);
        List<double[]> rows = columns.Select((column, index) => DeskOSBoardLayout.WeightsFor(saved, index, column.Count)).ToList();
        double[] widths = columns.Select(column => column.Weight).ToArray();

        SizeInt32 Min(int index)
        {
            IDesktopWidgetWindow w = byId[order[index]];
            if (!w.CanDeskOSResize)
            {
                RectInt32 own = w.CoordinatedMoveBounds;
                return new SizeInt32(own.Width, own.Height);
            }

            SizeInt32 min = w.DeskOSMinimumSize;
            return new SizeInt32(Math.Max(min.Width, floorW), Math.Max(min.Height, floorH));
        }

        int FirstIndexOf(int column) => columns.Take(column).Sum(c => c.Count);
        int ColumnMinWidth(int column) => Enumerable.Range(FirstIndexOf(column), columns[column].Count).Max(i => Min(i).Width);

        for (int index = 0; index < order.Count; index++)
        {
            string id = order[index];
            if (onlyId is not null && id != onlyId)
            {
                continue;
            }

            if (!board.Settled.TryGetValue(id, out RectInt32 settled) ||
                !board.Assigned.TryGetValue(id, out RectInt32 assigned) ||
                Math.Abs(settled.X - assigned.X) > 2 || Math.Abs(settled.Y - assigned.Y) > 2 ||
                Math.Abs(settled.Width - assigned.Width) > 2 || Math.Abs(settled.Height - assigned.Height) > 2)
            {
                continue; // never settled into its slot (too big for it): nothing to read
            }

            RectInt32 now = byId[id].CoordinatedMoveBounds;
            (int column, int row) = DeskOSBoardLayout.Locate(columns, index);
            int count = columns[column].Count;
            int dTop = now.Y - settled.Y;
            int dBottom = now.Y + now.Height - (settled.Y + settled.Height);
            int dLeft = now.X - settled.X;
            int dRight = now.X + now.Width - (settled.X + settled.Width);
            bool sameSize = Math.Abs(now.Width - settled.Width) <= 2 && Math.Abs(now.Height - settled.Height) <= 2;
            double usableH = area.Height - gap * (count - 1);
            double usableW = area.Width - gap * (columns.Length - 1);

            // Split after row k sits at (bottom of row k) - top - k gaps.
            double AfterRow(int k, int bottomY) => bottomY - area.Y - gap * k;
            bool rowsMoved = false;
            bool widthsMoved = false;

            if (sameSize && preview)
            {
                continue; // live preview is only for edge resizes
            }

            if (sameSize)
            {
                bool insideOwnColumn = Math.Abs(dLeft) < settled.Width / 3 && Math.Abs(dTop) < settled.Height / 2;
                if (Math.Abs(dTop) <= nudge || !insideOwnColumn || count < 2)
                {
                    continue; // not moved, or moved far enough to be a reorder
                }

                // The edge in the direction of the drag follows the widget.
                bool up = dTop < 0;
                if ((up && row > 0) || (!up && row == count - 1))
                {
                    rows[column] = DeskOSBoardLayout.MoveSplit(rows[column], row - 1, AfterRow(row - 1, now.Y - gap), usableH, Min(index - 1).Height, Min(index).Height, snap);
                }
                else
                {
                    rows[column] = DeskOSBoardLayout.MoveSplit(rows[column], row, AfterRow(row, now.Y + now.Height), usableH, Min(index).Height, Min(index + 1).Height, snap);
                }

                rowsMoved = true;
            }
            else
            {
                if (Math.Abs(dTop) > nudge && row > 0)
                {
                    rows[column] = DeskOSBoardLayout.MoveSplit(rows[column], row - 1, AfterRow(row - 1, now.Y - gap), usableH, Min(index - 1).Height, Min(index).Height, snap);
                    rowsMoved = true;
                }

                if (Math.Abs(dBottom) > nudge && row < count - 1)
                {
                    rows[column] = DeskOSBoardLayout.MoveSplit(rows[column], row, AfterRow(row, now.Y + now.Height), usableH, Min(index).Height, Min(index + 1).Height, snap);
                    rowsMoved = true;
                }

                if (Math.Abs(dLeft) > nudge && column > 0)
                {
                    widths = DeskOSBoardLayout.MoveSplit(widths, column - 1, now.X - gap - area.X - gap * (column - 1), usableW, ColumnMinWidth(column - 1), ColumnMinWidth(column), snap);
                    widthsMoved = true;
                }

                if (Math.Abs(dRight) > nudge && column < columns.Length - 1)
                {
                    widths = DeskOSBoardLayout.MoveSplit(widths, column, now.X + now.Width - area.X - gap * column, usableW, ColumnMinWidth(column), ColumnMinWidth(column + 1), snap);
                    widthsMoved = true;
                }
            }

            if (!rowsMoved && !widthsMoved)
            {
                continue;
            }

            if (preview)
            {
                rowsOut = rows;
                layoutOut = widthsMoved ? DeskOSBoardLayout.WithColumnWeights(columns, widths) : board.ActiveLayout;
                return true;
            }

            if (rowsMoved)
            {
                board.Rows[order.Count] = rows;
            }

            if (widthsMoved)
            {
                board.Layouts[order.Count] = DeskOSBoardLayout.WithColumnWeights(columns, widths);
            }

            board.Assigned.Clear();
            SaveDeskOSBoardState(board);
            App.Log($"[DeskOS.Board] Split moved by {id}: layout {board.Layouts.GetValueOrDefault(order.Count, board.ActiveLayout)}, rows {FormatDeskOSRows(rows)}");
            return true;
        }

        return false;
    }

    /// <summary>A board widget's edge is being dragged: let its neighbours follow until release.</summary>
    public void NotifyDeskOSResizeStarted(IntPtr hwnd, Func<bool> stillResizing)
    {
        if (_deskOSBoard is not { } board || !board.Enabled || board.Collapsed || board.Queue is null ||
            board.ActiveLayout == DeskOSBoardLayout.Natural)
        {
            return;
        }

        board.LiveHandle = hwnd;
        board.LiveStillResizing = stillResizing;
        if (board.LiveTimer is null)
        {
            board.LiveTimer = board.Queue.CreateTimer();
            board.LiveTimer.Interval = TimeSpan.FromMilliseconds(33);
            board.LiveTimer.IsRepeating = true;
            board.LiveTimer.Tick += (_, _) => PreviewDeskOSSplit();
        }

        board.LiveTimer.Start();
    }

    /// <summary>The resize finished: stop following and snap the split straight away.</summary>
    public void NotifyDeskOSResizeEnded(IntPtr hwnd)
    {
        if (_deskOSBoard is not { } board || board.LiveHandle != hwnd)
        {
            return;
        }

        StopDeskOSLivePreview(board);
        if (board.Queue is { } queue)
        {
            DispatcherQueueTimer settle = queue.CreateTimer();
            settle.Interval = TimeSpan.FromMilliseconds(150);
            settle.IsRepeating = false;
            settle.Tick += (_, _) => DeskOSBoardTick();
            settle.Start();
        }
    }

    private static void StopDeskOSLivePreview(DeskOSBoardState board)
    {
        board.LiveTimer?.Stop();
        board.LiveHandle = IntPtr.Zero;
        board.LiveStillResizing = null;
    }

    /// <summary>
    /// While a board widget is being resized, sizes the widgets that share its split (the one
    /// above or below it, or the next column) so the board stays filled. No snapping until release.
    /// </summary>
    private void PreviewDeskOSSplit()
    {
        if (_deskOSBoard is not { } board || board.LiveHandle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if (board.LiveStillResizing?.Invoke() != true)
            {
                StopDeskOSLivePreview(board);
                return;
            }

            if (!TryGetPrimaryWorkArea(out RectInt32 workArea))
            {
                return;
            }

            double scale = WidgetPositioningService.GetDpiScale(workArea);
            var byId = new Dictionary<string, IDesktopWidgetWindow>(StringComparer.Ordinal);
            string? liveId = null;
            foreach (IDesktopWidgetWindow window in GetLoadedDesktopWindows())
            {
                if (window.Visible && window.WindowHandle != IntPtr.Zero && board.Order.Contains(window.Config.Id) &&
                    window.CanParticipateInCoordinatedMove && !window.IsCompactArrangementActive)
                {
                    byId.TryAdd(window.Config.Id, window);
                    if (window.WindowHandle == board.LiveHandle)
                    {
                        liveId = window.Config.Id;
                    }
                }
            }

            List<string> order = board.Order.Where(byId.ContainsKey).ToList();
            if (liveId is null || order.Count != board.MemberCount ||
                !TryComputeDeskOSSplits(board, order, byId, workArea, scale, liveId, preview: true, out List<double[]> rows, out string layout))
            {
                return;
            }

            RectInt32 area = DeskOSBoardArea(board, workArea, scale, out _);
            RectInt32[] slots = DeskOSBoardLayout.Compute(area, layout, DeskOSGap(scale), rows);
            for (int index = 0; index < order.Count && index < slots.Length; index++)
            {
                string id = order[index];
                IDesktopWidgetWindow window = byId[id];
                if (id == liveId || !window.CanDeskOSResize)
                {
                    continue;
                }

                RectInt32 target = slots[index];
                RectInt32 now = window.CoordinatedMoveBounds;
                if (Math.Abs(now.X - target.X) <= 2 && Math.Abs(now.Y - target.Y) <= 2 &&
                    Math.Abs(now.Width - target.Width) <= 2 && Math.Abs(now.Height - target.Height) <= 2)
                {
                    continue;
                }

                SizeInt32 min = window.DeskOSMinimumSize;
                if (target.Width < min.Width || target.Height < min.Height)
                {
                    continue; // the neighbour can't get that small; the release will clamp the split
                }

                window.ApplyDeskOSBoardBounds(target);
                board.Settled[id] = target;
                board.Assigned[id] = target;
            }
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Board] Live resize preview failed: {ex.Message}");
            StopDeskOSLivePreview(board);
        }
    }

    private static string FormatDeskOSRows(IEnumerable<double[]> rows) =>
        string.Join(";", rows.Select(column => string.Join(",", column.Select(w => w.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)))));

    /// <summary>Opens the snap-layout style picker next to the board tab.</summary>
    public void ShowDeskOSLayoutPicker(bool openedByHover)
    {
        if (_deskOSBoard is not { } board || board.Chrome is not { } chrome)
        {
            return;
        }

        if (!board.Enabled)
        {
            SetDeskOSBoardEnabled(true);
        }

        if (board.Collapsed || board.MemberCount == 0)
        {
            return;
        }

        var layouts = DeskOSBoardLayout.Candidates(board.MemberCount).ToList();
        layouts.Add(DeskOSBoardLayout.Natural);
        chrome.ShowPicker(
            board.TabBounds,
            board.WorkArea,
            board.Scale,
            new DeskOSLayoutPickerModel(layouts, board.ActiveLayout, DeskOSBoardWidths, board.WidthPercent, openedByHover));
    }

    public void SetDeskOSBoardLayout(string layout)
    {
        if (_deskOSBoard is not { } board)
        {
            return;
        }

        int count = layout == DeskOSBoardLayout.Natural ? board.MemberCount : DeskOSBoardLayout.CountOf(layout);
        if (count <= 0)
        {
            return;
        }

        board.Layouts[count] = layout;
        board.Rows.Remove(count); // a freshly picked layout starts with equal rows
        board.Assigned.Clear();
        SaveDeskOSBoardState(board);
        App.Log($"[DeskOS.Board] Layout for {count} widget(s) set to {layout}");
        DeskOSBoardTick();
    }

    public void SetDeskOSBoardWidth(int percent)
    {
        if (_deskOSBoard is not { } board)
        {
            return;
        }

        board.WidthPercent = Math.Clamp(percent, 15, 60);
        board.Assigned.Clear();
        SaveDeskOSBoardState(board);
        DeskOSBoardTick();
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
                else if (key == "width" && int.TryParse(value, out int percent))
                {
                    board.WidthPercent = Math.Clamp(percent, 15, 60);
                }
                else if (key.StartsWith("rows.", StringComparison.Ordinal) &&
                         int.TryParse(key["rows.".Length..], out int rowCount))
                {
                    var columns = new List<double[]>();
                    foreach (string column in value.Split(';', StringSplitOptions.TrimEntries))
                    {
                        columns.Add(column.Split(',', StringSplitOptions.TrimEntries)
                            .Select(part => double.TryParse(part, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double w) ? w : 0)
                            .ToArray());
                    }

                    board.Rows[rowCount] = columns;
                }
                else if (key.StartsWith("layout.", StringComparison.Ordinal) &&
                         int.TryParse(key["layout.".Length..], out int count) &&
                         (value == DeskOSBoardLayout.Natural || DeskOSBoardLayout.CountOf(value) == count))
                {
                    board.Layouts[count] = value;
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
            var lines = new List<string>
            {
                $"enabled={(board.Enabled ? 1 : 0)}",
                $"order={string.Join(',', board.Order)}",
                $"width={board.WidthPercent}",
            };
            lines.AddRange(board.Layouts.OrderBy(pair => pair.Key).Select(pair => $"layout.{pair.Key}={pair.Value}"));
            lines.AddRange(board.Rows.OrderBy(pair => pair.Key).Select(pair => $"rows.{pair.Key}={FormatDeskOSRows(pair.Value)}"));
            File.WriteAllLines(path, lines);
        }
        catch (Exception ex)
        {
            App.Log($"[DeskOS.Board] Save state failed: {ex.Message}");
        }
    }
}
