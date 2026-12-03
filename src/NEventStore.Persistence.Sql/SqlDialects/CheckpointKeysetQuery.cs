namespace NEventStore.Persistence.Sql.SqlDialects
{
	/// <summary>Builds ordered checkpoint seeks for the provider's built-in SQL dialects.</summary>
	internal static class CheckpointKeysetQuery
	{
		/// <summary>Builds a checkpoint query with the dialect's native page limit, if requested.</summary>
		/// <returns>The keyset SQL, or <see langword="null"/> to keep a custom dialect's virtual SQL.</returns>
		internal static string? Create(ISqlDialect dialect, bool scoped, bool bounded, int pageSize)
		{
			var type = dialect.GetType();
			bool sqlServer = type == typeof(MsSqlDialect) || type == typeof(MsSql2005Dialect);
			bool oracle = type == typeof(OracleNativeDialect);
			if (!sqlServer && !oracle &&
				type != typeof(MySqlDialect) && type != typeof(PostgreSqlDialect) &&
				type != typeof(PostgreNpgsql6Dialect) && type != typeof(SqliteDialect) &&
				type != typeof(MicrosoftDataSqliteDialect))
				return null;

			// Reuse the column order and predicates of the existing checkpoint queries, not their offset.
			string query = (scoped, bounded) switch
			{
				(true, true) => CommonSqlStatements.GetCommitsFromToBucketAndCheckpoint,
				(true, false) => CommonSqlStatements.GetCommitsFromBucketAndCheckpoint,
				(false, true) => CommonSqlStatements.GetCommitsFromToCheckpoint,
				_ => CommonSqlStatements.GetCommitsFromCheckpoint
			};
			query = query.Substring(0, query.LastIndexOf("LIMIT ", StringComparison.Ordinal)).TrimEnd();
			if (sqlServer)
			{
				query = ((MsSqlDialect)dialect).AddReadCommittedLockToFromCommits(query);
				return pageSize > 0 ? query.Insert("SELECT".Length, " TOP (@Limit)") : query;
			}

			if (oracle)
			{
				query = query.Replace('@', ':');
				// ROWNUM must limit the ordered inner rows; the outer order is explicit too.
				return pageSize > 0
					? $"SELECT * FROM ({query}) WHERE ROWNUM <= :Limit ORDER BY CheckpointNumber"
					: query;
			}

			return pageSize > 0 ? query + "\nLIMIT @Limit" : query;
		}
	}
}
