using DeskBox.Services;
using Windows.Graphics;

namespace DeskBox.Platform;

/// <summary>What the layout picker offers: layouts for the current widget count and board widths.</summary>
internal sealed record DeskOSLayoutPickerModel(
    IReadOnlyList<string> Layouts,
    string CurrentLayout,
    IReadOnlyList<int> Widths,
    int CurrentWidth,
    bool OpenedByHover);

/// <summary>
/// The board layout picker: a small dark card, like the Windows snap-layouts flyout, with one
/// tile per layout (drawn as a miniature of the split) and a row of board-width tiles.
/// Drawn into a premultiplied pixel buffer and shown with UpdateLayeredWindow.
/// </summary>
internal sealed unsafe partial class DeskOSBoardWindows
{
    private const int HitLayout = 0;
    private const int HitWidth = 1;

    private readonly record struct PickerHit(RectInt32 Rect, int Kind, int Index);

    public void ShowPicker(RectInt32 tabBounds, RectInt32 workArea, double scale, DeskOSLayoutPickerModel model)
    {
        if (_disposed || _picker == IntPtr.Zero)
        {
            return;
        }

        _pickerModel = model;
        _pickerScale = Math.Max(1, scale);
        _pickerHover = -1;
        int Px(double dips) => (int)Math.Round(dips * _pickerScale);

        int pad = Px(12);
        int gap = Px(8);
        int layoutW = Px(84);
        int layoutH = Px(60);
        int widthW = Px(56);
        int widthH = Px(38);
        int layoutCount = model.Layouts.Count;
        int row1 = layoutCount * layoutW + Math.Max(0, layoutCount - 1) * gap;
        int row2 = model.Widths.Count * widthW + Math.Max(0, model.Widths.Count - 1) * gap;
        int width = Math.Max(row1, row2) + pad * 2;
        int separator = Px(13);
        int height = pad + layoutH + separator + widthH + pad;

        var hits = new List<PickerHit>();
        int x = pad;
        for (int index = 0; index < layoutCount; index++)
        {
            hits.Add(new PickerHit(new RectInt32(x, pad, layoutW, layoutH), HitLayout, index));
            x += layoutW + gap;
        }

        x = pad;
        int widthY = pad + layoutH + separator;
        for (int index = 0; index < model.Widths.Count; index++)
        {
            hits.Add(new PickerHit(new RectInt32(x, widthY, widthW, widthH), HitWidth, index));
            x += widthW + gap;
        }

        _pickerHits = hits;
        int left = tabBounds.X - Px(6) - width;
        int top = tabBounds.Y + tabBounds.Height / 2 - height / 2;
        left = Math.Clamp(left, workArea.X + Px(4), Math.Max(workArea.X + Px(4), workArea.X + workArea.Width - width - Px(4)));
        top = Math.Clamp(top, workArea.Y + Px(4), Math.Max(workArea.Y + Px(4), workArea.Y + workArea.Height - height - Px(4)));
        _pickerBounds = new RectInt32(left, top, width, height);
        RenderPicker();

        const uint flags = Win32Helper.SWP_NOMOVE | Win32Helper.SWP_NOSIZE | Win32Helper.SWP_NOACTIVATE | Win32Helper.SWP_SHOWWINDOW;
        _ = Win32Helper.SetWindowPos(_picker, Win32Helper.HWND_TOP, 0, 0, 0, 0, flags);
        _pickerLastInsideTicks = Environment.TickCount64;
        _ = SetTimer(_picker, PickerPollTimerId, PickerPollMs, IntPtr.Zero);
    }

    public void HidePicker()
    {
        if (_picker == IntPtr.Zero)
        {
            return;
        }

        _ = KillTimer(_picker, PickerPollTimerId);
        if (Win32Helper.IsWindowVisible(_picker))
        {
            Win32Helper.ShowWindow(_picker, Win32Helper.SW_HIDE);
        }

        _pickerModel = null;
    }

    private void ArmTabHover()
    {
        if (_tabHoverArmed || TabHoverDisabled || IsPickerOpen)
        {
            return;
        }

        _tabHoverArmed = true;
        _ = SetTimer(_tab, TabHoverTimerId, TabHoverDelayMs, IntPtr.Zero);
    }

    private void OnTabHoverTimer()
    {
        _ = KillTimer(_tab, TabHoverTimerId);
        _tabHoverArmed = false;
        if (!TabHoverDisabled && !IsPickerOpen && CursorInside(_tabRendered))
        {
            PickerRequested?.Invoke(true);
        }
    }

    private void OnPickerMouseMove(int x, int y)
    {
        int hover = HitIndexAt(x, y);
        if (hover != _pickerHover)
        {
            _pickerHover = hover;
            RenderPicker();
        }
    }

    private void OnPickerClick(int x, int y)
    {
        int index = HitIndexAt(x, y);
        if (index < 0 || _pickerModel is not { } model)
        {
            return;
        }

        PickerHit hit = _pickerHits[index];
        if (hit.Kind == HitLayout)
        {
            string layout = model.Layouts[hit.Index];
            HidePicker();
            LayoutChosen?.Invoke(layout);
        }
        else
        {
            int width = model.Widths[hit.Index];
            _pickerModel = model with { CurrentWidth = width };
            RenderPicker();
            WidthChosen?.Invoke(width);
        }
    }

