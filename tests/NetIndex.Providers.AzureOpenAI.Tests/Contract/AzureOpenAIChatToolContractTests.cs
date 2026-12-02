using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using Azure.AI.OpenAI;
using NetIndex.Core.Abstractions;
using NetIndex.Testing.Common;
using Xunit;

namespace NetIndex.Providers.AzureOpenAI.Tests.Contract;

/// <summary>
/// Runs the shared tool-calling and system-prompt contract against <see cref="AzureOpenAIChatClient"/>, through the
/// Azure SDK's real HTTP pipeline over a fake transport that speaks the chat completions wire format.
/// </summary>
[Trait("Category", "ContractTest")]
[Trait("Category", "PipelineContract")]
public sealed class AzureOpenAIChatToolContractTests : ChatToolContractSuite, IDisposable
{
    private readonly List<HttpClient> _httpClients = [];
    private AzureWireHandler? _handler;

    /// <inheritdoc />
    protected override string ProviderName => "AzureOpenAI";

    /// <inheritdoc />
    protected override string BuiltInSystemPrompt =>
        "You are a helpful assistant. Use the provided context to answer the user's question accurately. " +
        "If the answer is not contained in the context, say so.";

    /// <inheritdoc />
    protected override IReadOnlyList<WireRequest> Requests => _handler?.Requests ?? [];

    /// <inheritdoc />
    protected override IChatClient CreateClient(string? configuredSystemPrompt, params ScriptedReply[] replies)
    {
        _handler = new AzureWireHandler(replies);
        var httpClient = new HttpClient(_handler);
        _httpClients.Add(httpClient);
        var options = new AzureOpenAIClientOptions(AzureOpenAIClientOptions.ServiceVersion.V2024_10_21)
        {
            Transport = new HttpClientPipelineTransport(httpClient),
        };
        var azure = new AzureOpenAIClient(new Uri("https://example.openai.azure.com"), new ApiKeyCredential("test-key"), options);
        return new AzureOpenAIChatClient(azure.GetChatClient("gpt-4o"), configuredSystemPrompt);
    }

    /// <summary>The ids Azure OpenAI issues are returned unchanged and sent back with the results.</summary>
    [Fact]
    public async Task CompleteAsync_KeepsProviderIdsAndSendsThemBackAsync()
    {
        var tool = new ToolDefinition("search", "Searches.", Json("""{"type":"object"}"""));
        var client = CreateClient(
            null,
            ScriptedReply.Calls(new ScriptedToolCall("call_xyz", "search", "{}")),
            ScriptedReply.Answer("done"));
        var request = new ChatTurnRequest("q") { Tools = [tool] };

        var first = await client.CompleteAsync(request);
        await client.CompleteAsync(request with { Steps = [new ToolStep(first, [new ToolResult("call_xyz", "r")])] });

        Assert.Equal("call_xyz", Assert.Single(first.ToolCalls).Id);
        Assert.Equal(["call_xyz"], _handler!.ToolMessageCallIds);
        Assert.Equal(["call_xyz"], _handler.AssistantCallIds);
    }

    /// <summary>A tool call without an id cannot be answered, so it is a typed error.</summary>
    [Fact]
    public async Task CompleteAsync_ToolCallWithoutId_ThrowsMalformedToolCallAsync()
    {
        var tool = new ToolDefinition("search", "Searches.", Json("""{"type":"object"}"""));
        var client = CreateClient(null, ScriptedReply.Calls(new ScriptedToolCall(string.Empty, "search", "{}")));

        var ex = await Assert.ThrowsAsync<NetIndexProviderException>(
            () => client.CompleteAsync(new ChatTurnRequest("q") { Tools = [tool] }));

        Assert.Equal(ToolCall.MalformedErrorCode, ex.ErrorCode);
    }

