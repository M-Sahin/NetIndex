using Microsoft.Extensions.Options;
using NetIndex.Storage.Pgvector;
using NetIndex.Storage.Pgvector.Options;
using NetIndex.Testing.Common;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace NetIndex.Storage.Pgvector.Tests.Fixtures;

/// <summary>
/// xUnit fixture that spins up a Testcontainers PostgreSQL container with pgvector pre-installed
/// and provides a <see cref="PgvectorVectorStore"/> for each test.
/// </summary>
/// <remarks>
/// Besides the default store (one superuser connection, creating its table on first use), it provisions a second
/// database with <see cref="PgvectorVectorStore.ProvisionAsync"/> and runs <see cref="DataRightsOnlyStore"/> there as
/// <see cref="DataRightsRole"/>: a role that holds only SELECT, INSERT, UPDATE and DELETE on <c>rag_chunks</c>, USAGE on
/// its sequence and USAGE on its schema. An event trigger in that database rejects any CREATE, ALTER or DROP the role
/// issues, so a store that tried one would fail its tests.
/// </remarks>
public sealed class PostgresFixture : IAsyncLifetime, IResetable
{
    /// <summary>Dimensions used for all test vectors — kept small for fast test execution.</summary>
    public const int TestDimensions = 4;

    /// <summary>The login role that holds data rights only.</summary>
    public const string DataRightsRole = "netindex_data_rights";

    /// <summary>The text the DDL-forbidding event trigger raises.</summary>
    public const string ForbiddenDdlMarker = "netindex-test: DDL issued by the data-rights role";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("pgvector/pgvector:pg17").Build();

    // A per-run test value, never a real credential.
    private readonly string _dataRightsPassword = Guid.NewGuid().ToString("N");

    private PgvectorVectorStore? _store;
    private PgvectorVectorStore? _dataRightsOnlyStore;
    private DataRightsDatabase? _dataRightsDatabase;

    /// <summary>Gets the current <see cref="PgvectorVectorStore"/> under test.</summary>
    public PgvectorVectorStore Store => _store!;

    /// <summary>
    /// Gets a store with <see cref="PgvectorOptions.ProvisionOnFirstUse"/> set to <see langword="false"/>, connected as
    /// <see cref="DataRightsRole"/> to a database provisioned by an administrator.
    /// </summary>
    public PgvectorVectorStore DataRightsOnlyStore => _dataRightsOnlyStore!;

    /// <summary>Gets the database behind <see cref="DataRightsOnlyStore"/>.</summary>
    public DataRightsDatabase DataRightsOnlyDatabase => _dataRightsDatabase!;

    /// <summary>Gets the superuser connection string of the container's default database.</summary>
    public string AdminConnectionString => _container.GetConnectionString();

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        await _container.StartAsync().ConfigureAwait(false);
        _store = CreateStore(AdminConnectionString, TestDimensions, provisionOnFirstUse: true);
        // Trigger lazy schema initialization so ResetAsync's TRUNCATE has a table to target.
        // DeleteAsync is the only public method that always reaches EnsureInitializedAsync:
        // QueryAsync(top: 0) short-circuits before init, and UpsertAsync(empty) early-returns before init.
        await _store.DeleteAsync("__warmup__", CancellationToken.None).ConfigureAwait(false);

        await ExecuteAsync(
            AdminConnectionString,
            $"CREATE ROLE {DataRightsRole} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE PASSWORD '{_dataRightsPassword}'")
            .ConfigureAwait(false);

