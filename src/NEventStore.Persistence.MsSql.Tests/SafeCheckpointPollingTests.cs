#if NUNIT
using System.Transactions;
using Microsoft.Data.SqlClient;
using NEventStore.Persistence.AcceptanceTests;
using NEventStore.Persistence.Sql;
using NEventStore.Persistence.Sql.SqlDialects;
using NEventStore.Serialization.Binary;
using NUnit.Framework;
using Assert = NUnit.Framework.Assert;

namespace NEventStore.Persistence.MsSql.Tests;

[TestFixture]
public class SafeCheckpointPollingTests
{
	private const string Bucket = "checkpoint-test";
	private static readonly DateTime CommitTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

	[TestCase(false)]
	[TestCase(true)]
	public async Task Fresh_reader_does_not_skip_a_lower_commit_held_by_an_ambient_writer(bool useAsync)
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
			var delayed = Task.Run(async () =>
			{
				using var scope = new TransactionScope(TransactionScopeOption.RequiresNew,
					new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted },
					TransactionScopeAsyncFlowOption.Enabled);
				using var writer = Open(settings, new MsSqlDialect(), TransactionScopeOption.Required);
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
			Assert.That(first.Concat(remaining), Is.EqualTo(new[] { lower, higher }),
				"a successful lower commit must not become unreachable after saving a checkpoint");
		});
	}

	private static async Task<long> Write(IPersistStreams engine, string streamId, bool useAsync)
	{
		var attempt = streamId.BuildAttempt(CommitTime, Bucket);
		var commit = useAsync ? await engine.CommitAsync(attempt, CancellationToken.None) : engine.Commit(attempt);
		return commit!.CheckpointToken;
	}

	private static async Task<long[]> ReadLegacy(IPersistStreams engine, long after, bool useAsync)
	{
		if (!useAsync) return engine.GetFrom(Bucket, after).Select(c => c.CheckpointToken).ToArray();
		var results = new List<long>();
		await engine.GetFromAsync(Bucket, after, Collect(results), CancellationToken.None);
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
