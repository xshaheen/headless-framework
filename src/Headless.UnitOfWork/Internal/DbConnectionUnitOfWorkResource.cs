// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// The raw-ADO unit-of-work resource: exposes the live connection and transaction so participants (outbox, job,
/// and store writers) place their rows inside the caller's transaction.
/// </summary>
/// <remarks>
/// Owned mode began the transaction itself and commits or rolls it back on the unit's verbs, disposing the
/// transaction afterwards and closing the connection when the provider opened it. Observed mode wraps a
/// caller-committed transaction: both verbs are no-ops and the unit only coordinates the commit edge. Completion is
/// read through the driver's probe, because the drivers disagree on what a completed transaction still exposes.
/// </remarks>
internal sealed class DbConnectionUnitOfWorkResource(
    DbConnection connection,
    DbTransaction transaction,
    Func<DbTransaction, bool> isTransactionCompleted,
    bool owned,
    bool closeConnection = false
) : IRelationalUnitOfWorkResource, IUnitOfWorkCommitPreparation, IUnitOfWorkCommitCleanup, IConnectionBindingResource
{
    private const string _SupersededBindingMessage =
        "This unit of work is no longer the active binding for its connection and cannot commit.";

    private long _bindingGeneration = DbConnectionUnitOfWorkBinding.CurrentGeneration(connection);
    private long _transactionGeneration = DbConnectionUnitOfWorkBinding.CurrentTransactionGeneration(transaction);
    private int _finished;

    public bool IsOwned { get; } = owned;

    public DbConnection Connection => connection;

    public DbTransaction Transaction => transaction;

    public bool IsCurrentLease => _IsCurrentBinding();

    public long ConnectionGeneration => Volatile.Read(ref _bindingGeneration);

    public long TransactionGeneration => Volatile.Read(ref _transactionGeneration);

    public bool IsTransactionCompleted =>
        Volatile.Read(ref _finished) != 0 || !_IsCurrentBinding() || isTransactionCompleted(transaction);

    public void AttachBinding(long connectionGeneration, long transactionGeneration)
    {
        Volatile.Write(ref _bindingGeneration, connectionGeneration);
        Volatile.Write(ref _transactionGeneration, transactionGeneration);
    }

    public ValueTask PrepareCommitAsync(CancellationToken cancellationToken)
    {
        if (!_IsCurrentBinding())
        {
            throw new InvalidOperationException(_SupersededBindingMessage);
        }

        return PostgreSqlCommitHealthCheck.VerifyAsync(transaction, cancellationToken);
    }

    public ValueTask CommitAsync(CancellationToken cancellationToken)
    {
        if (!IsOwned)
        {
            return ValueTask.CompletedTask;
        }

        if (!_IsCurrentBinding())
        {
            throw new InvalidOperationException(_SupersededBindingMessage);
        }

        return new ValueTask(transaction.CommitAsync(cancellationToken));
    }

    public ValueTask ReleaseAfterCommitAsync()
    {
        if (!_IsCurrentBinding() || Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        return _FinishCoreAsync();
    }

    public async ValueTask RollbackAsync(CancellationToken cancellationToken)
    {
        if (!IsOwned || !_IsCurrentBinding() || Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return;
        }

        try
        {
            if (!isTransactionCompleted(transaction))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await _FinishCoreAsync().ConfigureAwait(false);
        }
    }

    private bool _IsCurrentBinding() =>
        DbConnectionUnitOfWorkBinding.IsCurrent(connection, Volatile.Read(ref _bindingGeneration))
        && DbConnectionUnitOfWorkBinding.IsCurrentTransaction(transaction, Volatile.Read(ref _transactionGeneration))
        && _IsTransactionNotRebound();

    private bool _IsTransactionNotRebound()
    {
        try
        {
            var owner = transaction.Connection;

            return owner is null || ReferenceEquals(owner, connection);
        }
        catch (InvalidOperationException)
        {
            // Disposed or completed transaction no longer bound to any connection (not actively recycled elsewhere).
            return true;
        }
    }

    private async ValueTask _FinishCoreAsync()
    {
        try
        {
            if (_IsCurrentBinding())
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (closeConnection && _IsCurrentBinding())
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }
}
