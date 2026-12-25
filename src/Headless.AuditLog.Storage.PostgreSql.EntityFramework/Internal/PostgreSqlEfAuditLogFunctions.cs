// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Runtime.ExceptionServices;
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

        var (result, timeout) = await context
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(
                (context, sql: $"""SELECT {function}({placeholders}) AS "Value";""", arguments),
                static (state, ct) => _CallOnceAsync(state.context, state.sql, state.arguments, ct),
                cancellationToken
            )
            .ConfigureAwait(false);
        timeout?.Throw();

        return result;
    }

    private static async Task<(int Result, ExceptionDispatchInfo? Timeout)> _CallOnceAsync(
        DbContext context,
        string sql,
        object[] arguments,
        CancellationToken cancellationToken
    )
    {
        // Opened here, not by the query, so a call that ran past its timeout is told from a failed open.
        await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
#pragma warning disable EF1002 // False positive: the text holds the model's own quoted identifiers and parameter placeholders; every value is a parameter.
            var results = await context
                .Database.SqlQueryRaw<int>(sql, arguments)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
#pragma warning restore EF1002

            return (results[0], null);
        }
        catch (Exception exception) when (CommandTimeoutFaults.IsDriverTimeout(exception))
        {
            // Returned, not thrown: the driver calls a timed-out call transient, so the strategy would repeat it and
            // hold the caller for the whole timeout again.
            return (0, ExceptionDispatchInfo.Capture(exception));
        }
        finally
        {
            await context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }
}
