using System.Text;
using System.Text.Json;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>The "Claude (your subscription)" provider: OpenAI requests in, Claude Code CLI output back.</summary>
public sealed class DeskOSClaudeSubscriptionTests
{
    [Fact]
    public void ParseChatRequest_SplitsSystemPrompt_AndSendsASingleUserMessageAsIs()
    {
        DeskOSClaudeSubscription.ChatRequest chat = DeskOSClaudeSubscription.ParseChatRequest(
            """{"model":"opus","stream":true,"messages":[{"role":"system","content":"Be brief."},{"role":"user","content":"Hello"}]}""");

        Assert.Equal("opus", chat.Model);
        Assert.True(chat.Stream);
        Assert.Equal("Be brief.", chat.SystemPrompt);
        Assert.Equal("Hello", chat.Prompt);
        Assert.False(chat.HasTools);
    }

    [Fact]
    public void ParseChatRequest_TurnsAConversationIntoATranscript_AndReadsTextParts()
    {
        DeskOSClaudeSubscription.ChatRequest chat = DeskOSClaudeSubscription.ParseChatRequest(
            """
            {"messages":[
              {"role":"user","content":[{"type":"text","text":"Make a clock"},{"type":"image_url","image_url":{"url":"x"}}]},
              {"role":"assistant","content":"Done"},
              {"role":"user","content":"Make it blue"}]}
            """);

        Assert.Equal(DeskOSClaudeSubscription.DefaultModel, chat.Model);
        Assert.False(chat.Stream);
        Assert.Contains("<user>\nMake a clock\n</user>", chat.Prompt, StringComparison.Ordinal);
        Assert.Contains("<assistant>\nDone\n</assistant>", chat.Prompt, StringComparison.Ordinal);
        Assert.EndsWith("<user>\nMake it blue\n</user>\n\n", chat.Prompt, StringComparison.Ordinal);
        Assert.Equal("You are a helpful assistant.", chat.SystemPrompt);
    }

    [Fact]
    public void ParseChatRequest_FlagsNativeTools()
    {
        Assert.True(DeskOSClaudeSubscription.ParseChatRequest(
            """{"messages":[{"role":"user","content":"x"}],"tools":[{"type":"function"}]}""").HasTools);
    }

    [Fact]
    public void ParseStreamLine_ReadsTextDeltasAndTheResult()
    {
        var delta = DeskOSClaudeSubscription.ParseStreamLine(
            """{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hi"}}}""");
        Assert.Equal("Hi", delta.TextDelta);
        Assert.False(delta.IsResult);

        var result = DeskOSClaudeSubscription.ParseStreamLine(
            """{"type":"result","is_error":false,"result":"Hi there","usage":{"input_tokens":2,"cache_read_input_tokens":10,"output_tokens":5}}""");
        Assert.True(result.IsResult);
        Assert.False(result.IsError);
        Assert.Equal("Hi there", result.ResultText);
        Assert.Equal(12, result.InputTokens);
        Assert.Equal(5, result.OutputTokens);

        Assert.Null(DeskOSClaudeSubscription.ParseStreamLine("not json").TextDelta);
        Assert.Null(DeskOSClaudeSubscription.ParseStreamLine("""{"type":"system","subtype":"init"}""").TextDelta);
    }

    [Fact]
    public void BuildCompletionJson_IsOpenAIShaped()
    {
        byte[] json = DeskOSClaudeSubscription.BuildCompletionJson("sonnet", "Hello", 3, 4);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement choice = doc.RootElement.GetProperty("choices")[0];

        Assert.Equal("Hello", choice.GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("stop", choice.GetProperty("finish_reason").GetString());
        Assert.Equal(7, doc.RootElement.GetProperty("usage").GetProperty("total_tokens").GetInt32());
    }

    [Fact]
    public void BuildArguments_DisablesToolsSettingsAndSessions()
    {
        List<string> args = DeskOSClaudeSubscription.BuildArguments("haiku", @"C:\t\sys.txt");

        Assert.Contains("-p", args);
        Assert.Equal("", args[args.IndexOf("--tools") + 1]);
        Assert.Equal("", args[args.IndexOf("--setting-sources") + 1]);
        Assert.Contains("--no-session-persistence", args);
        Assert.Contains("--strict-mcp-config", args);
        Assert.Equal("haiku", args[args.IndexOf("--model") + 1]);
    }

    [Fact]
    public void IsBridgeUri_MatchesOnlyTheProviderEndpoint()
    {
        Assert.True(DeskOSClaudeSubscription.IsBridgeUri(new Uri(DeskOSClaudeSubscription.Endpoint)));
        Assert.False(DeskOSClaudeSubscription.IsBridgeUri(new Uri("http://127.0.0.1:11434/v1/chat/completions")));
        Assert.False(DeskOSClaudeSubscription.IsBridgeUri(new Uri("https://example.com/deskos-claude-subscription/v1/chat/completions")));
    }

    [Fact]
    public void Provider_IsListed_WithoutAnApiKey()
    {
        CustomWidgetAiProviderPreset preset = Assert.Single(
            AiProviderCatalog.SupportedProviders,
            p => p.Id == DeskOSClaudeSubscription.ProviderId);

        Assert.False(preset.RequiresApiKey);
        Assert.Equal(DeskOSClaudeSubscription.Endpoint, preset.DefaultEndpoint);
    }

    [Fact]
    public async Task Handler_RefusesNativeToolsWith501_SoCallersFallBack()
    {
        using var client = new HttpClient(new DeskOSClaudeSubscription.Handler(new ThrowingHandler()));
        using var content = new StringContent(
            """{"messages":[{"role":"user","content":"x"}],"tools":[{"type":"function"}]}""",
            Encoding.UTF8,
            "application/json");

        using HttpResponseMessage response = await client.PostAsync(DeskOSClaudeSubscription.Endpoint, content);

        Assert.Equal(System.Net.HttpStatusCode.NotImplemented, response.StatusCode);
        Assert.Contains("tools", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Handler_PassesOtherRequestsThrough()
    {
        using var client = new HttpClient(new DeskOSClaudeSubscription.Handler(new ThrowingHandler()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAsync("https://example.com/v1/models"));
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("network");
    }
}
