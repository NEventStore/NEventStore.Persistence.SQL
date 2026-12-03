# Checkpoint seek paging

The built-in SQL Server, PostgreSQL, MySQL, Oracle, and SQLite dialects read the
next page with `CheckpointNumber > last returned checkpoint`, ordered by
checkpoint. Bucket filters and inclusive upper bounds are carried across
pages. `PageSize = 0` sends one ordered query with no page limit.

This changes only checkpoint reads. Older custom dialects and statement
implementations keep their existing offset SQL and behavior. Seek paging
does not make a late lower checkpoint visible before a higher one, does not
provide snapshot isolation across pages, and does not restore already deleted
commits. Ordered publication is tracked in [#72](https://github.com/NEventStore/NEventStore.Persistence.SQL/issues/72).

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
