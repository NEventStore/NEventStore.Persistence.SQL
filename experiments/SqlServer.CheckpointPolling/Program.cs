using System.Diagnostics;
using System.Transactions;
using Microsoft.Data.SqlClient;
using NEventStore;
using NEventStore.Persistence;
using NEventStore.Persistence.AcceptanceTests;
using NEventStore.Persistence.Sql;
using NEventStore.Persistence.Sql.SqlDialects;
using NEventStore.Serialization;
using NEventStore.Serialization.Binary;

// These disposable databases only deserialize events created by this experiment.
AppContext.SetSwitch("System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", true);
if (Environment.GetEnvironmentVariable("NEVENTSTORE_SQL_EXPERIMENT") is not { Length: > 0 } connectionString)
	throw new InvalidOperationException("Set NEVENTSTORE_SQL_EXPERIMENT to a disposable SQL Server 2022 instance.");

if (args is ["benchmark"])
{
	Console.WriteLine("trial,protocol,hold_ms,active_poller,commits_per_sec,append_p95_ms,poll_p95_ms,missed");
	for (int trial = 0; trial < 3; trial++)
	foreach (var (hold, poll) in new[] { (0, false), (12, false), (12, true) })
	{
		string[] protocols = poll ? ["fence", "insert-only", "insert-bounded"] : ["fence", "insert-only"];
		if (trial % 2 != 0) Array.Reverse(protocols);
		foreach (string protocol in protocols)
			await WithDatabase(true, settings => Benchmark(settings, trial, protocol, hold, poll));
	}
}
else if (args is [])
{
	foreach (bool rcsi in new[] { true, false })
	foreach (bool async in new[] { true, false })
	foreach (bool scoped in new[] { true, false })
	foreach (bool commit in new[] { true, false })
	foreach (bool bounded in new[] { false, true })
	{
		await WithDatabase(rcsi, settings => Race(settings, rcsi, async, scoped, commit, bounded));
		Console.WriteLine($"PASS RCSI={rcsi} async={async} scoped={scoped} lowerCommits={commit} bounded={bounded}");
	}
	await WithDatabase(true, CheckMovingTail);
	Console.WriteLine("OBSERVED: an open-ended insert-only poll included a commit appended after the poll began");
}
else
	throw new ArgumentException("Pass no arguments for correctness checks, or 'benchmark' for a paired comparison.");

async Task Race(string settings, bool rcsi, bool useAsync, bool scoped, bool commitLower, bool bounded)
{
	const string bucket = "target";
	string? selectedBucket = scoped ? bucket : null;
	var locking = new InsertOnlyCheckpointDialect(lockingReads: true);
	using var engine = Open(settings, locking, pageSize: 1);
	engine.Initialize();
	Check(!((ISafeCheckpointPolling)engine).SupportsSafeCheckpointPolling, "prototype must stay experimental");
	long seed = await Write(engine, "seed", bucket, useAsync);

	using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
	var inserted = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
	var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
	var lowerWriter = Task.Run(async () =>
	{
		using var ambient = Transaction();
		using var lower = Open(settings, locking, scope: TransactionScopeOption.Required);
		try
		{
			inserted.SetResult(await Write(lower, "lower", bucket, useAsync));
			await release.Task;
			if (commitLower) ambient.Complete();
		}
		catch (Exception error)
		{
			inserted.TrySetException(error);
			throw;
		}
	});
	Task<long>? higherWriter = null;
	Task<long[]>? reading = null;
	long from;
	long to;
	try
	{
		from = await inserted.Task.WaitAsync(deadline.Token);
		higherWriter = Task.Run(async () =>
		{
			using var writer = Open(settings, locking);
			return await Write(writer, "higher", scoped ? bucket : "other", useAsync);
		});
		to = await higherWriter.WaitAsync(deadline.Token);
		Check(to > from, "the newer writer must publish before the older ambient transaction ends");

		if (rcsi)
		{
			using var unhinted = Open(settings, new InsertOnlyCheckpointDialect(lockingReads: false));
			Check((await Read(unhinted, seed, selectedBucket, useAsync, deadline.Token)).SequenceEqual(new[] { to }),
				"under RCSI the insert-only writer lock by itself exposes the higher checkpoint");
		}

		var labeled = new SqlConnectionStringBuilder(settings) { ApplicationName = "FabianCheckpointProbe" };
		using var reader = Open(labeled.ConnectionString, locking, pageSize: 1);
		// In the bounded variants the test supplies B's known committed checkpoint;
		// the original insert-only proposal is exercised by the open-ended variants.
		reading = Task.Run(() => Read(reader, seed, selectedBucket, useAsync, deadline.Token, bounded ? to : null));
		await AwaitDataLock(settings, reading, deadline.Token);
		Check(!reading.IsCompleted, "reader should wait on the existing older row, not publish past it");
		release.TrySetResult();
		await lowerWriter;
		var seen = await reading.WaitAsync(deadline.Token);
		Check(seen.SequenceEqual(commitLower ? new[] { from, to } : new[] { to }), "wrong ordering or rollback result");

		using var restarted = Open(settings, locking, pageSize: 1);
		long first = seen[0];
		var remaining = await Read(restarted, first, selectedBucket, useAsync, deadline.Token);
		Check(remaining.SequenceEqual(commitLower ? new[] { to } : Array.Empty<long>()),
			"a fresh reader resumed incorrectly");
	}
	finally
	{
		release.TrySetResult();
		await lowerWriter;
		if (higherWriter is not null) await higherWriter;
		if (reading is not null) await reading;
	}
}

