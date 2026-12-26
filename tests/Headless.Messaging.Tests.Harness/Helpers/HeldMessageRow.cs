// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using Headless.Testing;

namespace Tests.Helpers;

/// <summary>
/// A message row that an open transaction holds, on a PostgreSQL or SQL Server messaging database, so a test can show
/// what a store does while another writer has the row.
/// </summary>
internal sealed class HeldMessageRow : IAsyncDisposable
{
    private readonly DbConnection _connection;
    private readonly DbTransaction _transaction;
    private readonly Dialect _dialect;
    private readonly string _table;
    private readonly Guid _storageId;

    private HeldMessageRow(
        DbConnection connection,
        DbTransaction transaction,
        Dialect dialect,
        string table,
        Guid storageId
    )
    {
        _connection = connection;
        _transaction = transaction;
        _dialect = dialect;
        _table = table;
        _storageId = storageId;
    }

    /// <summary>
    /// Opens <paramref name="connection"/>, which the returned instance owns, and locks the row until
    /// <see cref="ReleaseAsync"/>. Disposing the instance first undoes what the transaction changed.
    /// </summary>
    public static async Task<HeldMessageRow> HoldAsync(
        DbConnection connection,
        string table,
        Guid storageId,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var dialect = Dialect.Of(connection);
            await connection.OpenAsync(cancellationToken);
            var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var row = new HeldMessageRow(connection, transaction, dialect, table, storageId);
            await using var command = row._CreateCommand(dialect.LockRowSql(table), ("id", storageId));
            (await command.ExecuteScalarAsync(cancellationToken)).Should().Be(1, "the row to hold is in {0}", table);

            return row;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Waits until another session waits for this transaction.</summary>
    public Task WaitUntilWaitedForAsync(CancellationToken cancellationToken)
    {
        return Eventually.UntilAsync(
            async ct =>
            {
                await using var command = _CreateCommand(_dialect.CountBlockedSql);
                return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0;
            },
            cancellationToken: cancellationToken
        );
    }

    /// <summary>Gives the row's lease to <paramref name="holder"/>; others see it after <see cref="ReleaseAsync"/>.</summary>
    public async Task ChangeLeaseHolderAsync(string holder, CancellationToken cancellationToken)
    {
        await using var command = _CreateCommand(
            _dialect.ChangeLeaseHolderSql(_table),
            ("id", _storageId),
            ("holder", holder)
        );
        (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1, "the held row is in {0}", _table);
    }

    /// <summary>Commits the transaction, which frees the row.</summary>
    public Task ReleaseAsync(CancellationToken cancellationToken)
    {
        return _transaction.CommitAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _transaction.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private DbCommand _CreateCommand(string sql, params ReadOnlySpan<(string Name, object Value)> parameters)
    {
        var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = sql;

        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        return command;
    }

    /// <summary>The SQL that locks and changes a row, and counts the sessions that wait for the transaction.</summary>
    /// <remarks>
    /// The PostgreSQL probe reads <c>pg_locks</c>, not <c>pg_stat_activity</c>: the probe runs inside the holding
    /// transaction, and PostgreSQL freezes <c>pg_stat_activity</c> at its first read in a transaction, so a write
    /// from a pooled connection opened after that read would never show as waiting. <c>pg_locks</c> is read live on
    /// every call.
    /// </remarks>
    private sealed record Dialect(
        Func<string, string> LockRowSql,
        Func<string, string> ChangeLeaseHolderSql,
        string CountBlockedSql
    )
    {
        public static Dialect Of(DbConnection connection)
        {
            return connection.GetType().Name switch
            {
                "NpgsqlConnection" => new(
                    table => $"SELECT 1 FROM {table} WHERE \"id\" = @id FOR UPDATE",
                    table => $"UPDATE {table} SET \"lease_holder\" = @holder WHERE \"id\" = @id",
                    "SELECT COUNT(*) FROM pg_locks WHERE NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid))"
                ),
                "SqlConnection" => new(
                    table => $"SELECT 1 FROM {table} WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE [Id] = @id",
                    table => $"UPDATE {table} SET [LeaseHolder] = @holder WHERE [Id] = @id",
                    "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @@SPID"
                ),
                var other => throw new NotSupportedException(
                    $"No SQL is known that holds a row on {other}; add its dialect here."
                ),
            };
        }
    }
}
