using System.Net;
using System.Text;
using System.Text.Json;
using NetIndex.Core.Abstractions;
using NetIndex.Testing.Common;
using Xunit;

namespace NetIndex.Providers.Ollama.Tests.Contract;

/// <summary>
/// Runs the shared tool-calling and system-prompt contract against <see cref="OllamaChatClient"/> over a fake
/// <c>/api/chat</c> that speaks Ollama's wire format.
/// </summary>
[Trait("Category", "ContractTest")]
[Trait("Category", "PipelineContract")]
public sealed class OllamaChatToolContractTests : ChatToolContractSuite, IDisposable
{
    private readonly List<HttpClient> _httpClients = [];
    private OllamaWireHandler? _handler;

    /// <inheritdoc />
    protected override string ProviderName => "Ollama";

    /// <inheritdoc />
    protected override string BuiltInSystemPrompt =>
        "You are a helpful assistant. Use the provided context to answer the user's question accurately. " +
        "If the answer is not contained in the context, say so.";

    /// <inheritdoc />
    protected override IReadOnlyList<WireRequest> Requests => _handler?.Requests ?? [];

    /// <inheritdoc />
    protected override IChatClient CreateClient(string? configuredSystemPrompt, params ScriptedReply[] replies)
    {
        _handler = new OllamaWireHandler(replies);
        var httpClient = new HttpClient(_handler) { BaseAddress = new Uri("http://localhost:11434") };
        _httpClients.Add(httpClient);
        return new OllamaChatClient(httpClient, "llama3.2", configuredSystemPrompt);
    }

    /// <summary>The ids Ollama does not issue are assigned per step, so they stay unique across a loop.</summary>
    [Fact]
    public async Task CompleteAsync_AssignsIdsPerStepAsync()
    {
        var tool = new ToolDefinition("search", "Searches.", Json("""{"type":"object"}"""));
        var client = CreateClient(
            null,
            ScriptedReply.Calls(new ScriptedToolCall("ignored", "search", "{}")),
            ScriptedReply.Calls(new ScriptedToolCall("ignored", "search", "{}"), new ScriptedToolCall("ignored", "search", "{}")));
        var request = new ChatTurnRequest("q") { Tools = [tool] };

        var first = await client.CompleteAsync(request);
        var second = await client.CompleteAsync(request with
        {
            Steps = [new ToolStep(first, [new ToolResult(first.ToolCalls[0].Id, "r")])],
        });

        Assert.Equal("call_1_1", first.ToolCalls[0].Id);
        Assert.Equal(["call_2_1", "call_2_2"], second.ToolCalls.Select(c => c.Id));
    }

