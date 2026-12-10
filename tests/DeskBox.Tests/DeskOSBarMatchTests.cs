using DeskBox.Platform;

namespace DeskBox.Tests;

/// <summary>The status bar takes the color of the app right under it, and stays glass over the desktop.</summary>
public sealed class DeskOSBarMatchTests
{
    private static DeskOSBarMatch.Probe App(uint rgb) => new(true, rgb);

    private static readonly DeskOSBarMatch.Probe Desktop = new(false, null);

    [Fact]
    public void DesktopUnderTheBarStaysGlass()
    {
        var probes = Enumerable.Repeat(Desktop, 9).ToList();
        Assert.False(DeskOSBarMatch.Decide(probes).OverApp);
    }

    [Fact]
    public void DarkAppGivesItsColorAndLightText()
    {
        var probes = Enumerable.Repeat(App(0x1F1F1F), 8).Append(App(0x3C7DD9)).ToList();
        DeskOSBarMatch.Result result = DeskOSBarMatch.Decide(probes);
        Assert.True(result.OverApp);
        Assert.Equal(0x1F1F1Fu, result.Color);
        Assert.False(result.Light);
    }

    [Fact]
    public void LightAppAsksForDarkText()
    {
        var probes = Enumerable.Repeat(App(0xF3F3F3), 9).ToList();
        Assert.True(DeskOSBarMatch.Decide(probes).Light);
    }

    [Fact]
    public void AWindowUnderOnlyPartOfTheBarDoesNotRecolorIt()
    {
        var probes = Enumerable.Repeat(App(0xFFFFFF), 4).Concat(Enumerable.Repeat(Desktop, 5)).ToList();
        Assert.False(DeskOSBarMatch.Decide(probes).OverApp);
    }
}
