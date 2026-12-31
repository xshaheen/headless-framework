// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.ExceptionServices;
using Headless.Checks;
using Headless.Primitives;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// The in-process unit-of-work engine: registration lists, scope-local state, the atomic terminal claim, the
/// ordered drains, fault aggregation, and deregistration handles. Ported from the former commit-coordination
/// coordinator with one addition: the <c>OnFailed</c> drain (log-and-continue). Internal: created only by
/// <see cref="UnitOfWorkFactory" />; the public contract is the <see cref="Headless.UnitOfWork.IUnitOfWork" />
/// handle.
/// </summary>
/// <param name="resource">The resource this unit owns (or observes), if any.</param>
/// <param name="logger">The logger used to surface failure-callback faults and background drain faults.</param>
internal sealed partial class UnitOfWork(IUnitOfWorkResource? resource, ILogger? logger = null)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Type, object> _scopeState = [];

    // Join order, which Dictionary enumeration does not promise. A store that joins its staged rows before the locks
    // guarding them relies on the commit applying the rows before it releases the locks.
    private readonly List<object> _scopeStateOrder = [];
    private readonly ILogger _logger = logger ?? NullLogger.Instance;
    private List<CompletedRegistration> _completedCallbacks = [];
    private List<FailedRegistration> _failedCallbacks = [];
    private int _state;
    private int _retryPrevented;
    private string? _retryPreventedReason;
    private Error? _rollbackOnlyError;

    /// <summary>The lifecycle state published by the claim and, for completion, the outcome.</summary>
    internal UnitOfWorkState State => (UnitOfWorkState)Volatile.Read(ref _state);

    /// <summary>The failure that terminated the unit, or <see langword="null" /> until then.</summary>
    internal UnitOfWorkFailure? Failure
    {
        get => State == UnitOfWorkState.Failed ? field : null;
        private set;
    }

    /// <summary>The owned or observed resource, or <see langword="null" /> for a resource-less unit.</summary>
    internal IUnitOfWorkResource? Resource { get; } = resource;

    /// <summary>Whether <see cref="PreventRetry(string?)" /> was called.</summary>
    internal bool IsRetryPrevented => Volatile.Read(ref _retryPrevented) != 0;

    /// <summary>The first reason recorded by <see cref="PreventRetry(string?)" />, or <see langword="null" />.</summary>
    internal string? RetryPreventedReason => Volatile.Read(ref _retryPreventedReason);

    /// <summary>
    /// Marks the unit as not safely replayable by a retrying execution strategy; never resets. The first non-null
    /// reason is kept, because the earliest cause is the one the developer has to remove.
    /// </summary>
    internal void PreventRetry(string? reason = null)
    {
        if (reason is not null)
        {
            Interlocked.CompareExchange(ref _retryPreventedReason, reason, comparand: null);
        }

        Interlocked.Exchange(ref _retryPrevented, 1);
    }

    /// <summary>The error of the first <see cref="MarkRollbackOnly" /> call, or <see langword="null" />.</summary>
    internal Error? RollbackOnlyError => Volatile.Read(ref _rollbackOnlyError);

    /// <summary>
    /// Marks the unit rollback-only; the first error is kept and the mark never resets. Takes the lock of the terminal
    /// claim, so a completion either sees the mark or claimed the unit first, and the late mark throws.
    /// </summary>
    internal void MarkRollbackOnly(Error error)
    {
        Argument.IsNotNull(error);

        lock (_gate)
        {
            var state = State;

            if (state != UnitOfWorkState.Active)
            {
                throw new InvalidOperationException(
                    $"The unit of work is {state}; it can be marked rollback-only only while it is Active."
                );
            }

            _rollbackOnlyError ??= error;
        }
    }

    /// <summary>Registers a completion callback.</summary>
    internal IDisposable OnCompleted(Func<ValueTask> work)
    {
        Argument.IsNotNull(work);

        lock (_gate)
        {
            ThrowIfNotActive();

            var registration = new CompletedRegistration(work);
            _completedCallbacks.Add(registration);

            return registration;
        }
    }

    /// <summary>Registers a failure callback; faults during the failure drain are logged, never propagated.</summary>
    internal IDisposable OnFailed(Func<UnitOfWorkFailure, ValueTask> work)
    {
        Argument.IsNotNull(work);

        lock (_gate)
        {
            ThrowIfNotActive();

            var registration = new FailedRegistration(work);
            _failedCallbacks.Add(registration);

            return registration;
        }
    }

    /// <summary>See <see cref="Headless.UnitOfWork.IUnitOfWork.GetOrAdd{TState}" />.</summary>
    internal TState GetOrAdd<TState>(IUnitOfWork view, Func<IUnitOfWork, TState> factory)
        where TState : class
    {
        Argument.IsNotNull(factory);

        return GetOrAdd<TState, Func<IUnitOfWork, TState>>(view, factory, static (unitOfWork, create) =>
            create(unitOfWork)
        );
    }

    /// <summary>See <see cref="Headless.UnitOfWork.IUnitOfWork.GetOrAdd{TState,TArg}" />.</summary>
    internal TState GetOrAdd<TState, TArg>(IUnitOfWork view, TArg arg, Func<IUnitOfWork, TArg, TState> factory)
        where TState : class
    {
        Argument.IsNotNull(factory);

        // Exclusive lock by design — NOT a ConcurrentDictionary. The factory typically has a side effect (it
        // registers a callback or takes resources on construction), so the get-or-create must be atomic: a lock-free
        // double-create would register the callback twice and drain duplicate work.
        lock (_gate)
        {
            ThrowIfNotActive();

            var type = typeof(TState);

            if (_scopeState.TryGetValue(type, out var existing))
            {
                return (TState)existing;
            }

            var state = factory(view, arg);
            _scopeState.Add(type, state);
            _scopeStateOrder.Add(state);

            return state;
        }
    }

    /// <summary>
    /// Claims the unit for completion and captures the drain work. A racing dispose cannot claim rollback.
    /// </summary>
    internal bool TryClaimCompletion(out UnitOfWorkTerminalClaim claim) =>
        _TryClaim(UnitOfWorkState.Completing, failure: null, out claim);

    /// <summary>
    /// Synchronously claims a failure terminal state and captures the drain work: rollback, abandon, scope
    /// dispose, or commit fault.
    /// </summary>
    internal bool TryClaimFailed(UnitOfWorkFailure failure, out UnitOfWorkTerminalClaim claim) =>
        _TryClaim(UnitOfWorkState.Failed, failure, out claim);

    /// <summary>
    /// Publishes the completion outcome after the provider releases its resource and before callbacks run.
    /// Only the caller that claimed completion publishes the outcome.
    /// </summary>
    internal void PublishCompletionOutcome(UnitOfWorkFailure? failure)
    {
        Failure = failure;
        Volatile.Write(ref _state, (int)(failure is null ? UnitOfWorkState.Completed : UnitOfWorkState.Failed));
    }

    /// <summary>
    /// Runs the completion drain: the commit of scope-local state that implements
    /// <see cref="IUnitOfWorkCommitApply" />, then the captured callbacks in registration order (fault-aggregating),
    /// then the disposal of the captured scope-local state. Never writes <c>_state</c>: a callback fault surfaces after
    /// the drain but leaves the unit <see cref="UnitOfWorkState.Completed" /> — the data is durable, and the
    /// exception must not be mistakable for a rollback.
    /// </summary>
    internal static async ValueTask DrainCompletedAsync(UnitOfWorkTerminalClaim claim)
    {
        var exceptions = new List<Exception>();

        // In join order, so state joined first (staged rows) applies before state joined after it (the locks guarding
        // those rows) releases.
        foreach (var state in claim.ScopeState)
        {
            if (state is IUnitOfWorkCommitApply apply)
            {
                try
                {
                    apply.ApplyBeforeCompletionDrain();
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            }
        }

        foreach (var registration in claim.CompletedCallbacks)
        {
            try
            {
                await registration.Work().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        }

        await _DisposeScopeStateAsync(claim.ScopeState, exceptions).ConfigureAwait(false);

        _ThrowIfAny(exceptions);
    }

    /// <summary>
    /// Runs the failure drain: the captured <c>OnFailed</c> callbacks in registration order — each fault is
    /// logged and the drain continues — then the disposal of the captured scope-local state (whose faults
    /// surface to the caller).
    /// </summary>
    internal static async ValueTask DrainFailedAsync(UnitOfWorkTerminalClaim claim, UnitOfWorkFailure failure)
    {
        foreach (var state in claim.ScopeState)
        {
            if (state is IUnitOfWorkFailureCleanup cleanup)
            {
                try
                {
                    cleanup.ReleaseBeforeFailureDrain();
                }
                catch (Exception ex)
                {
                    LogFailureCallbackFaulted(claim.Unit._logger, ex.Message, ex);
                }
            }
        }

        foreach (var registration in claim.FailedCallbacks)
        {
            try
            {
                await registration.Work(failure).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogFailureCallbackFaulted(claim.Unit._logger, ex.Message, ex);
            }
        }

        var exceptions = new List<Exception>();

        await _DisposeScopeStateAsync(claim.ScopeState, exceptions).ConfigureAwait(false);

        _ThrowIfAny(exceptions);
    }

    private bool _TryClaim(UnitOfWorkState claimedState, UnitOfWorkFailure? failure, out UnitOfWorkTerminalClaim claim)
    {
        claim = default;

        List<CompletedRegistration> completedCallbacks;
        List<FailedRegistration> failedCallbacks;
        List<object> scopeState;

        lock (_gate)
        {
            if (State != UnitOfWorkState.Active)
            {
                return false;
            }

            // Publish the reason before readers can observe Failed. The registration lock protects the claim and snapshot.
            Failure = failure;
            Volatile.Write(ref _state, (int)claimedState);

            // Deregistration is honored only up to the claim: the snapshot drops handles disposed while the
            // unit was active, and a handle disposed after this point is the documented no-op, so a callback
            // that won its place in the drain still runs.
            completedCallbacks = _completedCallbacks.FindAll(static r => !r.IsDisposed);
            failedCallbacks = _failedCallbacks.FindAll(static r => !r.IsDisposed);
            _completedCallbacks = [];
            _failedCallbacks = [];
            // Most units never call GetOrAdd; skip the copy on the framework's most frequent path.
            scopeState = _scopeStateOrder.Count == 0 ? [] : [.. _scopeStateOrder];
            _scopeState.Clear();
            _scopeStateOrder.Clear();
        }

        claim = new UnitOfWorkTerminalClaim(this, completedCallbacks, failedCallbacks, scopeState);

        return true;
    }

    /// <summary>Throws unless the unit is still <see cref="UnitOfWorkState.Active" />.</summary>
    internal void ThrowIfNotActive()
    {
        var state = State;

        if (state != UnitOfWorkState.Active)
        {
            throw new InvalidOperationException(
                $"The unit of work is {state}; registrations are accepted only while it is Active."
            );
        }
    }

    private static void _ThrowIfAny(List<Exception> exceptions)
    {
        if (exceptions.Count == 1)
        {
            ExceptionDispatchInfo.Capture(exceptions[0]).Throw();
        }

        if (exceptions.Count > 1)
        {
            throw new AggregateException(exceptions);
        }
    }

    private static async ValueTask _DisposeScopeStateAsync(List<object> scopeState, List<Exception> exceptions)
    {
        foreach (var state in scopeState)
        {
            try
            {
                switch (state)
                {
                    case IAsyncDisposable asyncDisposable:
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                        break;

                    case IDisposable disposable:
                        disposable.Dispose();
                        break;
                }
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        }
    }

    /// <summary>
    /// The work captured by a won terminal claim, carried from the synchronous claim to the asynchronous
    /// drain. Exactly one callback list is drained, per the claimed outcome.
    /// </summary>
    internal readonly struct UnitOfWorkTerminalClaim(
        UnitOfWork unit,
        List<CompletedRegistration> completedCallbacks,
        List<FailedRegistration> failedCallbacks,
        List<object> scopeState
    )
    {
        public UnitOfWork Unit { get; } = unit;

        public List<CompletedRegistration> CompletedCallbacks { get; } = completedCallbacks;

        public List<FailedRegistration> FailedCallbacks { get; } = failedCallbacks;

        public List<object> ScopeState { get; } = scopeState;
    }

    internal sealed class CompletedRegistration(Func<ValueTask> work) : IDisposable
    {
        private int _disposed;

        public bool IsDisposed => Volatile.Read(ref _disposed) == 1;

        public Func<ValueTask> Work { get; } = work;

        public void Dispose()
        {
            Volatile.Write(ref _disposed, 1);
        }
    }

    internal sealed class FailedRegistration(Func<UnitOfWorkFailure, ValueTask> work) : IDisposable
    {
        private int _disposed;

        public bool IsDisposed => Volatile.Read(ref _disposed) == 1;

        public Func<UnitOfWorkFailure, ValueTask> Work { get; } = work;

        public void Dispose()
        {
            Volatile.Write(ref _disposed, 1);
        }
    }

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Error,
        Message = "A unit-of-work failure callback faulted and was ignored: {FaultMessage}."
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogFailureCallbackFaulted(ILogger logger, string faultMessage, Exception exception);
}
