using FluentAssertions;
using NetIndex.Core.Abstractions;
using NetIndex.Storage.Pgvector.Options;
using NetIndex.Storage.Pgvector.Tests.Fixtures;
using NetIndex.Testing.Common;
using Npgsql;
using Xunit;

namespace NetIndex.Storage.Pgvector.Tests;

/// <summary>
/// Tests for <see cref="PgvectorVectorStore.ProvisionAsync"/> and <see cref="PgvectorOptions.ProvisionOnFirstUse"/>:
/// provisioning once with an administrator connection, and running the store without schema rights.
/// Each test works in its own database in the shared container.
/// </summary>
[Collection(TestingConstants.Collections.Pgvector)]
public class PgvectorProvisioningTests
{
    private const int OtherDimensions = 8;

    private const string ExtensionCountSql = "SELECT count(*) FROM pg_extension WHERE extname = 'vector'";
    private const string TableOidSql = "SELECT coalesce(to_regclass('rag_chunks')::oid::bigint, 0)";
    private const string RowCountSql = "SELECT count(*) FROM rag_chunks";
    private const string StoredDimensionsSql = """
        SELECT atttypmod FROM pg_attribute
        WHERE attrelid = 'rag_chunks'::regclass AND attname = 'embedding' AND attnum > 0
        """;

    // Everything provisioning or first use can create: the extension, the table's columns and defaults,
    // its constraints, its indexes and its sequence.
    private const string SchemaSnapshotSql = """
        SELECT 'extension ' || extname FROM pg_extension WHERE extname = 'vector'
        UNION ALL
        SELECT 'column ' || a.attname || ' ' || format_type(a.atttypid, a.atttypmod)
               || CASE WHEN a.attnotnull THEN ' not null' ELSE '' END
               || coalesce(' default ' || pg_get_expr(d.adbin, d.adrelid), '')
        FROM pg_attribute AS a
        LEFT JOIN pg_attrdef AS d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
        WHERE a.attrelid = to_regclass('rag_chunks') AND a.attnum > 0 AND NOT a.attisdropped
        UNION ALL
        SELECT 'constraint ' || conname || ' ' || pg_get_constraintdef(oid)
        FROM pg_constraint WHERE conrelid = to_regclass('rag_chunks')
        UNION ALL
        SELECT 'index ' || pg_get_indexdef(indexrelid) FROM pg_index WHERE indrelid = to_regclass('rag_chunks')
        UNION ALL
        SELECT 'sequence ' || relname FROM pg_class WHERE relkind = 'S' AND relnamespace = 'public'::regnamespace
        """;

    private readonly PostgresFixture _fixture;

    /// <summary>Initializes with the shared <see cref="PostgresFixture"/>.</summary>
    /// <param name="fixture">The fixture providing the container.</param>
    public PgvectorProvisioningTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    // ---- AC1: provisioning can be run on its own ----

    /// <summary>On an empty database, provisioning creates exactly what first use creates, extension included.</summary>
    [Fact]
    public async Task ProvisionAsync_EmptyDatabase_CreatesExactlyWhatFirstUseCreatesAsync()
    {
        var provisioned = await _fixture.CreateDatabaseAsync();
        var firstUse = await _fixture.CreateDatabaseAsync();
        (await PostgresFixture.ScalarAsync<long>(provisioned, ExtensionCountSql)).Should().Be(0, "the extension starts missing");

        await PgvectorVectorStore.ProvisionAsync(provisioned, PostgresFixture.TestDimensions);
        await using (var store = PostgresFixture.CreateStore(firstUse, PostgresFixture.TestDimensions, provisionOnFirstUse: true))
        {
            await store.DeleteAsync("__warmup__");
        }

        var expected = await SnapshotAsync(firstUse);
        var actual = await SnapshotAsync(provisioned);
        actual.Should().Equal(expected);
        actual.Should().Contain("extension vector")
            .And.Contain("column embedding vector(4)")
            .And.Contain(entry => entry.StartsWith("index ", StringComparison.Ordinal) && entry.Contains("hnsw", StringComparison.Ordinal))
            .And.Contain(entry => entry.StartsWith("index ", StringComparison.Ordinal) && entry.Contains("(document_id)", StringComparison.Ordinal));
    }

