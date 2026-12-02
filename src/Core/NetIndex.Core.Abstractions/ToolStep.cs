namespace NetIndex.Core.Abstractions;

/// <summary>
/// One completed round of a tool loop: the model's turn that requested tools, and the caller's results for every
/// call in it.
/// </summary>
/// <remarks>
/// <para>Canonical noun #22 (Tool) in NOUNS.md.</para>
/// <para>
/// The caller passes its steps, oldest first, in <see cref="ChatTurnRequest.Steps"/>; the provider replays them to the
/// model after the question. A step must answer every call of its turn exactly once, so a call can never be left
/// unanswered or answered twice.
/// </para>
/// </remarks>
public sealed record ToolStep
{
    /// <summary>
    /// Initializes a new tool step.
    /// </summary>
    /// <param name="turn">The model's turn, which requested at least one tool call.</param>
    /// <param name="results">One result per call in <paramref name="turn"/>, in any order.</param>
    /// <exception cref="ArgumentNullException">An argument or a result is null.</exception>
    /// <exception cref="ArgumentException">
    /// The turn requested no tool call, or the results do not answer each of its calls exactly once.
    /// </exception>
    public ToolStep(ChatTurn turn, IReadOnlyList<ToolResult> results)
    {
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentNullException.ThrowIfNull(results);
        if (turn.ToolCalls.Count == 0)
        {
            throw new ArgumentException("A tool step needs a turn that requested at least one tool call.", nameof(turn));
        }

        var callIds = new HashSet<string>(turn.ToolCalls.Select(c => c.Id), StringComparer.Ordinal);
        if (callIds.Count != turn.ToolCalls.Count)
        {
            throw new ArgumentException("The turn's tool call ids must be unique.", nameof(turn));
        }

        var answered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var result in results)
        {
            ArgumentNullException.ThrowIfNull(result, nameof(results));
            if (!callIds.Contains(result.CallId))
            {
                throw new ArgumentException(
                    $"Tool result '{result.CallId}' answers no call of this turn.", nameof(results));
            }

            if (!answered.Add(result.CallId))
            {
                throw new ArgumentException(
                    $"Tool call '{result.CallId}' is answered more than once.", nameof(results));
            }
        }

        if (answered.Count != callIds.Count)
        {
            var missing = callIds.Where(id => !answered.Contains(id));
            throw new ArgumentException(
                $"Every tool call needs a result; unanswered: {string.Join(", ", missing)}.", nameof(results));
        }

        Turn = turn;
        Results = results.ToArray();
    }

    /// <summary>Gets the model's turn that requested the tool calls.</summary>
    public ChatTurn Turn { get; }

    /// <summary>Gets the caller's results, one per call.</summary>
    public IReadOnlyList<ToolResult> Results { get; }
}
