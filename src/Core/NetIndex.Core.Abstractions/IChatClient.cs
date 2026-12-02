using System.Threading;
using System.Threading.Tasks;

namespace NetIndex.Core.Abstractions;

/// <summary>
/// Abstracts LLM-powered answer synthesis and chat generation.
/// </summary>
/// <remarks>
/// Canonical noun #9 (Provider) in NOUNS.md.
/// 
/// In V1, implementations may wrap Ollama or OpenAI-compatible endpoints.
/// The pipeline provides retrieved chunks as context; the chat client handles
/// prompt assembly and response generation.
/// </remarks>
public interface IChatClient
{
    /// <summary>
    /// Generates a complete answer for the given prompt and context in a single response.
    /// </summary>
    /// <param name="prompt">The user's question or instruction.</param>
    /// <param name="context">Retrieved document chunks to include as context.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The generated answer text.</returns>
    Task<string> GenerateAsync(
        string prompt,
        IEnumerable<RagChunk> context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams generated tokens for the given prompt and context.
    /// </summary>
    /// <param name="prompt">The user's question or instruction.</param>
    /// <param name="context">Retrieved document chunks to include as context.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A stream of <see cref="GenerationChunk"/> tokens. The final chunk has <c>IsComplete = true</c>.</returns>
    IAsyncEnumerable<GenerationChunk> GenerateStreamingAsync(
        string prompt,
        IEnumerable<RagChunk> context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Completes one turn of a conversation: the model answers, or requests tool calls for the caller to execute.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The engine never executes a tool. A turn with <see cref="ChatTurn.ToolCalls"/> is the model asking the
    /// caller to run them; the caller sends the same request again with a <see cref="ToolStep"/> that holds the
    /// turn and its <see cref="ToolResult"/> values appended to <see cref="ChatTurnRequest.Steps"/>, and repeats until
    /// a turn has no tool call. Bounding the loop is the caller's job.
    /// </para>
    /// <para>
    /// <see cref="ChatTurnRequest.SystemPrompt"/>, when set, replaces the provider's system prompt. Without it and
    /// without tools, the request is the one <see cref="GenerateAsync"/> sends.
    /// </para>
    /// <para>
    /// A tool call that is not well-formed fails the turn with <see cref="NetIndexProviderException"/> and
    /// <see cref="ToolCall.MalformedErrorCode"/>; it is never skipped. A reply with neither text nor a tool call
    /// fails with error code <c>empty_response</c>, as <see cref="GenerateAsync"/> does.
    /// </para>
    /// <para>
    /// The Ollama and Azure OpenAI providers implement this method. The default implementation, for other
    /// implementations, serves a request with no system prompt, no tools and no steps through
    /// <see cref="GenerateAsync"/>, and FAILS CLOSED otherwise: it throws <see cref="NetIndexConfigurationException"/>
    /// rather than drop the system prompt or the tools.
    /// </para>
    /// </remarks>
    /// <param name="request">The question, its context, and optionally a system prompt, tools and prior steps.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The model's turn.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    /// <exception cref="NetIndexProviderException">The provider failed, or the model returned a malformed tool call.</exception>
    /// <exception cref="NetIndexConfigurationException">
    /// The default implementation was asked for a system prompt, tools or steps it cannot honour.
    /// </exception>
    async Task<ChatTurn> CompleteAsync(ChatTurnRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SystemPrompt is not null || request.Tools.Count > 0 || request.Steps.Count > 0)
        {
            throw new NetIndexConfigurationException(
                $"{GetType().Name} does not implement IChatClient.CompleteAsync, so it cannot honour a system prompt, " +
                "tools or tool steps. Use a chat client that implements it (Ollama, Azure OpenAI).",
                nameof(CompleteAsync),
                "An IChatClient that overrides CompleteAsync",
                GetType().FullName);
        }

        var text = await GenerateAsync(request.Prompt, request.Context, cancellationToken).ConfigureAwait(false);
        return new ChatTurn(text, [], FinishReason.Stop);
    }
}
