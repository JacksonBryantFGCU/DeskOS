using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>DeskOS Spaces: the file format, geometry, window matching and save-query parsing.</summary>
public sealed class DeskOSSpaceTests
{
    private static DeskOSSpace.App App(string process, string? path = null, string? title = null, bool maximized = false) =>
        new(process, process, path, null, null, title, new DeskOSSpace.Zone(0, 0, 0.5, 1), new DeskOSSpace.Box(0, 0, 1920, 1080), maximized);

    [Fact]
    public void Json_RoundTrips()
    {
        var space = new DeskOSSpace.Space(
            "ace-ai",
            @"C:\dev\ace-ai",
            [App("Code - Insiders", @"C:\vs\Code - Insiders.exe"), App("msedge", @"C:\edge\msedge.exe", maximized: true)],
            [new DeskOSSpace.Command("frontend", "npm run dev")],
            new DeskOSSpace.Board(["custom:abc", "feature:Todo"], "1|2"));

        DeskOSSpace.Space back = DeskOSSpace.FromJson(DeskOSSpace.ToJson(space), "fallback");

        Assert.Equal("ace-ai", back.Name);
        Assert.Equal(@"C:\dev\ace-ai", back.Folder);
        Assert.Equal(2, back.Apps.Count);
        Assert.Equal("Code - Insiders", back.Apps[0].Process);
        Assert.True(back.Apps[1].Maximized);
        Assert.Equal(0.5, back.Apps[0].Zone.Width);
        Assert.Equal(new DeskOSSpace.Box(0, 0, 1920, 1080), back.Apps[0].Monitor);
        Assert.Equal("npm run dev", Assert.Single(back.Commands).Run);
        Assert.Equal("frontend", back.Commands[0].Dir);
        Assert.Equal(["custom:abc", "feature:Todo"], back.Board!.Widgets);
        Assert.Equal("1|2", back.Board.Layout);
    }

    [Fact]
    public void FromJson_IsForgivingAboutHandEditedFiles()
    {
        DeskOSSpace.Space space = DeskOSSpace.FromJson(
            """
            {
              // a comment
              "apps": [ { "process": "WindowsTerminal" }, { "name": "no process" } ],
              "commands": [ "npm run dev", { "run": "" } ],
            }
            """,
            "my-space");

        Assert.Equal("my-space", space.Name);
        DeskOSSpace.App app = Assert.Single(space.Apps);
        Assert.Equal(new DeskOSSpace.Zone(0, 0, 1, 1), app.Zone);
        Assert.Equal("npm run dev", Assert.Single(space.Commands).Run);
        Assert.Null(space.Board);
    }

    [Fact]
    public void Zones_ConvertBothWays()
    {
        var work = new DeskOSSpace.Box(0, 0, 1920, 1040);
        DeskOSSpace.Zone zone = DeskOSSpace.ToZone(new DeskOSSpace.Box(960, 0, 960, 520), work);

        Assert.Equal(new DeskOSSpace.Zone(0.5, 0, 0.5, 0.5), zone);
        Assert.Equal(new DeskOSSpace.Box(960, 0, 960, 520), DeskOSSpace.FromZone(zone, work));

        // The same zone on a second monitor to the left.
        Assert.Equal(new DeskOSSpace.Box(-1280, 0, 640, 500), DeskOSSpace.FromZone(zone, new DeskOSSpace.Box(-1920, 0, 1280, 1000)));
    }

    [Fact]
    public void ToZone_ClampsWindowsThatHangOffScreen()
    {
        DeskOSSpace.Zone zone = DeskOSSpace.ToZone(new DeskOSSpace.Box(-50, 900, 3000, 400), new DeskOSSpace.Box(0, 0, 1920, 1040));

        Assert.Equal(0, zone.X);
        Assert.True(zone.X + zone.Width <= 1);
        Assert.True(zone.Y + zone.Height <= 1.0001);
    }

    [Fact]
    public void MatchWindows_PrefersTheProjectsVsCodeWindow_AndUsesEachWindowOnce()
    {
        var apps = new[] { App("Code - Insiders"), App("msedge"), App("msedge") };
        var windows = new[]
        {
            new DeskOSSpace.WindowInfo(1, "Code - Insiders", "App.tsx - portfolio - Visual Studio Code - Insiders"),
            new DeskOSSpace.WindowInfo(2, "Code - Insiders", "index.ts - ace-ai - Visual Studio Code - Insiders"),
            new DeskOSSpace.WindowInfo(3, "msedge", "Docs - Microsoft Edge"),
        };

        Dictionary<int, IntPtr> matches = DeskOSSpace.MatchWindows(apps, windows, @"C:\dev\ace-ai");

        Assert.Equal((IntPtr)2, matches[0]);
        Assert.Equal((IntPtr)3, matches[1]);
        Assert.False(matches.ContainsKey(2));
    }

