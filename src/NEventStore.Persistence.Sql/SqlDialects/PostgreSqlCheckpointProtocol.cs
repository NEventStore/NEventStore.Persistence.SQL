namespace NEventStore.Persistence.Sql.SqlDialects
{
	/// <summary>Defines the transaction-owned PostgreSQL checkpoint writer gate and reader fence.</summary>
	internal static class PostgreSqlCheckpointProtocol
	{
		// Scope locks to the physical Commits table so stores in different schemas don't block each other.
		private const string LockKey = "1313166080, 'commits'::regclass::oid::integer";

		/// <summary>Registers a writer before evaluating the BIGSERIAL default in the same statement.</summary>
		/// <remarks>The lock stays held through the implicit or enclosing transaction, not just this command.</remarks>
		internal static readonly string PersistCommit = $"""
			INSERT INTO Commits
				(BucketId, StreamId, StreamIdOriginal, CommitId, CommitSequence, StreamRevision, Items, CommitStamp, Headers, Payload)
			SELECT @BucketId, @StreamId, @StreamIdOriginal, @CommitId, @CommitSequence, @StreamRevision, @Items, @CommitStamp, @Headers, @Payload
			FROM pg_advisory_xact_lock_shared({LockKey})
			RETURNING CheckpointNumber;
			""";

		/// <summary>Returns a committed upper bound only after all older writers have finished.</summary>
		/// <remarks>
		/// The statement snapshot can precede the fence wait. That can only underestimate the ceiling;
		/// the bounded pages start fresh after the fence statement finishes and can see earlier commits.
		/// </remarks>
		internal static readonly string ReadCheckpointCeiling = $"""
			WITH qualified AS MATERIALIZED
			(
				SELECT c.oid
				FROM pg_class c
				JOIN pg_attribute a ON a.attrelid = c.oid AND a.attname = 'checkpointnumber' AND NOT a.attisdropped
				JOIN pg_attrdef d ON d.adrelid = c.oid AND d.adnum = a.attnum
				JOIN pg_sequence s ON s.seqrelid = pg_get_serial_sequence('commits', 'checkpointnumber')::regclass
				JOIN pg_class seq ON seq.oid = s.seqrelid
				WHERE c.oid = 'commits'::regclass AND c.relkind = 'r' AND c.relpersistence = 'p' AND NOT c.relrowsecurity
					AND seq.relpersistence = 'p' AND s.seqtypid = 'bigint'::regtype
					AND s.seqincrement = 1 AND s.seqcache = 1 AND NOT s.seqcycle
					AND pg_get_expr(d.adbin, d.adrelid) = format('nextval(%L::regclass)', s.seqrelid::regclass::text)
					AND NOT EXISTS (SELECT 1 FROM pg_trigger t WHERE t.tgrelid = c.oid AND NOT t.tgisinternal)
					-- Inherited rows or rewrite rules can bypass the one checked allocator.
					AND NOT EXISTS (SELECT 1 FROM pg_inherits i WHERE i.inhparent = c.oid OR i.inhrelid = c.oid)
					AND NOT EXISTS (SELECT 1 FROM pg_rewrite r WHERE r.ev_class = c.oid)
					AND NOT pg_is_in_recovery()
			)
			SELECT (SELECT COALESCE(MAX(CheckpointNumber), 0) FROM Commits)
			FROM qualified, LATERAL pg_advisory_xact_lock(1313166080, qualified.oid::integer);
			""";
	}
}
