namespace NEventStore.Persistence.Sql.SqlDialects
{
	/// <summary>Defines the InnoDB row lock that coordinates allocation and independent polling.</summary>
	internal static class MySqlCheckpointProtocol
	{
		/// <summary>Installs the single, transactional gate row without changing the existing Commits table.</summary>
		internal const string InitializeGate = """
			CREATE TABLE IF NOT EXISTS NEventStoreCheckpointGate (GateId int NOT NULL PRIMARY KEY) ENGINE=InnoDB;
			INSERT INTO NEventStoreCheckpointGate (GateId) VALUES (1) ON DUPLICATE KEY UPDATE GateId=1;
			""";

		/// <summary>Registers a shared writer before InnoDB assigns the checkpoint.</summary>
		/// <remarks>The lock belongs to the INSERT transaction, including an enlisted outer transaction.</remarks>
		internal const string PersistCommit = """
			INSERT INTO Commits
				(BucketId, StreamId, StreamIdOriginal, CommitId, CommitSequence, StreamRevision, Items, CommitStamp, Headers, Payload)
			SELECT @BucketId, @StreamId, @StreamIdOriginal, @CommitId, @CommitSequence, @StreamRevision, @Items, @CommitStamp, @Headers, @Payload
			FROM NEventStoreCheckpointGate WHERE GateId=1 FOR SHARE;
			-- A missing gate must not return a previous pooled connection's LAST_INSERT_ID.
			SELECT CASE WHEN ROW_COUNT()=1 THEN CAST(LAST_INSERT_ID() AS SIGNED) END;
			""";

		/// <summary>Locks the gate exclusively while obtaining a committed ceiling in an independent transaction.</summary>
		internal const string ReadCheckpointCeiling = """
			-- MySQL 5.7 can reuse a deleted checkpoint after restart; do not assume future versions are qualified.
			SELECT CASE WHEN (VERSION() LIKE '8.%' OR VERSION() LIKE '9.%') AND VERSION() NOT LIKE '%MariaDB%'
				AND (SELECT COUNT(*) FROM information_schema.TABLES
					WHERE TABLE_SCHEMA=DATABASE() AND ENGINE='InnoDB'
						AND ((@@lower_case_table_names=0 AND BINARY TABLE_NAME IN ('Commits','NEventStoreCheckpointGate'))
							OR (@@lower_case_table_names<>0 AND LOWER(TABLE_NAME) IN ('commits','neventstorecheckpointgate'))))=2
				AND EXISTS (SELECT 1 FROM information_schema.COLUMNS
					WHERE TABLE_SCHEMA=DATABASE() AND
						((@@lower_case_table_names=0 AND BINARY TABLE_NAME='Commits')
							OR (@@lower_case_table_names<>0 AND LOWER(TABLE_NAME)='commits'))
						AND COLUMN_NAME='CheckpointNumber' AND DATA_TYPE='bigint'
						AND COLUMN_KEY='PRI' AND EXTRA='auto_increment')
				THEN (SELECT COALESCE(MAX(CheckpointNumber),0) FROM Commits) END
			FROM NEventStoreCheckpointGate WHERE GateId=1 FOR UPDATE;
			""";
	}
}
