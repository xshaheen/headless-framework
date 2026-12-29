// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.UnitOfWork;

/// <summary>
/// The EF Core unit-of-work resource: exposes the context's live connection and transaction so participants
/// (outbox writers, job writers) place durable rows inside the caller's transaction.
/// </summary>
/// <remarks>
/// Owned mode began the transaction through <c>DatabaseFacade.BeginTransactionAsync</c> and commits
/// or rolls it back on the unit's verbs, disposing the <see cref="IDbContextTransaction" /> after either —
/// the shape an <c>await using</c> block would give an application. Observed mode wraps a caller-committed
/// transaction: both verbs are no-ops, and the unit only coordinates the commit edge.
/// </remarks>
internal sealed class EfUnitOfWorkResource
    : IRelationalUnitOfWorkResource,
        IUnitOfWorkCommitPreparation,
        IUnitOfWorkCommitCleanup,
        IConnectionBindingResource
{
    private const string _SupersededLeaseMessage =
        "This unit of work belongs to a previous DbContext lease or superseded connection binding and can no longer commit.";

    private readonly DbContext _db;
    private readonly IDbContextTransaction _transaction;
    private readonly DbContextId _contextId;
    private readonly DbConnection _connection;
    private long _bindingGeneration;
    private int _finished;

    public EfUnitOfWorkResource(DbContext db, IDbContextTransaction transaction, bool owned)
    {
        _db = db;
        _transaction = transaction;
        IsOwned = owned;
        _contextId = db.ContextId;
        _connection = db.Database.GetDbConnection();
        _bindingGeneration = DbConnectionUnitOfWorkBinding.CurrentGeneration(_connection);
    }

    public bool IsOwned { get; }

    public DbConnection Connection => _db.Database.GetDbConnection();

    public DbTransaction Transaction => _transaction.GetDbTransaction();

    /// <summary>
    /// True once the context no longer holds this transaction, the pooled context moved to a new lease, or a newer
    /// unit bound the underlying connection. Shapes the forgotten-completion warning for an observed unit disposed
    /// without a completion verb.
    /// </summary>
    public bool IsTransactionCompleted =>
        Volatile.Read(ref _finished) != 0
        || !_MatchesContextLease()
        || _db.Database.CurrentTransaction is null
        || !ReferenceEquals(_db.Database.CurrentTransaction, _transaction);

    public void AttachBinding(long generation) => Volatile.Write(ref _bindingGeneration, generation);

    public ValueTask PrepareCommitAsync(CancellationToken cancellationToken)
    {
        if (!_MatchesContextLease())
        {
            throw new InvalidOperationException(_SupersededLeaseMessage);
        }

        return PostgreSqlCommitHealthCheck.VerifyAsync(Transaction, cancellationToken);
    }

    public async ValueTask CommitAsync(CancellationToken cancellationToken)
    {
        if (!IsOwned)
        {
            return;
        }

        if (!_MatchesContextLease())
        {
            throw new InvalidOperationException(_SupersededLeaseMessage);
        }

        var providerTransaction = Transaction;
        var cancelledBeforeCommit = cancellationToken.IsCancellationRequested;

        try
        {
            await _transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var reported = ClassifyCommitFault(providerTransaction, exception, cancelledBeforeCommit);
            if (ReferenceEquals(reported, exception))
            {
                throw;
            }

            throw reported;
        }
    }

    public ValueTask ReleaseAfterCommitAsync()
    {
        if (!_MatchesContextLease() || Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        return _transaction.DisposeAsync();
    }

    internal static Exception ClassifyCommitFault(
        DbTransaction providerTransaction,
        Exception exception,
        bool cancelledBeforeCommit
    )
    {
        if (
            exception is UnitOfWorkInDoubtException
            || (cancelledBeforeCommit && exception is OperationCanceledException)
        )
        {
            return exception;
        }

        // EF's commit call also runs transaction notifications and closes its connection. Even a database
        // exception may come from that work, so its type cannot establish rollback once the transaction ends.
        try
        {
            if (providerTransaction.Connection is not null)
            {
                // Npgsql keeps Connection populated after completion, but its IsolationLevel getter refuses a finished transaction.
                _ = providerTransaction.IsolationLevel;
                return exception;
            }
        }
        catch (InvalidOperationException)
        {
            // The provider no longer exposes a usable transaction, so the failure cannot prove rollback.
        }

        return new UnitOfWorkInDoubtException(exception);
    }

    public async ValueTask RollbackAsync(CancellationToken cancellationToken)
    {
        if (!IsOwned || !_MatchesContextLease() || Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return;
        }

        var transactionStillCurrent =
            _db.Database.CurrentTransaction is not null
            && ReferenceEquals(_db.Database.CurrentTransaction, _transaction);

        try
        {
            // The transaction may already have finished (a race with the caller, or a second rollback attempt);
            // a dispose of a finished IDbContextTransaction is safe, a rollback of one is not.
            if (transactionStillCurrent)
            {
                await _transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // Always: the dispose is what clears the context's CurrentTransaction. A rollback that throws on a
            // broken connection would otherwise leave the dead transaction on the context, and a replaying
            // RunAsync would then refuse its next begin as "already has an active transaction".
            if (_MatchesContextLease())
            {
                await _transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private bool _MatchesContextLease()
    {
        try
        {
            return _db.ContextId == _contextId
                && DbConnectionUnitOfWorkBinding.IsCurrent(_connection, Volatile.Read(ref _bindingGeneration));
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }
}
