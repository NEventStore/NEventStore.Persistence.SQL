#if NUNIT
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Data;
using System.Data.Common;
using System.Transactions;
using IsolationLevel = System.Transactions.IsolationLevel;
using Microsoft.Data.SqlClient;
using NEventStore.Persistence.AcceptanceTests;
using NEventStore.Persistence.Sql;
using NEventStore.Persistence.Sql.Tests;
using NEventStore.PollingClient;
using NEventStore.Persistence.Sql.SqlDialects;
using NEventStore.Serialization.Binary;
using NUnit.Framework;
using Assert = NUnit.Framework.Assert;

namespace NEventStore.Persistence.MsSql.Tests;

[TestFixture]
public class SafeCheckpointPollingTests
{
	[TestCase(false)]
	[TestCase(true)]
	public Task Bucket_poller_resumes_without_delivering_other_buckets(bool useAsync) =>
		WithDatabase(true, settings => BucketPollingAssertions.StopAndResume(() => Open(settings, new DerivedDialect(true)), useAsync));

	private const string Bucket = "checkpoint-test";
	private static readonly DateTime CommitTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

	[TestCase(false)]
	[TestCase(true)]
	public async Task Legacy_polling_can_miss_a_lower_commit_held_by_an_ambient_writer(bool useAsync)
	{
		await WithDatabase(true, async settings =>
		{
			using var reader = Open(settings, new MsSqlDialect());
			reader.Initialize();
			var seed = await Write(reader, "seed", useAsync);
			var ready = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
			var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
			using var cancel = timeout.Token.Register(() =>
			{
				ready.TrySetCanceled();
				release.TrySetCanceled();
			});
			var delayed = HoldLowerWrite(settings, new MsSqlDialect(), useAsync, ready, release);
			long lower;
			long higher;
			long[] first;
			try
			{
				lower = await ready.Task;
				higher = await Write(reader, "higher", useAsync);
				first = await ReadLegacy(reader, seed, useAsync);
				Assert.That(first, Is.EqualTo(new[] { higher }), "the legacy poll stores the higher checkpoint");
			}
			finally
			{
				release.TrySetResult(true);
				await delayed;
			}

			using var restarted = Open(settings, new MsSqlDialect());
			var remaining = await ReadLegacy(restarted, first.Last(), useAsync);
			Assert.That(remaining, Is.Empty, "the fresh legacy poll cannot recover the skipped commit");
			Assert.That(await ReadLegacy(restarted, seed, useAsync), Is.EqualTo(new[] { lower, higher }),
				"replaying from before the gap proves that the lower commit did commit");
		});
	}

