using NetIndex.Core.Abstractions;
using NetIndex.Storage.Pgvector.Tests.Fixtures;
using NetIndex.Testing.Common;
using Xunit;

namespace NetIndex.Storage.Pgvector.Tests;

/// <summary>
/// Runs the full <see cref="VectorStoreContractSuite"/> (upsert, query, delete, tenant-safe delete, replace) against a
/// <see cref="PgvectorVectorStore"/> with <c>ProvisionOnFirstUse = false</c>, connected as a role that holds only
/// SELECT, INSERT, UPDATE and DELETE on <c>rag_chunks</c>, USAGE on its sequence and USAGE on its schema.
/// </summary>
/// <remarks>
/// The database carries an event trigger that rejects any CREATE, ALTER or DROP issued by that role
/// (see <see cref="PostgresFixture"/>), so each passing test also shows the store issued none.
/// </remarks>
[Collection(TestingConstants.Collections.Pgvector)]
[Trait("Category", "ContractTest")]
public class PgvectorDataRightsOnlyContractTests : VectorStoreContractSuite
{
    private readonly PostgresFixture _fixture;

    /// <summary>Initializes with the shared <see cref="PostgresFixture"/>.</summary>
    /// <param name="fixture">The fixture providing the data-rights store.</param>
    public PgvectorDataRightsOnlyContractTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    /// <inheritdoc />
    protected override IVectorStore Store => _fixture.DataRightsOnlyStore;

    /// <summary>Reset to a clean store state before each test, as the administrator.</summary>
    public override Task InitializeAsync() => _fixture.ResetDataRightsOnlyAsync();

    /// <summary>Cleanup handled by the fixture; nothing to do per-test.</summary>
    public override Task DisposeAsync() => Task.CompletedTask;
}
