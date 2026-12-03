using System.Data;
using System.Transactions;
using System.Data.Common;
using IsolationLevel = System.Data.IsolationLevel;

namespace NEventStore.Persistence.Sql.SqlDialects
{
	/// <summary>
	/// Represents a SQL dialect for Microsoft SQL Server.
	/// </summary>
	public class MsSqlDialect : CommonSqlDialect
	{
		private const int UniqueIndexViolation = 2601;
		private const int UniqueKeyViolation = 2627;
		private readonly bool _useReadCommittedLockForCommitReads;

		/// <summary>Initializes the dialect with unchanged database read semantics.</summary>
		public MsSqlDialect() : this(false)
		{
		}

		/// <summary>Initializes the dialect with optional locking for commit reads.</summary>
		/// <param name="useReadCommittedLockForCommitReads">
		/// <see langword="true"/> to request lock-based READ COMMITTED for checkpoint, date-range, and stream-revision commit reads;
		/// otherwise, <see langword="false"/> to preserve the database's read behavior.
		/// </param>
		/// <remarks>
		/// Locking reads may wait on an uncommitted insert under READ_COMMITTED_SNAPSHOT. This is
		/// a mitigation for legacy polling, not a guarantee of checkpoint publication order.
		/// </remarks>
		public MsSqlDialect(bool useReadCommittedLockForCommitReads)
		{
			_useReadCommittedLockForCommitReads = useReadCommittedLockForCommitReads;
		}

		/// <inheritdoc/>
		public override string InitializeStorage
		{
			get { return MsSqlStatements.InitializeStorage; }
		}
		/// <inheritdoc/>
		public override string GetSnapshot
		{
			get { return "SET ROWCOUNT 1;\n" + base.GetSnapshot.Replace("LIMIT 1;", ";"); }
		}
		/// <inheritdoc/>
		public override string GetCommitsFromStartingRevision
		{
			get { return NaturalPaging(AddReadCommittedLockToFromCommits(base.GetCommitsFromStartingRevision)); }
		}
		/// <inheritdoc/>
		public override string GetCommitsFromInstant
		{
			get { return CommonTableExpressionPaging(AddReadCommittedLockToFromCommits(base.GetCommitsFromInstant)); }
		}
		/// <inheritdoc/>
		public override string GetCommitsFromToInstant
		{
			get { return CommonTableExpressionPaging(AddReadCommittedLockToFromCommits(base.GetCommitsFromToInstant)); }
		}
		/// <inheritdoc/>
		public override string PersistCommit
		{
			get { return MsSqlStatements.PersistCommits; }
		}
		/// <inheritdoc/>
		public override string GetCommitsFromCheckpoint
		{
			get { return CommonTableExpressionPaging(AddReadCommittedLockToFromCommits(base.GetCommitsFromCheckpoint)); }
		}
		/// <inheritdoc/>
		public override string GetCommitsFromToCheckpoint
		{
			get { return CommonTableExpressionPaging(AddReadCommittedLockToFromCommits(base.GetCommitsFromToCheckpoint)); }
		}
		/// <inheritdoc/>
		public override string GetCommitsFromBucketAndCheckpoint
		{
			get { return CommonTableExpressionPaging(AddReadCommittedLockToFromCommits(base.GetCommitsFromBucketAndCheckpoint)); }
		}
		/// <inheritdoc/>
		public override string GetCommitsFromToBucketAndCheckpoint
		{
			get { return CommonTableExpressionPaging(AddReadCommittedLockToFromCommits(base.GetCommitsFromToBucketAndCheckpoint)); }
		}
		/// <inheritdoc/>
		public override string GetStreamsRequiringSnapshots
		{
			get { return NaturalPaging(base.GetStreamsRequiringSnapshots); }
		}

		/// <summary>Applies the optional READCOMMITTEDLOCK hint to a public commit-read query.</summary>
		/// <param name="query">A SQL Server query that returns commits to the caller.</param>
		/// <returns>The query with the configured read semantics.</returns>
		internal string AddReadCommittedLockToFromCommits(string query)
		{
			// Custom consumers can use any commit-read API. Leave writes and snapshot queries alone.
			return _useReadCommittedLockForCommitReads
				? query.Replace("FROM Commits", "FROM Commits WITH (READCOMMITTEDLOCK)")
				: query;
		}

		private static string NaturalPaging(string query)
		{
			return "SET ROWCOUNT @Limit;\n" + RemovePaging(query);
		}

		private static string CommonTableExpressionPaging(string query)
		{
			query = RemovePaging(query);
			int orderByIndex = query.IndexOf("ORDER BY");
			string orderBy = query.Substring(orderByIndex).Replace(";", string.Empty);
			query = query.Substring(0, orderByIndex);

			int fromIndex = query.IndexOf("FROM ");
			string from = query.Substring(fromIndex);
			string select = query.Substring(0, fromIndex);

			string value = MsSqlStatements.PagedQueryFormat.FormatWith(select, orderBy, from);
			return value;
		}

		private static string RemovePaging(string query)
		{
			return query
				.Replace("\n LIMIT @Limit OFFSET @Skip;", ";")
				.Replace("\n LIMIT @Limit;", ";");
		}

		/// <inheritdoc/>
		public override bool IsDuplicate(Exception exception)
		{
			return exception is Microsoft.Data.SqlClient.SqlException dbException
				&& (dbException.Number == UniqueIndexViolation || dbException.Number == UniqueKeyViolation);
		}

		/// <inheritdoc/>
		public override DbTransaction? OpenTransaction(DbConnection connection)
		{
			if (Transaction.Current == null)
				return connection.BeginTransaction(IsolationLevel.ReadCommitted);

			return base.OpenTransaction(connection);
		}
	}

	/// <summary>
	/// Represents a SQL dialect for Microsoft SQL Server 2005.
	/// </summary>
	public class MsSql2005Dialect : MsSqlDialect
	{
		/// <inheritdoc/>
		public override DbType GetDateTimeDbType()
		{
			return DbType.DateTime;
		}
	}
}