        _dataRightsDatabase = await CreateDataRightsDatabaseAsync(forbidDdl: true).ConfigureAwait(false);
        _dataRightsOnlyStore = CreateStore(_dataRightsDatabase.RuntimeConnectionString, TestDimensions, provisionOnFirstUse: false);
    }

    /// <inheritdoc />
    public Task ResetAsync() =>
        // TRUNCATE instead of disposing and recreating the store.
        // The store's schema is already initialized; we just clear rows between tests.
        // This avoids the wasted dispose+EnsureInitializedAsync round-trip of recreating the store.
        ExecuteAsync(AdminConnectionString, "TRUNCATE TABLE rag_chunks");

    /// <summary>Clears the rows of the data-rights database, as its administrator.</summary>
    /// <returns>A task that completes when the table is empty.</returns>
    public Task ResetDataRightsOnlyAsync() =>
        ExecuteAsync(DataRightsOnlyDatabase.AdminConnectionString, "TRUNCATE TABLE rag_chunks");

    /// <inheritdoc />
    public async Task DisposeAsync()
    {
        if (_store is not null)
        {
            await _store.DisposeAsync().ConfigureAwait(false);
        }

        if (_dataRightsOnlyStore is not null)
        {
            await _dataRightsOnlyStore.DisposeAsync().ConfigureAwait(false);
        }

        await _container.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Creates a new, empty database and returns its superuser connection string.</summary>
    /// <returns>The connection string of the new database.</returns>
    public async Task<string> CreateDatabaseAsync()
    {
        var name = "netindex_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync(AdminConnectionString, $"CREATE DATABASE {name}").ConfigureAwait(false);
        return new NpgsqlConnectionStringBuilder(AdminConnectionString) { Database = name }.ConnectionString;
    }

    /// <summary>
    /// Creates a database, provisions it with <see cref="PgvectorVectorStore.ProvisionAsync"/> as the superuser, and
    /// grants <see cref="DataRightsRole"/> data rights only. Nobody but the superuser may create anything there.
    /// </summary>
    /// <param name="forbidDdl">Install an event trigger that rejects any CREATE, ALTER or DROP by the data-rights role.</param>
    /// <returns>The admin and runtime connection strings.</returns>
    public async Task<DataRightsDatabase> CreateDataRightsDatabaseAsync(bool forbidDdl)
    {
        var admin = await CreateDatabaseAsync().ConfigureAwait(false);
        var database = new NpgsqlConnectionStringBuilder(admin).Database!;

        await ExecuteAsync(admin, $"""
            REVOKE ALL ON DATABASE {database} FROM PUBLIC;
            GRANT CONNECT ON DATABASE {database} TO {DataRightsRole};
            REVOKE ALL ON SCHEMA public FROM PUBLIC;
            GRANT USAGE ON SCHEMA public TO {DataRightsRole};
            """).ConfigureAwait(false);

        await PgvectorVectorStore.ProvisionAsync(admin, TestDimensions).ConfigureAwait(false);

        await ExecuteAsync(admin, $"""
            GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE rag_chunks TO {DataRightsRole};
            GRANT USAGE ON SEQUENCE rag_chunks_id_seq TO {DataRightsRole};
            """).ConfigureAwait(false);

        if (forbidDdl)
        {
            await ExecuteAsync(admin, $"""
                CREATE FUNCTION netindex_test_forbid_ddl() RETURNS event_trigger LANGUAGE plpgsql AS $fn$
                BEGIN
                    IF session_user = '{DataRightsRole}' THEN
                        RAISE EXCEPTION '{ForbiddenDdlMarker}: %', tg_tag;
                    END IF;
                END
                $fn$;
                CREATE EVENT TRIGGER netindex_test_forbid_ddl ON ddl_command_start
                    EXECUTE FUNCTION netindex_test_forbid_ddl();
                """).ConfigureAwait(false);
        }

        var runtime = new NpgsqlConnectionStringBuilder(admin)
        {
            Username = DataRightsRole,
            Password = _dataRightsPassword,
        }.ConnectionString;

        return new DataRightsDatabase(admin, runtime);
    }

    /// <summary>Creates a store over the given connection.</summary>
    /// <param name="connectionString">The connection string.</param>
    /// <param name="dimensions">The configured dimensions.</param>
    /// <param name="provisionOnFirstUse">The value of <see cref="PgvectorOptions.ProvisionOnFirstUse"/>.</param>
    /// <returns>A new store; the caller disposes it.</returns>
    public static PgvectorVectorStore CreateStore(string connectionString, int dimensions, bool provisionOnFirstUse)
    {
        var options = new PgvectorOptions
        {
            ConnectionString = connectionString,
            Dimensions = dimensions,
            ProvisionOnFirstUse = provisionOnFirstUse,
        };
        return new PgvectorVectorStore(new OptionsWrapper<PgvectorOptions>(options));
    }

    /// <summary>Runs SQL on a fresh connection.</summary>
    /// <param name="connectionString">The connection string.</param>
    /// <param name="sql">The statements.</param>
    /// <returns>A task that completes when the statements ran.</returns>
    public static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>Runs a scalar query on a fresh connection.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="connectionString">The connection string.</param>
    /// <param name="sql">The query.</param>
    /// <returns>The first column of the first row.</returns>
    public static async Task<T> ScalarAsync<T>(string connectionString, string sql)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (T)(await cmd.ExecuteScalarAsync().ConfigureAwait(false))!;
    }
}

/// <summary>A provisioned database and the two ways into it.</summary>
/// <param name="AdminConnectionString">Superuser connection.</param>
/// <param name="RuntimeConnectionString">Connection as <see cref="PostgresFixture.DataRightsRole"/>.</param>
public sealed record DataRightsDatabase(string AdminConnectionString, string RuntimeConnectionString);