    /// <summary>Running provisioning again changes nothing and keeps the rows, with or without the recreate flag.</summary>
    [Fact]
    public async Task ProvisionAsync_RunAgain_ChangesNothingAsync()
    {
        var database = await _fixture.CreateDatabaseAsync();
        await PgvectorVectorStore.ProvisionAsync(database, PostgresFixture.TestDimensions);
        await UpsertOneAsync(database, PostgresFixture.TestDimensions);
        var snapshot = await SnapshotAsync(database);
        var tableOid = await PostgresFixture.ScalarAsync<long>(database, TableOidSql);

        await PgvectorVectorStore.ProvisionAsync(database, PostgresFixture.TestDimensions);
        await PgvectorVectorStore.ProvisionAsync(database, PostgresFixture.TestDimensions, recreateIfEmpty: true);

        (await SnapshotAsync(database)).Should().Equal(snapshot);
        (await PostgresFixture.ScalarAsync<long>(database, TableOidSql)).Should().Be(tableOid);
        (await PostgresFixture.ScalarAsync<long>(database, RowCountSql)).Should().Be(1);
    }

    /// <summary>A table of another vector size fails with the typed configuration error and is left as it was.</summary>
    [Fact]
    public async Task ProvisionAsync_OtherVectorSize_ThrowsConfigurationErrorAndChangesNothingAsync()
    {
        var database = await _fixture.CreateDatabaseAsync();
        await PgvectorVectorStore.ProvisionAsync(database, PostgresFixture.TestDimensions);
        var tableOid = await PostgresFixture.ScalarAsync<long>(database, TableOidSql);

        var act = () => PgvectorVectorStore.ProvisionAsync(database, OtherDimensions);

        var thrown = await act.Should().ThrowAsync<NetIndexConfigurationException>();
        thrown.Which.PropertyName.Should().Be(nameof(PgvectorOptions.Dimensions));
        thrown.Which.ExpectedValue.Should().Be(PostgresFixture.TestDimensions);
        thrown.Which.ActualValue.Should().Be(OtherDimensions);
        thrown.Which.Message.Should().Contain("recreateIfEmpty");
        (await PostgresFixture.ScalarAsync<int>(database, StoredDimensionsSql)).Should().Be(PostgresFixture.TestDimensions);
        (await PostgresFixture.ScalarAsync<long>(database, TableOidSql)).Should().Be(tableOid);
    }

    /// <summary>Asked to, provisioning re-creates an empty table at the new size, indexes included.</summary>
    [Fact]
    public async Task ProvisionAsync_RecreateIfEmpty_EmptyTable_RecreatesAtTheNewSizeAsync()
    {
        var database = await _fixture.CreateDatabaseAsync();
        var reference = await _fixture.CreateDatabaseAsync();
        await PgvectorVectorStore.ProvisionAsync(database, PostgresFixture.TestDimensions);
        await PgvectorVectorStore.ProvisionAsync(reference, OtherDimensions);

        await PgvectorVectorStore.ProvisionAsync(database, OtherDimensions, recreateIfEmpty: true);

        (await PostgresFixture.ScalarAsync<int>(database, StoredDimensionsSql)).Should().Be(OtherDimensions);
        (await SnapshotAsync(database)).Should().Equal(await SnapshotAsync(reference));
        await UpsertOneAsync(database, OtherDimensions);
        (await PostgresFixture.ScalarAsync<long>(database, RowCountSql)).Should().Be(1);
    }