async Task CheckMovingTail(string settings)
{
	var dialect = new InsertOnlyCheckpointDialect(lockingReads: true);
	using var reader = Open(settings, dialect, pageSize: 1);
	reader.Initialize();
	var first = await Write(reader, "first", "target", true);
	using var pages = reader.GetFrom(0).GetEnumerator();
	Check(pages.MoveNext() && pages.Current.CheckpointToken == first, "first page mismatch");
	using var writer = Open(settings, dialect);
	var next = await Write(writer, "next", "target", true);
	Check(pages.MoveNext() && pages.Current.CheckpointToken == next, "open-ended query did not show a moving tail");
}

async Task Benchmark(string settings, int trial, string protocol, int hold, bool poll)
{
	bool fence = protocol == "fence";
	bool bounded = protocol == "insert-bounded";
	ISqlDialect dialect = fence ? new MsSqlDialect(false, true) : new InsertOnlyCheckpointDialect(lockingReads: true);
	using var engine = Open(settings, dialect, pageSize: 128, scope: TransactionScopeOption.Required);
	engine.Initialize();
	const int workers = 8;
	async Task<double[]> Burst(int worker, int count, string phase)
	{
		var durations = new double[count];
		for (int i = 0; i < count; i++)
		{
			var clock = Stopwatch.StartNew();
			using (var ambient = Transaction())
			{
				await Write(engine, $"{phase}-{worker}-{i}", "b" + worker, true);
				if (hold > 0) await Task.Delay(hold);
				ambient.Complete();
			}
			durations[i] = clock.Elapsed.TotalMilliseconds;
		}
		return durations;
	}

	await Task.WhenAll(Enumerable.Range(0, workers).Select(w => Burst(w, 12, "warmup")));
	using var stop = new CancellationTokenSource();
	var seen = new List<long>();
	var polls = new List<double>();
	long checkpoint = 0;
	async Task Poll()
	{
		var clock = Stopwatch.StartNew();
		var observer = new LambdaAsyncObserver<ICommit>((commit, _) =>
		{
			seen.Add(commit.CheckpointToken);
			checkpoint = commit.CheckpointToken;
			return Task.FromResult(true);
		}, (error, _) => Task.FromException(error));
		if (fence)
			await ((ISafeCheckpointPolling)engine).ReadForPollingAsync(checkpoint, null, observer);
		else if (bounded)
		{
			// Optional experiment: use a finite RCSI ceiling, then the existing hinted range query.
			// The measurement includes the additional pooled connection checkout and tip statement.
			long tip;
			using (var connection = new SqlConnection(settings))
			{
				await connection.OpenAsync();
				using var select = connection.CreateCommand();
				select.CommandText = "SELECT ISNULL(MAX(CheckpointNumber), CONVERT(bigint, 0)) FROM dbo.Commits;";
				tip = (long)(await select.ExecuteScalarAsync())!;
			}
			if (tip > checkpoint)
				await engine.GetFromToAsync(checkpoint, tip, observer, CancellationToken.None);
		}
		else
			await engine.GetFromAsync(checkpoint, observer, CancellationToken.None);
		polls.Add(clock.Elapsed.TotalMilliseconds);
	}

	Task poller = !poll ? Task.CompletedTask : Task.Run(async () =>
	{
		while (!stop.IsCancellationRequested)
		{
			await Poll();
			await Task.Delay(20);
		}
	});
	var total = Stopwatch.StartNew();
	double[][] times;
	try
	{
		times = await Task.WhenAll(Enumerable.Range(0, workers).Select(w => Burst(w, hold == 0 ? 240 : 40, "measure")));
	}
	finally
	{
		total.Stop();
		stop.Cancel();
		await poller;
	}
	double[] durations = times.SelectMany(x => x).ToArray();
	double pollP95 = polls.Count == 0 ? 0 : P95(polls);
	int missing = 0;
	if (poll)
	{
		await Poll();
		var actual = engine.GetFrom(0).Select(c => c.CheckpointToken).ToArray();
		missing = actual.Except(seen).Count();
		Check(seen.Count == seen.Distinct().Count(), "poll returned duplicates");
	}
	Console.WriteLine(FormattableString.Invariant(
		$"{trial},{protocol},{hold},{poll},{durations.Length / total.Elapsed.TotalSeconds:F1},{P95(durations):F2},{pollP95:F2},{missing}"));
}

