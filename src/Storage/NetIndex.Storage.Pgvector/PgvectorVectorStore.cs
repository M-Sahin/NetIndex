using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Pgvector;
using Pgvector.Npgsql;
using NetIndex.Core.Abstractions;
using NetIndex.Storage.Pgvector.Options;

namespace NetIndex.Storage.Pgvector;

/// <summary>Vector store backed by PostgreSQL with the pgvector extension for cosine similarity search.</summary>
public sealed class PgvectorVectorStore : IVectorStore, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly int _dimensions;
    private readonly bool _provisionOnFirstUse;
    private volatile bool _initialized;

    // 0 = live, 1 = disposed. Interlocked.CompareExchange gives atomic claim-once semantics.
    private int _disposeState;

    private readonly SemaphoreSlim _initLock = new(1, 1);

    /// <summary>
    /// Serializes concurrent write operations in-process.
    /// PostgreSQL handles concurrent writes natively via MVCC, but we mirror the parity pattern
    /// established by <c>SqliteVectorStore</c> for consistency. Revisit when contention is measurable.
    /// </summary>
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <inheritdoc />
    public int Dimensions => _dimensions;

    /// <summary>Initializes with the configured pgvector options.</summary>
    /// <param name="options">Resolved pgvector options.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <c>Dimensions</c> is zero or negative.</exception>
    public PgvectorVectorStore(IOptions<PgvectorOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var opt = options.Value;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            opt.Dimensions,
            $"{nameof(PgvectorOptions)}.{nameof(PgvectorOptions.Dimensions)}");
        _dimensions = opt.Dimensions;
        _provisionOnFirstUse = opt.ProvisionOnFirstUse;

        var builder = new NpgsqlDataSourceBuilder(opt.ConnectionString);
        builder.UseVector();
        _dataSource = builder.Build();
    }

    /// <inheritdoc />
    public async Task UpsertAsync(IEnumerable<RagChunk> chunks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ThrowIfDisposed();

        // Validate all chunks before opening any connection or transaction
        var chunkList = chunks.ToList();
        ValidateChunks(chunkList);

        if (chunkList.Count == 0)
        {
            return;
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            foreach (var chunk in chunkList)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await UpsertChunkAsync(chunk, connection, transaction, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (NetIndexStorageException)
        {
            throw;
        }
        catch (ObjectDisposedException) when (_disposeState != 0)
        {
            throw new ObjectDisposedException(nameof(PgvectorVectorStore));
        }
        catch (Exception ex)
        {
            throw WrapStorageException(ex, "Upsert");
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SearchResult<RagChunk>> QueryAsync(
        float[] queryVector,
        int top = 5,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queryVector);
        ThrowIfDisposed();

        // Dimension validation before top guard so invalid vectors are always rejected
        if (queryVector.Length != _dimensions)
        {
            throw new NetIndexConfigurationException(
                $"Query vector dimension mismatch: expected {_dimensions}, got {queryVector.Length}.",
                propertyName: "Dimensions",
                expectedValue: _dimensions,
                actualValue: queryVector.Length);
        }

        if (top <= 0)
        {
            yield break;
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        List<SearchResult<RagChunk>> results;
        try
        {
            results = await ExecuteQueryAsync(queryVector, top, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (NetIndexStorageException)
        {
            throw;
        }
        catch (ObjectDisposedException) when (_disposeState != 0)
        {
            throw new ObjectDisposedException(nameof(PgvectorVectorStore));
        }
        catch (Exception ex)
        {
            throw WrapStorageException(ex, "Query");
        }

        foreach (var result in results)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return result;
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string documentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM rag_chunks WHERE document_id = @documentId";
            cmd.Parameters.AddWithValue("documentId", documentId);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException) when (_disposeState != 0)
        {
            throw new ObjectDisposedException(nameof(PgvectorVectorStore));
        }
        catch (Exception ex)
        {
            throw WrapStorageException(ex, "Delete", documentId);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task DeleteDocumentAsync(string documentId, string tenantId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            // Same lock key as ReplaceDocumentAsync: a concurrent replace and delete of one id serialize.
            await using (var lockCmd = connection.CreateCommand())
            {
                lockCmd.Transaction = transaction;
                lockCmd.CommandText = "SELECT pg_advisory_xact_lock(hashtextextended(@documentId, 0))";
                lockCmd.Parameters.AddWithValue("documentId", documentId);
                await lockCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // A NULL or missing tenant tag yields NULL = @tenant, which never matches.
            await using (var deleteCmd = connection.CreateCommand())
            {
                deleteCmd.Transaction = transaction;
                deleteCmd.CommandText = """
                    DELETE FROM rag_chunks
                    WHERE document_id = @documentId
                      AND (metadata_json::jsonb ->> @tenantKey) = @tenant
                    """;
                deleteCmd.Parameters.AddWithValue("documentId", documentId);
                deleteCmd.Parameters.AddWithValue("tenantKey", RagChunkMetadata.TenantId);
                deleteCmd.Parameters.AddWithValue("tenant", tenantId);
                await deleteCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException) when (_disposeState != 0)
        {
            throw new ObjectDisposedException(nameof(PgvectorVectorStore));
        }
        catch (Exception ex)
        {
            throw WrapStorageException(ex, "Delete", documentId);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task ReplaceDocumentAsync(
        string documentId,
        IEnumerable<RagChunk> chunks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ThrowIfDisposed();

        var chunkList = chunks.ToList();
        var newTenant = IVectorStore.ValidateReplacement(documentId, chunkList);
        ValidateChunks(chunkList);

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            // Serialize replaces of the same document across processes (covers the no-existing-rows case).
            await using (var lockCmd = connection.CreateCommand())
            {
                lockCmd.Transaction = transaction;
                lockCmd.CommandText = "SELECT pg_advisory_xact_lock(hashtextextended(@documentId, 0))";
                lockCmd.Parameters.AddWithValue("documentId", documentId);
                await lockCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // Fail closed: any existing chunk of this document with a different (or missing) tenant tag rejects the replace.
            long foreign;
            await using (var checkCmd = connection.CreateCommand())
            {
                checkCmd.Transaction = transaction;
                checkCmd.CommandText = """
                    SELECT COUNT(*) FROM rag_chunks
                    WHERE (document_id = @documentId OR chunk_id = ANY(@chunkIds))
                      AND (document_id <> @documentId
                           OR (metadata_json::jsonb ->> @tenantKey) IS DISTINCT FROM @tenant)
                    """;
                checkCmd.Parameters.AddWithValue("documentId", documentId);
                checkCmd.Parameters.AddWithValue("tenantKey", RagChunkMetadata.TenantId);
                checkCmd.Parameters.Add(new NpgsqlParameter("chunkIds", NpgsqlDbType.Array | NpgsqlDbType.Text)
                {
                    Value = chunkList.Select(c => c.Id).ToArray(),
                });
                checkCmd.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Text)
                {
                    Value = (object?)newTenant ?? DBNull.Value,
                });
                foreign = Convert.ToInt64(await checkCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            }

            if (foreign > 0)
            {
                throw IVectorStore.CrossTenantCollision(documentId, newTenant);
            }

            await using (var deleteCmd = connection.CreateCommand())
            {
                deleteCmd.Transaction = transaction;
                deleteCmd.CommandText = "DELETE FROM rag_chunks WHERE document_id = @documentId";
                deleteCmd.Parameters.AddWithValue("documentId", documentId);
                await deleteCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var chunk in chunkList)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await UpsertChunkAsync(chunk, connection, transaction, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (NetIndexException)
        {
            throw;
        }
        catch (ObjectDisposedException) when (_disposeState != 0)
        {
            throw new ObjectDisposedException(nameof(PgvectorVectorStore));
        }
        catch (Exception ex)
        {
            throw WrapStorageException(ex, "Replace", documentId);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void ValidateChunks(IReadOnlyList<RagChunk> chunkList)
    {
        foreach (var chunk in chunkList)
        {
            ArgumentNullException.ThrowIfNull(chunk);
            ArgumentException.ThrowIfNullOrWhiteSpace(chunk.Id, nameof(chunk.Id));
            ArgumentException.ThrowIfNullOrWhiteSpace(chunk.DocumentId, nameof(chunk.DocumentId));
            ArgumentNullException.ThrowIfNull(chunk.Text, nameof(chunk.Text));
            if (chunk.Embedding is null)
            {
                throw new NetIndexStorageException(
                    "Chunk embedding is required for upsert.",
                    "PgvectorVectorStore",
                    "Upsert",
                    chunk.DocumentId);
            }

            if (chunk.Embedding.Length != _dimensions)
            {
                throw new NetIndexConfigurationException(
                    $"Embedding dimension mismatch: expected {_dimensions}, got {chunk.Embedding.Length}. " +
                    $"Ensure PgvectorOptions.Dimensions matches IEmbeddingGenerator.Dimensions.",
                    propertyName: "Dimensions",
                    expectedValue: _dimensions,
                    actualValue: chunk.Embedding.Length);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposeState, 1, 0) != 0)
        {
            return;
        }

        try
        {
            await _dataSource.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _initLock.Dispose();
            _writeLock.Dispose();
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposeState != 0)
        {
            throw new ObjectDisposedException(nameof(PgvectorVectorStore));
        }
    }

    /// <summary>
    /// Creates what the store needs, once, on a connection whose role may create it: the <c>vector</c> extension when it
    /// is missing, the <c>rag_chunks</c> table and its indexes. These are the very statements the store issues on first
    /// use while <see cref="PgvectorOptions.ProvisionOnFirstUse"/> is <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Run it with an administrator (or schema owner) connection before an application whose role holds data rights only
    /// starts with <see cref="PgvectorOptions.ProvisionOnFirstUse"/> set to <see langword="false"/>. It is idempotent:
    /// against a provisioned database it changes nothing and does not fail.
    /// </para>
    /// <para>
    /// The table is created in the first schema of the connection's search path, as on first use, so provision with the
    /// search path the application connects with. Grants to the application's role are the caller's to make.
    /// </para>
    /// </remarks>
    /// <param name="connectionString">A connection whose role may create the table and its indexes, and the
    /// <c>vector</c> extension when it is not installed yet.</param>
    /// <param name="dimensions">The embedding dimension count; the same value as <see cref="PgvectorOptions.Dimensions"/>.</param>
    /// <param name="recreateIfEmpty">
    /// What to do when <c>rag_chunks</c> already exists with another vector size. <see langword="false"/> (the default)
    /// fails. <see langword="true"/> drops the table and creates it at <paramref name="dimensions"/>, but only when it holds
    /// no rows; grants on the dropped table go with it and must be made again.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the extension, the table and its indexes exist.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="connectionString"/> is null or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="dimensions"/> is zero or negative.</exception>
    /// <exception cref="NetIndexConfigurationException">
    /// Thrown when <c>rag_chunks</c> exists with another vector size and <paramref name="recreateIfEmpty"/> is
    /// <see langword="false"/>, or the table holds rows. Nothing is changed.
    /// </exception>
    /// <exception cref="NetIndexStorageException">Thrown when PostgreSQL refuses or fails, for example when the role may not create.</exception>
    public static async Task ProvisionAsync(
        string connectionString,
        int dimensions,
        bool recreateIfEmpty = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dimensions);

        var builder = new NpgsqlDataSourceBuilder(connectionString);
        builder.UseVector();
        var dataSource = builder.Build();
        await using (dataSource.ConfigureAwait(false))
        {
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                await ProvisionSchemaAsync(connection, dimensions, recreateIfEmpty, cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                throw PermissionDenied(ex, "Provision");
            }
            catch (NetIndexException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw WrapStorageException(ex, "Provision");
            }
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            await InitializeSchemaAsync(ct).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task InitializeSchemaAsync(CancellationToken ct)
    {
        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);

            if (_provisionOnFirstUse)
            {
                await ProvisionSchemaAsync(connection, _dimensions, recreateIfEmpty: false, ct).ConfigureAwait(false);
            }
            else
            {
                // Reads the catalog only: no CREATE, ALTER or DROP is ever issued on this path.
                await VerifySchemaAsync(connection, _dimensions, ct).ConfigureAwait(false);

                // The type catalog may predate provisioning (an earlier first use failed); refresh so
                // Pgvector.Vector parameters can be bound.
                await connection.ReloadTypesAsync().ConfigureAwait(false);
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            throw PermissionDenied(ex, "Initialize");
        }
        catch (NetIndexConfigurationException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not NetIndexStorageException)
        {
            throw WrapStorageException(ex, "Initialize");
        }
    }

    // ---- Schema definition: the single source for first-use creation and ProvisionAsync ----

    private const string CreateExtensionSql = "CREATE EXTENSION IF NOT EXISTS vector";

    // ReplaceDocumentAsync and DeleteAsync look chunks up by document_id.
    private const string CreateDocumentIdIndexSql =
        "CREATE INDEX IF NOT EXISTS idx_rag_chunks_document_id ON rag_chunks (document_id)";

    private const string CreateEmbeddingIndexSql = """
        CREATE INDEX IF NOT EXISTS idx_rag_chunks_embedding
        ON rag_chunks USING hnsw (embedding vector_cosine_ops)
        """;

    private static string CreateTableSql(int dimensions) => $"""
        CREATE TABLE IF NOT EXISTS rag_chunks (
            id            SERIAL PRIMARY KEY,
            chunk_id      TEXT UNIQUE NOT NULL,
            document_id   TEXT NOT NULL,
            text_content  TEXT NOT NULL,
            metadata_json TEXT,
            embedding     vector({dimensions})
        )
        """;

    /// <summary>Issues the schema statements. Shared by first-use creation and <see cref="ProvisionAsync"/>.</summary>
    private static async Task ProvisionSchemaAsync(
        NpgsqlConnection connection,
        int dimensions,
        bool recreateIfEmpty,
        CancellationToken ct)
    {
        await ExecuteAsync(connection, null, CreateExtensionSql, ct).ConfigureAwait(false);

        // The data source's type catalog was snapshotted when this connection opened —
        // possibly before the vector extension existed. Refresh so Pgvector.Vector parameters can be bound.
        await connection.ReloadTypesAsync().ConfigureAwait(false);

        await ExecuteAsync(connection, null, CreateTableSql(dimensions), ct).ConfigureAwait(false);

        // Guards against deploying a different Dimensions value against an already-initialized schema.
        var storedDimensions = await ReadStoredDimensionsAsync(connection, ct).ConfigureAwait(false);
        if (storedDimensions is { } stored && stored != dimensions)
        {
            if (!recreateIfEmpty)
            {
                throw DimensionMismatch(stored, dimensions);
            }

            await RecreateEmptyTableAsync(connection, dimensions, stored, ct).ConfigureAwait(false);
        }

        await ExecuteAsync(connection, null, CreateDocumentIdIndexSql, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, null, CreateEmbeddingIndexSql, ct).ConfigureAwait(false);
    }

    /// <summary>Drops and re-creates <c>rag_chunks</c> at a new size, in one transaction, only while it holds no rows.</summary>
    private static async Task RecreateEmptyTableAsync(
        NpgsqlConnection connection,
        int dimensions,
        int storedDimensions,
        CancellationToken ct)
    {
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Blocks concurrent writers until commit, so no row can arrive between the check and the drop.
        await ExecuteAsync(connection, transaction, "LOCK TABLE rag_chunks IN ACCESS EXCLUSIVE MODE", ct).ConfigureAwait(false);

        bool hasRows;
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM rag_chunks)";
            hasRows = (bool)(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        }

        if (hasRows)
        {
            throw new NetIndexConfigurationException(
                $"The 'rag_chunks' table holds rows embedded with {storedDimensions} dimensions, so it is not re-created " +
                $"at {dimensions}. Keep Dimensions at {storedDimensions}, or remove the rows (and re-ingest at the new size) first.",
                propertyName: nameof(PgvectorOptions.Dimensions),
                expectedValue: storedDimensions,
                actualValue: dimensions);
        }

        await ExecuteAsync(connection, transaction, "DROP TABLE rag_chunks", ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, CreateTableSql(dimensions), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks, from the catalog alone, that <c>rag_chunks</c> exists with a <c>vector</c> column of the configured size.
    /// </summary>
    private static async Task VerifySchemaAsync(NpgsqlConnection connection, int dimensions, CancellationToken ct)
    {
        bool tableFound;
        string? columnType;
        int columnTypmod;
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT c.oid IS NOT NULL, t.typname::text, a.atttypmod
                FROM (SELECT to_regclass('rag_chunks') AS oid) AS c
                LEFT JOIN pg_catalog.pg_attribute AS a
                       ON a.attrelid = c.oid AND a.attname = 'embedding' AND a.attnum > 0 AND NOT a.attisdropped
                LEFT JOIN pg_catalog.pg_type AS t ON t.oid = a.atttypid
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await reader.ReadAsync(ct).ConfigureAwait(false);
            tableFound = reader.GetBoolean(0);
            columnType = await reader.IsDBNullAsync(1, ct).ConfigureAwait(false) ? null : reader.GetString(1);
            columnTypmod = await reader.IsDBNullAsync(2, ct).ConfigureAwait(false) ? -1 : reader.GetInt32(2);
        }

        if (!tableFound)
        {
            throw NotProvisioned(
                "The 'rag_chunks' table was not found (or is not visible to this role: check USAGE on its schema and the search path)",
                dimensions);
        }

        if (!string.Equals(columnType, "vector", StringComparison.Ordinal))
        {
            throw NotProvisioned(
                "The 'rag_chunks' table has no 'embedding' column of type vector",
                dimensions);
        }

        // pgvector stores the raw dimension in atttypmod; -1 means a vector column without a declared size.
        if (columnTypmod != -1 && columnTypmod != dimensions)
        {
            throw DimensionMismatch(columnTypmod, dimensions);
        }
    }

    private static async Task<int?> ReadStoredDimensionsAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT atttypmod
            FROM pg_attribute
            WHERE attrelid = 'rag_chunks'::regclass
              AND attname = 'embedding'
              AND attnum > 0
            """;
        var atttypmod = (int?)await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);

        // pgvector stores the raw dimension in atttypmod (see vector_typmod_in in pgvector source); -1 means none declared.
        return atttypmod is { } value && value != -1 ? value : null;
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string sql,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static NetIndexConfigurationException DimensionMismatch(int storedDimensions, int configuredDimensions) =>
        new(
            $"PgvectorOptions.Dimensions mismatch: store was initialized with {storedDimensions} dimensions " +
            $"but is now configured with {configuredDimensions}. " +
            $"To change the size of an empty 'rag_chunks' table, run PgvectorVectorStore.ProvisionAsync with " +
            $"recreateIfEmpty: true on a connection that may create it; a table that holds rows is never re-created.",
            propertyName: nameof(PgvectorOptions.Dimensions),
            expectedValue: storedDimensions,
            actualValue: configuredDimensions);

    private static NetIndexConfigurationException NotProvisioned(string cause, int dimensions) =>
        new(
            $"{cause}. PgvectorOptions.ProvisionOnFirstUse is false, so the store does not create or change it: " +
            $"run PgvectorVectorStore.ProvisionAsync once (dimensions: {dimensions}) on a connection that may create the table, " +
            $"then grant this role SELECT, INSERT, UPDATE and DELETE on it and USAGE on its sequence and schema.",
            propertyName: nameof(PgvectorOptions.ProvisionOnFirstUse),
            expectedValue: "rag_chunks",
            actualValue: null);

    private static NetIndexStorageException PermissionDenied(PostgresException ex, string operation) =>
        new(
            $"Permission denied while creating the pgvector schema (the 'vector' extension, the 'rag_chunks' table " +
            $"or its indexes): {ex.MessageText}. " +
            (operation == "Provision"
                ? "Provision with a role that may create them; a database administrator can install the extension " +
                  "beforehand with 'CREATE EXTENSION vector'."
                : "Run PgvectorVectorStore.ProvisionAsync once on a connection that may create them, then set " +
                  "PgvectorOptions.ProvisionOnFirstUse to false to run on a role with data rights only."),
            "PgvectorVectorStore",
            operation,
            null,
            ex);


    private async Task UpsertChunkAsync(
        RagChunk chunk,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken ct)
    {
        var metaJson = chunk.Metadata is null ? null : JsonSerializer.Serialize(chunk.Metadata);
        var embedding = new Vector(chunk.Embedding!);

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO rag_chunks (chunk_id, document_id, text_content, metadata_json, embedding)
            VALUES (@chunkId, @documentId, @textContent, @metadataJson, @embedding)
            ON CONFLICT (chunk_id) DO UPDATE SET
                document_id   = EXCLUDED.document_id,
                text_content  = EXCLUDED.text_content,
                metadata_json = EXCLUDED.metadata_json,
                embedding     = EXCLUDED.embedding
            """;
        cmd.Parameters.AddWithValue("chunkId", chunk.Id);
        cmd.Parameters.AddWithValue("documentId", chunk.DocumentId);
        cmd.Parameters.AddWithValue("textContent", chunk.Text);
        cmd.Parameters.AddWithValue("metadataJson", (object?)metaJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("embedding", embedding);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<List<SearchResult<RagChunk>>> ExecuteQueryAsync(
        float[] queryVector, int top, CancellationToken ct)
    {
        var queryVec = new Vector(queryVector);
        var results = new List<SearchResult<RagChunk>>();

        await using var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT chunk_id, document_id, text_content, metadata_json,
                   1 - (embedding <=> @queryVec) AS score
            FROM rag_chunks
            ORDER BY embedding <=> @queryVec
            LIMIT @top
            """;
        cmd.Parameters.AddWithValue("queryVec", queryVec);
        cmd.Parameters.AddWithValue("top", top);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var chunkId = reader.GetString(0);
            var documentId = reader.GetString(1);
            var text = reader.GetString(2);
            var metaJson = await reader.IsDBNullAsync(3, ct).ConfigureAwait(false) ? null : reader.GetString(3);
            var score = (float)reader.GetDouble(4);

            IReadOnlyDictionary<string, string>? metadata = null;
            if (metaJson is not null)
            {
                var deserialized = JsonSerializer.Deserialize<Dictionary<string, string>>(metaJson);
                metadata = deserialized ?? throw new JsonException(
                    $"Metadata JSON for chunk '{chunkId}' deserialized to null unexpectedly.");
            }

            var chunk = new RagChunk(chunkId, text, null, documentId, metadata);
            results.Add(new SearchResult<RagChunk>(chunk, score, documentId));
        }

        return results;
    }

    private static NetIndexStorageException WrapStorageException(Exception ex, string operation, string? documentId = null)
    {
        var message = ex is JsonException
            ? $"JSON metadata error during {operation.ToLowerInvariant()}: {ex.Message}"
            : $"PostgreSQL {operation.ToLowerInvariant()} failed: {ex.Message}";
        return new NetIndexStorageException(message, "PgvectorVectorStore", operation, documentId, ex);
    }
}
