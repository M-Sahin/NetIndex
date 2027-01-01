# Changelog

All notable changes to NetIndex will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.9.10] - 2027-01-01

### Added

- `NetIndex.Ingestion.Docx`: limits on what a Word file may unpack to, in `WordDocumentLoaderOptions`: `MaxPartCharacters` and `MaxTotalPartCharacters` (100,000,000 characters each), `MaxTextCharacters` (20,000,000), `MaxNestingDepth` (1,000) and `MaxPackageListBytes` (10,000,000). A file over a limit fails with `NetIndexDocumentLoadException`, reason `TooLarge`, while it is unpacked; it is never cut short. Parts that the loader doesn't read, such as pictures and styles, are not unpacked and don't count.
- `NetIndex.Ingestion.Pdf`: limits on what a PDF may unpack to, in `PdfDocumentLoaderOptions`: `MaxInputSizeBytes` (100 MiB), `MaxStreamBytes` (64 MiB), `MaxTotalStreamBytes` (256 MiB), `MaxPageContentBytes` (2 MiB for one page or form), `MaxTextCharacters` (20,000,000), `MaxSavedGraphicsStates` (10,000) and `MaxDeclaredCount` (1,000,000). A file over a limit, or with parts that contain themselves, fails with `NetIndexDocumentLoadException`, reason `TooLarge`, before or while it is unpacked; it is never cut short. The limits don't apply to OCR, which reads the file by itself. A page with more than 2 MiB of drawing instructions, such as a large map, needs a higher `MaxPageContentBytes`, and a tagged PDF with some hundred thousand elements a higher `MaxTotalStreamBytes`.

### Changed

- `NetIndex.Ingestion.Docx`: a file over `MaxInputSizeBytes` now fails with `NetIndexDocumentLoadException`, reason `TooLarge`, instead of `InvalidDataException`. A limit below 1 fails with `NetIndexConfigurationException` when the loader is constructed.
- `NetIndex.Ingestion.Docx` reads a document element by element instead of building it in memory first. The text is the same, and large documents take less memory.
- `NetIndex.Ingestion.Pdf` no longer reads pictures and colours, and reads a page without keeping all its characters. The text is the same. A PDF in which only a picture or a colour is damaged now loads with its text.
- `NetIndex.Ingestion.Mail`: `MailAttachmentLoader` lists an attachment that its loader refuses as too large with the reason `too-large` instead of `load-failed`.

## [0.9.9] - 2026-12-22

### Added

- `NetIndex.Ingestion.Mail`: a new package that loads mail files, `.eml` (`EmlDocumentLoader`, marker `EmlFormat`) and Outlook `.msg` (`MsgDocumentLoader`, marker `MsgFormat`), registered with `UseMailDocumentLoaders()`. A message becomes one `MailDocument`: the content is the subject line and the body text (plain, or HTML or RTF reduced to text); subject, sender, recipients, sent date, message id and in-reply-to are in `MailMetadata` and in the flat metadata. Blind-copy recipients are never read.
- A `MailDocument` carries its PDF, DOCX and Markdown attachments as raw parts with a stable place (`"2"`, `"3/1"`), its attached messages as documents of their own, and a list of every skipped part with the reason. `MailAttachmentLoader` turns the attachments into documents with whichever loaders are registered, each with its parent's ids and its place.
- Everything a hostile file can grow has a limit (`MailLoaderOptions`: file size, nested messages, MIME depth, attachments, attachment size, body length). Loading time grows with the size of a file, not with how it is laid out. The loaders fetch nothing, decrypt nothing and write no file. They check no signature either: a certificate check would connect to an address that the sender chose. The flags `encrypted`, `signed`, `opaque-signed`, `truncated` and `incomplete` say what a reader has to know.
- `.msg` files are read by NetIndex's own code instead of a library for that format, so the package brings only MimeKit.Core beside what NetIndex uses anyway. That code was compared with two libraries on generated files; it has not been tried on files that Outlook itself saved.
- `NetIndexDocumentLoadException` in `NetIndex.Core.Abstractions`, with a `Reason` (`Malformed`, `TooLarge`, `UnsupportedCharset`, `UnsupportedContent`): the one error for a file that cannot be read. The existing loaders do not use it and behave as before. NOUNS.md extends nouns 11 (Loader) and 20 (Exception).
- `THIRD-PARTY-NOTICES.md` lists every package that `NetIndex.Ingestion.Mail` brings, with its version and licence, and the one that only its tests use. A test holds the list and the restored packages together.

