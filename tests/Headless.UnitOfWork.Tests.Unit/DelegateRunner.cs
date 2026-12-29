// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>Runs <see cref="UnitOfWorkRunner" /> over a source written as two lambdas, so a test states its fake inline.</summary>
internal static class DelegateRunner
{
    public static Task<TResult> RunAsync<TResult>(
        Func<UnitOfWorkScopeOption, ValueTask<IUnitOfWork?>> findJoined,
        Func<CancellationToken, ValueTask<IUnitOfWork>> begin,
        Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
        UnitOfWorkScopeOption scopeOption,
        IsolationLevel isolation,
        bool hasReplayPolicy,
        IUnitOfWorkExecutionStrategy strategy,
        bool rehearse,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        return UnitOfWorkRunner.RunAsync<Source, ResultBlock<TResult>, TResult>(
            new Source(findJoined, begin),
            new ResultBlock<TResult>(operation),
            scopeOption,
            isolation,
            hasReplayPolicy,
            strategy,
            rehearse,
            logger,
            cancellationToken
        );
    }

    private readonly struct Source(
        Func<UnitOfWorkScopeOption, ValueTask<IUnitOfWork?>> findJoined,
        Func<CancellationToken, ValueTask<IUnitOfWork>> begin
    ) : IUnitOfWorkSource
    {
        public ValueTask<IUnitOfWork?> FindJoinedAsync(UnitOfWorkScopeOption scopeOption) => findJoined(scopeOption);

        public ValueTask<IUnitOfWork> BeginAsync(CancellationToken cancellationToken) => begin(cancellationToken);
    }
}
