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
	private const string DelayedStream = "delayed";
	private static readonly DateTime CommitTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

	public enum Query
	{
		Checkpoint,
		BoundedCheckpoint,
		FromDate,
		DateRange,
		StreamRevision
	}
	private const string Hint = "WITH (READCOMMITTEDLOCK)";

	[Test]
	public void The_option_applies_only_to_all_public_commit_read_queries()
	{
		var ordinary = new MsSqlDialect();
		var locked = new MsSqlDialect(useReadCommittedLockForCommitReads: true);
		var explicitlyDisabled = new MsSqlDialect(useReadCommittedLockForCommitReads: false);

		Func<MsSqlDialect, string>[] commitReads =
		[
			d => d.GetCommitsFromCheckpoint,
			d => d.GetCommitsFromBucketAndCheckpoint,
			d => d.GetCommitsFromToCheckpoint,
			d => d.GetCommitsFromToBucketAndCheckpoint,
			d => d.GetCommitsFromStartingRevision,
			d => d.GetCommitsFromInstant,
			d => d.GetCommitsFromToInstant
		];
		foreach (var read in commitReads)
		{
			read(ordinary).Should().NotContain(Hint).And.Be(read(explicitlyDisabled));
			read(locked).Should().Contain("FROM Commits " + Hint)
				.And.Be(read(ordinary).Replace("FROM Commits", "FROM Commits " + Hint));
		}

		locked.GetSnapshot.Should().Be(ordinary.GetSnapshot);
		locked.GetStreamsRequiringSnapshots.Should().Be(ordinary.GetStreamsRequiringSnapshots);
		locked.PersistCommit.Should().Be(ordinary.PersistCommit);
	}

	[TestCase(Query.Checkpoint, false, false, true)]
	[TestCase(Query.Checkpoint, false, true, false)]
	[TestCase(Query.Checkpoint, true, false, false)]
	[TestCase(Query.Checkpoint, true, true, true)]
	[TestCase(Query.BoundedCheckpoint, false, false, true)]
	[TestCase(Query.BoundedCheckpoint, true, true, false)]
	[TestCase(Query.FromDate, false, true, true)]
	[TestCase(Query.DateRange, false, true, false)]
	[TestCase(Query.StreamRevision, false, true, true)]
	[TestCase(Query.StreamRevision, true, true, false)]
	public async Task Commit_read_waits_for_a_matching_uncommitted_insert_under_rcsi(Query query, bool useAsync, bool scoped, bool commit)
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
			var seed = ordinary.Commit("seed".BuildAttempt(CommitTime, Bucket))!;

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
				SELECT BucketId, @streamHash, @stream, StreamRevision, Items, NEWID(), CommitSequence, CommitStamp, Headers, Payload
				FROM dbo.Commits WHERE CheckpointNumber = @seed;
				""";
			insert.Parameters.AddWithValue("@seed", seed.CheckpointToken);
			insert.Parameters.AddWithValue("@streamHash", new Sha1StreamIdHasher().GetHash(DelayedStream));
			insert.Parameters.AddWithValue("@stream", DelayedStream);
			long lower = (long)(await insert.ExecuteScalarAsync())!;
			var higher = ordinary.Commit("higher".BuildAttempt(CommitTime.AddMilliseconds(10), Bucket))!.CheckpointToken;
			higher.Should().BeGreaterThan(lower);
			long[] ordinaryResult = query switch
			{
				Query.StreamRevision => [],
				Query.FromDate or Query.DateRange => [seed.CheckpointToken, higher],
				_ => [higher]
			};
			(await Read(ordinary, query, seed.CheckpointToken, higher, useAsync, scoped)).Should().Equal(ordinaryResult);

			settings.ApplicationName = db;
			using var locking = OpenEngine(settings.ConnectionString, new MsSqlDialect(useReadCommittedLockForCommitReads: true));
			var pending = Task.Run(() => Read(locking, query, seed.CheckpointToken, higher, useAsync, scoped));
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

				waiting.Should().BeTrue("the opt-in read must wait for the uncommitted matching row");
			}
			finally
			{
				if (commit) transaction.Commit();
				else transaction.Rollback();
				// Drain the poll before disposing its engine or dropping the test database.
				await pending;
			}

			var expected = commit ? ordinaryResult.Append(lower).OrderBy(checkpoint => checkpoint).ToArray() : ordinaryResult;
			(await pending).Should().Equal(expected);
			if (query == Query.Checkpoint)
				(await Read(ordinary, query, higher, higher, useAsync, scoped)).Should().BeEmpty();
		}
		finally
		{
			manageDatabase.CommandText = $"DROP DATABASE [{db}]";
			await manageDatabase.ExecuteNonQueryAsync();
		}
	}

	private static IPersistStreams OpenEngine(string connectionString, MsSqlDialect dialect)
	{
#if NET8_0_OR_GREATER
		// The fixture only serializes its own test commits, including when run by itself.
		AppContext.SetSwitch("System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", true);
#endif
		var serializer = new BinarySerializer();
		return new SqlPersistenceFactory(new NetStandardConnectionFactory(SqlClientFactory.Instance, connectionString),
			serializer, new DefaultEventSerializer(serializer), dialect).Build();
	}

	private static async Task<long[]> Read(IPersistStreams engine, Query query, long after, long upper, bool useAsync, bool scoped)
	{
		if (!useAsync)
		{
#pragma warning disable CS0618 // Verify the existing date-based commit-read APIs as well.
			var commits = query switch
			{
				Query.BoundedCheckpoint => scoped ? engine.GetFromTo(Bucket, after, upper) : engine.GetFromTo(after, upper),
				Query.FromDate => engine.GetFrom(Bucket, CommitTime),
				Query.DateRange => engine.GetFromTo(Bucket, CommitTime, CommitTime.AddSeconds(1)),
				Query.StreamRevision => engine.GetFrom(Bucket, DelayedStream, 1, 1),
				_ => scoped ? engine.GetFrom(Bucket, after) : engine.GetFrom(after)
			};
#pragma warning restore CS0618
			return commits.Select(commit => commit.CheckpointToken).ToArray();
		}

		var result = new List<long>();
		var observer = new LambdaAsyncObserver<ICommit>((commit, _) =>
		{
			result.Add(commit.CheckpointToken);
			return Task.FromResult(true);
		}, (error, _) => Task.FromException(error));
		var read = query switch
		{
			Query.BoundedCheckpoint => scoped
				? engine.GetFromToAsync(Bucket, after, upper, observer, CancellationToken.None)
				: engine.GetFromToAsync(after, upper, observer, CancellationToken.None),
			Query.StreamRevision => engine.GetFromAsync(Bucket, DelayedStream, 1, 1, observer, CancellationToken.None),
			_ => scoped
				? engine.GetFromAsync(Bucket, after, observer, CancellationToken.None)
				: engine.GetFromAsync(after, observer, CancellationToken.None)
		};
		await read;
		return result.ToArray();
	}
}
#endif
