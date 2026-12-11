using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>The DeskOS status bar's parsers: git, GitHub, dev servers and Claude Code transcripts.</summary>
public sealed class DeskOSDevStatusTests
{
    [Fact]
    public void ParseGitStatus_ReadsBranchAheadBehindAndChanges()
    {
        DeskOSDevStatus.GitStatus? git = DeskOSDevStatus.ParseGitStatus(
            "# branch.oid 1234567890abcdef\r\n# branch.head main\r\n# branch.upstream origin/main\r\n# branch.ab +2 -1\r\n" +
            "1 .M N... 100644 100644 100644 abc abc src/a.ts\r\n? new.txt\r\n");

        Assert.Equal(new DeskOSDevStatus.GitStatus("main", 2, 1, 2), git);
    }

    [Fact]
    public void ParseGitStatus_ShowsTheCommitWhenDetached()
    {
        Assert.Equal("1234567", DeskOSDevStatus.ParseGitStatus("# branch.oid 1234567890\n# branch.head (detached)\n")!.Branch);
        Assert.Null(DeskOSDevStatus.ParseGitStatus("  "));
    }

    [Theory]
    [InlineData("https://github.com/JacksonBryantFGCU/DeskOS.git", "JacksonBryantFGCU/DeskOS")]
    [InlineData("git@github.com:owner/repo.git\n", "owner/repo")]
    [InlineData("https://github.com/owner/repo", "owner/repo")]
    [InlineData("https://gitlab.com/owner/repo.git", null)]
    public void ParseGitHubRemote_FindsOwnerAndRepo(string url, string? expected)
    {
        Assert.Equal(expected, DeskOSDevStatus.ParseGitHubRemote(url));
    }

    [Fact]
    public void GitHubJson_IsParsed()
    {
        Assert.Equal(2, DeskOSDevStatus.ParsePullRequestCount("""[{"number":1},{"number":2}]"""));
        Assert.Equal(0, DeskOSDevStatus.ParsePullRequestCount("not json"));

        DeskOSDevStatus.CiRun? run = DeskOSDevStatus.ParseLatestRun(
            """[{"status":"completed","conclusion":"failure","workflowName":"CI","url":"https://x"}]""");
        Assert.Equal(new DeskOSDevStatus.CiRun("completed", "failure", "CI", "https://x"), run);
        Assert.Equal("failed", DeskOSDevStatus.CiSymbol(run));
        Assert.Equal("passed", DeskOSDevStatus.CiSymbol(run! with { Conclusion = "success" }));
        Assert.Equal("running", DeskOSDevStatus.CiSymbol(run with { Status = "in_progress", Conclusion = null }));
        Assert.Null(DeskOSDevStatus.ParseLatestRun("[]"));
    }

    [Fact]
    public void FilterDevServers_KeepsDevToolsOnHighPorts_OncePerPort()
    {
        List<DeskOSDevStatus.DevServer> servers = DeskOSDevStatus.FilterDevServers(
        [
            (5173, 10, "node"),
            (5173, 10, "node"),
            (3001, 11, "node"),
            (135, 900, "svchost"),
            (7680, 901, "svchost"),
            (80, 12, "node"),
            (5432, 13, "com.docker.backend"),
        ]);

        Assert.Equal([3001, 5173, 5432], servers.Select(s => s.Port));
        Assert.Equal("docker", servers[2].Process);
    }

    private static string Assistant(string stop, int input, int cacheRead, string cwd = @"C:\\dev\\ace-ai") =>
        "{\"type\":\"assistant\",\"cwd\":\"" + cwd + "\",\"message\":{\"model\":\"claude-opus-5-5\",\"stop_reason\":\"" + stop +
        "\",\"usage\":{\"input_tokens\":" + input + ",\"cache_read_input_tokens\":" + cacheRead + ",\"cache_creation_input_tokens\":0,\"output_tokens\":5}}}";

    [Fact]
    public void ClaudeTranscript_ReadyAfterEndTurn_WithModelAndContext()
    {
        DateTime now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        string[] lines =
        [
            """{"type":"user","cwd":"C:\\dev\\ace-ai","message":{"role":"user","content":"hi"}}""",
            Assistant("end_turn", 4, 86000),
            """{"type":"cost-state","totalCostUSD":1.2}""",
        ];

        DeskOSDevStatus.ClaudeSession? session = DeskOSDevStatus.ParseClaudeTranscriptTail(lines, now.AddMinutes(-1), now);

        Assert.NotNull(session);
        Assert.Equal(DeskOSDevStatus.ClaudeState.Ready, session.State);
        Assert.Equal("ace-ai", session.Project);
        Assert.Equal(@"C:\dev\ace-ai", session.Folder);
        Assert.Equal("Opus 5.5", session.Model);
        Assert.Equal(86004, session.ContextTokens);
    }

    [Fact]
    public void ClaudeTranscript_WorkingWhileWritingOrMidTurn()
    {
        DateTime now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(
            DeskOSDevStatus.ClaudeState.Working,
            DeskOSDevStatus.ParseClaudeTranscriptTail([Assistant("end_turn", 1, 1)], now.AddSeconds(-2), now)!.State);

        // A prompt with no reply yet, or a tool still running.
        string[] midTurn = [Assistant("end_turn", 1, 1), """{"type":"user","cwd":"C:\\dev\\x","message":{"content":"next"}}"""];
        Assert.Equal(DeskOSDevStatus.ClaudeState.Working, DeskOSDevStatus.ParseClaudeTranscriptTail(midTurn, now.AddMinutes(-2), now)!.State);
        Assert.Equal(DeskOSDevStatus.ClaudeState.Working, DeskOSDevStatus.ParseClaudeTranscriptTail([Assistant("tool_use", 1, 1)], now.AddMinutes(-1), now)!.State);

        // Long abandoned: not working any more.
        Assert.Equal(DeskOSDevStatus.ClaudeState.Ready, DeskOSDevStatus.ParseClaudeTranscriptTail(midTurn, now.AddHours(-1), now)!.State);
        Assert.Null(DeskOSDevStatus.ParseClaudeTranscriptTail(["""{"type":"cost-state"}"""], now, now));
    }

    [Theory]
    [InlineData("claude-opus-5-5", "Opus 5.5")]
    [InlineData("claude-sonnet-4-5-20250929", "Sonnet 4.5")]
    [InlineData("claude-haiku-5", "Haiku 5")]
    [InlineData("gpt-4", "gpt-4")]
    public void ShortModel_IsReadable(string model, string expected)
    {
        Assert.Equal(expected, DeskOSDevStatus.ShortModel(model));
    }

    [Theory]
    [InlineData(950, "950")]
    [InlineData(87450, "87k")]
    [InlineData(1260000, "1.3M")]
    public void FormatTokens_IsCompact(int tokens, string expected)
    {
        Assert.Equal(expected, DeskOSDevStatus.FormatTokens(tokens));
    }

    [Theory]
    [InlineData("App.tsx - ace-ai - Visual Studio Code - Insiders", "ace-ai")]
    [InlineData("PowerShell: C:\\Users\\jackb\\Documents\\portfolio", "portfolio")]
    [InlineData("Inbox - Outlook", null)]
    public void ProjectFromTitle_FindsTheProject(string title, string? expected)
    {
        var projects = new List<(string, string)> { ("ace-ai", @"C:\dev\ace-ai"), ("portfolio", @"C:\dev\portfolio") };
        Assert.Equal(expected, DeskOSDevStatus.ProjectFromTitle(title, projects)?.Name);
    }
}
