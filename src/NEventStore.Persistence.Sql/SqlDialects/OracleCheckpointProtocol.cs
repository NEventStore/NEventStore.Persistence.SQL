namespace NEventStore.Persistence.Sql.SqlDialects
{
	/// <summary>Coordinates Oracle sequence allocation and safe polling without requiring DBMS_LOCK.</summary>
	internal static class OracleCheckpointProtocol
	{
		/// <summary>Creates a separate Oracle gate table and uses an ordered sequence for new stores.</summary>
		internal static readonly string InitializeStorage = OracleNativeStatements.InitializeStorage
			.Replace("BEGIN\n  SELECT COUNT", """
				BEGIN
				  BEGIN
				    EXECUTE IMMEDIATE 'CREATE TABLE NEventStoreCheckpointGate (GateId NUMBER(1) NOT NULL)';
				  EXCEPTION WHEN OTHERS THEN IF SQLCODE != -955 THEN RAISE; END IF;
				  END;
				  SELECT COUNT
				""")
			// Leave existing sequences unchanged; an upgrade must opt into ORDER during the cutover.
			.Replace("CREATE SEQUENCE Commit_CheckpointNumber'", "CREATE SEQUENCE Commit_CheckpointNumber ORDER'");

		/// <summary>Drops the opt-in table along with the provider-created storage.</summary>
		internal static readonly string DropStorage = OracleNativeStatements.DropTables.Replace("BEGIN\n", """
			BEGIN
			  BEGIN
			    EXECUTE IMMEDIATE 'DROP TABLE NEventStoreCheckpointGate';
			  EXCEPTION WHEN OTHERS THEN IF SQLCODE != -942 THEN RAISE; END IF;
			  END;

			""");

		/// <summary>Registers a shared writer before the insert trigger allocates its sequence value.</summary>
		internal static readonly string PersistCommit = OracleNativeStatements.PersistCommit
			.Replace("BEGIN\nINSERT", "BEGIN\nLOCK TABLE NEventStoreCheckpointGate IN SHARE MODE;\nINSERT")
			.Replace("INTO checkPointNumber;", "INTO :SafeCheckpointNumber;");

		/// <summary>Waits for participating writers and binds the maximum in the same fence batch.</summary>
		/// <remarks>The server deadline bounds acquisition when client cancellation cannot interrupt Oracle.
		/// The engine commits the local fence transaction before paging or invoking handlers.</remarks>
		internal const string ReadCheckpointCeiling = """
			BEGIN
			  LOCK TABLE NEventStoreCheckpointGate IN EXCLUSIVE MODE WAIT 5;
			  SELECT CASE WHEN SYS_CONTEXT('USERENV','CURRENT_SCHEMA')=USER
				AND EXISTS (SELECT 1 FROM USER_SEQUENCES WHERE SEQUENCE_NAME='COMMIT_CHECKPOINTNUMBER'
					AND ORDER_FLAG='Y' AND INCREMENT_BY=1 AND CYCLE_FLAG='N'
					AND SCALE_FLAG='N' AND SHARDED_FLAG='N')
				AND EXISTS (SELECT 1 FROM USER_TABLES WHERE TABLE_NAME='COMMITS' AND TEMPORARY='N' AND PARTITIONED='NO')
				AND EXISTS (SELECT 1 FROM USER_TABLES WHERE TABLE_NAME='NEVENTSTORECHECKPOINTGATE' AND TEMPORARY='N')
				AND (SELECT COUNT(*) FROM USER_TRIGGERS WHERE TABLE_NAME='COMMITS')=1
				AND EXISTS (SELECT 1 FROM USER_TRIGGERS WHERE TABLE_NAME='COMMITS'
					AND TRIGGER_NAME='COMMIT_CHECKPOINTNUMBER_TRIG' AND STATUS='ENABLED'
					AND TRIGGERING_EVENT='INSERT' AND TRIGGER_TYPE='BEFORE EACH ROW')
				AND EXISTS (SELECT 1 FROM USER_DEPENDENCIES WHERE NAME='COMMIT_CHECKPOINTNUMBER_TRIG'
					AND TYPE='TRIGGER' AND REFERENCED_TYPE='SEQUENCE' AND REFERENCED_NAME='COMMIT_CHECKPOINTNUMBER'
					AND REFERENCED_OWNER=USER)
				THEN (SELECT NVL(MAX(CheckpointNumber),0) FROM Commits) END
			  INTO :SafeCheckpointNumber FROM DUAL;
			END;
			""";

		/// <summary>Recognizes the provider-owned PL/SQL batches with a checkpoint output parameter.</summary>
		/// <param name="statement">The original batch passed from the engine or dialect.</param>
		/// <returns>Whether the batch returns its scalar through an output parameter.</returns>
		internal static bool ReturnsCheckpoint(string statement) =>
			ReferenceEquals(statement, PersistCommit) || ReferenceEquals(statement, ReadCheckpointCeiling);
	}
}
