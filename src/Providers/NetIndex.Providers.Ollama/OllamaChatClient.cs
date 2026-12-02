using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NetIndex.Core.Abstractions;
using NetIndex.Providers.Ollama.Options;
using OllamaSharp;
using OllamaSharp.Models.Chat;
using OllamaSharp.Models.Exceptions;
using OllamaChatRequest = OllamaSharp.Models.Chat.ChatRequest;

namespace NetIndex.Providers.Ollama;

/// <summary>
/// Streams chat completions from a local Ollama instance via OllamaSharp, and completes tool-calling turns
/// through Ollama's <c>/api/chat</c> endpoint.
/// </summary>
public sealed class OllamaChatClient : IChatClient, IAsyncDisposable
{
    private const string ProviderName = "Ollama";

    private const string SystemPromptInstruction =
        "You are a helpful assistant. Use the provided context to answer the user's question accurately. " +
        "If the answer is not contained in the context, say so.";

    private readonly HttpClient _httpClient;
    private readonly OllamaApiClient _client;
    private readonly string _model;
    private readonly string _systemPrompt;
    private bool _disposed;

    /// <summary>Initializes the chat client from resolved options.</summary>
    /// <param name="options">Resolved Ollama chat options.</param>
    public OllamaChatClient(IOptions<OllamaChatOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var opt = options.Value;
        _httpClient = new HttpClient
        {
            BaseAddress = new Uri(opt.Endpoint),
            Timeout = opt.Timeout,
        };
        _model = opt.Model;
        _systemPrompt = opt.SystemPrompt ?? SystemPromptInstruction;
        _client = new OllamaApiClient(_httpClient) { SelectedModel = opt.Model };
    }

    internal OllamaChatClient(HttpClient httpClient, string model, string? systemPrompt = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(model);
        _httpClient = httpClient;
        _model = model;
        _systemPrompt = systemPrompt ?? SystemPromptInstruction;
        _client = new OllamaApiClient(httpClient) { SelectedModel = model };
    }

