#if NUNIT
using FluentAssertions;
using Microsoft.Data.Sqlite;
using NEventStore.Persistence.AcceptanceTests;
using NEventStore.Persistence.Sql;
using NEventStore.Persistence.Sql.SqlDialects;
using NEventStore.Serialization.Binary;
using NUnit.Framework;

namespace NEventStore.Persistence.Sqlite.Tests;

[TestFixture]
[NonParallelizable]
public sealed class CheckpointPagingDeletionTests
{
	private const string Bucket = "paging";

	[TestCase(false, false, false)]
	[TestCase(false, true, false)]
	[TestCase(true, false, false)]
	[TestCase(true, true, false)]
	[TestCase(false, false, true)]
	[TestCase(true, true, true)]
	public async Task Deleting_the_in_flight_first_page_does_not_skip_the_next_commit(bool useAsync, bool scoped, bool derived)
	{
		var directory = Path.Combine(Path.GetTempPath(), "neventstore-paging-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			var settings = new SqliteConnectionStringBuilder
			{
				DataSource = Path.Combine(directory, "store.db"), Pooling = false
			};
			using var writer = new SqliteConnection(settings.ConnectionString);
			writer.Open();
			using var command = writer.CreateCommand();
			command.CommandText = "PRAGMA journal_mode = WAL";
			command.ExecuteScalar().Should().Be("wal");

			using var engine = OpenEngine(settings, derived ? new InheritedSqliteDialect() : new MicrosoftDataSqliteDialect());
			engine.Initialize();
			var first = engine.Commit("first".BuildAttempt(bucketId: Bucket))!.CheckpointToken;
			var second = engine.Commit("second".BuildAttempt(bucketId: Bucket))!.CheckpointToken;
			var third = engine.Commit("third".BuildAttempt(bucketId: Bucket))!.CheckpointToken;
			bool deleted = false;

			var result = await CheckpointPagingTests.ReadAsync(engine, 0, upper: scoped ? third : null,
				bucket: scoped ? Bucket : null, useAsync: useAsync, onRead: commit =>
				{
					if (deleted) return;
					commit.CheckpointToken.Should().Be(first);
					// WAL lets a separate connection remove the consumed row before the next page.
					command.CommandText = "DELETE FROM Commits WHERE CheckpointNumber = @checkpoint";
					command.Parameters.AddWithValue("@checkpoint", commit.CheckpointToken);
					command.ExecuteNonQuery().Should().Be(1);
					deleted = true;
				});

			deleted.Should().BeTrue();
			result.Should().Equal(first, second, third);
		}
		finally
		{
			Directory.Delete(directory, recursive: true);
		}
	}

	[TestCase(false, false)]
	[TestCase(true, false)]
	[TestCase(false, true)]
	[TestCase(true, true)]
	public async Task A_derived_dialect_can_customize_keyset_or_keep_the_legacy_override(bool useAsync, bool customKeyset)
	{
		var settings = new SqliteConnectionStringBuilder
		{
			DataSource = "nes-paging-" + Guid.NewGuid().ToString("N"),
			Mode = SqliteOpenMode.Memory,
			Cache = SqliteCacheMode.Shared,
			Pooling = false
		};
		using var keepDatabaseAlive = new SqliteConnection(settings.ConnectionString);
		keepDatabaseAlive.Open();
		using var engine = OpenEngine(settings, customKeyset ? new CustomKeysetDialect() : new LegacyCheckpointDialect());
		engine.Initialize();
		var first = engine.Commit("first".BuildAttempt(bucketId: Bucket))!.CheckpointToken;
		var hidden = engine.Commit("hidden".BuildAttempt(bucketId: "hidden"))!.CheckpointToken;
		var last = engine.Commit("last".BuildAttempt(bucketId: Bucket))!.CheckpointToken;

		// Both custom statements must still filter and continue across one-row pages.
		(await CheckpointPagingTests.ReadAsync(engine, 0, useAsync: useAsync)).Should().Equal(first, last);
		// The keyset subclass opts out of only the bucket query and honors its legacy override there.
		(await CheckpointPagingTests.ReadAsync(engine, 0, bucket: "hidden", useAsync: useAsync))
			.Should().Equal(customKeyset ? Array.Empty<long>() : new[] { hidden });
	}

	private static IPersistStreams OpenEngine(SqliteConnectionStringBuilder settings, MicrosoftDataSqliteDialect dialect)
	{
#if NET8_0_OR_GREATER
		AppContext.SetSwitch("System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", true);
#endif
		var serializer = new BinarySerializer();
		return new SqlPersistenceFactory(new NetStandardConnectionFactory(SqliteFactory.Instance, settings.ConnectionString),
			serializer, new DefaultEventSerializer(serializer), dialect, pageSize: 1).Build();
	}

	private sealed class InheritedSqliteDialect : MicrosoftDataSqliteDialect;

	private sealed class LegacyCheckpointDialect : MicrosoftDataSqliteDialect
	{
		protected override string? GetCheckpointKeysetQuery(bool scoped, bool bounded, int pageSize) => null;

		public override string GetCommitsFromCheckpoint => base.GetCommitsFromCheckpoint.Replace(
			"CheckpointNumber > @CheckpointNumber", "CheckpointNumber > @CheckpointNumber AND BucketId <> 'hidden'");
	}

	private sealed class CustomKeysetDialect : MicrosoftDataSqliteDialect
	{
		protected override string? GetCheckpointKeysetQuery(bool scoped, bool bounded, int pageSize) => scoped
			? null
			: base.GetCheckpointKeysetQuery(scoped, bounded, pageSize)?.Replace(
				"CheckpointNumber > @CheckpointNumber", "CheckpointNumber > @CheckpointNumber AND BucketId <> 'hidden'");

		public override string GetCommitsFromBucketAndCheckpoint => base.GetCommitsFromBucketAndCheckpoint.Replace(
			"BucketId = @BucketId", "BucketId = @BucketId AND BucketId <> 'hidden'");
	}
}
#endif
