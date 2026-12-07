#if NUNIT
using System.Transactions;
using NEventStore.Persistence.AcceptanceTests;
using NEventStore.PollingClient;
using NEventStore.Persistence.Sql;
using NEventStore.Persistence.Sql.Tests;
using NEventStore.Persistence.Sql.SqlDialects;
using NEventStore.Serialization.Binary;
using NUnit.Framework;
using Oracle.ManagedDataAccess.Client;
using Assert = NUnit.Framework.Assert;

namespace NEventStore.Persistence.Oracle.Tests;

#if NET8_0_OR_GREATER
internal static class OracleNetworkTestSetup
{
	[System.Runtime.CompilerServices.ModuleInitializer]
	internal static void Configure()
	{
		// ODP.NET only accepts this process-wide option before the first connection.
		// Use in-band cancellation for the Docker-published listener in CI.
		if (string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase))
			OracleConfiguration.DisableOOB = true;
	}
}
#endif

[TestFixture]
public sealed class SafeCheckpointPollingTests
{
	[TestCase(false)]
	[TestCase(true)]
	public Task Bucket_poller_resumes_without_delivering_other_buckets(bool useAsync) =>
		WithUser((settings, _, _) => BucketPollingAssertions.StopAndResume(() => Open(settings, new DerivedDialect()), useAsync));

	private const string Bucket = "checkpoint-test";
	private static readonly DateTime CommitTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

