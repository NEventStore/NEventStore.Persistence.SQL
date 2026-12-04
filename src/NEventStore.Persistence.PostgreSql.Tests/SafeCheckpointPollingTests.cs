#if NUNIT
using System.Transactions;
using NEventStore.Persistence.AcceptanceTests;
using NEventStore.Persistence.Sql;
using NEventStore.Persistence.Sql.Tests;
using NEventStore.Persistence.Sql.SqlDialects;
using NEventStore.Serialization.Binary;
using Npgsql;
using NUnit.Framework;
using Assert = NUnit.Framework.Assert;

namespace NEventStore.Persistence.PostgreSql.Tests;

[TestFixture]
public sealed class SafeCheckpointPollingTests
{
	[TestCase(false)]
	[TestCase(true)]
	public Task Bucket_poller_resumes_without_delivering_other_buckets(bool useAsync) =>
		WithSchema(settings => BucketPollingAssertions.StopAndResume(() => Open(settings, new DerivedDialect()), useAsync));

	private const string Bucket = "checkpoint-test";
	private static readonly DateTime CommitTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

	[TestCase(false, false)]
	[TestCase(false, true)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public async Task Waits_for_earlier_ambient_writer_without_serializing_writers(bool useAsync, bool rollback)
	{
		await WithSchema(async settings =>
		{
			using var reader = Open(settings, new DerivedDialect());
			reader.Initialize();
			var seed = await Write(reader, "seed", useAsync);
			var safe = (ISafeCheckpointPolling)reader;
			Assert.That(safe.SupportsSafeCheckpointPolling, Is.True);
			var ready = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
			var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var held = Task.Run(async () =>
			{
				using var ambient = new TransactionScope(TransactionScopeOption.RequiresNew,
					new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted },
					TransactionScopeAsyncFlowOption.Enabled);
				using var writer = Open(settings, new DerivedDialect(), TransactionScopeOption.Required);
				try
				{
					ready.TrySetResult(await Write(writer, "lower", useAsync));
					if (await release.Task) ambient.Complete();
				}
				catch (Exception error) { ready.TrySetException(error); throw; }
			});

			Task<long[]>? polling = null;
			long lower, higher;
			string? bucket = useAsync ? Bucket : null;
			try
			{
				Assert.That(await Task.WhenAny(ready.Task, Task.Delay(5000)), Is.SameAs(ready.Task));
				lower = await ready.Task;
				higher = await Write(reader, "higher", useAsync);
				Assert.That(higher, Is.GreaterThan(lower));
				Assert.That(reader.GetFrom(seed).Select(c => c.CheckpointToken), Is.EqualTo(new[] { higher }),
					"the higher write really committed while the lower transaction was open");

				polling = Task.Run(() => Read(safe, seed, useAsync, bucket));
				using var observer = new NpgsqlConnection(settings);
				await observer.OpenAsync();
				var until = DateTime.UtcNow.AddSeconds(5);
				while (DateTime.UtcNow < until && !polling.IsCompleted &&
					!Convert.ToBoolean(await Scalar(observer, """
						SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory'
							AND NOT granted AND objid = 'commits'::regclass::oid);
						""")))
					await Task.Delay(25);
				Assert.That(polling.IsCompleted, Is.False, "the reader must wait for the lower checkpoint");
				Assert.That(DateTime.UtcNow, Is.LessThan(until), "the polling fence must be visible in pg_locks");
			}
			finally
			{
				release.TrySetResult(!rollback);
				await held;
				if (polling != null) await polling;
			}

			Assert.That(await polling!, Is.EqualTo(rollback ? new[] { higher } : new[] { lower, higher }));
			using var restarted = Open(settings, new DerivedDialect());
			Assert.That(await Read((ISafeCheckpointPolling)restarted, rollback ? higher : lower, useAsync, bucket),
				Is.EqualTo(rollback ? Array.Empty<long>() : new[] { higher }));
		});
	}

	[Test]
	public async Task A_cached_sequence_can_publish_a_late_lower_checkpoint_and_is_rejected()
	{
		await WithSchema(async settings =>
		{
			using var engine = Open(settings, new DerivedDialect());
			engine.Initialize();
			using var a = new NpgsqlConnection(settings);
			using var b = new NpgsqlConnection(settings);
			await a.OpenAsync();
			await b.OpenAsync();
			await Scalar(a, "ALTER SEQUENCE commits_checkpointnumber_seq CACHE 10;");
			var seed = await Write(engine, "seed", true);
			var first = await AppendFromSeed(a, "first", seed);
			var high = await AppendFromSeed(b, "high", seed);
			var late = await AppendFromSeed(a, "late", seed);
			Assert.That(late, Is.GreaterThan(first).And.LessThan(high));

			var reader = (ISafeCheckpointPolling)engine;
			var error = await Assert.ThrowsAsync<StorageException>(() => Read(reader, 0, true, null));
			Assert.That(error!.Message, Does.Contain("CACHE 1"));
			await Scalar(b, "ALTER SEQUENCE commits_checkpointnumber_seq CACHE 1;");
			var afterChange = await AppendFromSeed(a, "after-change", seed);
			Assert.That(afterChange, Is.GreaterThan(high), "the formerly cached backend must stop issuing smaller values");
			var checkpoint = await Write(engine, "after", true);
			Assert.That(await Read(reader, high, true, null), Is.EqualTo(new[] { afterChange, checkpoint }));
			Assert.That(await Read(reader, 0, true, null), Is.EqualTo(new[] { seed, first, late, high, afterChange, checkpoint }),
				"a replay from before the unsafe cursor still finds the historically late commit");
		});
	}

