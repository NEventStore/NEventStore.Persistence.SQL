using System.Data;
using System.Transactions;
using Microsoft.Data.SqlClient;
using NEventStore.Persistence.Sql.SqlDialects;

namespace NEventStore.Persistence.Sql
{
	public partial class SqlPersistenceEngine
	{
		/// <inheritdoc/>
		public bool SupportsSafeCheckpointPolling =>
			GetType() == typeof(SqlPersistenceEngine) && SafeCheckpointCeilingSql is not null;

		/// <summary>Selects the ceiling query for an opted-in, qualified dialect.</summary>
		private string? SafeCheckpointCeilingSql => _dialect switch
		{
			MsSqlDialect { SupportsSafeCheckpointPolling: true } => MsSqlDialect.ReadCheckpointCeiling,
			SqliteDialect { SupportsSafeCheckpointPolling: true } => SqliteDialect.ReadCheckpointCeiling,
			PostgreSqlDialect { SupportsSafeCheckpointPolling: true } or
				PostgreNpgsql6Dialect { SupportsSafeCheckpointPolling: true } => PostgreSqlCheckpointProtocol.ReadCheckpointCeiling,
			_ => null
		};

		/// <summary>Interprets a committed ceiling, rejecting invalid runtime configuration.</summary>
		/// <param name="value">The ceiling returned by the qualified dialect query.</param>
		/// <returns>The largest published checkpoint in the database, or zero when empty.</returns>
		private long InterpretCheckpointCeiling(object? value)
		{
			// A dialect can yield NULL instead of giving an unsafe configuration a resume boundary.
			if (value is null or DBNull)
				throw new InvalidOperationException(_dialect switch
				{
					SqliteDialect => "Safe SQLite polling requires the stock AUTOINCREMENT Commits table without custom triggers or temporary shadows, and read_uncommitted=OFF.",
					PostgreSqlDialect or PostgreNpgsql6Dialect => "Safe PostgreSQL polling requires a primary with stock durable Commits and a BIGSERIAL sequence with CACHE 1, INCREMENT 1, and NO CYCLE.",
					_ => "Safe polling did not return a checkpoint ceiling."
				});
			return value.ToLong();
		}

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
				long tip;
				try
				{
					tip = InterpretCheckpointCeiling(await statement.ExecuteScalarAsync(SafeCheckpointCeilingSql!, token).ConfigureAwait(false));
				}
				catch (SqlException error) when (token.IsCancellationRequested)
				{
					// SqlClient can report canceling a blocked application lock as a SQL error.
					throw new OperationCanceledException("Waiting for the checkpoint fence was canceled.", error, token);
				}

				token.ThrowIfCancellationRequested();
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
				var tip = InterpretCheckpointCeiling(statement.ExecuteScalar(SafeCheckpointCeilingSql!));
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
				throw new NotSupportedException("Safe checkpoint polling requires the built-in SQL engine and an opted-in dialect that inherits a qualified checkpoint protocol.");

			// An enlisted reader could otherwise publish its own uncommitted checkpoint.
			if (Transaction.Current != null)
				throw new InvalidOperationException("Run safe checkpoint polling outside the ambient transaction.");
		}
	}
}
