#if NUNIT
using FluentAssertions;
using Microsoft.Data.SqlClient;
using NEventStore.Persistence.AcceptanceTests;
using NEventStore.Persistence.Sql;
using NEventStore.Persistence.Sql.SqlDialects;
using NEventStore.Serialization.Binary;
using NUnit.Framework;

namespace NEventStore.Persistence.MsSql.Tests;

[TestFixture]
public class CheckpointReadLockTests
{
	private const string Bucket = "checkpoint-lock";
	private const string Hint = "WITH (READCOMMITTEDLOCK)";

	[Test]
	public void The_option_changes_only_the_two_legacy_poll_queries()
	{
		var ordinary = new MsSqlDialect();
		var locked = new MsSqlDialect(useReadCommittedLockForCheckpointReads: true);
		var explicitlyDisabled = new MsSqlDialect(useReadCommittedLockForCheckpointReads: false);

		ordinary.GetCommitsFromCheckpoint.Should().NotContain(Hint).And.Be(explicitlyDisabled.GetCommitsFromCheckpoint);
		ordinary.GetCommitsFromBucketAndCheckpoint.Should().NotContain(Hint).And.Be(explicitlyDisabled.GetCommitsFromBucketAndCheckpoint);
		locked.GetCommitsFromCheckpoint.Should().Contain("FROM Commits " + Hint);
		locked.GetCommitsFromBucketAndCheckpoint.Should().Contain("FROM Commits " + Hint);
		locked.GetCommitsFromStartingRevision.Should().Be(ordinary.GetCommitsFromStartingRevision);
		locked.GetCommitsFromInstant.Should().Be(ordinary.GetCommitsFromInstant);
		locked.GetCommitsFromToInstant.Should().Be(ordinary.GetCommitsFromToInstant);
		locked.GetCommitsFromToCheckpoint.Should().Be(ordinary.GetCommitsFromToCheckpoint);
		locked.GetCommitsFromToBucketAndCheckpoint.Should().Be(ordinary.GetCommitsFromToBucketAndCheckpoint);
		locked.GetSnapshot.Should().Be(ordinary.GetSnapshot);
		locked.PersistCommit.Should().Be(ordinary.PersistCommit);
	}

	[TestCase(false, false, true)]
	[TestCase(false, true, false)]
	[TestCase(true, false, false)]
	[TestCase(true, true, true)]
	public async Task Checkpoint_poll_waits_for_a_lower_insert_under_rcsi(bool useAsync, bool scoped, bool commit)
	{
		var db = "NEventStore_Issue31_" + Guid.NewGuid().ToString("N");
		var settings = new SqlConnectionStringBuilder(
			Environment.GetEnvironmentVariable("NEventStore.MsSql")
			?? throw new InvalidOperationException("Set NEventStore.MsSql to a test SQL Server."))
		{
			InitialCatalog = "master", Pooling = false, Enlist = false
		};
		using var admin = new SqlConnection(settings.ConnectionString);
		await admin.OpenAsync();
		using var manageDatabase = admin.CreateCommand();
		manageDatabase.CommandText = $"CREATE DATABASE [{db}]";
		await manageDatabase.ExecuteNonQueryAsync();

		try
		{
			manageDatabase.CommandText = $"ALTER DATABASE [{db}] SET READ_COMMITTED_SNAPSHOT ON";
			await manageDatabase.ExecuteNonQueryAsync();

			settings.InitialCatalog = db;
			using var ordinary = OpenEngine(settings.ConnectionString, new MsSqlDialect());
			ordinary.Initialize();
			var seed = ordinary.Commit("seed".BuildAttempt(bucketId: Bucket))!;

			using var writer = new SqlConnection(settings.ConnectionString);
			await writer.OpenAsync();
			using var transaction = writer.BeginTransaction();
			using var insert = writer.CreateCommand();
			insert.Transaction = transaction;
			// Copy a valid serialized commit into a different stream while retaining control of its transaction.
			insert.CommandText = """
				INSERT INTO dbo.Commits
				    (BucketId, StreamId, StreamIdOriginal, StreamRevision, Items, CommitId, CommitSequence, CommitStamp, Headers, Payload)
				OUTPUT INSERTED.CheckpointNumber
				SELECT BucketId, REPLICATE('a', 40), 'delayed', StreamRevision, Items, NEWID(), CommitSequence, CommitStamp, Headers, Payload
				FROM dbo.Commits WHERE CheckpointNumber = @seed;
				""";
			insert.Parameters.AddWithValue("@seed", seed.CheckpointToken);
			long lower = (long)(await insert.ExecuteScalarAsync())!;
			var higher = ordinary.Commit("higher".BuildAttempt(bucketId: Bucket))!.CheckpointToken;
			higher.Should().BeGreaterThan(lower);
			(await Poll(ordinary, seed.CheckpointToken, useAsync, scoped)).Should().Equal(higher);

			settings.ApplicationName = db;
			using var locking = OpenEngine(settings.ConnectionString, new MsSqlDialect(useReadCommittedLockForCheckpointReads: true));
			var pending = Task.Run(() => Poll(locking, seed.CheckpointToken, useAsync, scoped));
			try
			{
				using var check = admin.CreateCommand();
				check.CommandText = """
					SELECT COUNT(*) FROM sys.dm_exec_requests r
					JOIN sys.dm_exec_sessions s ON r.session_id = s.session_id
					WHERE s.program_name = @application AND r.wait_type LIKE 'LCK_M_%'
					  AND r.blocking_session_id = @writer;
					""";
				check.Parameters.AddWithValue("@application", db);
				check.Parameters.AddWithValue("@writer", writer.ServerProcessId);
				var clock = System.Diagnostics.Stopwatch.StartNew();
				bool waiting = false;
				while (!pending.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(10))
				{
					waiting = (int)(await check.ExecuteScalarAsync())! > 0;
					if (waiting) break;
					await Task.Delay(25);
				}

				waiting.Should().BeTrue("the opt-in poll must wait for the lower checkpoint's transaction");
			}
			finally
			{
				if (commit) transaction.Commit();
				else transaction.Rollback();
				// Drain the poll before disposing its engine or dropping the test database.
				await pending;
			}

			(await pending).Should().Equal(commit ? new[] { lower, higher } : new[] { higher });
			(await Poll(ordinary, higher, useAsync, scoped)).Should().BeEmpty();
		}
		finally
		{
			manageDatabase.CommandText = $"DROP DATABASE [{db}]";
			await manageDatabase.ExecuteNonQueryAsync();
		}
	}

	private static IPersistStreams OpenEngine(string connectionString, MsSqlDialect dialect)
	{
		var serializer = new BinarySerializer();
		return new SqlPersistenceFactory(new NetStandardConnectionFactory(SqlClientFactory.Instance, connectionString),
			serializer, new DefaultEventSerializer(serializer), dialect).Build();
	}

	private static async Task<long[]> Poll(IPersistStreams engine, long after, bool useAsync, bool scoped)
	{
		if (!useAsync)
			return (scoped ? engine.GetFrom(Bucket, after) : engine.GetFrom(after))
				.Select(commit => commit.CheckpointToken).ToArray();

		var result = new List<long>();
		var observer = new LambdaAsyncObserver<ICommit>((commit, _) =>
		{
			result.Add(commit.CheckpointToken);
			return Task.FromResult(true);
		}, (error, _) => Task.FromException(error));
		if (scoped) await engine.GetFromAsync(Bucket, after, observer, CancellationToken.None);
		else await engine.GetFromAsync(after, observer, CancellationToken.None);
		return result.ToArray();
	}
}
#endif
