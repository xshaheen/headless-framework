// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Sql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// Runs one statement that writes leases and returns the rows it wrote. When the context has no open transaction, the
/// statement is committed before the rows reach the caller.
/// </summary>
/// <remarks>
/// PostgreSQL and SQL Server commit the statement on its own: a transaction would add round trips to every claim and
/// renewal, and PostgreSQL would stamp the lease from the transaction's start. SQLite gets a transaction. Without one
/// it commits when the reader closes, and in rollback-journal mode that commit fails at once while another connection
/// reads the file. A transaction's commit waits for the read to end instead, up to the connection's default timeout.
/// SQLite stamps the lease when the statement runs, so its transaction shortens no lease.
/// </remarks>
internal static class JobsLeaseStatement
{
    /// <summary>
    /// Runs <paramref name="sql"/> on the connection of <paramref name="context"/>, inside its open transaction if it
    /// has one, and returns what <paramref name="read"/> makes of the returned rows.
    /// </summary>
    /// <param name="context">The context whose connection the statement runs on.</param>
    /// <param name="dialect">The dialect that renders the database clock.</param>
    /// <param name="sql">Trusted SQL, with the clock as <see cref="SqlDialectTokens.Now"/>.</param>
    /// <param name="bind">Adds the statement's parameters.</param>
    /// <param name="read">Reads the returned rows. It runs before the commit.</param>
    /// <param name="cancellationToken">The token to observe until the commit starts.</param>
    public static async Task<TResult> ExecuteAsync<TResult>(
        DbContext context,
        ISqlDialect dialect,
        string sql,
        Action<DbCommand> bind,
        Func<DbDataReader, CancellationToken, Task<TResult>> read,
        CancellationToken cancellationToken
    )
    {
        var database = context.Database;

        if (
            database.CurrentTransaction is not null
            || !string.Equals(database.ProviderName, JobsSqlDialects.Sqlite, StringComparison.Ordinal)
        )
        {
            return await _RunAsync(context, dialect, sql, bind, read, cancellationToken).ConfigureAwait(false);
        }

        // The SQLite driver waits for the file on the thread that calls it. Leave the caller's thread first, so a job
        // whose renewal takes too long can stop waiting for it.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await using var transaction = await _BeginAsync(database, cancellationToken).ConfigureAwait(false);
        var result = await _RunAsync(context, dialect, sql, bind, read, cancellationToken).ConfigureAwait(false);
        // Once the commit starts, cancellation cannot tell a rollback from a commit that went through.
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);

        return result;
    }

    private static async Task<IDbContextTransaction> _BeginAsync(
        DatabaseFacade database,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await SqlCancellation
                .ObserveAsync(database.BeginTransactionAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // EF Core opens the connection first, and leaves it open when the transaction does not start.
            await database.CloseConnectionAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<TResult> _RunAsync<TResult>(
        DbContext context,
        ISqlDialect dialect,
        string sql,
        Action<DbCommand> bind,
        Func<DbDataReader, CancellationToken, Task<TResult>> read,
        CancellationToken cancellationToken
    )
    {
        var connection = JobsLeaseRows.Connection(context);
        var openedHere = connection.State != ConnectionState.Open;

        if (openedHere)
        {
            await SqlCancellation
                .ObserveAsync(context.Database.OpenConnectionAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = JobsLeaseRows.Transaction(context);
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            command.CommandText = dialect.Render(new SqlClockedStatement(sql));
#pragma warning restore CA2100
            bind(command);

            await using var reader = await SqlCancellation
                .ObserveAsync(command.ExecuteReaderAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);

            return await SqlCancellation
                .ObserveAsync(read(reader, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (openedHere)
            {
                await context.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }
    }
}
