// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Runtime.ExceptionServices;
using Headless.Checks;
using Headless.Primitives;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Polly.Retry;

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// The one body behind every <c>RunAsync</c> helper, EF and raw ADO alike: join the unit already bound to the
/// resource unless the caller requires ownership, otherwise run an owned attempt inside the provider's
/// <see cref="IUnitOfWorkExecutionStrategy" />. The providers supply only the binding lookup, how their unit
/// begins, and the strategy; the replay and refusal policy lives here once, so the spellings cannot drift.
/// </summary>
/// <remarks>
/// <para>
/// A joined block runs inside the owner's unit, outside any strategy of its own, and neither commits nor rolls
/// back: a fault propagates to the owner's block, which is what unwinds (and, under a replaying owner, replays)
/// the unit, and a joined block that ends the unit itself is refused once it returns. A joined block that returns a
/// failed result marks the unit rollback-only, so the owner can no longer commit what the block wrote.
/// </para>
/// <para>
/// An owned block that returns a failed result is rolled back like one that threw, but the result is the caller's
/// answer: it is returned, and the strategy never sees a fault to replay. An owned block that returns a success on a
/// unit marked rollback-only gets the <see cref="UnitOfWorkRollbackOnlyException" /> its
/// <see cref="IUnitOfWork.CompleteAsync" /> throws, after the rollback and outside the strategy.
/// </para>
/// <para>
/// An owned attempt that faults before its commit starts is rolled back first, so a replay never meets a
/// still-open transaction, and the ORIGINAL fault reaches the strategy, which may replay the whole block with a
/// fresh unit. The rollback is explicit on every provider, so <c>OnFailed</c> receives
/// <see cref="UnitOfWorkFailureReason.RolledBack" /> whatever spelling ran the block. A fault that must not
/// replay never reaches the strategy: once the commit has started (the transaction may already be durable),
/// after <see cref="IUnitOfWork.PreventRetry()" />, after a command of the block ran past its timeout (PostgreSQL's
/// driver calls that transient, but a replay would only repeat the slow command), or after the block ended the unit by
/// its own hand (its committed work must not be applied twice), the fault is captured and rethrown after the strategy
/// returns. A
/// drain fault after a durable commit — <see cref="IUnitOfWork.CompleteAsync" /> throwing while the unit is
/// already <see cref="UnitOfWorkState.Completed" /> — is logged and the block's result is returned: surfacing it
/// would invite a retry that double-applies a committed transaction, and the enlisted durable rows are
/// relay-recoverable. A rollback fault is logged and never replaces the attempt's own fault.
/// </para>
/// </remarks>
internal static partial class UnitOfWorkRunner
{
    public const string JoinedBlockEndedUnitMessage =
        "A block that joined a unit of work through RunAsync completed, rolled back, or disposed it. The owner of the unit decides its outcome: return normally to keep it open, or throw to fault it. If the joined code must decide the outcome itself, hand it the unit's owner instead of the unit.";

    public const string OwnedBlockEndedUnitMessage =
        "The RunAsync block ended its unit without completing or rolling it back successfully. To discard the work and return a result, await unit.RollbackAsync() before returning.";

    public const string CommandTimeoutMessage =
        "A database command inside the block ran past its timeout, and a replay would hold the caller for the whole timeout again. Raise the command's timeout or make it faster.";

    /// <summary>
    /// The factory's logger keeps runner faults in the unit-of-work category; a foreign factory implementation
    /// has no logger to share, so the runner stays silent rather than guessing a category.
    /// </summary>
    public static ILogger LoggerFor(IUnitOfWorkFactory factory)
    {
        return factory is UnitOfWorkFactory owned ? owned.Logger : NullLogger.Instance;
    }

