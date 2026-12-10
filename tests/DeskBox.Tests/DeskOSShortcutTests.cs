using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>DeskOS 2.1: the shortcut layout, command bar prefixes, and the audit fixes.</summary>
public sealed class DeskOSShortcutTests
{
    private static string T(string key) => key;

    [Fact]
    public void Migration_MovesOldDefaults()
    {
        var settings = new AppSettings();
        settings.Search.SearchHotkeyActivationKind = HotkeyActivationKind.Chord;
        settings.Search.SearchHotkeyModifiers = (int)HotkeyModifierKeys.Alt;
        settings.Search.SearchHotkeyKey = 0x44;
        settings.Core.GlobalHotkeyActivationKind = HotkeyActivationKind.Chord;
        settings.Core.GlobalHotkeyModifiers = (int)HotkeyModifierKeys.None;
        settings.Core.GlobalHotkeyKey = 0x76;

        DeskOSShortcutMigration.Result result = DeskOSShortcutMigration.Apply(settings);

        Assert.True(result.SearchMoved);
        Assert.True(result.WidgetsMoved);
        Assert.Equal(HotkeyActivationKind.DoubleControl, settings.Search.SearchHotkeyActivationKind);
        Assert.Equal((int)HotkeyModifierKeys.Control, settings.Search.SearchHotkeyModifiers);
        Assert.Equal(HotkeyActivationKind.Chord, settings.Core.GlobalHotkeyActivationKind);
        Assert.Equal((int)HotkeyModifierKeys.Alt, settings.Core.GlobalHotkeyModifiers);
        Assert.Equal(0x57, settings.Core.GlobalHotkeyKey);
    }

    [Fact]
    public void Migration_LeavesShortcutsTheUserPicked()
    {
        var settings = new AppSettings();
        settings.Search.SearchHotkeyActivationKind = HotkeyActivationKind.Chord;
        settings.Search.SearchHotkeyModifiers = (int)HotkeyModifierKeys.Alt;
        settings.Search.SearchHotkeyKey = 0x20; // Alt+Space
        settings.Core.GlobalHotkeyActivationKind = HotkeyActivationKind.DoubleControl;
        settings.Core.GlobalHotkeyModifiers = (int)HotkeyModifierKeys.Control;
        settings.Core.GlobalHotkeyKey = 0;

        DeskOSShortcutMigration.Result result = DeskOSShortcutMigration.Apply(settings);

        Assert.False(result.Changed);
        Assert.Equal(0x20, settings.Search.SearchHotkeyKey);
        Assert.Equal(HotkeyActivationKind.DoubleControl, settings.Core.GlobalHotkeyActivationKind);
    }

    [Fact]
    public void Migration_DoesNotTakeDoubleCtrlFromTheWidgetsHotkey()
    {
        var settings = new AppSettings();
        settings.Search.SearchHotkeyActivationKind = HotkeyActivationKind.Chord;
        settings.Search.SearchHotkeyModifiers = (int)HotkeyModifierKeys.Alt;
        settings.Search.SearchHotkeyKey = 0x44;
        settings.Core.GlobalHotkeyEnabled = true;
        settings.Core.GlobalHotkeyActivationKind = HotkeyActivationKind.DoubleControl;

        Assert.False(DeskOSShortcutMigration.Apply(settings).SearchMoved);
        Assert.Equal(HotkeyActivationKind.Chord, settings.Search.SearchHotkeyActivationKind);
    }

    [Theory]
    [InlineData("@work", "Commands", "work", SearchQuerySyntaxParser.DeskOSSpacesFilter)]
    [InlineData("@", "Commands", "", SearchQuerySyntaxParser.DeskOSSpacesFilter)]
    [InlineData("#weather", "Widgets", "weather", SearchQuerySyntaxParser.DeskOSWidgetsFilter)]
    [InlineData("# ", "Widgets", "", SearchQuerySyntaxParser.DeskOSWidgetsFilter)]
    [InlineData(",theme", "Settings", "theme", null)]
    public void Parser_ReadsDeskOSPrefixes(string query, string scope, string effective, string? filter)
    {
        ParsedSearchQuery parsed = SearchQuerySyntaxParser.Parse(query);

        Assert.Equal(scope, parsed.Scope.ToString());
        Assert.Equal(effective, parsed.EffectiveQuery);
        Assert.Equal(filter, parsed.DeskOSFilter);
    }

    [Fact]
    public void Parser_LeavesOrdinaryQueriesAlone()
    {
        ParsedSearchQuery parsed = SearchQuerySyntaxParser.Parse("weather");

        Assert.Equal(SearchInlineScope.None, parsed.Scope);
        Assert.Null(parsed.DeskOSFilter);
    }

    [Fact]
    public void Widgets_ScopeKeepsDeskOSAddCommands()
    {
        var add = new SearchResultItem { Kind = SearchResultKind.Action, Title = "x", ActionId = "deskos:add-widget:feature:Weather" };
        var other = new SearchResultItem { Kind = SearchResultKind.Action, Title = "x", ActionId = "toggle-theme" };

        Assert.True(SearchQuerySyntaxParser.MatchesScope(add, SearchInlineScope.Widgets));
        Assert.False(SearchQuerySyntaxParser.MatchesScope(other, SearchInlineScope.Widgets));
    }

