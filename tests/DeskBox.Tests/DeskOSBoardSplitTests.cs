using DeskBox.Services;
using Windows.Graphics;

namespace DeskBox.Tests;

/// <summary>Custom row heights and column widths on the DeskOS board, with snapping.</summary>
public sealed class DeskOSBoardSplitTests
{
    private static readonly RectInt32 Area = new(1000, 0, 800, 1000);

    [Fact]
    public void Compute_UsesSavedRowHeights_AndFallsBackToEqual()
    {
        RectInt32[] equal = DeskOSBoardLayout.Compute(Area, "2|2", 0);
        Assert.Equal(500, equal[0].Height);

        RectInt32[] custom = DeskOSBoardLayout.Compute(Area, "2|2", 0, [new[] { 0.3, 0.7 }, new[] { 0.5, 0.5 }]);
        Assert.Equal(300, custom[0].Height);
        Assert.Equal(700, custom[1].Height);
        Assert.Equal(300, custom[1].Y);
        Assert.Equal(500, custom[2].Height); // other column untouched

        RectInt32[] wrongShape = DeskOSBoardLayout.Compute(Area, "2|2", 0, [new[] { 1.0 }]);
        Assert.Equal(500, wrongShape[0].Height);
    }

    [Fact]
    public void MoveSplit_StaysExactlyWhereDropped_AwayFromSnapPoints()
    {
        double[] w = DeskOSBoardLayout.MoveSplit([0.5, 0.5], 0, edgePx: 410, usablePx: 1000, minBeforePx: 100, minAfterPx: 100, snapPx: 24);
        Assert.Equal(0.41, w[0], 3);
        Assert.Equal(0.59, w[1], 3);
    }

    [Theory]
    [InlineData(340, 1 / 3.0)]
    [InlineData(260, 0.25)]
    [InlineData(490, 0.5)]
    [InlineData(655, 2 / 3.0)]
    public void MoveSplit_SnapsToHalvesThirdsAndQuarters_WhenClose(double edge, double expected)
    {
        double[] w = DeskOSBoardLayout.MoveSplit([0.5, 0.5], 0, edge, 1000, 100, 100, 24);
        Assert.Equal(expected, w[0], 6);
    }

    [Fact]
    public void MoveSplit_KeepsNeighboursAtTheirMinimum_AndOnlyTouchesTwoRows()
    {
        double[] three = DeskOSBoardLayout.Equal(3);
        double[] w = DeskOSBoardLayout.MoveSplit(three, 1, edgePx: 990, usablePx: 900, minBeforePx: 100, minAfterPx: 150, snapPx: 0);
        Assert.Equal(1 / 3.0, w[0], 6);
        Assert.Equal(1.0 - 150 / 900.0, w[0] + w[1], 6);
        Assert.Equal(1.0, w.Sum(), 6);
    }

    [Fact]
    public void Locate_WalksDownEachColumnThenTheNext()
    {
        Assert.True(DeskOSBoardLayout.TryParse("1|3", out DeskOSBoardLayout.Column[] columns));
        Assert.Equal((0, 0), DeskOSBoardLayout.Locate(columns, 0));
        Assert.Equal((1, 0), DeskOSBoardLayout.Locate(columns, 1));
        Assert.Equal((1, 2), DeskOSBoardLayout.Locate(columns, 3));
        Assert.Equal((-1, -1), DeskOSBoardLayout.Locate(columns, 4));
    }

    [Fact]
    public void WithColumnWeights_WritesASpecThatParsesBack()
    {
        Assert.True(DeskOSBoardLayout.TryParse("2|2", out DeskOSBoardLayout.Column[] columns));
        string spec = DeskOSBoardLayout.WithColumnWeights(columns, [0.6, 0.4]);
        Assert.Equal("2@1.2|2@0.8", spec);
        Assert.Equal(4, DeskOSBoardLayout.CountOf(spec));
        Assert.Equal("2|2", DeskOSBoardLayout.WithColumnWeights(columns, [0.5, 0.5]));
    }
}