    [Fact]
    public void LaunchFor_OpensTheFolderInVsCode_AndExpandsFolderInCustomArgs()
    {
        Assert.Equal((@"C:\vs\Code.exe", @"""C:\my dev\ace-ai"""), DeskOSSpace.LaunchFor(App("Code", @"C:\vs\Code.exe"), @"C:\my dev\ace-ai"));

        var custom = App("WindowsTerminal") with { Launch = "wt", Args = "-d {folder}" };
        Assert.Equal(("wt", @"-d C:\dev\x"), DeskOSSpace.LaunchFor(custom, @"C:\dev\x"));

        Assert.Null(DeskOSSpace.LaunchFor(App("mystery"), null));
        Assert.Null(DeskOSSpace.LaunchFor(App("nothing", @"C:\Program Files\WindowsApps\Pkg_1.0\deskos-no-such-alias.exe"), null));
    }

    [Fact]
    public void GuessFolder_UsesTheSpaceNameOrAWindowTitle()
    {
        var projects = new List<(string, string)> { ("ace-ai", @"C:\dev\ace-ai"), ("portfolio", @"C:\dev\portfolio") };

        Assert.Equal(@"C:\dev\ace-ai", DeskOSSpace.GuessFolder("Ace AI", [], projects));
        Assert.Equal(@"C:\dev\portfolio", DeskOSSpace.GuessFolder("work", ["App.tsx - portfolio - Visual Studio Code"], projects));
        Assert.Null(DeskOSSpace.GuessFolder("work", ["Inbox - Outlook"], projects));
    }

    [Fact]
    public void DetectCommands_SkipsDevKitProjects_AndFindsDevScripts()
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\a\.vscode\tasks.json"] = """{ "runOptions": { "runOn": "folderOpen" } }""",
            [@"C:\a\package.json"] = """{ "scripts": { "dev": "vite" } }""",
            [@"C:\b\package.json"] = """{ "scripts": { "dev": "next dev" } }""",
            [@"C:\b\pnpm-lock.yaml"] = "",
            [@"C:\c\frontend\package.json"] = """{ "scripts": { "dev": "vite" } }""",
            [@"C:\c\backend\package.json"] = """{ "scripts": { "dev": "tsx watch" } }""",
        };
        string? Read(string path) => files.TryGetValue(path, out string? text) ? text : null;
        bool Exists(string path) => files.ContainsKey(path);

        Assert.Empty(DeskOSSpace.DetectCommands(Exists, Read, @"C:\a"));
        Assert.Equal("pnpm run dev", Assert.Single(DeskOSSpace.DetectCommands(Exists, Read, @"C:\b")).Run);
        Assert.Equal(["frontend", "backend"], DeskOSSpace.DetectCommands(Exists, Read, @"C:\c").Select(c => c.Dir));
    }

    [Theory]
    [InlineData("save space ace-ai", "ace-ai")]
    [InlineData("new space My Project", "My Project")]
    [InlineData("space save portfolio", "portfolio")]
    public void TryParseSaveQuery_ReadsTheName(string query, string name)
    {
        Assert.True(DeskOSSpace.TryParseSaveQuery(query, out string parsed));
        Assert.Equal(name, parsed);
    }

    [Theory]
    [InlineData("save space")]
    [InlineData("spaces")]
    [InlineData("open space ace")]
    public void TryParseSaveQuery_RejectsOtherText(string query)
    {
        Assert.False(DeskOSSpace.TryParseSaveQuery(query, out _));
    }

    [Theory]
    [InlineData("Ace AI!", "ace-ai")]
    [InlineData("  ", "space")]
    [InlineData("portfolio_v2", "portfolio-v2")]
    public void Slug_MakesSafeFileNames(string name, string slug)
    {
        Assert.Equal(slug, DeskOSSpace.Slug(name));
    }

    [Fact]
    public void Catalog_ListsSpaces_WithOpenAndEditCommands()
    {
        var sources = new DeskOSCommandCatalog.Sources(
            [],
            [],
            false,
            @"C:\cmds",
            [new DeskOSCommandCatalog.SpaceEntry("ace-ai", @"C:\spaces\ace-ai.json", "VS Code")],
            @"C:\spaces");
        List<DeskOSCommandCatalog.Command> commands = DeskOSCommandCatalog.Build(sources, key => key switch
        {
            "DeskOS.Space.Open" => "Open Space {0}",
            "DeskOS.Space.Edit" => "Edit Space {0}",
            _ => key,
        });

        Assert.Contains(commands, c => c.Title == "Open Space ace-ai" && c.ActionId == @"deskos:space:C:\spaces\ace-ai.json");
        Assert.Contains(commands, c => c.Title == "Edit Space ace-ai");
        Assert.Contains(DeskOSCommandCatalog.Match(commands, "open ace"), r => r.Command.Title == "Open Space ace-ai");
    }
}
