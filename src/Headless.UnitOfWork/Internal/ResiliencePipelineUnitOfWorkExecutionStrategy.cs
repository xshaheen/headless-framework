// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Polly;
using Polly.Retry;

namespace Headless.UnitOfWork.Internal;

/// <summary>Plugs a Polly retry strategy into the shared <c>RunAsync</c> runner.</summary>
internal sealed class ResiliencePipelineUnitOfWorkExecutionStrategy(
    ResiliencePipeline pipeline,
    RetryStrategyOptions retry
) : IUnitOfWorkExecutionStrategy
{
    /// <summary>Builds the strategy; Polly validates <paramref name="retry" /> here and throws when it is invalid.</summary>
    public static ResiliencePipelineUnitOfWorkExecutionStrategy Create(RetryStrategyOptions retry)
    {
        return new(new ResiliencePipelineBuilder().AddRetry(retry).Build(), retry);
    }

    /// <summary>
    /// Whether <paramref name="retry" />'s own <see cref="RetryStrategyOptions{TResult}.ShouldHandle" /> predicate
    /// accepts <paramref name="exception" />: the same test Polly runs before it replays an attempt.
    /// </summary>
    public static async ValueTask<bool> HandlesAsync(
        RetryStrategyOptions retry,
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        var context = ResilienceContextPool.Shared.Get(cancellationToken);

        try
        {
            return await retry
                .ShouldHandle(
                    new RetryPredicateArguments<object>(
                        context,
                        Outcome.FromException<object>(exception),
                        attemptNumber: 0
                    )
                )
                .ConfigureAwait(false);
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    public ValueTask<bool> WouldReplayAsync(Exception exception, CancellationToken cancellationToken)
    {
        return HandlesAsync(retry, exception, cancellationToken);
    }

    public Task<TResult> ExecuteAsync<TState, TResult>(
        TState state,
        Func<TState, CancellationToken, Task<TResult>> attempt,
        CancellationToken cancellationToken
    )
    {
        return pipeline
            .ExecuteAsync(
                static async (call, ct) => await call.Attempt(call.State, ct).ConfigureAwait(false),
                (Attempt: attempt, State: state),
                cancellationToken
            )
            .AsTask();
    }
}
