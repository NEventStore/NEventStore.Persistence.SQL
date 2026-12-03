using System.Data;
using System.Transactions;
using NEventStore.Persistence.Sql.SqlDialects;

namespace NEventStore.Persistence.Sql
{
	public partial class SqlPersistenceEngine
	{
		// The writer gate makes every committed checkpoint a safe ceiling, even when IDs have gaps.
		private const string GetSafeCheckpointTip = "SELECT ISNULL(MAX(CheckpointNumber), CONVERT(bigint, 0)) FROM Commits;";

		/// <inheritdoc/>
		public bool SupportsSafeCheckpointPolling =>
			GetType() == typeof(SqlPersistenceEngine) && _dialect is MsSqlDialect { SupportsSafeCheckpointPolling: true };

		/// <inheritdoc/>
		/// <exception cref="NotSupportedException">This engine does not have the qualified writer protocol enabled.</exception>
		/// <exception cref="InvalidOperationException">An ambient transaction is active.</exception>
		public IEnumerable<ICommit> ReadForPolling(long afterCheckpoint, string? bucketId)
		{
			EnsureIndependentSafePolling();
			return ReadSafeCheckpointWindow(afterCheckpoint, bucketId);
		}

		/// <inheritdoc/>
		/// <exception cref="NotSupportedException">This engine does not have the qualified writer protocol enabled.</exception>
		/// <exception cref="InvalidOperationException">An ambient transaction is active.</exception>
		public Task ReadForPollingAsync(long afterCheckpoint, string? bucketId, IAsyncObserver<ICommit> observer,
			CancellationToken cancellationToken = default)
		{
			EnsureIndependentSafePolling();
			cancellationToken.ThrowIfCancellationRequested();

			var adapter = BuildICommitAsyncObserverAdapter(observer, cancellationToken);
			return ExecuteQueryAsync(async (statement, records, token) =>
			{
				var tip = (await statement.ExecuteScalarAsync(GetSafeCheckpointTip, token).ConfigureAwait(false)).ToLong();
				if (tip <= afterCheckpoint)
				{
					// An idle poll needs only the indexed ceiling lookup.
					await records.OnCompletedAsync(token).ConfigureAwait(false);
					return;
				}

				BindSafeCheckpointWindow(statement, afterCheckpoint, tip, bucketId);
				await ReadCheckpointPagesAsync(statement, bucketId is not null, bounded: true, records, token)
					.ConfigureAwait(false);
			}, adapter, cancellationToken, independentRead: true);
		}

		/// <summary>Streams a fixed checkpoint window without opening a connection before enumeration.</summary>
		private IEnumerable<ICommit> ReadSafeCheckpointWindow(long afterCheckpoint, string? bucketId)
		{
			// A caller can create the enumerable outside a transaction and enumerate it inside one.
			EnsureIndependentSafePolling();
			var commits = ExecuteQuery(statement =>
			{
				var tip = statement.ExecuteScalar(GetSafeCheckpointTip).ToLong();
				if (tip <= afterCheckpoint)
				{
					// No page enumerator will own these resources when the window is empty.
					statement.Dispose();
					return Enumerable.Empty<ICommit>();
				}

				BindSafeCheckpointWindow(statement, afterCheckpoint, tip, bucketId);
				return ReadCheckpointPages(statement, bucketId is not null, bounded: true)
					.Select(row => row.GetCommit(_serializer, _eventSerializer, _dialect));
			}, independentRead: true);

			foreach (var commit in commits)
				yield return commit;
		}

		/// <summary>Binds the exclusive resume position and fixed committed ceiling for every page.</summary>
		private void BindSafeCheckpointWindow(IDbStatement statement, long afterCheckpoint, long tip, string? bucketId)
		{
			if (bucketId is not null)
				statement.AddParameter(_dialect.BucketId, bucketId, DbType.AnsiString);
			statement.AddParameter(_dialect.FromCheckpointNumber, afterCheckpoint);
			statement.AddParameter(_dialect.ToCheckpointNumber, tip);
		}

		/// <summary>Rejects unsafe configurations before opening a polling connection.</summary>
		private void EnsureIndependentSafePolling()
		{
			if (!SupportsSafeCheckpointPolling)
				throw new NotSupportedException("Safe checkpoint polling requires the built-in SQL Server engine and dialect with safe polling enabled.");

			// An enlisted reader could otherwise publish its own uncommitted checkpoint.
			if (Transaction.Current != null)
				throw new InvalidOperationException("Run safe checkpoint polling outside the ambient transaction.");
		}
	}
}
