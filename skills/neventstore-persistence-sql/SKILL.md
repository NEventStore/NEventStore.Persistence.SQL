---
name: neventstore-persistence-sql
description: Configure and upgrade NEventStore.Persistence.Sql 11.0.0 for SQL Server, PostgreSQL, MySQL, SQLite, or Oracle. Use for SQL persistence wireup, dialect selection, checkpoint reads, and safe polling.
---

# NEventStore SQL persistence

Default to `NEventStore.Persistence.Sql` 11.0.0, matching the repository tag `11.0.0`. The SQL package depends on NEventStore core 10.3.0 or later within 10.x. Install the database driver and any serializer or polling packages separately as needed.

- For setup, dialect selection, and a working SQLite polling example, read [SQL setup and polling](references/setup-and-polling.md).
- Before upgrading an existing store or a custom dialect, read [Upgrade to 11.0.0](references/upgrade.md). Checkpoint reads use keyset paging by default. Safe polling is a separate opt-in.

Preserve the deployed store's serialization, stream ID hashing, and schema conventions when changing wireup.
