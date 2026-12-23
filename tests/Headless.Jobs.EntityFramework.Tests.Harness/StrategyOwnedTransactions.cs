// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Tests;

/// <summary>
/// Runs the provider's default execution strategy and adds the one rule a retrying strategy
/// (<c>EnableRetryOnFailure</c>) enforces on every operation: a transaction must begin inside the strategy, because a
/// transaction begun outside it cannot be replayed. The default strategy accepts both, so a store write that begins
/// its transaction in the wrong place would pass every suite and fail only in an application that configured retries.
/// With this strategy on the store's own context, each suite fails on such a write without running twice.
/// </summary>
/// <remarks>
/// It never retries and reports <see cref="RetriesOnFailure" /> as <see langword="false" />, so a missing deadlock
/// retry in the store still surfaces and queries keep streaming. <see cref="JobsClaimRetryConformanceTests{TFixture}" />
/// and <see cref="JobsKeyedSchedulingConformanceTests{TFixture}" /> replay real transactions under a retrying strategy.
/// </remarks>
public sealed class StrategyOwnedTransactions(
    ExecutionStrategyDependencies dependencies,
    IExecutionStrategy providerDefault
) : IExecutionStrategy
{
    // Flows into the operation and everything it awaits, on whatever context it opens, like ExecutionStrategy.Current.
    private static readonly AsyncLocal<bool> _IsRunning = new();

    /// <summary>
    /// Adds the rule to <paramref name="db" />, unless its options already name a strategy: a fixture that configures a
    /// retrying strategy tests the real one.
    /// </summary>
    public static void Require(
        DbContextOptionsBuilder db,
        Func<ExecutionStrategyDependencies, IExecutionStrategy> createProviderDefault
    )
    {
        var relational = RelationalOptionsExtension.Extract(db.Options);

        if (relational.ExecutionStrategyFactory is not null)
        {
            return;
        }

        ((IDbContextOptionsBuilderInfrastructure)db).AddOrUpdateExtension(
            relational.WithExecutionStrategyFactory(dependencies => new StrategyOwnedTransactions(
                dependencies,
                createProviderDefault(dependencies)
            ))
        );
    }

    /// <summary>
    /// Lifts the rule until the result is disposed, for a test of what the store does inside a caller's own ambient
    /// transaction: the provider's default strategy accepts one, and only a retrying strategy refuses it.
    /// </summary>
    public static IDisposable AllowCallerTransaction()
    {
        _IsRunning.Value = true;

        return DisposableFactory.Create(static () => _IsRunning.Value = false);
    }

    public bool RetriesOnFailure => false;

    public TResult Execute<TState, TResult>(
        TState state,
        Func<DbContext, TState, TResult> operation,
        Func<DbContext, TState, ExecutionResult<TResult>>? verifySucceeded
    )
    {
        if (_IsNested)
        {
            return providerDefault.Execute(state, operation, verifySucceeded);
        }

        _RefuseTransactionBegunOutside();

        return providerDefault.Execute(
            state,
            (context, innerState) =>
            {
                _IsRunning.Value = true;

                try
                {
                    return operation(context, innerState);
                }
                finally
                {
                    _IsRunning.Value = false;
                }
            },
            verifySucceeded
        );
    }

    public async Task<TResult> ExecuteAsync<TState, TResult>(
        TState state,
        Func<DbContext, TState, CancellationToken, Task<TResult>> operation,
        Func<DbContext, TState, CancellationToken, Task<ExecutionResult<TResult>>>? verifySucceeded,
        CancellationToken cancellationToken = default
    )
    {
        if (_IsNested)
        {
            return await providerDefault
                .ExecuteAsync(state, operation, verifySucceeded, cancellationToken)
                .ConfigureAwait(false);
        }

        _RefuseTransactionBegunOutside();

        return await providerDefault
            .ExecuteAsync(
                state,
                async (context, innerState, ct) =>
                {
                    // An async method's change to an AsyncLocal ends with the method, so nothing has to undo it.
                    _IsRunning.Value = true;

                    return await operation(context, innerState, ct).ConfigureAwait(false);
                },
                verifySucceeded,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // EF runs every operation nested in a running strategy as a pass-through. ExecutionStrategy.Current covers a
    // strategy the store runs itself, such as the one around a claim.
    private static bool _IsNested => _IsRunning.Value || ExecutionStrategy.Current is not null;

    // The three cases ExecutionStrategy.OnFirstExecution refuses.
    private void _RefuseTransactionBegunOutside()
    {
        var database = dependencies.CurrentContext.Context.Database;

        if (
            database.CurrentTransaction is not null
            || database.GetEnlistedTransaction() is not null
            || Transaction.Current is not null
        )
        {
            throw new InvalidOperationException(
                "The Jobs store ran an operation in a transaction begun outside the context's execution strategy. A "
                    + "retrying strategy refuses it, so begin the transaction inside "
                    + "Database.CreateExecutionStrategy().ExecuteAsync(...)."
            );
        }
    }
}