## [0.9.8] - 2026-12-02

### Added

- `IChatClient.CompleteAsync(ChatTurnRequest, cancellationToken)`: one turn of a conversation with tool calling and a caller-supplied system prompt. The caller offers tools as `ToolDefinition` values (name, description, JSON Schema sent unchanged); the model's requests come back as typed `ToolCall` values (id, name, JSON-object arguments) on the returned `ChatTurn`. The engine never executes a tool: the caller runs the calls and sends the turn back with its `ToolResult` values as a `ToolStep` in `ChatTurnRequest.Steps`, until a turn has no tool call. Bounding the loop stays with the caller.
- A malformed tool call (no name, a tool that was not offered, arguments that are not a JSON object; on Azure OpenAI also no id or a repeated id) fails the whole turn with `NetIndexProviderException`, `ErrorCode` `ToolCall.MalformedErrorCode` (`malformed_tool_call`), not retryable. It is never skipped. A reply with neither text nor a tool call fails with `empty_response`, as `GenerateAsync` does.
- `ChatTurnRequest`, `ChatTurn`, `ToolDefinition`, `ToolCall`, `ToolResult` and `ToolStep` in `NetIndex.Core.Abstractions` validate on construction (`ArgumentException`): tool names `^[a-zA-Z0-9_-]{1,64}$` and unique per request, a non-blank system prompt, and every call of a step answered exactly once. NOUNS.md registers them as nouns 22 (Tool) and 23 (Turn).
- `NetIndex.Providers.Ollama` and `NetIndex.Providers.AzureOpenAI` implement `CompleteAsync`. Ollama posts one non-streaming request to `/api/chat` and, since Ollama issues no ids, assigns `call_{step}_{index}`; Azure OpenAI sends function tools through the SDK and keeps Azure's ids. Both pass one shared contract suite (`ChatToolContractSuite` in `tests/NetIndex.Testing.Common`), run at the HTTP wire level, including a model that returns no tool call and malformed calls.
- `OllamaChatOptions.SystemPrompt` and `AzureOpenAIChatOptions.SystemPrompt` (default `null`): when set, replaces the built-in system prompt on `GenerateAsync`, `GenerateStreamingAsync` and `CompleteAsync`. `ChatTurnRequest.SystemPrompt` takes precedence over it. A blank value fails options validation.

### Changed

- Nothing for existing callers: without the new option and method, every request is the one 0.9.7 sends. `IChatClient.CompleteAsync` has a default implementation, so custom chat clients and test doubles keep compiling: it serves a request without a system prompt, tools or steps through `GenerateAsync`, and FAILS CLOSED otherwise with `NetIndexConfigurationException` rather than drop them. `NetIndex.Providers.OpenAI` and the in-memory chat client use that default in this release. `FinishReason` is unchanged: a turn that requested tools reports `FinishReason.Stop`; test `ChatTurn.ToolCalls`.

## [0.9.7] - 2026-12-02

### Added

- `NetIndex.Storage.Pgvector`: `PgvectorVectorStore.ProvisionAsync(connectionString, dimensions, recreateIfEmpty = false, cancellationToken)` creates, once, with a connection that may create, exactly what first use creates: the `vector` extension when it is missing, `rag_chunks` and its two indexes. It is idempotent. When the table exists with another vector size it fails with `NetIndexConfigurationException`; with `recreateIfEmpty: true` it drops and re-creates the table at the new size, in one locked transaction, only when it holds no rows.
- `PgvectorOptions.ProvisionOnFirstUse` (default `true`). Set to `false`, the store runs on a role that holds only `SELECT`, `INSERT`, `UPDATE` and `DELETE` on `rag_chunks`, `USAGE` on its sequence and `USAGE` on its schema: it issues no `CREATE`, `ALTER` or `DROP`, and on first use only checks the catalog. A missing table, one without a `vector` `embedding` column, or one of another vector size fails first use with `NetIndexConfigurationException` that names the cause and asks for `ProvisionAsync`; the store then recovers on its own once provisioning has run.

### Changed

