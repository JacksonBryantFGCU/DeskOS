using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>DeskOS 2.4: the dev server supervisor's pure parts and the Claude Code commands.</summary>
public sealed class DeskOSDevServerTests
{
    private static string T(string key) => key;

    private static Func<string, string?> Files(Dictionary<string, string> files) =>
        path => files.TryGetValue(path, out string? text) ? text : null;

    [Fact]
    public void Specs_FindDevScripts_EvenWhenVsCodeTasksStartThem()
    {
        var files = new Dictionary<string, string>
        {
            [@"C:\dev\ace\.vscode\tasks.json"] = """{ "runOptions": { "runOn": "folderOpen" } }""",
            [@"C:\dev\ace\frontend\package.json"] = """{ "scripts": { "dev": "vite" } }""",
            [@"C:\dev\ace\backend\package.json"] = """{ "scripts": { "dev": "tsx watch src" } }""",
        };

        List<DeskOSDevServers.Spec> specs = DeskOSDevServers.SpecsFor(@"C:\dev\ace\", null, files.ContainsKey, Files(files));

        Assert.Equal(["frontend", "backend"], specs.Select(s => s.Name));
        Assert.All(specs, s => Assert.Equal("ace", s.Project));
        Assert.Equal(@"C:\dev\ace\frontend", specs[0].Folder);
        Assert.Equal("npm run dev", specs[0].Command);
        Assert.Empty(DeskOSSpace.DetectCommands(files.ContainsKey, Files(files), @"C:\dev\ace"));
    }

    [Fact]
    public void Specs_UseASpacesCommands_AndKeepNamesUnique()
    {
        List<DeskOSDevServers.Spec> specs = DeskOSDevServers.SpecsFor(
            @"C:\dev\site",
            [new DeskOSSpace.Command(null, "npm run dev"), new DeskOSSpace.Command(null, "npm run storybook"), new DeskOSSpace.Command("api", " dotnet watch ")],
            _ => false,
            _ => null);

        Assert.Equal(["dev", "dev2", "api"], specs.Select(s => s.Name));
        Assert.Equal(@"C:\dev\site\api", specs[2].Folder);
        Assert.Equal("dotnet watch", specs[2].Command);
        Assert.NotEqual(specs[0].Key, specs[1].Key);
    }

    [Fact]
    public void Clean_DropsColoursAndRedraws()
    {
        Assert.Equal("  VITE v5.0  ready", DeskOSDevServers.Clean("\u001b[32m  VITE v5.0 \u001b[39m ready"));
        Assert.Equal("done", DeskOSDevServers.Clean("building...\rdone"));
    }

    [Fact]
    public void FindUrl_ReadsTheLocalAddress()
    {
        Assert.Equal("http://localhost:5173", DeskOSDevServers.FindUrl(["", "  ➜  Local:   http://localhost:5173/", "  ➜  Network: use --host"]));
        Assert.Equal("http://127.0.0.1:3000", DeskOSDevServers.FindUrl(["ready - started server on http://127.0.0.1:3000."]));
        Assert.Null(DeskOSDevServers.FindUrl(["compiling", "https://example.com/docs"]));
    }

    [Fact]
    public void ExplainExit_PrefersTheErrorLine()
    {
        Assert.Equal(
            "Error: listen EADDRINUSE: address already in use :::5173",
            DeskOSDevServers.ExplainExit(["starting", "Error: listen EADDRINUSE: address already in use :::5173", "    at Server.listen", ""]));
        Assert.Equal("bye", DeskOSDevServers.ExplainExit(["hello", "bye", " "]));
        Assert.Null(DeskOSDevServers.ExplainExit([]));
    }

    [Fact]
    public void LogBuffer_KeepsTheLastLines()
    {
        var log = new DeskOSDevServers.LogBuffer(3);
        foreach (string line in new[] { "1", "2", "3", "4", "5" })
        {
            log.Add(line);
        }

        Assert.Equal(["3", "4", "5"], log.Snapshot());
    }

    [Fact]
    public void Catalog_OffersClaudeAndStart_OrStopWhenRunning()
    {
        var project = new DeskOSCommandCatalog.Project("ace", @"C:\dev\ace", HasGit: true, HasDevServers: true);
        var idle = new DeskOSCommandCatalog.Sources([project], [], false, @"C:\c");
        var running = idle with { RunningServers = [@"C:\dev\ace\"] };

        List<string> idleIds = DeskOSCommandCatalog.Build(idle, T).Select(c => c.ActionId).ToList();
        List<string> runningIds = DeskOSCommandCatalog.Build(running, T).Select(c => c.ActionId).ToList();

        Assert.Contains(@"deskos:claude:C:\dev\ace", idleIds);
        Assert.DoesNotContain(idleIds, id => id.StartsWith("deskos:claude-continue", StringComparison.Ordinal));
        Assert.Contains(@"deskos:servers-start:C:\dev\ace", idleIds);
        Assert.DoesNotContain(@"deskos:servers-stop:C:\dev\ace", idleIds);
        Assert.Contains(@"deskos:servers-stop:C:\dev\ace", runningIds);
        Assert.Contains(@"deskos:servers-restart:C:\dev\ace", runningIds);
        Assert.Contains(@"deskos:servers-log:C:\dev\ace", runningIds);
        Assert.DoesNotContain(@"deskos:servers-start:C:\dev\ace", runningIds);
    }

    [Fact]
    public void ClaudeTask_IsAddedOnce_AndKeepsOtherTasks()
    {
        const string devKit = """
            {
              "version": "2.0.0",
              "tasks": [
                { "label": "Dev server", "type": "shell", "command": "npm run dev", "runOptions": { "runOn": "folderOpen" } }
              ]
            }
            """;

        string? added = DeskOSClaudeProject.AddClaudeTask(devKit);

        Assert.NotNull(added);
        Assert.True(DeskOSClaudeProject.HasClaudeTask(added));
        Assert.Contains("claude --dangerously-skip-permissions", added, StringComparison.Ordinal);
        Assert.Contains("npm run dev", added, StringComparison.Ordinal);
        Assert.True(DeskOSClaudeProject.HasDevServerTask(added));
        Assert.False(DeskOSClaudeProject.HasClaudeTask(devKit));
        Assert.Null(DeskOSClaudeProject.AddClaudeTask("{ }"));
    }

    [Fact]
    public void ClaudeTask_NewFileAndEmptyArrayAreValidJson()
    {
        static void AssertJson(string jsonc)
        {
            using var document = System.Text.Json.JsonDocument.Parse(jsonc, new System.Text.Json.JsonDocumentOptions
            {
                CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                AllowTrailingCommas = false,
            });
            Assert.Equal("Claude", document.RootElement.GetProperty("tasks")[0].GetProperty("label").GetString());
        }

        AssertJson(DeskOSClaudeProject.NewTasksJson());
        AssertJson(DeskOSClaudeProject.AddClaudeTask("""{ "version": "2.0.0", "tasks": [ ] }""")!);
        AssertJson(DeskOSClaudeProject.AddClaudeTask("""{ "version": "2.0.0", "tasks": [ { "label": "x", "command": "y" } ] }""")!);
    }

    [Theory]
    [InlineData("claude new my-app", true, "my-app")]
    [InlineData("new project Shop Front", true, "Shop-Front")]
    [InlineData("claude new  ", false, "")]
    [InlineData("claude ace-ai", false, "")]
    [InlineData("claude new ../evil", true, "evil")]
    public void NewProject_ParsesASafeName(string query, bool ok, string name)
    {
        Assert.Equal(ok, DeskOSClaudeProject.TryParseNewProject(query, out string parsed));
        Assert.Equal(name, parsed);
    }

    [Fact]
    public void Catalog_HasANewProjectClaudeCommand()
    {
        DeskOSCommandCatalog.Command command = DeskOSCommandCatalog.NewClaudeProjectCommand("my-app", T);

        Assert.Equal("deskos:claude-new:my-app", command.ActionId);
        Assert.Equal(5173, DeskOSDevServers.PortOf("http://localhost:5173"));
        Assert.Equal(0, DeskOSDevServers.PortOf(null));
    }

    [Fact]
    public void Space_ServersInTerminalRoundTrips()
    {
        var space = new DeskOSSpace.Space("x", @"C:\dev\x", [], [new DeskOSSpace.Command(null, "npm run dev")], null, ServersInTerminal: true);

        string json = DeskOSSpace.ToJson(space);

        Assert.Contains("\"servers\": \"terminal\"", json, StringComparison.Ordinal);
        Assert.True(DeskOSSpace.FromJson(json, "x").ServersInTerminal);
        Assert.False(DeskOSSpace.FromJson("""{ "name": "y" }""", "y").ServersInTerminal);
    }

    [Fact]
    public void Island_CrashCardOffersRestartAndLog()
    {
        var spec = new DeskOSDevServers.Spec("ace", @"C:\dev\ace", "frontend", @"C:\dev\ace\frontend", "npm run dev");
        var info = new DeskOSDevServers.Info(spec, DeskOSDevServers.State.Crashed, null, null, "Error: boom", @"C:\logs\ace-frontend.log", DateTime.UtcNow);

        DeskOSIsland.Card card = DeskOSIsland.ServerCrashCard(info);

        Assert.Equal(DeskOSIsland.Tone.Danger, card.Tone);
        Assert.Equal("Error: boom", card.Detail);
        Assert.Equal(DeskOSIsland.ActionKind.RestartServers, card.Actions[0].Kind);
        Assert.Equal(@"C:\dev\ace", card.Actions[0].Argument);
        Assert.Equal(@"C:\logs\ace-frontend.log", card.Actions[1].Argument);
        Assert.Equal("ace-frontend.log", DeskOSDevServers.LogFileName(spec));
    }
}
