# Checkpoint seek paging

The built-in SQL Server, PostgreSQL, MySQL, Oracle, and SQLite dialects read the
next page with `CheckpointNumber > last returned checkpoint`, ordered by
checkpoint. Bucket filters and inclusive upper bounds are carried across
pages. `PageSize = 0` sends one ordered query with no page limit.

This changes only checkpoint reads. Seek paging
does not make a late lower checkpoint visible before a higher one, does not
provide snapshot isolation across pages, and does not restore already deleted
commits. Ordered publication is tracked in [#72](https://github.com/NEventStore/NEventStore.Persistence.SQL/issues/72).

## Upgrading a derived dialect

**Breaking change:** subclasses of the built-in SQL Server, PostgreSQL, MySQL,
Oracle, and SQLite dialects inherit keyset paging when they use the built-in
statement executor. Keyset paging bypasses the four old virtual checkpoint SQL
properties. If one of your overrides adds a filter, join, or hint, migrate it to
the new hook or return `null` to keep that query on offset paging. Otherwise its
customization will no longer be applied, even though your subclass still compiles.

### 1. Inherit keyset paging without changing your queries

If your subclass only customizes unrelated behavior, leave the checkpoint hook
alone. The new keyset paging is inherited. This example keeps the SQL Server
read-locking option explicit:

```csharp
using NEventStore.Persistence.Sql.SqlDialects;

public sealed class ApplicationSqlDialect : MsSqlDialect
{
    public ApplicationSqlDialect(bool useCommitReadLocking = false)
        : base(useReadCommittedLockForCommitReads: useCommitReadLocking)
    {
    }
}
```

Register the subclass as before, for example
`.WithDialect(new ApplicationSqlDialect())` on your SQL persistence wireup.

### 2. Keep existing offset SQL

If you need to preserve several legacy checkpoint SQL overrides for now, add
the following override to your existing dialect. It makes all four checkpoint
query shapes use the old virtual properties and offset paging:

```csharp
using NEventStore.Persistence.Sql.SqlDialects;

public class CompatibilitySqlDialect : MsSqlDialect
{
    // Keep any existing GetCommitsFrom...Checkpoint overrides in this class.
    protected override string? GetCheckpointKeysetQuery(
        bool scoped, bool bounded, int pageSize) => null;
}
```

You can also opt out for only the shape whose SQL you haven't migrated. This
example keeps a custom global, open-ended feed on offset paging, while other
checkpoint reads still use keyset paging:

```csharp
using NEventStore.Persistence.Sql.SqlDialects;

public sealed class LegacyGlobalFeedDialect : MsSqlDialect
{
    public override string GetCommitsFromCheckpoint =>
        base.GetCommitsFromCheckpoint.Replace(
            "FROM Commits", "FROM Commits WITH (READCOMMITTEDLOCK)");

    protected override string? GetCheckpointKeysetQuery(
        bool scoped, bool bounded, int pageSize) =>
        !scoped && !bounded
            ? null
            : base.GetCheckpointKeysetQuery(scoped, bounded, pageSize);
}
```

The two flags correspond to these public read methods, including their async equivalents:

| `scoped` | `bounded` | Checkpoint read | Legacy SQL property |
| --- | --- | --- | --- |
| `false` | `false` | `GetFrom(after)` | `GetCommitsFromCheckpoint` |
| `true` | `false` | `GetFrom(bucket, after)` | `GetCommitsFromBucketAndCheckpoint` |
| `false` | `true` | `GetFromTo(after, upper)` | `GetCommitsFromToCheckpoint` |
| `true` | `true` | `GetFromTo(bucket, after, upper)` | `GetCommitsFromToBucketAndCheckpoint` |

### 3. Carry a custom filter into the built-in keyset query

If the change is small, call the base hook and adapt its SQL. This example
excludes the fixed `maintenance` bucket from global feeds without changing
bucket-scoped reads. The built-in query retains its bounds, ordering, page limit,
and any configured SQL Server read-locking hint:

```csharp
using System;
using NEventStore.Persistence.Sql.SqlDialects;

public sealed class ApplicationFeedDialect : MsSqlDialect
{
    protected override string? GetCheckpointKeysetQuery(
        bool scoped, bool bounded, int pageSize)
    {
        var sql = base.GetCheckpointKeysetQuery(scoped, bounded, pageSize);
        if (scoped || sql is null)
            return sql;

        const string where = "WHERE ";
        int index = sql.IndexOf(where, StringComparison.Ordinal);
        if (index < 0)
            throw new InvalidOperationException("The checkpoint query has no WHERE clause.");

        // This is a fixed application filter, not interpolated user input.
        return sql.Insert(index + where.Length, "BucketId <> 'maintenance' AND ");
    }
}
```

This rewrite is specific to the built-in SQL Server query shape. Test it if
you upgrade the provider or change the base dialect.

### 4. Supply a complete keyset query

For a larger change, return your own SQL. This example supplies both global
query shapes and delegates bucket-scoped reads to the built-in query:

```csharp
using NEventStore.Persistence.Sql.SqlDialects;

public sealed class CustomGlobalFeedDialect : MsSqlDialect
{
    protected override string? GetCheckpointKeysetQuery(
        bool scoped, bool bounded, int pageSize)
    {
        if (scoped)
            return base.GetCheckpointKeysetQuery(scoped, bounded, pageSize);

        var lower = bounded ? FromCheckpointNumber : CheckpointNumber;
        var upper = bounded ? $" AND CheckpointNumber <= {ToCheckpointNumber}" : "";
        var top = pageSize > 0 ? $"TOP ({Limit}) " : "";

        return $"""
            SELECT {top}BucketId, StreamId, StreamIdOriginal, StreamRevision,
                CommitId, CommitSequence, CommitStamp, CheckpointNumber, Headers, Payload
            FROM Commits
            WHERE CheckpointNumber > {lower}{upper}
              AND BucketId <> 'maintenance'
            ORDER BY CheckpointNumber
            """;
    }
}
```

A complete query must:

- Return the standard commit columns in their existing order, including
  `CheckpointNumber`, and return each matching checkpoint only once.
- Use the active lower-bound parameter with `>`, preserve the bucket predicate
  for scoped reads and `<= ToCheckpointNumber` for bounded reads, and order by
  checkpoint ascending.
- Use the dialect's `Limit` parameter only when `pageSize > 0`. Do not use
  `Skip` or introduce other parameters that the statement does not bind.
- Explicitly include any provider-specific hints your custom query needs.
  Returning complete SQL does not automatically add the SQL Server read-locking
  hint. Call the base hook if you want to retain its configured hint.

After migrating, exercise sync and async reads, a range spanning multiple
pages, and `PageSize = 0`. Check the expected checkpoints in order and verify
that any filter, hint, or join from your old override is still in effect.

Subclasses that disable paging, independent `ISqlDialect` implementations,
and custom statement wrappers that don't use the built-in executor keep their
existing paging behavior; the new keyset hook is not used for those reads.

## Large catch-up comparison

1. Start the database services using [the Docker instructions](../docker/Readme.md)
   or mirror the images and connection settings used by
   [the CI workflow](../.github/workflows/ci.yml). SQLite uses a local file.
   Use disposable stores and the same schema and indexes in both runs.
2. Seed at least 500,000 commits with identical payloads and checkpoints
   distributed across multiple buckets. Keep the fixture read-only during
   the performance comparison. Compare the parent revision (offset) with the
   candidate (seek), on the same connection settings and runtime.
3. For each revision, read the same open-ended and bounded windows, globally
   and for a quiet bucket, with page sizes 128 and 512. Test both a full
   catch-up and deep pages after at least 400,000 global checkpoints.
   Verify that returned checkpoints match in order before comparing timings.
4. Warm up each query shape, alternate the order of baseline and candidate,
   and record at least 20 timings. Report total catch-up time, median and
   p95 deep-page latency, and where available execution-plan rows examined
   or logical reads. Don't compare the default offset against a seek on a
   different index or with different result counts.
5. Check correctness separately: delete an already returned row between
   pages. The next surviving commit must still be returned. This scenario
   is covered by the SQLite WAL regression and is not part of the timing
   sample.