	[TestCase(true, false, false, true)]
	[TestCase(true, true, true, true)]
	[TestCase(true, false, true, false)]
	[TestCase(true, true, false, false)]
	[TestCase(false, false, true, true)]
	[TestCase(false, true, false, true)]
	[TestCase(false, false, false, false)]
	[TestCase(false, true, true, false)]
	[TestCase(true, false, false, true, true)]
	[TestCase(true, true, true, true, true)]
	[TestCase(true, false, true, false, true)]
	[TestCase(false, true, false, false, true)]
	public async Task Safe_polling_resumes_without_missing_commits_or_stalling_at_rollback_gaps(
		bool rcsi, bool useAsync, bool scoped, bool commitLower, bool derived = false)
	{
		await WithDatabase(rcsi, async settings =>
		{
			var dialect = derived ? new DateTimeDialect() : new MsSqlDialect(false, true);
			using var reader = Open(settings, dialect);
			Assert.That(((ISafeCheckpointPolling)reader).SupportsSafeCheckpointPolling, Is.True);
			reader.Initialize();
			var seed = await Write(reader, "seed", useAsync);
			var ready = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
			var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
			using var cancel = timeout.Token.Register(() =>
			{
				ready.TrySetCanceled();
				release.TrySetCanceled();
			});
			var delayed = HoldLowerWrite(settings, dialect, useAsync, ready, release);
			Task<long>? competing = null;
			Task<long[]>? pendingPoll = null;
			long lower;
			long higher;
			string? bucket = scoped ? Bucket : null;
			try
			{
				lower = await ready.Task;
				competing = Task.Run(async () =>
				{
					using var writer = Open(settings, dialect);
					return await Write(writer, "higher", useAsync, scoped ? Bucket : "other-bucket");
				});
				Assert.That(await Task.WhenAny(competing, Task.Delay(TimeSpan.FromSeconds(4), timeout.Token)),
					Is.SameAs(competing), "a different writer can commit before the outer transaction completes");
				higher = await competing;
				Assert.That(higher, Is.GreaterThan(lower));
				if (rcsi)
					Assert.That(await ReadLegacy(reader, seed, useAsync, bucket), Is.EqualTo(new[] { higher }),
						"the higher checkpoint really was published first");

				pendingPoll = Task.Run(async () =>
				{
					var safe = (ISafeCheckpointPolling)reader;
					if (!useAsync) return safe.ReadForPolling(seed, bucket).Select(c => c.CheckpointToken).ToArray();
					var result = new List<long>();
					await safe.ReadForPollingAsync(seed, bucket, Collect(result), timeout.Token);
					return result.ToArray();
				});
				await AssertReaderFenceIsWaiting(settings, timeout.Token);
				Assert.That(pendingPoll.IsCompleted, Is.False, "the reader must not expose the higher commit yet");
			}
			finally
			{
				release.TrySetResult(commitLower);
				await delayed;
				if (competing != null) await competing;
				if (pendingPoll != null) await pendingPoll;
			}

			Assert.That(await pendingPoll!, Is.EqualTo(commitLower ? new[] { lower, higher } : new[] { higher }));
			var first = await PollOne(reader, seed, bucket, useAsync);
			Assert.That(first, Is.EqualTo(commitLower ? lower : higher));
			using var restarted = Open(settings, dialect);
			if (commitLower)
				Assert.That(await PollOne(restarted, first, bucket, useAsync), Is.EqualTo(higher));
			else
				Assert.That(((ISafeCheckpointPolling)restarted).ReadForPolling(first, bucket), Is.Empty);
		});
	}

	[Test]
	public async Task Canceling_a_waiting_poll_does_not_deliver_or_leave_the_fence_held()
	{
		await WithDatabase(true, async settings =>
		{
			var dialect = new MsSqlDialect(false, true);
			using var engine = Open(settings, dialect);
			engine.Initialize();
			var ready = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
			var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
			using var cancellation = new CancellationTokenSource();
			using var signal = timeout.Token.Register(() =>
			{
				ready.TrySetCanceled();
				release.TrySetCanceled();
				cancellation.Cancel();
			});
			var writer = HoldLowerWrite(settings, dialect, true, ready, release);
			var safe = (ISafeCheckpointPolling)engine;
			var received = new List<long>();
			Task? waitingPoll = null;
			long lower;
			try
			{
				lower = await ready.Task;
				waitingPoll = safe.ReadForPollingAsync(0, Bucket, Collect(received), cancellation.Token);
				await AssertReaderFenceIsWaiting(settings, timeout.Token);
				cancellation.Cancel();
				await Assert.CatchAsync<OperationCanceledException>(() => waitingPoll);
				Assert.That(received, Is.Empty);
			}
			finally
			{
				release.TrySetResult(true);
				await writer;
				if (waitingPoll != null)
					await Task.WhenAny(waitingPoll, Task.Delay(TimeSpan.FromSeconds(5)));
			}
			Assert.That(safe.ReadForPolling(0, Bucket).Select(c => c.CheckpointToken), Is.EqualTo(new[] { lower }));
		});
	}

