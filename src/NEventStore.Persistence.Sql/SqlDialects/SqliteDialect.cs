namespace NEventStore.Persistence.Sql.SqlDialects
{
	using System;
	using System.Data;

	/// <summary>
	/// Dialect that should be used with System.Data.Sqlite
	/// </summary>
	public class SqliteDialect : CommonSqlDialect
	{
		/// <summary>Reads the committed ceiling only from the built-in append-only checkpoint allocator.</summary>
		/// <remarks>Validate the schema and dirty-read flag on the actual polling connection.</remarks>
		internal static readonly string ReadCheckpointCeiling = BuildCheckpointCeilingQuery();

		/// <summary>Creates a dialect with unchanged legacy polling behavior.</summary>
		public SqliteDialect() : this(false)
		{
		}

		/// <summary>Creates a dialect with optional safe checkpoint polling.</summary>
		/// <param name="enableSafeCheckpointPolling">Whether to allow verified independent committed reads.</param>
		public SqliteDialect(bool enableSafeCheckpointPolling)
		{
			// Check virtual dispatch once. In particular custom inserts cannot choose their own checkpoints.
			SupportsSafeCheckpointPolling = enableSafeCheckpointPolling && UsesBuiltInCheckpointProtocol(typeof(SqliteDialect));
		}

		/// <summary>Gets whether this dialect opted in and retains the built-in checkpoint protocol.</summary>
		internal bool SupportsSafeCheckpointPolling { get; }

		/// <summary>Builds a ceiling query that rejects a dirty reader or a different checkpoint allocator.</summary>
		/// <returns>A query that returns SQL NULL when the current database does not qualify.</returns>
		private static string BuildCheckpointCeilingQuery()
		{
			// SQLite stores the CREATE statement without IF NOT EXISTS. Match the provider-created definition
			// rather than searching arbitrary SQL text for an AUTOINCREMENT keyword.
			var ddl = SqliteStatements.InitializeStorage.Split(';')[0]
				.Replace(" IF NOT EXISTS", string.Empty).Replace("'", "''");
			return $"""
				SELECT CASE WHEN (SELECT read_uncommitted FROM pragma_read_uncommitted()) = 0
					AND EXISTS (SELECT 1 FROM main.sqlite_master WHERE type = 'table' AND name = 'Commits' AND sql = '{ddl}')
					AND NOT EXISTS (SELECT 1 FROM main.sqlite_master WHERE type = 'trigger' AND tbl_name = 'Commits' COLLATE NOCASE)
					AND NOT EXISTS (SELECT 1 FROM temp.sqlite_master WHERE name = 'Commits' COLLATE NOCASE
						OR (type = 'trigger' AND tbl_name = 'Commits' COLLATE NOCASE))
				THEN (SELECT COALESCE(MAX(CheckpointNumber), 0) FROM main.Commits) END;
				""";
		}

		/// <inheritdoc />
		public override string InitializeStorage
		{
			get { return SqliteStatements.InitializeStorage; }
		}

		/// <inheritdoc />
		public override string GetCommitsFromStartingRevision
		{
			// Sqlite wants all parameters to be a part of the query
			get { return base.GetCommitsFromStartingRevision.Replace("\n ORDER BY ", "\n  AND @Skip = @Skip\nORDER BY "); }
		}
		/// <inheritdoc />
		public override string PersistCommit
		{
			get { return SqliteStatements.PersistCommit; }
		}
		/// <inheritdoc />
		public override bool IsDuplicate(Exception exception)
		{
			string message = exception.Message.ToUpperInvariant();
			return message.Contains("DUPLICATE") || message.Contains("UNIQUE") || message.Contains("CONSTRAINT");
		}
		/// <inheritdoc />
		public override DateTime ToDateTime(object value)
		{
			return ((DateTime)value).ToUniversalTime();
		}
		/// <inheritdoc />
		public override DbType GetDateTimeDbType()
		{
			return DbType.DateTime;
		}
	}

	/// <summary>
	/// Dialect that should be used with Microsoft.Data.Sqlite.
	/// </summary>
	public class MicrosoftDataSqliteDialect : SqliteDialect
	{
		/// <summary>Creates a dialect with unchanged legacy polling behavior.</summary>
		public MicrosoftDataSqliteDialect()
		{
		}

		/// <summary>Creates a Microsoft.Data.Sqlite dialect with optional safe checkpoint polling.</summary>
		/// <param name="enableSafeCheckpointPolling">Whether to allow verified independent committed reads.</param>
		public MicrosoftDataSqliteDialect(bool enableSafeCheckpointPolling) : base(enableSafeCheckpointPolling)
		{
		}

		/// <inheritdoc />
		public override DateTime ToDateTime(object value)
		{
			// original code
			// return ((DateTime) value).ToUniversalTime();
			// not working, 'value' is already an utc value in ISO86001 format
			// Convert.ToDateTime() will return an unspecified kind
			// return Convert.ToDateTime(value).ToUniversalTime();

			// CommitStamp is always an UTC value
			return DateTime.SpecifyKind(Convert.ToDateTime(value), DateTimeKind.Utc);
		}
	}
}