# Safe checkpoint polling on PostgreSQL

Enable the protocol for **every writer** and the persistence engine used by the
poller. Keep the date/time mapping you already use:

```csharp
var dialect = new PostgreNpgsql6Dialect(
    npgsql6timestamp: true, enableSafeCheckpointPolling: true);
// For the older timestamp mapping, use the existing PostgreSqlDialect:
// new PostgreSqlDialect(enableSafeCheckpointPolling: true).

// Pass dialect to the existing SQL persistence wireup.
syncClient.StartFrom(savedCheckpoint, requireSafePolling: true);
asyncClient.Start(savedCheckpoint, requireSafePolling: true);
```

For bucket-scoped projections use the bucket overload. Existing constructors
and legacy polling retain their behavior. A derived dialect can opt in if it
inherits the built-in protocol hooks; date/time conversion and type overrides are
allowed. Custom insert SQL, transaction/statement hooks, or paging overrides
are not qualified.

## How it works

The same `INSERT ... RETURNING` statement first obtains a **shared,
transaction-owned advisory lock** in its row source. This happens before the
`BIGSERIAL` default calls `nextval`. Locks are scoped by the database and
physical `Commits` table, not by bucket. Writers can overlap and keep the lock
until their actual commit or rollback, including a correctly enlisted ambient
transaction. The lock adds no new writer transaction or round trip.

A safe poll uses one independent statement to check the built-in allocator, take
the **exclusive advisory lock** and obtain a committed ceiling. The statement
transaction ends before paging or invoking the handler. PostgreSQL may capture
the ceiling statement's snapshot **before** the wait. If it already sees 102
while 101 is uncommitted, it still waits for 101's transaction to resolve; its
subsequent page statement can see 101 if it committed. If the ceiling snapshot
doesn't see 102 yet, a later poll will read it. The snapshot can delay progress,
but it cannot let a reader pass a late checkpoint. Paging uses the unchanged
bounded ordered keyset range `(savedCheckpoint, ceiling]`.

## Sequence and deployment requirements

- Use the standard durable `Commits` table on the primary and a `BIGSERIAL`
  sequence with `CACHE 1`, `INCREMENT 1`, and `NO CYCLE`. The current reader checks the
  actual default, sequence settings, and relation metadata. It fails instead
  of falling back if the store does not qualify.
- `CACHE 10` can hand checkpoints **1, 11, 2** to two sessions in that order,
  even if the inserts are serialized. Backend A can still own its preallocated
  2 after backend B has committed 11. A transaction fence alone cannot make
  an already-safe cursor compatible with that configuration.
- Drain writers before deploying, verify the sequence settings, and switch all
  writers and safe readers together. If the old sequence uses caching, change
  it during cutover, for example
  `ALTER SEQUENCE public.commits_checkpointnumber_seq CACHE 1;` after verifying
  the correct schema and sequence name. On PostgreSQL 15.18 a running session
  stopped returning stale cached values after this change; the supported
  rollout still drains writers and does not rely on a live DDL transition.
- Do not use manual checkpoint assignments, sequence resets, custom triggers,
  rules, table inheritance, or row-level security on the qualified store.
  All connections must resolve the same table. Use durable commits on the
  primary, not a standby or a failover arrangement that can lose acknowledged
  commits. When using ambient writers, do not disable enlistment on the
  connection string. Run safe readers outside ambient transactions.
- Verify or rewind existing projection checkpoints if earlier polling may
  have skipped work. Do not retain checkpoints across a restore, sequence
  reset, or other operation that invalidates their meaning.

## Performance

The write path adds one server-side shared lock. Pooling, serialization, and
the number of client round trips are unchanged. The reader adds one scalar
command per window. It uses catalog checks and a backward seek at the existing
checkpoint primary key for the maximum; it does not scan the commit history.
The lock is released before page streaming. A waiting fence can delay later
writers; long transactions and frequent polling make that more likely.

A local PostgreSQL 15.18 loopback check used 100,000 rows, 256-byte payloads,
one warm session, and 1,000 retained calls per variant. Median times were
154 µs for the legacy insert and 160 µs for the registered insert. A bare
maximum was 112 µs; the guarded ceiling was 1.55 ms without statement
preparation and 142 µs with explicit server-side preparation. The unprepared
query replans the catalog checks. The provider does not change Npgsql
preparation settings. These are SQL command times without contention,
deserialization, or projection work, not end-to-end throughput estimates.

See [PostgreSQL sequence caching](https://www.postgresql.org/docs/15/sql-createsequence.html#SQL-CREATESEQUENCE-NOTES)
and [advisory locks](https://www.postgresql.org/docs/15/functions-admin.html#FUNCTIONS-ADVISORY-LOCKS)
for the database semantics.
