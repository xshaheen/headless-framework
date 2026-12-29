// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.ExceptionServices;
using Headless.Internal;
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
    public static Task<int> SaveStoreChangesAsync<TContext>(
        this IDbContextFactory<TContext> contextFactory,
        Func<TContext, CancellationToken, Task<int>> save,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        // The save must not join the caller's TransactionScope: the caller's rollback would undo rows the store already
        // reported as saved.
        return AmbientTransaction.RunSuppressedAsync((contextFactory, save, cancellationToken), static state =>
            _SaveStoreChangesCoreAsync(state.contextFactory, state.save, state.cancellationToken)
        );
    }

    private static async Task<int> _SaveStoreChangesCoreAsync<TContext>(
        IDbContextFactory<TContext> contextFactory,
        Func<TContext, CancellationToken, Task<int>> save,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        // The store commits alone by contract, so a consumer on a raw-connection inbox may still reach it.
        using var exemption = RawInboxAttempt.ExemptStoreSave();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = context.Database.CreateExecutionStrategy();

        if (!strategy.RetriesOnFailure)
        {
            return await _SaveAsync(context, save, cancellationToken).ConfigureAwait(false);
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
                        .AttemptAsync(attempt, token => _SaveAsync(attempt, save, token), ct)
                        .ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        timeout?.Throw();

        return saved;
    }

    /// <summary>
    /// Runs a store's write in a transaction of its own, repeats it on a fresh context after a transient fault, and
    /// never repeats one that may have committed or that ran past its timeout.
    /// </summary>
    /// <param name="contextFactory">Creates the context each attempt runs on.</param>
    /// <param name="write">Writes on the context it receives, whose transaction is open. It runs once per attempt.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <remarks>
    /// The transaction is explicit on a Headless context too, so its save pipeline joins it and leaves the commit, and
    /// the decision not to repeat it, to this method.
    /// </remarks>
    public static Task WriteInTransactionAsync<TContext>(
        this IDbContextFactory<TContext> contextFactory,
        Func<TContext, CancellationToken, Task> write,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        // The write must not join the caller's TransactionScope: a retrying strategy refuses to run inside one, and
        // the caller's rollback would undo rows the store already committed.
        return AmbientTransaction.RunSuppressedAsync((contextFactory, write, cancellationToken), static state =>
            _WriteInTransactionCoreAsync(state.contextFactory, state.write, state.cancellationToken)
        );
    }

    private static async Task _WriteInTransactionCoreAsync<TContext>(
        IDbContextFactory<TContext> contextFactory,
        Func<TContext, CancellationToken, Task> write,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        // The store commits alone by contract, so a consumer on a raw-connection inbox may still reach it.
        using var exemption = RawInboxAttempt.ExemptStoreSave();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = context.Database.CreateExecutionStrategy();

        var fault = strategy.RetriesOnFailure
            ? await strategy
                .ExecuteAsync(
                    async ct =>
                    {
                        await using var attempt = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

                        return await _AttemptWriteAsync(attempt, write, ct).ConfigureAwait(false);
                    },
                    cancellationToken
                )
                .ConfigureAwait(false)
            : await _AttemptWriteAsync(context, write, cancellationToken).ConfigureAwait(false);
        fault?.Throw();
    }

    /// <summary>Runs <paramref name="save" />, on SQLite always in a transaction.</summary>
    /// <remarks>
    /// EF Core opens no transaction for a save of one row. Outside one, SQLite commits that save when EF Core finishes
    /// reading its result. Unless the file is in WAL mode, that commit fails at once when another connection reads the
    /// file. <c>Microsoft.Data.Sqlite</c> 11.0 before 11.0.3 can hide the failure, and the store would report a row that
    /// was never stored. The commit of a transaction waits for the read to end.
    /// </remarks>
    private static async Task<int> _SaveAsync<TContext>(
        TContext context,
        Func<TContext, CancellationToken, Task<int>> save,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        var database = context.Database;

        if (database.ProviderName is not HeadlessLocalizedTextModelBuilderExtensions.SqliteProviderName)
        {
            return await save(context, cancellationToken).ConfigureAwait(false);
        }

        var behavior = database.AutoTransactionBehavior;
        database.AutoTransactionBehavior = AutoTransactionBehavior.Always;

        try
        {
            return await save(context, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // The application's factory may hand out a context that outlives this save.
            database.AutoTransactionBehavior = behavior;
        }
    }

    private static async Task<ExceptionDispatchInfo?> _AttemptWriteAsync<TContext>(
        TContext context,
        Func<TContext, CancellationToken, Task> write,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        await using var transaction = await context
            .Database.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        var (_, timeout) = await EfStoreStatement
            .AttemptAsync(
                context,
                async ct =>
                {
                    await write(context, ct).ConfigureAwait(false);

                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (timeout is not null)
        {
            return timeout;
        }

        try
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            return null;
        }
#pragma warning disable CA1031 // Returned, not swallowed: the caller rethrows it outside the strategy, which would run a write that may have committed again.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return ExceptionDispatchInfo.Capture(exception);
        }
    }
}
