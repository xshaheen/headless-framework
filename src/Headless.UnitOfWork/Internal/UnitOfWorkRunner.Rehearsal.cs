// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Microsoft.Extensions.Logging;

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// The rehearsal of an owned block, in Development and Test only: the block runs once and is rolled back, then runs
/// again and commits, inside the same strategy call. Production meets the second run on its first transient fault, so a
/// block that cannot be repeated fails here instead.
/// </summary>
internal static partial class UnitOfWorkRunner
{
    /// <summary>
    /// Whether <paramref name="factory" /> rehearses the blocks it can repeat. <c>AddUnitOfWork()</c> decides it once,
    /// from the host environment and <see cref="UnitOfWorkRehearsalOptions" />; a foreign factory never rehearses.
    /// </summary>
    public static bool Rehearses(IUnitOfWorkFactory factory)
    {
        return factory is UnitOfWorkFactory { Rehearses: true };
    }

    /// <summary>
    /// Runs the block's attempts under <paramref name="strategy" />, rolling back the first one that succeeds and running
    /// it again. A first pass that faults, returns a failed result, ends its own unit, or prevented its retry is the
    /// call's outcome as it stands. The rehearsal happens once per call: a replay of the repeat runs once.
    /// </summary>
    /// <remarks>
    /// The block already succeeded once when its repeat fails, so the failure is most likely one the first replay in
    /// production would meet. The caller still gets the block's own exception or result, which its error handling and
    /// tests expect; the log says where the failure comes from. It is written only once the strategy gave up, because a
    /// policy may replay any fault and still commit.
    /// </remarks>
    private static async Task<TResult> _RunRehearsedAsync<TResult>(
        Func<RehearsalPass<TResult>, CancellationToken, Task<AttemptOutcome<TResult>>> attempt,
        IUnitOfWorkExecutionStrategy strategy,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        var rehearsed = false;
        BrokenRepeat? broken = null;
        AttemptOutcome<TResult> outcome;

        try
        {
            outcome = await strategy
                .ExecuteAsync(
                    attempt,
                    async (attempt, ct) =>
                    {
                        if (!rehearsed)
                        {
                            var rehearsal = new RehearsalPass<TResult>(logger, rollsBack: true);
                            var first = await attempt(rehearsal, ct).ConfigureAwait(false);

                            if (!rehearsal.RolledBack)
                            {
                                return first;
                            }

                            rehearsed = true;
                        }

                        broken = null;
                        var repeat = new RehearsalPass<TResult>(logger, rollsBack: false);

                        try
                        {
                            var second = await attempt(repeat, ct).ConfigureAwait(false);
                            broken = _FindBrokenRepeat(repeat.Unit, second, ct);

                            return second;
                        }
                        catch (Exception ex)
                        {
                            broken = _FindBrokenRepeat(repeat.Unit, ex, ct);

                            throw;
                        }
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            if (broken is not null)
            {
                LogRepeatFailed(logger, broken.Fault, broken.Ending);
            }
        }

        outcome.Error?.Throw();

        return outcome.Result;
    }

    private static BrokenRepeat? _FindBrokenRepeat<TResult>(
        IUnitOfWork? unitOfWork,
        AttemptOutcome<TResult> outcome,
        CancellationToken cancellationToken
    )
    {
        if (outcome.Error is not null)
        {
            return _FindBrokenRepeat(unitOfWork, outcome.Error.SourceException, cancellationToken);
        }

        if (!_FailedBeforeCommit(unitOfWork) || cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        return new BrokenRepeat(
            Fault: null,
            ResultOutcome.TryGetError(outcome.Result, out var error)
                ? $"it returned the error '{error.Code}'"
                : "it rolled its unit back"
        );
    }

    private static BrokenRepeat? _FindBrokenRepeat(
        IUnitOfWork? unitOfWork,
        Exception fault,
        CancellationToken cancellationToken
    )
    {
        return _FailedBeforeCommit(unitOfWork) && RehearsalFaults.BlamesTheRepeat(fault, cancellationToken)
            ? new BrokenRepeat(fault, "it threw")
            : null;
    }

    /// <summary>
    /// Whether the block failed the unit. A unit that never began says nothing about the block, and neither does a commit
    /// fault: the rehearsal commits nothing, so the first commit is the repeat's.
    /// </summary>
    private static bool _FailedBeforeCommit(IUnitOfWork? unitOfWork)
    {
        return unitOfWork?.Failure?.Reason is UnitOfWorkFailureReason.RolledBack or UnitOfWorkFailureReason.Abandoned;
    }

    /// <summary>How the pass after a rehearsal failed, when the block is to blame.</summary>
    private sealed record BrokenRepeat(Exception? Fault, string Ending);

    /// <summary>The block of one pass of a rehearsed call.</summary>
    private readonly struct RehearsedBlock<TBlock, TResult>(RehearsalPass<TResult> pass, TBlock block)
        : IUnitOfWorkBlock<TResult>
        where TBlock : struct, IUnitOfWorkBlock<TResult>
    {
        public Task<TResult> InvokeAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
        {
            return pass.RunAsync(unitOfWork, block, cancellationToken);
        }
    }

    /// <summary>One run of the block inside a rehearsed call, and the unit it ran on.</summary>
    private sealed class RehearsalPass<TResult>(ILogger logger, bool rollsBack)
    {
        /// <summary>The unit the block ran on; <see langword="null" /> when the begin failed.</summary>
        public IUnitOfWork? Unit { get; private set; }

        /// <summary>Whether the block succeeded and this pass rolled it back, so it runs again.</summary>
        public bool RolledBack { get; private set; }

        public async Task<TResult> RunAsync<TBlock>(
            IUnitOfWork unitOfWork,
            TBlock block,
            CancellationToken cancellationToken
        )
            where TBlock : struct, IUnitOfWorkBlock<TResult>
        {
            Unit = unitOfWork;

            var result = await block.InvokeAsync(unitOfWork, cancellationToken).ConfigureAwait(false);

            if (rollsBack && _CanRepeat(unitOfWork, result))
            {
                await ((UnitOfWorkHandle)unitOfWork).RollBackRehearsalAsync().ConfigureAwait(false);
                RolledBack = true;
            }

            return result;
        }

        private bool _CanRepeat(IUnitOfWork unitOfWork, TResult result)
        {
            if (
                unitOfWork is not UnitOfWorkHandle { State: UnitOfWorkState.Active, RollbackOnlyError: null }
                || ResultOutcome.TryGetError(result, out _)
            )
            {
                return false;
            }

            if (unitOfWork.IsRetryPrevented)
            {
                LogNotRehearsed(
                    logger,
                    unitOfWork.RetryPreventedReason ?? "IUnitOfWork.PreventRetry() was called without a reason"
                );

                return false;
            }

            return true;
        }
    }

    [LoggerMessage(
        EventId = 15,
        Level = LogLevel.Error,
        Message = "A RunAsync block succeeded in its rehearsal and failed when it ran again: {Ending}. In Development and Test the block runs twice, and the first run is rolled back. Production runs it once and would meet this failure on its first retry. Look for state the block changes outside its transaction, such as a captured variable or entity, a file, or another service, and set that state up inside the block. If the block must never run twice, call unit.PreventRetry(reason) inside it, which also stops production from retrying it. To turn the rehearsal off, set UnitOfWorkRehearsalOptions.Enabled to false."
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogRepeatFailed(ILogger logger, Exception? exception, string ending);

    [LoggerMessage(
        EventId = 16,
        Level = LogLevel.Debug,
        Message = "A RunAsync block ran once, without a rehearsal, because its retry was prevented. Reason: {Reason}"
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogNotRehearsed(ILogger logger, string reason);
}
