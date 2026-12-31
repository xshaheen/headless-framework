// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Data.Common;
using Headless.Checks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.UnitOfWork;

/// <summary>
/// Runs a store's EF Core work inside a caller's unit of work: a context from the store's
/// <see cref="IDbContextFactory{TContext}" /> borrows the unit's open connection and transaction for one call, then gets
/// its own connection back.
/// </summary>
/// <remarks>
/// A seam for storage packages whose writes accept an <see cref="IUnitOfWork" />, such as the EF Core audit log, not an
/// application API. The unit may be an EF or a raw-ADO unit on the same database. The context's own connection is
/// restored before it is disposed, because a pooled context keeps a connection it does not own for its next lease.
/// A context that retries on failure does not retry inside the call: a transient fault takes the unit's transaction with
/// it, so only the code that runs the unit can replay the work.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class EntityFrameworkEnlistment
{
    /// <summary>Runs <paramref name="work" /> on a context bound to <paramref name="unitOfWork" />'s transaction.</summary>
    /// <param name="dbFactory">The store's context factory.</param>
    /// <param name="unitOfWork">The caller's unit; it must be active and carry a live relational transaction.</param>
    /// <param name="owner">The store, named in refusal messages.</param>
    /// <param name="operation">The operation, named in refusal messages.</param>
    /// <param name="work">The work to run. It must not commit, roll back, or change the context's connection.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The result of <paramref name="work" />.</returns>
    /// <exception cref="InvalidOperationException">
    /// The unit cannot host the call: it is not active, carries no live relational transaction, or targets another
    /// database. Or the context owns the connection its options supply.
    /// </exception>
    public static async Task<TResult> RunAsync<TContext, TResult>(
        IDbContextFactory<TContext> dbFactory,
        IUnitOfWork unitOfWork,
        string owner,
        string operation,
        Func<TContext, CancellationToken, Task<TResult>> work,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        Argument.IsNotNull(dbFactory);
        Argument.IsNotNull(work);

        var (connection, transaction) = RelationalEnlistment.RequireLive(
            unitOfWork,
            typeof(DbConnection),
            typeof(DbTransaction),
            owner,
            operation
        );

        var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        await using (db.ConfigureAwait(false))
        {
            var configured = RelationalOptionsExtension.Extract(db.GetService<IDbContextOptions>());

            if (configured.Connection is not null && configured.IsConnectionOwned)
            {
                throw new InvalidOperationException(
                    $"{owner} cannot run an enlisted {operation} call on {typeof(TContext).Name}, because the context owns "
                        + "the connection its options supply and would dispose it when it borrows the unit's connection. "
                        + "Configure the context with a connection string, or with contextOwnsConnection: false."
                );
            }

            var connectionString = db.Database.GetConnectionString();
            RelationalEnlistment.RequireSameDatabase(db.Database.GetDbConnection(), connection, owner, operation);

            SuspendedRetries.Begin(db);
            db.Database.SetDbConnection(connection, contextOwnsConnection: false);

            try
            {
                await db.Database.UseTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);

                return await work(db, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // Remove from any active unit's sibling set before returning the context to its pool, so another
                // request leasing this instance never collides with the owner's replay check or cleanup.
                DbContextUnitOfWorkBinding.UnregisterSibling(db);

                // Not the caller's token: the context must let go of the unit's transaction even when the work was cancelled.
                await db.Database.UseTransactionAsync(transaction: null, CancellationToken.None).ConfigureAwait(false);

                // UseTransactionAsync counted an open of the unit's connection that nothing else balances. EF Core 11
                // no longer clears that count when the connection is swapped (dotnet/efcore#39327), so the pooled
                // context would carry it into its next lease and refuse to swap connections again. EF did not open the
                // unit's connection, so this close only lowers the count and leaves the connection open.
                await db.Database.CloseConnectionAsync().ConfigureAwait(false);

                if (configured.Connection is { } supplied)
                {
                    db.Database.SetDbConnection(supplied, contextOwnsConnection: false);
                }
                else
                {
                    db.Database.SetDbConnection(connection: null, contextOwnsConnection: true);

                    // Npgsql drops the data source of its context when a connection string is set, and the string that
                    // source reports has no password. A context that still reports a string never lost its source.
                    if (db.Database.GetConnectionString() is null)
                    {
                        db.Database.SetConnectionString(connectionString);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Keeps a retrying context from refusing the unit's transaction. EF Core's retrying strategies throw on a
    /// transaction they did not begin, unless a strategy is already running in the current flow; then they run the
    /// operation once and leave the retry to that outer strategy. This one never retries, so the fault reaches the
    /// code that runs the unit.
    /// </summary>
    private sealed class SuspendedRetries(DbContext context)
        : ExecutionStrategy(context, maxRetryCount: 0, maxRetryDelay: TimeSpan.Zero)
    {
        /// <summary>
        /// Marks the current async flow. The mark ends with the async method that calls this, so nothing resets it.
        /// </summary>
        public static void Begin(DbContext context) => Current ??= new SuspendedRetries(context);

        protected override bool ShouldRetryOn(Exception exception) => false;
    }
}
