#if NUNIT
using System.Data.Common;
using Microsoft.Data.Sqlite;
using NEventStore.Persistence.AcceptanceTests;
using NEventStore.Persistence.Sql;
using NEventStore.Persistence.Sql.Tests;
using NEventStore.Persistence.Sql.SqlDialects;
using NEventStore.Serialization.Binary;
using NUnit.Framework;
using Assert = NUnit.Framework.Assert;

namespace NEventStore.Persistence.Sqlite.Tests;

[TestFixture]
public sealed class SafeCheckpointPollingTests
{
	[TestCase(true, false)]
	[TestCase(true, true)]
	[TestCase(false, false)]
	[TestCase(false, true)]
	public Task Bucket_poller_resumes_without_delivering_other_buckets(bool microsoft, bool useAsync) =>
		WithDatabase(microsoft, true, (factory, settings, _) =>
			BucketPollingAssertions.StopAndResume(() => Open(factory, settings, microsoft, true), useAsync));

	[TestCase(true, true, false, false)]
	[TestCase(true, true, true, true)]
	[TestCase(true, false, false, true)]
	[TestCase(true, false, true, false)]
	[TestCase(false, true, true, false)]
	[TestCase(false, true, false, true)]
	[TestCase(false, false, true, true)]
	[TestCase(false, false, false, false)]
	public async Task Poll_does_not_deliver_pending_rows_and_resumes_after_commit_or_rollback(
		bool microsoft, bool wal, bool useAsync, bool rollback)
	{
		await WithDatabase(microsoft, wal, async (factory, settings, writer) =>
		{
			using var engine = Open(factory, settings, microsoft, true);
			engine.Initialize();
			var first = engine.Commit("first".BuildAttempt(bucketId: "test"))!.CheckpointToken;
			var safe = (ISafeCheckpointPolling)engine;
			Assert.That(safe.SupportsSafeCheckpointPolling, Is.True);

			using (var pending = writer.BeginTransaction())
			{
				Assert.That(Command(writer, """
					INSERT INTO Commits (BucketId, StreamId, StreamIdOriginal, StreamRevision, Items,
					    CommitId, CommitSequence, CommitStamp, Headers, Payload)
					SELECT BucketId, 'pending', 'pending', StreamRevision, Items,
					    CommitId, CommitSequence, CommitStamp, Headers, Payload FROM Commits;
					SELECT last_insert_rowid();
					""", pending), Is.EqualTo(first + 1));
				// The poll must complete before we release the writer, including in WAL.
				var poll = Task.Run(() => Read(safe, 0, useAsync, useAsync ? "test" : null));
				Assert.That(await Task.WhenAny(poll, Task.Delay(5000)), Is.SameAs(poll));
				Assert.That(await poll, Is.EqualTo(new[] { first }));
				if (rollback) pending.Rollback(); else pending.Commit();
			}

			using var resumed = Open(factory, settings, microsoft, true);
			var last = rollback ? resumed.Commit("after".BuildAttempt(bucketId: "test"))!.CheckpointToken : first + 1;
			Assert.That(await Read((ISafeCheckpointPolling)resumed, first, useAsync, useAsync ? "test" : null),
				Is.EqualTo(new[] { last }));
		});
	}

	[TestCase(true)]
	[TestCase(false)]
	public async Task Wal_writer_can_finish_during_a_handler_and_is_not_in_the_current_window(bool useAsync)
	{
		await WithDatabase(true, true, async (factory, settings, _) =>
		{
			using var reader = Open(factory, settings, true, true);
			reader.Initialize();
			var first = reader.Commit("first".BuildAttempt())!.CheckpointToken;
			var second = reader.Commit("second".BuildAttempt())!.CheckpointToken;
			long appended = 0;
			var safe = (ISafeCheckpointPolling)reader;
			var result = await Read(safe, 0, useAsync, null, checkpoint =>
			{
				if (checkpoint != first) return;
				// A separate execution context must own the writer connection.
				var write = Task.Run(() =>
				{
					using var writer = Open(factory, settings, true, true);
					return writer.Commit("new".BuildAttempt())!.CheckpointToken;
				});
				Assert.That(write.Wait(TimeSpan.FromSeconds(5)), Is.True);
				appended = write.GetAwaiter().GetResult();
			});
			Assert.That(result, Is.EqualTo(new[] { first, second }));
			Assert.That(await Read(safe, second, useAsync, null), Is.EqualTo(new[] { appended }));
		});
	}

	[TestCase(true)]
	[TestCase(false)]
	public async Task Plain_rowid_schema_is_rejected_even_though_legacy_writes_can_reuse_a_checkpoint(bool microsoft)
	{
		await WithDatabase(microsoft, true, async (factory, settings, connection) =>
		{
			using var legacy = Open(factory, settings, microsoft, false, new PlainRowId());
			legacy.Initialize();
			var first = legacy.Commit("first".BuildAttempt())!.CheckpointToken;
			Command(connection, "DELETE FROM Commits;");
			Assert.That(legacy.Commit("replacement".BuildAttempt())!.CheckpointToken, Is.EqualTo(first));

			using var engine = Open(factory, settings, microsoft, true);
			engine.Initialize();
			var safe = (ISafeCheckpointPolling)engine;
			Assert.That(safe.SupportsSafeCheckpointPolling, Is.True, "dialect eligibility is checked before connecting");
			Assert.That((await Assert.ThrowsAsync<StorageException>(() => Read(safe, first, true, null)))!.Message,
				Does.Contain("AUTOINCREMENT"));
			Assert.That(Assert.Throws<StorageException>(() => safe.ReadForPolling(first, null).ToArray())!.Message,
				Does.Contain("AUTOINCREMENT"));
		});
	}

