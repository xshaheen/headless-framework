// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.UnitOfWork;

/// <summary>
/// Owner-side handle for one unit of work, which a <c>RunAsync</c> block receives and
/// <see cref="IUnitOfWorkFactory.Enlist(IUnitOfWorkResource)" /> returns. Dispose without
/// <see cref="CompleteAsync" /> is an implicit rollback.
/// </summary>
/// <remarks>
/// <see cref="CompleteAsync" /> in owned mode commits the resource's transaction, then drains the
/// <see cref="OnCompleted" /> callbacks in registration order, then disposes scope-local state. Callback faults
/// surface after the drain (one as-is, several as an <see cref="AggregateException" />) and leave the unit
/// <see cref="UnitOfWorkState.Completed" /> — the data is durable; the exception must not be mistaken for a
/// rollback. A commit fault transitions the unit to <see cref="UnitOfWorkState.Failed" /> before the exception
/// propagates, so a second complete throws the "already failed" message rather than re-committing.
/// <para>
/// Disposing without completing rolls the resource back, runs the <see cref="OnFailed" /> callbacks (their
/// faults are logged, never propagated), and disposes scope-local state. An explicit
/// <see cref="RollbackAsync" /> does the same and is idempotent; it is also how the owner of an observed-mode
/// transaction reports its own rollback. A dispose after completion or rollback has been claimed is a no-op.
/// </para>
/// <para>
/// Registrations (<see cref="OnCompleted" />, <see cref="OnFailed" />, <see cref="GetOrAdd{TState}" />) are
/// accepted only while the unit is <see cref="UnitOfWorkState.Active" />. A registration after completion or
/// rollback has been claimed throws <see cref="InvalidOperationException" />.
/// </para>
/// </remarks>
[PublicAPI]
public interface IUnitOfWork : IDisposable, IAsyncDisposable
{
    /// <summary>Gets the current lifecycle state of the unit.</summary>
    UnitOfWorkState State { get; }

    /// <summary>
    /// Gets the failure that terminated the unit, or <see langword="null" /> while the unit is in any other state.
    /// </summary>
    UnitOfWorkFailure? Failure { get; }

    /// <summary>
    /// Gets the enlisted resource, or <see langword="null" /> for a resource-less unit.
    /// </summary>
    /// <remarks>Cast to <see cref="IRelationalUnitOfWorkResource" /> for the live connection and transaction.</remarks>
    IUnitOfWorkResource? Resource { get; }

    /// <summary>
    /// Registers a callback to run after the unit completes successfully (owned mode: after the resource
    /// commits; observed mode: after <see cref="CompleteAsync" /> is called on the already-committed
    /// transaction).
    /// </summary>
    /// <remarks>
    /// Callbacks are process-local: they run once, in registration order, after the outcome is durable, with no
    /// cancellation token, and are not recovered after a crash — durable delivery comes from rows committed
    /// inside the transaction plus the consumer's recovery sweep; a callback is only the fast path. Deregister
    /// by disposing the returned handle while the unit is still active.
    /// </remarks>
    /// <param name="work">The callback to invoke after the unit completes.</param>
    /// <returns>A handle whose disposal deregisters the callback while the unit is still active.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="work" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">The unit is no longer active.</exception>
    IDisposable OnCompleted(Func<ValueTask> work);

    /// <summary>
    /// Registers a callback to run after the unit fails: an explicit rollback, an abandon (dispose without
    /// complete), a commit fault, or a <see cref="CompleteAsync" /> on a unit marked rollback-only.
    /// </summary>
    /// <remarks>
    /// The justified use case is releasing a non-transactional resource reserved in anticipation of commit. The
    /// callback receives the <see cref="UnitOfWorkFailure" /> carrying the reason. One unit failing does not mean the
    /// operation failed: a retry runs the block again on a new unit, and in <c>Development</c> and <c>Test</c> a
    /// rehearsal rolls the first pass back with <see cref="UnitOfWorkFailureReason.Rehearsed" />. Callback faults are logged
    /// and never propagated — the failure path must not be blocked by its own cleanup. Deregister by disposing
    /// the returned handle while the unit is still active.
    /// </remarks>
    /// <param name="work">The callback to invoke with the failure once the unit fails.</param>
    /// <returns>A handle whose disposal deregisters the callback while the unit is still active.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="work" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">The unit is no longer active.</exception>
    IDisposable OnFailed(Func<UnitOfWorkFailure, ValueTask> work);

