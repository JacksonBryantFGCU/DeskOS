using DeskBox.Services;
using Windows.Graphics;

namespace DeskBox.Tests;

/// <summary>DeskOS: new widgets fill free, right-aligned columns instead of stacking.</summary>
public sealed class DeskOSLayoutTests
{
    private static readonly RectInt32 WorkArea = new(0, 0, 1920, 1080);

    [Fact]
    public void EmptyDesktop_PlacesTopRight()
    {
        RectInt32? slot = WidgetManager.FindDeskOSColumnSlot(300, 400, WorkArea, [], gap: 12, edgeMargin: 24, topMargin: 24);

        Assert.Equal(new RectInt32(1920 - 24 - 300, 24, 300, 400), slot);
    }

    [Fact]
    public void OccupiedTopRight_PlacesBelowWithGap()
    {
        RectInt32 existing = new(1920 - 24 - 300, 24, 300, 400);

        RectInt32? slot = WidgetManager.FindDeskOSColumnSlot(300, 400, WorkArea, [existing], gap: 12, edgeMargin: 24, topMargin: 24);

        Assert.Equal(new RectInt32(existing.X, existing.Y + existing.Height + 12, 300, 400), slot);
    }

    [Fact]
    public void FullColumn_MovesToNextColumnLeft_WithoutOverlap()
    {
        RectInt32 a = new(1920 - 24 - 300, 24, 300, 500);
        RectInt32 b = new(1920 - 24 - 300, 24 + 500 + 12, 300, 500);

        RectInt32? slot = WidgetManager.FindDeskOSColumnSlot(300, 400, WorkArea, [a, b], gap: 12, edgeMargin: 24, topMargin: 24);

        Assert.NotNull(slot);
        Assert.Equal(a.X - 12 - 300, slot!.Value.X);
        Assert.Equal(24, slot.Value.Y);
    }

    [Fact]
    public void NoRoom_ReturnsNull()
    {
        RectInt32 wall = new(0, 0, 1920, 1080);

        Assert.Null(WidgetManager.FindDeskOSColumnSlot(300, 400, WorkArea, [wall], gap: 12, edgeMargin: 24, topMargin: 24));
    }
}