    /// <summary>
    /// Runs a joined block on the owner's handle. Refuses an inactive unit or finished transaction before the
    /// block runs, and checks afterward that the block left the unit active.
    /// </summary>
    private static async Task<TResult> _RunJoinedAsync<TBlock, TResult>(
        IUnitOfWork joined,
        TBlock block,
        IsolationLevel isolation,
        bool hasReplayPolicy,
        CancellationToken cancellationToken
    )
        where TBlock : struct, IUnitOfWorkBlock<TResult>
    {
        var state = joined.State;

        if (state != UnitOfWorkState.Active)
        {
            throw new InvalidOperationException($"The unit of work is {state}. RunAsync needs an active unit to join.");
        }

        if (joined.Resource is IRelationalUnitOfWorkResource { IsTransactionCompleted: true })
        {
            throw new InvalidOperationException(
                "The unit of work's transaction already completed. Finish the existing unit before starting new work."
            );
        }

        _ThrowIfJoinCannotHonor(joined, isolation, hasReplayPolicy);

        var result = await block.InvokeAsync(joined, cancellationToken).ConfigureAwait(false);

        if (joined.State != UnitOfWorkState.Active)
        {
            throw new InvalidOperationException(JoinedBlockEndedUnitMessage);
        }

        if (ResultOutcome.TryGetError(result, out var error))
        {
            joined.MarkRollbackOnly(error);
        }

        return result;
    }

