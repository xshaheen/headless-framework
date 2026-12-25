// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;

namespace Headless.EntityFramework.Internal;

/// <summary>Runs the saves a built-in EF store sends, with the timeout rule of <see cref="EfStoreStatement" />.</summary>
internal static class EfStoreSave
{
    /// <summary>
    /// Stages and saves changes on a context of its own, and never repeats a save that ran past its timeout, even when
    /// the application configured a retrying execution strategy.
    /// </summary>
    /// <param name="contextFactory">Creates the context the save runs on.</param>
    /// <param name="save">Stages the changes on the context it receives and saves them. It runs once per attempt.</param>
    /// <param name="cancellationToken">Cancels the save.</param>
    /// <returns>The number of rows the save wrote.</returns>
    /// <remarks>
    /// Each attempt gets a fresh context, because a second save on the same one would run the application's save
    /// interceptors again over what they added in the failed attempt. A Headless context is the exception: its own save
    /// pipeline owns the retry and saves again on the same context, as it does for every save it runs in a transaction.
    /// </remarks>
    public static async Task<int> SaveStoreChangesAsync<TContext>(
        this IDbContextFactory<TContext> contextFactory,
        Func<TContext, CancellationToken, Task<int>> save,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = context.Database.CreateExecutionStrategy();

        if (!strategy.RetriesOnFailure)
        {
            return await save(context, cancellationToken).ConfigureAwait(false);
        }

        // A Headless context's own save pipeline refuses to repeat a timed-out save it runs in a transaction. An outer
        // strategy would also replay the faults that pipeline keeps from its inner one, such as a lost commit reply.
        if (context is IHeadlessDbContextRuntimeOwner headless)
        {
            headless.Runtime.RequiresSaveTransaction = true;

            try
            {
                return await save(context, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // The application's factory may hand out a context that outlives this save.
                headless.Runtime.RequiresSaveTransaction = false;
            }
        }

        var (saved, timeout) = await strategy
            .ExecuteAsync(
                async ct =>
                {
                    await using var attempt = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

                    return await EfStoreStatement
                        .AttemptAsync(attempt, token => save(attempt, token), ct)
                        .ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        timeout?.Throw();

        return saved;
    }
}
