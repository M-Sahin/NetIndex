namespace NetIndex.Core.Abstractions;

/// <summary>
/// The outcome of a <see cref="ToolCall"/> the caller executed, fed back to the model in the next turn.
/// </summary>
/// <remarks>
/// <para>Canonical noun #22 (Tool) in NOUNS.md.</para>
/// <para>
/// <see cref="Content"/> is sent to the model as-is. A refusal or a failure is a result too: describe it in the
/// content, so the model can continue.
/// </para>
/// </remarks>
public sealed record ToolResult
{
    /// <summary>
    /// Initializes a new tool result.
    /// </summary>
    /// <param name="callId">The <see cref="ToolCall.Id"/> this result answers.</param>
    /// <param name="content">The result the model sees, usually text or JSON.</param>
    /// <exception cref="ArgumentException"><paramref name="callId"/> is blank.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="content"/> is null.</exception>
    public ToolResult(string callId, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callId);
        ArgumentNullException.ThrowIfNull(content);
        CallId = callId;
        Content = content;
    }

    /// <summary>Gets the <see cref="ToolCall.Id"/> this result answers.</summary>
    public string CallId { get; }

    /// <summary>Gets the result the model sees.</summary>
    public string Content { get; }
}
