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
        var partitionPrefix = $"{tableName}_";

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (
                current is PostgresException { SchemaName: { } faultSchema, TableName: { } table }
                && string.Equals(faultSchema, schema, StringComparison.Ordinal)
                && (
                    string.Equals(table, tableName, StringComparison.Ordinal)
                    || table.StartsWith(partitionPrefix, StringComparison.Ordinal)
                )
            )
            {
                return true;
            }
        }

        return false;
    }

    private void _LogIfAuditWrite(DbContext? context, Exception exception)
    {
        var options = storageOptions.Value;
        var entity = context?.Model.FindEntityType(typeof(AuditLogEntry));
        var schema = entity?.GetSchema() is { Length: > 0 } mappedSchema ? mappedSchema : options.Schema;
        var tableName =
            entity?.GetTableName()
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
