// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Headless.Sql;
using Headless.UnitOfWork;

namespace Headless.Sequences;

/// <summary>
/// The one relational counter store: every call is a single <see cref="SqlUpsert" /> that creates the row on first
/// use and adds the step on every later use, returning the value it wrote. The dialect supplies the engine SQL.
/// </summary>
/// <remarks>
/// Concurrent first calls on one new key need no retry: the upsert serializes them on the key (PostgreSQL's unique
/// index, SQL Server's per-key transaction-owned <c>sp_getapplock</c>), and the loser takes the update branch. The row
/// lock is held until the transaction that wrote it ends: the caller's unit for a gap-free counter, which is what
/// serializes its writers until commit, and the increment's own command for a fast counter whose provider renders one.
/// </remarks>
#pragma warning disable CA2100 // SQL text comes from the dialect over validated schema and table names.
internal sealed class RelationalSequenceStore(
    ISqlDialect dialect,
    RelationalSequencesOptions options,
    string packageName,
    TimeProvider timeProvider,
    Func<string, string>? autocommitIncrement = null,
    bool guardIncrementOverflow = false
) : ISequenceStore
{
    private const string _Operation = "gap-free sequence";

    private readonly ISqlDialect _dialect = Argument.IsNotNull(dialect);
    private readonly RelationalSequencesOptions _options = Argument.IsNotNull(options);
    private readonly string _packageName = Argument.IsNotNullOrWhiteSpace(packageName);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly string _incrementSql = _BuildIncrementSql(dialect, options, guardIncrementOverflow);

    // Null when the provider cannot send the increment as one self-committing command; the fast path then wraps it in
    // an explicit transaction. Built from the same upsert, so the two paths cannot drift.
    private readonly string? _autocommitIncrementSql = autocommitIncrement?.Invoke(
        _BuildIncrementSql(dialect, options, guardIncrementOverflow)
    );

    private readonly string _advanceReadSql = _BuildAdvanceReadSql(dialect, options);
    private readonly string _advanceInsertSql = _BuildAdvanceInsertSql(dialect, options);
    private readonly string _advanceSql = _BuildAdvanceSql(dialect, options);

    public ValueTask<long> IncrementAsync(
        SequenceKey key,
        long insertValue,
        long delta,
        CancellationToken cancellationToken = default
    )
    {
        if (_autocommitIncrementSql is { } sql)
        {
            // The command commits on its own (one atomic statement, or a batch that opens and commits its own
            // transaction), so it costs one round trip with no client BEGIN or COMMIT, and the row lock ends with the
            // command instead of after a separate commit, which is what concurrent callers of one counter queue on. No
            // attempt marks a commit as started, so a fault raised after the server applied the command is retried
            // too; the value it wrote was never returned, so the retry leaves a gap, never a duplicate.
            return SqlAutonomousTransaction.RetryAsync(
                "sequences.increment",
                (attempt, ct) => _IncrementAutocommitAsync(attempt, sql, key, insertValue, delta, ct),
                _timeProvider,
                onRetry: null,
                cancellationToken
            );
        }

        // Each attempt opens its own connection and READ COMMITTED transaction, so a failed attempt's rolled-back
        // transaction is already gone when the retry starts. A stricter server default would turn a concurrent first
        // use into a serialization failure.
        return SqlAutonomousTransaction.RunAsync(
            "sequences.increment",
            () => _options.CreateConnection(_dialect),
            (connection, transaction, ct) =>
                _ExecuteAsync(connection, transaction, _incrementSql, key, insertValue, delta, ct),
            _timeProvider,
            cancellationToken
        );
    }

    private async Task<long> _IncrementAutocommitAsync(
        SqlAutonomousAttempt attempt,
        string sql,
        SequenceKey key,
        long insertValue,
        long delta,
        CancellationToken cancellationToken
    )
    {
        await using var connection = _options.CreateConnection(_dialect);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        attempt.MarkConnectionOpened();

        return await _ExecuteAsync(connection, transaction: null, sql, key, insertValue, delta, cancellationToken)
            .ConfigureAwait(false);
    }

    public void ValidateEnlistment(IUnitOfWork unitOfWork)
    {
        var (connection, _) = _RequireLive(unitOfWork);

        RelationalEnlistment.RequireSameDatabase(
            unitOfWork,
            this,
            static store => store._options.CreateConnection(store._dialect),
            connection,
            _packageName,
            _Operation
        );
    }

    public async ValueTask<long> IncrementEnlistedAsync(
        IUnitOfWork unitOfWork,
        SequenceKey key,
        long insertValue,
        long delta,
        CancellationToken cancellationToken = default
    )
    {
        // Re-checked here rather than trusted from validation: the caller may have ended the transaction or closed the
        // connection in between. No retry: a deadlock has already rolled back the caller's transaction, so only the
        // unit's owner can decide whether to run the whole unit again.
        // The plain upsert, never the autocommit form: the unit's transaction owns the commit, and the caller's session
        // settings stay as the caller set them.
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await SqlCancellation
            .ObserveAsync(
                _ExecuteAsync(connection, transaction, _incrementSql, key, insertValue, delta, cancellationToken),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async ValueTask<long?> AdvanceEnlistedAsync(
        IUnitOfWork unitOfWork,
        SequenceKey key,
        long value,
        long baseline,
        CancellationToken cancellationToken = default
    )
    {
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await SqlCancellation
            .ObserveAsync(
                _AdvanceAsync(connection, transaction, key, value, baseline, cancellationToken),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<long?> _AdvanceAsync(
        DbConnection connection,
        DbTransaction transaction,
        SequenceKey key,
        long value,
        long baseline,
        CancellationToken cancellationToken
    )
    {
        if (value <= baseline)
        {
            // A value at or below the baseline can never be accepted on a new counter, so read without creating a row;
            // if one already exists, lock it and return early only when it is already at or above the reported value.
            long? existing;

            await using (var read = _Command(connection, transaction, _advanceReadSql, key))
            await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                existing = await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? reader.GetInt64(0) : null;
            }

            if (existing is null || value <= existing.Value)
            {
                return existing;
            }
        }
        else
        {
            // Insert the accepted value directly when no row exists so two racing first reports serialize on the key
            // and a rejected first report never leaves a sentinel row behind.
            await using var insert = _Command(connection, transaction, _advanceInsertSql, key);
            _dialect.AddParameter(insert, "Value", SqlColumnType.Int64, value);

            var inserted = await SqlFencedCommand
                .ExecuteAsync(
                    insert,
                    lockedRead: false,
                    static (_, _) => ValueTask.FromResult(new CounterRow(0)),
                    static (reader, _) => ValueTask.FromResult(reader.GetInt64(1)),
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (inserted.IsAccepted)
            {
                return null;
            }
        }

        await using var command = _Command(connection, transaction, _advanceSql, key);
        _dialect.AddParameter(command, "Value", SqlColumnType.Int64, value);

        var advanced = await SqlFencedCommand
            .ExecuteAsync(
                command,
                lockedRead: true,
                static (reader, _) => ValueTask.FromResult(new CounterRow(reader.GetInt64(0))),
                static (_, _) => ValueTask.FromResult(true),
                cancellationToken
            )
            .ConfigureAwait(false);

        // Whether or not the fence let the value through, the locked read reports the value stored before it.
        return advanced.Match(static (_, before) => _Previous(before), static before => _Previous(before));
    }

    private static long _Previous(CounterRow? before)
    {
        return before?.Value
            ?? throw new InvalidOperationException(
                "The reported counter's row was missing under its lock right after it was created; the table was "
                    + "changed outside this provider."
            );
    }

    private DbCommand _Command(DbConnection connection, DbTransaction? transaction, string sql, SequenceKey key)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = _options.CommandTimeoutSeconds;
        _dialect.AddParameter(
            command,
            "TenantId",
            SqlColumnType.KeyText(SequenceFieldLimits.TenantIdMaxLength),
            key.TenantId
        );
        _dialect.AddParameter(command, "Name", SqlColumnType.KeyText(SequenceFieldLimits.NameMaxLength), key.Name);
        _dialect.AddParameter(
            command,
            "Partition",
            SqlColumnType.KeyText(SequenceFieldLimits.PartitionMaxLength),
            key.Partition
        );

        return command;
    }

    private async Task<long> _ExecuteAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        SequenceKey key,
        long insertValue,
        long delta,
        CancellationToken cancellationToken
    )
    {
        await using var command = _Command(connection, transaction, sql, key);
        _dialect.AddParameter(command, "InsertValue", SqlColumnType.Int64, insertValue);
        _dialect.AddParameter(command, "Delta", SqlColumnType.Int64, delta);

        var upserted = await SqlUpsertCommand
            .ExecuteAsync(command, _ReadWrittenToEndAsync, cancellationToken)
            .ConfigureAwait(false);

        return upserted.Match(
            static (value, _) => value,
            static () => throw new OverflowException("The sequence increment would exceed Int64.MaxValue.")
        );
    }

    private static async ValueTask<long> _ReadWrittenToEndAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    )
    {
        var written = reader.GetInt64(1);

        // A self-committing batch reports the value before its COMMIT runs, and SqlClient discards an error raised after
        // the first result set when the reader is only disposed. Reading the remaining results raises it, so a value
        // whose batch did not commit is never returned: a retry then leaves a gap instead of issuing it twice.
        while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false)) { }

        return written;
    }

    private (DbConnection Connection, DbTransaction Transaction) _RequireLive(IUnitOfWork unitOfWork)
    {
        return RelationalEnlistment.RequireLive(
            Argument.IsNotNull(unitOfWork),
            _dialect.ConnectionType,
            _dialect.TransactionType,
            _packageName,
            _Operation
        );
    }

    private static IReadOnlyList<SqlKeyColumn> _Key(ISqlDialect dialect)
    {
        return
        [
            new(SequencesColumns.TenantId(dialect), "TenantId"),
            new(SequencesColumns.Name(dialect), "Name"),
            new(SequencesColumns.Partition(dialect), "Partition"),
        ];
    }

    private static string _BuildAdvanceReadSql(ISqlDialect dialect, RelationalSequencesOptions options)
    {
        // A value at or below the baseline never inserts when the row is absent, so lock only a row that exists:
        // holding a key-range lock on an absent key inside a caller's unit would block neighboring counters until
        // commit.
        return dialect.Render(
            new SqlLockedRead(
                dialect.Qualify(options.Schema, options.TableName),
                _Key(dialect),
                [SequencesColumns.Value(dialect)],
                LockAbsentKey: false
            )
        );
    }

    private static string _BuildAdvanceInsertSql(ISqlDialect dialect, RelationalSequencesOptions options)
    {
        var value = SequencesColumns.Value(dialect);

        return dialect.Render(
            new SqlInsertIfAbsent(
                dialect.Qualify(options.Schema, options.TableName),
                _Key(dialect),
                [value, SequencesColumns.CreatedAt(dialect), SequencesColumns.UpdatedAt(dialect)],
                ["@Value", SqlDialectTokens.Now, SqlDialectTokens.Now],
                [value]
            )
        );
    }

    private static string _BuildAdvanceSql(ISqlDialect dialect, RelationalSequencesOptions options)
    {
        var table = dialect.Qualify(options.Schema, options.TableName);
        var value = SequencesColumns.Value(dialect);
        var updatedAt = SequencesColumns.UpdatedAt(dialect);

        // The locked read reports the stored value and holds the row until the caller's unit ends; the transition
        // then moves the counter only forward, so a replayed or older report never lowers it.
        return dialect.Render(new SqlLockedRead(table, _Key(dialect), [value]))
            + dialect.Render(
                new SqlFencedTransition(
                    table,
                    _Key(dialect),
                    Fence: $"{value} < @Value",
                    Set: $"{value} = @Value, {updatedAt} = {SqlDialectTokens.Now}",
                    Returning: [value]
                )
            );
    }

    private static string _BuildIncrementSql(
        ISqlDialect dialect,
        RelationalSequencesOptions options,
        bool guardIncrementOverflow
    )
    {
        var tenantId = SequencesColumns.TenantId(dialect);
        var name = SequencesColumns.Name(dialect);
        var partition = SequencesColumns.Partition(dialect);
        var value = SequencesColumns.Value(dialect);
        var createdAt = SequencesColumns.CreatedAt(dialect);
        var updatedAt = SequencesColumns.UpdatedAt(dialect);
        var storedValue = $"{SqlDialectTokens.Stored}.{value}";

        // SQLite promotes overflowing integer sums to REAL. Subtract the positive delta from the limit so the
        // guard can reject an exhausted counter before the update, under the same write lock.
        var guard = guardIncrementOverflow ? $"{storedValue} <= 9223372036854775807 - @Delta" : null;

        // The database clock stamps the write itself: a gap-free unit can hold its transaction open for a while.
        return dialect.Render(
            new SqlUpsert(
                dialect.Qualify(options.Schema, options.TableName),
                [new(tenantId, "TenantId"), new(name, "Name"), new(partition, "Partition")],
                [value, createdAt, updatedAt],
                ["@InsertValue", SqlDialectTokens.Now, SqlDialectTokens.Now],
                $"{value} = {storedValue} + @Delta, {updatedAt} = {SqlDialectTokens.Now}",
                guard,
                [value]
            )
        );
    }

    private sealed record CounterRow(long Value);
}
#pragma warning restore CA2100

/// <summary>The counter table's columns, in each dialect's naming convention and quoted.</summary>
internal static class SequencesColumns
{
    public static string TenantId(ISqlDialect dialect) => _Column(dialect, "TenantId");

    public static string Name(ISqlDialect dialect) => _Column(dialect, "Name");

    // Quoted everywhere: PARTITION is a keyword in PostgreSQL's grammar.
    public static string Partition(ISqlDialect dialect) => _Column(dialect, "Partition");

    public static string Value(ISqlDialect dialect) => _Column(dialect, "Value");

    public static string CreatedAt(ISqlDialect dialect) => _Column(dialect, "CreatedAt");

    public static string UpdatedAt(ISqlDialect dialect) => _Column(dialect, "UpdatedAt");

    private static string _Column(ISqlDialect dialect, string pascalName) => dialect.Quote(dialect.Name(pascalName));
}
