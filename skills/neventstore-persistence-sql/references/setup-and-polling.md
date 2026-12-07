# SQL setup and polling

Use `Wireup.Init().UsingSqlPersistence(factory, connectionString).WithDialect(dialect)` and configure the store's serializer before `Build()`. `PageEvery` defaults to 512. Initialize storage once when provisioning a new store. Preserve the serializer for existing data.

## SQLite example

In a .NET 10 console project, reference `NEventStore.Persistence.Sql` 11.0.0, `NEventStore.PollingClient` 10.3.0, `NEventStore.Serialization.Json` 10.3.0, and `Microsoft.Data.Sqlite` 10.0.15. Run in a fresh working directory.

```csharp
using Microsoft.Data.Sqlite;
using NEventStore;
using NEventStore.Persistence.Sql.SqlDialects;
using NEventStore.PollingClient;
using NEventStore.Serialization.Json;

using var store = Wireup.Init()
    .UsingSqlPersistence(SqliteFactory.Instance, "Data Source=events.db")
    .WithDialect(new MicrosoftDataSqliteDialect(enableSafeCheckpointPolling: true))
    .PageEvery(1)
    .UsingJsonSerialization()
    .Build();
store.Advanced.Initialize();

const string bucket = "orders";
using (var stream = store.OpenStream(bucket, "order-1", 0, int.MaxValue))
{
    stream.Add(new EventMessage { Body = "Order placed" });
    stream.CommitChanges(Guid.NewGuid());
}

var received = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
using var poller = new PollingClient2(store.Advanced, commit =>
{
    Console.WriteLine(commit.Events.Single().Body);
    received.TrySetResult(commit.CheckpointToken);
    return PollingClient2.HandlingResult.MoveToNext;
});
poller.StartFromBucket(bucket, checkpointToken: 0, requireSafePolling: true);
Console.WriteLine(await received.Task.WaitAsync(TimeSpan.FromSeconds(10)));
```

For global polling, call `PollingClient2.StartFrom(checkpoint, requireSafePolling: true)`. With `AsyncPollingClient`, use `Start(checkpoint, requireSafePolling: true)` globally or `Start(bucketId, checkpoint, requireSafePolling: true)` for a bucket. The overloads without `requireSafePolling` use legacy polling. The owner of an async subscription should await `StopAsync()` outside the observer callbacks.

Save the original numeric checkpoint after the projection handles its commit successfully. Account for replay. If legacy polling may have skipped commits, audit or rewind the saved checkpoint before resuming.

## Safe polling prerequisites by database

Enable safe polling on the reader's dialect and require it in the polling client. For SQL Server, PostgreSQL, MySQL, and Oracle, coordinate the switch across **every writer** targeting the same commit table before starting safe readers. Drain in-flight writes before the cutover. Qualify the deployed schema and any custom dialect hooks before rollout. Run safe reads outside ambient transactions.

| Database | Dialect and requirements |
| --- | --- |
| SQL Server | `MsSqlDialect` takes `useReadCommittedLockForCommitReads` and `enableSafeCheckpointPolling`. The read-locking option can help under `READ_COMMITTED_SNAPSHOT` on SQL Server and Azure SQL. Safe polling was qualified on SQL Server 2022 using the standard commit table. |
| PostgreSQL | Enable safe polling on `PostgreSqlDialect` or `PostgreNpgsql6Dialect`. Pass `npgsql6timestamp` explicitly with the safe-polling overload. Use the primary, the durable commit table, and the checkpoint sequence with `CACHE 1`, `INCREMENT 1`, and `NO CYCLE`. |
| MySQL 8.x / 9.x | Enable safe polling on `MySqlDialect`. Use InnoDB. Initialize the opted-in schema to create and seed the checkpoint gate, including for existing stores. MariaDB is outside the qualified configurations. |
| SQLite | Opt in on `MicrosoftDataSqliteDialect` for Microsoft.Data.Sqlite or `SqliteDialect` for System.Data.SQLite. Use the standard `AUTOINCREMENT` commit table without custom triggers or temporary shadows and keep `read_uncommitted` off. Only the polling reader needs to opt in. |
| Oracle XE | Enable safe polling on `OracleNativeDialect`. Use the owning schema and the provider-created table and trigger. Initialize the checkpoint gate and verify `Commit_CheckpointNumber` uses `ORDER` before cutover. The reader's server-side lock wait defaults to five seconds. Set `safePollingLockWaitTimeoutSeconds` to change it. After a timeout, resume from the last durably handled checkpoint. |