	[TestCase(false, false)]
	[TestCase(false, true)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public async Task Waits_for_earlier_ambient_writer_without_serializing_writers(bool useAsync, bool rollback)
	{
		await WithUser(async (settings, admin, user) =>
		{
			using var reader = Open(settings, new DerivedDialect());
			reader.Initialize();
			var seed = await Write(reader, "seed", useAsync);
			var safe = (ISafeCheckpointPolling)reader;
			Assert.That(safe.SupportsSafeCheckpointPolling, Is.True);
			Assert.That(seed, Is.GreaterThan(0), "the opt-in append returns the actual generated checkpoint");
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

			Task<long[]>? poll = null;
			long lower, higher;
			string? bucket = useAsync ? Bucket : null;
			try
			{
				Assert.That(await Task.WhenAny(ready.Task, Task.Delay(8000)), Is.SameAs(ready.Task));
				lower = await ready.Task;
				higher = await Write(reader, "higher", useAsync);
				Assert.That(higher, Is.GreaterThan(lower));
				Assert.That(reader.GetFrom(seed).Select(c => c.CheckpointToken), Is.EqualTo(new[] { higher }),
					"the higher write committed while the lower transaction was open");

				poll = Task.Run(() => Read(safe, seed, useAsync, bucket));
				await AssertFenceWait(admin, user, poll);
			}
			finally
			{
				release.TrySetResult(!rollback);
				await held;
				if (poll != null) await poll;
			}

			Assert.That(await poll!, Is.EqualTo(rollback ? new[] { higher } : new[] { lower, higher }));
			using var restarted = Open(settings, new DerivedDialect());
			Assert.That(await Read((ISafeCheckpointPolling)restarted, rollback ? higher : lower, useAsync, bucket),
				Is.EqualTo(rollback ? Array.Empty<long>() : new[] { higher }));
		});
	}

	[TestCase(false, false)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public Task A_failed_fence_does_not_deliver_commits_and_a_new_read_can_resume(bool useAsync, bool cancel) =>
		WithUser(async (settings, admin, user) =>
		{
			using var writer = Open(settings, new DerivedDialect());
			writer.Initialize();
			long saved = await Write(writer, "saved", useAsync);

			using var blocker = new OracleConnection(settings);
			await blocker.OpenAsync();
			using var transaction = blocker.BeginTransaction();
			await Scalar(blocker, "LOCK TABLE NEventStoreCheckpointGate IN SHARE MODE", transaction);
			long next = await Write(writer, "next", useAsync);
			NUnit.Framework.TestContext.WriteLine($"Oracle {blocker.ServerVersion}; ODP.NET {typeof(OracleConnection).Assembly.GetName().Version}; in-band breaks: {OracleConfiguration.DisableOOB}");

			using var reader = Open(settings, new DerivedDialect(), commandTimeout: cancel ? 0 : 5);
			using var cancellation = new CancellationTokenSource();
			var delivered = new List<long>();
			var safe = (ISafeCheckpointPolling)reader;
			var poll = Task.Run(async () =>
			{
				if (!useAsync)
				{
					foreach (var commit in safe.ReadForPolling(saved, Bucket))
						delivered.Add(commit.CheckpointToken);
					return;
				}

				await safe.ReadForPollingAsync(saved, Bucket, new LambdaAsyncObserver<ICommit>((commit, _) =>
				{
					delivered.Add(commit.CheckpointToken);
					return Task.FromResult(true);
				}, (error, _) => Task.FromException(error)), cancellation.Token);
			});

			try
			{
				await AssertFenceWait(admin, user, poll);
				if (cancel)
					cancellation.Cancel();

				Assert.That(await Task.WhenAny(poll, Task.Delay(TimeSpan.FromSeconds(15))), Is.SameAs(poll),
					"the poll must finish while the writer still owns the gate");
				if (cancel)
					await Assert.CatchAsync<OperationCanceledException>(async () => await poll);
				else
					Assert.That((await Assert.ThrowsAsync<StorageException>(async () => await poll))!.InnerException,
						Is.TypeOf<OracleException>().With.Property(nameof(OracleException.Number)).EqualTo(1013));
				Assert.That(delivered, Is.Empty);
			}
			finally
			{
				transaction.Rollback();
				Assert.That(await Task.WhenAny(poll, Task.Delay(TimeSpan.FromSeconds(15))), Is.SameAs(poll),
					"the poll must finish after independent writer cleanup");
				try { await poll; }
				catch (StorageException) { }
				catch (OperationCanceledException) { }
			}

			Assert.That(await Read(safe, saved, useAsync, Bucket), Is.EqualTo(new[] { next }));
		});

	[TestCase(false)]
	[TestCase(true)]
	public Task A_server_lock_deadline_preserves_the_saved_checkpoint(bool useAsync) =>
		WithUser(async (settings, admin, user) =>
		{
			using var writer = Open(settings, new DerivedDialect());
			writer.Initialize();
			long saved = await Write(writer, "saved", useAsync);

			using var blocker = new OracleConnection(settings);
			await blocker.OpenAsync();
			await Scalar(blocker, "ALTER SEQUENCE Commit_CheckpointNumber RESTART START WITH 3000000000 NOCACHE");
			using var transaction = blocker.BeginTransaction();
			await Scalar(blocker, "LOCK TABLE NEventStoreCheckpointGate IN SHARE MODE", transaction);
			long next = await Write(writer, "next", useAsync);
			NUnit.Framework.TestContext.WriteLine($"Oracle {blocker.ServerVersion}; ODP.NET {typeof(OracleConnection).Assembly.GetName().Version}; in-band breaks: {OracleConfiguration.DisableOOB}");

			Assert.That(next, Is.EqualTo(3000000000L));
			using var reader = Open(settings, new DerivedDialect(), commandTimeout: 0);
			var elapsed = System.Diagnostics.Stopwatch.StartNew();
			var delivered = new List<long>();
			var safe = (ISafeCheckpointPolling)reader;
			var poll = Task.Run(async () =>
			{
				if (!useAsync)
				{
					foreach (var commit in safe.ReadForPolling(saved, Bucket))
						delivered.Add(commit.CheckpointToken);
					return;
				}

				await safe.ReadForPollingAsync(saved, Bucket, new LambdaAsyncObserver<ICommit>((commit, _) =>
				{
					delivered.Add(commit.CheckpointToken);
					return Task.FromResult(true);
				}, (error, _) => Task.FromException(error)), CancellationToken.None);
			});

			try
			{
				await AssertFenceWait(admin, user, poll);
				Assert.That(await Task.WhenAny(poll, Task.Delay(TimeSpan.FromSeconds(15))), Is.SameAs(poll),
					"Oracle must return while the writer still owns the gate");
				var error = await Assert.ThrowsAsync<StorageException>(async () => await poll);
				Assert.That(error!.InnerException, Is.TypeOf<OracleException>());
				var oracle = (OracleException)error.InnerException!;
				var codes = oracle.Errors.Cast<OracleError>().Select(e => e.Number).Concat(new[] { oracle.Number }).Distinct().ToArray();
				NUnit.Framework.TestContext.WriteLine($"Server returned ORA codes {string.Join(", ", codes)} after {elapsed.Elapsed}; {oracle.Message}");
				Assert.That(codes.Any(code => code is 54 or 30006), Is.True, "expected a server lock timeout");
				Assert.That(codes, Does.Not.Contain(1013), "not a client cancellation");
				Assert.That(delivered, Is.Empty);
			}
			finally
			{
				transaction.Rollback();
				Assert.That(await Task.WhenAny(poll, Task.Delay(TimeSpan.FromSeconds(15))), Is.SameAs(poll),
					"the poll must finish after independent writer cleanup");
				try { await poll; }
				catch (StorageException) { }
			}

			using var restarted = Open(settings, new DerivedDialect(), commandTimeout: 0);
			Assert.That(await Read((ISafeCheckpointPolling)restarted, saved, useAsync, Bucket), Is.EqualTo(new[] { next }));
		});

	[TestCase(false)]
	[TestCase(true)]
	public Task Public_pollers_recover_from_a_server_lock_timeout_without_losing_the_checkpoint(bool useAsync) =>
		WithUser(async (settings, admin, user) =>
		{
			using var writer = Open(settings, new DerivedDialect());
			writer.Initialize();
			long saved = await Write(writer, "saved", useAsync);

			using var blocker = new OracleConnection(settings);
			await blocker.OpenAsync();
			using var transaction = blocker.BeginTransaction();
			await Scalar(blocker, "LOCK TABLE NEventStoreCheckpointGate IN SHARE MODE", transaction);
			long next = await Write(writer, "next", useAsync);

			using var store = new OptimisticEventStore(Open(settings, new DerivedDialect(), commandTimeout: 0), [], []);
			var received = new TaskCompletionSource<(long Checkpoint, Thread? Worker)>(TaskCreationOptions.RunContinuationsAsynchronously);

			async Task AssertDeadline(Func<string?> lastError)
			{
				await AssertFenceWait(admin, user, received.Task);
				var until = DateTime.UtcNow.AddSeconds(15);
				string? error;
				while ((error = lastError()) is null && !received.Task.IsCompleted && DateTime.UtcNow < until)
					await Task.Delay(25);
				Assert.That(error, Does.Contain("ORA-00054"), "the public poller must report the timeout before release");
				Assert.That(received.Task.IsCompleted, Is.False, "no commit may reach the consumer on timeout");
			}

			AsyncPollingClient NewAsyncClient() => new(store.Advanced, new LambdaAsyncObserver<ICommit>((commit, _) =>
			{
				received.TrySetResult((commit.CheckpointToken, null));
				return Task.FromResult(false);
			}, (error, _) =>
			{
				received.TrySetException(error);
				return Task.CompletedTask;
			}));

			if (useAsync)
			{
				await using var client = NewAsyncClient();
				try
				{
					client.Start(Bucket, saved, requireSafePolling: true);
					await AssertDeadline(() => client.LastPollingError);
					await client.StopAsync();
				}
				finally { transaction.Rollback(); }

				await using var restarted = NewAsyncClient();
				restarted.Start(Bucket, saved, requireSafePolling: true);
				Assert.That((await AwaitCommit(received.Task)).Checkpoint, Is.EqualTo(next));
				return;
			}

			using var sync = new PollingClient2(store.Advanced, commit =>
			{
				var thread = Thread.CurrentThread;
				received.TrySetResult((commit.CheckpointToken, thread.IsThreadPoolThread ? null : thread));
				return PollingClient2.HandlingResult.Stop;
			});
			try
			{
				sync.StartFromBucket(Bucket, saved, requireSafePolling: true);
				sync.PollNow();
				await AssertDeadline(() => sync.LastPollingError);
			}
			finally { transaction.Rollback(); }

			var result = await AwaitCommit(received.Task);
			if (result.Worker is { } worker)
				Assert.That(worker.Join(TimeSpan.FromSeconds(10)), Is.True, "wait for the sync reader to close");
			Assert.That(result.Checkpoint, Is.EqualTo(next), "the same sync client retries from its saved position");
		});

	private static async Task<T> AwaitCommit<T>(Task<T> received)
	{
		Assert.That(await Task.WhenAny(received, Task.Delay(TimeSpan.FromSeconds(15))), Is.SameAs(received),
			"the next commit must be delivered after releasing the writer");
		return await received;
	}

	[Test]
	public async Task Autocommit_writer_waits_before_allocating_and_returns_a_bigint_checkpoint()
	{
		await WithUser(async (settings, admin, user) =>
		{
			using var engine = Open(settings, new DerivedDialect());
			engine.Initialize();
			using var blocker = new OracleConnection(settings);
			await blocker.OpenAsync();
			await Scalar(blocker, "ALTER SEQUENCE Commit_CheckpointNumber RESTART START WITH 3000000000 NOCACHE");
			using var transaction = blocker.BeginTransaction();
			await Scalar(blocker, "LOCK TABLE NEventStoreCheckpointGate IN EXCLUSIVE MODE", transaction);
			var pending = Task.Run(() => Write(engine, "waiting", true));
			try
			{
				await AssertFenceWait(admin, user, pending);
				Assert.That(Convert.ToInt64(await Scalar(blocker,
					"SELECT LAST_NUMBER FROM USER_SEQUENCES WHERE SEQUENCE_NAME='COMMIT_CHECKPOINTNUMBER'", transaction)),
					Is.EqualTo(3000000000L));
			}
			finally
			{
				transaction.Rollback();
				await pending;
			}
			Assert.That(await pending, Is.EqualTo(3000000000L));
		});
	}

	[Test]
	public async Task Existing_store_requires_ordered_sequence_and_the_built_in_trigger_enabled()
	{
		await WithUser(async (settings, _, _) =>
		{
			using var legacy = Open(settings, new OracleNativeDialect());
			legacy.Initialize();
			await Write(legacy, "legacy", true);
			var seed = legacy.GetFrom(0).Single().CheckpointToken;

			using var engine = Open(settings, new DerivedDialect());
			engine.Initialize();
			var safe = (ISafeCheckpointPolling)engine;
			var error = await Assert.ThrowsAsync<StorageException>(() => Read(safe, 0, true, Bucket));
			Assert.That(error!.Message, Does.Contain("ORDER"));

			using var owner = new OracleConnection(settings);
			await owner.OpenAsync();
			await Scalar(owner, "ALTER SEQUENCE Commit_CheckpointNumber ORDER");
			Assert.That(await Read(safe, 0, true, Bucket), Is.EqualTo(new[] { seed }));
			await Scalar(owner, "ALTER TRIGGER Commit_CheckpointNumber_Trig DISABLE");
			await Assert.ThrowsAsync<StorageException>(() => Read(safe, 0, true, Bucket));
		});
	}

	private static async Task AssertFenceWait(OracleConnection admin, string user, Task pending)
	{
		var until = DateTime.UtcNow.AddSeconds(8);
		while (DateTime.UtcNow < until && !pending.IsCompleted)
		{
			if (Convert.ToInt64(await Scalar(admin, $"""
				SELECT COUNT(*) FROM V$LOCK l JOIN DBA_OBJECTS o ON o.OBJECT_ID=l.ID1
				WHERE l.TYPE='TM' AND l.REQUEST>0 AND o.OWNER='{user}'
				    AND o.OBJECT_NAME='NEVENTSTORECHECKPOINTGATE'
				""")) > 0) return;
			await Task.Delay(25);
		}
		Assert.Fail("the operation must be waiting on the same Oracle checkpoint gate");
	}

	private static async Task<long[]> Read(ISafeCheckpointPolling safe, long after, bool useAsync, string? bucket)
	{
		if (!useAsync)
			return safe.ReadForPolling(after, bucket).Select(c => c.CheckpointToken).ToArray();
		var results = new List<long>();
		await safe.ReadForPollingAsync(after, bucket, new LambdaAsyncObserver<ICommit>((commit, _) =>
		{
			results.Add(commit.CheckpointToken);
			return Task.FromResult(true);
		}, (error, _) => Task.FromException(error)));
		return results.ToArray();
	}

	private static async Task<long> Write(IPersistStreams engine, string stream, bool useAsync)
	{
		var attempt = stream.BuildAttempt(CommitTime, Bucket);
		return (useAsync ? await engine.CommitAsync(attempt, CancellationToken.None) : engine.Commit(attempt))!.CheckpointToken;
	}

	private static IPersistStreams Open(string settings, OracleNativeDialect dialect, TransactionScopeOption? scope = null,
		int? commandTimeout = null)
	{
#if NET8_0_OR_GREATER
		AppContext.SetSwitch("System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", true);
#endif
		var serializer = new BinarySerializer();
		IConnectionFactory factory = commandTimeout is int timeout
			? new TimeoutConnectionFactory(settings, timeout)
			: new NetStandardConnectionFactory(OracleClientFactory.Instance, settings);
		return new SqlPersistenceFactory(factory,
			serializer, new DefaultEventSerializer(serializer), dialect, scopeOption: scope, pageSize: 1).Build();
	}

	private static async Task WithUser(Func<string, OracleConnection, string, Task> test)
	{
		var settings = new OracleConnectionStringBuilder(
			Environment.GetEnvironmentVariable("NEventStore.Oracle")
			?? throw new InvalidOperationException("Set NEventStore.Oracle to a disposable Oracle instance."))
		{
			Pooling = false
		};
		using var admin = new OracleConnection(settings.ConnectionString);
		await admin.OpenAsync();
		string prefix = Convert.ToString(await Scalar(admin, "SELECT SYS_CONTEXT('USERENV','CON_NAME') FROM dual")) == "CDB$ROOT"
			? "C##" : "";
		string user = prefix + "NES_SAFE_" + Guid.NewGuid().ToString("N").Substring(0, 12).ToUpperInvariant();
		string password = "NesSafe9_" + Guid.NewGuid().ToString("N").Substring(0, 12);
		await Scalar(admin, $"CREATE USER {user} IDENTIFIED BY \"{password}\" QUOTA UNLIMITED ON USERS");
		try
		{
			await Scalar(admin, $"GRANT CREATE SESSION, CREATE TABLE, CREATE SEQUENCE, CREATE TRIGGER TO {user}");
			settings.UserID = user;
			settings.Password = password;
			settings["Enlist"] = "true";
			await test(settings.ConnectionString, admin, user);
		}
		finally { await Scalar(admin, "DROP USER " + user + " CASCADE"); }
	}

	private static async Task<object?> Scalar(OracleConnection connection, string sql, OracleTransaction? transaction = null)
	{
		using var command = new OracleCommand(sql, connection) { Transaction = transaction, CommandTimeout = 12 };
		return await command.ExecuteScalarAsync();
	}

	private sealed class TimeoutConnectionFactory(string settings, int timeout)
		: NetStandardConnectionFactory(OracleClientFactory.Instance, settings)
	{
		protected override System.Data.Common.DbConnection OpenConnection(string connectionString)
		{
			var connection = (OracleConnection)base.OpenConnection(connectionString);
			connection.CommandTimeout = timeout;
			return connection;
		}

		protected override async Task<System.Data.Common.DbConnection> OpenConnectionAsync(
			string connectionString, CancellationToken cancellationToken)
		{
			var connection = (OracleConnection)await base.OpenConnectionAsync(connectionString, cancellationToken);
			connection.CommandTimeout = timeout;
			return connection;
		}
	}

	private sealed class DerivedDialect() : OracleNativeDialect(enableSafeCheckpointPolling: true);
}
#endif