async Task WithDatabase(bool rcsi, Func<string, Task> run)
{
	var settings = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master", Enlist = false, Pooling = false };
	using var admin = new SqlConnection(settings.ConnectionString);
	await admin.OpenAsync();
	using var command = admin.CreateCommand();
	string database = "CheckpointExperiment_" + Guid.NewGuid().ToString("N");
	command.CommandText = $"CREATE DATABASE [{database}]";
	await command.ExecuteNonQueryAsync();
	try
	{
		if (rcsi)
		{
			command.CommandText = $"ALTER DATABASE [{database}] SET READ_COMMITTED_SNAPSHOT ON";
			await command.ExecuteNonQueryAsync();
		}
		var target = new SqlConnectionStringBuilder(connectionString)
		{
			InitialCatalog = database, Enlist = true, Pooling = true
		};
		await run(target.ConnectionString);
	}
	finally
	{
		SqlConnection.ClearAllPools();
		command.CommandText = $"DROP DATABASE [{database}]";
		await command.ExecuteNonQueryAsync();
	}
}

static IPersistStreams Open(string settings, ISqlDialect dialect, int pageSize = 128, TransactionScopeOption? scope = null)
{
#pragma warning disable CS0618 // Same serializer as the existing SQL acceptance fixture.
	var serializer = new BinarySerializer();
#pragma warning restore CS0618
	return new SqlPersistenceFactory(new NetStandardConnectionFactory(SqlClientFactory.Instance, settings),
		serializer, new DefaultEventSerializer(serializer), dialect, scopeOption: scope,
		pageSize: pageSize).Build();
}

static TransactionScope Transaction() => new(TransactionScopeOption.RequiresNew,
	new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted },
	TransactionScopeAsyncFlowOption.Enabled);

static async Task<long> Write(IPersistStreams engine, string stream, string bucket, bool useAsync)
{
	var attempt = stream.BuildAttempt(DateTime.UtcNow, bucket);
	var commit = useAsync ? await engine.CommitAsync(attempt) : engine.Commit(attempt);
	return commit?.CheckpointToken ?? throw new InvalidOperationException("Append did not return a checkpoint.");
}

static async Task<long[]> Read(IPersistStreams engine, long after, string? bucket, bool useAsync,
	CancellationToken token, long? upper = null)
{
	Check(System.Transactions.Transaction.Current is null, "the experimental poll must use an independent connection");
	if (!useAsync)
	{
		var commits = (bucket, upper) switch
		{
			(null, null) => engine.GetFrom(after),
			(null, long end) => engine.GetFromTo(after, end),
			(string id, null) => engine.GetFrom(id, after),
			(string id, long end) => engine.GetFromTo(id, after, end)
		};
		return commits.Select(c => c.CheckpointToken).ToArray();
	}

	var seen = new List<long>();
	var observer = new LambdaAsyncObserver<ICommit>((commit, _) =>
	{
		seen.Add(commit.CheckpointToken);
		return Task.FromResult(true);
	}, (error, _) => Task.FromException(error));
	await ((bucket, upper) switch
	{
		(null, null) => engine.GetFromAsync(after, observer, token),
		(null, long end) => engine.GetFromToAsync(after, end, observer, token),
		(string id, null) => engine.GetFromAsync(id, after, observer, token),
		(string id, long end) => engine.GetFromToAsync(id, after, end, observer, token)
	});
	return seen.ToArray();
}

static async Task AwaitDataLock(string settings, Task reading, CancellationToken token)
{
	using var probe = new SqlConnection(settings);
	await probe.OpenAsync(token);
	using var command = probe.CreateCommand();
	command.CommandText = """
		SELECT COUNT(*) FROM sys.dm_exec_requests r
		JOIN sys.dm_exec_sessions s ON r.session_id = s.session_id
		WHERE s.program_name = N'FabianCheckpointProbe'
		  AND r.wait_type LIKE 'LCK_M_%' AND r.wait_resource NOT LIKE 'APPLICATION:%'
		  AND r.blocking_session_id > 0;
		""";
	while (!reading.IsCompleted)
	{
		if ((int)(await command.ExecuteScalarAsync(token))! > 0) return;
		await Task.Delay(25, token);
	}
	throw new InvalidOperationException("The locking reader did not wait for the lower row.");
}

static void Check(bool success, string message)
{
	if (!success) throw new InvalidOperationException(message);
}

static double P95(IEnumerable<double> observations)
{
	double[] sorted = observations.Order().ToArray();
	return sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1];
}
