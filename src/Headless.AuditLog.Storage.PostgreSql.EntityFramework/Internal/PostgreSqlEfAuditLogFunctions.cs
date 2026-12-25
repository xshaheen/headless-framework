// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;

namespace Headless.AuditLog.PostgreSql.EntityFramework;

/// <summary>Calls the database functions the migration helpers installed beside the audit log table.</summary>
internal static class PostgreSqlEfAuditLogFunctions
{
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
        var entity = context.Model.FindEntityType(typeof(AuditLogEntry))
            ?? throw new InvalidOperationException(
                $"The DbContext `{context.GetType().FullName}` does not map `{nameof(AuditLogEntry)}`. Call `modelBuilder.ConfigureHeadlessAuditLog(this)` in `OnModelCreating`."
            );
        var schema = entity.GetSchema() is { Length: > 0 } configured ? configured : "public";
        var function = PostgreSqlAuditLogSql.Qualify(schema, functionName(entity.GetTableName()!));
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
