#if NUNIT
using System.Transactions;
using MySql.Data.MySqlClient;
using NEventStore.Persistence.AcceptanceTests;
using NEventStore.Persistence.Sql;
using NEventStore.Persistence.Sql.Tests;
using NEventStore.Persistence.Sql.SqlDialects;
using NEventStore.Serialization.Binary;
using NUnit.Framework;
using Assert = NUnit.Framework.Assert;

namespace NEventStore.Persistence.MySql.Tests;

[TestFixture]
public sealed class SafeCheckpointPollingTests
{
	[TestCase(false)]
	[TestCase(true)]
	public Task Bucket_poller_resumes_without_delivering_other_buckets(bool useAsync) =>
		WithDatabase(settings => BucketPollingAssertions.StopAndResume(() => Open(settings, new DerivedDialect()), useAsync));

	private const string Bucket = "checkpoint-test";
	private static readonly DateTime CommitTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

	[TestCase(false, false)]
	[TestCase(false, true)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public async Task Waits_for_earlier_ambient_writer_without_serializing_writers(bool useAsync, bool rollback)
	{
		await WithDatabase(async settings =>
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

			Task<long[]>? poll = null;
			long lower, higher;
			string? bucket = useAsync ? Bucket : null;
			try
			{
				Assert.That(await Task.WhenAny(ready.Task, Task.Delay(5000)), Is.SameAs(ready.Task));
				lower = await ready.Task;
				higher = await Write(reader, "higher", useAsync);
				Assert.That(higher, Is.GreaterThan(lower));
				Assert.That(reader.GetFrom(seed).Select(c => c.CheckpointToken), Is.EqualTo(new[] { higher }),
					"the higher write committed while the lower transaction was open");

				poll = Task.Run(() => Read(safe, seed, useAsync, bucket));
				using var probe = new MySqlConnection(settings);
				await probe.OpenAsync();
				await AssertFenceWait(probe, poll);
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

	[TestCase(false)]
	[TestCase(true)]
	public Task Safe_polling_requires_an_additional_privilege_only_on_the_gate(bool useAsync) =>
		WithDatabase(async settings =>
		{
			using var writer = Open(settings, new DerivedDialect());
			writer.Initialize();
			long saved = await Write(writer, "saved", useAsync);
			long next = await Write(writer, "next", useAsync);

			var readerSettings = new MySqlConnectionStringBuilder(settings);
			string schema = readerSettings.Database;
			string user = "nes_poll_" + Guid.NewGuid().ToString("N").Substring(0, 12);
			string account = $"'{user}'@'%'";
			string password = "NesPoll9_" + Guid.NewGuid().ToString("N");
			using var admin = new MySqlConnection(settings);
			await admin.OpenAsync();
			await Scalar(admin, $"CREATE USER {account} IDENTIFIED BY '{password}'");
			try
			{
				await Scalar(admin, $"GRANT SELECT ON `{schema}`.`Commits` TO {account}");
				await Scalar(admin, $"GRANT SELECT ON `{schema}`.`NEventStoreCheckpointGate` TO {account}");
				readerSettings.UserID = user;
				readerSettings.Password = password;
				using var reader = Open(readerSettings.ConnectionString, new DerivedDialect());
				Assert.That(reader.GetFrom(saved).Select(c => c.CheckpointToken), Is.EqualTo(new[] { next }));
				var safe = (ISafeCheckpointPolling)reader;
				var error = await Assert.ThrowsAsync<StorageException>(() => Read(safe, saved, useAsync, Bucket));
				Assert.That(error!.InnerException, Is.TypeOf<MySqlException>());
				Assert.That(error.InnerException!.Message, Does.Contain("denied").IgnoreCase);

				await Scalar(admin, $"GRANT UPDATE ON `{schema}`.`NEventStoreCheckpointGate` TO {account}");
				Assert.That(await Read(safe, saved, useAsync, Bucket), Is.EqualTo(new[] { next }));
			}
			finally { await Scalar(admin, $"DROP USER {account}"); }
		});

	[Test]
	public async Task Autocommit_writer_waits_before_allocating_and_returns_a_bigint_checkpoint()
	{
		await WithDatabase(async settings =>
		{
			using var engine = Open(settings, new DerivedDialect());
			engine.Initialize();
			using var blocker = new MySqlConnection(settings);
			await blocker.OpenAsync();
			await Scalar(blocker, "ALTER TABLE Commits AUTO_INCREMENT=3000000000;");
			using var transaction = blocker.BeginTransaction();
			await Scalar(blocker, "SELECT GateId FROM NEventStoreCheckpointGate WHERE GateId=1 FOR UPDATE;", transaction);
			var pending = Task.Run(() => Write(engine, "waiting", true));
			try
			{
				using var probe = new MySqlConnection(settings);
				await probe.OpenAsync();
				await AssertFenceWait(probe, pending);
				await Scalar(probe, "SET SESSION information_schema_stats_expiry=0;");
				Assert.That(Convert.ToInt64(await Scalar(probe, """
					SELECT AUTO_INCREMENT FROM information_schema.TABLES
					WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='Commits';
					""")), Is.EqualTo(3000000000L), "waiting for the gate must not allocate a checkpoint");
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
	public async Task Existing_store_is_upgraded_and_a_non_transactional_or_missing_gate_is_rejected()
	{
		await WithDatabase(async settings =>
		{
			using var legacy = Open(settings, new MySqlDialect());
			legacy.Initialize();
			var seed = await Write(legacy, "legacy", true);

			using var engine = Open(settings, new DerivedDialect());
			engine.Initialize();
			var safe = (ISafeCheckpointPolling)engine;
			Assert.That(await Read(safe, 0, true, Bucket), Is.EqualTo(new[] { seed }));

			using var admin = new MySqlConnection(settings);
			await admin.OpenAsync();
			await Scalar(admin, "ALTER TABLE NEventStoreCheckpointGate ENGINE=MyISAM;");
			await Assert.ThrowsAsync<StorageException>(() => Read(safe, 0, true, Bucket));
			await Scalar(admin, "ALTER TABLE NEventStoreCheckpointGate ENGINE=InnoDB;");
			await Scalar(admin, "DELETE FROM NEventStoreCheckpointGate WHERE GateId=1;");
			await Assert.ThrowsAsync<StorageException>(() => Read(safe, 0, true, Bucket));
			await Assert.ThrowsAsync<StorageException>(() => Write(engine, "must-not-write", true));
			Assert.That(legacy.GetFrom(0).Select(c => c.CheckpointToken), Is.EqualTo(new[] { seed }));
		});
	}

	[Test]
	public async Task Resuming_from_a_deleted_latest_commit_still_delivers_the_next_commit()
	{
		await WithDatabase(async settings =>
		{
			long saved;
			using (var engine = Open(settings, new DerivedDialect()))
			{
				engine.Initialize();
				saved = await Write(engine, "deleted", true);
				Assert.That(await Read((ISafeCheckpointPolling)engine, 0, true, Bucket), Is.EqualTo(new[] { saved }));
				await engine.DeleteStreamAsync(Bucket, "deleted", CancellationToken.None);
				Assert.That(engine.GetFrom(0), Is.Empty);
			}

			using var restarted = Open(settings, new DerivedDialect());
			var next = await Write(restarted, "next", true);
			Assert.That(next, Is.GreaterThan(saved));
			Assert.That(await Read((ISafeCheckpointPolling)restarted, saved, true, Bucket), Is.EqualTo(new[] { next }));
		});
	}

	private static async Task AssertFenceWait(MySqlConnection probe, Task pending)
	{
		var until = DateTime.UtcNow.AddSeconds(5);
		while (DateTime.UtcNow < until && !pending.IsCompleted)
		{
			if (Convert.ToInt64(await Scalar(probe, """
				SELECT COUNT(*) FROM performance_schema.data_locks
				WHERE OBJECT_SCHEMA=DATABASE() AND OBJECT_NAME='NEventStoreCheckpointGate' AND LOCK_STATUS='WAITING';
				""")) > 0) return;
			await Task.Delay(25);
		}
		Assert.Fail("the operation must be waiting on the same checkpoint gate");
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

	private static IPersistStreams Open(string settings, MySqlDialect dialect, TransactionScopeOption? scope = null)
	{
#if NET8_0_OR_GREATER
		AppContext.SetSwitch("System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", true);
#endif
		var serializer = new BinarySerializer();
		return new SqlPersistenceFactory(new NetStandardConnectionFactory(MySqlClientFactory.Instance, settings),
			serializer, new DefaultEventSerializer(serializer), dialect, scopeOption: scope, pageSize: 1).Build();
	}

	private static async Task WithDatabase(Func<string, Task> test)
	{
		var settings = new MySqlConnectionStringBuilder(
			Environment.GetEnvironmentVariable("NEventStore.MySql")
			?? throw new InvalidOperationException("Set NEventStore.MySql to a disposable MySQL server."))
		{
			AutoEnlist = true, Pooling = false, DefaultCommandTimeout = 12
		};
		using var admin = new MySqlConnection(settings.ConnectionString);
		await admin.OpenAsync();
		string db = "nes_safe_" + Guid.NewGuid().ToString("N");
		await Scalar(admin, "CREATE DATABASE " + db);
		try
		{
			settings.Database = db;
			await test(settings.ConnectionString);
		}
		finally { await Scalar(admin, "DROP DATABASE " + db); }
	}

	private static async Task<object?> Scalar(MySqlConnection connection, string sql, MySqlTransaction? transaction = null)
	{
		using var command = new MySqlCommand(sql, connection, transaction);
		return await command.ExecuteScalarAsync();
	}

	private sealed class DerivedDialect() : MySqlDialect(enableSafeCheckpointPolling: true);
}
#endif