	[Test]
	public async Task A_new_append_does_not_move_the_window_while_the_reader_is_paging()
	{
		await WithDatabase(true, async settings =>
		{
			var dialect = new MsSqlDialect(false, true);
			using var reader = Open(settings, dialect);
			reader.Initialize();
			var first = await Write(reader, "first", false);
			var second = await Write(reader, "second", false);
			var safe = (ISafeCheckpointPolling)reader;
			using var pages = safe.ReadForPolling(0, Bucket).GetEnumerator();
			Assert.That(pages.MoveNext(), Is.True);
			Assert.That(pages.Current.CheckpointToken, Is.EqualTo(first));

			using var writer = Open(settings, dialect);
			writer.DeleteStream(Bucket, "first");
			var newer = await Write(writer, "newer", false);

			Assert.That(pages.MoveNext(), Is.True);
			Assert.That(pages.Current.CheckpointToken, Is.EqualTo(second));
			Assert.That(pages.MoveNext(), Is.False, "new appends cannot extend the current poll");
			Assert.That(safe.ReadForPolling(second, Bucket).Select(c => c.CheckpointToken),
				Is.EqualTo(new[] { newer }));
		});
	}

	[Test]
	public async Task Failure_to_acquire_the_gate_does_not_insert_a_commit()
	{
		await WithDatabase(true, async settings =>
		{
			var dialect = new MsSqlDialect(false, true);
			using var reader = Open(settings, dialect);
			reader.Initialize();

			using var holder = new SqlConnection(settings);
			await holder.OpenAsync();
			using var transaction = holder.BeginTransaction();
			using var lockCommand = holder.CreateCommand();
			lockCommand.Transaction = transaction;
			lockCommand.CommandText = """
				DECLARE @result int;
				EXEC @result = sys.sp_getapplock
				    @Resource = N'NEventStore:Commits:CheckpointWriter',
				    @LockMode = N'Exclusive', @LockOwner = N'Transaction',
				    @DbPrincipal = N'public';
				SELECT @result;
				""";
			Assert.That((int)(await lockCommand.ExecuteScalarAsync())!, Is.GreaterThanOrEqualTo(0));

			using var timedOutWriter = Open(settings, new ImmediateLockTimeoutDialect());
			var failure = await Assert.ThrowsAsync<StorageException>(async () =>
				await Write(timedOutWriter, "timed-out", true));
			Assert.That((failure!.InnerException as SqlException)?.Number, Is.EqualTo(51072));

			transaction.Rollback();
			Assert.That(((ISafeCheckpointPolling)reader).ReadForPolling(0, Bucket), Is.Empty);
			Assert.That(await Write(reader, "timed-out", true), Is.EqualTo(1),
				"the failed batch must not even allocate a checkpoint");
		});
	}

	private sealed class ImmediateLockTimeoutDialect() : MsSqlDialect(false, true)
	{
		// SET options issued by a parameterized command are scoped to that batch.
		public override string PersistCommit => "SET LOCK_TIMEOUT 0;\n" + base.PersistCommit;
	}

	[Test]
	public void Safe_mode_rejects_disabled_or_unqualified_dialects_and_ambient_reads()
	{
		using var legacy = Open("Server=unused", new MsSqlDialect());
		var legacyReader = (ISafeCheckpointPolling)legacy;
		Assert.That(legacyReader.SupportsSafeCheckpointPolling, Is.False);
		Assert.Throws<NotSupportedException>(() => legacyReader.ReadForPolling(0, null));

		using var engine = Open("Server=unused", new MsSqlDialect(false, true));
		var reader = (ISafeCheckpointPolling)engine;
		Assert.That(reader.SupportsSafeCheckpointPolling, Is.True);
		var deferred = reader.ReadForPolling(0, null);
		using var ambient = new TransactionScope();
		Assert.Throws<InvalidOperationException>(() => reader.ReadForPolling(0, null));
		Assert.Throws<InvalidOperationException>(() => deferred.ToArray());
		Assert.Throws<InvalidOperationException>(() => reader.ReadForPollingAsync(0, null, Collect([])));
	}

	[Test]
	public void Derived_dialect_inherits_safe_polling_only_when_it_opts_in()
	{
		using var optedIn = Open("Server=unused", new DerivedDialect(true));
		using var legacy = Open("Server=unused", new DerivedDialect(false));
		Assert.That(((ISafeCheckpointPolling)optedIn).SupportsSafeCheckpointPolling, Is.True);
		Assert.That(((ISafeCheckpointPolling)legacy).SupportsSafeCheckpointPolling, Is.False);
	}

