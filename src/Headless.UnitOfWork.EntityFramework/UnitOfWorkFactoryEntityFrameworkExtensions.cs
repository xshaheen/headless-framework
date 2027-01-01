// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Primitives;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Polly.Retry;

namespace Headless.UnitOfWork;

/// <summary>
/// EF Core entry points for the unit of work: <c>RunAsync(db, …)</c> (an execution-strategy-safe block that owns
/// its transaction) and <c>Enlist(db, transaction)</c> (observed mode — the caller commits). Every misuse fails
/// with a message that names the remedy.
/// </summary>
/// <remarks>
/// Enlist and run bind the unit to the context — and to the connection beneath it — which is how the
/// save pipeline, a domain-event handler, a raw-ADO helper, and anything else holding the context reach the
/// unit that owns its transaction (<see cref="HeadlessDbContextUnitOfWorkExtensions.UnitOfWork" />). The binding
/// hides terminal units automatically, and evicts an owned unit whose transaction ended without going through the
/// unit (a pooled context reset, a transaction disposed by hand). <c>RunAsync(db, …)</c> on a context that already
/// carries a live unit joins it by default: the block runs inside the owner's unit, outside any execution strategy of its own,
/// and neither commits nor rolls back, so a service that wraps its own work in <c>RunAsync</c> composes under a
/// caller that already opened the transaction; a joined block that completes or rolls the unit back itself is
/// refused once it returns. A second context built over the same connection joins the same way: it adopts the
/// unit's transaction on its first lookup, so two <see cref="DbContext" /> types over one database commit
/// atomically in one unit. An <c>Enlist</c> on a bound context, or on one whose
/// connection carries a live unit, is refused instead, because an owning handle over someone else's transaction
/// has no honest semantics, and so is any EF entry point on a context whose connection a raw-ADO unit owns, which
/// an EF block cannot join. An owned <c>RunAsync</c> block also refuses a context that already tracks an entity, with
/// or without a retrying strategy: load, add, and edit inside the block.
/// <para>
/// Pass <see cref="UnitOfWorkScopeOption.RejectAmbient" /> to require ownership. In an owned block,
/// await <see cref="IUnitOfWork.RollbackAsync" /> and return immediately to discard the writes and return
/// a result without committing or replaying. A joined block must leave the owner's unit active.
/// </para>
/// <para>
/// A block that returns a failed <see cref="Result" /> or <see cref="Result{T}" /> rolls back as one that throws does,
/// and its result is returned without a replay. A block that joined a live unit cannot roll back, so its failure marks
/// the unit rollback-only (<see cref="IUnitOfWork.RollbackOnlyError" />): the owner then rolls back too, and throws
/// <see cref="UnitOfWorkRollbackOnlyException" /> when it returned a success. A failure inside a tuple, a record, or an
/// ASP.NET Core result is not seen.
/// </para>
/// <para>
/// An owned block that does not commit, for whatever reason, leaves the context tracking nothing, so a later save on it
/// cannot store what the block rolled back. A committed block keeps its entities tracked.
/// </para>
/// <para>
/// Inside a durable message consumer under the transactional inbox guarantee, <c>RunAsync(db, …)</c> on the scoped
/// context of an EF messaging storage joins the consume attempt, so the command commits with the inbox record. Inside
/// the transactional inbox of a raw-connection messaging storage, an owned block would commit apart from that record,
/// so it throws <see cref="InvalidOperationException" /> before it runs. The message names the EF storage and the
/// setting that turns the transactional inbox off.
/// </para>
/// </remarks>
public static class UnitOfWorkFactoryEntityFrameworkExtensions
{
    private const string _ExistingTransactionMessage =
        "The DbContext already has an active transaction. Let IUnitOfWorkFactory.RunAsync(db, …) begin the transaction, or call IUnitOfWorkFactory.Enlist(db, transaction) for a transaction you commit yourself.";

