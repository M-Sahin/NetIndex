# NetIndex.Providers.AzureOpenAI

Azure OpenAI embedding and chat-completion provider for NetIndex. Supports `DefaultAzureCredential` managed-identity auth, per-request activity tracing, and configurable deployment names.

```bash
dotnet add package NetIndex.Providers.AzureOpenAI
```

```csharp
services.AddNetIndex(builder => builder
    .UseAzureOpenAI(o => {
        o.Endpoint = "https://my-resource.openai.azure.com/";
        o.EmbeddingDeployment = "text-embedding-3-large";
        o.ChatDeployment = "gpt-4o";
    }).Build());
```

### Chat options

```csharp
builder.UseAzureOpenAIChatClient(o =>
{
    o.Endpoint = new Uri("https://my-resource.openai.azure.com/");
    o.ChatDeployment = "gpt-4o";
    o.SystemPrompt = "Answer from the context only."; // optional; replaces the built-in system prompt
});
```

`SystemPrompt` (default `null`, the built-in prompt) is sent with every request: `GenerateAsync`, `GenerateStreamingAsync` and `CompleteAsync`. It must not be blank, and binds from configuration like the other options (`SystemPrompt` key). A `ChatTurnRequest.SystemPrompt` wins over it.

### Tool calling

`CompleteAsync(ChatTurnRequest)` sends one non-streaming chat completion with your tools as function tools (the JSON Schema is sent unchanged) and returns the model's `ChatTurn`. Tool call ids are Azure's own and are sent back with your results. Earlier steps are replayed as an assistant message with the calls (and any text of that turn), then one tool message per call, in call order. A malformed call (no id, no name, an id used twice, a tool you did not offer, arguments that are not a JSON object) fails with `NetIndexProviderException` (`ErrorCode` `malformed_tool_call`); a reply with neither text nor a call fails with `empty_response`. NetIndex never executes a tool.

[Full documentation and source →](https://github.com/M-Sahin/NetIndex#readme)
