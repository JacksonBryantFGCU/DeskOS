using DeskBox.Views;

namespace DeskBox.Tests;

/// <summary>DeskOS: the widget drawer's search matches every word, in any order.</summary>
public sealed class DeskOSWidgetDrawerTests
{
    private static readonly DeskOSWidgetDrawerWindow.DrawerEntry[] Catalog =
    [
        new("feature:Weather", "Weather", "Now and the next few hours", "", "Weather Now and the next few hours Weather", null, null),
        new("template:code-desk", "Code", "Projects and git repos", "", "Code Projects and git repos code-desk", null, "code-desk"),
        new("template:pomodoro", "Pomodoro", "Focus timer", "", "Pomodoro Focus timer pomodoro", null, "pomodoro"),
    ];

    [Fact]
    public void EmptyQuery_ListsEverything()
    {
        Assert.Equal(3, DeskOSWidgetDrawerWindow.FilterCatalog(Catalog, "  ").Count());
    }

    [Fact]
    public void Query_MatchesNameAndDescription_CaseInsensitive()
    {
        Assert.Equal("Code", Assert.Single(DeskOSWidgetDrawerWindow.FilterCatalog(Catalog, "GIT")).Name);
        Assert.Equal("Pomodoro", Assert.Single(DeskOSWidgetDrawerWindow.FilterCatalog(Catalog, "timer focus")).Name);
    }

    [Fact]
    public void UnknownWidget_HasNoMatches_SoTheDrawerOffersToCreateIt()
    {
        Assert.Empty(DeskOSWidgetDrawerWindow.FilterCatalog(Catalog, "stock ticker"));
    }
}
