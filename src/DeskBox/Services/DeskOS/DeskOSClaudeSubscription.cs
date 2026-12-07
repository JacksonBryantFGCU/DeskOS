using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace DeskBox.Services;

/// <summary>
/// "Claude (your subscription)" AI provider. Instead of an API key, requests are answered by the
/// Claude Code CLI (<c>claude -p</c>), which signs in with your Claude Pro or Max plan.
///
/// The provider's endpoint is a placeholder loopback URL. <see cref="Handler"/> sits in front of the
/// AI HttpClient and answers requests to that URL itself, in the OpenAI chat-completions format the
/// rest of the AI code already speaks (streaming and non-streaming). Nothing listens on a port.
///
/// Claude Code runs with no tools, no MCP servers, no settings files and no session history, in an
/// empty folder, so it behaves like a plain chat model. ANTHROPIC_API_KEY is removed from its
/// environment so it always uses the subscription login.
/// </summary>
internal static class DeskOSClaudeSubscription
{
    public const string ProviderId = "claude-subscription";
    public const string Endpoint = "http://127.0.0.1:9/deskos-claude-subscription/v1/chat/completions";
    public const string DefaultModel = "sonnet";
    public static readonly string[] Models = ["sonnet", "opus", "haiku"];

    private const string PathMarker = "/deskos-claude-subscription/";
    private const string DefaultSystemPrompt = "You are a helpful assistant.";
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(10);

    public static bool IsProvider(string? providerId) =>
        string.Equals(providerId, ProviderId, StringComparison.OrdinalIgnoreCase);

    public static bool IsBridgeUri(Uri? uri) =>
        uri is not null && uri.IsLoopback && uri.AbsolutePath.StartsWith(PathMarker, StringComparison.OrdinalIgnoreCase);