    [Fact]
    public void Catalog_SpacesListsOnlySpaceCommands_OpenFirst()
    {
        var sources = new DeskOSCommandCatalog.Sources(
            [new DeskOSCommandCatalog.Project("ace", @"C:\dev\ace", true)],
            [],
            DevKitInstalled: false,
            CommandsFolder: @"C:\c",
            Spaces: [new DeskOSCommandCatalog.SpaceEntry("Work", @"C:\s\work.json", "2 apps")],
            SpacesFolder: @"C:\s");

        List<DeskOSCommandCatalog.Command> spaces = DeskOSCommandCatalog.BuildSpaces(sources, T);

        Assert.All(spaces, command => Assert.True(DeskOSCommandCatalog.IsSpaceCommand(command)));
        Assert.Equal("deskos:space:" + @"C:\s\work.json", spaces[0].ActionId);
        Assert.DoesNotContain(spaces, command => command.ActionId.StartsWith("deskos:code:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("save Work", true, "Work")]
    [InlineData("new ace ai", true, "ace ai")]
    [InlineData("save ", false, "")]
    [InlineData("work", false, "")]
    public void Catalog_ParsesShortSpaceSave(string body, bool ok, string name)
    {
        Assert.Equal(ok, DeskOSCommandCatalog.TryParseSpaceShortSave(body, out string parsed));
        Assert.Equal(name, parsed);
    }

    [Fact]
    public void Catalog_WidgetsStartWithTheDrawer_ThenOneAddPerWidget()
    {
        List<DeskOSCommandCatalog.Command> commands = DeskOSCommandCatalog.BuildWidgets(
            [new DeskOSCommandCatalog.WidgetEntry("feature:Weather", "Weather", "Now", "", "forecast")],
            T);

        Assert.Equal("deskos:drawer", commands[0].ActionId);
        Assert.Equal("deskos:add-widget:feature:Weather", commands[1].ActionId);
        Assert.True(DeskOSCommandCatalog.TryParseActionId(commands[1].ActionId, out string kind, out string argument));
        Assert.Equal(DeskOSCommandCatalog.KindAddWidget, kind);
        Assert.Equal("feature:Weather", argument);
        Assert.Single(DeskOSCommandCatalog.Match(commands, "forecast"));
    }

    [Fact]
    public void GitHub_FailureKeepsTheLastResultAsStale()
    {
        var last = new DeskOSDevStatus.GitHubStatus("me/repo", 3, null, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        var fresh = new DeskOSDevStatus.GitHubStatus("me/repo", 1, null);

        DeskOSDevStatus.GitHubStatus? kept = DeskOSDevStatus.MergeGitHub(last, null, failed: true);

        Assert.NotNull(kept);
        Assert.True(kept!.Stale);
        Assert.Equal(3, kept.OpenPullRequests);
        Assert.Same(fresh, DeskOSDevStatus.MergeGitHub(last, fresh, failed: false));
        Assert.Null(DeskOSDevStatus.MergeGitHub(null, null, failed: true));
        Assert.Null(DeskOSDevStatus.MergeGitHub(last, null, failed: false));
    }

    [Fact]
    public void Space_KeepsAumidAndHideOthers()
    {
        var app = new DeskOSSpace.App(
            "Terminal", "WindowsTerminal", @"C:\Program Files\WindowsApps\Term_1\WindowsTerminal.exe", null, null, null,
            new DeskOSSpace.Zone(0, 0, 1, 1), null, false, "Microsoft.WindowsTerminal_8wekyb3d8bbwe!App");
        var space = new DeskOSSpace.Space("x", null, [app], [], new DeskOSSpace.Board(["feature:Todo"], null, HideOthers: false));

        string json = DeskOSSpace.ToJson(space);
        DeskOSSpace.Space back = DeskOSSpace.FromJson(json, "x");

        Assert.Contains("\"hideOtherWidgets\": false", json, StringComparison.Ordinal);
        Assert.Equal("Microsoft.WindowsTerminal_8wekyb3d8bbwe!App", back.Apps[0].Aumid);
        Assert.False(back.Board!.HideOthers);
        Assert.True(DeskOSSpace.FromJson("""{ "board": { "widgets": [] } }""", "y").Board!.HideOthers);
    }

    [Fact]
    public void Space_StartsStoreAppsByAumidWhenThereIsNoAlias()
    {
        var app = new DeskOSSpace.App(
            "WhatsApp", "WhatsApp", @"C:\Program Files\WindowsApps\Pkg_1.0\deskos-no-such-alias.exe", null, null, null,
            new DeskOSSpace.Zone(0, 0, 1, 1), null, false, "5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App");

        Assert.Equal(("explorer.exe", @"shell:AppsFolder\5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App"), DeskOSSpace.LaunchFor(app, null));
        Assert.Null(DeskOSSpace.AppsFolderLaunch("bad id"));
    }
}