    /// <summary>A table that holds rows is never re-created: the typed error, and the rows stay.</summary>
    [Fact]
    public async Task ProvisionAsync_RecreateIfEmpty_TableWithRows_ThrowsAndKeepsTheRowsAsync()
    {
        var database = await _fixture.CreateDatabaseAsync();
        await PgvectorVectorStore.ProvisionAsync(database, PostgresFixture.TestDimensions);
        await UpsertOneAsync(database, PostgresFixture.TestDimensions);
        var tableOid = await PostgresFixture.ScalarAsync<long>(database, TableOidSql);

        var act = () => PgvectorVectorStore.ProvisionAsync(database, OtherDimensions, recreateIfEmpty: true);

        var thrown = await act.Should().ThrowAsync<NetIndexConfigurationException>();
        thrown.Which.ExpectedValue.Should().Be(PostgresFixture.TestDimensions);
        thrown.Which.ActualValue.Should().Be(OtherDimensions);
        thrown.Which.Message.Should().Contain("holds rows");
        (await PostgresFixture.ScalarAsync<int>(database, StoredDimensionsSql)).Should().Be(PostgresFixture.TestDimensions);
        (await PostgresFixture.ScalarAsync<long>(database, TableOidSql)).Should().Be(tableOid);
        (await PostgresFixture.ScalarAsync<long>(database, RowCountSql)).Should().Be(1);
    }

