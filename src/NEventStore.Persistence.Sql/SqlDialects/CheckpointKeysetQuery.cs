namespace NEventStore.Persistence.Sql.SqlDialects
{
	/// <summary>Builds ordered checkpoint seeks for the provider's built-in SQL dialects.</summary>
	internal static class CheckpointKeysetQuery
	{
		/// <summary>Builds a checkpoint query with the dialect's native page limit, if requested.</summary>
		/// <returns>The keyset SQL, or <see langword="null"/> to keep a custom dialect's virtual SQL.</returns>
		internal static string? CreateDefault(CommonSqlDialect dialect, bool scoped, bool bounded, int pageSize)
		{
			// Inherit the provider's SQL family in subclasses; the virtual hook can still opt out.
			if (dialect is not (MsSqlDialect or OracleNativeDialect or MySqlDialect
				or PostgreSqlDialect or PostgreNpgsql6Dialect or SqliteDialect))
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
			if (dialect is MsSqlDialect sqlServer)
			{
				query = sqlServer.AddReadCommittedLockToFromCommits(query);
				return pageSize > 0 ? query.Insert("SELECT".Length, " TOP (@Limit)") : query;
			}

			if (dialect is OracleNativeDialect)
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
