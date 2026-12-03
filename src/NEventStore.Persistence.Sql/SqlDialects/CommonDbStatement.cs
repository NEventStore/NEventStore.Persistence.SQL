using System.Data;
using System.Data.Common;
using System.Transactions;
using Microsoft.Extensions.Logging;
using NEventStore.Logging;

namespace NEventStore.Persistence.Sql.SqlDialects
{
	/// <summary>
	/// Common implementation of <see cref="IDbStatement"/> that provides basic functionality for executing SQL commands.
	/// </summary>
	public class CommonDbStatement : IDbStatement
	{
		/// <inheritdoc/>
		public virtual int InfinitePageSize { get; } = 0;
		private static readonly ILogger Logger = LogFactory.BuildLogger(typeof(CommonDbStatement));
		private readonly ConnectionScope _connection;
		private readonly TransactionScope? _scope;
		private readonly DbTransaction? _transaction;

		/// <summary>
		/// Initializes a new instance of the <see cref="CommonDbStatement"/> class.
		/// </summary>
		public CommonDbStatement(
			ISqlDialect dialect,
			TransactionScope? scope,
			ConnectionScope connection,
			DbTransaction? transaction)
		{
			Parameters = new Dictionary<string, Tuple<object, DbType?>>();

			Dialect = dialect;
			_scope = scope;
			_connection = connection;
			_transaction = transaction;
		}

		/// <summary>
		/// Parameters to be used in the command.
		/// </summary>
		protected IDictionary<string, Tuple<object, DbType?>> Parameters { get; }

		/// <summary>
		/// SQL dialect to be used.
		/// </summary>
		protected ISqlDialect Dialect { get; }

		/// <inheritdoc/>
		public void Dispose()
		{
			Dispose(true);
			GC.SuppressFinalize(this);
		}

		/// <inheritdoc/>
		public virtual int PageSize { get; set; }

		/// <inheritdoc/>
		public virtual void AddParameter(string name, object value, DbType? parameterType = null)
		{
			if (Logger.IsEnabled(LogLevel.Debug))
			{
				Logger.LogDebug(Messages.AddingParameter, name);
			}
			Parameters[name] = Tuple.Create(Dialect.CoalesceParameterValue(value), parameterType);
		}

		/// <inheritdoc/>
		public virtual int ExecuteWithoutExceptions(string commandText)
		{
			try
			{
				return ExecuteNonQuery(commandText);
			}
			catch (Exception)
			{
				if (Logger.IsEnabled(LogLevel.Debug))
				{
					Logger.LogDebug(Messages.ExceptionSuppressed);
				}
				return 0;
			}
		}

		/// <inheritdoc/>
		public virtual async Task<int> ExecuteWithoutExceptionsAsync(string commandText, CancellationToken cancellationToken)
		{
			try
			{
				return await ExecuteNonQueryAsync(commandText, cancellationToken).ConfigureAwait(false);
			}
			catch (Exception)
			{
				if (Logger.IsEnabled(LogLevel.Debug))
				{
					Logger.LogDebug(Messages.ExceptionSuppressed);
				}
				return 0;
			}
		}