    /// <summary>
    /// Gets or creates a typed, unit-local state object associated with this unit of work, keyed by
    /// <typeparamref name="TState" />.
    /// </summary>
    /// <remarks>
    /// At most one instance of each type exists per unit. The factory runs at most once, under the unit's lock,
    /// so a factory that registers callbacks on construction never registers them twice. State implementing
    /// <see cref="IAsyncDisposable" /> or <see cref="IDisposable" /> is disposed on both terminal outcomes,
    /// after the completion drain (if any).
    /// </remarks>
    /// <typeparam name="TState">The concrete state type.</typeparam>
    /// <param name="factory">A factory that receives this unit and creates the state when absent.</param>
    /// <returns>The existing state if already present, or the newly-created state.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="factory" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">The unit is no longer active.</exception>
    TState GetOrAdd<TState>(Func<IUnitOfWork, TState> factory)
        where TState : class;

    /// <summary>
    /// Gets or creates a typed, unit-local state object using a caller-supplied argument to avoid a closure
    /// allocation.
    /// </summary>
    /// <remarks>Functionally identical to <see cref="GetOrAdd{TState}(Func{IUnitOfWork, TState})" />.</remarks>
    /// <typeparam name="TState">The concrete state type.</typeparam>
    /// <typeparam name="TArg">The type of the caller-supplied factory argument.</typeparam>
    /// <param name="arg">The argument forwarded to <paramref name="factory" /> when the state is absent.</param>
    /// <param name="factory">A factory that receives this unit and <paramref name="arg" />, and creates the state when absent.</param>
    /// <returns>The existing state if already present, or the newly-created state.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="factory" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">The unit is no longer active.</exception>
    TState GetOrAdd<TState, TArg>(TArg arg, Func<IUnitOfWork, TArg, TState> factory)
        where TState : class;

    /// <summary>
    /// Gets the <see cref="IUnitOfWorkFeature" /> service of type <typeparamref name="TFeature" /> registered in
    /// the host container, or <see langword="null" /> when the host registered none.
    /// </summary>
    /// <remarks>
    /// A lookup, not a registration: the feature is an ordinary singleton service, nothing is created or cached
    /// per unit, and every handle resolves the same instance. The feature receives the handle it is used with as
    /// an argument per call, so it is the call — not this lookup — that answers for the handle's liveness.
    /// </remarks>
    /// <typeparam name="TFeature">The feature's service type; it opts in through <see cref="IUnitOfWorkFeature" />.</typeparam>
    /// <returns>The feature, or <see langword="null" /> when none is registered.</returns>
    /// <exception cref="ObjectDisposedException">This handle was disposed.</exception>
    /// <exception cref="InvalidOperationException">
    /// The feature is registered as scoped or transient; a feature resolves from the root provider and must be a
    /// singleton.
    /// </exception>
    TFeature? GetFeature<TFeature>()
        where TFeature : class, IUnitOfWorkFeature;

    /// <summary>
    /// Marks this unit as not safely replayable, so an owning execution strategy (for example EF Core's
    /// retrying strategy) must not re-run it after a transient failure.
    /// </summary>
    /// <remarks>Mark before attempting a write whose effects are not retained by the owner's change tracker. The marker never resets.</remarks>
    void PreventRetry();

    /// <summary>
    /// Marks this unit as not safely replayable, as <see cref="PreventRetry()" /> does, and records why, so the
    /// warning logged when a replayable fault is then surfaced instead of replayed names the cause.
    /// </summary>
    /// <param name="reason">
    /// Why a replay is unsafe, phrased for the developer who reads the log, with the remedy when one exists.
    /// </param>
    /// <remarks>
    /// The first reason recorded on a unit wins. The default implementation drops the reason and calls
    /// <see cref="PreventRetry()" />, so an implementation that predates this member keeps working.
    /// </remarks>
    void PreventRetry(string reason)
    {
        PreventRetry();
    }