- First-use creation and `ProvisionAsync` share one table definition and issue the same statements. The default (`ProvisionOnFirstUse = true`) behaves as in 0.9.6.
- The pgvector permission-denied error during first use now covers the table and its indexes as well as the extension, and points at `ProvisionAsync` and `ProvisionOnFirstUse`. The dimension-mismatch message points at `ProvisionAsync(..., recreateIfEmpty: true)`. Exception types are unchanged.

## [0.9.6] - 2026-11-01

### Added

- `INetIndexPipeline.DeleteAsync(documentId)`: tenant-safe document removal. It authorizes first through `ITenantResolver` (span `netindex.delete`, log events `DeleteSucceeded` 1004 / `DeleteFailed` 1104), rejects a blank id before any store call, and removes only the current tenant's chunks; a null or blank tenant from the resolver is denied (`BlankTenantId`). Another tenant's chunks, tenantless chunks and a missing id are a silent no-op, so deleting is idempotent and the delete itself reveals nothing about other tenants' ids. Document ids stay one global namespace, so hosts must still mint opaque, tenant-unique ids.
- `IVectorStore.DeleteDocumentAsync(documentId, tenantId)`: atomic, tenant-scoped delete implemented by the in-memory (both), SQLite and pgvector stores; serialized with `ReplaceDocumentAsync` of the same id. The default implementation fails closed with `NetIndexConfigurationException`, so a custom store never silently falls back to the unscoped `DeleteAsync`. The unscoped `IVectorStore.DeleteAsync` is unchanged (its remarks now point to the tenant-safe path).
- `INetIndexPipeline.DeleteAsync` has a fail-closed default implementation (`NetIndexConfigurationException`), so existing custom pipeline implementations and test doubles keep compiling unchanged.

### Changed

- Adopted Open Core distribution strategy.
- Core repository license changed to Apache-2.0.
- Defined enterprise-only capabilities as commercial add-ons (RBAC, compliance auditing, managed hosting/UI, priority support).

## [0.9.5] - 2026-10-10

### Fixed

- `NetIndex.Providers.TextEmbeddingsInference`: any unexpected exception, and a response with `null` items, is now wrapped as a `NetIndexProviderException` (`unexpected_failure` / `invalid_response`) that counts as a breaker failure. Every admitted call ends in exactly one of success, failure or release, so a failed half-open probe can no longer leave the circuit open forever.
- The circuit breaker stamps each admission with a generation; outcomes from calls admitted before a state change are ignored (a late success no longer closes an open circuit, a late failure no longer frees the probe slot).
- The rerank URI is built with `Uri` composition, and `TeiRerankerOptionsValidator` rejects an `Endpoint` with a query or fragment.
- Redirects are no longer followed (`AllowAutoRedirect = false`): a 3xx surfaces as a non-retryable `http_3xx` instead of replaying the question and chunk text to another host.
- The `Tei.Rerank` activity now records failures (`ActivityStatusCode.Error` with the error code).

### Added

- `TeiRerankerOptions.RestrictToPrivateNetwork` (default `false`): a connect-time guard that resolves the host and connects only to loopback, RFC 1918, IPv6 unique-local or link-local addresses; otherwise it refuses with a retryable `non_private_address` before any request is sent.

## [0.9.4] - 2026-10-10

### Added

- `NetIndex.Providers.TextEmbeddingsInference`: an `IDocumentReranker` over the Text Embeddings Inference `POST /rerank` API (`UseTeiReranker`). Results are reordered by the cross-encoder score (ties keep input order) and carry that score; zero or one result is returned without a call.
- `TeiRerankerOptions`: `Endpoint`, `ConnectTimeout` (500 ms), `RequestTimeout` (5 s), `FailureThreshold` (3) and `BreakDuration` (30 s), validated at build.
- A hand-written circuit breaker (closed, open, half-open). While open, calls throw a retryable `TeiCircuitOpenException` without any network attempt. Failures surface as `NetIndexProviderException`; no `HttpRequestException` leaks.

## [0.9.3] - 2026-10-04

### Fixed

