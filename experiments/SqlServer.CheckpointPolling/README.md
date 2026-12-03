# Experimental: SQL Server insert-only checkpoint lock

This is a disposable experiment for [SQL #72](https://github.com/NEventStore/NEventStore.Persistence.SQL/issues/72) and
[Fabian Schmied's proposal](https://github.com/NEventStore/NEventStore.Persistence.SQL/issues/72#issuecomment-7380513830).
It changes no provider production code, dependencies, or public options. It
does not advertise `ISafeCheckpointPolling`, and the branch is not intended
to merge.

## What is compared

- **Fence (PR #75):** writers hold shared application locks through commit
  or rollback. The reader briefly holds the exclusive lock to capture a
  committed ceiling, then reads bounded pages without the application lock.
- **Insert-only (Fabian):** the writer takes an exclusive application lock
  before the stock identity-generating insert and explicitly releases it in
  the same SQL batch immediately after the insert. It can therefore release
  the gate before an enclosing transaction commits. The reader uses #31's
  `READCOMMITTEDLOCK` with the stock #63 keyset queries on an independent
  connection. The app lock is transaction-owned as a cleanup backstop, not
  intentionally held through transaction completion.
- **Insert + bound:** same experimental writer and hinted reader, but first
  capture a committed maximum under RCSI and pass it to the bounded
  `GetFromToAsync` path. This extra experiment is not part of Fabian's
  original proposal. The benchmark includes its tip query and additional
  pooled connection checkout.

The prototype holds the app lock only for the insert by delaying the result
using `OUTPUT ... INTO` a one-row table variable. The gate is released before
the return of the new checkpoint, with no second write round trip.

## Run on a disposable SQL Server

Set `NEVENTSTORE_SQL_EXPERIMENT` to a connection string for a **disposable
SQL Server instance**, using an account that can create and drop databases
and inspect SQL Server wait information. The experiment creates fresh
uniquely named databases and drops only those databases.

```bash
dotnet run --project experiments/SqlServer.CheckpointPolling
dotnet run --project experiments/SqlServer.CheckpointPolling -- benchmark
```

With no arguments, the matrix controls an earlier writer's ambient
transaction and verifies that a higher writer actually publishes first.
Under RCSI the unhinted control reads the higher checkpoint early. The
hinted reader must show a data-lock wait in SQL Server, then return the lower
commit first if it commits or progress over the gap if it rolls back.
A fresh reader must resume correctly. The bounded cases use the higher
writer's known committed checkpoint. A separate probe demonstrates that the
open-ended query can include appends after the original poll begins.

The benchmark uses eight concurrent writers on distinct streams/buckets
with warmed pooled connections, one append per ambient transaction, and
three trials with alternating execution order. Each worker writes 240
measured commits with no delay, or 40 with a 12 ms hold after the append.
When enabled, one poller waits 20 ms after each completed call before polling
again. End-to-end append time includes transaction completion. Poll duration
is time per call, **not** per-event delivery latency; an open-ended call can
keep consuming new commits while a bounded call returns. After the writers
finish, a final catch-up is checked against the actual stored checkpoint set.

## Observed results

SQL Server 2022 Developer, .NET 10, local loopback. All 32 controlled
combinations passed on the stock schema: both READ COMMITTED modes, sync and
async, both scopes, commit and rollback, and open-ended or bounded reads.
No missing checkpoints were observed in the active-poller benchmark trials.
Without the locking hint under RCSI, the controlled reader observed the higher
checkpoint while the lower writer was still uncommitted.

Medians of the three trials; raw observations are in
[benchmark-results.csv](benchmark-results.csv).

| Workload | Protocol | Commits/s | p95 append | p95 poll call |
| --- | --- | ---: | ---: | ---: |
| No hold, no poller | #75 fence | 2,160 | 6.34 ms | n/a |
| No hold, no poller | Fabian insert-only | 1,002 | 12.25 ms | n/a |
| 12 ms hold, no poller | #75 fence | 522 | 17.70 ms | n/a |
| 12 ms hold, no poller | Fabian insert-only | 472 | 20.26 ms | n/a |
| 12 ms hold, active poller | #75 fence | 457 | 24.66 ms | 24.96 ms |
| 12 ms hold, active poller | Fabian insert-only | 428 | 24.72 ms | 686.91 ms |
| 12 ms hold, active poller | Insert-only + bound | 421 | 24.15 ms | 18.41 ms |

The open-ended reader chased the tail in this workload; its longer call
duration does not mean each individual event was delivered that much later.
A finite bound made poll-call duration comparable. These observations are
a workload comparison, not production throughput or a formal guarantee.

**Recommendation:** Keep the PR #75 fence as the default design for this
feature. The insert-only prototype did not improve write throughput on these
workloads. Its correctness argument also depends on the locking read
encountering the right uncommitted row; these tests do not qualify other query
plans, modified indexes, failover, or different engine versions.
