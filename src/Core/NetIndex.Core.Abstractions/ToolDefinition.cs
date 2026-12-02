using System.Text.Json;
using System.Text.RegularExpressions;

namespace NetIndex.Core.Abstractions;

/// <summary>
/// A tool the caller offers to the model through <see cref="IChatClient.CompleteAsync"/>.
/// </summary>
/// <remarks>
/// <para>Canonical noun #22 (Tool) in NOUNS.md.</para>
/// <para>
/// A definition only describes the tool. The engine never executes a tool: the model's requests come back as
/// <see cref="ToolCall"/> values, the caller runs them and returns the outcome as <see cref="ToolResult"/> values
/// in the next <see cref="ChatTurnRequest"/>.
/// </para>
/// </remarks>
public sealed partial record ToolDefinition
{
    /// <summary>
    /// Initializes a new tool definition.
    /// </summary>
    /// <param name="name">
    /// The tool name the model calls it by: 1 to 64 characters from <c>a-z</c>, <c>A-Z</c>, <c>0-9</c>,
    /// <c>_</c> and <c>-</c>.
    /// </param>
    /// <param name="description">What the tool does, written for the model.</param>
    /// <param name="parametersSchema">
    /// A JSON Schema object describing the tool's arguments, for example
    /// <c>{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}</c>. It is sent to the
    /// provider unchanged.
    /// </param>
    /// <exception cref="ArgumentException">The name is not a valid tool name, or the schema is not a JSON object.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="description"/> is null.</exception>
    public ToolDefinition(string name, string description, JsonElement parametersSchema)
    {
        ArgumentNullException.ThrowIfNull(description);
        if (name is null || !NamePattern().IsMatch(name))
        {
            throw new ArgumentException(
                "A tool name must be 1 to 64 characters from a-z, A-Z, 0-9, '_' and '-'.", nameof(name));
        }

        if (parametersSchema.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException(
                "A tool's parameters schema must be a JSON object.", nameof(parametersSchema));
        }

        Name = name;
        Description = description;
        ParametersSchema = parametersSchema.Clone();
    }

    /// <summary>Gets the tool name the model calls it by.</summary>
    public string Name { get; }

    /// <summary>Gets what the tool does, written for the model.</summary>
    public string Description { get; }

    /// <summary>Gets the JSON Schema object describing the tool's arguments.</summary>
    public JsonElement ParametersSchema { get; }

    [GeneratedRegex("^[a-zA-Z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
