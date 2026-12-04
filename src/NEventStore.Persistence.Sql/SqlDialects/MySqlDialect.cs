namespace NEventStore.Persistence.Sql.SqlDialects
{
	using System;
	using System.Reflection;

	/// <summary>
	/// Represents a MySQL dialect.
	/// </summary>
	public class MySqlDialect : CommonSqlDialect
	{
		private const int UniqueKeyViolation = 1062;
		private readonly bool _enableSafeCheckpointPolling;

		/// <summary>Creates a dialect with unchanged write and polling behavior.</summary>
		public MySqlDialect() : this(false)
		{
		}

		/// <summary>Creates a MySQL dialect with optional transaction-owned checkpoint fencing.</summary>
		/// <param name="enableSafeCheckpointPolling">Whether writers participate in the safe polling protocol.</param>
		public MySqlDialect(bool enableSafeCheckpointPolling)
		{
			_enableSafeCheckpointPolling = enableSafeCheckpointPolling;
			SupportsSafeCheckpointPolling = enableSafeCheckpointPolling && UsesBuiltInCheckpointProtocol(typeof(MySqlDialect));
		}

		/// <summary>Gets whether this dialect opted in and retains the built-in checkpoint protocol.</summary>
		internal bool SupportsSafeCheckpointPolling { get; }

		/// <inheritdoc/>
		public override string InitializeStorage
		{
			get
			{
				// Add the gate even on an already-initialized database, before existing index checks.
				return _enableSafeCheckpointPolling
					? MySqlCheckpointProtocol.InitializeGate + "\n" + MySqlStatements.InitializeStorage
					: MySqlStatements.InitializeStorage;
			}
		}

		/// <inheritdoc/>
		public override string Drop => _enableSafeCheckpointPolling
			? base.Drop + "\nDROP TABLE IF EXISTS NEventStoreCheckpointGate;"
			: base.Drop;
		/// <inheritdoc/>
		public override string PersistCommit
		{
			get { return _enableSafeCheckpointPolling ? MySqlCheckpointProtocol.PersistCommit : MySqlStatements.PersistCommit; }
		}
		/// <inheritdoc/>
		public override string AppendSnapshotToCommit
		{
			get { return base.AppendSnapshotToCommit.Replace("/*FROM DUAL*/", "FROM DUAL"); }
		}
		/// <inheritdoc/>
		public override object CoalesceParameterValue(object value)
		{
			if (value is Guid guid)
			{
				return guid.ToByteArray();
			}

			if (value is DateTime dateTime)
			{
				return dateTime.Ticks;
			}

			return value;
		}
		/// <inheritdoc/>
		public override bool IsDuplicate(Exception exception)
		{
			PropertyInfo property = exception.GetType().GetProperty("Number");
			return UniqueKeyViolation == (int)property.GetValue(exception, null);
		}
	}
}