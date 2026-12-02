using System.Runtime.CompilerServices;
using System.Text;
using Azure.AI.OpenAI;
using Microsoft.Extensions.Options;
using NetIndex.Core.Abstractions;
using NetIndex.Core.Abstractions.Telemetry;
using NetIndex.Providers.AzureOpenAI.Options;
using OpenAI.Chat;

namespace NetIndex.Providers.AzureOpenAI;

/// <summary>
/// Streams chat completions from Azure OpenAI via the Azure SDK, and completes tool-calling turns.
/// </summary>
/// <remarks>
/// The provider lets the Azure SDK own its HTTP pipeline and configures request timeout through
/// <c>AzureOpenAIClientOptions.NetworkTimeout</c> instead of owning a separate <c>HttpClient</c>.
/// </remarks>
public sealed class AzureOpenAIChatClient : IChatClient, IAsyncDisposable
{
    private const string SystemPromptInstruction =
        "You are a helpful assistant. Use the provided context to answer the user's question accurately. " +
        "If the answer is not contained in the context, say so.";

    private readonly AzureOpenAIClient? _azureClient;
    private readonly ChatClient _chatClient;
    private readonly string? _deploymentName;
    private readonly string _systemPrompt;
    private volatile bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureOpenAIChatClient"/> class.
    /// </summary>
    /// <param name="options">Resolved Azure OpenAI chat options.</param>
    public AzureOpenAIChatClient(IOptions<AzureOpenAIChatOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var opt = options.Value;
        ArgumentNullException.ThrowIfNull(opt.Endpoint);

        _deploymentName = opt.ChatDeployment;
        _systemPrompt = opt.SystemPrompt ?? SystemPromptInstruction;
        try
        {
            _azureClient = AzureOpenAIProviderHelpers.CreateClient(
                opt.Endpoint,
                opt.ApiKey,
                opt.Credential,
                opt.ApiVersion,
                opt.Timeout);
            _chatClient = _azureClient.GetChatClient(opt.ChatDeployment);
        }
        catch
        {
            DisposeClient(_azureClient);
            throw;
        }
    }

