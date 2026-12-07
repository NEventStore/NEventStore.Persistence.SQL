# Safe checkpoint polling on MySQL/InnoDB

Enable it for **every writer** and for the engine used by the poller:

```csharp
var dialect = new MySqlDialect(enableSafeCheckpointPolling: true);
// Pass dialect to the existing SQL persistence wireup.
syncClient.StartFrom(savedCheckpoint, requireSafePolling: true);
asyncClient.Start(savedCheckpoint, requireSafePolling: true);
```

For bucket-scoped projections use the bucket overload. Existing constructors
keep legacy SQL. A derived dialect can opt in if it inherits the built-in
transaction, statement, SQL and paging hooks. Date/time type or conversion
overrides are allowed. A custom insert or offset paging can bypass the protocol
and does not qualify.

## Writer registration and the polling fence

Use MySQL 8.x or 9.x with the standard InnoDB `Commits` table and its signed
`BIGINT AUTO_INCREMENT` checkpoint primary key. CI exercises MySQL 8.0, 8.4,
and 9.7. The allocator's own lock does not order publication when two
enclosing transactions commit out of allocation order.

MySQL 5.7 and earlier are not supported in safe mode. After a server restart,
InnoDB can rebuild the allocator from the highest remaining row. If a reader
saved checkpoint 2 and its commit was deleted, a new commit can reuse 2 and
be skipped on resume. The row lock cannot prevent this; older versions would
need a durable allocator or a retained checkpoint marker. Later major
versions are not enabled until verified. The version check runs before a safe
poll returns a checkpoint ceiling. Legacy mode does not use this check.

Initialization creates `NEventStoreCheckpointGate`, a one-row InnoDB table,
before existing initialization statements. It does not rebuild or
rewrite the `Commits` table. Keep the gate row and both tables under the same
database. No checkpoint format or index changes are required.

The opt-in writer uses the gate row as the row source for
`INSERT ... SELECT ... FOR SHARE` before InnoDB assigns the checkpoint.
The lock is held by the insert's transaction, including an enlisted outer
transaction, while other shared writers can continue. The insert and
`LAST_INSERT_ID()` still share an existing command; no extra writer
round trip or transaction is added. A missing gate row cannot return a
previous insert ID.

A safe reader takes an exclusive `FOR UPDATE` lock and obtains a fixed
committed maximum in a short independent READ COMMITTED transaction.
The statement checks for the InnoDB tables and the qualifying checkpoint
column. It fails instead of falling back if the gate or allocator is not
present. MySQL locking reads require a transaction; the provider commits it
**before** opening any page or running handlers. Then it seeks in
`(savedCheckpoint, ceiling]`. Permanent gaps left by rollbacks are valid.

## Rollout and limits

- Stop new appends and drain in-flight transactions. Initialize the opted-in
  schema (requires appropriate DDL and DML permissions), then switch all
  writers and safe readers together. A legacy writer, bulk load, or direct
  insert that bypasses the gate can invalidate the guarantee.
- A separate poller account needs `SELECT` on `Commits` and
  `NEventStoreCheckpointGate`. MySQL also requires `UPDATE`, `DELETE`, or
  `LOCK TABLES` for `FOR UPDATE`. For example, grant `UPDATE` only on
  `NEventStoreCheckpointGate`; safe polling does not write that table or
  require write access to `Commits`. Have a separate deployment identity
  initialize the schema before starting a restricted poller.
- Use standard connections to the same primary and keep normal durable commits.
  For ambient writers, leave connection enlistment enabled. Do not start safe
  polling inside an ambient transaction.
- Do not use custom triggers, temporary shadows, checkpoint ID assignments,
  table replacement, or allocator resets on a qualified store. MariaDB and
  multi-primary topologies are not qualified here.
- Save the original checkpoint only after handling its commit. Verify or
  rewind projection positions if legacy polling may already have skipped
  work. Do not reuse a checkpoint across purges, restores that lose previously
  delivered data, or allocator resets.

## Performance

Registered writers add a shared lock on one indexed row. The main cost is
contention between an exclusive poll and in-flight writes, not writer/writer
serialization by the gate. The default InnoDB interleaved AUTO_INCREMENT mode
was tested; other modes can add statement-level allocation contention.

A safe poll uses one short local transaction, so it pays for begin, the
guarded scalar, and commit. Data pages use a separate connection lease only
when there is an available window. Pool connections where appropriate.
Holding an ambient write open or polling very frequently can delay later
writers; neither page streaming nor projection work holds the gate.

A local MySQL 8.0.46 / MySql.Data 9.7.0 loopback benchmark used a warm
connection, 100,000 rows, 256-byte payloads, and 700 retained calls per
variant. Median times were about 449 µs for a legacy insert and 514 µs
for a registered insert. A bare maximum was about 187 µs; begin, qualified
ceiling and commit together took about 1.51 ms. These are command timings
without contention, connection leasing, or projection work, not a production
throughput estimate.

See [InnoDB locking reads](https://dev.mysql.com/doc/refman/8.0/en/innodb-locking-reads.html)
and [AUTO_INCREMENT handling](https://dev.mysql.com/doc/refman/8.0/en/innodb-auto-increment-handling.html).
