// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Sql;

namespace Headless.Messaging.Persistence;

#pragma warning disable CA2100 // SQL text is rendered by the storage from dialect output and fixed fragments; every value is a parameter.

/// <summary>Runs one command on a connection, opening it first when it is closed.</summary>
/// <remarks>
/// Every Messaging storage command runs through here, on its own connection or the caller's transaction, so a cancel
/// that interrupts a running statement surfaces as <see cref="OperationCanceledException" /> on every engine
/// (<see cref="SqlCancellation" />), not as SqlClient's <c>SqlException</c>.
/// </remarks>
internal static class RelationalCommand
{
    public static Task<int> ExecuteNonQueryAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        int timeoutSeconds,
        Action<DbCommand>? bind,
        CancellationToken cancellationToken
    )
    {
        return SqlCancellation.ObserveAsync(
            _ExecuteNonQueryAsync(connection, transaction, sql, timeoutSeconds, bind, cancellationToken),
            cancellationToken
        );
    }

    public static Task<T> ExecuteReaderAsync<T>(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        int timeoutSeconds,
        Action<DbCommand>? bind,
        Func<DbDataReader, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken
    )
    {
        return SqlCancellation.ObserveAsync(
            _ExecuteReaderAsync(connection, transaction, sql, timeoutSeconds, bind, read, cancellationToken),
            cancellationToken
        );
    }

    public static Task<object?> ExecuteScalarAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        int timeoutSeconds,
        Action<DbCommand>? bind,
        CancellationToken cancellationToken
    )
    {
        return SqlCancellation.ObserveAsync(
            _ExecuteScalarAsync(connection, transaction, sql, timeoutSeconds, bind, cancellationToken),
            cancellationToken
        );
    }

    private static async Task<int> _ExecuteNonQueryAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        int timeoutSeconds,
        Action<DbCommand>? bind,
        CancellationToken cancellationToken
    )
    {
        await using var command = await _CreateAsync(
                connection,
                transaction,
                sql,
                timeoutSeconds,
                bind,
                cancellationToken
            )
            .ConfigureAwait(false);

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T> _ExecuteReaderAsync<T>(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        int timeoutSeconds,
        Action<DbCommand>? bind,
        Func<DbDataReader, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken
    )
    {
        await using var command = await _CreateAsync(
                connection,
                transaction,
                sql,
                timeoutSeconds,
                bind,
                cancellationToken
            )
            .ConfigureAwait(false);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        return await read(reader, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<object?> _ExecuteScalarAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        int timeoutSeconds,
        Action<DbCommand>? bind,
        CancellationToken cancellationToken
    )
    {
        await using var command = await _CreateAsync(
                connection,
                transaction,
                sql,
                timeoutSeconds,
                bind,
                cancellationToken
            )
            .ConfigureAwait(false);

        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Advances <paramref name="reader"/> past the result sets of the statements that precede the one being read, such
    /// as the locking read a fenced transition follows.
    /// </summary>
    public static async Task SkipResultsAsync(DbDataReader reader, int count, CancellationToken cancellationToken)
    {
        for (var i = 0; i < count; i++)
        {
            if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The batch returned fewer result sets than it has statements.");
            }
        }
    }

    /// <summary>One statement and its parameter binder in a batched execution.</summary>
    internal readonly record struct BatchStatement(string Sql, Action<DbCommand> Bind);

    /// <summary>
    /// Runs <paramref name="sql"/> once per entry of <paramref name="binds"/>, in order, sending the statements together
    /// as a <see cref="DbBatch"/> where the provider supports one, and reads each statement's result set with
    /// <paramref name="read"/> and the entry's index.
    /// </summary>
    /// <remarks>
    /// A batch never carries more than <paramref name="maxParameters"/> parameters, so a long run is split into as
    /// many batches as that takes. A provider without batching (SQLite), or a run of one entry, runs one command per entry instead.
    /// </remarks>
    public static Task ExecuteBatchReaderAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        int timeoutSeconds,
        IReadOnlyList<Action<DbCommand>> binds,
        int maxParameters,
        Func<DbDataReader, int, CancellationToken, Task> read,
        CancellationToken cancellationToken
    )
    {
        var statements = new BatchStatement[binds.Count];
        for (var i = 0; i < binds.Count; i++)
        {
            statements[i] = new BatchStatement(sql, binds[i]);
        }

        return ExecuteBatchReaderAsync(
            connection,
            transaction,
            timeoutSeconds,
            statements,
            maxParameters,
            groupSize: 1,
            read,
            cancellationToken
        );
    }

    /// <summary>
    /// Runs each statement of <paramref name="statements"/> in order, sending them together as a <see cref="DbBatch"/>
    /// where the provider supports one, and reads each statement's result set with <paramref name="read"/> and its
    /// index. Chunks split only on <paramref name="groupSize"/> boundaries so paired statements (such as a locking read
    /// and its fenced transition) stay in the same batch.
    /// </summary>
    public static Task ExecuteBatchReaderAsync(
        DbConnection connection,
        DbTransaction? transaction,
        int timeoutSeconds,
        IReadOnlyList<BatchStatement> statements,
        int maxParameters,
        int groupSize,
        Func<DbDataReader, int, CancellationToken, Task> read,
        CancellationToken cancellationToken
    )
    {
        return SqlCancellation.ObserveAsync(
            _ExecuteBatchReaderAsync(
                connection,
                transaction,
                timeoutSeconds,
                statements,
                maxParameters,
                groupSize,
                read,
                cancellationToken
            ),
            cancellationToken
        );
    }

    private static async Task _ExecuteBatchReaderAsync(
        DbConnection connection,
        DbTransaction? transaction,
        int timeoutSeconds,
        IReadOnlyList<BatchStatement> statements,
        int maxParameters,
        int groupSize,
        Func<DbDataReader, int, CancellationToken, Task> read,
        CancellationToken cancellationToken
    )
    {
        if (statements.Count == 0)
        {
            return;
        }

        // A single statement gains nothing from a batch, so it runs as the plain command a single store sends.
        if (statements.Count == 1 || !connection.CanCreateBatch)
        {
            for (var i = 0; i < statements.Count; i++)
            {
                var index = i;
                await _ExecuteReaderAsync(
                        connection,
                        transaction,
                        statements[i].Sql,
                        timeoutSeconds,
                        statements[i].Bind,
                        async (reader, ct) =>
                        {
                            await read(reader, index, ct).ConfigureAwait(false);

                            return true;
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            return;
        }

        if (connection.State == ConnectionState.Closed)
        {
            await connection.OpenAutonomousAsync(cancellationToken).ConfigureAwait(false);
        }

        var step = Math.Max(1, groupSize);
        var next = 0;
        while (next < statements.Count)
        {
            var first = next;
            await using var batch = connection.CreateBatch();
            batch.Transaction = transaction;
            batch.Timeout = timeoutSeconds;

            // The dialect binds parameters onto a DbCommand, so each statement is bound on a scratch command and its
            // parameters are moved to the batch command.
            await using (var binder = connection.CreateCommand())
            {
                var parameters = 0;
                while (next < statements.Count)
                {
                    var groupEnd = Math.Min(next + step, statements.Count);
                    var groupParams = 0;
                    var groupCommands = new (string Sql, DbParameter[] Parameters)[groupEnd - next];

                    for (var g = 0; g < groupCommands.Length; g++)
                    {
                        var statement = statements[next + g];
                        binder.Parameters.Clear();
                        statement.Bind(binder);
                        var bound = new DbParameter[binder.Parameters.Count];
                        binder.Parameters.CopyTo(bound, 0);
                        binder.Parameters.Clear();
                        groupCommands[g] = (statement.Sql, bound);
                        groupParams += bound.Length;
                    }

                    if (next > first && parameters + groupParams > maxParameters)
                    {
                        break;
                    }

                    foreach (var (sql, bound) in groupCommands)
                    {
                        var batchCommand = batch.CreateBatchCommand();
                        batchCommand.CommandType = CommandType.Text;
                        batchCommand.CommandText = sql;
                        batchCommand.Parameters.AddRange(bound);
                        batch.BatchCommands.Add(batchCommand);
                    }

                    parameters += groupParams;
                    next = groupEnd;
                }

                binder.Parameters.Clear();
            }

            await using var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            for (var i = first; i < next; i++)
            {
                if (i > first && !await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("The batch returned fewer result sets than it has statements.");
                }

                await read(reader, i, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<DbCommand> _CreateAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        int timeoutSeconds,
        Action<DbCommand>? bind,
        CancellationToken cancellationToken
    )
    {
        if (connection.State == ConnectionState.Closed)
        {
            await connection.OpenAutonomousAsync(cancellationToken).ConfigureAwait(false);
        }

        var command = connection.CreateCommand();
        command.CommandType = CommandType.Text;
        command.CommandText = sql;
        command.CommandTimeout = timeoutSeconds;
        command.Transaction = transaction;
        bind?.Invoke(command);

        return command;
    }
}