	[Test]
	public void Derived_dialects_cannot_advertise_safe_polling_when_replacing_protocol_hooks()
	{
		MsSqlDialect[] dialects = [new ImmediateLockTimeoutDialect(), new ExplicitPersistDialect(),
			new TransactionDialect(), new StatementDialect(), new OffsetDialect(), new NonPagingDialect()];
		foreach (var dialect in dialects)
		{
			using var engine = Open("Server=unused", dialect);
			var reader = (ISafeCheckpointPolling)engine;
			Assert.That(reader.SupportsSafeCheckpointPolling, Is.False, dialect.GetType().Name);
			Assert.Throws<NotSupportedException>(() => reader.ReadForPolling(0, null));
			Assert.Throws<NotSupportedException>(() => reader.ReadForPollingAsync(0, null, Collect([])));
		}
	}

	private class DerivedDialect(bool enabled) : MsSqlDialect(false, enabled);

	private sealed class DateTimeDialect() : DerivedDialect(true)
	{
		public override DateTime ToDateTime(object value) => base.ToDateTime(value).ToUniversalTime();
	}

	private sealed class ExplicitPersistDialect() : DerivedDialect(true), ISqlDialect
	{
		string ISqlDialect.PersistCommit => new MsSqlDialect().PersistCommit;
	}

	private sealed class TransactionDialect() : DerivedDialect(true)
	{
		public override DbTransaction? OpenTransaction(DbConnection connection) => null;
	}

	private sealed class StatementDialect() : DerivedDialect(true)
	{
		public override IDbStatement BuildStatement(TransactionScope? scope, ConnectionScope connection,
			DbTransaction? transaction) => throw new NotImplementedException();
	}

	private sealed class OffsetDialect() : DerivedDialect(true)
	{
		protected override string? GetCheckpointKeysetQuery(bool scoped, bool bounded, int pageSize) => null;
	}

	private sealed class NonPagingDialect() : DerivedDialect(true)
	{
		public override bool CanPage => false;
	}

