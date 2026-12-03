using NEventStore.Persistence.Sql.SqlDialects;

// Experimental only. It must not advertise the core safe-polling capability.
internal sealed class InsertOnlyCheckpointDialect(bool lockingReads) : MsSqlDialect(lockingReads)
{
	private static readonly string InsertOnlySql = BuildInsertOnlySql(new MsSqlDialect().PersistCommit);

	public override string PersistCommit => InsertOnlySql;

	/// <summary>Serializes only the identity-generating insert, not the enclosing write transaction.</summary>
	private static string BuildInsertOnlySql(string ordinaryInsert)
	{
		// Defer the returned ID until the batch has released the gate. Transaction ownership
		// is a backstop if a cancellation prevents the batch's cleanup from running.
		const string output = "OUTPUT INSERTED.CheckpointNumber";
		if (!ordinaryInsert.Contains(output, StringComparison.Ordinal))
			throw new InvalidOperationException("The prototype expects the stock SQL Server INSERT OUTPUT clause.");

		var insert = ordinaryInsert.Replace(output, output + " INTO @insertedCheckpoint", StringComparison.Ordinal);
		return $"""
			DECLARE @result int, @released int;
			DECLARE @insertedCheckpoint TABLE (CheckpointNumber bigint);
			EXEC @result = sys.sp_getapplock
			    @Resource = N'NEventStore:Experiment:CheckpointInsert',
			    @LockMode = N'Exclusive', @LockOwner = N'Transaction',
			    @DbPrincipal = N'public';
			IF @result < 0
			    THROW 51074, 'Could not acquire the experimental insert lock.', 1;
			BEGIN TRY
			    {insert}
			END TRY
			BEGIN CATCH
			    IF XACT_STATE() <> 0
			        EXEC sys.sp_releaseapplock
			            @Resource = N'NEventStore:Experiment:CheckpointInsert',
			            @LockOwner = N'Transaction', @DbPrincipal = N'public';
			    THROW;
			END CATCH;
			EXEC @released = sys.sp_releaseapplock
			    @Resource = N'NEventStore:Experiment:CheckpointInsert',
			    @LockOwner = N'Transaction', @DbPrincipal = N'public';
			IF @released < 0
			    THROW 51075, 'Could not release the experimental insert lock.', 1;
			SELECT CheckpointNumber FROM @insertedCheckpoint;
			""";
	}
}