    /// <summary>Whether <see cref="PreventRetry()" /> was called on this unit.</summary>
    bool IsRetryPrevented { get; }

    /// <summary>
    /// The first reason passed to <see cref="PreventRetry(string)" />, or <see langword="null" /> when replay was
    /// prevented without one or not at all.
    /// </summary>
    string? RetryPreventedReason => null;

    /// <summary>
    /// The error that made this unit rollback-only, or <see langword="null" /> while it may still commit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A <c>RunAsync</c> block that joins a live unit owns nothing, so it cannot roll back. When it returns a failed
    /// result, <c>RunAsync</c> calls <see cref="MarkRollbackOnly" /> with its error, and the unit can only roll back.
    /// </para>
    /// <para>
    /// Every owner in the framework checks it before the commit. Check it yourself before you commit a transaction you
    /// enlisted with <see cref="IUnitOfWorkFactory.Enlist(IUnitOfWorkResource)" />: the unit cannot undo your commit,
    /// and <see cref="CompleteAsync" /> can then only report the failure.
    /// </para>
    /// </remarks>
    Error? RollbackOnlyError { get; }

    /// <summary>
    /// Marks this unit rollback-only: it can no longer complete, and <see cref="RollbackOnlyError" /> says why. The
    /// first error is kept, and the mark never resets.
    /// </summary>
    /// <remarks>
    /// Code that holds the unit but does not own it calls this to refuse the commit; <c>RunAsync</c> does it for a
    /// joined block that returned a failed result. The unit stays <see cref="UnitOfWorkState.Active" /> until its owner
    /// ends it.
    /// </remarks>
    /// <param name="error">Why the unit must not commit.</param>
    /// <exception cref="ArgumentNullException"><paramref name="error" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">The unit is no longer active.</exception>
    void MarkRollbackOnly(Error error);

    /// <summary>
    /// Completes the unit: owned mode commits the resource's transaction, then drains
    /// <see cref="OnCompleted" /> registrations, then disposes scope-local state; observed mode drains without
    /// committing.
    /// </summary>
    /// <remarks>
    /// The unit enters <see cref="UnitOfWorkState.Completing" /> when this call claims it. It rejects new
    /// registrations while the provider commit and resource cleanup settle.
    /// <para>
    /// There is no cancellation on the drain: once the outcome is durable the drain runs to completion —
    /// cancelling it would abandon committed work. A callback fault propagates after the drain but leaves the
    /// unit <see cref="UnitOfWorkState.Completed" />. A commit fault transitions the unit to
    /// <see cref="UnitOfWorkState.Failed" /> before the exception propagates.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">Propagates the caller's cancellation to the resource commit.</param>
    /// <returns>A task that completes when the drain (if any) has finished.</returns>
    /// <exception cref="InvalidOperationException">
    /// The unit is already completing, completed, or failed.
    /// </exception>
    /// <exception cref="UnitOfWorkRollbackOnlyException">
    /// The unit is marked rollback-only. An owned transaction was rolled back, an enlisted one is left to its owner,
    /// and the <see cref="OnFailed" /> callbacks ran.
    /// </exception>
    ValueTask CompleteAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Rolls the unit back explicitly: owned mode rolls the resource's transaction back; observed mode records
    /// the outcome. Runs <see cref="OnFailed" /> callbacks and disposes scope-local state.
    /// </summary>
    /// <remarks>
    /// Idempotent and legal in both modes; a later dispose is a no-op. This is how the owner of an
    /// observed-mode transaction tells the unit its transaction rolled back, and it suppresses the
    /// forgotten-completion warning.
    /// </remarks>
    /// <returns>A task that completes when the failure drain has finished.</returns>
    ValueTask RollbackAsync();
}
