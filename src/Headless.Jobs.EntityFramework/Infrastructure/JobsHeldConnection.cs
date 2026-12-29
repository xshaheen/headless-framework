// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Internal;
using Headless.Sql;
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
    /// <summary>
    /// Runs the statements of one retry attempt. The open happens here and not in the first statement, so a statement
    /// that ran past its timeout is told from an open that failed.
    /// </summary>
    public static Task<TResult> RunAsync<TResult>(
        DbContext context,
        SqlAutonomousAttempt attempt,
        Func<CancellationToken, Task<TResult>> statements,
        CancellationToken cancellationToken
    ) =>
        RunAsync(
            context,
            ct =>
            {
                attempt.MarkConnectionOpened();

                return statements(ct);
            },
            cancellationToken
        );

    public static Task<TResult> RunAsync<TResult>(
        DbContext context,
        Func<CancellationToken, Task<TResult>> statements,
        CancellationToken cancellationToken
    )
    {
        // Each statement commits alone only while the connection is outside the caller's TransactionScope.
        return AmbientTransaction.RunSuppressedAsync((context, statements, cancellationToken), static async state =>
        {
            // EF counts opens, so a statement that opens the same context's connection again reuses this one.
            await SqlCancellation
                .ObserveAsync(
                    state.context.Database.OpenConnectionAsync(state.cancellationToken),
                    state.cancellationToken
                )
                .ConfigureAwait(false);

            try
            {
                return await SqlCancellation
                    .ObserveAsync(state.statements(state.cancellationToken), state.cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                await state.context.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        });
    }
}