- Configured chunk sizes are now honoured. `UseChunking(...)` registers the configured `ChunkingOptions` and the pipeline passes them to the strategy; the pipeline previously always used 1000 / 200 / `"\n\n"`. Pipelines without `UseChunking` keep that fallback.
- No chunking strategy (fixed-size, semantic, recursive) emits a chunk longer than `ChunkSize` any more: oversized text is split at sentence, then whitespace, then hard character boundaries, with overlap preserved. Sizes are enforced as about 4 characters per token.
- Re-ingesting a shorter document no longer leaves stale chunks retrievable. `NetIndexPipeline.IngestAsync` now replaces the document's chunk set instead of upserting over it.
- Re-ingesting a document id held by another tenant is rejected with `NetIndexAuthorizationException` (`FailureReason = "CrossTenantDocumentCollision"`); nothing is written or deleted. Previously the other tenant's chunks were silently overwritten. A new chunk id that already exists under a different document or tenant is rejected the same way.
- `NetIndexPipeline.IngestAsync` now rejects a blank document id, a document with empty or whitespace-only content, or one that yields no non-blank chunks, with an `ArgumentException` before any store call; nothing is written or deleted. Removing a document stays an explicit `DeleteAsync`.
- `Semantic()` and `Recursive()` now validate their sizes like `FixedSize()` (size above zero and at most `int.MaxValue / 4`, overlap from zero up to below the size). An overlap that is not below the chunk size now throws instead of being silently reset to zero.
- The recursive strategy's semantic stage is reachable again and its output is normalized (fresh chunk ids, no embedding, `pending` document id, no metadata).

### Changed

- Breaking (pre-1.0): custom `IVectorStore` implementations used with the pipeline must implement `ReplaceDocumentAsync`. The default implementation fails closed with `NetIndexConfigurationException` and writes and deletes nothing.
- New public members: `IVectorStore.ReplaceDocumentAsync(documentId, chunks, ct)`, the static helpers `IVectorStore.ValidateReplacement` and `IVectorStore.CrossTenantCollision`, the constant `IVectorStore.CROSS_TENANT_DOCUMENT_COLLISION`, the `UseChunking()` no-argument overload, and the 9-argument `NetIndexPipeline` constructor taking `ChunkingOptions?`.
- The pgvector, SQLite and both in-memory stores override `ReplaceDocumentAsync` with one transaction or lock, which queries respect, and enforce the tenant check inside it. A mixed-tenant, foreign-document or duplicate-chunk-id replacement set throws `ArgumentException`.
- Document ids are one global namespace across tenants (chunk ids are `{documentId}_chunk_{i}`); multi-tenant hosts must mint opaque, tenant-unique document ids. Only `ReplaceDocumentAsync` (and therefore `IngestAsync`) enforces the cross-tenant check; `UpsertAsync` and `DeleteAsync` do not.
- Behaviour change: callers of `UseChunking()` or `UseChunking(c => ...)` now get the configured size, overlap and separator (defaults 512 / 64 / `"\n"`) instead of the forced 1000 / 200 / `"\n\n"`.
- `PgvectorVectorStore` now creates `idx_rag_chunks_document_id` on `rag_chunks (document_id)` at initialization, so replace and delete no longer scan the table.
- `SqliteVectorStore.QueryAsync` now shares the write lock so it never reads uncommitted state on the shared connection; queries no longer run concurrently with writes.

## [1.0.0] - 2026-Q3

### Added

- ✅ Core abstractions: `INetIndexBuilder`, `IVectorStore`, `IEmbeddingGenerator`, `IChatClient`
- ✅ Document ingestion: PDF, DOCX, Markdown support
- ✅ Local RAG: Ollama embeddings + SQLite vector storage
- ✅ Enterprise cloud: Azure OpenAI + pgvector
- ✅ Multi-tenancy: RBAC with claim-based filtering
- ✅ Observability: Structured logging + OpenTelemetry tracing
- ✅ Developer template: `dotnet new netindex`
- ✅ Zero-config defaults: `AddNetIndex()` with deny-all auth
- ✅ Ecosystem: Semantic Kernel plugin + SK integration
- ✅ RAG evaluation: Retrieval relevance + answer faithfulness metrics

### Security

- Deny-all authorization by default
- Fail-fast dimension mismatch validation
- Structured exception hierarchy with retry semantics

## [0.9.0] - 2026-Q2

### Added

- Repository scaffolding and build infrastructure
- Core abstractions frozen (interfaces, types, contracts)
- xUnit test suite with contract testing framework
- GitHub Actions CI/CD workflows

---

**NetIndex — Enterprise RAG for .NET 9**
