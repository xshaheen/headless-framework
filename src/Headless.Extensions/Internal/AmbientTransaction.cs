// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;

#if HEADLESS_SQL_ABSTRACTIONS_LINK
namespace Headless.Sql.Internal;

#else
namespace Headless.Internal;

#endif

/// <summary>
/// Runs an asynchronous operation outside the caller's ambient <see cref="TransactionScope" /> without leaving a
/// disposed <see cref="Transaction" /> in thread-local storage when a caller's thread-bound scope ends first. Packages
/// that do not see this assembly's internals compile this file as a link.
/// </summary>
/// <remarks>
/// <para>
/// When no ambient transaction or completed <see cref="TransactionScope" /> is active, the operation starts inline with
/// no <see cref="TransactionScope" /> allocation or thread switch.
/// </para>
/// <para>
/// Entering <c>new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled)</c>
/// directly on a thread that holds a thread-bound <see cref="TransactionScope" /> (without
/// <see cref="TransactionScopeAsyncFlowOption.Enabled" />) saves the outer transaction and restores it into
/// thread-local storage on <see cref="TransactionScope.Dispose" />. When the outer scope has already disposed, that
/// restoration leaves a disposed <see cref="Transaction" /> (or a completed <see cref="TransactionScope" />) on the
/// continuation's thread, so later <see cref="TransactionScope" /> calls on that thread throw
/// <see cref="ObjectDisposedException" /> or <see cref="InvalidOperationException" />. Moving to a ThreadPool thread
/// via <see cref="Task.Run(Func{Task?})" /> first drops any thread-bound scope before suppressing any async-flowing
/// one.
/// </para>
/// </remarks>
internal static class AmbientTransaction
{
    /// <summary>
    /// Runs <paramref name="operation" /> with <see cref="Transaction.Current" /> suppressed, leaving the caller's
    /// scope intact.
    /// </summary>
    public static Task RunSuppressedAsync(Func<Task> operation)
    {
        return RunSuppressedAsync(operation, static op => op());
    }

    /// <summary>
    /// Runs <paramref name="operation" /> with <paramref name="state" /> and <see cref="Transaction.Current" />
    /// suppressed, leaving the caller's scope intact.
    /// </summary>
    public static Task RunSuppressedAsync<TState>(TState state, Func<TState, Task> operation)
    {
        if (!_HasAmbientTransaction())
        {
            return operation(state);
        }

        return Task.Run(
            async () =>
            {
                if (!_HasAmbientTransaction())
                {
                    await operation(state).ConfigureAwait(false);
                    return;
                }

                using var _ = new TransactionScope(
                    TransactionScopeOption.Suppress,
                    TransactionScopeAsyncFlowOption.Enabled
                );

                await operation(state).ConfigureAwait(false);
            },
            CancellationToken.None
        );
    }

    /// <summary>
    /// Runs <paramref name="operation" /> with <see cref="Transaction.Current" /> suppressed, leaving the caller's
    /// scope intact.
    /// </summary>
    public static Task<TResult> RunSuppressedAsync<TResult>(Func<Task<TResult>> operation)
    {
        return RunSuppressedAsync(operation, static op => op());
    }

    /// <summary>
    /// Runs <paramref name="operation" /> with <paramref name="state" /> and <see cref="Transaction.Current" />
    /// suppressed, leaving the caller's scope intact.
    /// </summary>
    public static Task<TResult> RunSuppressedAsync<TState, TResult>(TState state, Func<TState, Task<TResult>> operation)
    {
        if (!_HasAmbientTransaction())
        {
            return operation(state);
        }

        return Task.Run(
            async () =>
            {
                if (!_HasAmbientTransaction())
                {
                    return await operation(state).ConfigureAwait(false);
                }

                using var _ = new TransactionScope(
                    TransactionScopeOption.Suppress,
                    TransactionScopeAsyncFlowOption.Enabled
                );

                return await operation(state).ConfigureAwait(false);
            },
            CancellationToken.None
        );
    }

    /// <summary>
    /// Runs <paramref name="operation" /> with <see cref="Transaction.Current" /> suppressed, leaving the caller's
    /// scope intact.
    /// </summary>
    public static ValueTask<TResult> RunSuppressedValueTaskAsync<TResult>(Func<ValueTask<TResult>> operation)
    {
        return RunSuppressedValueTaskAsync(operation, static op => op());
    }

    /// <summary>
    /// Runs <paramref name="operation" /> with <paramref name="state" /> and <see cref="Transaction.Current" />
    /// suppressed, leaving the caller's scope intact.
    /// </summary>
    public static ValueTask<TResult> RunSuppressedValueTaskAsync<TState, TResult>(
        TState state,
        Func<TState, ValueTask<TResult>> operation
    )
    {
        if (!_HasAmbientTransaction())
        {
            return operation(state);
        }

        return new ValueTask<TResult>(
            Task.Run(
                async () =>
                {
                    if (!_HasAmbientTransaction())
                    {
                        return await operation(state).ConfigureAwait(false);
                    }

                    using var _ = new TransactionScope(
                        TransactionScopeOption.Suppress,
                        TransactionScopeAsyncFlowOption.Enabled
                    );

                    return await operation(state).ConfigureAwait(false);
                },
                CancellationToken.None
            )
        );
    }

    private static bool _HasAmbientTransaction()
    {
        try
        {
            return Transaction.Current is not null;
        }
        catch (InvalidOperationException)
        {
            // Reading Transaction.Current inside a completed TransactionScope throws InvalidOperationException.
            return true;
        }
    }
}
