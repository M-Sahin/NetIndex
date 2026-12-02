# NetIndex.Providers.Ollama

Ollama embedding and streaming chat provider for NetIndex. Enables fully local LLM inference with models such as `llama3`, `nomic-embed-text`, and others — no cloud account required.

```bash
dotnet add package NetIndex.Providers.Ollama
```

```csharp
services.AddNetIndex(builder => builder
    .UseOllama(o => { o.BaseUrl = "http://localhost:11434"; o.EmbeddingModel = "nomic-embed-text"; })
    .Build());
```

### Chat options

```csharp
builder.UseOllamaChatClient(o =>
{
    o.Endpoint = "http://localhost:11434";
    o.Model = "llama3.2";                     // use a model with tool support for CompleteAsync with tools
    o.SystemPrompt = "Answer from the context only."; // optional; replaces the built-in system prompt
});
```

| Option | Default | Meaning |
|---|---|---|
| `Endpoint` | `http://localhost:11434` | Ollama base URL. |
| `Model` | `llama3.2` | Chat model. |
| `Timeout` | 120 s | HTTP timeout. |
| `SystemPrompt` | `null` (built-in prompt) | Sent with every request (`GenerateAsync`, `GenerateStreamingAsync`, `CompleteAsync`). Must not be blank. A `ChatTurnRequest.SystemPrompt` wins over it. |

### Tool calling

`CompleteAsync(ChatTurnRequest)` sends one non-streaming request to `/api/chat` with your tools (the JSON Schema is sent unchanged) and returns the model's `ChatTurn`. Ollama issues no tool call ids, so NetIndex assigns `call_{step}_{index}` (1-based, unique within a loop). Earlier steps are replayed as an assistant message with the calls, then one `tool` message per call, in call order, carrying `tool_name`. A malformed call fails with `NetIndexProviderException` (`ErrorCode` `malformed_tool_call`); a reply with neither text nor a call fails with `empty_response`. NetIndex never executes a tool.

[Full documentation and source →](https://github.com/M-Sahin/NetIndex#readme)
