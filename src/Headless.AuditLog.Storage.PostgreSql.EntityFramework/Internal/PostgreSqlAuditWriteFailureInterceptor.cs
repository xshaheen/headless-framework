// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog.PostgreSql;
using Headless.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Headless.AuditLog.PostgreSql.EntityFramework;

/// <summary>
/// Logs a <see cref="LogLevel.Critical" /> event when PostgreSQL refuses a save specifically on the configured audit
/// log table or one of its monthly partitions (for example a missing current-month partition or an append-only guard
/// refusal), while leaving ordinary application-table constraint errors alone.
/// </summary>
internal sealed partial class PostgreSqlAuditWriteFailureInterceptor(
    IOptions<AuditLogStorageOptions> storageOptions,
    ILogger<PostgreSqlAuditWriteFailureInterceptor> logger
) : SaveChangesInterceptor
{
    public override void SaveChangesFailed(DbContextErrorEventData eventData) =>
        _LogIfAuditWrite(eventData.Context, eventData.Exception);

    public override Task SaveChangesFailedAsync(
        DbContextErrorEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        _LogIfAuditWrite(eventData.Context, eventData.Exception);

        return Task.CompletedTask;
    }

    internal static bool IsAuditWriteFailure(Exception exception, string schema, string tableName)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (
                current is PostgresException { SchemaName: { } faultSchema, TableName: { } table }
                && string.Equals(faultSchema, schema, StringComparison.Ordinal)
                && _MatchesAuditTableOrPartition(table, tableName)
            )
            {
                return true;
            }
        }

        return false;
    }

    private static bool _MatchesAuditTableOrPartition(string table, string tableName)
    {
        if (string.Equals(table, tableName, StringComparison.Ordinal))
        {
            return true;
        }

        if (
            table.Length <= tableName.Length
            || !table.StartsWith(tableName, StringComparison.Ordinal)
            || table[tableName.Length] != '_'
        )
        {
            return false;
        }

        var suffix = table.AsSpan(tableName.Length + 1);

        if (suffix is "default")
        {
            return true;
        }

        // Monthly partitions are named "{tableName}_YYYY_MM".
        return suffix.Length == 7
            && char.IsAsciiDigit(suffix[0])
            && char.IsAsciiDigit(suffix[1])
            && char.IsAsciiDigit(suffix[2])
            && char.IsAsciiDigit(suffix[3])
            && suffix[4] == '_'
            && char.IsAsciiDigit(suffix[5])
            && char.IsAsciiDigit(suffix[6]);
    }

    private void _LogIfAuditWrite(DbContext? context, Exception exception)
    {
        var options = storageOptions.Value;
        var entity = context?.Model.FindEntityType(typeof(AuditLogEntry));
        var schema =
            entity is null ? options.Schema
            : entity.GetSchema() is { Length: > 0 } mappedSchema ? mappedSchema
            : "public";
        var tableName = entity?.GetTableName()
            ?? HeadlessStorageNaming.Resolve(
                options.TableName,
                StorageNamingStyle.SnakeCase,
                AuditLogStorageNames.DefaultTableName
            );

        if (IsAuditWriteFailure(exception, schema, tableName))
        {
            LogAuditWriteFailed(logger, schema, tableName, exception);
        }
    }

    [LoggerMessage(
        EventId = 1,
        EventName = "AuditWriteFailed",
        Level = LogLevel.Critical,
        Message = "PostgreSQL refused a write to the audit log table '{Schema}.{TableName}', so the save rolled back and the change was not recorded."
    )]
    private static partial void LogAuditWriteFailed(
        ILogger logger,
        string schema,
        string tableName,
        Exception exception
    );
}
