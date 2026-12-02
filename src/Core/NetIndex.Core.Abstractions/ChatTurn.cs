namespace NetIndex.Core.Abstractions;

/// <summary>
/// The model's reply to one <see cref="ChatTurnRequest"/>: text, tool calls for the caller to execute, or both.
/// </summary>
/// <remarks>
/// <para>Canonical noun #23 (Turn) in NOUNS.md.</para>
/// <para>
/// A turn with no <see cref="ToolCalls"/> is a final answer; a turn with tool calls asks the caller to run them.
/// Test <see cref="ToolCalls"/>, not <see cref="FinishReason"/>: a turn that requested tools reports
/// <see cref="FinishReason.Stop"/>, as the streaming path already does.
/// </para>
/// </remarks>
public sealed record ChatTurn
{
    /// <summary>
    /// Initializes a new turn.
    /// </summary>
    /// <param name="text">The text the model wrote; empty when it only requested tools.</param>
    /// <param name="toolCalls">The tool calls the model requested, in the model's order; empty for a final answer.</param>
    /// <param name="finishReason">Why the model stopped.</param>
    /// <exception cref="ArgumentNullException"><paramref name="text"/>, <paramref name="toolCalls"/> or a call is null.</exception>
    public ChatTurn(string text, IReadOnlyList<ToolCall> toolCalls, FinishReason finishReason)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(toolCalls);
        foreach (var call in toolCalls)
        {
            ArgumentNullException.ThrowIfNull(call, nameof(toolCalls));
        }

        Text = text;
        ToolCalls = toolCalls.ToArray();
        FinishReason = finishReason;
    }

    /// <summary>Gets the text the model wrote; empty when it only requested tools.</summary>
    public string Text { get; }

    /// <summary>Gets the tool calls the model requested; empty for a final answer.</summary>
    public IReadOnlyList<ToolCall> ToolCalls { get; }

    /// <summary>Gets why the model stopped.</summary>
    public FinishReason FinishReason { get; }
}
