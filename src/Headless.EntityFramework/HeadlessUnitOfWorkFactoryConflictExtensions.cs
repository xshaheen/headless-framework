// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Headless.EntityFramework;
using Headless.Primitives;
using Microsoft.EntityFrameworkCore;

namespace Headless.UnitOfWork;

/// <summary>
/// Runs an owned EF Core unit of work whose lost constraint race is resolved after the rollback, when the caller can
/// read the row that won.
/// </summary>
[PublicAPI]
public static class HeadlessUnitOfWorkFactoryConflictExtensions
{
    private const string _TrackedEntitiesMessage =
        "RunOrConflictAsync needs a DbContext that tracks no entities, because it clears the change tracker before it resolves a conflict and would drop the caller's pending changes. Begin on a fresh or cleared context, and load or add the entities inside the block.";

    extension(IUnitOfWorkFactory factory)
    {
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
        /// describes the conflict inside the failed save, before the rollback, and takes no asynchronous callback.
        /// </para>
        /// <para>
        /// The unit begins at <see cref="System.Data.IsolationLevel.ReadCommitted" />, commits when the block returns,
        /// and replays under the context's execution strategy as <c>RunAsync(db, …)</c> does. The resolver runs only
        /// after the database confirmed the rollback. It receives <paramref name="db" /> with an empty change tracker
        /// and no transaction. The other writer may have deleted its row again by then, so the resolver may find
        /// nothing; return <see langword="null" /> in that case.
        /// </para>
        /// <para>
        /// The original exception propagates unchanged when another constraint was violated, when the engine reported
        /// no constraint name, when <paramref name="resolve" /> returns <see langword="null" />, when the rollback
        /// failed, and when the commit itself reported the violation (a deferred constraint). An exception
        /// <paramref name="resolve" /> throws reaches the caller instead of the violation.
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
        public async Task<TResult> RunOrConflictAsync<TContext, TResult>(
            TContext db,
            Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
            string constraintName,
            Func<TContext, CancellationToken, Task<ErrorDescriptor?>> resolve,
            CancellationToken cancellationToken = default
        )
            where TContext : DbContext
        {
            Argument.IsNotNull(factory);
            Argument.IsNotNull(db);
            Argument.IsNotNull(operation);
            Argument.IsNotNullOrEmpty(constraintName);
            Argument.IsNotNull(resolve);

            IUnitOfWork? attempt = null;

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
            // transaction is gone. It stays false after a commit fault too, whose outcome may be unknown.
            catch (Exception exception)
                when (attempt is UnitOfWorkHandle { RollbackCompleted: true } && _Violates(exception, constraintName))
            {
                db.ChangeTracker.Clear();

                if (await resolve(db, cancellationToken).ConfigureAwait(false) is { } conflict)
                {
                    throw Error.Conflict(conflict).ToException(exception);
                }

                throw;
            }
        }
    }

    // Only the save's or the driver's own exception: one the block already translated, such as a ConflictException
    // with the violation inside, is the block's answer.
    private static bool _Violates(Exception exception, string constraintName)
    {
        return exception is DbUpdateException or DbException
            && HeadlessDbContextExtensions.TryGetConstraintViolation(exception, out var violation)
            && string.Equals(violation.ConstraintName, constraintName, StringComparison.Ordinal);
    }
}
