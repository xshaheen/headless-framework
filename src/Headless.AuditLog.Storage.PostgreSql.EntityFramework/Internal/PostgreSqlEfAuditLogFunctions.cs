// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;

namespace Headless.AuditLog.PostgreSql.EntityFramework;

/// <summary>Calls the database functions the migration helpers installed beside the audit log table.</summary>
internal static class PostgreSqlEfAuditLogFunctions
{
    /// <summary>Returns the schema and name of the table the model maps <see cref="AuditLogEntry"/> to.</summary>
    public static (string Schema, string Table) TableOf(DbContext context)
    {
        var entity = context.Model.FindEntityType(typeof(AuditLogEntry))
            ?? throw new InvalidOperationException(
                $"The DbContext `{context.GetType().FullName}` does not map `{nameof(AuditLogEntry)}`. Call `modelBuilder.ConfigureHeadlessAuditLog(this)` in `OnModelCreating`."
            );

        return (entity.GetSchema() is { Length: > 0 } configured ? configured : "public", entity.GetTableName()!);
    }

    /// <summary>
    /// Calls one of the audit log's database functions, named from the table the model maps
    /// <see cref="AuditLogEntry"/> to, and returns its integer result. The context's execution strategy repeats a
    /// transient fault, but never a call that ran past its timeout.
    /// </summary>
    public static async Task<int> CallAsync(
        DbContext context,
        Func<string, string> functionName,
        object[] arguments,
        CancellationToken cancellationToken
    )
    {
        var (schema, table) = TableOf(context);
        var function = PostgreSqlAuditLogSql.Qualify(schema, functionName(table));
        var placeholders = string.Join(
            ", ",
            arguments.Select(static (_, index) => string.Create(CultureInfo.InvariantCulture, $"{{{index}}}"))
        );

        var sql = $"""SELECT {function}({placeholders}) AS "Value";""";

#pragma warning disable EF1002 // False positive: the text holds the model's own quoted identifiers and parameter placeholders; every value is a parameter.
        var results = await context
            .RunStatementAsync(
                ct => context.Database.SqlQueryRaw<int>(sql, arguments).ToListAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);
#pragma warning restore EF1002

        return results[0];
    }
}
