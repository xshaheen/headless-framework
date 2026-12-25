// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Headless.EntityFramework;
using Headless.Primitives;
using Microsoft.EntityFrameworkCore;

namespace Headless.UnitOfWork;

/// <summary>
/// Runs an owned EF Core unit of work whose constraint violation is resolved after the rollback, when the caller can
/// read the row that won a lost race.
/// </summary>
[PublicAPI]
public static class HeadlessUnitOfWorkFactoryConflictExtensions
{
    private const string _TrackedEntitiesMessage =
        "RunOrResolveAsync and RunOrConflictAsync need a DbContext that tracks no entities, because they clear the change tracker before they resolve a violation and would drop the caller's pending changes. Begin on a fresh or cleared context, and load or add the entities inside the block.";

    extension(IUnitOfWorkFactory factory)
    {
        /// <summary>
        /// Runs <paramref name="operation" /> as an owned unit of work on <paramref name="db" /> and returns its
        /// result. When it violates a constraint, rolls the unit back, then lets <paramref name="resolve" /> read the
        /// committed rows and answer with a result or an error.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Use it to return the row another writer created first, to answer more than one constraint, or to answer a
        /// violation whose engine reports no constraint name. When the answer is always a conflict on one named
        /// constraint, use <c>RunOrConflictAsync</c>.
        /// </para>
        /// <para>
        /// The unit begins at <see cref="System.Data.IsolationLevel.ReadCommitted" />, commits when the block returns,
        /// and replays under the context's execution strategy as <c>RunAsync(db, …)</c> does. The resolver runs for
        /// every constraint violation the block throws, and only after the database confirmed the rollback. It
        /// receives <paramref name="db" /> with an empty change tracker and no transaction, and a violation whose
        /// <see cref="ConstraintViolation.Entries" /> is empty. The other writer may have deleted its row again by
        /// then, so the resolver may find nothing.
        /// </para>
        /// <para>
        /// The original exception propagates when <paramref name="resolve" /> returns <see langword="null" />, when the
        /// rollback could not be confirmed, and when the commit itself reported the violation (a deferred constraint,
        /// which can surface as <see cref="UnitOfWorkInDoubtException" />). An exception <paramref name="resolve" />
        /// throws reaches the caller instead of the violation.
        /// </para>
        /// </remarks>
        /// <typeparam name="TContext">The context type.</typeparam>
        /// <typeparam name="TResult">The type of the value <paramref name="operation" /> returns.</typeparam>
        /// <param name="db">The context to operate on. It must carry no active unit of work and track no entities.</param>
        /// <param name="operation">The block receiving the unit and the cancellation token.</param>
        /// <param name="resolve">
        /// Reads the committed rows through the context it receives and returns the value to return, the error to
        /// throw, or <see langword="null" /> (an entity the query did not find included) to let the original exception propagate.
        /// </param>
        /// <param name="cancellationToken">The token passed to the block, the commit, and the resolver.</param>
        /// <returns>The result of <paramref name="operation" />, or the value <paramref name="resolve" /> returned.</returns>
        /// <exception cref="ErrorException">
        /// <paramref name="resolve" /> returned an error. The exception is the one that error is thrown as, such as
        /// <see cref="ConflictException" />, and the violation is its inner exception.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// The context or its connection already carries an active unit of work, whose owner decides the rollback, or
        /// the context already tracks entities.
        /// </exception>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
        public Task<TResult> RunOrResolveAsync<TContext, TResult>(
            TContext db,
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            Func<TContext, ConstraintViolation, CancellationToken, Task<ConstraintResolution<TResult>?>> resolve,
            CancellationToken cancellationToken = default
        )
            where TContext : DbContext
        {
            Argument.IsNotNull(resolve);

            return _RunAsync(factory, db, operation, static _ => true, resolve, cancellationToken);
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as an owned unit of work on <paramref name="db" />. When it violates the
        /// constraint named <paramref name="constraintName" />, rolls the unit back, then lets
        /// <paramref name="resolve" /> read the committed rows and describe the conflict.
        /// </summary>
        /// <inheritdoc cref="RunOrConflictAsync{TContext,TResult}" path="/typeparam|/param|/remarks|/exception" />
        public Task RunOrConflictAsync<TContext>(
            TContext db,
            Func<IUnitOfWork, CancellationToken, Task> operation,
            string constraintName,
            Func<TContext, CancellationToken, Task<ErrorDescriptor?>> resolve,
            CancellationToken cancellationToken = default
        )
            where TContext : DbContext
        {
            Argument.IsNotNull(operation);

            return factory.RunOrConflictAsync(
                db,
                async (unitOfWork, ct) =>
                {
                    await operation(unitOfWork, ct).ConfigureAwait(false);

                    return true;
                },
                constraintName,
                resolve,
                cancellationToken
            );
        }

        /// <summary>
        /// Runs <paramref name="operation" /> as an owned unit of work on <paramref name="db" /> and returns its
        /// result. When it violates the constraint named <paramref name="constraintName" />, rolls the unit back, then
        /// lets <paramref name="resolve" /> read the committed rows and describe the conflict.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Use it when the conflict error needs the row that won, such as its id. <c>SaveChangesOrConflictAsync</c>
        /// describes the conflict inside the failed save, before the rollback, and takes no asynchronous callback. To
        /// return the winning row instead of an error, use <c>RunOrResolveAsync</c>.
        /// </para>
        /// <para>
        /// The unit begins at <see cref="System.Data.IsolationLevel.ReadCommitted" />, commits when the block returns,
        /// and replays under the context's execution strategy as <c>RunAsync(db, …)</c> does. The resolver runs only
        /// after the database confirmed the rollback. It receives <paramref name="db" /> with an empty change tracker
        /// and no transaction. The other writer may have deleted its row again by then, so the
        /// resolver may find nothing; return <see langword="null" /> in that case.
        /// </para>
        /// <para>
        /// The original exception propagates when another constraint was violated, when the engine reported
        /// no constraint name, when <paramref name="resolve" /> returns <see langword="null" />, when the rollback
        /// could not be confirmed, and when the commit itself reported the violation (a deferred constraint, which can
        /// surface as <see cref="UnitOfWorkInDoubtException" />). An exception <paramref name="resolve" /> throws
        /// reaches the caller instead of the violation.
        /// </para>
        /// </remarks>
        /// <typeparam name="TContext">The context type.</typeparam>
        /// <typeparam name="TResult">The type of the value <paramref name="operation" /> returns.</typeparam>
        /// <param name="db">The context to operate on. It must carry no active unit of work and track no entities.</param>
        /// <param name="operation">The block receiving the unit and the cancellation token.</param>
        /// <param name="constraintName">
        /// The key, unique index, or constraint to resolve, as the database names it, compared ordinally.
        /// </param>
        /// <param name="resolve">
        /// Reads the committed rows through the context it receives and returns the error to throw, or
        /// <see langword="null" /> to let the original exception propagate.
        /// </param>
        /// <param name="cancellationToken">The token passed to the block, the commit, and the resolver.</param>
        /// <returns>The result of <paramref name="operation" />.</returns>
        /// <exception cref="ConflictException">
        /// The block violated <paramref name="constraintName" /> and <paramref name="resolve" /> returned an error. The
        /// violation is the inner exception.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// The context or its connection already carries an active unit of work, whose owner decides the rollback, or
        /// the context already tracks entities.
        /// </exception>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
        /// <exception cref="ArgumentException"><paramref name="constraintName" /> is empty.</exception>
        public Task<TResult> RunOrConflictAsync<TContext, TResult>(
            TContext db,
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            string constraintName,
            Func<TContext, CancellationToken, Task<ErrorDescriptor?>> resolve,
            CancellationToken cancellationToken = default
        )
            where TContext : DbContext
        {
            Argument.IsNotNullOrEmpty(constraintName);
            Argument.IsNotNull(resolve);

            return _RunAsync<TContext, TResult>(
                factory,
                db,
                operation,
                violation => string.Equals(violation.ConstraintName, constraintName, StringComparison.Ordinal),
                async (context, _, ct) =>
                    await resolve(context, ct).ConfigureAwait(false) is { } conflict
                        ? new(Error.Conflict(conflict))
                        : null,
                cancellationToken
            );
        }
    }

