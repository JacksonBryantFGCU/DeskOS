using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>"Your widgets": imported and Studio-built widgets stay available in the drawer.</summary>
public sealed class DeskOSWidgetLibraryTests
{
    [Theory]
    [InlineData("custom.open-loops", null, true)]
    [InlineData("custom.project-launcher", "community", true)]
    [InlineData("deskbox.code-desk", "official", false)]
    [InlineData("deskbox.loops", null, false)]
    [InlineData("custom.x", "official", false)]
    [InlineData("", null, false)]
    public void KeepsOnlyWidgetsThatDoNotShipWithDeskOS(string id, string? origin, bool keep) =>
        Assert.Equal(keep, DeskOSWidgetLibrary.ShouldKeep(id, origin));

    [Theory]
    [InlineData("custom.open-loops", "custom.open-loops.dbxwidget")]
    [InlineData("my widget/v2", "my-widget-v2.dbxwidget")]
    [InlineData("...", "widget.dbxwidget")]
    public void FileNamesAreSafe(string id, string file) => Assert.Equal(file, DeskOSWidgetLibrary.FileNameFor(id));

    [Fact]
    public void ReadsTheDrawerSummary()
    {
        DeskOSWidgetLibrary.Entry entry = DeskOSWidgetLibrary.ReadSummary(
            """{"id":"custom.open-loops","name":"Loops","description":"Your open loops","icon":"🔁"}""", @"C:\w\x.dbxwidget")!;
        Assert.Equal("Loops", entry.Name);
        Assert.Equal("Your open loops", entry.Description);
    }

    [Fact]
    public void PlaceholderNamesFallBackToTheId()
    {
        DeskOSWidgetLibrary.Entry entry = DeskOSWidgetLibrary.ReadSummary(
            """{"id":"custom.thing","name":"${$i18n.widgetName}","description":"${$i18n.widgetDescription}"}""", "x")!;
        Assert.Equal("custom.thing", entry.Name);
        Assert.Equal("", entry.Description);
    }
}
