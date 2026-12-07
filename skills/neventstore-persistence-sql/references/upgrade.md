# Upgrade to 11.0.0

## Package versions

The preceding SQL release was 10.2.0. NEventStore 10.3.0 is a separate core release and the new minimum for SQL 11.0.0. Align direct `NEventStore` references with `[10.3.0,11.0.0)`. Use `NEventStore.PollingClient` 10.3.0 for the safe polling overloads.

The SQL package on `net10.0` requires Microsoft.Data.SqlClient `[8.0.0,9.0.0)`. In SqlClient 8, `MultiSubnetFailover` defaults to enabled for most TCP connections and pool waits count toward `Connect Timeout`. The `net462`, `netstandard2.0`, `net8.0`, and `net9.0` assets require `[7.1.2,8.0.0)`. [SqlClient release notes](https://learn.microsoft.com/en-us/sql/connect/ado-net/microsoft-data-sql-client-release-notes)

For either driver line, if the connection string sets `HostNameInCertificate`, verify the certificate matches that name. Remove the setting when the certificate already matches the server name. [Certificate validation change](https://learn.microsoft.com/en-us/sql/connect/ado-net/microsoft-data-sql-client-release-notes#hostnameincertificate-enforcement-in-712-704-and-618)

## Derived dialects and checkpoint paging

Built-in SQL Server, PostgreSQL, MySQL, Oracle, and SQLite dialects now page checkpoint reads by ascending checkpoint. The lower bound is exclusive and the optional upper bound is inclusive. A page size of zero removes the page limit. The paging change needs no schema migration.

Derived dialects using the built-in executor inherit keyset paging. The four `GetCommitsFrom...Checkpoint` SQL properties are bypassed on this path. Move any custom filter, join, or hint into `GetCheckpointKeysetQuery(bool scoped, bool bounded, int pageSize)` and preserve the commit columns, bounds, ordering, and page limit. For a staged migration, return `null` for each affected shape to retain its old SQL and offset paging. `scoped` indicates a bucket filter and `bounded` indicates an upper checkpoint bound.

```csharp
using NEventStore.Persistence.Sql.SqlDialects;

// Add this override to the existing derived dialect and keep its legacy SQL overrides.
public class CompatibilitySqliteDialect : MicrosoftDataSqliteDialect
{
    protected override string? GetCheckpointKeysetQuery(
        bool scoped, bool bounded, int pageSize) => null;
}
```

Register your dialect with `WithDialect`. A checkpoint paging override can disqualify a dialect from the built-in safe polling protocol. Migrate and validate custom queries separately from enabling safe polling.

## Existing PostgreSQL timestamps

Check `Commits.CommitStamp` before changing the dialect or upgrading Npgsql. Match `PostgreNpgsql6Dialect` with the modern `timestamptz` mapping. For an existing `timestamp` column that still needs legacy mapping, retain the established configuration until you can migrate the data. `npgsql6timestamp: false` on `PostgreNpgsql6Dialect` sets the Npgsql legacy timestamp switch for the whole process. Apply it before opening connections if the application still needs it.
