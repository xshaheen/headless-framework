// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.ExceptionServices;
using System.Transactions;
using Headless.Internal;
using Microsoft.EntityFrameworkCore;

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// Runs the statements a built-in EF store sends, so a retrying execution strategy the application configured
/// (<c>EnableRetryOnFailure</c>) repeats a transient fault as usual, but never a statement that ran past its timeout.
/// </summary>
/// <remarks>
/// EF Core runs every query and save through the context's strategy by itself, and Npgsql calls a timed-out command
/// transient, so an unguarded statement holds its caller for the whole timeout once per retry. Without a retrying
/// strategy, or inside one that is already running, the statement runs directly.
/// </remarks>
internal static class EfStoreStatement
{
    /// <summary>
    /// Runs one statement, or several that may safely repeat together, on a context of its own, outside the caller's
    /// <see cref="TransactionScope" />.
    /// </summary>
    /// <remarks>
    /// A read that joined the scope would keep its locks until the scope ends, and the store's next write, which runs on
    /// a connection of its own, would wait for them.
    /// </remarks>
    public static Task<TResult> RunAutonomousStatementAsync<TContext, TResult>(
        this IDbContextFactory<TContext> contextFactory,
        Func<TContext, CancellationToken, Task<TResult>> statement,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        // Around the whole call, because a retrying execution strategy also refuses to run while a scope is current.
        return AmbientTransaction.RunSuppressedAsync(
            (contextFactory, statement, cancellationToken),
            static async state =>
            {
                await using var context = await state
                    .contextFactory.CreateDbContextAsync(state.cancellationToken)
                    .ConfigureAwait(false);

                return await context
                    .RunStatementAsync(ct => state.statement(context, ct), state.cancellationToken)
                    .ConfigureAwait(false);
            }
        );
    }

    /// <summary>Runs one statement, or several that may safely repeat together, on <paramref name="context" />.</summary>
    public static async Task<TResult> RunStatementAsync<TResult>(
        this DbContext context,
        Func<CancellationToken, Task<TResult>> statement,
        CancellationToken cancellationToken
    )
    {
        var strategy = context.Database.CreateExecutionStrategy();

        if (!strategy.RetriesOnFailure)
        {
            return await statement(cancellationToken).ConfigureAwait(false);
        }

        var (result, timeout) = await strategy
            .ExecuteAsync(ct => AttemptAsync(context, statement, ct), cancellationToken)
            .ConfigureAwait(false);
        timeout?.Throw();

        return result;
    }

    /// <summary>
    /// Runs one attempt inside a retrying strategy, returning a statement that ran past its timeout instead of throwing
    /// it. Rethrow the returned fault outside the strategy.
    /// </summary>
    internal static async Task<(TResult Result, ExceptionDispatchInfo? Timeout)> AttemptAsync<TResult>(
        DbContext context,
        Func<CancellationToken, Task<TResult>> statement,
        CancellationToken cancellationToken
    )
    {
        // Opened here, not by the statement, so a statement that ran past its timeout is told from a failed open.
        await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return (await statement(cancellationToken).ConfigureAwait(false), null);
        }
        catch (Exception exception) when (CommandTimeoutFaults.IsDriverTimeout(exception))
        {
            // Returned, not thrown, because the strategy would repeat it.
            return (default!, ExceptionDispatchInfo.Capture(exception));
        }
        finally
        {
            await context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }
}
