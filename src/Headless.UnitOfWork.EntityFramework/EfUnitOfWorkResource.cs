// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Diagnostics;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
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
        IUnitOfWorkPreDrainCleanup,
        IConnectionBindingResource
{
    private const string _SupersededLeaseMessage =
        "This unit of work belongs to a previous DbContext lease or superseded connection binding and can no longer commit.";

    private readonly DbContext _db;
    private readonly IDbContextTransaction _transaction;
    private readonly DbTransaction? _providerTransaction;
    private readonly DbContextId _contextId;
    private SharedConnectionContexts? _sharedContexts;
    private long _bindingGeneration;
    private long _transactionGeneration;
    private int _finished;

    public EfUnitOfWorkResource(DbContext db, IDbContextTransaction transaction, bool owned)
    {
        _db = db;
        _transaction = transaction;
        _providerTransaction = _TryGetProviderTransaction(transaction);
        IsOwned = owned;
        _contextId = db.ContextId;
        Connection = db.Database.GetDbConnection();
        _bindingGeneration = DbConnectionUnitOfWorkBinding.CurrentGeneration(Connection);
        _transactionGeneration = _providerTransaction is not null
            ? DbConnectionUnitOfWorkBinding.CurrentTransactionGeneration(_providerTransaction)
            : 0;
    }

    public bool IsOwned { get; }

    public DbConnection Connection { get; }

    public DbTransaction Transaction => _providerTransaction ?? _transaction.GetDbTransaction();

    public bool IsCurrentLease => _MatchesContextLease();

    public long ConnectionGeneration => Volatile.Read(ref _bindingGeneration);

    public long TransactionGeneration => Volatile.Read(ref _transactionGeneration);

    /// <summary>
    /// True once the context no longer holds this transaction, the context was disposed or returned to a pool, or a
    /// newer unit bound the underlying connection or recycled transaction. Shapes the forgotten-completion warning
    /// for an observed unit disposed without a completion verb.
    /// </summary>
    public bool IsTransactionCompleted
    {
        get
        {
            if (Volatile.Read(ref _finished) != 0 || !_MatchesContextLease())
            {
                return true;
            }

            try
            {
                var current = _db.Database.CurrentTransaction;

                return current is null || !ReferenceEquals(current, _transaction);
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }
    }

    internal SharedConnectionContexts GetOrCreateSharedContexts()
    {
        if (_sharedContexts is { } existing)
        {
            return existing;
        }

        var created = new SharedConnectionContexts(Transaction);
        return Interlocked.CompareExchange(ref _sharedContexts, created, comparand: null) ?? created;
    }

    internal bool HasSiblingContextWithTrackedEntities() => _sharedContexts?.AnyTracksEntities() == true;

    public void AttachBinding(long connectionGeneration, long transactionGeneration)
    {
        Volatile.Write(ref _bindingGeneration, connectionGeneration);
        Volatile.Write(ref _transactionGeneration, transactionGeneration);
    }

    public ValueTask PrepareCommitAsync(CancellationToken cancellationToken)
    {
        if (!_HasActiveContextTransaction())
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

        if (!_HasActiveContextTransaction())
        {
            throw new InvalidOperationException(_SupersededLeaseMessage);
        }

        var providerTransaction = Transaction;
        var cancelledBeforeCommit = cancellationToken.IsCancellationRequested;
        var transactionCommitted = false;
        IDisposable? subscription = null;

        if (_TryGetDiagnosticListener(_db) is { } listener)
        {
            subscription = listener.Subscribe(
                new TransactionCommittedObserver(providerTransaction, () =>
                    Volatile.Write(ref transactionCommitted, true)
                ),
                static name =>
                    string.Equals(name, RelationalEventId.TransactionCommitted.Name, StringComparison.Ordinal)
            );
        }

        try
        {
            await _transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var cancelledDuringCommit = !cancelledBeforeCommit && cancellationToken.IsCancellationRequested;
            var reported = ClassifyCommitFault(
                providerTransaction,
                exception,
                cancelledBeforeCommit,
                subscription is null ? null : Volatile.Read(ref transactionCommitted),
                cancelledDuringCommit
            );
            if (ReferenceEquals(reported, exception))
            {
                throw;
            }

            throw reported;
        }
        finally
        {
            subscription?.Dispose();
        }
    }

    public ValueTask ReleaseAfterCommitAsync()
    {
        if (!IsOwned || !_MatchesContextLease() || Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        return _transaction.DisposeAsync();
    }

    public void ReleaseBeforeDrain() => _sharedContexts?.Dispose();

    internal static Exception ClassifyCommitFault(
        DbTransaction providerTransaction,
        Exception exception,
        bool cancelledBeforeCommit,
        bool? transactionCommitted = null,
        bool cancelledDuringCommit = false
    )
    {
        if (
            exception is UnitOfWorkInDoubtException
            || (cancelledBeforeCommit && exception is OperationCanceledException)
        )
        {
            return exception;
        }

        if (transactionCommitted is true)
        {
            return new UnitOfWorkInDoubtException(exception);
        }

        if (InDoubtCommitFaults.Classify(exception, cancelledBeforeCommit, cancelledDuringCommit) is { } inDoubt)
        {
            return inDoubt;
        }

        // A server-rejected commit (such as PostgreSQL 40001 or a deferred constraint violation, or a SQL Server
        // statement error) also ends the provider transaction before throwing, so when TransactionCommitted was
        // observed and did not fire, the database exception itself establishes rollback.
        if (transactionCommitted is false && RelationalFaults.FindDatabaseException(exception) is not null)
        {
            return exception;
        }

        // When TransactionCommitted was not observed, or for non-database faults (such as post-commit cleanup), an
        // already-ended provider transaction cannot prove rollback.
        return _IsProviderTransactionCompleted(providerTransaction)
            ? new UnitOfWorkInDoubtException(exception)
            : exception;
    }

    public async ValueTask RollbackAsync(CancellationToken cancellationToken)
    {
        if (!IsOwned || !_MatchesContextLease() || Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return;
        }

        bool transactionStillCurrent;
        try
        {
            var current = _db.Database.CurrentTransaction;
            transactionStillCurrent = current is not null && ReferenceEquals(current, _transaction);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            // The transaction may already have finished (a race with the caller, a disposed context, or a second
            // rollback attempt); a dispose of a finished IDbContextTransaction is safe, a rollback of one is not.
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
                try
                {
                    await _transaction.DisposeAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // The context was disposed before the unit finished rolling back.
                }
            }
        }
    }

    private bool _HasActiveContextTransaction()
    {
        if (!_MatchesContextLease())
        {
            return false;
        }

        try
        {
            return ReferenceEquals(_db.Database.CurrentTransaction, _transaction);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private bool _MatchesContextLease()
    {
        try
        {
            // Probe _db.Database first: EF Core's DbContext.ContextId does not call CheckDisposed(), whereas
            // DbContext.Database throws ObjectDisposedException on both disposed and idle-in-pool contexts.
            var database = _db.Database;

            return _db.ContextId == _contextId
                && ReferenceEquals(database.GetDbConnection(), Connection)
                && DbConnectionUnitOfWorkBinding.IsCurrent(Connection, Volatile.Read(ref _bindingGeneration))
                && (
                    _providerTransaction is null
                    || (
                        DbConnectionUnitOfWorkBinding.IsCurrentTransaction(
                            _providerTransaction,
                            Volatile.Read(ref _transactionGeneration)
                        ) && _IsTransactionNotRebound(_providerTransaction)
                    )
                );
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private bool _IsTransactionNotRebound(DbTransaction providerTransaction)
    {
        try
        {
            var owner = providerTransaction.Connection;

            return owner is null || ReferenceEquals(owner, Connection);
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static DbTransaction? _TryGetProviderTransaction(IDbContextTransaction transaction)
    {
        try
        {
            return transaction.GetDbTransaction();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static bool _IsProviderTransactionCompleted(DbTransaction providerTransaction)
    {
        try
        {
            if (providerTransaction.Connection is null)
            {
                return true;
            }

            // Npgsql keeps Connection populated after completion, but its IsolationLevel getter refuses a finished transaction.
            _ = providerTransaction.IsolationLevel;
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return true;
        }
    }

    private static DiagnosticListener? _TryGetDiagnosticListener(DbContext db)
    {
        try
        {
            var logger =
                db.GetInfrastructure().GetService(typeof(IDiagnosticsLogger<DbLoggerCategory.Database.Transaction>))
                as IDiagnosticsLogger<DbLoggerCategory.Database.Transaction>;

            return logger?.DiagnosticSource as DiagnosticListener;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private sealed class TransactionCommittedObserver(DbTransaction expectedTransaction, Action onCommitted)
        : IObserver<KeyValuePair<string, object?>>
    {
        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (
                string.Equals(value.Key, RelationalEventId.TransactionCommitted.Name, StringComparison.Ordinal)
                && value.Value is TransactionEndEventData { Transaction: { } committed }
                && ReferenceEquals(committed, expectedTransaction)
            )
            {
                onCommitted();
            }
        }
    }
}