    /// <summary>Wraps an HttpClient handler so requests to the provider's endpoint go to Claude Code.</summary>
    public sealed class Handler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!IsBridgeUri(request.RequestUri))
            {
                return base.SendAsync(request, cancellationToken);
            }

            return HandleAsync(request, cancellationToken);
        }
    }

    // ------------------------------------------------------------------ request handling

    internal sealed record ChatRequest(string Model, bool Stream, string SystemPrompt, string Prompt, bool HasTools);

    private static async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get && path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
        {
            return JsonResponse(HttpStatusCode.OK, BuildModelsJson());
        }

        if (request.Method != HttpMethod.Post || request.Content is null)
        {
            return ErrorResponse(HttpStatusCode.NotFound, "Not found");
        }

        string body = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        ChatRequest chat;
        try
        {
            chat = ParseChatRequest(body);
        }
        catch (JsonException ex)
        {
            return ErrorResponse(HttpStatusCode.BadRequest, "Invalid request: " + ex.Message);
        }

        if (chat.HasTools)
        {
            // The callers fall back to their text protocol when tools are refused with 501.
            return ErrorResponse(HttpStatusCode.NotImplemented, "tools are not supported by the Claude subscription provider");
        }

        string? claude = FindClaude();
        if (claude is null)
        {
            return ErrorResponse(HttpStatusCode.BadGateway,
                "Claude Code was not found. Install it from https://claude.com/claude-code, run 'claude' once and sign in with your Claude account.");
        }

        if (chat.Stream)
        {
            var channel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
            // Closing the response (for example when Studio's Stop is pressed) stops Claude Code too.
            var streamCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ChannelReadStream(channel.Reader, () => TryCancel(streamCts))),
                RequestMessage = request,
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            _ = Task.Run(() => StreamAsync(claude, chat, channel.Writer, streamCts.Token), CancellationToken.None);
            return response;
        }

        RunOutcome outcome = await RunClaudeAsync(claude, chat, onText: null, cancellationToken).ConfigureAwait(false);
        if (outcome.Error is not null)
        {
            return ErrorResponse(HttpStatusCode.BadGateway, outcome.Error);
        }

        return JsonResponse(HttpStatusCode.OK, BuildCompletionJson(chat.Model, outcome.Text, outcome.InputTokens, outcome.OutputTokens));
    }

    private static async Task StreamAsync(string claude, ChatRequest chat, ChannelWriter<byte[]> writer, CancellationToken cancellationToken)
    {
        string id = "chatcmpl-deskos-" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            RunOutcome outcome = await RunClaudeAsync(
                claude,
                chat,
                text => writer.TryWrite(SseData(BuildChunkJson(id, chat.Model, text, finishReason: null))),
                cancellationToken).ConfigureAwait(false);

            if (outcome.Error is not null)
            {
                // Mid-stream errors are reported in the OpenAI error shape, which the parser surfaces.
                writer.TryWrite(SseData(BuildErrorJson(outcome.Error)));
            }
            else
            {
                if (!outcome.StreamedAnyText && outcome.Text.Length > 0)
                {
                    writer.TryWrite(SseData(BuildChunkJson(id, chat.Model, outcome.Text, finishReason: null)));
                }

                writer.TryWrite(SseData(BuildChunkJson(id, chat.Model, null, finishReason: "stop")));
                writer.TryWrite(SseData(BuildUsageChunkJson(id, chat.Model, outcome.InputTokens, outcome.OutputTokens)));
            }

            writer.TryWrite(Encoding.UTF8.GetBytes("data: [DONE]\n\n"));
        }
        catch (Exception ex)
        {
            writer.TryWrite(SseData(BuildErrorJson(ex.Message)));
        }
        finally
        {
            writer.TryComplete();
        }
    }

    // ------------------------------------------------------------------ running Claude Code

    private sealed record RunOutcome(string Text, string? Error, int InputTokens, int OutputTokens, bool StreamedAnyText);

    private static async Task<RunOutcome> RunClaudeAsync(string claude, ChatRequest chat, Action<string>? onText, CancellationToken cancellationToken)
    {
        string workDir = Path.Combine(Path.GetTempPath(), "DeskOS-claude");
        Directory.CreateDirectory(workDir);
        // The system prompt goes through a file (it can be longer than a command line allows). Files are
        // named by a hash of their text, so each distinct prompt is written once and reused.
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(chat.SystemPrompt)))[..16];
        string systemFile = Path.Combine(workDir, $"system-{hash}.txt");
        if (!File.Exists(systemFile))
        {
            try
            {
                await File.WriteAllTextAsync(systemFile, chat.SystemPrompt, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            }
            catch (IOException) when (File.Exists(systemFile))
            {
                // Another request wrote the same prompt at the same time.
            }
        }

        var info = new ProcessStartInfo(claude)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workDir,
        };
        foreach (string arg in BuildArguments(chat.Model, systemFile))
        {
            info.ArgumentList.Add(arg);
        }

        // Always use the Claude subscription login, never an API key from the environment.
        info.Environment.Remove("ANTHROPIC_API_KEY");
        info.Environment.Remove("ANTHROPIC_AUTH_TOKEN");
        info.Environment.Remove("CLAUDECODE");

        var text = new StringBuilder();
        string? resultText = null;
        string? error = null;
        int inputTokens = 0;
        int outputTokens = 0;
        bool streamed = false;
        var stopwatch = Stopwatch.StartNew();

        {
            using Process process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Claude Code");
            using CancellationTokenRegistration registration = cancellationToken.Register(() => TryKill(process));
            using var timeout = new CancellationTokenSource(RunTimeout);
            using CancellationTokenRegistration timeoutRegistration = timeout.Token.Register(() => TryKill(process));

            Task<string> stderrTask = process.StandardError.ReadToEndAsync();
            await using (var stdin = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)))
            {
                await stdin.WriteAsync(chat.Prompt).ConfigureAwait(false);
            }

            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                StreamLine parsed = ParseStreamLine(line);
                if (parsed.TextDelta is { Length: > 0 } delta)
                {
                    text.Append(delta);
                    streamed = true;
                    onText?.Invoke(delta);
                }

                if (parsed.IsResult)
                {
                    resultText = parsed.ResultText;
                    inputTokens = parsed.InputTokens;
                    outputTokens = parsed.OutputTokens;
                    if (parsed.IsError)
                    {
                        error = string.IsNullOrWhiteSpace(parsed.ResultText) ? "Claude Code returned an error" : parsed.ResultText;
                    }
                }
            }

            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested)
            {
                error = "Claude Code took longer than 10 minutes and was stopped.";
            }
            else if (error is null && process.ExitCode != 0)
            {
                error = DescribeFailure(stderr, resultText);
            }
        }

        string finalText = text.Length > 0 ? text.ToString() : resultText ?? string.Empty;
        App.Log($"[DeskOS.Claude] model={chat.Model} stream={chat.Stream} ms={stopwatch.ElapsedMilliseconds} out={outputTokens} error={(error is null ? "none" : error.Length > 120 ? error[..120] : error)}");
        return new RunOutcome(finalText, error, inputTokens, outputTokens, streamed);
    }

    internal static List<string> BuildArguments(string model, string systemFile) =>
    [
        "-p",
        "--output-format", "stream-json",
        "--verbose",
        "--include-partial-messages",
        "--tools", "",
        "--strict-mcp-config",
        "--setting-sources", "",
        "--no-session-persistence",
        "--system-prompt-file", systemFile,
        "--model", string.IsNullOrWhiteSpace(model) ? DefaultModel : model,
    ];

    private static string DescribeFailure(string stderr, string? resultText)
    {
        string detail = (stderr + "\n" + resultText).Trim();
        if (detail.Contains("login", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("401", StringComparison.Ordinal))
        {
            return "Claude Code isn't signed in. Open a terminal, run 'claude' and sign in with your Claude account.";
        }

        if (detail.Length == 0)
        {
            return "Claude Code exited with an error.";
        }

        return detail.Length > 400 ? detail[..400] : detail;
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    internal static string? FindClaude()
    {
        string? onPath = DeskOSCommandRunner.FindOnPath("claude.exe") ?? DeskOSCommandRunner.FindOnPath("claude.cmd");
        if (onPath is not null)
        {
            return onPath;
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        foreach (string candidate in new[]
                 {
                     Path.Combine(home, ".local", "bin", "claude.exe"),
                     Path.Combine(appData, "npm", "claude.cmd"),
                 })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ parsing (unit tested)

    /// <summary>Turns an OpenAI chat-completions request into a system prompt and one prompt for Claude Code.</summary>
    internal static ChatRequest ParseChatRequest(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        string model = root.TryGetProperty("model", out JsonElement m) && m.ValueKind == JsonValueKind.String
            ? m.GetString() ?? DefaultModel
            : DefaultModel;
        bool stream = root.TryGetProperty("stream", out JsonElement s) && s.ValueKind == JsonValueKind.True;
        bool hasTools = root.TryGetProperty("tools", out JsonElement t) && t.ValueKind == JsonValueKind.Array && t.GetArrayLength() > 0;

        var system = new StringBuilder();
        var turns = new List<(string Role, string Text)>();
        if (root.TryGetProperty("messages", out JsonElement messages) && messages.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement message in messages.EnumerateArray())
            {
                string role = message.TryGetProperty("role", out JsonElement r) ? r.GetString() ?? "user" : "user";
                string content = message.TryGetProperty("content", out JsonElement c) ? ContentText(c) : string.Empty;
                if (role is "system" or "developer")
                {
                    if (system.Length > 0)
                    {
                        system.Append("\n\n");
                    }

                    system.Append(content);
                }
                else if (content.Length > 0)
                {
                    turns.Add((role == "assistant" ? "assistant" : "user", content));
                }
            }
        }

        return new ChatRequest(
            model,
            stream,
            system.Length > 0 ? system.ToString() : DefaultSystemPrompt,
            BuildPrompt(turns),
            hasTools);
    }

    private static string ContentText(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? string.Empty;
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (JsonElement part in content.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object &&
                part.TryGetProperty("type", out JsonElement type) && type.GetString() == "text" &&
                part.TryGetProperty("text", out JsonElement text))
            {
                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }

                sb.Append(text.GetString());
            }
        }

        return sb.ToString();
    }

    /// <summary>One user message is sent as is; a longer conversation is sent as a transcript.</summary>
    internal static string BuildPrompt(IReadOnlyList<(string Role, string Text)> turns)
    {
        if (turns.Count == 0)
        {
            return string.Empty;
        }

        if (turns.Count == 1 && turns[0].Role == "user")
        {
            return turns[0].Text;
        }

        var sb = new StringBuilder();
        sb.Append("Here is the conversation so far. Reply as the assistant to the last user message, following the system instructions.\n\n");
        foreach ((string role, string text) in turns)
        {
            sb.Append(role == "assistant" ? "<assistant>\n" : "<user>\n");
            sb.Append(text);
            sb.Append(role == "assistant" ? "\n</assistant>\n\n" : "\n</user>\n\n");
        }

        return sb.ToString();
    }

    internal readonly record struct StreamLine(string? TextDelta, bool IsResult, bool IsError, string? ResultText, int InputTokens, int OutputTokens);

    /// <summary>Reads one line of <c>claude -p --output-format stream-json</c> output.</summary>
    internal static StreamLine ParseStreamLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line[0] != '{')
        {
            return default;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            string? type = root.TryGetProperty("type", out JsonElement t) ? t.GetString() : null;
            if (type == "stream_event" &&
                root.TryGetProperty("event", out JsonElement ev) &&
                ev.TryGetProperty("type", out JsonElement evType) && evType.GetString() == "content_block_delta" &&
                ev.TryGetProperty("delta", out JsonElement delta) &&
                delta.TryGetProperty("type", out JsonElement deltaType) && deltaType.GetString() == "text_delta" &&
                delta.TryGetProperty("text", out JsonElement deltaText))
            {
                return new StreamLine(deltaText.GetString(), false, false, null, 0, 0);
            }

            if (type == "result")
            {
                bool isError = root.TryGetProperty("is_error", out JsonElement e) && e.ValueKind == JsonValueKind.True;
                string? result = root.TryGetProperty("result", out JsonElement r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                int input = 0;
                int output = 0;
                if (root.TryGetProperty("usage", out JsonElement usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    input = ReadInt(usage, "input_tokens") + ReadInt(usage, "cache_creation_input_tokens") + ReadInt(usage, "cache_read_input_tokens");
                    output = ReadInt(usage, "output_tokens");
                }

                return new StreamLine(null, true, isError, result, input, output);
            }
        }
        catch (JsonException)
        {
        }

        return default;
    }

    private static int ReadInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : 0;

    // ------------------------------------------------------------------ OpenAI-shaped responses

    private static byte[] Json(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }

        return buffer.ToArray();
    }

    internal static byte[] BuildCompletionJson(string model, string content, int inputTokens, int outputTokens) => Json(w =>
    {
        w.WriteStartObject();
        w.WriteString("id", "chatcmpl-deskos-" + Guid.NewGuid().ToString("N")[..12]);
        w.WriteString("object", "chat.completion");
        w.WriteString("model", model);
        w.WriteStartArray("choices");
        w.WriteStartObject();
        w.WriteNumber("index", 0);
        w.WriteStartObject("message");
        w.WriteString("role", "assistant");
        w.WriteString("content", content);
        w.WriteEndObject();
        w.WriteString("finish_reason", "stop");
        w.WriteEndObject();
        w.WriteEndArray();
        WriteUsage(w, inputTokens, outputTokens);
        w.WriteEndObject();
    });

    internal static byte[] BuildChunkJson(string id, string model, string? content, string? finishReason) => Json(w =>
    {
        w.WriteStartObject();
        w.WriteString("id", id);
        w.WriteString("object", "chat.completion.chunk");
        w.WriteString("model", model);
        w.WriteStartArray("choices");
        w.WriteStartObject();
        w.WriteNumber("index", 0);
        w.WriteStartObject("delta");
        if (content is not null)
        {
            w.WriteString("content", content);
        }

        w.WriteEndObject();
        if (finishReason is null)
        {
            w.WriteNull("finish_reason");
        }
        else
        {
            w.WriteString("finish_reason", finishReason);
        }

        w.WriteEndObject();
        w.WriteEndArray();
        w.WriteEndObject();
    });

    private static byte[] BuildUsageChunkJson(string id, string model, int inputTokens, int outputTokens) => Json(w =>
    {
        w.WriteStartObject();
        w.WriteString("id", id);
        w.WriteString("object", "chat.completion.chunk");
        w.WriteString("model", model);
        w.WriteStartArray("choices");
        w.WriteEndArray();
        WriteUsage(w, inputTokens, outputTokens);
        w.WriteEndObject();
    });

    private static void WriteUsage(Utf8JsonWriter w, int inputTokens, int outputTokens)
    {
        w.WriteStartObject("usage");
        w.WriteNumber("prompt_tokens", inputTokens);
        w.WriteNumber("completion_tokens", outputTokens);
        w.WriteNumber("total_tokens", inputTokens + outputTokens);
        w.WriteEndObject();
    }

    internal static byte[] BuildErrorJson(string message) => Json(w =>
    {
        w.WriteStartObject();
        w.WriteStartObject("error");
        w.WriteString("message", message);
        w.WriteString("type", "claude_subscription_error");
        w.WriteEndObject();
        w.WriteEndObject();
    });

    private static byte[] BuildModelsJson() => Json(w =>
    {
        w.WriteStartObject();
        w.WriteString("object", "list");
        w.WriteStartArray("data");
        foreach (string model in Models)
        {
            w.WriteStartObject();
            w.WriteString("id", model);
            w.WriteString("object", "model");
            w.WriteString("owned_by", "anthropic");
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    });

    private static byte[] SseData(byte[] json)
    {
        byte[] prefix = "data: "u8.ToArray();
        var line = new byte[prefix.Length + json.Length + 2];
        prefix.CopyTo(line, 0);
        json.CopyTo(line, prefix.Length);
        line[^2] = (byte)'\n';
        line[^1] = (byte)'\n';
        return line;
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, byte[] json)
    {
        var content = new ByteArrayContent(json);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return new HttpResponseMessage(status) { Content = content };
    }

    private static HttpResponseMessage ErrorResponse(HttpStatusCode status, string message) =>
        JsonResponse(status, BuildErrorJson(message));

    /// <summary>A read-only stream fed by a channel of byte chunks, for the streaming response body.</summary>
    private sealed class ChannelReadStream(ChannelReader<byte[]> reader, Action onDispose) : Stream
    {
        private int _disposed;

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                onDispose();
            }

            base.Dispose(disposing);
        }

        private byte[]? _current;
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            while (_current is null || _offset >= _current.Length)
            {
                if (!await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return 0;
                }

                if (reader.TryRead(out byte[]? next))
                {
                    _current = next;
                    _offset = 0;
                }
            }

            int n = Math.Min(destination.Length, _current.Length - _offset);
            _current.AsSpan(_offset, n).CopyTo(destination.Span);
            _offset += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
