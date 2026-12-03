#if NUNIT
using FluentAssertions;
using NUnit.Framework;

namespace NEventStore.Persistence.AcceptanceTests;

[TestFixture]
[NonParallelizable]
public sealed class CheckpointPagingTests
{
	private const string SelectedBucket = "paging-a";
	private const string OtherBucket = "paging-b";

	[TestCase(2, false)]
	[TestCase(2, true)]
	[TestCase(0, false)]
	[TestCase(0, true)]
	public async Task Checkpoint_reads_preserve_order_scope_gaps_and_range_bounds(int pageSize, bool useAsync)
	{
		using var fixture = new PersistenceEngineFixture();
		fixture.Initialize(pageSize);
		var engine = fixture.Persistence!;
		using var referenceReader = fixture.CreateCheckpointReferenceReader();
		ICommit Write(string name, string bucket)
		{
			engine.Commit(name.BuildAttempt(bucketId: bucket)).Should().NotBeNull();
			// Oracle's existing write result does not report the assigned checkpoint.
			// Use a separate, paged stream reader so the expected value is independent of the tested query.
			return referenceReader.GetFrom(bucket, name, 1, 1).Single();
		}

		var start = Write("start", SelectedBucket);
		var b1 = Write("b1", OtherBucket);
		var a1 = Write("a1", SelectedBucket);
		var gap = Write("gap", SelectedBucket);
		var b2 = Write("b2", OtherBucket);
		var a2 = Write("a2", SelectedBucket);
		var b3 = Write("b3", OtherBucket);
		var a3 = Write("a3", SelectedBucket);
		var a4 = Write("a4", SelectedBucket);
		engine.DeleteStream(gap.BucketId, gap.StreamId);

		var after = start.CheckpointToken;
		var upper = a3.CheckpointToken;
		(await ReadAsync(engine, after, useAsync: useAsync))
			.Should().Equal(b1.CheckpointToken, a1.CheckpointToken, b2.CheckpointToken, a2.CheckpointToken, b3.CheckpointToken, upper, a4.CheckpointToken);
		(await ReadAsync(engine, after, bucket: SelectedBucket, useAsync: useAsync))
			.Should().Equal(a1.CheckpointToken, a2.CheckpointToken, upper, a4.CheckpointToken);
		(await ReadAsync(engine, after, upper: upper, useAsync: useAsync))
			.Should().Equal(b1.CheckpointToken, a1.CheckpointToken, b2.CheckpointToken, a2.CheckpointToken, b3.CheckpointToken, upper);
		(await ReadAsync(engine, after, upper: upper, bucket: SelectedBucket, useAsync: useAsync))
			.Should().Equal(a1.CheckpointToken, a2.CheckpointToken, upper);
		(await ReadAsync(engine, upper, upper: upper, bucket: SelectedBucket, useAsync: useAsync))
			.Should().BeEmpty();
	}

	internal static async Task<long[]> ReadAsync(IPersistStreams engine, long after, long? upper = null,
		string? bucket = null, bool useAsync = false, Action<ICommit>? onRead = null)
	{
		var result = new List<long>();
		void Record(ICommit commit)
		{
			result.Add(commit.CheckpointToken);
			onRead?.Invoke(commit);
		}

		if (!useAsync)
		{
			var commits = (bucket, upper) switch
			{
				(null, null) => engine.GetFrom(after),
				(null, long end) => engine.GetFromTo(after, end),
				(string id, null) => engine.GetFrom(id, after),
				(string id, long end) => engine.GetFromTo(id, after, end)
			};
			foreach (var commit in commits) Record(commit);
			return result.ToArray();
		}

		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		var observer = new LambdaAsyncObserver<ICommit>((commit, _) =>
		{
			Record(commit);
			return Task.FromResult(true);
		}, (error, _) => Task.FromException(error));
		await ((bucket, upper) switch
		{
			(null, null) => engine.GetFromAsync(after, observer, timeout.Token),
			(null, long end) => engine.GetFromToAsync(after, end, observer, timeout.Token),
			(string id, null) => engine.GetFromAsync(id, after, observer, timeout.Token),
			(string id, long end) => engine.GetFromToAsync(id, after, end, observer, timeout.Token)
		});
		return result.ToArray();
	}
}
public partial class PersistenceEngineFixture
{
	// Use the initialized fixture's store without owning its schema or changing the tested page size.
	internal IPersistStreams CreateCheckpointReferenceReader() => _createPersistence(2);
}
#endif
