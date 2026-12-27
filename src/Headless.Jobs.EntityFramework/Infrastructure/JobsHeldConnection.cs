// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Microsoft.EntityFrameworkCore;

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// Runs several autocommit statements of one operation on one pooled connection. Without it EF Core rents a connection
/// for each statement, and PostgreSQL resets the session (<c>DISCARD ALL</c>) on every return to the pool.
/// </summary>
/// <remarks>
/// It opens no transaction, so each statement still commits alone and reads its own database clock. Keep to the
/// statements of one context: a step that opens a second context would hold two connections at once.
/// </remarks>
internal static class JobsHeldConnection
{
    public static async Task<TResult> RunAsync<TResult>(
        DbContext context,
        Func<CancellationToken, Task<TResult>> statements,
        CancellationToken cancellationToken
    )
    {
        // Each statement commits alone only while the connection is outside the caller's TransactionScope.
        using var _ = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);

        // EF counts opens, so a statement that opens the same context's connection again reuses this one.
        await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return await statements(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }
}