    /// <summary>Closes the picker after the pointer has left it (hover-opened) or on a click elsewhere.</summary>
    private void OnPickerPoll()
    {
        if (_pickerModel is not { } model)
        {
            HidePicker();
            return;
        }

        bool inside = CursorInside(_pickerBounds) || CursorInside(_tabRendered);
        long now = Environment.TickCount64;
        if (inside)
        {
            _pickerLastInsideTicks = now;
            return;
        }

        bool clickElsewhere = (Win32Helper.GetAsyncKeyState(0x01) & 0x8000) != 0 ||
                              (Win32Helper.GetAsyncKeyState(0x02) & 0x8000) != 0;
        if (clickElsewhere || (model.OpenedByHover && now - _pickerLastInsideTicks > 700))
        {
            HidePicker();
        }
    }

    private int HitIndexAt(int x, int y)
    {
        for (int index = 0; index < _pickerHits.Count; index++)
        {
            RectInt32 rect = _pickerHits[index].Rect;
            if (x >= rect.X && x < rect.X + rect.Width && y >= rect.Y && y < rect.Y + rect.Height)
            {
                return index;
            }
        }

        return -1;
    }

    private static bool CursorInside(RectInt32 rect)
    {
        if (rect.Width <= 0 || !Win32Helper.GetCursorPos(out Win32Helper.POINT point))
        {
            return false;
        }

        return point.X >= rect.X && point.X < rect.X + rect.Width && point.Y >= rect.Y && point.Y < rect.Y + rect.Height;
    }

    private static int LowWord(IntPtr value) => (short)((long)value & 0xFFFF);

    private static int HighWord(IntPtr value) => (short)(((long)value >> 16) & 0xFFFF);

    // ---- drawing ----

    private void RenderPicker()
    {
        if (_pickerModel is not { } model || _pickerBounds.Width <= 0)
        {
            return;
        }

        float s = (float)_pickerScale;
        var canvas = new PixelCanvas(_pickerBounds.Width, _pickerBounds.Height);
        canvas.FillRoundRect(0, 0, canvas.Width, canvas.Height, 10 * s, 0.96f, 30, 30, 34);
        canvas.StrokeRoundRect(0, 0, canvas.Width, canvas.Height, 10 * s, s, 0.16f, 255, 255, 255);

        for (int index = 0; index < _pickerHits.Count; index++)
        {
            PickerHit hit = _pickerHits[index];
            bool hovered = index == _pickerHover;
            bool current = hit.Kind == HitLayout
                ? model.Layouts[hit.Index] == model.CurrentLayout
                : model.Widths[hit.Index] == model.CurrentWidth;
            RectInt32 r = hit.Rect;
            canvas.FillRoundRect(r.X, r.Y, r.Width, r.Height, 6 * s, hovered ? 0.13f : 0.06f, 255, 255, 255);
            if (current)
            {
                canvas.StrokeRoundRect(r.X, r.Y, r.Width, r.Height, 6 * s, 1.5f * s, 1f, AccentR, AccentG, AccentB);
            }

            if (hit.Kind == HitLayout)
            {
                DrawLayoutGlyph(canvas, r, model.Layouts[hit.Index], s, current, hovered);
            }
            else
            {
                DrawWidthGlyph(canvas, r, model.Widths[hit.Index], s, current, hovered);
            }
        }

        // Separator between the layout row and the width row.
        if (_pickerHits.FirstOrDefault(hit => hit.Kind == HitWidth) is { Rect.Width: > 0 } firstWidth)
        {
            float lineY = firstWidth.Rect.Y - 7 * s;
            canvas.FillRoundRect(12 * s, lineY, canvas.Width - 24 * s, Math.Max(1f, s), 0, 0.10f, 255, 255, 255);
        }

        RenderLayeredBuffer(_picker, _pickerBounds, canvas.Pixels);
    }

    private const byte AccentR = 124;
    private const byte AccentG = 112;
    private const byte AccentB = 255;

    private static void DrawLayoutGlyph(PixelCanvas canvas, RectInt32 tile, string layout, float s, bool current, bool hovered)
    {
        int inset = (int)Math.Round(9 * s);
        var area = new RectInt32(tile.X + inset, tile.Y + inset, tile.Width - inset * 2, tile.Height - inset * 2);
        float alpha = current ? 0.95f : hovered ? 0.85f : 0.55f;
        (byte r, byte g, byte b) = current ? (AccentR, AccentG, AccentB) : ((byte)255, (byte)255, (byte)255);
        float radius = 3 * s;
        int gap = Math.Max(2, (int)Math.Round(3 * s));
        if (layout == DeskOSBoardLayout.Natural)
        {
            // Widgets at their own sizes: uneven blocks stacked from the top.
            int columnWidth = (area.Width - gap) / 2;
            double[][] heights = [[0.42, 0.30], [0.30, 0.22, 0.24]];
            for (int column = 0; column < 2; column++)
            {
                float y = area.Y;
                float x = area.X + column * (columnWidth + gap);
                foreach (double fraction in heights[column])
                {
                    float h = (float)(area.Height * fraction);
                    canvas.FillRoundRect(x, y, columnWidth, h, radius, alpha, r, g, b);
                    y += h + gap;
                }
            }

            return;
        }

        foreach (RectInt32 slot in DeskOSBoardLayout.Compute(area, layout, gap))
        {
            canvas.FillRoundRect(slot.X, slot.Y, slot.Width, slot.Height, radius, alpha, r, g, b);
        }
    }