    /// <summary>
    /// Joins the unit <paramref name="source" /> finds when it finds one; otherwise runs the owned block inside
    /// <paramref name="strategy" /> under the replay and refusal policy described on the type.
    /// </summary>
    /// <param name="source">The provider's binding lookup, and how it begins a unit for one attempt.</param>
    /// <param name="block">The caller's block.</param>
    /// <param name="scopeOption">Whether the block may join an existing unit.</param>
    /// <param name="isolation">
    /// The isolation level the call asked for. A unit this call begins uses it; a joined unit must already run at
    /// it or at a stronger level, or the call is refused before the block runs.
    /// </param>
    /// <param name="hasReplayPolicy">
    /// Whether the call passed its own replay policy. A joined block cannot replay on its own, so a joined call that
    /// passed one is refused before the block runs.
    /// </param>
    /// <param name="strategy">The provider's replay loop; <see cref="NoReplayUnitOfWorkExecutionStrategy" /> runs once.</param>
    /// <param name="rehearse">
    /// Whether an owned block runs twice, first rolled back and then committed. False for a block that production never
    /// replays; see <see cref="Rehearses" /> for the host's own answer.
    /// </param>
    /// <param name="logger">Receives rollback and post-commit drain faults.</param>
    /// <param name="cancellationToken">Forwarded to the strategy, which hands it to each attempt.</param>
    public static async Task<TResult> RunAsync<TSource, TBlock, TResult>(
        TSource source,
        TBlock block,
        UnitOfWorkScopeOption scopeOption,
        IsolationLevel isolation,
        bool hasReplayPolicy,
        IUnitOfWorkExecutionStrategy strategy,
        bool rehearse,
        ILogger logger,
        CancellationToken cancellationToken
    )
        where TSource : struct, IUnitOfWorkSource
        where TBlock : struct, IUnitOfWorkBlock<TResult>
    {
        Argument.IsInEnum(scopeOption);

        if (await source.FindJoinedAsync(scopeOption).ConfigureAwait(false) is { } joined)
        {
            if (scopeOption == UnitOfWorkScopeOption.RejectAmbient)
            {
                const string message =
                    "RunAsync with RejectAmbient requires its own transaction, but this resource already carries an active unit of work. Use a separate connection or allow the block to join with JoinIfActive.";

                joined.PreventRetry(message);
                throw new InvalidOperationException(message);
            }

            return await _RunJoinedAsync<TBlock, TResult>(joined, block, isolation, hasReplayPolicy, cancellationToken)
                .ConfigureAwait(false);
        }

        if (rehearse)
        {
            return await _RehearseAsync<TSource, TBlock, TResult>(source, block, strategy, logger, cancellationToken)
                .ConfigureAwait(false);
        }

        var outcome = await strategy
            .ExecuteAsync(
                (Source: source, Block: block, Strategy: strategy, Logger: logger),
                static (call, ct) =>
                    _RunAttemptAsync<TSource, TBlock, TResult>(call.Source, call.Block, call.Strategy, call.Logger, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        outcome.Error?.Throw();

        return outcome.Result;
    }

    // A method of its own, so a production call does not allocate the closure this lambda needs.
    private static Task<TResult> _RehearseAsync<TSource, TBlock, TResult>(
        TSource source,
        TBlock block,
        IUnitOfWorkExecutionStrategy strategy,
        ILogger logger,
        CancellationToken cancellationToken
    )
        where TSource : struct, IUnitOfWorkSource
        where TBlock : struct, IUnitOfWorkBlock<TResult>
    {
        return _RunRehearsedAsync<TResult>(
            (pass, ct) =>
                _RunAttemptAsync<TSource, RehearsedBlock<TBlock, TResult>, TResult>(
                    source,
                    new RehearsedBlock<TBlock, TResult>(pass, block),
                    strategy,
                    logger,
                    ct
                ),
            strategy,
            logger,
            cancellationToken
        );
    }

    /// <summary>
    /// Runs the owned block with a connection of its own per attempt: each attempt opens a connection, begins a
    /// unit on it, runs the block with both, completes, and disposes the connection once the attempt's unit is
    /// unwound. A replay therefore never reuses a connection a failed attempt left behind, and nothing can join
    /// the attempt's unit from outside because the caller never holds its connection.
    /// </summary>
    /// <param name="factory">The factory whose host default applies when <paramref name="retry" /> is <see langword="null" />.</param>
    /// <param name="openConnection">Returns a new, open connection the attempt owns.</param>
    /// <param name="begin">Begins an owned unit on the attempt's connection and binds it there.</param>
    /// <param name="operation">The caller's block.</param>
    /// <param name="retry">The call's replay policy, overriding the host default.</param>
    /// <param name="cancellationToken">Forwarded to the strategy, which hands it to each attempt.</param>
    public static async Task<TResult> RunPerAttemptConnectionAsync<TConnection, TResult>(
        IUnitOfWorkFactory factory,
        Func<CancellationToken, ValueTask<TConnection>> openConnection,
        Func<TConnection, CancellationToken, ValueTask<IUnitOfWork>> begin,
        Func<IUnitOfWork, TConnection, CancellationToken, Task<TResult>> operation,
        RetryStrategyOptions? retry,
        CancellationToken cancellationToken
    )
        where TConnection : class, IAsyncDisposable
    {
        var strategy =
            retry is not null ? ResiliencePipelineUnitOfWorkExecutionStrategy.Create(retry)
            : factory is UnitOfWorkFactory owned ? owned.DefaultReplayStrategy
            : NoReplayUnitOfWorkExecutionStrategy.Instance;
        var logger = LoggerFor(factory);
        var attempt = new OwnConnectionAttempt<TConnection, TResult>(
            openConnection,
            begin,
            operation,
            strategy,
            logger
        );

        if (Rehearses(factory))
        {
            return await _RunRehearsedAsync<TResult>(attempt.RehearseAsync, strategy, logger, cancellationToken)
                .ConfigureAwait(false);
        }

        var outcome = await strategy
            .ExecuteAsync(attempt, static (attempt, ct) => attempt.RunAsync(ct), cancellationToken)
            .ConfigureAwait(false);

        outcome.Error?.Throw();

        return outcome.Result;
    }

    /// <summary>Runs each attempt on a connection of its own.</summary>
    private readonly struct OwnConnectionAttempt<TConnection, TResult>(
        Func<CancellationToken, ValueTask<TConnection>> openConnection,
        Func<TConnection, CancellationToken, ValueTask<IUnitOfWork>> begin,
        Func<IUnitOfWork, TConnection, CancellationToken, Task<TResult>> operation,
        IUnitOfWorkExecutionStrategy strategy,
        ILogger logger
    )
        where TConnection : class, IAsyncDisposable
    {
        public Task<AttemptOutcome<TResult>> RunAsync(CancellationToken cancellationToken)
        {
            return _RunAsync(pass: null, cancellationToken);
        }

        public Task<AttemptOutcome<TResult>> RehearseAsync(
            RehearsalPass<TResult> pass,
            CancellationToken cancellationToken
        )
        {
            return _RunAsync(pass, cancellationToken);
        }

        private async Task<AttemptOutcome<TResult>> _RunAsync(
            RehearsalPass<TResult>? pass,
            CancellationToken cancellationToken
        )
        {
            var connection = await openConnection(cancellationToken).ConfigureAwait(false);

            try
            {
                var source = new AttemptConnectionSource<TConnection>(connection, begin);
                var block = new AttemptConnectionBlock<TConnection, TResult>(connection, operation);

                return pass is null
                    ? await _RunAttemptAsync<
                        AttemptConnectionSource<TConnection>,
                        AttemptConnectionBlock<TConnection, TResult>,
                        TResult
                    >(source, block, strategy, logger, cancellationToken)
                        .ConfigureAwait(false)
                    : await _RunAttemptAsync<
                        AttemptConnectionSource<TConnection>,
                        RehearsedBlock<AttemptConnectionBlock<TConnection, TResult>, TResult>,
                        TResult
                    >(source, new(pass, block), strategy, logger, cancellationToken)
                        .ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    // Cleanup cannot replace the attempt's outcome or reach the policy after commit.
                    LogAttemptConnectionDisposalFaulted(logger, exception);
                }
            }
        }
    }

    /// <summary>Begins on the attempt's own connection, which nothing else holds, so there is never a unit to join.</summary>
    private readonly struct AttemptConnectionSource<TConnection>(
        TConnection connection,
        Func<TConnection, CancellationToken, ValueTask<IUnitOfWork>> begin
    ) : IUnitOfWorkSource
    {
        public ValueTask<IUnitOfWork?> FindJoinedAsync(UnitOfWorkScopeOption scopeOption)
        {
            return ValueTask.FromResult<IUnitOfWork?>(null);
        }

        public ValueTask<IUnitOfWork> BeginAsync(CancellationToken cancellationToken)
        {
            return begin(connection, cancellationToken);
        }
    }

    private readonly struct AttemptConnectionBlock<TConnection, TResult>(
        TConnection connection,
        Func<IUnitOfWork, TConnection, CancellationToken, Task<TResult>> operation
    ) : IUnitOfWorkBlock<TResult>
    {
        public Task<TResult> InvokeAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
        {
            return operation(unitOfWork, connection, cancellationToken);
        }
    }

    private static async Task<AttemptOutcome<TResult>> _RunAttemptAsync<TSource, TBlock, TResult>(
        TSource source,
        TBlock block,
        IUnitOfWorkExecutionStrategy strategy,
        ILogger logger,
        CancellationToken cancellationToken
    )
        where TSource : struct, IUnitOfWorkSource
        where TBlock : struct, IUnitOfWorkBlock<TResult>
    {
        IUnitOfWork? unitOfWork = null;
        var commitStarted = false;

        try
        {
            unitOfWork = await source.BeginAsync(cancellationToken).ConfigureAwait(false);

            var result = await block.InvokeAsync(unitOfWork, cancellationToken).ConfigureAwait(false);

            if (unitOfWork.State != UnitOfWorkState.Active)
            {
                return _EndedByBlock(unitOfWork, result, logger);
            }

            if (ResultOutcome.TryGetError(result, out _))
            {
                // Returned, never thrown, so the strategy has no fault to replay: the block already gave its answer.
                await _RollBackQuietlyAsync(unitOfWork, logger).ConfigureAwait(false);

                return new AttemptOutcome<TResult>(result, Error: null);
            }

            commitStarted = true;

            try
            {
                await unitOfWork.CompleteAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (unitOfWork.State == UnitOfWorkState.Completed)
            {
                // The transaction is ALREADY durably committed; only the drain faulted. The drain is the dispatch
                // accelerator, so log and return the committed result instead of surfacing a phantom failure.
                LogPostCommitDrainFaulted(logger, ex);
            }

            return new AttemptOutcome<TResult>(result, Error: null);
        }
        catch (Exception ex)
        {
            // Read before the rollback below makes the unit terminal: a block that ended its own unit and then
            // threw may have committed, and a replay would apply that work twice. A rehearsal rollback never commits,
            // so a transient rollback fault on an uncommitted rehearsal pass remains replayable.
            var endedByBlock =
                !commitStarted
                && unitOfWork is { State: not UnitOfWorkState.Active }
                && unitOfWork.Failure?.Reason is not UnitOfWorkFailureReason.Rehearsed;

            if (
                !commitStarted
                && unitOfWork is { State: UnitOfWorkState.Active }
                && CommandTimeoutFaults.IsDriverTimeout(ex)
            )
            {
                // The unit had begun, so this is a command of the block and not a connection that failed to open.
                unitOfWork.PreventRetry(CommandTimeoutMessage);
            }

            if (unitOfWork is not null)
            {
                // A no-op on a terminal unit (a commit fault, or a unit the block ended). Before the commit, the
                // rollback must finish before the strategy replays, or the replay's begin meets a still-open
                // transaction on the same resource.
                await _RollBackQuietlyAsync(unitOfWork, logger).ConfigureAwait(false);
            }

            // Once the commit has started (it may have committed before the fault), the block ended the unit, a command
            // ran past its timeout, or the block marked itself non-replayable, the fault must NOT reach the strategy's
            // replay loop: capture it and rethrow it after the strategy returns.
            if (commitStarted || endedByBlock)
            {
                return new AttemptOutcome<TResult>(default!, ExceptionDispatchInfo.Capture(ex));
            }

            if (unitOfWork?.IsRetryPrevented == true)
            {
                // The one refusal a developer can remove: say so when the strategy would have replayed this fault,
                // because otherwise a lost replay shows up only as a transient fault reaching the caller.
                var wouldReplay = false;

                try
                {
                    wouldReplay = await strategy.WouldReplayAsync(ex, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception probeException)
                {
                    // A diagnostic probe fault must never mask the attempt's exception or re-enter replay.
                    LogReplayProbeFaulted(logger, probeException);
                }

                if (wouldReplay)
                {
                    LogReplayWithheld(
                        logger,
                        ex,
                        unitOfWork.RetryPreventedReason ?? "IUnitOfWork.PreventRetry() was called without a reason"
                    );
                }

                return new AttemptOutcome<TResult>(default!, ExceptionDispatchInfo.Capture(ex));
            }

            throw;
        }
    }

    /// <summary>
    /// The block returned normally after ending its own unit. A unit it completed holds durable work, so the
    /// result is returned and the misuse is logged rather than thrown: an exception here would invite a retry of
    /// committed work. Explicit rollback is a normal business outcome, and so is a rehearsal's. Abandonment and commit
    /// failures cannot produce a result, even if the block caught the failure.
    /// </summary>
    private static AttemptOutcome<TResult> _EndedByBlock<TResult>(
        IUnitOfWork unitOfWork,
        TResult result,
        ILogger logger
    )
    {
        if (unitOfWork.State == UnitOfWorkState.Completed)
        {
            LogBlockCompletedOwnUnit(logger);

            return new AttemptOutcome<TResult>(result, Error: null);
        }

        if (
            unitOfWork.Failure is { Reason: UnitOfWorkFailureReason.RolledBack or UnitOfWorkFailureReason.Rehearsed }
            && unitOfWork is not UnitOfWorkHandle { RollbackCompleted: false }
        )
        {
            return new AttemptOutcome<TResult>(result, Error: null);
        }

        return new AttemptOutcome<TResult>(
            default!,
            ExceptionDispatchInfo.Capture(new InvalidOperationException(OwnedBlockEndedUnitMessage))
        );
    }

    private static async ValueTask _RollBackQuietlyAsync(IUnitOfWork unitOfWork, ILogger logger)
    {
        // The attempt's own fault, or the failed result it returned, is the caller's outcome; a rollback fault must not
        // mask it, but it is still a real secondary failure, so it is logged rather than dropped.
        try
        {
            await unitOfWork.RollbackAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogRollbackFaulted(logger, ex);
        }
    }

    /// <summary>
    /// Whether <paramref name="joined" /> can honor a joined call's requested <paramref name="isolation" /> and
    /// <paramref name="hasReplayPolicy" /> without throwing from <see cref="_ThrowIfJoinCannotHonor" />.
    /// </summary>
    internal static bool CanHonorJoin(IUnitOfWork joined, IsolationLevel isolation, bool hasReplayPolicy)
    {
        if (hasReplayPolicy)
        {
            return false;
        }

        if (_IsAlwaysMet(isolation) || joined.Resource is not IRelationalUnitOfWorkResource relational)
        {
            return true;
        }

        return IsolationSatisfies(isolation, relational.Transaction.IsolationLevel);
    }

    /// <summary>
    /// Refuses a join that would silently drop what the call asked for: a joined block runs at its owner's isolation
    /// level and replays only with its owner, so a stronger isolation level or a replay policy of its own cannot
    /// apply. The unit is marked non-replayable first, because a replay of the owner's block reaches the same join.
    /// </summary>
    private static void _ThrowIfJoinCannotHonor(IUnitOfWork joined, IsolationLevel isolation, bool hasReplayPolicy)
    {
        if (hasReplayPolicy)
        {
            const string message =
                "RunAsync was passed a retry policy, but the block joins a live unit of work, and a joined block cannot replay on its own: its owner decides any replay. Pass the retry policy to the RunAsync that owns the unit, or run this block where no unit is live yet (db.UnitOfWork() is null).";

            joined.PreventRetry(message);

            throw new InvalidOperationException(message);
        }

        // Read the owner's level only for a request above the floor every default overload asks for, so a plain join
        // never touches the transaction object.
        if (_IsAlwaysMet(isolation) || joined.Resource is not IRelationalUnitOfWorkResource relational)
        {
            return;
        }

        var ownerIsolation = relational.Transaction.IsolationLevel;

        if (IsolationSatisfies(isolation, ownerIsolation))
        {
            return;
        }

        var isolationMessage =
            $"RunAsync asked for {isolation} isolation, but the block joins a live unit of work whose transaction runs at {ownerIsolation}, and a joined block runs at its owner's level. Begin the owning unit at {isolation} or a stronger level, or run this block where no unit is live yet (db.UnitOfWork() or connection.UnitOfWork() is null).";

        joined.PreventRetry(isolationMessage);

        throw new InvalidOperationException(isolationMessage);
    }

    private static bool _IsAlwaysMet(IsolationLevel requested)
    {
        return requested
            is IsolationLevel.Unspecified
                or IsolationLevel.Chaos
                or IsolationLevel.ReadUncommitted
                or IsolationLevel.ReadCommitted;
    }

    /// <summary>
    /// Whether a transaction at <paramref name="owner" /> gives a block that asked for <paramref name="requested" />
    /// at least the guarantees it asked for. A request at <see cref="IsolationLevel.ReadCommitted" /> or below is
    /// always met, because every <c>RunAsync</c> overload without an isolation argument asks for it. An owner level
    /// the provider does not report (<see cref="IsolationLevel.Unspecified" />) is not refused, because nothing
    /// shows it is weaker. <see cref="IsolationLevel.Serializable" /> meets every request; otherwise the levels must
    /// match, because <see cref="IsolationLevel.RepeatableRead" /> and <see cref="IsolationLevel.Snapshot" /> each
    /// allow an anomaly the other prevents.
    /// </summary>
    internal static bool IsolationSatisfies(IsolationLevel requested, IsolationLevel owner)
    {
        return _IsAlwaysMet(requested)
            || owner is IsolationLevel.Unspecified or IsolationLevel.Serializable
            || owner == requested;
    }

    private readonly record struct AttemptOutcome<TResult>(TResult Result, ExceptionDispatchInfo? Error);

    [LoggerMessage(
        EventId = 10,
        Level = LogLevel.Warning,
        Message = "Rolling back a unit of work faulted after its operation failed; the enlisted work is discarded and the operation's own exception or failed result reaches the caller."
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogRollbackFaulted(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 11,
        Level = LogLevel.Error,
        Message = "Post-commit drain faulted: an OnCompleted callback or a unit-state disposal threw after the unit completed. The unit's outcome stands, and the relay recovers any enlisted rows it committed."
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogPostCommitDrainFaulted(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 12,
        Level = LogLevel.Warning,
        Message = "A RunAsync block completed its own unit of work before returning; RunAsync completes the unit when the block returns, so the block's own CompleteAsync is redundant and its result is returned as committed."
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogBlockCompletedOwnUnit(ILogger logger);

    [LoggerMessage(
        EventId = 13,
        Level = LogLevel.Error,
        Message = "Disposing a unit-of-work attempt's connection faulted. The attempt's original outcome is preserved."
    )]
    // ReSharper disable once InconsistentNaming
    internal static partial void LogAttemptConnectionDisposalFaulted(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 14,
        Level = LogLevel.Warning,
        Message = "A RunAsync block faulted with a fault its retry strategy replays, but the unit of work's replay was prevented, so the fault reaches the caller instead. Reason: {Reason}"
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogReplayWithheld(ILogger logger, Exception exception, string reason);

    [LoggerMessage(
        EventId = 17,
        Level = LogLevel.Warning,
        Message = "Checking whether the retry strategy would have replayed a prevented unit-of-work fault failed; the original fault is preserved."
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogReplayProbeFaulted(ILogger logger, Exception exception);
}
