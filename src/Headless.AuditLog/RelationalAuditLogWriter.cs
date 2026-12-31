// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Text;
using Headless.Sql;
using Headless.UnitOfWork;

namespace Headless.AuditLog;

/// <summary>
/// Writes audit rows with multi-row <c>INSERT</c> statements, on the caller's transaction or its own, and counts them
/// once that transaction commits.
/// </summary>
/// <param name="table">The table the rows go to.</param>
/// <param name="metrics">The counter the committed rows go to.</param>
/// <param name="storage">The storage kind the counter tags the rows with.</param>
#pragma warning disable CA2100 // SQL text interpolates only validated schema and table identifiers; values are parameters.
internal sealed class RelationalAuditLogWriter(RelationalAuditLogTable table, AuditLogMetrics metrics, string storage)
{
    // SQL Server allows 2,100 parameters per statement: 100 rows use 1,600.
    private const int _MaxRowsPerCommand = 100;

    private static readonly string[] _Columns =
    [
        "CreatedAt",
        "UserId",
        "AccountId",
        "TenantId",
        "IpAddress",
        "UserAgent",
        "CorrelationId",
        "Action",
        "ChangeType",
        "EntityType",
        "EntityId",
        "OldValues",
        "NewValues",
        "ChangedFields",
        "Success",
        "ErrorCode",
    ];

    // Written text is unbounded: the values are already truncated to their limits, and a parameter sized to the column
    // would silently truncate anything that was not.
    private static readonly SqlColumnType _Written = SqlColumnType.Text(-1);

    private readonly ISqlDialect _dialect = table.Dialect;
    private readonly ConcurrentDictionary<int, string> _sqlByRowCount = new();