    /// <summary>An Ollama error status maps as the streaming path maps it.</summary>
    [Fact]
    public async Task CompleteAsync_ServerError_ThrowsRetryableProviderExceptionAsync()
    {
        var handler = new StatusHandler(HttpStatusCode.InternalServerError, """{"error":"model crashed"}""");
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:11434") };
        await using var client = new OllamaChatClient(httpClient, "llama3.2");

        var ex = await Assert.ThrowsAsync<NetIndexProviderException>(() => client.CompleteAsync(new ChatTurnRequest("q")));

        Assert.True(ex.IsRetryable);
        Assert.Equal(500, ex.HttpStatusCode);
        Assert.Contains("model crashed", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>A model Ollama does not know is a non-retryable error.</summary>
    [Fact]
    public async Task CompleteAsync_NotFound_ThrowsNonRetryableProviderExceptionAsync()
    {
        var handler = new StatusHandler(HttpStatusCode.NotFound, """{"error":"model not found"}""");
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:11434") };
        await using var client = new OllamaChatClient(httpClient, "llama3.2");

        var ex = await Assert.ThrowsAsync<NetIndexProviderException>(() => client.CompleteAsync(new ChatTurnRequest("q")));

        Assert.False(ex.IsRetryable);
        Assert.Equal(404, ex.HttpStatusCode);
    }

    /// <summary>A body that is not JSON is a typed error.</summary>
    [Fact]
    public async Task CompleteAsync_InvalidBody_ThrowsInvalidResponseAsync()
    {
        var handler = new StatusHandler(HttpStatusCode.OK, "<html>proxy</html>");
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:11434") };
        await using var client = new OllamaChatClient(httpClient, "llama3.2");

        var ex = await Assert.ThrowsAsync<NetIndexProviderException>(() => client.CompleteAsync(new ChatTurnRequest("q")));

        Assert.Equal("invalid_response", ex.ErrorCode);
    }

    /// <summary>A refused connection is the provider's connection error.</summary>
    [Fact]
    public async Task CompleteAsync_ConnectionRefused_ThrowsOllamaConnectionExceptionAsync()
    {
        var handler = new ThrowingHandler(new HttpRequestException("Connection refused"));
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:11434") };
        await using var client = new OllamaChatClient(httpClient, "llama3.2");

        await Assert.ThrowsAsync<OllamaConnectionException>(() => client.CompleteAsync(new ChatTurnRequest("q")));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var httpClient in _httpClients)
        {
            httpClient.Dispose();
        }
    }

    private sealed class OllamaWireHandler(IReadOnlyList<ScriptedReply> replies) : HttpMessageHandler
    {
        private int _next;

        public List<WireRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/api/chat", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var streaming = root.TryGetProperty("stream", out var stream) && stream.GetBoolean();
            Requests.Add(new WireRequest(streaming, ReadMessages(root), ReadTools(root)));

            var reply = replies[_next++];
            var payload = streaming ? StreamBody(reply) : CompleteBody(reply);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, streaming ? "application/x-ndjson" : "application/json"),
            };
        }

        private static List<WireMessage> ReadMessages(JsonElement root) =>
            root.GetProperty("messages").EnumerateArray().Select(m => new WireMessage(
                m.GetProperty("role").GetString()!,
                m.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String ? content.GetString()! : string.Empty,
                m.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array
                    ? calls.EnumerateArray().Select(c => (
                        c.GetProperty("function").GetProperty("name").GetString()!,
                        c.GetProperty("function").GetProperty("arguments").GetRawText())).ToList()
                    : [])).ToList();

        private static List<(string, string, string)> ReadTools(JsonElement root) =>
            root.TryGetProperty("tools", out var tools)
                ? tools.EnumerateArray().Select(t =>
                {
                    Assert.Equal("function", t.GetProperty("type").GetString());
                    var function = t.GetProperty("function");
                    return (
                        function.GetProperty("name").GetString()!,
                        function.GetProperty("description").GetString()!,
                        function.GetProperty("parameters").GetRawText());
                }).ToList()
                : [];

        private static string StreamBody(ScriptedReply reply) =>
            "{\"model\":\"llama3.2\",\"created_at\":\"2026-12-02T00:00:00Z\",\"message\":{\"role\":\"assistant\",\"content\":"
            + JsonSerializer.Serialize(reply.Text ?? string.Empty) + "},\"done\":false}\n"
            + "{\"model\":\"llama3.2\",\"created_at\":\"2026-12-02T00:00:00Z\",\"message\":{\"role\":\"assistant\",\"content\":\"\"},"
            + "\"done\":true,\"done_reason\":\"stop\",\"total_duration\":1,\"load_duration\":1,\"prompt_eval_count\":1,\"eval_count\":1}\n";

        private static string CompleteBody(ScriptedReply reply)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("model", "llama3.2");
                writer.WriteString("created_at", "2026-12-02T00:00:00Z");
                writer.WriteStartObject("message");
                writer.WriteString("role", "assistant");
                writer.WriteString("content", reply.Text ?? string.Empty);
                if (reply.ToolCalls.Count > 0)
                {
                    writer.WriteStartArray("tool_calls");
                    foreach (var call in reply.ToolCalls)
                    {
                        writer.WriteStartObject();
                        writer.WriteStartObject("function");
                        if (call.Name is not null)
                        {
                            writer.WriteString("name", call.Name);
                        }

                        WriteArguments(writer, call.ArgumentsJson);
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
                writer.WriteBoolean("done", true);
                writer.WriteString("done_reason", "stop");
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }

        private static void WriteArguments(Utf8JsonWriter writer, string arguments)
        {
            if (arguments.Length == 0)
            {
                return;
            }

            writer.WritePropertyName("arguments");
            try
            {
                using var parsed = JsonDocument.Parse(arguments);
                parsed.RootElement.WriteTo(writer);
            }
            catch (JsonException)
            {
                writer.WriteStringValue(arguments);
            }
        }
    }

    private sealed class StatusHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(exception);
    }
}
