// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.EntityFramework.Internal;

/// <summary>
/// Refuses to run a row-lock query outside a transaction, where the engine releases the lock as soon as the statement
/// ends and the caller would go on unprotected.
/// </summary>
internal sealed class RowLockTransactionInterceptor : DbCommandInterceptor
{
    public static readonly RowLockTransactionInterceptor Instance = new();

    private RowLockTransactionInterceptor() { }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result
    )
    {
        _EnsureTransaction(command, eventData);

        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        _EnsureTransaction(command, eventData);

        return ValueTask.FromResult(result);
    }

    private static void _EnsureTransaction(DbCommand command, CommandEventData eventData)
    {
        // Another interceptor can write its own comment first, so the tag can be anywhere in the text.
        if (
            command.Transaction is null
            && command.CommandText.Contains("-- " + RowLockRequest.TagPrefix, StringComparison.Ordinal)
            && !_IsEnlisted(eventData.Context)
        )
        {
            throw new InvalidOperationException(
                "A row-lock query needs an active transaction, because the lock ends with it. Begin a transaction or a unit of work on this context before the query. A TransactionScope counts only when the connection enlists in it, which Enlist=false turns off on PostgreSQL."
            );
        }
    }

    /// <summary>
    /// Asks EF Core's connection instead of <see cref="Transaction.Current" />, because a connection can ignore the
    /// ambient transaction or enlist in one that is not ambient.
    /// </summary>
    private static bool _IsEnlisted(DbContext? context)
    {
        return context?.GetService<IRelationalConnection>()
            is ITransactionEnlistmentManager { EnlistedTransaction: not null }
                or ITransactionEnlistmentManager { CurrentAmbientTransaction: not null };
    }
}