    /// <inheritdoc />
    public async Task<string> GenerateAsync(
        string prompt,
        IEnumerable<RagChunk> context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var buffer = new System.Text.StringBuilder();
        await foreach (var chunk in GenerateStreamingAsync(prompt, context, cancellationToken)
                       .ConfigureAwait(false))
        {
            buffer.Append(chunk.Text);
        }

        if (buffer.Length == 0)
        {
            throw new NetIndexProviderException(
                "Ollama returned an empty chat response.",
                isRetryable: false, providerName: "Ollama",
                errorCode: "empty_response", httpStatusCode: null, innerException: null);
        }

        return buffer.ToString();
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<GenerationChunk> GenerateStreamingAsync(
        string prompt,
        IEnumerable<RagChunk> context,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        var request = BuildRequest(prompt, context);
        await foreach (var generation in SafeChatAsync(request, cancellationToken).ConfigureAwait(false))
        {
            yield return generation;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Sends one non-streaming request to Ollama's <c>/api/chat</c>. Ollama issues no tool call ids, so the engine
    /// assigns <c>call_{step}_{index}</c> (both 1-based; <c>step</c> is <c>request.Steps.Count + 1</c>). When the
    /// steps are replayed, each result follows its turn in call order, with the tool's name. A tool call without
    /// arguments gets an empty JSON object.
    /// </remarks>
    public async Task<ChatTurn> CompleteAsync(ChatTurnRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/chat")
        {
            Content = new ByteArrayContent(WriteToolRequest(request)),
        };
        httpRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        byte[] body;
        try
        {
            using var response = await _httpClient
                .SendAsync(httpRequest, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
            body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var detail = ReadError(body) ?? response.ReasonPhrase ?? response.StatusCode.ToString();
                throw new HttpRequestException(detail, inner: null, statusCode: response.StatusCode);
            }
        }
        catch (Exception ex) when (TryWrap(ex, out var wrapped))
        {
            throw wrapped;
        }

        return ReadToolResponse(body, request);
    }

    private OllamaChatRequest BuildRequest(string prompt, IEnumerable<RagChunk> context) =>
        new()
        {
            Model = _model,
            Stream = true,
            Messages =
            [
                new Message { Role = ChatRole.System, Content = _systemPrompt },
                new Message { Role = ChatRole.User, Content = BuildUserContent(prompt, context) },
            ],
        };

    private static string BuildUserContent(string prompt, IEnumerable<RagChunk> context)
    {
        var contextBlock = string.Join(
            "\n---\n",
            context.Where(c => c is not null && !string.IsNullOrWhiteSpace(c.Text))
                   .Select(c => c.Text));

        return string.IsNullOrEmpty(contextBlock)
            ? prompt
            : $"Context:\n{contextBlock}\n\nQuestion: {prompt}";
    }

    private byte[] WriteToolRequest(ChatTurnRequest request)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("model", _model);
            writer.WriteBoolean("stream", false);

            writer.WriteStartArray("messages");
            WriteMessage(writer, "system", request.SystemPrompt ?? _systemPrompt);
            WriteMessage(writer, "user", BuildUserContent(request.Prompt, request.Context));
            foreach (var step in request.Steps)
            {
                writer.WriteStartObject();
                writer.WriteString("role", "assistant");
                writer.WriteString("content", step.Turn.Text);
                writer.WriteStartArray("tool_calls");
                foreach (var call in step.Turn.ToolCalls)
                {
                    writer.WriteStartObject();
                    writer.WriteStartObject("function");
                    writer.WriteString("name", call.Name);
                    writer.WritePropertyName("arguments");
                    call.Arguments.WriteTo(writer);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();

                var results = step.Results.ToDictionary(r => r.CallId, StringComparer.Ordinal);
                foreach (var call in step.Turn.ToolCalls)
                {
                    writer.WriteStartObject();
                    writer.WriteString("role", "tool");
                    writer.WriteString("content", results[call.Id].Content);
                    writer.WriteString("tool_name", call.Name);
                    writer.WriteEndObject();
                }
            }

            writer.WriteEndArray();

            if (request.Tools.Count > 0)
            {
                writer.WriteStartArray("tools");
                foreach (var tool in request.Tools)
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "function");
                    writer.WriteStartObject("function");
                    writer.WriteString("name", tool.Name);
                    writer.WriteString("description", tool.Description);
                    writer.WritePropertyName("parameters");
                    tool.ParametersSchema.WriteTo(writer);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static void WriteMessage(Utf8JsonWriter writer, string role, string content)
    {
        writer.WriteStartObject();
        writer.WriteString("role", role);
        writer.WriteString("content", content);
        writer.WriteEndObject();
    }

    private static string? ReadError(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String
                ? error.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ChatTurn ReadToolResponse(byte[] body, ChatTurnRequest request)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new NetIndexProviderException(
                "Ollama returned a chat response that is not valid JSON.",
                isRetryable: false, providerName: ProviderName,
                errorCode: "invalid_response", httpStatusCode: null, innerException: ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("message", out var message)
                || message.ValueKind != JsonValueKind.Object)
            {
                throw new NetIndexProviderException(
                    "Ollama returned a chat response without a message.",
                    isRetryable: false, providerName: ProviderName,
                    errorCode: "invalid_response", httpStatusCode: null, innerException: null);
            }

            var text = message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
                ? content.GetString() ?? string.Empty
                : string.Empty;

            var calls = new List<ToolCall>();
            if (message.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind != JsonValueKind.Null)
            {
                if (toolCalls.ValueKind != JsonValueKind.Array)
                {
                    throw Malformed("tool_calls is not an array");
                }

                var offered = request.Tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
                var step = request.Steps.Count + 1;
                foreach (var entry in toolCalls.EnumerateArray())
                {
                    calls.Add(ReadToolCall(entry, offered, $"call_{step}_{calls.Count + 1}"));
                }
            }

            if (text.Length == 0 && calls.Count == 0)
            {
                throw new NetIndexProviderException(
                    "Ollama returned an empty chat response.",
                    isRetryable: false, providerName: ProviderName,
                    errorCode: "empty_response", httpStatusCode: null, innerException: null);
            }

            var doneReason = root.TryGetProperty("done_reason", out var reason) && reason.ValueKind == JsonValueKind.String
                ? reason.GetString()
                : null;
            var finishReason = MapDoneReason(doneReason);
            return new ChatTurn(text, calls, finishReason);
        }
    }

    private static ToolCall ReadToolCall(JsonElement entry, HashSet<string> offered, string id)
    {
        if (entry.ValueKind != JsonValueKind.Object
            || !entry.TryGetProperty("function", out var function)
            || function.ValueKind != JsonValueKind.Object)
        {
            throw Malformed("a tool call has no function");
        }

        var name = function.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
            ? nameElement.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw Malformed("a tool call has no name");
        }

        if (!offered.Contains(name))
        {
            throw Malformed($"the model called '{name}', which was not offered");
        }

        if (!function.TryGetProperty("arguments", out var arguments) || arguments.ValueKind == JsonValueKind.Null)
        {
            using var empty = JsonDocument.Parse("{}");
            return new ToolCall(id, name, empty.RootElement);
        }

        if (arguments.ValueKind != JsonValueKind.Object)
        {
            throw Malformed($"the arguments of '{name}' are not a JSON object");
        }

        return new ToolCall(id, name, arguments);
    }

    private static NetIndexProviderException Malformed(string detail) =>
        new(
            $"Ollama returned a malformed tool call: {detail}.",
            isRetryable: false, providerName: ProviderName,
            errorCode: ToolCall.MalformedErrorCode, httpStatusCode: null, innerException: null);

    private async IAsyncEnumerable<GenerationChunk> SafeChatAsync(
        OllamaChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        IAsyncEnumerator<ChatResponseStream?>? enumerator = null;
        try
        {
            enumerator = _client.ChatAsync(request, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
        }
        catch (Exception ex) when (TryWrap(ex, out var wrapped))
        {
            throw wrapped;
        }

        try
        {
            while (true)
            {
                bool moved;
                try
                {
                    moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (TryWrap(ex, out var wrapped))
                {
                    throw wrapped;
                }
                if (!moved)
                {
                    yield break;
                }

                var response = enumerator.Current;
                if (response is null)
                {
                    continue;
                }

                var text = response.Message?.Content ?? string.Empty;
                var isComplete = response.Done;
                var finishReason = isComplete
                    ? MapDoneReason((response as ChatDoneResponseStream)?.DoneReason)
                    : FinishReason.Stop;

                yield return new GenerationChunk(text, isComplete, finishReason);
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static FinishReason MapDoneReason(string? doneReason) =>
        doneReason switch
        {
            "stop" => FinishReason.Stop,
            "length" => FinishReason.Length,
            _ => FinishReason.Stop,
        };

    private static bool TryWrap(Exception ex, out Exception wrapped)
    {
        switch (ex)
        {
            case OperationCanceledException:
                wrapped = ex;
                return false;
            case HttpRequestException http when http.StatusCode.HasValue && (int)http.StatusCode.Value == 429:
                wrapped = new NetIndexProviderException(
                    $"Ollama rate-limited (HTTP 429): {http.Message}",
                    isRetryable: true, providerName: "Ollama",
                    errorCode: "rate_limited", httpStatusCode: 429, innerException: http);
                return true;
            case HttpRequestException http when http.StatusCode.HasValue && (int)http.StatusCode.Value >= 500:
                {
                    var code = (int)http.StatusCode.Value;
                    wrapped = new NetIndexProviderException(
                        $"Ollama returned HTTP {code}: {http.Message}",
                        isRetryable: true, providerName: "Ollama",
                        errorCode: $"http_{code}", httpStatusCode: code, innerException: http);
                    return true;
                }
            case HttpRequestException http when http.StatusCode.HasValue:
                {
                    var code = (int)http.StatusCode.Value;
                    wrapped = new NetIndexProviderException(
                        $"Ollama returned HTTP {code}: {http.Message}",
                        isRetryable: false, providerName: "Ollama",
                        errorCode: $"http_{code}", httpStatusCode: code, innerException: http);
                    return true;
                }
            case HttpRequestException:
            case SocketException:
            case IOException:
                wrapped = new OllamaConnectionException(
                    "Unable to connect to Ollama. Ensure the Ollama service is running.", ex);
                return true;
            case OllamaException oex when oex.InnerException is HttpRequestException httpEx && httpEx.StatusCode.HasValue:
                {
                    var code = (int)httpEx.StatusCode.Value;
                    var retryable = code >= 500 || code == 429;
                    wrapped = new NetIndexProviderException(
                        $"Ollama API error (HTTP {code}): {oex.Message}",
                        isRetryable: retryable, providerName: "Ollama",
                        errorCode: $"http_{code}", httpStatusCode: code, innerException: oex);
                    return true;
                }
            case OllamaException:
                wrapped = new NetIndexProviderException(
                    $"Ollama API error: {ex.Message}",
                    isRetryable: false, providerName: "Ollama",
                    errorCode: "api_error", httpStatusCode: null, innerException: ex);
                return true;
            default:
                wrapped = ex;
                return false;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _disposed = true;
        _httpClient.Dispose();
        return ValueTask.CompletedTask;
    }
}
