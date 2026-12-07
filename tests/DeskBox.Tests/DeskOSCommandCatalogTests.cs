using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>DeskOS command bar: building, matching and parsing commands for Alt+D.</summary>
public sealed class DeskOSCommandCatalogTests
{
    private static string T(string key) => key switch
    {
        "DeskOS.Cmd.Work" => "Work on {0}",
        "DeskOS.Cmd.Code" => "Open {0} in VS Code",
        "DeskOS.Cmd.Terminal" => "Open a terminal in {0}",
        "DeskOS.Cmd.Pull" => "Pull {0}",
        "DeskOS.Cmd.NewApp" => "Create {0} ({1})",
        "DeskOS.Cmd.AddWidgets" => "Add widgets",
        _ => key,
    };

    private static DeskOSCommandCatalog.Sources Sources(bool devKit = true) => new(
        [
            new DeskOSCommandCatalog.Project("ace-ai", @"C:\dev\ace-ai", HasGit: true),
            new DeskOSCommandCatalog.Project("portfolio", @"C:\dev\portfolio", HasGit: false),
        ],
        [
            new DeskOSCommandCatalog.Script(@"C:\cmds\deploy-site.ps1", new DeskOSCommandCatalog.ScriptHeader(null, null, false)),
        ],
        devKit,
        @"C:\cmds");

    [Fact]
    public void Build_AddsProjectCommands_AndPullOnlyForGitRepos()
    {
        List<DeskOSCommandCatalog.Command> commands = DeskOSCommandCatalog.Build(Sources(), T);

        Assert.Contains(commands, c => c.Title == "Work on ace-ai");
        Assert.Contains(commands, c => c.Title == "Open portfolio in VS Code");
        Assert.Contains(commands, c => c.Title == "Pull ace-ai");
        Assert.DoesNotContain(commands, c => c.Title == "Pull portfolio");
        Assert.Contains(commands, c => c.Title == "Deploy site" && c.ActionId == @"deskos:script:C:\cmds\deploy-site.ps1");
    }

    [Fact]
    public void Build_WithoutDevKit_HasNoWorkCommands()
    {
        Assert.DoesNotContain(DeskOSCommandCatalog.Build(Sources(devKit: false), T), c => c.Title.StartsWith("Work on", StringComparison.Ordinal));
    }

    [Fact]
    public void Match_RequiresEveryWord_AndRanksTitlePrefixFirst()
    {
        List<DeskOSCommandCatalog.Command> commands = DeskOSCommandCatalog.Build(Sources(), T);

        var pull = DeskOSCommandCatalog.Match(commands, "pull ace");
        Assert.Equal("Pull ace-ai", Assert.Single(pull).Command.Title);

        var work = DeskOSCommandCatalog.Match(commands, "work");
        Assert.Equal("Work on ace-ai", work[0].Command.Title);

        Assert.Empty(DeskOSCommandCatalog.Match(commands, "nothing here"));
    }

    [Fact]
    public void Match_EmptyQuery_ListsOnlyGeneralCommands()
    {
        List<DeskOSCommandCatalog.Command> commands = DeskOSCommandCatalog.Build(Sources(), T);
        var listed = DeskOSCommandCatalog.Match(commands, " ");

        Assert.Contains(listed, r => r.Command.Title == "Add widgets");
        Assert.Contains(listed, r => r.Command.Title == "Deploy site");
        Assert.DoesNotContain(listed, r => r.Command.Title.Contains("ace-ai", StringComparison.Ordinal));
    }

    [Fact]
    public void ActionIds_RoundTrip_EvenWithColonsInPaths()
    {
        string id = DeskOSCommandCatalog.ActionId(DeskOSCommandCatalog.KindCode, @"C:\dev\ace-ai");

        Assert.True(DeskOSCommandCatalog.TryParseActionId(id, out string kind, out string argument));
        Assert.Equal("code", kind);
        Assert.Equal(@"C:\dev\ace-ai", argument);
        Assert.False(DeskOSCommandCatalog.TryParseActionId("open-settings", out _, out _));
    }

    [Theory]
    [InlineData("# @title Deploy portfolio\n# @description Build and push\nnpm run build", "Deploy portfolio", "Build and push", false)]
    [InlineData("rem @title Clean temp\r\n:: @terminal\r\ndel /q %TEMP%\\*", "Clean temp", null, true)]
    [InlineData("Write-Host hi", null, null, false)]
    public void ParseScriptHeader_ReadsTitleDescriptionAndTerminal(string text, string? title, string? description, bool terminal)
    {
        DeskOSCommandCatalog.ScriptHeader header = DeskOSCommandCatalog.ParseScriptHeader(text);

        Assert.Equal(title, header.Title);
        Assert.Equal(description, header.Description);
        Assert.Equal(terminal, header.UseTerminal);
    }

    [Theory]
    [InlineData("new-app vite my-site", "vite", "my-site", false)]
    [InlineData("new app next My-Saas --supabase", "next", "my-saas", true)]
    [InlineData("newapp fullstack tool2", "fullstack", "tool2", false)]
    public void TryParseNewApp_AcceptsTemplateAndName(string query, string template, string name, bool supabase)
    {
        Assert.True(DeskOSCommandCatalog.TryParseNewApp(query, out string t, out string n, out bool s));
        Assert.Equal(template, t);
        Assert.Equal(name, n);
        Assert.Equal(supabase, s);
    }

    [Theory]
    [InlineData("new-app vite")]
    [InlineData("new-app angular my-site")]
    [InlineData("new-app vite my site")]
    [InlineData("new-app vite -bad")]
    public void TryParseNewApp_RejectsIncompleteOrUnknown(string query)
    {
        Assert.False(DeskOSCommandCatalog.TryParseNewApp(query, out _, out _, out _));
    }

    [Fact]
    public void SummarizeOutput_TakesTheLastLine_AndShortensIt()
    {
        Assert.Equal("Already up to date.", DeskOSCommandCatalog.SummarizeOutput("From github\n Already up to date.\r\n\n"));
        Assert.Null(DeskOSCommandCatalog.SummarizeOutput("  \n "));
        Assert.Equal(10, DeskOSCommandCatalog.SummarizeOutput(new string('x', 50), maxLength: 10)!.Length);
    }

    [Fact]
    public void Runner_QuotesForPowerShellSingleQuotes()
    {
        Assert.Equal("it''s", DeskOSCommandRunner.Quote("it's"));
    }
}
