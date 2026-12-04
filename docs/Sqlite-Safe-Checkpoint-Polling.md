# Safe checkpoint polling on SQLite

Opt in on the dialect used by the poller:

```csharp
var dialect = new MicrosoftDataSqliteDialect(enableSafeCheckpointPolling: true);
// With System.Data.SQLite, use new SqliteDialect(enableSafeCheckpointPolling: true).

// Pass dialect to the existing SQL persistence wireup.
syncClient.StartFrom(savedCheckpoint, requireSafePolling: true);
asyncClient.Start(savedCheckpoint, requireSafePolling: true);
```

Use the bucket overload for a bucket-scoped projection. Save the original
checkpoint after successfully handling its commit. Safe polling is not an
exactly-once guarantee and cannot recover commits already skipped by legacy
polling. Verify or rewind existing projection checkpoints if needed.

## Why this does not need a writer lock

SQLite admits only one writer at a time, in WAL and rollback-journal modes.
The built-in insert lets SQLite allocate the checkpoint through
`INTEGER PRIMARY KEY AUTOINCREMENT`. Among committed writes, these values
increase and do not get reused when a row is deleted. A rollback may give the
number back, but a committed reader cannot have observed it. Therefore another
writer cannot publish a higher checkpoint while a lower one is still pending.

A poll with no ambient transaction first obtains the largest committed checkpoint
and then reads the fixed range `(savedCheckpoint, ceiling]` using ordered keyset
paging. Each statement uses SQLite's normal committed reads. No explicit read
transaction is added: an ordinary Microsoft.Data.Sqlite serializable transaction
can issue `BEGIN IMMEDIATE` and compete for the single writer slot. An append
after the ceiling cannot expand the current window.

## Qualification and rollout

- Writers that use the built-in insert do not need the opt-in. The insert text, transaction
  behavior, schema, and legacy polling APIs do not change. All writers must let
  SQLite allocate their checkpoint, without explicit IDs or direct changes to
  `sqlite_sequence`.
- Subclasses may opt in through the base constructor if they inherit the built-in
  SQL, transaction, statement, and paging hooks. Date/time type or conversion
  overrides are supported. Custom implementations of those protocol hooks
  still work through the legacy APIs, but do not qualify for safe polling.
- On the actual polling connection, the ceiling query checks for the exact provider-created
  `Commits` definition (not just a matching column name), no triggers on that table
  or temporary `Commits` shadow, and `PRAGMA read_uncommitted=OFF`. A different
  table definition, including a hand-created table using plain ROWID allocation,
  is not qualified. Initialization does not repair an existing table.
  Safe reads fail rather than fall back to legacy polling.
- Use standard connections to the same database and do not change its schema
  while polling. Don't resume an old position after a purge, drop, allocator
  reset, or restore that loses previously delivered commits.
- A WAL reader normally does not prevent a writer from committing while a page
  is open. An ordinary rollback-journal reader may delay a writer's commit;
  safe polling does not eliminate that native contention.

## Performance

There is no new SQL on the write path, and no new gate or transaction. Safe
polling adds one scalar statement per window; it combines qualification and
the indexed maximum before paging. An idle poll does not open a data page.
A long-lived read can still retain a WAL snapshot or hold a rollback-journal
read lock while a page is being consumed, so time spent in handlers matters.

In a local SQL-only check (SQLite 3.53.1, file-backed WAL, 160,000 rows, 256-byte
payloads, warm connection), the median per-call time was about 1.8 µs for a bare
maximum, 3.8 µs for the validated ceiling, and 121 µs to fetch 128 commit rows.
The plan used the existing checkpoint primary key for the maximum and inspected
schema metadata, not the event history, for qualification. These are isolated
SQL timings, not end-to-end poller throughput or a production estimate.