	[Test]
	public async Task Writer_waits_before_allocating_a_checkpoint()
	{
		await WithSchema(async settings =>
		{
			using var engine = Open(settings, new DerivedDialect());
			engine.Initialize();
			var first = await Write(engine, "first", false);
			using var blocker = new NpgsqlConnection(settings);
			await blocker.OpenAsync();
			using var transaction = blocker.BeginTransaction();
			await Scalar(blocker, """
				SELECT pg_advisory_xact_lock(1313166080, 'commits'::regclass::oid::integer);
				""", transaction);
			var pending = Task.Run(() => Write(engine, "waiting", true));
			try
			{
				var until = DateTime.UtcNow.AddSeconds(5);
				while (DateTime.UtcNow < until && !pending.IsCompleted &&
					!Convert.ToBoolean(await Scalar(blocker, """
						SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory'
							AND NOT granted AND objid = 'commits'::regclass::oid);
						""", transaction)))
					await Task.Delay(25);
				Assert.That(DateTime.UtcNow, Is.LessThan(until));
				Assert.That(pending.IsCompleted, Is.False);
				Assert.That(Convert.ToInt64(await Scalar(blocker,
					"SELECT last_value FROM commits_checkpointnumber_seq;", transaction)), Is.EqualTo(first));
			}
			finally
			{
				transaction.Rollback();
				await pending;
			}
			Assert.That(await pending, Is.EqualTo(first + 1));
		});
	}

	[Test]
	public async Task The_timestamp_without_time_zone_dialect_also_qualifies()
	{
		await WithSchema(async settings =>
		{
			using var engine = Open(settings, new PostgreSqlDialect(enableSafeCheckpointPolling: true));
			engine.Initialize();
			var first = engine.Commit("first".BuildAttempt(DateTime.SpecifyKind(CommitTime, DateTimeKind.Unspecified), Bucket))!;
			Assert.That(await Read((ISafeCheckpointPolling)engine, 0, true, Bucket), Is.EqualTo(new[] { first.CheckpointToken }));
		});
	}

	private static async Task<long> AppendFromSeed(NpgsqlConnection connection, string stream, long seed)
	{
		using var command = new NpgsqlCommand("""
			INSERT INTO Commits (BucketId, StreamId, StreamIdOriginal, StreamRevision, Items,
				CommitId, CommitSequence, CommitStamp, Headers, Payload)
			SELECT BucketId, @stream, @stream, StreamRevision, Items,
				CommitId, CommitSequence, CommitStamp, Headers, Payload FROM Commits WHERE CheckpointNumber = @seed
			RETURNING CheckpointNumber;
			""", connection);
		command.Parameters.AddWithValue("stream", stream);
		command.Parameters.AddWithValue("seed", seed);
		return Convert.ToInt64(await command.ExecuteScalarAsync());
	}

	private static async Task<long[]> Read(ISafeCheckpointPolling safe, long after, bool useAsync, string? bucket)
	{
		if (!useAsync)
			return safe.ReadForPolling(after, bucket).Select(c => c.CheckpointToken).ToArray();
		var received = new List<long>();
		await safe.ReadForPollingAsync(after, bucket, new LambdaAsyncObserver<ICommit>((commit, _) =>
		{
			received.Add(commit.CheckpointToken);
			return Task.FromResult(true);
		}, (error, _) => Task.FromException(error)));
		return received.ToArray();
	}

	private static async Task<long> Write(IPersistStreams engine, string stream, bool useAsync)
	{
		var attempt = stream.BuildAttempt(CommitTime, Bucket);
		var commit = useAsync ? await engine.CommitAsync(attempt, CancellationToken.None) : engine.Commit(attempt);
		return commit!.CheckpointToken;
	}

	private static IPersistStreams Open(string settings, CommonSqlDialect dialect, TransactionScopeOption? scope = null)
	{
#if NET8_0_OR_GREATER
		AppContext.SetSwitch("System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", true);
#endif
		var serializer = new BinarySerializer();
		return new SqlPersistenceFactory(new NetStandardConnectionFactory(NpgsqlFactory.Instance, settings),
			serializer, new DefaultEventSerializer(serializer), dialect, scopeOption: scope, pageSize: 1).Build();
	}

	private static async Task WithSchema(Func<string, Task> test)
	{
		var settings = new NpgsqlConnectionStringBuilder(
			Environment.GetEnvironmentVariable("NEventStore.PostgreSql")
			?? throw new InvalidOperationException("Set NEventStore.PostgreSql to a disposable PostgreSQL server."))
		{
			Enlist = true, Pooling = false, CommandTimeout = 12
		};
		using var admin = new NpgsqlConnection(settings.ConnectionString);
		await admin.OpenAsync();
		string schema = "nes_safe_" + Guid.NewGuid().ToString("N");
		await Scalar(admin, "CREATE SCHEMA " + schema);
		try
		{
			settings.SearchPath = schema;
			await test(settings.ConnectionString);
		}
		finally { await Scalar(admin, "DROP SCHEMA " + schema + " CASCADE;"); }
	}

	private static async Task<object?> Scalar(NpgsqlConnection connection, string sql, NpgsqlTransaction? transaction = null)
	{
		using var command = new NpgsqlCommand(sql, connection, transaction);
		return await command.ExecuteScalarAsync();
	}

	private sealed class DerivedDialect() : PostgreNpgsql6Dialect(npgsql6timestamp: true, enableSafeCheckpointPolling: true);
}
#endif
