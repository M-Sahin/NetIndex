using System.Text.Json;
using NetIndex.Core.Abstractions;

namespace NetIndex.Testing.Common;

/// <summary>
/// Validation of the tool-calling value types, and the fail-closed default of <see cref="IChatClient.CompleteAsync"/>.
/// </summary>
public class ToolCallingTypesTests
{
    private static readonly JsonElement EmptyObject = Json("{}");

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("dot.name")]
    [InlineData("a234567890123456789012345678901234567890123456789012345678901234x")]
    public void ToolDefinition_InvalidName_Throws(string name)
    {
        Assert.Throws<ArgumentException>(() => new ToolDefinition(name, "d", EmptyObject));
    }

    [Fact]
    public void ToolDefinition_SchemaNotAnObject_Throws()
    {
        Assert.Throws<ArgumentException>(() => new ToolDefinition("search", "d", Json("[]")));
    }

    [Fact]
    public void ToolDefinition_SchemaOutlivesItsDocument()
    {
        ToolDefinition tool;
        using (var document = JsonDocument.Parse("""{"type":"object"}"""))
        {
            tool = new ToolDefinition("search", "d", document.RootElement);
        }

        Assert.Equal("object", tool.ParametersSchema.GetProperty("type").GetString());
    }

    [Fact]
    public void ToolCall_ArgumentsNotAnObject_Throws()
    {
        Assert.Throws<ArgumentException>(() => new ToolCall("id", "search", Json("\"x\"")));
    }

    [Fact]
    public void ToolCall_BlankId_Throws()
    {
        Assert.Throws<ArgumentException>(() => new ToolCall(" ", "search", EmptyObject));
    }

    [Fact]
    public void ChatTurnRequest_DuplicateToolNames_Throws()
    {
        var tool = new ToolDefinition("search", "d", EmptyObject);

        Assert.Throws<ArgumentException>(() => new ChatTurnRequest("q") { Tools = [tool, tool] });
    }

    [Fact]
    public void ChatTurnRequest_BlankSystemPrompt_Throws()
    {
        Assert.Throws<ArgumentException>(() => new ChatTurnRequest("q") { SystemPrompt = "  " });
    }

    [Fact]
    public void ChatTurnRequest_Defaults_AreEmpty()
    {
        var request = new ChatTurnRequest("q");

        Assert.Empty(request.Context);
        Assert.Empty(request.Tools);
        Assert.Empty(request.Steps);
        Assert.Null(request.SystemPrompt);
    }

    [Fact]
    public void ChatTurnRequest_SameCallIdInTwoSteps_Throws()
    {
        var step = new ToolStep(TurnWith("call_1"), [new ToolResult("call_1", "r")]);

        Assert.Throws<ArgumentException>(() => new ChatTurnRequest("q") { Steps = [step, step] });
    }

    [Fact]
    public void ToolStep_TurnWithoutCalls_Throws()
    {
        Assert.Throws<ArgumentException>(() => new ToolStep(new ChatTurn("answer", [], FinishReason.Stop), []));
    }

    [Fact]
    public void ToolStep_UnansweredCall_Throws()
    {
        Assert.Throws<ArgumentException>(() => new ToolStep(TurnWith("call_1", "call_2"), [new ToolResult("call_1", "r")]));
    }

    [Fact]
    public void ToolStep_ResultForUnknownCall_Throws()
    {
        Assert.Throws<ArgumentException>(() => new ToolStep(TurnWith("call_1"), [new ToolResult("call_1", "r"), new ToolResult("call_9", "r")]));
    }

    [Fact]
    public void ToolStep_CallAnsweredTwice_Throws()
    {
        Assert.Throws<ArgumentException>(() => new ToolStep(TurnWith("call_1"), [new ToolResult("call_1", "a"), new ToolResult("call_1", "b")]));
    }

    [Fact]
    public void ToolStep_ResultsInAnyOrder_AreAccepted()
    {
        var step = new ToolStep(TurnWith("call_1", "call_2"), [new ToolResult("call_2", "b"), new ToolResult("call_1", "a")]);

        Assert.Equal(2, step.Results.Count);
    }

    [Fact]
    public async Task CompleteAsync_DefaultImplementation_ServesAPlainRequestThroughGenerateAsync()
    {
        IChatClient client = new LegacyChatClient();

        var turn = await client.CompleteAsync(new ChatTurnRequest("q"));

        Assert.Equal("legacy answer", turn.Text);
        Assert.Empty(turn.ToolCalls);
        Assert.Equal(FinishReason.Stop, turn.FinishReason);
    }

    [Fact]
    public async Task CompleteAsync_DefaultImplementation_FailsClosedOnToolsAsync()
    {
        IChatClient client = new LegacyChatClient();
        var request = new ChatTurnRequest("q") { Tools = [new ToolDefinition("search", "d", EmptyObject)] };

        var ex = await Assert.ThrowsAsync<NetIndexConfigurationException>(() => client.CompleteAsync(request));

        Assert.Equal(nameof(IChatClient.CompleteAsync), ex.PropertyName);
    }

    [Fact]
    public Task CompleteAsync_DefaultImplementation_FailsClosedOnSystemPromptAsync()
    {
        IChatClient client = new LegacyChatClient();

        return Assert.ThrowsAsync<NetIndexConfigurationException>(
            () => client.CompleteAsync(new ChatTurnRequest("q") { SystemPrompt = "Be terse." }));
    }

    private static ChatTurn TurnWith(params string[] ids) =>
        new(string.Empty, ids.Select(id => new ToolCall(id, "search", EmptyObject)).ToArray(), FinishReason.Stop);

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>An implementation written before <see cref="IChatClient.CompleteAsync"/> existed.</summary>
    private sealed class LegacyChatClient : IChatClient
    {
        public Task<string> GenerateAsync(string prompt, IEnumerable<RagChunk> context, CancellationToken cancellationToken = default) =>
            Task.FromResult("legacy answer");

        public async IAsyncEnumerable<GenerationChunk> GenerateStreamingAsync(
            string prompt,
            IEnumerable<RagChunk> context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new GenerationChunk("legacy answer", true, FinishReason.Stop);
        }
    }
}
