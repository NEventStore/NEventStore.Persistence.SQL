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
		private readonly string? _safePersistCommit;

		// Choose one database-wide resource so an unresolved commit in any bucket is fenced.
		private const string CheckpointLockResource = "NEventStore:Commits:CheckpointWriter";
		private static readonly string AcquireSharedWriterLock = AcquireCheckpointLock("Shared");

		/// <summary>Captures a committed checkpoint ceiling after all participating writers finish.</summary>
		/// <remarks>Release the fence before opening the paged reader or invoking any handler.</remarks>
		internal static readonly string ReadCheckpointCeiling = AcquireCheckpointLock("Exclusive") + "\n" + $"""
			DECLARE @checkpointCeiling bigint;
			SELECT @checkpointCeiling = ISNULL(MAX(CheckpointNumber), CONVERT(bigint, 0)) FROM Commits;
			EXEC @checkpointLockResult = sys.sp_releaseapplock
			    @Resource = N'{CheckpointLockResource}', @LockOwner = N'Transaction',
			    @DbPrincipal = N'public';
			IF @checkpointLockResult < 0
			    THROW 51073, 'Could not release the NEventStore checkpoint fence.', 1;
			SELECT @checkpointCeiling;
			""";

		/// <summary>Gets the transaction-owned lock batch for a concurrent writer or a polling fence.</summary>
		/// <param name="mode">The SQL Server application lock mode.</param>
		/// <returns>A batch that aborts before the next statement if the lock cannot be acquired.</returns>
		private static string AcquireCheckpointLock(string mode) => $"""
			DECLARE @checkpointLockResult int;
			EXEC @checkpointLockResult = sys.sp_getapplock
			    @Resource = N'{CheckpointLockResource}',
			    @LockMode = N'{mode}', @LockOwner = N'Transaction',
			    @DbPrincipal = N'public';
			IF @checkpointLockResult < 0
			    THROW 51072, 'Could not acquire the NEventStore checkpoint lock.', 1;
			""";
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
			: this(useReadCommittedLockForCommitReads, enableSafeCheckpointPolling: false)
		{
		}

		/// <summary>Initializes the dialect with optional locking reads and checkpoint fencing.</summary>
		/// <param name="useReadCommittedLockForCommitReads">Whether to request the legacy locking-read mitigation.</param>
		/// <param name="enableSafeCheckpointPolling">Whether to register in-flight writes until commit or rollback for safe polling.</param>
		/// <remarks>
		/// Every writer targeting the same commits table must use the safe-polling configuration.
		/// Derived dialects can opt in if they inherit the SQL, execution and paging hooks.
		/// Date/time conversion and parameter type overrides are supported. This setting is
		/// independent of the legacy locking-read mitigation.
		/// </remarks>
		public MsSqlDialect(bool useReadCommittedLockForCommitReads, bool enableSafeCheckpointPolling)
		{
			_useReadCommittedLockForCommitReads = useReadCommittedLockForCommitReads;
			if (enableSafeCheckpointPolling)
			{
				// Shared registrations let writers overlap and keep the lock and insert in one round trip.
				_safePersistCommit = AcquireSharedWriterLock + "\n" + MsSqlStatements.PersistCommits;
				SupportsSafeCheckpointPolling = HasStockCheckpointProtocol();
			}
		}

		/// <summary>Gets whether safe polling is enabled with the qualified SQL Server protocol.</summary>
		internal bool SupportsSafeCheckpointPolling { get; }

		/// <summary>Checks that a derived dialect still dispatches to the qualified implementation.</summary>
		/// <returns>Whether both the writer registration and the safe reader retain stock behavior.</returns>
		private bool HasStockCheckpointProtocol()
		{
			var type = GetType();
			if (type == typeof(MsSqlDialect))
				return true;

			// Check the effective interface targets, not just virtual overrides: a subclass can
			// explicitly reimplement ISqlDialect and bypass the stock insert or statement.
			var stock = typeof(MsSqlDialect).GetInterfaceMap(typeof(ISqlDialect));
			var derived = type.GetInterfaceMap(typeof(ISqlDialect));
			for (int i = 0; i < derived.InterfaceMethods.Length; i++)
			{
				var member = derived.InterfaceMethods[i];
				if (member.Name is nameof(ToDateTime) or nameof(GetDateTimeDbType))
					continue;

				int stockIndex = Array.IndexOf(stock.InterfaceMethods, member);
				if (!derived.TargetMethods[i].MethodHandle.Equals(stock.TargetMethods[stockIndex].MethodHandle))
					return false;
			}

			// The protected seek hook is not on the interface. An override can drop the
			// ceiling or fall back to offset paging, so it cannot claim safe polling.
			return ((Func<bool, bool, int, string?>)GetCheckpointKeysetQuery).Method.DeclaringType
				== typeof(CommonSqlDialect);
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
			get { return _safePersistCommit ?? MsSqlStatements.PersistCommits; }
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