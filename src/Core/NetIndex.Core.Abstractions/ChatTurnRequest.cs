namespace NetIndex.Core.Abstractions;

/// <summary>
/// One request to <see cref="IChatClient.CompleteAsync"/>: the question, its context, and optionally a system prompt,
/// tools and the tool steps taken so far.
/// </summary>
/// <remarks>
/// <para>Canonical noun #23 (Turn) in NOUNS.md.</para>
/// <para>
/// The provider builds the conversation as: the system prompt, the question with its context (formatted as
/// <see cref="IChatClient.GenerateAsync"/> formats it), then each of <see cref="Steps"/> in order (the model's
/// tool calls followed by the caller's results). A tool loop sends the same request again with one more step each
/// round, until the model answers without a tool call.
/// </para>
/// </remarks>
public sealed record ChatTurnRequest
{
    private readonly IReadOnlyList<RagChunk> _context = [];
    private readonly string? _systemPrompt;
    private readonly IReadOnlyList<ToolDefinition> _tools = [];
    private readonly IReadOnlyList<ToolStep> _steps = [];

    /// <summary>
    /// Initializes a new request.
    /// </summary>
    /// <param name="prompt">The user's question or instruction.</param>
    /// <exception cref="ArgumentNullException"><paramref name="prompt"/> is null.</exception>
    public ChatTurnRequest(string prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        Prompt = prompt;
    }

    /// <summary>Gets the user's question or instruction.</summary>
    public string Prompt { get; }

    /// <summary>Gets the retrieved chunks sent with the question. Empty by default.</summary>
    /// <exception cref="ArgumentNullException">Set to null.</exception>
    public IReadOnlyList<RagChunk> Context
    {
        get => _context;
        init => _context = (value ?? throw new ArgumentNullException(nameof(Context))).ToArray();
    }

    /// <summary>
    /// Gets the system prompt for this request. When set, it replaces the provider's configured and built-in
    /// system prompt; when null, the provider uses its configured one, or else its built-in one.
    /// </summary>
    /// <exception cref="ArgumentException">Set to an empty or whitespace string.</exception>
    public string? SystemPrompt
    {
        get => _systemPrompt;
        init
        {
            if (value is not null && string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException("A system prompt must not be blank; leave it null for the default.", nameof(SystemPrompt));
            }

            _systemPrompt = value;
        }
    }

    /// <summary>Gets the tools the model may call. Empty by default: no tools are offered.</summary>
    /// <exception cref="ArgumentNullException">Set to null, or a definition is null.</exception>
    /// <exception cref="ArgumentException">Two definitions share a name.</exception>
    public IReadOnlyList<ToolDefinition> Tools
    {
        get => _tools;
        init
        {
            ArgumentNullException.ThrowIfNull(value, nameof(Tools));
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tool in value)
            {
                ArgumentNullException.ThrowIfNull(tool, nameof(Tools));
                if (!names.Add(tool.Name))
                {
                    throw new ArgumentException($"Tool name '{tool.Name}' is offered more than once.", nameof(Tools));
                }
            }

            _tools = value.ToArray();
        }
    }

    /// <summary>Gets the completed tool steps of this conversation, oldest first. Empty by default.</summary>
    /// <exception cref="ArgumentNullException">Set to null, or a step is null.</exception>
    /// <exception cref="ArgumentException">A tool call id occurs in more than one step.</exception>
    public IReadOnlyList<ToolStep> Steps
    {
        get => _steps;
        init
        {
            ArgumentNullException.ThrowIfNull(value, nameof(Steps));
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var step in value)
            {
                ArgumentNullException.ThrowIfNull(step, nameof(Steps));
                foreach (var call in step.Turn.ToolCalls)
                {
                    if (!ids.Add(call.Id))
                    {
                        throw new ArgumentException($"Tool call id '{call.Id}' occurs in more than one step.", nameof(Steps));
                    }
                }
            }

            _steps = value.ToArray();
        }
    }
}
