# NetIndex

**Production-grade RAG framework for .NET 9.** Ingest documents, embed vectors, search semantically, and stream LLM answers — all in C#, wired into your existing DI container.

[![Build](https://github.com/M-Sahin/NetIndex/actions/workflows/main.yml/badge.svg?branch=main)](https://github.com/M-Sahin/NetIndex/actions/workflows/main.yml)
[![PR Gate](https://github.com/M-Sahin/NetIndex/actions/workflows/pr.yml/badge.svg?branch=main)](https://github.com/M-Sahin/NetIndex/actions/workflows/pr.yml)
[![NuGet](https://img.shields.io/nuget/v/NetIndex?color=004880)](https://www.nuget.org/packages/NetIndex)
[![License](https://img.shields.io/badge/license-Apache--2.0-blue)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-9.0-512BD4)](https://dotnet.microsoft.com/download/dotnet/9.0)
[![OpenTelemetry](https://img.shields.io/badge/OpenTelemetry-compatible-f5a800)](https://opentelemetry.io)

---

Think LlamaIndex or LangChain, but built from the ground up for .NET — not a port, not a wrapper. NetIndex uses `Microsoft.Extensions.DependencyInjection`, `IAsyncEnumerable<T>` for streaming, and `System.Diagnostics.Activity` for tracing. Zero external dependencies in the core contracts package.

## Quick start

**Local development** (Ollama + SQLite, no cloud accounts needed):

```csharp
services.AddNetIndex(builder => builder
    .UseOllama(opts => { opts.BaseUrl = "http://localhost:11434"; opts.EmbeddingModel = "nomic-embed-text"; })
    .UseSqlite("Data Source=vectors.db")
    .UseChunking(opts => opts.ChunkSize = 512)
    .Build());
```

**Production** (Azure OpenAI + pgvector):

```csharp
services.AddNetIndex(builder => builder
    .UseAzureOpenAI(opts => opts.Endpoint = new Uri("https://corp.openai.azure.com/"))
    .UsePgvector(builder.Configuration.GetConnectionString("Postgres"))
    .Build());
```

By default the pgvector store creates its table on first use. To run the application on a database role without schema rights, create the table once with `PgvectorVectorStore.ProvisionAsync(adminConnectionString, dimensions)` and set `ProvisionOnFirstUse = false`; see the [pgvector package README](src/Storage/NetIndex.Storage.Pgvector/README.md#2-least-privilege-provision-once-run-on-data-rights-only).

**Standard OpenAI** (any cloud or on-premises):

```csharp
services.AddNetIndex(builder => builder
    .UseOpenAI(opts => opts.ApiKey = "sk-...")
    .UsePgvector(builder.Configuration.GetConnectionString("Postgres"))
    .Build());
```

Then inject `INetIndexPipeline` and use it:

```csharp
// Ingest
await pipeline.IngestAsync(document);

// Remove a document (authorizes first; deletes only the current tenant's chunks)
await pipeline.DeleteAsync(document.Id);

// Semantic search
await foreach (var result in pipeline.QueryAsync("how do I reset my password?"))
    Console.WriteLine($"[{result.Score:F3}] {result.Item.Content}");

// Streaming generation
await foreach (var chunk in pipeline.GenerateAsync(query))
    await response.WriteAsync(chunk.Text);
```

## Why NetIndex

Most RAG implementations in .NET are glue code around OpenAI's REST API. NetIndex is a full framework:

- **Build-time validation** — `Build()` spins up a temporary DI container and validates dimension parity between your embedding provider and vector store. Wiring a 1536-dim OpenAI embedder to a 768-dim store throws `NetIndexConfigurationException` at startup, not at query time.
- **Deny-all security default** — The default `ITenantResolver` rejects every request. Nothing leaks accidentally in development. Bring your own resolver to integrate with JWT claims, ASP.NET Core Identity, or Azure Entra ID.
- **Streaming first** — `QueryAsync` and `GenerateAsync` both return `IAsyncEnumerable<T>`. No intermediate buffering; real SSE streaming to browsers works out of the box.
- **Typed exceptions** — Every failure mode has a named exception type with structured `Exception.Data` fields. `NetIndexProviderException` has an `IsTransient` flag so you can wire it straight into Polly.

## Pipeline overview

```
Ingest:   Document → Chunk → Embed → Upsert
Query:    string   → Embed → VectorSearch → (Rerank) → IAsyncEnumerable<SearchResult>
Generate: string   → Query → LLM stream   → IAsyncEnumerable<GenerationChunk>
```

Every operation begins with `ITenantResolver.ResolveTenantIdAsync()`. Authorization is not optional.

## Pluggable architecture

Every stage is an interface. Swap implementations without touching application code:

| Stage | Interface | Included implementations |
|---|---|---|
| Ingestion | `IDocumentLoader<TFormat>` | PDF (iTextSharp), DOCX (OpenXml), Markdown, mail files (EML, MSG), Tesseract OCR |
| Chunking | `IChunkingStrategy` | FixedSize, Recursive, Semantic |
| Embedding | `IEmbeddingGenerator` | Ollama, OpenAI, Azure OpenAI |
| Vector store | `IVectorStore` | InMemory, SQLite (sqlite-vec), pgvector |
| LLM | `IChatClient` | Ollama, OpenAI, Azure OpenAI |
| Auth | `ITenantResolver` | `DenyAllTenantResolver` (default), bring your own |
| Reranking | `IDocumentReranker` | Bring your own cross-encoder |

### Tool calling and system prompts

`IChatClient.CompleteAsync` runs one turn of a conversation. Offer tools and the model either answers or asks you to run some: its requests come back as typed `ToolCall` values (id, name, JSON arguments). NetIndex never executes a tool. You run the calls, send the results back as a `ToolStep`, and repeat until the model answers without a call. A malformed call (no name, a tool you did not offer, arguments that are not a JSON object) fails the turn with `NetIndexProviderException` and `ErrorCode == ToolCall.MalformedErrorCode`; it is never skipped.

```csharp
var search = new ToolDefinition("search", "Searches the documents.",
    JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new { query = new { type = "string" } },
        required = new[] { "query" },
    }));

var request = new ChatTurnRequest("Which contracts renew in March?")
{
    SystemPrompt = "Answer only from the tool results.", // optional: replaces the provider's prompt
    Tools = [search],
};

var steps = new List<ToolStep>();
for (var round = 0; round < 5; round++)                   // bounding the loop is your job
{
    var turn = await chat.CompleteAsync(request with { Steps = steps });
    if (turn.ToolCalls.Count == 0)
    {
        Console.WriteLine(turn.Text);
        break;
    }

    var results = new List<ToolResult>();
    foreach (var call in turn.ToolCalls)
    {
        results.Add(new ToolResult(call.Id, await RunToolAsync(call))); // your code runs the tool
    }

    steps.Add(new ToolStep(turn, results));
}
```

To change the system prompt for every request, including `GenerateAsync` and `GenerateStreamingAsync`, set `SystemPrompt` on `OllamaChatOptions` or `AzureOpenAIChatOptions`. A prompt on the request wins over the configured one; with neither, the built-in prompt is used, as before. The Ollama and Azure OpenAI providers implement `CompleteAsync`; other chat clients get a default that serves plain requests through `GenerateAsync` and throws `NetIndexConfigurationException` for a system prompt or tools rather than ignore them.

### Chunking strategies

- **FixedSize** — Splits on `\n\n`, merges segments up to a character budget (1 token ≈ 4 chars). Configurable overlap. Good for uniform technical documents.
- **Recursive** — FixedSize first pass; oversized chunks get re-chunked with the Semantic strategy. Good for mixed-content documents.
- **Semantic** — Sentence-level splitting, candidate grouping, batch embedding, cosine similarity threshold (default 0.7) to find topic boundaries. Good for narrative content, research papers, legal documents.

## Packages

```
NetIndex.Core.Abstractions    — interfaces and contracts (zero external deps)
NetIndex.Core                 — pipeline orchestration, builder, DI

NetIndex.Providers.Ollama     — local LLM via OllamaSharp
NetIndex.Providers.TextEmbeddingsInference — local cross-encoder reranker (TEI /rerank)
NetIndex.Providers.OpenAI     — OpenAI embeddings + chat
NetIndex.Providers.AzureOpenAI — Azure OpenAI with DefaultAzureCredential

NetIndex.Storage.InMemory     — volatile, for tests and local dev
NetIndex.Storage.Sqlite       — file-backed via sqlite-vec
NetIndex.Storage.Pgvector     — PostgreSQL with IVFFlat / HNSW indexes

NetIndex.Ingestion.Pdf        — PDF text extraction
NetIndex.Ingestion.Docx       — DOCX/OpenXml (body, tables, headers, footers)
NetIndex.Ingestion.Mail       — EML and Outlook MSG (text, fields, attachments as raw parts)
NetIndex.Ingestion.Markdown   — Markdown with YAML frontmatter extraction
NetIndex.Ingestion.Tesseract  — OCR for scanned documents

NetIndex.AspNetCore           — middleware, hosted services, HttpContext tenant resolver

NetIndex.SemanticKernel       — registers NetIndex as a Semantic Kernel KernelPlugin
```

## Observability

NetIndex emits OpenTelemetry spans via `System.Diagnostics.ActivitySource` — no dependency on the OTel SDK required in the core packages. Wire it up in your host:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t
        .AddSource("NetIndex")
        .AddOtlpExporter());
```

Span names follow the `netindex.{stage}` convention: `netindex.ingest`, `netindex.query`, `netindex.generate`, `netindex.delete`, `netindex.embed`, `netindex.store.upsert`, `netindex.store.query`.

## Testing

The `VectorStoreContractSuite` base class validates the full `IVectorStore` contract — empty queries, upsert/query round-trips, idempotent upserts, cancellation, dimension mismatch errors, and reset semantics. Inherit it to test any new storage backend automatically.

Architecture dependency rules are enforced at every PR via NetArchTest. Sibling layers (Providers, Storage, Ingestion, Integrations) must never reference each other.

```bash
dotnet test NetIndex.sln                            # all tests
dotnet test NetIndex.sln --filter "Category=ArchContract|Category=SecurityContract|Category=PipelineContract"  # PR gate only
```

### RAG evaluation

`tests/NetIndex.Evaluation.Tests` runs two offline quality gates against a version-controlled fixture
using the real `INetIndexPipeline` — no API keys, network, or external services required:

- **Retrieval quality** — MRR and NDCG@k against committed relevance judgments, using a deterministic
  token-embedding generator that produces stable, lexically-meaningful vectors.
- **Answer faithfulness** — groundedness score (supported unique answer tokens / total unique answer
  tokens) against committed faithfulness expectations, using a deterministic chat client that generates
  answers from retrieved context tokens. Measures whether the generated answer is grounded in what the
  pipeline actually retrieved, not whether it is complete.

```bash
dotnet test tests/NetIndex.Evaluation.Tests/NetIndex.Evaluation.Tests.csproj --filter "Category!=Evaluation"  # fast, untagged metric/fixture tests (PR lane)
dotnet test tests/NetIndex.Evaluation.Tests/NetIndex.Evaluation.Tests.csproj --filter "Category=Evaluation"   # end-to-end quality gates (nightly-equivalent)
```

## Roadmap

**V1 — 2026 (current)**

- [x] Core abstractions, pipeline orchestration, builder + DI
- [x] Ollama, OpenAI, Azure OpenAI providers
- [x] InMemory, SQLite, pgvector storage
- [x] PDF, DOCX, Markdown, EML/MSG ingestion + OCR
- [x] FixedSize, Recursive, Semantic chunking
- [x] Multi-tenant auth with deny-all default
- [x] OpenTelemetry tracing, typed exception hierarchy
- [x] ASP.NET Core integration, contract test suite
- [x] Semantic Kernel integration
- [x] RAG evaluation harness — retrieval relevance metrics (MRR, NDCG@k)
- [x] RAG evaluation harness — answer faithfulness metrics

**V2 — 2026+**

- Multi-stage retrieval (query expansion, HyDE)
- Hybrid search (dense + BM25 sparse)
- Cross-encoder reranking
- Agent orchestration patterns

## Open core

The full `NetIndex.Core` repository is Apache-2.0. Enterprise add-ons (RBAC, audit dashboard, managed hosting, compliance packs, priority support) are available under commercial terms.

## Templates

Scaffold a new ASP.NET Core 9 RAG app pre-wired for Azure OpenAI + pgvector (with an Ollama + SQLite swap block for local dev):

```bash
dotnet new install NetIndex.Template
dotnet new netindex -n MyApp -o ./MyApp
```

See [templates/NetIndex.Template/content/NetIndex.Template/README.md](templates/NetIndex.Template/content/NetIndex.Template/README.md) for configuration and local-dev swap instructions.

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). All PRs run the full contract + architecture test gate before merge.

## Releasing

See [PUBLISHING.md](PUBLISHING.md) for the tag-driven publish flow, dry-run instructions, required secrets, versioning policy, and the post-publish smoke gate.

## License

[Apache-2.0](LICENSE) — core packages and all tests.
