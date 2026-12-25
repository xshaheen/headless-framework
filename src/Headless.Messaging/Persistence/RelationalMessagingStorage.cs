// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Runtime.ExceptionServices;
using Headless.Checks;
using Headless.Sql;

namespace Headless.Messaging.Persistence;

/// <summary>
/// What a relational provider package supplies to the one relational messaging storage: its dialect, how it opens a
/// connection to its database, the names it reports under, and the width its schema gives the lease holder column.
/// </summary>
internal sealed class RelationalMessagingStorage(
    ISqlDialect dialect,
    string providerName,
    Func<DbConnection> createConnection,
    int leaseHolderMaxLength
)
{
    public ISqlDialect Dialect { get; } = Argument.IsNotNull(dialect);

    public string ProviderName { get; } = Argument.IsNotNullOrWhiteSpace(providerName);

    public Func<DbConnection> CreateConnection { get; } = Argument.IsNotNull(createConnection);

    public int LeaseHolderMaxLength { get; } = Argument.IsPositive(leaseHolderMaxLength);

    /// <summary>
    /// Runs one read-only statement on its own connection, and runs it again when a transient fault ends it: SQL Server
    /// without read committed snapshot can choose any read that takes row locks as a deadlock victim. A statement that
    /// runs past <paramref name="timeoutSeconds" /> is not run again: it would hold the caller, and load the database, for
    /// the whole timeout each time.
    /// </summary>
    public Task<T> ReadAsync<T>(
        string operation,
        string sql,
        int timeoutSeconds,
        Action<DbCommand>? bind,
        Func<DbDataReader, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken
    )
    {
        return _ReadAsync(
            operation,
            (connection, ct) =>
                RelationalCommand.ExecuteReaderAsync(
                    connection,
                    transaction: null,
                    sql,
                    timeoutSeconds,
                    bind,
                    read,
                    ct
                ),
            cancellationToken
        );
    }

    /// <summary>Runs one <c>COUNT</c> statement the way <see cref="ReadAsync{T}" /> runs a read.</summary>
    public async Task<long> CountAsync(
        string operation,
        string sql,
        int timeoutSeconds,
        Action<DbCommand>? bind,
        CancellationToken cancellationToken
    )
    {
        var count = await _ReadAsync(
                operation,
                (connection, ct) =>
                    RelationalCommand.ExecuteScalarAsync(connection, transaction: null, sql, timeoutSeconds, bind, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        return Convert.ToInt64(count, CultureInfo.InvariantCulture);
    }

    private async Task<T> _ReadAsync<T>(
        string operation,
        Func<DbConnection, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken
    )
    {
        try
        {
            // The wait between attempts is back-off against a live server, so it runs on the system clock: a paused app
            // clock would never end it.
            return await SqlAutonomousRead
                .RunAsync(operation, CreateConnection, readOnceAsync, TimeProvider.System, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (CommandTimedOutException exception)
        {
            exception.Fault.Throw();
            throw;
        }

        async Task<T> readOnceAsync(DbConnection connection, CancellationToken ct)
        {
            try
            {
                return await read(connection, ct).ConfigureAwait(false);
            }
            // Npgsql reports its own command timeout as transient, so the retry would repeat it. SqlClient's is not in
            // the transient set and needs no help here.
            catch (DbException exception)
                when (!ct.IsCancellationRequested && exception.InnerException is TimeoutException)
            {
                throw new CommandTimedOutException(ExceptionDispatchInfo.Capture(exception));
            }
        }
    }

    // Carries the driver's timeout past the retry's classifier. It is not the InnerException, which the classifier reads.
#pragma warning disable CA1064 // False positive: it never leaves this class, which catches it and rethrows the driver's own exception.
    private sealed class CommandTimedOutException(ExceptionDispatchInfo fault) : Exception
    {
        public ExceptionDispatchInfo Fault { get; } = fault;
    }
#pragma warning restore CA1064
}
