using DeskBox.Platform;

namespace DeskBox.Tests;

/// <summary>DeskOS: the raised board takes a light or dark panel from the app under it.</summary>
public sealed class DeskOSAppTintTests
{
    [Fact]
    public void DarkApp_GetsDarkSolidPanelAndStrongScrim()
    {
        DeskOSAppTint tint = DeskOSAppTint.FromSample(30, 30, 30, accent: null);

        Assert.False(tint.IsLight);
        Assert.True(tint.PanelR < 60 && tint.PanelG < 60 && tint.PanelB < 60);
        Assert.True(tint.PanelAlpha >= 0.9f);
        Assert.True(tint.ScrimAlpha > 0.3f);
    }

    [Fact]
    public void LightApp_GetsLightSolidPanelAndSofterScrim()
    {
        DeskOSAppTint tint = DeskOSAppTint.FromSample(250, 250, 250, accent: null);

        Assert.True(tint.IsLight);
        Assert.True(tint.PanelR > 220 && tint.PanelG > 220 && tint.PanelB > 220);
        Assert.True(tint.ScrimAlpha < 0.3f);
    }

    [Fact]
    public void TitleBarAccent_BecomesTheBorder()
    {
        DeskOSAppTint tint = DeskOSAppTint.FromSample(250, 250, 250, accent: (24, 90, 189));

        Assert.Equal((byte)24, tint.BorderR);
        Assert.Equal((byte)90, tint.BorderG);
        Assert.Equal((byte)189, tint.BorderB);
    }
}