    /// <summary>Two calls with the same id cannot be answered apart, so they are a typed error.</summary>
    [Fact]
    public async Task CompleteAsync_DuplicateToolCallIds_ThrowsMalformedToolCallAsync()
    {
        var tool = new ToolDefinition("search", "Searches.", Json("""{"type":"object"}"""));
        var client = CreateClient(null, ScriptedReply.Calls(
            new ScriptedToolCall("call_1", "search", "{}"),
            new ScriptedToolCall("call_1", "search", "{}")));

        var ex = await Assert.ThrowsAsync<NetIndexProviderException>(
            () => client.CompleteAsync(new ChatTurnRequest("q") { Tools = [tool] }));

        Assert.Equal(ToolCall.MalformedErrorCode, ex.ErrorCode);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var httpClient in _httpClients)
        {
            httpClient.Dispose();
        }
    }

    private sealed class AzureWireHandler(IReadOnlyList<ScriptedReply> replies) : HttpMessageHandler
    {
        private int _next;

        public List<WireRequest> Requests { get; } = [];

        public List<string> ToolMessageCallIds { get; } = [];

        public List<string> AssistantCallIds { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.EndsWith("/openai/deployments/gpt-4o/chat/completions", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var streaming = root.TryGetProperty("stream", out var stream) && stream.GetBoolean();
            Requests.Add(new WireRequest(streaming, ReadMessages(root), ReadTools(root)));

            var reply = replies[_next++];
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = streaming
                    ? new StringContent(StreamBody(reply), Encoding.UTF8, "text/event-stream")
                    : new StringContent(CompleteBody(reply), Encoding.UTF8, "application/json"),
            };
        }

        private List<WireMessage> ReadMessages(JsonElement root)
        {
            var messages = new List<WireMessage>();
            foreach (var message in root.GetProperty("messages").EnumerateArray())
            {
                var role = message.GetProperty("role").GetString()!;
                if (role == "tool")
                {
                    ToolMessageCallIds.Add(message.GetProperty("tool_call_id").GetString()!);
                }

                var calls = new List<(string, string)>();
                if (message.TryGetProperty("tool_calls", out var toolCalls))
                {
                    foreach (var call in toolCalls.EnumerateArray())
                    {
                        Assert.Equal("function", call.GetProperty("type").GetString());
                        AssistantCallIds.Add(call.GetProperty("id").GetString()!);
                        var function = call.GetProperty("function");
                        calls.Add((function.GetProperty("name").GetString()!, function.GetProperty("arguments").GetString()!));
                    }
                }

                messages.Add(new WireMessage(role, ReadContent(message), calls));
            }

            return messages;
        }

        private static string ReadContent(JsonElement message)
        {
            if (!message.TryGetProperty("content", out var content))
            {
                return string.Empty;
            }

            return content.ValueKind switch
            {
                JsonValueKind.String => content.GetString()!,
                JsonValueKind.Array => string.Concat(content.EnumerateArray()
                    .Where(p => p.TryGetProperty("text", out _))
                    .Select(p => p.GetProperty("text").GetString())),
                _ => string.Empty,
            };
        }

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
            "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1764633600,\"model\":\"gpt-4o\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":"
            + JsonSerializer.Serialize(reply.Text ?? string.Empty) + "},\"finish_reason\":null}]}\n\n"
            + "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1764633600,\"model\":\"gpt-4o\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n"
            + "data: [DONE]\n\n";

        private static string CompleteBody(ScriptedReply reply)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("id", "chatcmpl-1");
                writer.WriteString("object", "chat.completion");
                writer.WriteNumber("created", 1764633600);
                writer.WriteString("model", "gpt-4o");
                writer.WriteStartArray("choices");
                writer.WriteStartObject();
                writer.WriteNumber("index", 0);
                writer.WriteStartObject("message");
                writer.WriteString("role", "assistant");
                if (reply.Text is null)
                {
                    writer.WriteNull("content");
                }
                else
                {
                    writer.WriteString("content", reply.Text);
                }

                if (reply.ToolCalls.Count > 0)
                {
                    writer.WriteStartArray("tool_calls");
                    foreach (var call in reply.ToolCalls)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("id", call.Id);
                        writer.WriteString("type", "function");
                        writer.WriteStartObject("function");
                        writer.WriteString("name", call.Name ?? string.Empty);
                        writer.WriteString("arguments", call.ArgumentsJson);
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
                writer.WriteString("finish_reason", reply.ToolCalls.Count > 0 ? "tool_calls" : "stop");
                writer.WriteEndObject();
                writer.WriteEndArray();
                writer.WriteStartObject("usage");
                writer.WriteNumber("prompt_tokens", 1);
                writer.WriteNumber("completion_tokens", 1);
                writer.WriteNumber("total_tokens", 2);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }
    }
}