    internal AzureOpenAIChatClient(ChatClient chatClient, string? systemPrompt = null)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        _chatClient = chatClient;
        _systemPrompt = systemPrompt ?? SystemPromptInstruction;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Sends one non-streaming chat completion with the tools as function tools. The steps are replayed as an
    /// assistant message carrying the tool calls (and any text of that turn), followed by one tool message per call
    /// in call order. A tool call with empty arguments gets an empty JSON object.
    /// </remarks>
    public async Task<ChatTurn> CompleteAsync(ChatTurnRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        using var activity = NetIndexActivitySource.Source.StartActivity("AzureOpenAI.CompleteChat");
        activity?.SetTag("azure.openai.deployment", _deploymentName);

        var messages = BuildTurnMessages(request);
        ChatCompletionOptions? options = null;
        if (request.Tools.Count > 0)
        {
            options = new ChatCompletionOptions();
            foreach (var tool in request.Tools)
            {
                options.Tools.Add(ChatTool.CreateFunctionTool(
                    tool.Name,
                    tool.Description,
                    BinaryData.FromString(tool.ParametersSchema.GetRawText())));
            }
        }

        ChatCompletion completion;
        try
        {
            var result = await _chatClient.CompleteChatAsync(messages, options, cancellationToken).ConfigureAwait(false);
            completion = result.Value;
        }
        catch (Exception ex)
        {
            var wrapped = AzureOpenAIProviderHelpers.Wrap(ex, cancellationToken);
            if (ReferenceEquals(wrapped, ex))
            {
                throw;
            }

            throw wrapped;
        }

        ObjectDisposedException.ThrowIf(_disposed, this);
        return ReadTurn(completion, request);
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

        using var activity = NetIndexActivitySource.Source.StartActivity("AzureOpenAI.GenerateChat");
        activity?.SetTag("azure.openai.deployment", _deploymentName);
        var buffer = new StringBuilder();
        await foreach (var chunk in GenerateStreamingAsync(prompt, context, cancellationToken).ConfigureAwait(false))
        {
            buffer.Append(chunk.Text);
        }

        if (buffer.Length == 0)
        {
            throw new NetIndexProviderException(
                "Azure OpenAI returned an empty chat response.",
                isRetryable: false,
                providerName: AzureOpenAIProviderHelpers.ProviderName,
                errorCode: "empty_response",
                httpStatusCode: null,
                innerException: null);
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

        using var activity = NetIndexActivitySource.Source.StartActivity("AzureOpenAI.GenerateChatStreaming");
        activity?.SetTag("azure.openai.deployment", _deploymentName);

        var messages = BuildMessages(prompt, context);
        IAsyncEnumerator<StreamingChatCompletionUpdate>? enumerator = null;
        try
        {
            enumerator = _chatClient.CompleteChatStreamingAsync(
                messages,
                options: null,
                cancellationToken).GetAsyncEnumerator(cancellationToken);
        }
        catch (Exception ex)
        {
            throw AzureOpenAIProviderHelpers.Wrap(ex, cancellationToken);
        }

        try
        {
            var emittedText = false;
            var sawFinish = false;
            var moved = false;
            while (true)
            {
                try
                {
                    moved = await enumerator!.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    throw AzureOpenAIProviderHelpers.Wrap(ex, cancellationToken);
                }

                if (!moved)
                {
                    // Patch #3: reject empty response before any terminal yield.
                    if (!emittedText)
                    {
                        throw new NetIndexProviderException(
                            "Azure OpenAI returned an empty chat response.",
                            isRetryable: false,
                            providerName: AzureOpenAIProviderHelpers.ProviderName,
                            errorCode: "empty_response",
                            httpStatusCode: null,
                            innerException: null);
                    }

                    // Patch #4: if no FinishReason was ever emitted, send a terminal IsComplete=true chunk.
                    if (!sawFinish)
                    {
                        yield return new GenerationChunk(string.Empty, true, FinishReason.Stop);
                    }

                    break;
                }

                ObjectDisposedException.ThrowIf(_disposed, this);
                var update = enumerator!.Current;
                var text = BuildText(update);
                emittedText = emittedText || text.Length > 0;
                var isComplete = update.FinishReason.HasValue;
                if (isComplete)
                {
                    sawFinish = true;
                }
                var finishReason = isComplete ? MapFinishReason(update.FinishReason!.Value) : FinishReason.Stop;
                yield return new GenerationChunk(text, isComplete, finishReason);
            }
        }
        finally
        {
            if (enumerator is not null)
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        return DisposeClientsAsync();
    }

    private IReadOnlyList<ChatMessage> BuildMessages(string prompt, IEnumerable<RagChunk> context) =>
    [
        new SystemChatMessage(_systemPrompt),
        new UserChatMessage(BuildUserContent(prompt, context)),
    ];

    private static string BuildUserContent(string prompt, IEnumerable<RagChunk> context)
    {
        var contextBlock = string.Join(
            "\n---\n",
            context.Where(c => c is not null && !string.IsNullOrWhiteSpace(c.Text)).Select(c => c.Text));
        return string.IsNullOrEmpty(contextBlock)
            ? prompt
            : $"Context:\n{contextBlock}\n\nQuestion: {prompt}";
    }

    private List<ChatMessage> BuildTurnMessages(ChatTurnRequest request)
    {
        var messages = new List<ChatMessage>
        {
            new SystemChatMessage(request.SystemPrompt ?? _systemPrompt),
            new UserChatMessage(BuildUserContent(request.Prompt, request.Context)),
        };

        foreach (var step in request.Steps)
        {
            var assistant = new AssistantChatMessage(step.Turn.ToolCalls.Select(call =>
                ChatToolCall.CreateFunctionToolCall(
                    call.Id,
                    call.Name,
                    BinaryData.FromString(call.Arguments.GetRawText()))));
            if (step.Turn.Text.Length > 0)
            {
                assistant.Content.Add(ChatMessageContentPart.CreateTextPart(step.Turn.Text));
            }

            messages.Add(assistant);
            var results = step.Results.ToDictionary(r => r.CallId, StringComparer.Ordinal);
            foreach (var call in step.Turn.ToolCalls)
            {
                messages.Add(new ToolChatMessage(call.Id, results[call.Id].Content));
            }
        }

        return messages;
    }

    private static ChatTurn ReadTurn(ChatCompletion completion, ChatTurnRequest request)
    {
        var text = new StringBuilder();
        foreach (var part in completion.Content)
        {
            text.Append(part.Text);
        }

        var offered = request.Tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var calls = new List<Core.Abstractions.ToolCall>();
        foreach (var toolCall in completion.ToolCalls)
        {
            if (toolCall.Kind != ChatToolCallKind.Function)
            {
                throw Malformed($"a tool call is of kind '{toolCall.Kind}', not a function");
            }

            if (string.IsNullOrWhiteSpace(toolCall.Id))
            {
                throw Malformed("a tool call has no id");
            }

            if (!ids.Add(toolCall.Id))
            {
                throw Malformed($"the tool call id '{toolCall.Id}' occurs more than once");
            }

            var name = toolCall.FunctionName;
            if (string.IsNullOrWhiteSpace(name))
            {
                throw Malformed("a tool call has no name");
            }

            if (!offered.Contains(name))
            {
                throw Malformed($"the model called '{name}', which was not offered");
            }

            calls.Add(new Core.Abstractions.ToolCall(toolCall.Id, name, ParseArguments(name, toolCall.FunctionArguments?.ToString())));
        }

        if (text.Length == 0 && calls.Count == 0)
        {
            throw new NetIndexProviderException(
                "Azure OpenAI returned an empty chat response.",
                isRetryable: false,
                providerName: AzureOpenAIProviderHelpers.ProviderName,
                errorCode: "empty_response",
                httpStatusCode: null,
                innerException: null);
        }

        var finishReason = MapFinishReason(completion.FinishReason);
        return new ChatTurn(text.ToString(), calls, finishReason);
    }

    private static System.Text.Json.JsonElement ParseArguments(string name, string? arguments)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                throw Malformed($"the arguments of '{name}' are not a JSON object");
            }

            return document.RootElement.Clone();
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new NetIndexProviderException(
                $"Azure OpenAI returned a malformed tool call: the arguments of '{name}' are not valid JSON.",
                isRetryable: false,
                providerName: AzureOpenAIProviderHelpers.ProviderName,
                errorCode: Core.Abstractions.ToolCall.MalformedErrorCode,
                httpStatusCode: null,
                innerException: ex);
        }
    }

    private static NetIndexProviderException Malformed(string detail) =>
        new(
            $"Azure OpenAI returned a malformed tool call: {detail}.",
            isRetryable: false,
            providerName: AzureOpenAIProviderHelpers.ProviderName,
            errorCode: Core.Abstractions.ToolCall.MalformedErrorCode,
            httpStatusCode: null,
            innerException: null);

    private static string BuildText(StreamingChatCompletionUpdate update)
    {
        var buffer = new StringBuilder();
        foreach (var part in update.ContentUpdate)
        {
            buffer.Append(part.Text);
        }
        return buffer.ToString();
    }

    private static FinishReason MapFinishReason(ChatFinishReason finishReason) => finishReason switch
    {
        ChatFinishReason.Stop => FinishReason.Stop,
        ChatFinishReason.Length => FinishReason.Length,
        ChatFinishReason.ContentFilter => FinishReason.ContentFilter,
        ChatFinishReason.ToolCalls => FinishReason.Stop,
        ChatFinishReason.FunctionCall => FinishReason.Stop,
        _ => FinishReason.Stop,
    };

    private async ValueTask DisposeClientsAsync()
    {
        try
        {
            await DisposeClientAsync(_chatClient).ConfigureAwait(false);
        }
        finally
        {
            await DisposeClientAsync(_azureClient).ConfigureAwait(false);
        }
    }

    private static void DisposeClient(object? client)
    {
        if (client is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private static async ValueTask DisposeClientAsync(object? client)
    {
        switch (client)
        {
            case IAsyncDisposable asyncDisposable:
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }
}
