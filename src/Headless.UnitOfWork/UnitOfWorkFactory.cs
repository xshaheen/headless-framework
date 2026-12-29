// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Runtime.ExceptionServices;
using Headless.Checks;
using Headless.UnitOfWork.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.UnitOfWork;

/// <summary>
/// The singleton unit-of-work factory: opens independent units and drives each one's commit, rollback, and
/// drain when its handle asks. Holds nothing about the units it opened — no slot, no current unit, no frames —
/// so it is safe to share across scopes and threads. Created by DI through <c>AddUnitOfWork()</c>; tests
/// construct it directly.
/// </summary>
/// <param name="logger">Logger for the forgotten-completion warning and background drain faults.</param>
/// <param name="services">
/// The root provider, which <see cref="IUnitOfWork.GetFeature{TFeature}" /> resolves features from;
/// <see langword="null" /> outside DI, where no feature resolves.
/// </param>
/// <param name="featureLifetimes">
/// The registration lifetimes <c>AddUnitOfWork()</c> captured, which refuse a non-singleton feature before it
/// resolves; <see langword="null" /> for a factory constructed by hand, which then trusts the provider.
/// </param>
/// <param name="retryOptions">
/// The host's default replay policy for the per-attempt-connection <c>RunAsync</c> overloads;
/// <see langword="null" /> disables replay unless a call passes its own.
/// </param>
/// <param name="rehearses">
/// Whether the host runs every repeatable block twice, first rolled back and then committed; see
/// <see cref="UnitOfWorkRehearsalOptions" />.
/// </param>
internal sealed partial class UnitOfWorkFactory(
    ILogger<UnitOfWorkFactory>? logger = null,
    IServiceProvider? services = null,
    UnitOfWorkFeatureLifetimes? featureLifetimes = null,
    UnitOfWorkRetryOptions? retryOptions = null,
    bool rehearses = false
) : IUnitOfWorkFactory
{
    // Built on first use rather than in the constructor, so an invalid strategy fails the first replaying
    // RunAsync with Polly's validation message instead of failing every resolve of the factory.
    private readonly Lazy<IUnitOfWorkExecutionStrategy> _defaultReplayStrategy = new(() =>
        retryOptions?.RetryStrategy is { } retryStrategy
            ? ResiliencePipelineUnitOfWorkExecutionStrategy.Create(retryStrategy)
            : NoReplayUnitOfWorkExecutionStrategy.Instance
    );

    /// <summary>The factory's logger, shared with the provider runners so post-commit drain faults land in one category.</summary>
    internal ILogger Logger { get; } = logger ?? NullLogger<UnitOfWorkFactory>.Instance;

    /// <summary>Whether repeatable blocks and transactional-inbox consumers run twice on this host.</summary>
    internal bool Rehearses { get; } = rehearses;

    /// <summary>The host's replay strategy for a per-attempt-connection <c>RunAsync</c> that passes none of its own.</summary>
    internal IUnitOfWorkExecutionStrategy DefaultReplayStrategy => _defaultReplayStrategy.Value;

    /// <inheritdoc />
    public Task RunAsync(
        Func<IUnitOfWork, CancellationToken, Task> operation,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(operation);

        return _RunAsync<VoidBlock, bool>(new VoidBlock(operation), cancellationToken);
    }

    /// <inheritdoc />
    public Task<TResult> RunAsync<TResult>(
        Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(operation);

        return _RunAsync<ResultBlock<TResult>, TResult>(new ResultBlock<TResult>(operation), cancellationToken);
    }

    private Task<TResult> _RunAsync<TBlock, TResult>(TBlock block, CancellationToken cancellationToken)
        where TBlock : struct, IUnitOfWorkBlock<TResult>
    {
        return UnitOfWorkRunner.RunAsync<NoResourceSource, TBlock, TResult>(
            new NoResourceSource(this),
            block,
            UnitOfWorkScopeOption.JoinIfActive,
            IsolationLevel.ReadCommitted,
            hasReplayPolicy: false,
            NoReplayUnitOfWorkExecutionStrategy.Instance,
            // Production never replays it, and without a transaction a first pass could not be undone.
            rehearse: false,
            Logger,
            cancellationToken
        );
    }

    private readonly struct NoResourceSource(UnitOfWorkFactory factory) : IUnitOfWorkSource
    {
        // No resource carries a binding a second call could find, so the unit is always this call's own.
        public ValueTask<IUnitOfWork?> FindJoinedAsync(UnitOfWorkScopeOption scopeOption)
        {
            return ValueTask.FromResult<IUnitOfWork?>(null);
        }

        public ValueTask<IUnitOfWork> BeginAsync(CancellationToken cancellationToken)
        {
            return factory.BeginAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Opens a resource-less unit the caller ends by hand. Framework code and tests that hold a unit open across
    /// calls use it; applications run a block through <c>RunAsync</c>.
    /// </summary>
#pragma warning disable IDE0060 // The begin of every database takes a token; this one has nothing to cancel.
    internal ValueTask<IUnitOfWork> BeginAsync(CancellationToken cancellationToken = default)
#pragma warning restore IDE0060
    {
#pragma warning disable CA2000 // The handle is the value being handed out; the caller completes or disposes it.
        return ValueTask.FromResult<IUnitOfWork>(_Open(resource: null));
#pragma warning restore CA2000
    }

    /// <inheritdoc />
    public IUnitOfWork Enlist(IUnitOfWorkResource resource)
    {
        Argument.IsNotNull(resource);

        return _Open(resource);
    }

    private UnitOfWorkHandle _Open(IUnitOfWorkResource? resource) =>
        new(new Internal.UnitOfWork(resource, Logger), this);

    /// <summary>
    /// Resolves the feature <typeparamref name="TFeature" /> from the host's root provider. A plain service
    /// lookup: nothing is created or cached per unit, so every handle sees the same instance, and a factory
    /// constructed outside DI resolves nothing. A feature is therefore a singleton by contract, and a scoped or
    /// transient registration is refused here from its recorded lifetime — before the lookup, and whether or
    /// not the host validates scopes — instead of silently resolving from the root.
    /// </summary>
    /// <exception cref="InvalidOperationException">The feature is registered as scoped or transient.</exception>
    internal TFeature? GetFeature<TFeature>()
        where TFeature : class, IUnitOfWorkFeature
    {
        if (services is null)
        {
            return null;
        }

        featureLifetimes?.ThrowIfNotSingleton(typeof(TFeature));

        return services.GetService(typeof(TFeature)) as TFeature;
    }

    /// <summary>
    /// Completes a unit: claim, commit (owned), drain. A unit marked rollback-only is rolled back instead (owned),
    /// drained as failed, and reported with <see cref="UnitOfWorkRollbackOnlyException" />.
    /// </summary>
    internal async ValueTask CompleteAsync(Internal.UnitOfWork unit, CancellationToken cancellationToken)
    {
        if (!unit.TryClaimCompletion(out var claim))
        {
            _ThrowForCompletingOrTerminalUnit(unit);
        }

        // The mark takes the lock the claim just took, so none can arrive after this read.
        if (unit.RollbackOnlyError is { } joinedError)
        {
            var rollbackOnly = new UnitOfWorkRollbackOnlyException(joinedError);
            var failure = new UnitOfWorkFailure(UnitOfWorkFailureReason.RolledBack, rollbackOnly);

            if (unit.Resource is { IsOwned: true } marked)
            {
                await _RollbackUncommittedAsync(marked).ConfigureAwait(false);
            }

            _ReleaseBeforeDrain(unit.Resource);
            unit.PublishCompletionOutcome(failure);
            await _DrainFailedQuietlyAsync(claim, failure).ConfigureAwait(false);

            throw rollbackOnly;
        }

        if (unit.Resource is { IsOwned: true } resource)
        {
            var commitStarted = false;
            var cancelledBeforeCommit = false;

            try
            {
                if (resource is IUnitOfWorkCommitPreparation preparation)
                {
                    await preparation.PrepareCommitAsync(cancellationToken).ConfigureAwait(false);
                }

                cancelledBeforeCommit = cancellationToken.IsCancellationRequested;
                commitStarted = true;
                await resource.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // A commit that may have reached the database is reported as in-doubt, with its own exception type,
                // because a caller that treats it as a certain rollback and retries can apply the operation twice.
                var cancelledDuringCommit = !cancelledBeforeCommit && cancellationToken.IsCancellationRequested;
                var inDoubt = commitStarted
                    ? InDoubtCommitFaults.Classify(ex, cancelledBeforeCommit, cancelledDuringCommit)
                    : null;
                var failure = inDoubt is null
                    ? new UnitOfWorkFailure(UnitOfWorkFailureReason.Faulted, ex)
                    : new UnitOfWorkFailure(UnitOfWorkFailureReason.InDoubt, inDoubt);

                if (inDoubt is not null)
                {
                    LogCommitInDoubt(Logger, ex);
                }

                // The owned transaction is still open when the commit never reached the database (an interceptor
                // or a network fault before the commit) and would otherwise hold its locks until the connection
                // dies; roll it back best-effort. A resource whose commit did land reports the transaction as
                // finished and treats this as a dispose.
                await _RollbackUncommittedAsync(resource).ConfigureAwait(false);
                _ReleaseBeforeDrain(resource);
                unit.PublishCompletionOutcome(failure);
                await _DrainFailedQuietlyAsync(claim, failure).ConfigureAwait(false);

                if (inDoubt is not null && !ReferenceEquals(inDoubt, ex))
                {
                    throw inDoubt;
                }

                ExceptionDispatchInfo.Capture(ex).Throw();
            }

            if (resource is IUnitOfWorkCommitCleanup cleanup)
            {
                try
                {
                    await cleanup.ReleaseAfterCommitAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogCommitCleanupFaulted(Logger, ex);
                }
            }
        }

        _ReleaseBeforeDrain(unit.Resource);
        unit.PublishCompletionOutcome(failure: null);
        await Internal.UnitOfWork.DrainCompletedAsync(claim).ConfigureAwait(false);
    }

    private async ValueTask _RollbackUncommittedAsync(IUnitOfWorkResource resource)
    {
        try
        {
            await resource.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Why the unit did not commit is the caller's outcome; a rollback fault on top of it is logged, never masks it.
            LogUncommittedRollbackFaulted(Logger, ex);
        }
    }

    /// <summary>
    /// Records that the caller's own commit of an observed unit's transaction faulted: claim Failed(InDoubt) or
    /// Failed(Faulted) as <see cref="CompleteAsync"/> classifies an owned commit, then drain. Returns the exception
    /// the caller throws: a <see cref="UnitOfWorkInDoubtException"/> wrapping <paramref name="commitFault"/> when the
    /// commit may have reached the database, otherwise <paramref name="commitFault"/> itself.
    /// </summary>
    internal async ValueTask<Exception> FailObservedCommitAsync(
        Internal.UnitOfWork unit,
        Exception commitFault,
        bool cancelledBeforeCommit,
        bool cancelledDuringCommit = false
    )
    {
        var inDoubt = InDoubtCommitFaults.Classify(commitFault, cancelledBeforeCommit, cancelledDuringCommit);
        var failure = inDoubt is null
            ? new UnitOfWorkFailure(UnitOfWorkFailureReason.Faulted, commitFault)
            : new UnitOfWorkFailure(UnitOfWorkFailureReason.InDoubt, inDoubt);

        if (inDoubt is not null)
        {
            LogCommitInDoubt(Logger, commitFault);
        }

        // A unit already terminal keeps its outcome; the caller still learns the commit's own classification.
        if (unit.TryClaimFailed(failure, out var claim))
        {
            _ReleaseBeforeDrain(unit.Resource);
            await _DrainFailedQuietlyAsync(claim, failure).ConfigureAwait(false);
        }

        return inDoubt ?? commitFault;
    }

    /// <summary>
    /// Rolls a unit back explicitly: claim Failed(<paramref name="reason" />), roll the owned resource back, drain.
    /// For <see cref="UnitOfWorkFailureReason.Rehearsed" /> a drain fault is logged instead of thrown: the rows are gone,
    /// so the block can run again, and production, which only commits, would log the same fault.
    /// </summary>
    internal async ValueTask<bool> RollbackAsync(Internal.UnitOfWork unit, UnitOfWorkFailureReason reason)
    {
        var failure = new UnitOfWorkFailure(reason);

        if (!unit.TryClaimFailed(failure, out var claim))
        {
            return false; // Another lifecycle call already claimed the unit.
        }

        await _RollBackAndDrainAsync(
                unit,
                claim,
                failure,
                propagateRollbackFault: true,
                propagateDrainFault: reason is not UnitOfWorkFailureReason.Rehearsed
            )
            .ConfigureAwait(false);

        return true;
    }

    /// <summary>
    /// Disposes a handle without a completion verb: the claim is synchronous, and the rollback and the drain finish
    /// before the dispose returns, because the caller usually reuses the same context or connection right after it.
    /// They run on the thread pool, so a captured SynchronizationContext cannot deadlock the blocking wait.
    /// </summary>
    internal void Dispose(Internal.UnitOfWork unit)
    {
        var failure = new UnitOfWorkFailure(UnitOfWorkFailureReason.Abandoned);

        if (!unit.TryClaimFailed(failure, out var claim))
        {
            return; // A dispose after CompleteAsync or RollbackAsync is a no-op.
        }

        _WarnForgottenCompletion(unit.Resource);

        // Faults are logged inside, as for DisposeAsync, so the blocking wait never throws.
        Task.Run(() => _RollBackAndDrainAsync(unit, claim, failure).AsTask()).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Disposes a handle asynchronously without a completion verb. Faults are logged, never thrown: an
    /// <c>await using</c> usually disposes while the caller unwinds its own exception, which a dispose fault
    /// would silently replace.
    /// </summary>
    internal async ValueTask DisposeAsync(Internal.UnitOfWork unit)
    {
        var failure = new UnitOfWorkFailure(UnitOfWorkFailureReason.Abandoned);

        if (!unit.TryClaimFailed(failure, out var claim))
        {
            return;
        }

        _WarnForgottenCompletion(unit.Resource);
        await _RollBackAndDrainAsync(unit, claim, failure).ConfigureAwait(false);
    }

    /// <summary>
    /// The failure path shared by rollback and dispose: roll the owned resource back, then drain. The drain
    /// always runs — a rollback fault must not skip the <c>OnFailed</c> callbacks or the unit-state disposal the
    /// abandon contract promises. Faults propagate only for an explicit rollback, whose caller asked for the
    /// outcome; an implicit dispose logs instead, because it usually runs while the caller unwinds its own exception,
    /// which a thrown fault would silently replace.
    /// </summary>
    private async ValueTask _RollBackAndDrainAsync(
        Internal.UnitOfWork unit,
        Internal.UnitOfWork.UnitOfWorkTerminalClaim claim,
        UnitOfWorkFailure failure,
        bool propagateRollbackFault = false,
        bool propagateDrainFault = false
    )
    {
        ExceptionDispatchInfo? rollbackFault = null;

        if (unit.Resource is { IsOwned: true } resource)
        {
            try
            {
                await resource.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (propagateRollbackFault)
            {
                rollbackFault = ExceptionDispatchInfo.Capture(ex);
            }
            catch (Exception ex)
            {
                LogAbandonRollbackFaulted(Logger, ex);
            }
        }

        _ReleaseBeforeDrain(unit.Resource);

        if (propagateDrainFault && rollbackFault is null)
        {
            await Internal.UnitOfWork.DrainFailedAsync(claim, failure).ConfigureAwait(false);

            return;
        }

        // The rollback fault, the implicit dispose, or the rehearsal is the outcome; a drain fault must not replace it.
        await _DrainFailedQuietlyAsync(claim, failure).ConfigureAwait(false);
        rollbackFault?.Throw();
    }

    private void _ReleaseBeforeDrain(IUnitOfWorkResource? resource)
    {
        if (resource is not IUnitOfWorkPreDrainCleanup cleanup)
        {
            return;
        }

        try
        {
            cleanup.ReleaseBeforeDrain();
        }
        catch (Exception ex)
        {
            LogPreDrainCleanupFaulted(Logger, ex);
        }
    }

    private async ValueTask _DrainFailedQuietlyAsync(
        Internal.UnitOfWork.UnitOfWorkTerminalClaim claim,
        UnitOfWorkFailure failure
    )
    {
        try
        {
            await Internal.UnitOfWork.DrainFailedAsync(claim, failure).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A failure-drain fault (a unit-state disposal fault) must not mask the caller's own exception.
            LogBackgroundDrainFaulted(Logger, ex);
        }
    }

    private void _WarnForgottenCompletion(IUnitOfWorkResource? resource)
    {
        // Only observed mode: the unit was neither completed nor rolled back (this is the abandon path) and
        // the caller's transaction already finished, so the after-commit work was silently discarded.
        if (resource is { IsOwned: false, IsTransactionCompleted: true })
        {
            LogForgottenCompletion(Logger);
        }
    }

    private static void _ThrowForCompletingOrTerminalUnit(Internal.UnitOfWork unit)
    {
        var state = unit.State;

        if (state == UnitOfWorkState.Completing)
        {
            throw new InvalidOperationException(
                "The unit of work is already completing. Await the original CompleteAsync call."
            );
        }

        if (state == UnitOfWorkState.Completed)
        {
            throw new InvalidOperationException(
                "The unit of work has already completed. Begin a new unit of work for further work."
            );
        }

        throw new InvalidOperationException(
            $"The unit of work has already failed ({unit.Failure?.Reason}) and cannot be completed. Begin a new unit of work."
        );
    }

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Information,
        Message = "This host runs in {Environment}, so it rehearses: a RunAsync block that owns its transaction, and a consumer on the transactional inbox, run twice, and only the second run commits. Set UnitOfWorkRehearsalOptions.Enabled to false to turn it off."
    )]
    // ReSharper disable once InconsistentNaming
    internal static partial void LogRehearsalOn(ILogger logger, string environment);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Warning,
        Message = "A unit of work enlisted with Enlist(...) was disposed without CompleteAsync or RollbackAsync after its transaction completed; the after-commit work was discarded and durable rows will be recovered by the relay."
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogForgottenCompletion(ILogger logger);

    [LoggerMessage(
        EventId = 4,
        Level = LogLevel.Error,
        Message = "A unit-of-work failure drain faulted (a unit-state disposal threw); logged so it cannot mask the unit's own outcome."
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogBackgroundDrainFaulted(ILogger logger, Exception? exception);

    [LoggerMessage(
        EventId = 7,
        Level = LogLevel.Warning,
        Message = "A unit of work's commit faulted without a confirmed outcome. Its OnCompleted work did not run. Check the operation's durable idempotency key before retrying. The relay and poller recover any enlisted rows that committed."
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogCommitInDoubt(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 5,
        Level = LogLevel.Error,
        Message = "Rolling back a unit of work that could not commit failed as well; its transaction may still be open."
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogUncommittedRollbackFaulted(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 6,
        Level = LogLevel.Error,
        Message = "Rolling back an abandoned unit of work faulted; its OnFailed callbacks and unit state were still drained, and its transaction may still be open."
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogAbandonRollbackFaulted(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 8,
        Level = LogLevel.Error,
        Message = "The unit of work committed successfully, but releasing its resource failed. Completion callbacks still run."
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogCommitCleanupFaulted(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 18,
        Level = LogLevel.Error,
        Message = "Releasing a unit of work's shared context registrations before draining callbacks failed."
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogPreDrainCleanupFaulted(ILogger logger, Exception exception);
}