	[Test]
	public async Task A_shared_cache_reader_with_dirty_reads_enabled_is_rejected()
	{
		var settings = new SqliteConnectionStringBuilder
		{
			DataSource = "nes-safe-" + Guid.NewGuid().ToString("N"),
			Mode = SqliteOpenMode.Memory,
			Cache = SqliteCacheMode.Shared,
			Pooling = false
		}.ConnectionString;
		using var keepAlive = new SqliteConnection(settings);
		keepAlive.Open();
		using var engine = Open(SqliteFactory.Instance, settings, true, true);
		engine.Initialize();
		var checkpoint = engine.Commit("committed".BuildAttempt())!.CheckpointToken;
		Assert.That(await Read((ISafeCheckpointPolling)engine, 0, true, null), Is.EqualTo(new[] { checkpoint }));

		using var dirty = Open(SqliteFactory.Instance, settings, true, true,
			connections: new DirtyReadConnectionFactory(settings));
		Assert.That((await Assert.ThrowsAsync<StorageException>(() => Read((ISafeCheckpointPolling)dirty, 0, true, null)))!.Message,
			Does.Contain("read_uncommitted=OFF"));
	}

	[Test]
	public void Derived_paging_override_does_not_qualify()
	{
		using var engine = Open(SqliteFactory.Instance, "Data Source=:memory:", true, true, new OffsetDialect());
		Assert.That(((ISafeCheckpointPolling)engine).SupportsSafeCheckpointPolling, Is.False);
	}

	private static async Task<long[]> Read(ISafeCheckpointPolling safe, long after, bool useAsync, string? bucket,
		Action<long>? onRead = null)
	{
		if (!useAsync)
			return safe.ReadForPolling(after, bucket).Select(c => { onRead?.Invoke(c.CheckpointToken); return c.CheckpointToken; }).ToArray();

		var result = new List<long>();
		await safe.ReadForPollingAsync(after, bucket, new LambdaAsyncObserver<ICommit>((commit, _) =>
		{
			onRead?.Invoke(commit.CheckpointToken);
			result.Add(commit.CheckpointToken);
			return Task.FromResult(true);
		}));
		return result.ToArray();
	}

	private static IPersistStreams Open(DbProviderFactory factory, string settings, bool microsoft, bool safe,
		SqliteDialect? dialect = null, IConnectionFactory? connections = null)
	{
#if NET8_0_OR_GREATER
		AppContext.SetSwitch("System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", true);
#endif
		var serializer = new BinarySerializer();
		return new SqlPersistenceFactory(connections ?? new NetStandardConnectionFactory(factory, settings), serializer,
			new DefaultEventSerializer(serializer), dialect ?? (microsoft ? new DerivedMicrosoftDialect(safe) : new SqliteDialect(safe)),
			pageSize: 1).Build();
	}

	private static async Task WithDatabase(bool microsoft, bool wal, Func<DbProviderFactory, string, DbConnection, Task> test)
	{
		string directory = Path.Combine(Path.GetTempPath(), "nes-safe-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			DbProviderFactory factory = microsoft ? SqliteFactory.Instance : System.Data.SQLite.SQLiteFactory.Instance;
			string settings = "Data Source=" + Path.Combine(directory, "store.db") + ";Pooling=False;Default Timeout=2";
			using var connection = factory.CreateConnection()!;
			connection.ConnectionString = settings;
			connection.Open();
			Assert.That(Command(connection, "PRAGMA journal_mode = " + (wal ? "WAL" : "DELETE")), Is.EqualTo(wal ? "wal" : "delete"));
			await test(factory, settings, connection);
		}
		finally { Directory.Delete(directory, recursive: true); }
	}

	private static object? Command(DbConnection connection, string sql, DbTransaction? transaction = null)
	{
		using var command = connection.CreateCommand();
		command.Transaction = transaction;
		command.CommandText = sql;
		return command.ExecuteScalar();
	}

	private sealed class DirtyReadConnectionFactory(string settings) : IConnectionFactory
	{
		public ConnectionScope Open() => new(settings + "-dirty", () =>
		{
			var connection = new SqliteConnection(settings);
			connection.Open();
			Command(connection, "PRAGMA read_uncommitted=ON;");
			return connection;
		});

		public Task<ConnectionScope> OpenAsync(CancellationToken cancellationToken = default) => Task.FromResult(Open());

		public Type GetDbProviderFactoryType() => typeof(SqliteFactory);
	}

	private sealed class PlainRowId : SqliteDialect
	{
		public override string InitializeStorage => base.InitializeStorage.Replace(" AUTOINCREMENT", "");
	}

	private sealed class OffsetDialect() : MicrosoftDataSqliteDialect(true)
	{
		protected override string? GetCheckpointKeysetQuery(bool scoped, bool bounded, int pageSize) => null;
	}

	private sealed class DerivedMicrosoftDialect(bool safe) : MicrosoftDataSqliteDialect(safe);
}
#endif