    /// <summary>
    /// Writes audit entries. When <paramref name="sharedConnection"/> and <paramref name="sharedTransaction"/> are
    /// non-null, reuses them, so the rows commit or roll back with the caller's transaction, and counts them when the
    /// unit of work that carries that transaction commits: <paramref name="unitOfWork"/>, or else the unit bound to the
    /// connection. Otherwise opens its own connection and transaction, and counts the rows once it commits.
    /// </summary>
    public async Task WriteAsync(
        IReadOnlyList<AuditLogEntryData> entries,
        DbConnection? sharedConnection = null,
        DbTransaction? sharedTransaction = null,
        IUnitOfWork? unitOfWork = null,
        CancellationToken cancellationToken = default
    )
    {
        if (entries.Count == 0)
        {
            return;
        }

        if (sharedConnection is not null && sharedTransaction is not null)
        {
            await _WriteBatchedAsync(entries, sharedConnection, sharedTransaction, cancellationToken)
                .ConfigureAwait(false);
            _CountWhenCommitted(entries.Count, sharedConnection, sharedTransaction, unitOfWork);
            return;
        }

        await using var connection = table.Options.CreateConnection(_dialect);
        await RelationalAuditLogCancellation
            .ObserveAsync(connection.OpenAutonomousAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        var transaction = await RelationalAuditLogCancellation
            .ObserveAsync(connection.BeginTransactionAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            await _WriteBatchedAsync(entries, connection, transaction, cancellationToken).ConfigureAwait(false);

            await RelationalAuditLogCancellation
                .ObserveAsync(transaction.CommitAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            metrics.RowsCommitted(storage, entries.Count);
        }
    }

    /// <summary>
    /// The synchronous counterpart of <see cref="WriteAsync"/>, for the sync <c>IAuditLogStore.Save</c> path, so it
    /// never blocks on the async path.
    /// </summary>
    public void WriteSync(
        IReadOnlyList<AuditLogEntryData> entries,
        DbConnection? sharedConnection = null,
        DbTransaction? sharedTransaction = null
    )
    {
        if (entries.Count == 0)
        {
            return;
        }

        if (sharedConnection is not null && sharedTransaction is not null)
        {
            _WriteBatchedSync(entries, sharedConnection, sharedTransaction);
            _CountWhenCommitted(entries.Count, sharedConnection, sharedTransaction);
            return;
        }

        using var connection = table.Options.CreateConnection(_dialect);
        connection.OpenAutonomous();
        using var transaction = connection.BeginTransaction();

        _WriteBatchedSync(entries, connection, transaction);

        transaction.Commit();
        metrics.RowsCommitted(storage, entries.Count);
    }

    // The caller owns the commit, so the rows count only through its unit of work or the one bound to its connection; a
    // transaction begun outside one reports its commit to nobody, and its rows stay uncounted.
    private void _CountWhenCommitted(
        int count,
        DbConnection connection,
        DbTransaction transaction,
        IUnitOfWork? unitOfWork = null
    )
    {
        if (!metrics.Enabled)
        {
            return;
        }

        try
        {
            metrics.CountWhenCommitted(unitOfWork ?? connection.UnitOfWork(), transaction, storage, count);
        }
        catch (InvalidOperationException)
        {
            // The connection's unit is completing or no longer accepts registrations. The rows are written, and a
            // throw here would report the write as failed, so they stay uncounted instead.
        }
    }

    private void _WriteBatchedSync(
        IReadOnlyList<AuditLogEntryData> entries,
        DbConnection connection,
        DbTransaction transaction
    )
    {
        for (var offset = 0; offset < entries.Count; offset += _MaxRowsPerCommand)
        {
            using var command = _CreateCommand(connection, transaction, entries, offset);
            command.ExecuteNonQuery();
        }
    }

    private async Task _WriteBatchedAsync(
        IReadOnlyList<AuditLogEntryData> entries,
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        for (var offset = 0; offset < entries.Count; offset += _MaxRowsPerCommand)
        {
            await using var command = _CreateCommand(connection, transaction, entries, offset);
            await RelationalAuditLogCancellation
                .ObserveAsync(command.ExecuteNonQueryAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private DbCommand _CreateCommand(
        DbConnection connection,
        DbTransaction transaction,
        IReadOnlyList<AuditLogEntryData> entries,
        int offset
    )
    {
        var rowCount = Math.Min(_MaxRowsPerCommand, entries.Count - offset);
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = _sqlByRowCount.GetOrAdd(rowCount, _BuildInsertSql);
        command.CommandTimeout = table.Options.CommandTimeoutSeconds;

        for (var rowIndex = 0; rowIndex < rowCount; rowIndex++)
        {
            _AddParameters(command, entries[offset + rowIndex], rowIndex);
        }

        return command;
    }

    private void _AddParameters(DbCommand command, AuditLogEntryData entry, int rowIndex)
    {
        table.BindCreatedAt(command, _Name("CreatedAt", rowIndex), entry.CreatedAt);
        _AddText(command, "UserId", rowIndex, AuditLogFieldLimits.Truncate(entry.UserId, AuditLogFieldLimits.UserId));
        _AddText(
            command,
            "AccountId",
            rowIndex,
            AuditLogFieldLimits.Truncate(entry.AccountId, AuditLogFieldLimits.AccountId)
        );
        _AddText(
            command,
            "TenantId",
            rowIndex,
            AuditLogFieldLimits.Truncate(entry.TenantId, AuditLogFieldLimits.TenantId)
        );
        _AddText(
            command,
            "IpAddress",
            rowIndex,
            AuditLogFieldLimits.Truncate(entry.IpAddress, AuditLogFieldLimits.IpAddress)
        );
        _AddText(
            command,
            "UserAgent",
            rowIndex,
            AuditLogFieldLimits.Truncate(entry.UserAgent, AuditLogFieldLimits.UserAgent)
        );
        _AddText(
            command,
            "CorrelationId",
            rowIndex,
            AuditLogFieldLimits.Truncate(entry.CorrelationId, AuditLogFieldLimits.CorrelationId)
        );
        _AddText(command, "Action", rowIndex, AuditLogFieldLimits.Truncate(entry.Action, AuditLogFieldLimits.Action));
        _dialect.AddParameter(
            command,
            _Name("ChangeType", rowIndex),
            SqlColumnType.Int32,
            entry.ChangeType is null ? null : (int)entry.ChangeType.Value
        );
        _AddText(
            command,
            "EntityType",
            rowIndex,
            AuditLogFieldLimits.Truncate(entry.EntityType, AuditLogFieldLimits.EntityType)
        );
        _AddText(
            command,
            "EntityId",
            rowIndex,
            AuditLogFieldLimits.Truncate(entry.EntityId, AuditLogFieldLimits.EntityId)
        );
        _AddText(command, "OldValues", rowIndex, _Serialize(entry.OldValues));
        _AddText(command, "NewValues", rowIndex, _Serialize(entry.NewValues));
        _AddText(command, "ChangedFields", rowIndex, _Serialize(entry.ChangedFields));
        _dialect.AddParameter(command, _Name("Success", rowIndex), SqlColumnType.Boolean, entry.Success);
        _AddText(
            command,
            "ErrorCode",
            rowIndex,
            AuditLogFieldLimits.Truncate(entry.ErrorCode, AuditLogFieldLimits.ErrorCode)
        );
    }

    private void _AddText(DbCommand command, string column, int rowIndex, string? value)
    {
        _dialect.AddParameter(command, _Name(column, rowIndex), _Written, value);
    }

    private string _BuildInsertSql(int rowCount)
    {
        var builder = new StringBuilder(256 + (rowCount * 256))
            .Append("INSERT INTO ")
            .Append(table.Qualified)
            .Append(" (")
            .AppendJoin(", ", _Columns.Select(table.Column))
            .Append(") VALUES ");

        for (var rowIndex = 0; rowIndex < rowCount; rowIndex++)
        {
            builder.Append(rowIndex > 0 ? ", (" : "(");

            for (var i = 0; i < _Columns.Length; i++)
            {
                var column = _Columns[i];
                var parameter = "@" + _Name(column, rowIndex);

                if (i > 0)
                {
                    builder.Append(", ");
                }

                // The JSON values are bound as text and cast to the configured column type, which PostgreSQL's
                // jsonb and json columns require and SQL Server's nvarchar(max) accepts.
                builder.Append(
                    column is "OldValues" or "NewValues" or "ChangedFields"
                        ? $"CAST({parameter} AS {table.JsonColumnType})"
                        : parameter
                );
            }

            builder.Append(')');
        }

        return builder.Append(';').ToString();
    }

    // Parameter names repeat for a given (column, rowIndex) on every batch; memoized per column so the hot
    // per-row binding path reuses one array instead of formatting a new string per parameter.
    private static readonly ConcurrentDictionary<string, string[]> _ParameterNamesByColumn = new(
        StringComparer.Ordinal
    );

    private static string _Name(string column, int rowIndex)
    {
        if (_ParameterNamesByColumn.TryGetValue(column, out var names) && rowIndex < names.Length)
        {
            return names[rowIndex];
        }

        names = new string[_MaxRowsPerCommand];

        for (var row = 0; row < names.Length; row++)
        {
            names[row] = string.Create(CultureInfo.InvariantCulture, $"{column}_{row}");
        }

        _ParameterNamesByColumn[column] = names;

        return names[rowIndex];
    }

    private static string? _Serialize<T>(T? value)
        where T : class
    {
        return value is null ? null : JsonSerializer.Serialize(value, AuditLogJson.SerializerOptions);
    }
}
#pragma warning restore CA2100