    private static void DrawWidthGlyph(PixelCanvas canvas, RectInt32 tile, int percent, float s, bool current, bool hovered)
    {
        int insetX = (int)Math.Round(10 * s);
        int insetY = (int)Math.Round(8 * s);
        var screen = new RectInt32(tile.X + insetX, tile.Y + insetY, tile.Width - insetX * 2, tile.Height - insetY * 2);
        canvas.StrokeRoundRect(screen.X, screen.Y, screen.Width, screen.Height, 3 * s, Math.Max(1f, s), hovered || current ? 0.75f : 0.45f, 255, 255, 255);
        float inner = 2.5f * s;
        float boardWidth = (screen.Width - inner * 2) * percent / 100f;
        (byte r, byte g, byte b) = current ? (AccentR, AccentG, AccentB) : ((byte)255, (byte)255, (byte)255);
        canvas.FillRoundRect(
            screen.X + screen.Width - inner - boardWidth,
            screen.Y + inner,
            boardWidth,
            screen.Height - inner * 2,
            2 * s,
            current ? 0.95f : hovered ? 0.85f : 0.55f,
            r, g, b);
    }

    /// <summary>A tiny premultiplied-BGRA canvas with anti-aliased rounded rectangles.</summary>
    private sealed class PixelCanvas(int width, int height)
    {
        public int Width { get; } = Math.Max(1, width);

        public int Height { get; } = Math.Max(1, height);

        public uint[] Pixels { get; } = new uint[Math.Max(1, width) * Math.Max(1, height)];

        public void FillRoundRect(float x, float y, float w, float h, float radius, float alpha, byte r, byte g, byte b) =>
            Draw(x, y, w, h, radius, 0, alpha, r, g, b);

        public void StrokeRoundRect(float x, float y, float w, float h, float radius, float thickness, float alpha, byte r, byte g, byte b) =>
            Draw(x, y, w, h, radius, Math.Max(0.5f, thickness), alpha, r, g, b);

        private void Draw(float x, float y, float w, float h, float radius, float stroke, float alpha, byte r, byte g, byte b)
        {
            if (w <= 0 || h <= 0 || alpha <= 0)
            {
                return;
            }

            radius = Math.Min(radius, Math.Min(w, h) / 2f);
            int x0 = Math.Max(0, (int)MathF.Floor(x));
            int y0 = Math.Max(0, (int)MathF.Floor(y));
            int x1 = Math.Min(Width, (int)MathF.Ceiling(x + w));
            int y1 = Math.Min(Height, (int)MathF.Ceiling(y + h));
            for (int py = y0; py < y1; py++)
            {
                for (int px = x0; px < x1; px++)
                {
                    float d = RoundedRectDistance(px + 0.5f - x, py + 0.5f - y, w, h, radius);
                    float coverage = Math.Clamp(0.5f - d, 0f, 1f);
                    if (stroke > 0)
                    {
                        coverage *= Math.Clamp(d + stroke + 0.5f, 0f, 1f);
                    }

                    if (coverage <= 0f)
                    {
                        continue;
                    }

                    Blend(ref Pixels[py * Width + px], alpha * coverage, r, g, b);
                }
            }
        }

        private static void Blend(ref uint dst, float a, byte r, byte g, byte b)
        {
            a = Math.Clamp(a, 0f, 1f);
            float keep = 1f - a;
            float da = (dst >> 24) & 0xFF;
            float dr = (dst >> 16) & 0xFF;
            float dg = (dst >> 8) & 0xFF;
            float db = dst & 0xFF;
            uint oa = (uint)Math.Clamp(a * 255f + da * keep + 0.5f, 0f, 255f);
            uint or = (uint)Math.Clamp(r * a + dr * keep + 0.5f, 0f, 255f);
            uint og = (uint)Math.Clamp(g * a + dg * keep + 0.5f, 0f, 255f);
            uint ob = (uint)Math.Clamp(b * a + db * keep + 0.5f, 0f, 255f);
            dst = (oa << 24) | (or << 16) | (og << 8) | ob;
        }
    }

    private static void RenderLayeredBuffer(IntPtr hwnd, RectInt32 bounds, uint[] source)
    {
        int width = bounds.Width;
        RenderLayered(hwnd, bounds, (x, y, _, _) => source[y * width + x]);
    }
}
