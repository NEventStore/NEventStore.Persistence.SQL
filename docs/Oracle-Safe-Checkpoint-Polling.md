# Safe checkpoint polling on Oracle

Enable it for **every writer** and for the engine used by the poller:

```csharp
var dialect = new OracleNativeDialect(enableSafeCheckpointPolling: true);
// Pass dialect to the existing SQL persistence wireup.
syncClient.StartFrom(savedCheckpoint, requireSafePolling: true);
asyncClient.Start(savedCheckpoint, requireSafePolling: true);
```

For bucket-scoped projections use the bucket overload. Existing constructors
and legacy polling keep their behavior. A derived dialect can opt in if it
inherits the built-in transaction, statement, SQL and paging hooks. Date/time
type and conversion overrides are supported. The opted-in append returns the
inserted 64-bit checkpoint through the PL/SQL output binding.

## Writer registration and the polling fence

The sequence and BEFORE INSERT trigger still allocate checkpoints. The opted-in
PL/SQL insert block first locks a **separate, empty gate table** in SHARE mode.
That prevents the poller from crossing an unresolved allocation without
preventing another writer from registering. Oracle retains each lock until
the corresponding commit or rollback, including a correctly enlisted ambient
writer. Registration and insert still share the same command and transaction.
No `DBMS_LOCK` grant is needed.

An independent READ COMMITTED transaction takes an exclusive gate lock, then
validates the sequence and built-in trigger and captures the committed maximum in
the same PL/SQL block. The provider commits that short transaction **before**
opening pages or invoking handlers. Pages use the fixed bounded checkpoint
seek `(savedCheckpoint, ceiling]`. Rollbacks leave legal gaps.

The time waiting to acquire the lock is not part of that short transaction
window. Oracle's default ODP.NET command timeout is zero, so an open writer can
make the poll wait indefinitely. Set a positive command timeout if that is
not acceptable. The SQL wireup's `WithCommandTimeout(seconds)` sets a
process-wide adapter override. To limit only polling connections instead,
set `OracleConnection.CommandTimeout` in the poller's connection factory
and do not also set the adapter-wide override. The driver starts cancellation
when the timeout expires; this is not a precise elapsed deadline. The
connection setting applies to all commands created on those connections,
not just the gate acquisition. With [Oracle 26ai database pipelining](https://docs.oracle.com/en/database/oracle/oracle-database/26/odpnt/featAsyncPipelining.html)
enabled, ODP.NET does not support async command timeout or cancellation.
Keep pipelining disabled on polling connections if you rely on either.

A failed fence delivers no commits. After a timeout, retry from the last
durably handled checkpoint; a background async poller that exits on the error
needs to be restarted by its owner. Keep writes short. Synchronous
`PollingClient2.Stop()` does not cancel an in-flight Oracle command.

## Sequence and deployment requirements

- Use the owning schema and unmodified provider-created `Commits` table and
  trigger, with no synonyms or custom triggers. The reader checks the actual owner, table
  metadata, and the enabled trigger's dependency on the allocator. It fails
  rather than falling back when this configuration does not qualify.
- New opted-in stores initialize `Commit_CheckpointNumber` with `ORDER`.
  Existing stores keep their sequence configuration until a maintainer
  changes it. Verify the sequence name and run
  `ALTER SEQUENCE Commit_CheckpointNumber ORDER;` during the controlled cutover.
  Use `INCREMENT BY 1`, `NOCYCLE` and no scaled or sharded sequence values.
  `CACHE` is permitted with `ORDER`; unused cached values can leave gaps.
  The tested target is single-instance Oracle XE 21c, not RAC.
- Quiesce appends and drain in-flight transactions. Initialize the new gate
  table using the opted-in schema setup, verify the sequence, and switch all
  writers and safe readers together. A legacy writer, direct insert or bulk
  load that bypasses the gate can invalidate the guarantee. The gate is in
  the owner schema and requires normal table creation privileges at setup.
- Use durable commits, and leave enlistment enabled for ambient writers.
  Do not start safe reads inside ambient transactions. Do not retain a
  position across a purge, sequence reset, or restore that loses data the
  poller has seen. Verify or rewind existing projections if historical legacy
  polling may have missed commits.

## Performance

A registered insert adds one server-side lock and an output binding, not a
round trip or a new transaction. The gate table is empty, and the existing
checkpoint primary key serves the maximum; there is no new event-table index.
The reader pays for a short begin, guarded PL/SQL command, and commit. Data
pages only acquire a separate connection lease if there is a window to read.

As with SQL Server and MySQL, long ambient transactions can delay polling,
and a waiting exclusive fence can briefly queue writers arriving behind it.
The next pages and event handlers do not hold the fence. Ordered sequences
also change the allocation trade-offs in clustered Oracle deployments; this
change does not qualify their behavior or throughput. Size your polling
interval using the duration of actual write transactions. No production
throughput estimate is inferred from the correctness tests.

See [Oracle table locking](https://docs.oracle.com/en/database/oracle/oracle-database/21/sqlrf/LOCK-TABLE.html)
and [sequence ordering](https://docs.oracle.com/en/database/oracle/oracle-database/21/sqlrf/CREATE-SEQUENCE.html).