    extension(IUnitOfWorkFactory factory)
    {
        /// <summary>
        /// Opens an owned unit on <paramref name="db" /> at <see cref="IsolationLevel.ReadCommitted" /> that the
        /// caller ends by hand. Tests that hold two units at once use it; applications run a block through
        /// <c>RunAsync</c>.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The context or its connection already carries an active unit of work, the context already has an active
        /// transaction, or the configured execution strategy retries.
        /// </exception>
        internal ValueTask<IUnitOfWork> BeginAsync(DbContext db, CancellationToken cancellationToken = default)
        {
            return _BeginAsync(
                factory,
                db,
                IsolationLevel.ReadCommitted,
                rejectRetryingStrategy: true,
                cancellationToken
            );
        }

        /// <summary>Opens a hand-ended owned unit on <paramref name="db" /> at <paramref name="isolation" />.</summary>
        internal ValueTask<IUnitOfWork> BeginAsync(
            DbContext db,
            IsolationLevel isolation,
            CancellationToken cancellationToken = default
        )
        {
            return _BeginAsync(factory, db, isolation, rejectRetryingStrategy: true, cancellationToken);
        }

        /// <summary>
        /// Enlists an already-open EF transaction in observed mode: the caller commits the transaction and
        /// then calls <c>CompleteAsync</c> (which drains without committing). This is the advanced seam for
        /// code that owns its commit edge (the save pipeline, the inbox runners).
        /// </summary>
        /// <param name="db">The context owning <paramref name="transaction" />.</param>
        /// <param name="transaction">The open transaction the unit observes.</param>
        /// <returns>The enlisted unit of work.</returns>
        /// <exception cref="InvalidOperationException">
        /// The context or its connection already carries an active unit of work (join it with <c>RunAsync</c> or
        /// pass it along), or its connection is owned by a raw-ADO unit that an EF unit cannot observe.
        /// </exception>
        public IUnitOfWork Enlist(DbContext db, IDbContextTransaction transaction)
        {
            Argument.IsNotNull(factory);
            Argument.IsNotNull(db);
            Argument.IsNotNull(transaction);

            DbContextUnitOfWorkBinding.ThrowIfBound(db);

            var unit = factory.Enlist(new EfUnitOfWorkResource(db, transaction, owned: false));

            DbContextUnitOfWorkBinding.Bind(db, unit);

            return unit;
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as a unit of work inside <paramref name="db" />'s execution
        /// strategy, beginning it at <see cref="IsolationLevel.ReadCommitted" />, with the replay and join semantics
        /// of the overload that takes an <see cref="IsolationLevel" />.
        /// </summary>
        /// <param name="db">The context to operate on.</param>
        /// <param name="operation">The block receiving the unit and the caller's cancellation token.</param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, commit, and the operation.</param>
        /// <exception cref="InvalidOperationException">
        /// The call begins its own unit on a context that already tracks an entity (load it inside the block), the
        /// context's connection is owned by a raw-ADO unit (begin the EF unit first and join it from the ADO
        /// side), the context uses a transaction other than the unit's on that connection, or a joined block
        /// completed, rolled back, or disposed the owner's unit.
        /// </exception>
        public Task RunAsync(
            DbContext db,
            Func<IUnitOfWork, CancellationToken, Task> operation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(db, operation, IsolationLevel.ReadCommitted, cancellationToken);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as a unit of work inside <paramref name="db" />'s execution
        /// strategy: begin (owned) → operation → <c>CompleteAsync</c>. A retriable failure before the commit
        /// starts replays the whole block with a fresh transaction and a fresh unit; once the commit has
        /// started, or after <see cref="IUnitOfWork.PreventRetry()" />, the fault is surfaced outside the
        /// strategy so EF cannot replay a possibly-committed block. A drain fault after a durable commit is
        /// logged, never surfaced (the same policy as the Npgsql and SqlClient <c>RunAsync</c>). When the
        /// context already carries a live unit, the block joins it instead: it receives that unit, runs outside
        /// any execution strategy of its own, and commit or rollback stay with the owner; a block that ends the
        /// unit itself is refused once it returns. A context built over the connection of another context that
        /// carries a live unit joins that unit the same way, adopting its transaction.
        /// </summary>
        /// <param name="db">The context to operate on.</param>
        /// <param name="operation">The block receiving the unit and the caller's cancellation token.</param>
        /// <param name="isolation">
        /// Transaction isolation level for a unit this call begins. When the call joins an already-bound unit, that
        /// unit's transaction must already run at this level or a stronger one, or the call throws before the block
        /// runs; a level at or below <see cref="IsolationLevel.ReadCommitted" /> always joins.
        /// </param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, commit, and the operation.</param>
        /// <exception cref="InvalidOperationException">
        /// The call begins its own unit on a context that already tracks an entity (load it inside the block), the
        /// context's connection is owned by a raw-ADO unit (begin the EF unit first and join it from the ADO
        /// side), the context uses a transaction other than the unit's on that connection, a joined block
        /// completed, rolled back, or disposed the owner's unit, or the call joins a unit whose transaction runs at
        /// a weaker isolation level than <paramref name="isolation" />.
        /// </exception>
        public Task RunAsync(
            DbContext db,
            Func<IUnitOfWork, CancellationToken, Task> operation,
            IsolationLevel isolation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(db, operation, isolation, retry: null, cancellationToken);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as a unit of work inside <paramref name="db" />'s execution strategy,
        /// with the replay and join semantics of the overload that takes an <see cref="IsolationLevel" />, and also
        /// replays the block when <paramref name="retry" /> handles its fault. This is the opt-in for a block that
        /// reads, decides, and saves under an optimistic concurrency token: pass
        /// <see cref="EntityFrameworkConflictRetry.Create" /> and a save that lost the check
        /// (<see cref="DbUpdateConcurrencyException" />) runs the block again on fresh rows.
        /// </summary>
        /// <param name="db">The context to operate on.</param>
        /// <param name="operation">The block receiving the unit and the caller's cancellation token.</param>
        /// <param name="isolation">
        /// Transaction isolation level for a unit this call begins. When the call joins an already-bound unit, that
        /// unit's transaction must already run at this level or a stronger one, or the call throws before the block
        /// runs; a level at or below <see cref="IsolationLevel.ReadCommitted" /> always joins.
        /// </param>
        /// <param name="retry">
        /// This call's replay policy, applied on top of the context's execution strategy; <see langword="null" />
        /// replays under the execution strategy alone. No host default applies. A call that joins an already-bound
        /// unit cannot replay on its own, so it throws before the block runs when this is not <see langword="null" />.
        /// </param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, commit, the operation, and replay delays.</param>
        /// <remarks>
        /// <para>
        /// A replay rolls the attempt back, waits the policy's delay, clears the context's change tracker, and runs
        /// the block again with a fresh transaction and unit, so the block re-reads its rows. Load and edit what the
        /// block changes inside the block, and keep every effect in the unit's transaction (<c>unit.Outbox</c>,
        /// <c>unit.Jobs</c>): anything else the block does repeats on every attempt.
        /// </para>
        /// <para>
        /// The policy never replays a block whose commit started (it may be durable, or in doubt), one that called
        /// <see cref="IUnitOfWork.PreventRetry()" />, one that ended its own unit, or one in which a
        /// second context that joined the unit over the same connection still tracks an entity (its tracker keeps the
        /// failed attempt's edits). Those faults surface to the caller, and when the strategy or policy would have
        /// replayed the fault, the factory's logger records a warning naming why replay was prevented. A call that joins a live unit with a policy is refused before its block runs,
        /// because the owner decides any replay.
        /// </para>
        /// <para>
        /// The unit learns of a second context only when that context joins it: on its first
        /// <c>RunAsync(second, …)</c>, <c>second.UnitOfWork()</c>, or <c>HeadlessDbContext</c> save in the attempt.
        /// An entity the block adds to or edits on a second context before that is not seen when a replay is
        /// decided, so the block replays, the second context still holds the failed attempt's change, and its
        /// later save applies both attempts' changes. Read and edit through a second context only after it joined
        /// the unit, inside the block, or keep its changes out of a block that can replay.
        /// </para>
        /// <para>
        /// <see cref="RetryStrategyOptions{TResult}.MaxRetryAttempts" /> bounds the replays this policy starts for the
        /// whole call. Under a retrying execution strategy the two budgets add and never multiply: the block runs
        /// at most one time, plus the policy's replays, plus the strategy's retries.
        /// </para>
        /// </remarks>
        /// <exception cref="InvalidOperationException">
        /// The call begins its own unit on a context that already tracks an entity (load it inside the block), the
        /// context's connection is owned by a raw-ADO unit (begin the EF unit first and join it from the ADO
        /// side), the context uses a transaction other than the unit's on that connection, a joined block
        /// completed, rolled back, or disposed the owner's unit, or the call joins a unit whose transaction runs at
        /// a weaker isolation level than <paramref name="isolation" /> or passed a <paramref name="retry" /> policy.
        /// </exception>
        public Task RunAsync(
            DbContext db,
            Func<IUnitOfWork, CancellationToken, Task> operation,
            IsolationLevel isolation,
            RetryStrategyOptions? retry,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(
                db,
                operation,
                UnitOfWorkScopeOption.JoinIfActive,
                isolation,
                retry,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> at <see cref="IsolationLevel.ReadCommitted" />.
        /// Use <see cref="UnitOfWorkScopeOption.RejectAmbient" /> when the block must own its transaction.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The call begins its own unit on a context that already tracks an entity, the resource is already bound and
        /// the call cannot join it, or a joined block ends the unit.
        /// </exception>
        /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">The scope option is undefined.</exception>
        [OverloadResolutionPriority(-1)] // Keep positional default literals bound to the existing isolation overload.
        public Task RunAsync(
            DbContext db,
            Func<IUnitOfWork, CancellationToken, Task> operation,
            UnitOfWorkScopeOption scopeOption,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(db, operation, scopeOption, IsolationLevel.ReadCommitted, cancellationToken);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> at the requested isolation level.
        /// Use <see cref="UnitOfWorkScopeOption.RejectAmbient" /> when the block must own its transaction.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The call begins its own unit on a context that already tracks an entity, the resource is already bound and
        /// the call cannot join it, or a joined block ends the unit.
        /// </exception>
        /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">The scope option is undefined.</exception>
        [OverloadResolutionPriority(-1)] // Keep positional default literals bound to the existing isolation overload.
        public Task RunAsync(
            DbContext db,
            Func<IUnitOfWork, CancellationToken, Task> operation,
            UnitOfWorkScopeOption scopeOption,
            IsolationLevel isolation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(db, operation, scopeOption, isolation, retry: null, cancellationToken);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> at the requested isolation level with the supplied replay policy.
        /// Use <see cref="UnitOfWorkScopeOption.RejectAmbient" /> when the block must own its transaction.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The call begins its own unit on a context that already tracks an entity, the resource is already bound and
        /// the call cannot join it, or a joined block ends the unit.
        /// </exception>
        /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">The scope option is undefined.</exception>
        public Task RunAsync(
            DbContext db,
            Func<IUnitOfWork, CancellationToken, Task> operation,
            UnitOfWorkScopeOption scopeOption,
            IsolationLevel isolation,
            RetryStrategyOptions? retry,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(factory);
            Argument.IsNotNull(operation);

            return _RunCoreAsync<VoidBlock, bool>(
                factory,
                db,
                new VoidBlock(operation),
                scopeOption,
                isolation,
                retry,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as a unit of work on <paramref name="db" />, for a block that never
        /// uses the unit.
        /// It behaves as the overload whose block receives an <see cref="IUnitOfWork" />. Use that one to enlist
        /// other work, such as an outbox message or a job.
        /// </summary>
        /// <param name="db">The context to operate on.</param>
        /// <param name="operation">The block receiving the caller's cancellation token.</param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, commit, and the operation.</param>
        /// <exception cref="InvalidOperationException">As the overload whose block receives the unit.</exception>
        public Task RunAsync(
            DbContext db,
            Func<CancellationToken, Task> operation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(db, operation, IsolationLevel.ReadCommitted, cancellationToken);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as a unit of work on <paramref name="db" /> at <paramref name="isolation" />, for a
        /// block that never uses the unit.
        /// It behaves as the overload whose block receives an <see cref="IUnitOfWork" />. Use that one to enlist
        /// other work, such as an outbox message or a job.
        /// </summary>
        /// <param name="db">The context to operate on.</param>
        /// <param name="operation">The block receiving the caller's cancellation token.</param>
        /// <param name="isolation">The isolation level of a unit this call begins, and the weakest it joins.</param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, commit, and the operation.</param>
        /// <exception cref="InvalidOperationException">As the overload whose block receives the unit.</exception>
        public Task RunAsync(
            DbContext db,
            Func<CancellationToken, Task> operation,
            IsolationLevel isolation,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(factory);
            Argument.IsNotNull(operation);

            return _RunCoreAsync<UnitlessVoidBlock, bool>(
                factory,
                db,
                new UnitlessVoidBlock(operation),
                UnitOfWorkScopeOption.JoinIfActive,
                isolation,
                retry: null,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as a unit of work on <paramref name="db" />, for a block that never
        /// uses the unit. The result of the block is returned.
        /// It behaves as the overload whose block receives an <see cref="IUnitOfWork" />. Use that one to enlist
        /// other work, such as an outbox message or a job.
        /// </summary>
        /// <typeparam name="TResult">Type of the value returned by <paramref name="operation" />.</typeparam>
        /// <param name="db">The context to operate on.</param>
        /// <param name="operation">The block receiving the caller's cancellation token.</param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, commit, and the operation.</param>
        /// <returns>The result produced by <paramref name="operation" />. A failed result rolls the unit back first.</returns>
        /// <exception cref="InvalidOperationException">As the overload whose block receives the unit.</exception>
        public Task<TResult> RunAsync<TResult>(
            DbContext db,
            Func<CancellationToken, Task<TResult>> operation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(db, operation, IsolationLevel.ReadCommitted, cancellationToken);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as a unit of work on <paramref name="db" /> at <paramref name="isolation" />, for a
        /// block that never uses the unit. The result of the block is returned.
        /// It behaves as the overload whose block receives an <see cref="IUnitOfWork" />. Use that one to enlist
        /// other work, such as an outbox message or a job.
        /// </summary>
        /// <typeparam name="TResult">Type of the value returned by <paramref name="operation" />.</typeparam>
        /// <param name="db">The context to operate on.</param>
        /// <param name="operation">The block receiving the caller's cancellation token.</param>
        /// <param name="isolation">The isolation level of a unit this call begins, and the weakest it joins.</param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, commit, and the operation.</param>
        /// <returns>The result produced by <paramref name="operation" />. A failed result rolls the unit back first.</returns>
        /// <exception cref="InvalidOperationException">As the overload whose block receives the unit.</exception>
        public Task<TResult> RunAsync<TResult>(
            DbContext db,
            Func<CancellationToken, Task<TResult>> operation,
            IsolationLevel isolation,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(factory);
            Argument.IsNotNull(operation);

            return _RunCoreAsync<UnitlessResultBlock<TResult>, TResult>(
                factory,
                db,
                new UnitlessResultBlock<TResult>(operation),
                UnitOfWorkScopeOption.JoinIfActive,
                isolation,
                retry: null,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as a unit of work inside <paramref name="db" />'s execution
        /// strategy, beginning it at <see cref="IsolationLevel.ReadCommitted" />, and returns its result, with the
        /// same replay semantics as the result-less <c>RunAsync</c> overload.
        /// </summary>
        /// <typeparam name="TResult">Type of the value returned by <paramref name="operation" />.</typeparam>
        /// <param name="db">The context to operate on.</param>
        /// <param name="operation">The block receiving the unit and the caller's cancellation token, returning a result.</param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, commit, and the operation.</param>
        /// <returns>The result produced by <paramref name="operation" />. A failed result rolls the unit back first.</returns>
        /// <exception cref="InvalidOperationException">
        /// The call begins its own unit on a context that already tracks an entity (load it inside the block), the
        /// context's connection is owned by a raw-ADO unit (begin the EF unit first and join it from the ADO
        /// side), the context uses a transaction other than the unit's on that connection, or a joined block
        /// completed, rolled back, or disposed the owner's unit.
        /// </exception>
        public Task<TResult> RunAsync<TResult>(
            DbContext db,
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(db, operation, IsolationLevel.ReadCommitted, cancellationToken);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as a unit of work inside <paramref name="db" />'s execution
        /// strategy and returns its result, with the same replay semantics as the result-less
        /// <c>RunAsync</c> overload.
        /// </summary>
        /// <typeparam name="TResult">Type of the value returned by <paramref name="operation" />.</typeparam>
        /// <param name="db">The context to operate on.</param>
        /// <param name="operation">The block receiving the unit and the caller's cancellation token, returning a result.</param>
        /// <param name="isolation">
        /// Transaction isolation level for a unit this call begins. When the call joins an already-bound unit, that
        /// unit's transaction must already run at this level or a stronger one, or the call throws before the block
        /// runs; a level at or below <see cref="IsolationLevel.ReadCommitted" /> always joins.
        /// </param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, commit, and the operation.</param>
        /// <exception cref="InvalidOperationException">
        /// The call begins its own unit on a context that already tracks an entity (load it inside the block), the
        /// context's connection is owned by a raw-ADO unit (begin the EF unit first and join it from the ADO
        /// side), the context uses a transaction other than the unit's on that connection, a joined block
        /// completed, rolled back, or disposed the owner's unit, or the call joins a unit whose transaction runs at
        /// a weaker isolation level than <paramref name="isolation" />.
        /// </exception>
        public Task<TResult> RunAsync<TResult>(
            DbContext db,
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            IsolationLevel isolation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(db, operation, isolation, retry: null, cancellationToken);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as a unit of work inside <paramref name="db" />'s execution strategy
        /// and returns its result, with the same replay semantics as the result-less
        /// <c>RunAsync(db, operation, isolation, retry, …)</c> overload.
        /// </summary>
        /// <typeparam name="TResult">Type of the value returned by <paramref name="operation" />.</typeparam>
        /// <param name="db">The context to operate on.</param>
        /// <param name="operation">The block receiving the unit and the caller's cancellation token, returning a result.</param>
        /// <param name="isolation">
        /// Transaction isolation level for a unit this call begins. When the call joins an already-bound unit, that
        /// unit's transaction must already run at this level or a stronger one, or the call throws before the block
        /// runs; a level at or below <see cref="IsolationLevel.ReadCommitted" /> always joins.
        /// </param>
        /// <param name="retry">
        /// This call's replay policy, applied on top of the context's execution strategy; <see langword="null" />
        /// replays under the execution strategy alone. No host default applies. A call that joins an already-bound
        /// unit cannot replay on its own, so it throws before the block runs when this is not <see langword="null" />.
        /// </param>
        /// <param name="cancellationToken">Cancellation token forwarded to begin, commit, the operation, and replay delays.</param>
        /// <returns>The final block's result, including after an explicit rollback. A failed result rolls the unit back first.</returns>
        /// <exception cref="InvalidOperationException">
        /// The call begins its own unit on a context that already tracks an entity (load it inside the block), the
        /// context's connection is owned by a raw-ADO unit (begin the EF unit first and join it from the ADO
        /// side), the context uses a transaction other than the unit's on that connection, a joined block
        /// completed, rolled back, or disposed the owner's unit, or the call joins a unit whose transaction runs at
        /// a weaker isolation level than <paramref name="isolation" /> or passed a <paramref name="retry" /> policy.
        /// </exception>
        public Task<TResult> RunAsync<TResult>(
            DbContext db,
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            IsolationLevel isolation,
            RetryStrategyOptions? retry,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(
                db,
                operation,
                UnitOfWorkScopeOption.JoinIfActive,
                isolation,
                retry,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> at <see cref="IsolationLevel.ReadCommitted" />.
        /// Use <see cref="UnitOfWorkScopeOption.RejectAmbient" /> when the block must own its transaction.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The call begins its own unit on a context that already tracks an entity, the resource is already bound and
        /// the call cannot join it, or a joined block ends the unit.
        /// </exception>
        /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">The scope option is undefined.</exception>
        [OverloadResolutionPriority(-1)] // Keep positional default literals bound to the existing isolation overload.
        public Task<TResult> RunAsync<TResult>(
            DbContext db,
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            UnitOfWorkScopeOption scopeOption,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(db, operation, scopeOption, IsolationLevel.ReadCommitted, cancellationToken);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> at the requested isolation level.
        /// Use <see cref="UnitOfWorkScopeOption.RejectAmbient" /> when the block must own its transaction.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The call begins its own unit on a context that already tracks an entity, the resource is already bound and
        /// the call cannot join it, or a joined block ends the unit.
        /// </exception>
        /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">The scope option is undefined.</exception>
        [OverloadResolutionPriority(-1)] // Keep positional default literals bound to the existing isolation overload.
        public Task<TResult> RunAsync<TResult>(
            DbContext db,
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            UnitOfWorkScopeOption scopeOption,
            IsolationLevel isolation,
            CancellationToken cancellationToken = default
        )
        {
            return factory.RunAsync(db, operation, scopeOption, isolation, retry: null, cancellationToken);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> at the requested isolation level with the supplied replay policy.
        /// Use <see cref="UnitOfWorkScopeOption.RejectAmbient" /> when the block must own its transaction.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The call begins its own unit on a context that already tracks an entity, the resource is already bound and
        /// the call cannot join it, or a joined block ends the unit.
        /// </exception>
        /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">The scope option is undefined.</exception>
        public Task<TResult> RunAsync<TResult>(
            DbContext db,
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            UnitOfWorkScopeOption scopeOption,
            IsolationLevel isolation,
            RetryStrategyOptions? retry,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(factory);
            Argument.IsNotNull(operation);

            return _RunCoreAsync<ResultBlock<TResult>, TResult>(
                factory,
                db,
                new ResultBlock<TResult>(operation),
                scopeOption,
                isolation,
                retry,
                cancellationToken
            );
        }
    }

    private static async ValueTask<IUnitOfWork> _BeginAsync(
        IUnitOfWorkFactory factory,
        DbContext db,
        IsolationLevel isolation,
        bool rejectRetryingStrategy,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(factory);
        Argument.IsNotNull(db);

        // An owning begin on a context (or connection) that already carries a live unit is refused: RunAsync is the
        // join, and a second transaction on the same context is never the answer. A stale unit is abandoned inline,
        // so its transaction is gone before the begin below.
        await DbContextUnitOfWorkBinding.ThrowIfBoundAsync(db).ConfigureAwait(false);

        _ThrowIfInTransaction(db);

        if (rejectRetryingStrategy)
        {
            var strategy = db.Database.CreateExecutionStrategy();

            if (strategy.RetriesOnFailure)
            {
                throw new InvalidOperationException(
                    $"The configured execution strategy '{strategy.GetType().FullName}' does not support user-initiated transactions. "
                        + "Use the execution strategy returned by 'Database.CreateExecutionStrategy()' to execute all the operations in the transaction as a retriable unit."
                        + " Use IUnitOfWorkFactory.RunAsync(db, …) to run the unit of work as a retriable block."
                );
            }
        }

        var transaction = await db.Database.BeginTransactionAsync(isolation, cancellationToken).ConfigureAwait(false);
        var resource = new EfUnitOfWorkResource(db, transaction, owned: true);

        try
        {
            var unit = factory.Enlist(resource);
            DbContextUnitOfWorkBinding.Bind(db, unit);

            return unit;
        }
        catch
        {
            // No unit owns the transaction yet, so an app's own factory that throws would leave it open on the context.
            await resource.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

            throw;
        }
    }

    private static void _ThrowIfInTransaction(DbContext db)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException(_ExistingTransactionMessage);
        }
    }

    private static async Task<TResult> _RunCoreAsync<TBlock, TResult>(
        IUnitOfWorkFactory factory,
        DbContext db,
        TBlock block,
        UnitOfWorkScopeOption scopeOption,
        IsolationLevel isolation,
        RetryStrategyOptions? retry,
        CancellationToken cancellationToken
    )
        where TBlock : struct, IUnitOfWorkBlock<TResult>
    {
        Argument.IsNotNull(factory);
        Argument.IsNotNull(db);

        var strategy = db.Database.CreateExecutionStrategy();

        // Independent of the strategy, as the refusal of a tracked entity is: a host whose strategy never retries (SQLite
        // in a test) finds what production would.
        var rehearse = UnitOfWorkRunner.Rehearses(factory);

        // A call that passed a policy can replay under a strategy that never retries, and a rehearsed one runs again
        // under any strategy, so the tracker reset follows every source of a second run.
        var replayGuard = new DbContextReplayGuard(
            db,
            strategy.RetriesOnFailure || retry is not null || rehearse,
            rehearse
        );
        IUnitOfWorkExecutionStrategy replayLoop = retry is null
            ? new EfUnitOfWorkExecutionStrategy(strategy)
            : new EfConflictReplayExecutionStrategy(strategy, retry);

        try
        {
            return await UnitOfWorkRunner
                .RunAsync<DbContextSource, GuardedBlock<TBlock, TResult>, TResult>(
                    new DbContextSource(factory, db, isolation, hasReplayPolicy: retry is not null, replayGuard),
                    new GuardedBlock<TBlock, TResult>(replayGuard, block),
                    scopeOption,
                    isolation,
                    hasReplayPolicy: retry is not null,
                    replayLoop,
                    rehearse,
                    UnitOfWorkRunner.LoggerFor(factory),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            replayGuard.AfterRun();
        }
    }

    // A lambda that drops the unit would cost every call a closure and a delegate.
    private readonly struct UnitlessResultBlock<TResult>(Func<CancellationToken, Task<TResult>> operation)
        : IUnitOfWorkBlock<TResult>
    {
        public Task<TResult> InvokeAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken) =>
            operation(cancellationToken);
    }

    private readonly struct UnitlessVoidBlock(Func<CancellationToken, Task> operation) : IUnitOfWorkBlock<bool>
    {
        public async Task<bool> InvokeAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
        {
            await operation(cancellationToken).ConfigureAwait(false);

            return true;
        }
    }

    private readonly struct DbContextSource(
        IUnitOfWorkFactory factory,
        DbContext db,
        IsolationLevel isolation,
        bool hasReplayPolicy,
        DbContextReplayGuard replayGuard
    ) : IUnitOfWorkSource
    {
        public async ValueTask<IUnitOfWork?> FindJoinedAsync(UnitOfWorkScopeOption scopeOption)
        {
            var joined = await DbContextUnitOfWorkBinding
                .TryGetForRunAsync(db, scopeOption, isolation, hasReplayPolicy)
                .ConfigureAwait(false);

            // Only a call that begins its own unit needs an empty tracker. A joined block works on what its owner
            // tracks. An open transaction is named first: enlisting it lets the block join with its tracked entities,
            // while an empty tracker alone would still meet this refusal at the begin. The lookup already abandoned a
            // stale unit, so its transaction is not reported here.
            if (joined is null)
            {
                _ThrowIfInTransaction(db);
                RawInboxAttempt.ThrowIfRunning();
                replayGuard.ThrowIfTracksEntities();
            }

            return joined;
        }

        public async ValueTask<IUnitOfWork> BeginAsync(CancellationToken cancellationToken)
        {
            replayGuard.BeforeAttempt();

            // Retries are legal here: this begin runs inside the strategy, so the retrying check is suppressed and a
            // transient failure replays with a fresh unit and transaction.
            return replayGuard.Began(
                await _BeginAsync(factory, db, isolation, rejectRetryingStrategy: false, cancellationToken)
                    .ConfigureAwait(false)
            );
        }
    }

    /// <summary>The caller's block under the context's replay guard.</summary>
    private readonly struct GuardedBlock<TBlock, TResult>(DbContextReplayGuard replayGuard, TBlock block)
        : IUnitOfWorkBlock<TResult>
        where TBlock : struct, IUnitOfWorkBlock<TResult>
    {
        public Task<TResult> InvokeAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
        {
            return replayGuard.RunAsync<TBlock, TResult>(unitOfWork, block, cancellationToken);
        }
    }
}
