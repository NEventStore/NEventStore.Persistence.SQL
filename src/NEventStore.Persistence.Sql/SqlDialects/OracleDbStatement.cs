using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Transactions;

namespace NEventStore.Persistence.Sql.SqlDialects
{
	/// <summary>
	/// Represents a SQL dialect for Oracle.
	/// </summary>
	public class OracleDbStatement : CommonDbStatement
	{
		private readonly ISqlDialect _dialect;

		/// <summary>
		/// Initializes a new instance of the <see cref="OracleDbStatement"/> class.
		/// </summary>
		public OracleDbStatement(ISqlDialect dialect, TransactionScope? scope, ConnectionScope connection, DbTransaction? transaction)
			: base(dialect, scope, connection, transaction)
		{
			_dialect = dialect;
		}

		/// <inheritdoc/>
		public override void AddParameter(string name, object value, DbType? dbType = null)
		{
			name = name.Replace('@', ':');

			if (value is Guid guid)
			{
				base.AddParameter(name, guid.ToByteArray(), null);
			}
			else
			{
				base.AddParameter(name, value, dbType);
			}
		}

		/// <inheritdoc/>
		public override object ExecuteScalar(string commandText)
		{
			if (!ReturnsCheckpoint(commandText))
				return base.ExecuteScalar(commandText);

			try
			{
				using var command = BuildCheckpointCommand(commandText, out var checkpoint);
				command.ExecuteNonQuery();
				return checkpoint.Value ?? DBNull.Value;
			}
			catch (Exception error) when (Dialect.IsDuplicate(error))
			{
				throw new UniqueKeyViolationException(error.Message, error);
			}
		}

		/// <inheritdoc/>
		public override async Task<object> ExecuteScalarAsync(string commandText, CancellationToken cancellationToken)
		{
			if (!ReturnsCheckpoint(commandText))
				return await base.ExecuteScalarAsync(commandText, cancellationToken).ConfigureAwait(false);

			try
			{
				using var command = BuildCheckpointCommand(commandText, out var checkpoint);
				await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
				return checkpoint.Value ?? DBNull.Value;
			}
			catch (Exception error) when (Dialect.IsDuplicate(error))
			{
				throw new UniqueKeyViolationException(error.Message, error);
			}
		}

		/// <summary>Identifies only the built-in blocks that need an output parameter.</summary>
		/// <param name="commandText">The statement submitted by the engine or dialect.</param>
		/// <returns>Whether to bind the checkpoint output parameter.</returns>
		private bool ReturnsCheckpoint(string commandText) =>
			ReferenceEquals(commandText, OracleCheckpointProtocol.PersistCommit) ||
			(_dialect is OracleNativeDialect oracle && ReferenceEquals(commandText, oracle.ReadCheckpointCeiling));

		/// <summary>Binds the 64-bit checkpoint returned by the opted-in PL/SQL batch.</summary>
		/// <param name="commandText">The writer or fence PL/SQL block.</param>
		/// <param name="checkpoint">The output parameter populated by the block.</param>
		/// <returns>The configured command, owned by the caller.</returns>
		private DbCommand BuildCheckpointCommand(string commandText, out DbParameter checkpoint)
		{
			var command = BuildCommand(commandText);
			try
			{
				// A PL/SQL block has no scalar result set; ODP.NET returns the output as a .NET Int64.
				checkpoint = command.CreateParameter();
				checkpoint.ParameterName = "SafeCheckpointNumber";
				checkpoint.DbType = DbType.Int64;
				checkpoint.Direction = ParameterDirection.Output;
				command.Parameters.Add(checkpoint);
				return command;
			}
			catch
			{
				command.Dispose();
				throw;
			}
		}

		/// <inheritdoc/>
		public override int ExecuteNonQuery(string commandText)
		{
			try
			{
				using (var command = BuildCommand(commandText))
				{
					return command.ExecuteNonQuery();
				}
			}
			catch (Exception e)
			{
				if (Dialect.IsDuplicate(e))
				{
					throw new UniqueKeyViolationException(e.Message, e);
				}

				throw;
			}
		}

		/// <inheritdoc/>
		public override async Task<int> ExecuteNonQueryAsync(string commandText, CancellationToken cancellationToken)
		{
			try
			{
				using (var command = BuildCommand(commandText))
				{
					return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
				}
			}
			catch (Exception e)
			{
				if (Dialect.IsDuplicate(e))
				{
					throw new UniqueKeyViolationException(e.Message, e);
				}

				throw;
			}
		}

		/// <inheritdoc/>
		protected override DbCommand BuildCommand(string statement)
		{
			DbCommand command = base.BuildCommand(statement);
			PropertyInfo pi = command.GetType().GetProperty("BindByName");
			pi?.SetValue(command, true, null);
			return command;
		}

		/// <inheritdoc/>
		protected override void BuildParameter(IDbCommand command, string name, object value, DbType? dbType)
		{
			//HACK
			if (name == _dialect.Payload && value is DbParameter)
			{
				command.Parameters.Add(value);
				return;
			}
			base.BuildParameter(command, name, value, dbType);
		}

		/// <inheritdoc/>
		protected override void SetParameterValue(IDataParameter param, object value, DbType? type)
		{
			param.Value = value ?? DBNull.Value;
			if (type.HasValue)
			{
				param.DbType = type.Value;
			}
		}
	}
}
