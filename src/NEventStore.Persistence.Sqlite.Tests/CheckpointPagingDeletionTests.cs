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

	[TestCase(false, false)]
	[TestCase(false, true)]
	[TestCase(true, false)]
	[TestCase(true, true)]
	public async Task Deleting_the_in_flight_first_page_does_not_skip_the_next_commit(bool useAsync, bool scoped)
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

#if NET8_0_OR_GREATER
			AppContext.SetSwitch("System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", true);
#endif
			var serializer = new BinarySerializer();
			using var engine = new SqlPersistenceFactory(new NetStandardConnectionFactory(SqliteFactory.Instance, settings.ConnectionString),
				serializer, new DefaultEventSerializer(serializer), new MicrosoftDataSqliteDialect(), pageSize: 1).Build();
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
}
#endif
