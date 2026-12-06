using DeskBox.Services;
using Windows.Graphics;

namespace DeskBox.Tests;

/// <summary>DeskOS: board layouts split the panel into columns and rows that fill it exactly.</summary>
public sealed class DeskOSBoardLayoutTests
{
    private static readonly RectInt32 Area = new(1000, 20, 600, 1000);

    [Fact]
    public void OneAndTwo_GivesFullColumnLeftAndTwoStackedRight()
    {
        RectInt32[] slots = DeskOSBoardLayout.Compute(Area, "1|2", gap: 10);

        Assert.Equal(3, slots.Length);
        Assert.Equal(new RectInt32(1000, 20, 295, 1000), slots[0]);
        Assert.Equal(new RectInt32(1305, 20, 295, 495), slots[1]);
        Assert.Equal(new RectInt32(1305, 525, 295, 495), slots[2]);
    }

    [Fact]
    public void Slots_FillTheAreaExactly_WithoutOverlap()
    {
        foreach (int count in Enumerable.Range(1, DeskOSBoardLayout.MaxFillWidgets))
        {
            foreach (string spec in DeskOSBoardLayout.Candidates(count))
            {
                RectInt32[] slots = DeskOSBoardLayout.Compute(Area, spec, gap: 12);
                Assert.Equal(count, slots.Length);
                Assert.Equal(Area.X + Area.Width, slots.Max(slot => slot.X + slot.Width));
                Assert.Equal(Area.Y + Area.Height, slots.Max(slot => slot.Y + slot.Height));
                Assert.Equal(Area.X, slots.Min(slot => slot.X));
                Assert.Equal(Area.Y, slots.Min(slot => slot.Y));
                for (int a = 0; a < slots.Length; a++)
                {
                    for (int b = a + 1; b < slots.Length; b++)
                    {
                        bool apart = slots[a].X + slots[a].Width <= slots[b].X || slots[b].X + slots[b].Width <= slots[a].X ||
                                     slots[a].Y + slots[a].Height <= slots[b].Y || slots[b].Y + slots[b].Height <= slots[a].Y;
                        Assert.True(apart, $"{spec}: slot {a} overlaps slot {b}");
                    }
                }
            }
        }
    }

    [Fact]
    public void Weight_MakesColumnWider()
    {
        RectInt32[] slots = DeskOSBoardLayout.Compute(Area, "1@2|2", gap: 0);

        Assert.Equal(400, slots[0].Width);
        Assert.Equal(200, slots[1].Width);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("natural", false)]
    [InlineData("0|2", false)]
    [InlineData("1|x", false)]
    [InlineData("1|1|1|1|1", false)]
    [InlineData("2|2", true)]
    [InlineData(" 1 | 3 ", true)]
    [InlineData("1@1.5|2", true)]
    public void Parse_AcceptsOnlyValidSpecs(string spec, bool valid)
    {
        Assert.Equal(valid, DeskOSBoardLayout.TryParse(spec, out _));
    }

    [Fact]
    public void Resolve_KeepsPreferredWhenItFits()
    {
        SizeInt32[] mins = [new(100, 100), new(100, 100), new(100, 100)];

        Assert.Equal("2|1", DeskOSBoardLayout.Resolve("2|1", Area, 10, mins));
    }

    [Fact]
    public void Resolve_IgnoresPreferredForAnotherCount()
    {
        SizeInt32[] mins = [new(100, 100), new(100, 100), new(100, 100)];

        Assert.Equal("1|2", DeskOSBoardLayout.Resolve("2|2", Area, 10, mins));
    }

    [Fact]
    public void Resolve_FallsBackToALayoutWhereMinimumsFit()
    {
        // A widget that needs 450px of width cannot share a row of two 295px columns.
        SizeInt32[] mins = [new(450, 100), new(100, 100), new(100, 100)];

        Assert.Equal("3", DeskOSBoardLayout.Resolve("1|2", Area, 10, mins));
    }

    [Fact]
    public void Resolve_UsesNaturalWhenNothingFits()
    {
        SizeInt32[] mins = [new(700, 100)];

        Assert.Equal(DeskOSBoardLayout.Natural, DeskOSBoardLayout.Resolve(null, Area, 10, mins));
    }
}
