# NetIndex.Storage.Pgvector

PostgreSQL pgvector storage backend for NetIndex. Supports HNSW indexing, multi-tenant chunk isolation, and SourceLink-debuggable async operations against any PostgreSQL 15+ instance.

```bash
dotnet add package NetIndex.Storage.Pgvector
```

## Two ways of working

### 1. One connection string (the default)

The store creates what it needs on first use: the `vector` extension when it is missing, the `rag_chunks` table and its two indexes. Nothing else to do.

```csharp
services.AddNetIndex(builder => builder
    .UsePgvector("Host=localhost;Database=rag;Username=rag;Password=...", o => o.Dimensions = 768)
    .Build());
```

The connecting role must be allowed to create the table (and the extension, unless it is installed), and it ends up owning them.

### 2. Least privilege: provision once, run on data rights only

Create the table once with an administrator (or schema owner) connection, then run the application on a role that can't change the schema.

**Step 1: provision**, for example from a deployment step or a migration tool, with a role that may create:

```csharp
await PgvectorVectorStore.ProvisionAsync(adminConnectionString, dimensions: 768);
```

`ProvisionAsync` issues exactly the statements first use issues. It is idempotent: run it on every deployment if you like; against a provisioned database it changes nothing. When `rag_chunks` already exists with another vector size it fails with `NetIndexConfigurationException`; pass `recreateIfEmpty: true` to drop and re-create the table at the new size, which it does only when the table holds no rows (grants on the old table go with it, so grant again afterwards).

**Step 2: grant the application's role data rights only:**

```sql
GRANT USAGE ON SCHEMA public TO rag_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE rag_chunks TO rag_app;
GRANT USAGE ON SEQUENCE rag_chunks_id_seq TO rag_app;
```

The role needs no `CREATE` on the schema or the database and owns nothing. If the `vector` extension lives in another schema, the role also needs `USAGE` there.

**Step 3: run the store with first-use creation off:**

```csharp
services.AddNetIndex(builder => builder
    .UsePgvector(appConnectionString, o =>
    {
        o.Dimensions = 768;
        o.ProvisionOnFirstUse = false;
    })
    .Build());
```

or, from configuration:

```json
"Pgvector": { "ConnectionString": "...", "Dimensions": 768, "ProvisionOnFirstUse": false }
```

With `ProvisionOnFirstUse = false` the store never issues `CREATE`, `ALTER` or `DROP`. On first use it only reads the catalog to check that `rag_chunks` exists with the configured dimensions. If the table is missing (or not visible to the role), or has another vector size, the first call fails with `NetIndexConfigurationException` naming the cause and asking for `ProvisionAsync` to be run; nothing is created or changed. A store whose first use failed recovers by itself once provisioning has run.

**Schemas.** The table is created in, and looked up from, the first schema of the connection's search path. To use a schema other than `public`, set the same `Search Path` on the administrator and the application connection strings, and grant `USAGE` on that schema instead.

[Full documentation and source →](https://github.com/M-Sahin/NetIndex#readme)
