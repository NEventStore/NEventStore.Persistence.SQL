using NEventStore.PollingClient;

namespace NEventStore.Persistence.Sql.Tests;

public static class BucketPollingAssertions
{
	private const string TargetBucket = "target";

	public static async Task StopAndResume(Func<IPersistStreams> open, bool useAsync)
	{
		long first, other, last;
		using (var writer = open())
		{
			writer.Initialize();
			first = Write(writer, TargetBucket, "first");
			other = Write(writer, "other", "interleaved");
			last = Write(writer, TargetBucket, "last");

			var all = ((ISafeCheckpointPolling)writer).ReadForPolling(0, null).Select(c => c.CheckpointToken);
			Require(all.SequenceEqual([first, other, last]), "The unscoped read must see the interleaved commit.");
		}

		// Record the application's checkpoint before stopping; a stop does not acknowledge the commit in the poller.
		long saved = await PollOne(open, 0, useAsync).ConfigureAwait(false);
		Require(saved == first, $"Expected to save {first} but received {saved}.");
		long resumed = await PollOne(open, saved, useAsync).ConfigureAwait(false);
		Require(resumed == last, $"Expected to resume at {last}, skipping other bucket checkpoint {other}, but received {resumed}.");
	}

	private static long Write(IPersistStreams engine, string bucket, string stream) =>
		engine.Commit(new CommitAttempt(bucket, stream, 1, Guid.NewGuid(), 1, DateTime.UtcNow, null,
			[new EventMessage { Body = stream }]))!.CheckpointToken;

	private static async Task<long> PollOne(Func<IPersistStreams> open, long after, bool useAsync)
	{
		using var store = new OptimisticEventStore(open(), [], []);
		var received = new TaskCompletionSource<(long Checkpoint, Thread? Worker)>(TaskCreationOptions.RunContinuationsAsynchronously);
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		using var registration = timeout.Token.Register(() =>
			received.TrySetException(new TimeoutException($"No commit received after checkpoint {after}.")));
		if (useAsync)
		{
			using var client = new AsyncPollingClient(store.Advanced, new LambdaAsyncObserver<ICommit>((commit, _) =>
			{
				received.TrySetResult((commit.CheckpointToken, null));
				return Task.FromResult(false);
			}, (error, _) =>
			{
				received.TrySetException(error);
				return Task.CompletedTask;
			}));
			client.Start(TargetBucket, after, requireSafePolling: true);
			try { return (await received.Task.ConfigureAwait(false)).Checkpoint; }
			finally { await client.StopAsync().ConfigureAwait(false); }
		}

		using var syncClient = new PollingClient2(store.Advanced, commit =>
		{
			var thread = Thread.CurrentThread;
			received.TrySetResult((commit.CheckpointToken, thread.IsThreadPoolThread ? null : thread));
			return PollingClient2.HandlingResult.Stop;
		}, waitInterval: 10000);
		syncClient.StartFromBucket(TargetBucket, after, requireSafePolling: true);
		syncClient.PollNow();
		var result = await received.Task.ConfigureAwait(false);
		// The sync client signals Stop in its callback but does not offer a join API.
		// Wait for its dedicated thread to dispose the reader before the fixture drops the database.
		if (result.Worker is { } worker && !worker.Join(TimeSpan.FromSeconds(10)))
			throw new TimeoutException("The sync poller did not stop after handling the commit.");
		return result.Checkpoint;
	}

	private static void Require(bool condition, string message)
	{
		if (!condition)
			throw new InvalidOperationException(message);
	}
}