    /// <summary>A role that may not create gets the typed storage error.</summary>
    [Fact]
    public async Task ProvisionAsync_RoleThatMayNotCreate_ThrowsStorageExceptionAsync()
    {
        var database = await _fixture.CreateDataRightsDatabaseAsync(forbidDdl: false);

        var act = () => PgvectorVectorStore.ProvisionAsync(database.RuntimeConnectionString, PostgresFixture.TestDimensions);

        var thrown = await act.Should().ThrowAsync<NetIndexStorageException>();
        thrown.Which.Operation.Should().Be("Provision");
        thrown.Which.Message.Should().Contain("Permission denied");
        thrown.Which.InnerException.Should().BeOfType<PostgresException>()
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    /// <summary>A blank connection string is rejected before any connection is made.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public Task ProvisionAsync_BlankConnectionString_ThrowsArgumentExceptionAsync(string? connectionString)
    {
        var act = () => PgvectorVectorStore.ProvisionAsync(connectionString!, PostgresFixture.TestDimensions);
        return act.Should().ThrowAsync<ArgumentException>();
    }

    /// <summary>Zero or negative dimensions are rejected before any connection is made.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public Task ProvisionAsync_NonPositiveDimensions_ThrowsArgumentOutOfRangeExceptionAsync(int dimensions)
    {
        var act = () => PgvectorVectorStore.ProvisionAsync("Host=localhost;Database=rag", dimensions);
        return act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    // ---- AC2: the store runs with data rights only (the contract suite runs in PgvectorDataRightsOnlyContractTests) ----

    /// <summary>The role the data-rights contract run uses holds data rights only, and owns nothing.</summary>
    [Fact]
    public async Task DataRightsRole_HoldsDataRightsOnlyAsync()
    {
        var admin = _fixture.DataRightsOnlyDatabase.AdminConnectionString;
        const string role = PostgresFixture.DataRightsRole;

        async Task<bool> CheckAsync(string expression) =>
            await PostgresFixture.ScalarAsync<bool>(admin, "SELECT " + expression);

        (await CheckAsync($"has_table_privilege('{role}', 'rag_chunks', 'SELECT, INSERT, UPDATE, DELETE')")).Should().BeTrue();
        (await CheckAsync($"has_sequence_privilege('{role}', 'rag_chunks_id_seq', 'USAGE')")).Should().BeTrue();
        (await CheckAsync($"has_schema_privilege('{role}', 'public', 'USAGE')")).Should().BeTrue();

        (await CheckAsync($"has_schema_privilege('{role}', 'public', 'CREATE')")).Should().BeFalse();
        (await CheckAsync($"has_database_privilege('{role}', current_database(), 'CREATE')")).Should().BeFalse();
        (await CheckAsync($"has_database_privilege('{role}', current_database(), 'TEMP')")).Should().BeFalse();
        (await CheckAsync($"has_table_privilege('{role}', 'rag_chunks', 'TRUNCATE')")).Should().BeFalse();
        (await CheckAsync($"has_table_privilege('{role}', 'rag_chunks', 'REFERENCES')")).Should().BeFalse();
        (await CheckAsync($"has_table_privilege('{role}', 'rag_chunks', 'TRIGGER')")).Should().BeFalse();
        (await CheckAsync($"(SELECT rolsuper OR rolcreatedb OR rolcreaterole FROM pg_roles WHERE rolname = '{role}')")).Should().BeFalse();
        (await CheckAsync($"pg_has_role('{role}', (SELECT relowner FROM pg_class WHERE oid = 'rag_chunks'::regclass), 'USAGE')"))
            .Should().BeFalse("the role neither owns the table nor is a member of its owner");
    }

    /// <summary>
    /// Negative control for the event trigger: DDL by the data-rights role is rejected even where Postgres would
    /// otherwise skip it (<c>IF NOT EXISTS</c> on an installed extension), so the contract run would catch any DDL.
    /// </summary>
    [Fact]
    public async Task ForbidDdlTrigger_RejectsDdlFromTheDataRightsRoleAsync()
    {
        var runtime = _fixture.DataRightsOnlyDatabase.RuntimeConnectionString;

        foreach (var statement in new[]
        {
            "CREATE EXTENSION IF NOT EXISTS vector",
            "CREATE INDEX IF NOT EXISTS idx_rag_chunks_document_id ON rag_chunks (document_id)",
            "ALTER TABLE rag_chunks ADD COLUMN probe int",
            "DROP TABLE IF EXISTS no_such_table",
        })
        {
            var act = () => PostgresFixture.ExecuteAsync(runtime, statement);
            (await act.Should().ThrowAsync<PostgresException>())
                .Which.MessageText.Should().Contain(PostgresFixture.ForbiddenDdlMarker, statement);
        }
    }

    /// <summary>
    /// The default store on a data-rights role fails (Postgres checks the right to create before "if not exists"),
    /// with a typed error that points at provisioning; the same role works once first-use creation is off.
    /// </summary>
    [Fact]
    public async Task DefaultMode_OnADataRightsRole_FailsWithAnErrorThatPointsAtProvisioningAsync()
    {
        var database = await _fixture.CreateDataRightsDatabaseAsync(forbidDdl: false);

        await using (var defaultStore = PostgresFixture.CreateStore(
            database.RuntimeConnectionString, PostgresFixture.TestDimensions, provisionOnFirstUse: true))
        {
            var act = () => defaultStore.DeleteAsync("doc");
            var thrown = await act.Should().ThrowAsync<NetIndexStorageException>();
            thrown.Which.Message.Should().Contain("Permission denied").And.Contain(nameof(PgvectorOptions.ProvisionOnFirstUse));
        }

        await using var dataRightsStore = PostgresFixture.CreateStore(
            database.RuntimeConnectionString, PostgresFixture.TestDimensions, provisionOnFirstUse: false);
        await dataRightsStore.UpsertAsync(new[] { Chunk(PostgresFixture.TestDimensions) });
        (await PostgresFixture.ScalarAsync<long>(database.AdminConnectionString, RowCountSql)).Should().Be(1);
    }

    // ---- AC3: missing or mismatched tables are a typed error ----

    /// <summary>
    /// With first-use creation off, a missing table fails every first use with the typed error, and the store creates
    /// nothing, even on a superuser connection that could.
    /// </summary>
    [Fact]
    public async Task NoProvisioning_MissingTable_ThrowsTypedErrorAndCreatesNothingAsync()
    {
        var database = await _fixture.CreateDatabaseAsync();
        await using var store = PostgresFixture.CreateStore(database, PostgresFixture.TestDimensions, provisionOnFirstUse: false);
        var vector = new float[PostgresFixture.TestDimensions];
        vector[0] = 1f;

        var attempts = new Func<Task>[]
        {
            () => store.DeleteAsync("doc"),
            () => store.DeleteDocumentAsync("doc", "tenant-a"),
            () => store.UpsertAsync(new[] { Chunk(PostgresFixture.TestDimensions) }),
            () => store.ReplaceDocumentAsync("doc", new[] { Chunk(PostgresFixture.TestDimensions) }),
            async () =>
            {
                await foreach (var _ in store.QueryAsync(vector, top: 3))
                {
                }
            },
        };

        foreach (var attempt in attempts)
        {
            var thrown = await attempt.Should().ThrowAsync<NetIndexConfigurationException>();
            thrown.Which.PropertyName.Should().Be(nameof(PgvectorOptions.ProvisionOnFirstUse));
            thrown.Which.Message.Should().Contain("'rag_chunks' table was not found").And.Contain("ProvisionAsync");
        }

        (await PostgresFixture.ScalarAsync<long>(database, TableOidSql)).Should().Be(0);
        (await PostgresFixture.ScalarAsync<long>(database, ExtensionCountSql)).Should().Be(0);
    }

    /// <summary>With first-use creation off, a table of another vector size is a typed error and is left unchanged.</summary>
    [Fact]
    public async Task NoProvisioning_OtherVectorSize_ThrowsTypedErrorAndChangesNothingAsync()
    {
        var database = await _fixture.CreateDatabaseAsync();
        await PgvectorVectorStore.ProvisionAsync(database, OtherDimensions);
        var snapshot = await SnapshotAsync(database);
        await using var store = PostgresFixture.CreateStore(database, PostgresFixture.TestDimensions, provisionOnFirstUse: false);

        var act = () => store.DeleteAsync("doc");

        var thrown = await act.Should().ThrowAsync<NetIndexConfigurationException>();
        thrown.Which.PropertyName.Should().Be(nameof(PgvectorOptions.Dimensions));
        thrown.Which.ExpectedValue.Should().Be(OtherDimensions);
        thrown.Which.ActualValue.Should().Be(PostgresFixture.TestDimensions);
        thrown.Which.Message.Should().Contain("ProvisionAsync");
        (await SnapshotAsync(database)).Should().Equal(snapshot);
    }

    /// <summary>With first-use creation off, a table without a vector 'embedding' column is a typed error.</summary>
    [Fact]
    public async Task NoProvisioning_TableWithoutVectorColumn_ThrowsTypedErrorAsync()
    {
        var database = await _fixture.CreateDatabaseAsync();
        await PostgresFixture.ExecuteAsync(database, "CREATE TABLE rag_chunks (id SERIAL PRIMARY KEY, embedding TEXT)");
        await using var store = PostgresFixture.CreateStore(database, PostgresFixture.TestDimensions, provisionOnFirstUse: false);

        var act = () => store.DeleteAsync("doc");

        (await act.Should().ThrowAsync<NetIndexConfigurationException>())
            .Which.Message.Should().Contain("no 'embedding' column of type vector").And.Contain("ProvisionAsync");
    }

    /// <summary>A failed first use is not remembered: once provisioning has run, the same store instance works.</summary>
    [Fact]
    public async Task NoProvisioning_ProvisionedAfterAFailedFirstUse_TheSameStoreRecoversAsync()
    {
        var database = await _fixture.CreateDatabaseAsync();
        await using var store = PostgresFixture.CreateStore(database, PostgresFixture.TestDimensions, provisionOnFirstUse: false);
        var first = () => store.DeleteAsync("doc");
        await first.Should().ThrowAsync<NetIndexConfigurationException>();

        await PgvectorVectorStore.ProvisionAsync(database, PostgresFixture.TestDimensions);

        var chunk = Chunk(PostgresFixture.TestDimensions);
        await store.UpsertAsync(new[] { chunk });
        var hits = new List<SearchResult<RagChunk>>();
        await foreach (var hit in store.QueryAsync(chunk.Embedding!, top: 1))
        {
            hits.Add(hit);
        }

        hits.Should().ContainSingle().Which.Item.Id.Should().Be(chunk.Id);
    }

    private static RagChunk Chunk(int dimensions)
    {
        var vector = new float[dimensions];
        vector[0] = 1f;
        return new RagChunk(
            "doc_chunk_0",
            "text",
            vector,
            "doc",
            new Dictionary<string, string> { [RagChunkMetadata.TenantId] = "tenant-a" });
    }

    private static async Task UpsertOneAsync(string connectionString, int dimensions)
    {
        await using var store = PostgresFixture.CreateStore(connectionString, dimensions, provisionOnFirstUse: false);
        await store.UpsertAsync(new[] { Chunk(dimensions) });
    }

    private static async Task<List<string>> SnapshotAsync(string connectionString)
    {
        var entries = new List<string>();
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = SchemaSnapshotSql;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            entries.Add(reader.GetString(0));
        }

        entries.Sort(StringComparer.Ordinal);
        return entries;
    }
}
