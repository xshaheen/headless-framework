// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// Plugs a context's EF Core execution strategy into the shared <c>RunAsync</c> runner. An adapter, never a
/// reimplementation: the host may have configured <c>EnableRetryOnFailure</c> (or a custom strategy) with its own
/// retry count, delay, and transient classification, and replay must honor exactly that configuration.
/// </summary>
internal sealed class EfUnitOfWorkExecutionStrategy(IExecutionStrategy strategy) : IUnitOfWorkExecutionStrategy
{
    public Task<TResult> ExecuteAsync<TState, TResult>(
        TState state,
        Func<TState, CancellationToken, Task<TResult>> attempt,
        CancellationToken cancellationToken
    )
    {
        // The interface member, because EF Core's shorter extension overloads wrap the delegate in a closure per call.
        return strategy.ExecuteAsync(
            (Attempt: attempt, State: state),
            static (_, call, ct) => call.Attempt(call.State, ct),
            verifySucceeded: null,
            cancellationToken
        );
    }

    public ValueTask<bool> WouldReplayAsync(Exception exception, CancellationToken cancellationToken)
    {
        return ValueTask.FromResult(RetriesTransientFault(strategy, exception, cancellationToken));
    }

    /// <summary>
    /// Whether a retrying EF Core strategy would replay <paramref name="exception" />. EF Core keeps its own test
    /// (<c>ShouldRetryOn</c>) protected, so this reads the framework's relational classification, which matches the
    /// SQL Server, PostgreSQL, and SQLite retrying strategies; a custom strategy that retries other faults is not
    /// seen here.
    /// </summary>
    internal static bool RetriesTransientFault(
        IExecutionStrategy strategy,
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        return strategy.RetriesOnFailure && RelationalTransientFaults.IsTransient(exception, cancellationToken);
    }
}
