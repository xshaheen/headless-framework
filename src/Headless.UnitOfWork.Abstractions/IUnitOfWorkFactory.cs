// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;

namespace Headless.UnitOfWork;

/// <summary>
/// Runs units of work. This is the single entry point application code interacts with: <c>RunAsync</c> runs a block
/// as a unit, and provider packages add <c>RunAsync</c> overloads for a <c>DbContext</c>, a connection, or a data
/// source.
/// </summary>
/// <remarks>
/// The factory is a <b>singleton</b> that holds no state about the units it opens: there is no ambient
/// "current" unit, no per-scope slot, and no unit in an <see cref="System.Threading.AsyncLocal{T}" />. A unit of
/// work is the handle the block receives, and anything that must take part in it — an enlisted publish, an enlisted
/// job write, a save on a context the unit runs on — receives that handle explicitly, as an argument or through the
/// resource it is bound to. Because nothing is ambient, any service may take the factory, including singletons and
/// hosted services.
/// <para>
/// The developer opens the unit of work explicitly, on the line they choose. No mediator behavior, middleware, or
/// endpoint filter opens one on the developer's behalf. The transactional messaging inbox does: it opens one unit per
/// consume attempt and hands it to the handler on the consume context.
/// </para>
/// </remarks>
[PublicAPI]
public interface IUnitOfWorkFactory
{
    /// <summary>
    /// Runs <paramref name="operation" /> as a resource-less unit of work: a coordination window with no
    /// transaction of its own. The unit completes when the block returns, which runs the completion callbacks.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A resource-less unit collects registrations and unit-local state and drains them when it completes. It is the
    /// shape of a script that spans several independent transactional saves but wants one commit-drain edge; the
    /// only storage that can join it is one that captures rows on the unit itself, such as in-memory storage. Work on
    /// a database takes the <c>RunAsync</c> overload for its context, connection, or data source instead.
    /// </para>
    /// <para>
    /// A block that throws rolls the unit back and the exception reaches the caller. A block that returns normally
    /// after <see cref="IUnitOfWork.RollbackAsync" /> ends without completing. The call never joins another unit and
    /// never replays: two calls run two independent units, including a call made inside another block. An
    /// <see cref="IUnitOfWork.OnCompleted" /> callback that throws is logged and does not reach the caller, as for
    /// every <c>RunAsync</c> overload.
    /// </para>
    /// </remarks>
    /// <param name="operation">The block receiving the unit and the caller's cancellation token.</param>
    /// <param name="cancellationToken">Forwarded to the block and to completion.</param>
    /// <exception cref="UnitOfWorkRollbackOnlyException">
    /// The block returned after the unit was marked rollback-only (<see cref="IUnitOfWork.MarkRollbackOnly" />); the
    /// unit was rolled back.
    /// </exception>
    Task RunAsync(Func<IUnitOfWork, CancellationToken, Task> operation, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="operation" /> as a resource-less unit of work and returns its result, with the same
    /// semantics as the result-less <c>RunAsync</c> overload. A failed <c>Result</c> rolls the unit back first,
    /// which runs the failure callbacks, and is returned to the caller.
    /// </summary>
    /// <typeparam name="TResult">Type of the value returned by <paramref name="operation" />.</typeparam>
    /// <param name="operation">The block receiving the unit and the caller's cancellation token, returning a result.</param>
    /// <param name="cancellationToken">Forwarded to the block and to completion.</param>
    /// <returns>The result produced by <paramref name="operation" />.</returns>
    /// <exception cref="UnitOfWorkRollbackOnlyException">
    /// The block returned a success after the unit was marked rollback-only; the unit was rolled back.
    /// </exception>
    Task<TResult> RunAsync<TResult>(
        Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Provider primitive: opens a unit of work over a resource whose transaction already began. Application code
    /// uses <c>RunAsync</c>, or a provider's <c>Enlist</c> extension for a transaction it commits itself.
    /// </summary>
    /// <remarks>
    /// <see cref="IUnitOfWorkResource.IsOwned" /> decides who ends the transaction. An observed resource (the
    /// caller's transaction) has no-op <see cref="IUnitOfWorkResource.CommitAsync" /> and
    /// <see cref="IUnitOfWorkResource.RollbackAsync" />: <see cref="IUnitOfWork.CompleteAsync" /> drains without
    /// committing, and a dispose without a complete or an explicit <see cref="IUnitOfWork.RollbackAsync" /> is
    /// treated as rolled back. An owned resource, which a storage provider builds for its own transaction, is
    /// committed by <see cref="IUnitOfWork.CompleteAsync" /> and rolled back otherwise. Hidden from IntelliSense
    /// because only provider packages call it.
    /// </remarks>
    /// <param name="resource">The resource exposing the transaction.</param>
    /// <returns>The unit of work, which the caller completes, rolls back, or disposes.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    IUnitOfWork Enlist(IUnitOfWorkResource resource);
}
