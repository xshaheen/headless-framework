// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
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
    /// The hint after a table's name that makes a read reach its rows through an index, or empty where a plain read never
    /// waits. SQL Server prefers to scan a small table, and a scan waits on every row an open transaction has written, not
    /// only on the rows the read is about.
    /// </summary>
    public string SeekHint { get; init; } = "";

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

    private Task<T> _ReadAsync<T>(
        string operation,
        Func<DbConnection, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken
    )
    {
        // The wait between attempts is back-off against a live server, so it runs on the system clock: a paused app
        // clock would never end it.
        return SqlAutonomousRead
            .RunAsync(operation, CreateConnection, read, TimeProvider.System, cancellationToken)
            .AsTask();
    }
}
