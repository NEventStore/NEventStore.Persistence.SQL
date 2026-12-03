# Safe checkpoint polling on SQL Server

Safe polling is opt-in. Enable it on the stock SQL Server dialect used by **every
writer** targeting the same `Commits` table, and on the persistence engine used
by the poller:

```csharp
var dialect = new MsSqlDialect(
    useReadCommittedLockForCommitReads: false,
    enableSafeCheckpointPolling: true);

// Pass dialect to the existing SQL persistence wireup, then configure the poller:
syncClient.StartFrom(savedCheckpoint, requireSafePolling: true);
asyncClient.Start(savedCheckpoint, requireSafePolling: true);
```

Use the bucket overload for a bucket-scoped projection. Persist the original
checkpoint only after successfully handling the commit. This does not make
projection processing exactly-once. Verify or rewind existing projection
positions if legacy polling may already have missed commits.

## How it works

The writer takes an exclusive, transaction-owned application lock **before**
SQL Server assigns the checkpoint. The lock is scoped to the current database
and covers all buckets in its stock event store. It is released by the actual
commit or rollback, including at the end of an enlisted outer transaction.
Lock acquisition and insert are in one batch. If acquisition fails, the batch
does not insert.

The safe reader captures a committed upper bound and uses ordered keyset
paging through that bound. The reader does not take the application lock.
Permanent gaps from rollbacks or deletions are allowed. The legacy
`READCOMMITTEDLOCK` option from #31 is not needed for this protocol and still
controls the legacy query hint independently. Under row-versioned
READ COMMITTED (RCSI), the reader can return the previously committed window
while a writer is in flight. Under lock-based READ COMMITTED, a reader can wait
for data locks when finding the ceiling or reading a page.

## Rollout and limits

- Stop new appends and drain in-flight transactions while switching every
  writer to the new protocol. A legacy writer, bulk load, or direct insert
  that bypasses it can invalidate the guarantee. The reader cannot check other
  processes' configuration. Keep all reads on the same primary database as the
  writers and use normal durable commits.
- Start safe reads and enumerate synchronous results outside ambient
  transactions. The provider rejects an ambient reader rather than exposing
  its own uncommitted writes. Ambient *writers* continue to use normal
  transaction enlistment; the gate follows the enlistment.
- This qualification targets the built-in engine and `MsSqlDialect` on
  SQL Server 2022 using the stock `Commits` layout. Custom engine or dialect
  subclasses, other SQL engines, and Azure SQL are not qualified by this change.
- No schema migration or new checkpoint column is required. Do not reuse a
  saved checkpoint across `Purge`, `Drop`, identity resets, or recovery that
  loses commits already seen by a poller.

## Performance trade-off

Safe polling adds one indexed ceiling lookup per poll and serializes writers
across the database. The application-lock call is in the existing append
batch, not a separate network round trip. The main cost is **time between
acquiring the lock and committing**. A long outer transaction, including any
synchronous projection work, can queue unrelated writers on other streams or
buckets. Legacy reads and default writes do not acquire this gate. A lock
wait or command timeout is a failed append, not permission to insert or to
skip a checkpoint.

Measure qualified application workloads against the same schema and settings
with safe mode on and off: commits/second, p95/p99 end-to-end append time,
and reader polling lag. Include short provider-local transactions, concurrent
ambient writers, and real projection work held inside the outer transaction.
The insert-only application lock from the #72 discussion remains an alternative
to prove separately, not part of this guarantee.

### Initial contention measurement

A local SQL Server 2022 Developer / .NET 10 loopback run used warmed pooled
connections, distinct streams and buckets, one append per ambient transaction,
and three alternating-order trials per configuration. Listed rates and
percentiles are the medians of those trials. The 12 ms hold was a delay after
the append, not real projection SQL. These figures illustrate contention, not
production capacity or Azure SQL performance.

| Writers | Post-append hold | Legacy commits/s | Safe commits/s | Legacy p95 / p99 | Safe p95 / p99 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1 | 0 ms | 533 | 520 | 2.93 / 5.60 ms | 3.51 / 5.53 ms |
| 8 | 0 ms | 2,264 | 895 | 5.67 / 14.46 ms | 12.31 / 19.27 ms |
| 8 | 12 ms | 521 | 74 | 18.21 / 21.04 ms | 116.46 / 134.78 ms |

The hold case is the most relevant to #72's ambient-transaction concern.
Before opting in on a heavily contended store, measure its actual workload.
This protocol is a correctness-first choice, not a recommended default for
high-throughput writers.