	private static Task HoldLowerWrite(string settings, MsSqlDialect dialect, bool useAsync,
		TaskCompletionSource<long> ready, TaskCompletionSource<bool> release) => Task.Run(async () =>
	{
		using var scope = new TransactionScope(TransactionScopeOption.RequiresNew,
			new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted },
			TransactionScopeAsyncFlowOption.Enabled);
		using var writer = Open(settings, dialect, TransactionScopeOption.Required);
		try
		{
			ready.TrySetResult(await Write(writer, "lower", useAsync));
			if (await release.Task) scope.Complete();
		}
		catch (Exception error)
		{
			ready.TrySetException(error);
			throw;
		}
	});

	private static async Task AssertReaderFenceIsWaiting(string settings, CancellationToken cancellationToken)
	{
		using var probe = new SqlConnection(settings);
		await probe.OpenAsync(cancellationToken);
		using var command = probe.CreateCommand();
		command.CommandText = """
			SELECT COUNT(*) FROM sys.dm_tran_locks
			WHERE resource_type = 'APPLICATION' AND resource_database_id = DB_ID()
			  AND request_mode = 'X' AND request_status = 'WAIT';
			""";
		var clock = Stopwatch.StartNew();
		while (clock.Elapsed < TimeSpan.FromSeconds(10))
		{
			if ((int)(await command.ExecuteScalarAsync(cancellationToken))! > 0) return;
			await Task.Delay(25, cancellationToken);
		}
		Assert.Fail("the safe reader must wait for the in-flight writer at the checkpoint fence");
	}

	private static async Task<long> PollOne(IPersistStreams engine, long after, string? bucket, bool useAsync)
	{
		var store = new OptimisticEventStore(engine, [new PassThroughHook()], []);
		var received = new ConcurrentQueue<long>();
		using var completed = new ManualResetEventSlim();
		if (useAsync)
		{
			var observer = new LambdaAsyncObserver<ICommit>((commit, _) =>
			{
				received.Enqueue(commit.CheckpointToken);
				return Task.FromResult(false);
			}, onCompletedAsync: _ =>
			{
				completed.Set();
				return Task.CompletedTask;
			});
			using var client = new AsyncPollingClient(store.Advanced, observer);
			if (bucket == null) client.Start(after, requireSafePolling: true);
			else client.Start(bucket, after, requireSafePolling: true);
			bool gotCommit = completed.Wait(TimeSpan.FromSeconds(5));
			await client.StopAsync();
			Assert.That(gotCommit, Is.True);
		}
		else
		{
			using var client = new PollingClient2(store.Advanced, commit =>
			{
				received.Enqueue(commit.CheckpointToken);
				completed.Set();
				return PollingClient2.HandlingResult.Stop;
			}, waitInterval: 10000);
			if (bucket == null) client.StartFrom(after, requireSafePolling: true);
			else client.StartFromBucket(bucket, after, requireSafePolling: true);
			client.PollNow();
			Assert.That(completed.Wait(TimeSpan.FromSeconds(5)), Is.True);
		}
		return received.Single();
	}

	private sealed class PassThroughHook : PipelineHookBase;

	private static async Task<long> Write(IPersistStreams engine, string streamId, bool useAsync, string bucket = Bucket)
	{
		var attempt = streamId.BuildAttempt(CommitTime, bucket);
		var commit = useAsync ? await engine.CommitAsync(attempt, CancellationToken.None) : engine.Commit(attempt);
		return commit!.CheckpointToken;
	}

	private static async Task<long[]> ReadLegacy(IPersistStreams engine, long after, bool useAsync, string? bucket = Bucket)
	{
		if (!useAsync)
			return (bucket == null ? engine.GetFrom(after) : engine.GetFrom(bucket, after))
				.Select(c => c.CheckpointToken).ToArray();
		var results = new List<long>();
		if (bucket == null) await engine.GetFromAsync(after, Collect(results), CancellationToken.None);
		else await engine.GetFromAsync(bucket, after, Collect(results), CancellationToken.None);
		return results.ToArray();
	}

	private static LambdaAsyncObserver<ICommit> Collect(List<long> results) =>
		new((commit, _) =>
		{
			results.Add(commit.CheckpointToken);
			return Task.FromResult(true);
		}, (error, _) => Task.FromException(error));

	private static IPersistStreams Open(string settings, MsSqlDialect dialect, TransactionScopeOption? scope = null)
	{
#if NET8_0_OR_GREATER
		AppContext.SetSwitch("System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", true);
#endif
		var serializer = new BinarySerializer();
		return new SqlPersistenceFactory(new NetStandardConnectionFactory(SqlClientFactory.Instance, settings),
			serializer, new DefaultEventSerializer(serializer), dialect, scopeOption: scope, pageSize: 1).Build();
	}

	private static async Task WithDatabase(bool rcsi, Func<string, Task> test)
	{
		var settings = new SqlConnectionStringBuilder(
			Environment.GetEnvironmentVariable("NEventStore.MsSql")
			?? throw new InvalidOperationException("Set NEventStore.MsSql to a disposable SQL Server."))
		{
			InitialCatalog = "master", Pooling = false, Enlist = false
		};
		var db = "NEventStore_Issue72_" + Guid.NewGuid().ToString("N");
		using var admin = new SqlConnection(settings.ConnectionString);
		await admin.OpenAsync();
		using var cmd = admin.CreateCommand();
		cmd.CommandText = $"CREATE DATABASE [{db}]";
		await cmd.ExecuteNonQueryAsync();
		try
		{
			if (rcsi)
			{
				cmd.CommandText = $"ALTER DATABASE [{db}] SET READ_COMMITTED_SNAPSHOT ON";
				await cmd.ExecuteNonQueryAsync();
			}
			settings.InitialCatalog = db;
			settings.Enlist = true;
			await test(settings.ConnectionString);
		}
		finally
		{
			cmd.CommandText = $"DROP DATABASE [{db}]";
			await cmd.ExecuteNonQueryAsync();
		}
	}
}
#endif
