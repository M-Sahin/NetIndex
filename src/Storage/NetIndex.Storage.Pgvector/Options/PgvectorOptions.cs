namespace NetIndex.Storage.Pgvector.Options;

/// <summary>Options for the pgvector-backed vector store.</summary>
public sealed class PgvectorOptions
{
    /// <summary>
    /// Gets or sets the PostgreSQL connection string.
    /// Default is an empty string; must be set explicitly before the store is used.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the expected embedding dimension count.
    /// Must match the configured <see cref="NetIndex.Core.Abstractions.IEmbeddingGenerator.Dimensions"/>.
    /// Default is <c>1536</c>, matching the Azure OpenAI <c>text-embedding-3-small</c> default.
    /// </summary>
    public int Dimensions { get; set; } = 1536;

    /// <summary>
    /// Gets or sets whether the store creates what it needs on first use: the <c>vector</c> extension
    /// (when it is missing), the <c>rag_chunks</c> table and its indexes.
    /// Default is <see langword="true"/>, so a single connection string is all a developer needs.
    /// </summary>
    /// <remarks>
    /// Set to <see langword="false"/> to run the store on a role that holds data rights only
    /// (<c>SELECT</c>, <c>INSERT</c>, <c>UPDATE</c> and <c>DELETE</c> on <c>rag_chunks</c>, <c>USAGE</c> on its
    /// sequence and schema). The store then issues no <c>CREATE</c>, <c>ALTER</c> or <c>DROP</c> statement: on
    /// first use it only checks that the table exists with <see cref="Dimensions"/> and fails with a
    /// <c>NetIndexConfigurationException</c> otherwise. Create the table beforehand, once, with
    /// <see cref="PgvectorVectorStore.ProvisionAsync(string, int, bool, CancellationToken)"/> on a connection
    /// that may create it.
    /// </remarks>
    public bool ProvisionOnFirstUse { get; set; } = true;
}