		/// <inheritdoc/>
		public virtual int ExecuteNonQuery(string commandText)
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
		public virtual async Task<int> ExecuteNonQueryAsync(string commandText, CancellationToken cancellationToken)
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
		public virtual object ExecuteScalar(string commandText)
		{
			try
			{
				using (var command = BuildCommand(commandText))
				{
					return command.ExecuteScalar();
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
		public virtual async Task<object> ExecuteScalarAsync(string commandText, CancellationToken cancellationToken)
		{
			try
			{
				using (var command = BuildCommand(commandText))
				{
					return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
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
		public virtual IEnumerable<IDataRecord> ExecuteWithQuery(string queryText)
		{
			return ExecuteQuery(queryText, (_, _) => { }, InfinitePageSize);
		}

		/// <inheritdoc/>
		public virtual IEnumerable<IDataRecord> ExecutePagedQuery(string queryText, NextPageDelegate nextPage)
		{
			int pageSize = Dialect.CanPage ? PageSize : InfinitePageSize;
			if (pageSize > 0)
			{
				if (Logger.IsEnabled(LogLevel.Trace))
				{
					Logger.LogTrace(Messages.MaxPageSize, pageSize);
				}
				Parameters.Add(Dialect.Limit, Tuple.Create((object)pageSize, (DbType?)null));
			}

			return ExecuteQuery(queryText, nextPage, pageSize);
		}

		/// <summary>Executes checkpoint pages without sending an unused offset parameter.</summary>
		internal IEnumerable<IDataRecord> ExecuteCheckpointPages(string query, NextPageDelegate nextPage)
		{
			if (PageSize > 0)
				Parameters.Add(Dialect.Limit, Tuple.Create((object)PageSize, (DbType?)null));

			return ExecuteQuery(query, nextPage, PageSize, useOffset: false);
		}

		/// <inheritdoc/>
		protected virtual void Dispose(bool disposing)
		{
			if (Logger.IsEnabled(LogLevel.Trace))
			{
				Logger.LogTrace(Messages.DisposingStatement);
			}

			_transaction?.Dispose();

			_connection?.Dispose();

			_scope?.Dispose();
		}

		/// <inheritdoc/>
		protected virtual IEnumerable<IDataRecord> ExecuteQuery(string queryText, NextPageDelegate nextPage, int pageSize)
			=> ExecuteQuery(queryText, nextPage, pageSize, useOffset: true);

		/// <summary>Builds a reader for either offset paging or a checkpoint seek.</summary>
		private IEnumerable<IDataRecord> ExecuteQuery(string queryText, NextPageDelegate nextPage, int pageSize, bool useOffset)
		{
			if (useOffset)
				Parameters.Add(Dialect.Skip, Tuple.Create((object)0, (DbType?)null));
			IDbCommand command = BuildCommand(queryText);

			try
			{
				return new PagedEnumerationCollection(_scope, Dialect, command, nextPage, pageSize, useOffset, this);
			}
			catch (Exception)
			{
				command.Dispose();
				throw;
			}
		}

		/// <summary>
		/// Builds a command to be executed.
		/// </summary>
		protected virtual DbCommand BuildCommand(string statement)
		{
			if (Logger.IsEnabled(LogLevel.Trace))
			{
				Logger.LogTrace(Messages.CreatingCommand);
			}
			DbCommand command = _connection.Current.CreateCommand();

			if (Settings.CommandTimeout > 0)
			{
				command.CommandTimeout = Settings.CommandTimeout;
			}

			command.Transaction = _transaction;
			command.CommandText = statement;

			if (Logger.IsEnabled(LogLevel.Trace))
			{
				Logger.LogTrace(Messages.ClientControlledTransaction, _transaction != null);
				Logger.LogTrace(Messages.CommandTextToExecute, statement);
			}

			BuildParameters(command);

			return command;
		}

		/// <summary>
		/// Builds the parameters for the command.
		/// </summary>
		protected virtual void BuildParameters(IDbCommand command)
		{
			foreach (var item in Parameters)
			{
				BuildParameter(command, item.Key, item.Value.Item1, item.Value.Item2);
			}
		}

		/// <summary>
		/// Builds a parameter for the command.
		/// </summary>
		protected virtual void BuildParameter(IDbCommand command, string name, object value, DbType? dbType)
		{
			IDbDataParameter parameter = command.CreateParameter();
			parameter.ParameterName = name;
			SetParameterValue(parameter, value, dbType);

			if (Logger.IsEnabled(LogLevel.Trace))
			{
				Logger.LogTrace(Messages.BindingParameter, name, parameter.Value);
			}
			command.Parameters.Add(parameter);
		}

		/// <summary>
		/// Sets the value of a parameter.
		/// </summary>
		protected virtual void SetParameterValue(IDataParameter param, object value, DbType? type)
		{
			param.Value = value ?? DBNull.Value;
			param.DbType = type ?? (value == null ? DbType.Binary : param.DbType);
		}

		/// <inheritdoc/>
		public async Task ExecuteWithQueryAsync(string queryText, IAsyncObserver<IDataRecord> asyncObserver, CancellationToken cancellationToken)
		{
			Parameters.Add(Dialect.Skip, Tuple.Create((object)0, (DbType?)null));
			using (var command = BuildCommand(queryText))
			{
				try
				{
					using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
					{
						while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
						{
							if (!await asyncObserver.OnNextAsync(reader, cancellationToken).ConfigureAwait(false))
							{
								break;
							}
						}
					}
					await asyncObserver.OnCompletedAsync(cancellationToken).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					await asyncObserver.OnErrorAsync(ex, cancellationToken).ConfigureAwait(false);
					throw;
				}
			}
		}

		/// <inheritdoc/>
		public Task ExecutePagedQueryAsync(string queryText, NextPageDelegate nextPage, IAsyncObserver<IDataRecord> asyncObserver, CancellationToken cancellationToken)
			=> ExecutePagedQueryAsync(queryText, nextPage, asyncObserver, cancellationToken, useOffset: true);

		/// <summary>Streams checkpoint pages without binding an offset or limiting an unpaged read.</summary>
		internal Task ExecuteCheckpointPagesAsync(string queryText, NextPageDelegate nextPage,
			IAsyncObserver<IDataRecord> observer, CancellationToken cancellationToken)
			=> ExecutePagedQueryAsync(queryText, nextPage, observer, cancellationToken, useOffset: false);

		/// <summary>Streams pages while keeping checkpoint and offset continuation rules separate.</summary>
		private async Task ExecutePagedQueryAsync(string queryText, NextPageDelegate nextPage,
			IAsyncObserver<IDataRecord> asyncObserver, CancellationToken cancellationToken, bool useOffset)
		{
			int pageSize = Dialect.CanPage ? PageSize : InfinitePageSize;
			if (Dialect.CanPage && (useOffset || pageSize > 0))
			{
				if (Logger.IsEnabled(LogLevel.Trace))
				{
					Logger.LogTrace(Messages.MaxPageSize, pageSize);
				}
				Parameters.Add(Dialect.Limit, Tuple.Create((object)(pageSize > 0 ? pageSize : int.MaxValue), (DbType?)null));
			}
			if (useOffset)
				Parameters.Add(Dialect.Skip, Tuple.Create((object)0, (DbType?)null));
			using (var command = BuildCommand(queryText))
			{
				// keep reading in pages until we have no more records to read.
				int position = 0;
				int recordsRead = 0;
				try
				{
					do
					{
						recordsRead = 0;
						using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
						{
							while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
							{
								if (!await asyncObserver.OnNextAsync(reader, cancellationToken).ConfigureAwait(false))
								{
									await asyncObserver.OnCompletedAsync(cancellationToken).ConfigureAwait(false);
									return;
								}
								recordsRead++;
								if (useOffset)
								{
									position++;
									if (pageSize > 0 && position >= pageSize)
									{
										command.SetParameter(Dialect.Skip, position);
										nextPage(command, reader);
									}
								}
								else if (pageSize > 0 && recordsRead == pageSize)
								{
									// Rebind once per full page, after the observer accepts its last row.
									nextPage(command, reader);
								}
							}
						}
					}
					while (Dialect.CanPage && pageSize > 0 && recordsRead == pageSize);

					await asyncObserver.OnCompletedAsync(cancellationToken).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					await asyncObserver.OnErrorAsync(ex, cancellationToken).ConfigureAwait(false);
					throw;
				}
			}
		}
	}
}
