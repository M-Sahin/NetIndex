using System.Text.Json;

namespace NetIndex.Core.Abstractions;

/// <summary>
/// A tool call the model requested. The caller executes it; the engine never does.
/// </summary>
/// <remarks>
/// <para>Canonical noun #22 (Tool) in NOUNS.md.</para>
/// <para>
/// Providers only return well-formed calls: the name is one of the offered <see cref="ToolDefinition"/> names and
/// <see cref="Arguments"/> is a JSON object. A call that is not well-formed fails the whole turn with a
/// <see cref="NetIndexProviderException"/> whose <see cref="NetIndexProviderException.ErrorCode"/> is
/// <see cref="MalformedErrorCode"/>; it is never dropped silently.
/// </para>
/// </remarks>
public sealed record ToolCall
{
    /// <summary>
    /// The <see cref="NetIndexProviderException.ErrorCode"/> of the error a provider raises when the model returns a
    /// tool call that is not well-formed: no name, a name the caller did not offer, arguments that are not a JSON
    /// object, or (on providers that issue ids) no id.
    /// </summary>
    public const string MalformedErrorCode = "malformed_tool_call";

    /// <summary>
    /// Initializes a new tool call.
    /// </summary>
    /// <param name="id">
    /// The call id, unique within the conversation. Providers that issue no ids (Ollama) receive one from the
    /// engine. A <see cref="ToolResult"/> answers the call by this id.
    /// </param>
    /// <param name="name">The name of the tool to run.</param>
    /// <param name="arguments">The arguments, a JSON object.</param>
    /// <exception cref="ArgumentException">The id or name is blank, or the arguments are not a JSON object.</exception>
    public ToolCall(string id, string name, JsonElement arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Tool call arguments must be a JSON object.", nameof(arguments));
        }

        Id = id;
        Name = name;
        Arguments = arguments.Clone();
    }

    /// <summary>Gets the call id. A <see cref="ToolResult"/> answers the call by this id.</summary>
    public string Id { get; }

    /// <summary>Gets the name of the tool to run.</summary>
    public string Name { get; }

    /// <summary>Gets the arguments, a JSON object.</summary>
    public JsonElement Arguments { get; }
}