    private static async Task<TResult> _RunAsync<TContext, TResult>(
        IUnitOfWorkFactory factory,
        TContext db,
        Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
        Func<ConstraintViolation, bool> matches,
        Func<TContext, ConstraintViolation, CancellationToken, Task<ConstraintResolution<TResult>?>> resolve,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        Argument.IsNotNull(factory);
        Argument.IsNotNull(db);
        Argument.IsNotNull(operation);

        IUnitOfWork? attempt = null;
        ConstraintViolation? violation = null;

        try
        {
            return await factory
                .RunAsync(
                    db,
                    (unitOfWork, ct) =>
                    {
                        attempt = unitOfWork;

                        // Checked here, so an ambient unit is refused first, with its own message. A replay
                        // starts on a tracker RunAsync cleared, so it passes again.
                        return db.ChangeTracker.Entries().Any()
                            ? throw new InvalidOperationException(_TrackedEntitiesMessage)
                            : operation(unitOfWork, ct);
                    },
                    UnitOfWorkScopeOption.RejectAmbient,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        // RunAsync logs a failed rollback and rethrows the block's fault, so only the handle tells whether the
        // transaction is gone. A commit fault never counts: EF Core runs notifications inside its commit call, so a
        // violation reported there does not prove that the transaction rolled back.
        catch (Exception exception)
            when (attempt is UnitOfWorkHandle { RollbackCompleted: true }
                && _TryGetViolation(exception, out violation)
                && matches(violation)
            )
        {
            db.ChangeTracker.Clear();

            // The entries expose the losing entities, which the rollback undid.
            var answer = await resolve(db, violation with { Entries = [] }, cancellationToken).ConfigureAwait(false);

            if (answer is null)
            {
                throw;
            }

            return answer.Error is { } error ? throw error.ToException(exception) : answer.Value!;
        }
    }

    // Only the save's or the driver's own exception: one the block already translated, such as a ConflictException
    // with the violation inside, is the block's answer.
    private static bool _TryGetViolation(Exception exception, [NotNullWhen(true)] out ConstraintViolation? violation)
    {
        violation = null;

        return exception is DbUpdateException or DbException
            && HeadlessDbContextExtensions.TryGetConstraintViolation(exception, out violation);
    }
}
