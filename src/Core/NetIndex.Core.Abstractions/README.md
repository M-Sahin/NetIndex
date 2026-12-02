# NetIndex.Core.Abstractions

Core contracts and interfaces for the NetIndex RAG framework: `IEmbeddingGenerator`, `IVectorStore`, `IChatClient`, and `ITenantResolver`. Reference this package to implement custom providers or storage backends without taking a dependency on the full framework.

`IChatClient.CompleteAsync(ChatTurnRequest)` adds tool calling and a caller-supplied system prompt: the model's tool calls come back as typed `ToolCall` requests that the caller executes and answers with `ToolResult` values in a `ToolStep`. The engine never executes a tool. A custom chat client that does not override `CompleteAsync` serves plain requests through `GenerateAsync` and fails closed (`NetIndexConfigurationException`) when asked for tools or a system prompt.

```bash
dotnet add package NetIndex.Core.Abstractions
```

```csharp
// Implement a custom vector store
public class MyVectorStore : IVectorStore { ... }
```

[Full documentation and source →](https://github.com/M-Sahin/NetIndex#readme)
