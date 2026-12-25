// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Headless.EntityFramework.Testing;

/// <summary>
/// Fails matching EF Core transaction lifecycle operations (<see cref="DbTransactionOperation"/>) with a
/// caller-supplied exception, either before or after the database executes the operation (<see cref="DbFaultPoint"/>),
/// so tests can deterministically verify retry handling, lost-commit recovery, and savepoint fault paths without
/// breaking real network connections.
/// </summary>
/// <param name="exceptionFactory">Creates the exception to throw for each failed operation.</param>
/// <param name="operations">
/// Transaction operations to match. Defaults to <see cref="DbTransactionOperation.Commit"/>.
/// </param>
/// <param name="faultPoint">
/// Whether to throw before the provider executes the operation or after it completes (for example,
/// <see cref="DbTransactionOperation.Commit"/> + <see cref="DbFaultPoint.AfterExecution"/> models a lost commit reply).
/// Defaults to <see cref="DbFaultPoint.BeforeExecution"/>.
/// </param>
/// <param name="maxFailures">Maximum number of matching operations to fail. Must be at least 1. Defaults to 1.</param>
/// <param name="skipMatches">
/// Number of armed matching operations to let succeed before failing. Must be at least 0. Defaults to 0.
/// </param>
/// <param name="armed">
/// Whether the interceptor starts armed. Pass <see langword="false"/> to attach the interceptor during host setup and
/// call <see cref="Arm"/> right before the operation under test. Defaults to <see langword="true"/>.
/// </param>
/// <param name="shouldFire">
/// Optional predicate evaluated for each matching operation when armed. When <see langword="null"/>, every matching
/// operation fires.
/// </param>
/// <exception cref="ArgumentNullException"><paramref name="exceptionFactory"/> is <see langword="null"/>.</exception>
/// <exception cref="ArgumentOutOfRangeException">
/// <paramref name="operations"/> is <see cref="DbTransactionOperation.None"/> or contains unknown flags,
/// <paramref name="maxFailures"/> is less than 1, or <paramref name="skipMatches"/> is negative.
/// </exception>
[PublicAPI]
public sealed class DbTransactionFailureInterceptor(
    Func<Exception> exceptionFactory,
    DbTransactionOperation operations = DbTransactionOperation.Commit,
    DbFaultPoint faultPoint = DbFaultPoint.BeforeExecution,
    int maxFailures = 1,
    int skipMatches = 0,
    bool armed = true,
    Func<DbTransactionOperation, bool>? shouldFire = null
) : DbTransactionInterceptor
{
    private readonly Func<Exception> _exceptionFactory = Argument.IsNotNull(exceptionFactory);
    private readonly DbTransactionOperation _operations = _ValidateOperations(operations);
    private readonly DbFaultPoint _faultPoint = Argument.IsInEnum(faultPoint);
    private readonly int _maxFailures = Argument.IsPositive(maxFailures);
    private readonly int _skipMatches = Argument.IsPositiveOrZero(skipMatches);
    private readonly Func<DbTransactionOperation, bool>? _shouldFire = shouldFire;
    private int _armed = armed ? 1 : 0;
    private int _matchedCount;
    private int _failureCount;

    /// <summary>Gets whether the interceptor is currently armed to match and fail operations.</summary>
    public bool IsArmed => Volatile.Read(ref _armed) != 0;

    /// <summary>Gets how many armed matching operations have been observed since creation or the last <see cref="Reset"/>.</summary>
    public int MatchedCount => Volatile.Read(ref _matchedCount);

    /// <summary>Gets how many matching operations have been failed since creation or the last <see cref="Reset"/>.</summary>
    public int FailureCount => Volatile.Read(ref _failureCount);

    /// <summary>Gets whether at least one matching operation has been failed.</summary>
    public bool Fired => FailureCount > 0;

    /// <summary>Arms the interceptor so subsequent matching operations are counted and failed.</summary>
    public void Arm() => Volatile.Write(ref _armed, 1);

    /// <summary>Disarms the interceptor so subsequent operations pass through without affecting counts.</summary>
    public void Disarm() => Volatile.Write(ref _armed, 0);

    /// <summary>Resets <see cref="MatchedCount"/> and <see cref="FailureCount"/> to zero so the interceptor can fail again.</summary>
    public void Reset()
    {
        Volatile.Write(ref _matchedCount, 0);
        Volatile.Write(ref _failureCount, 0);
    }

    /// <inheritdoc />
    public override InterceptionResult<DbTransaction> TransactionStarting(
        DbConnection connection,
        TransactionStartingEventData eventData,
        InterceptionResult<DbTransaction> result
    )
    {
        _MaybeThrow(DbTransactionOperation.Begin, DbFaultPoint.BeforeExecution);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection,
        TransactionStartingEventData eventData,
        InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default
    )
    {
        _MaybeThrow(DbTransactionOperation.Begin, DbFaultPoint.BeforeExecution);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override DbTransaction TransactionStarted(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result
    )
    {
        if (_TryClaimFailure(DbTransactionOperation.Begin, DbFaultPoint.AfterExecution))
        {
            // EF has not stored the transaction yet; dispose it before throwing so the connection is not left pinned to
            // an orphaned transaction when a caller retries on the same connection.
            result.Dispose();
            throw _exceptionFactory();
        }

        return result;
    }

    /// <inheritdoc />
    public override async ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default
    )
    {
        if (_TryClaimFailure(DbTransactionOperation.Begin, DbFaultPoint.AfterExecution))
        {
            await result.DisposeAsync().ConfigureAwait(false);
            throw _exceptionFactory();
        }

        return result;
    }

    /// <inheritdoc />
    public override InterceptionResult TransactionCommitting(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result
    )
    {
        _MaybeThrow(DbTransactionOperation.Commit, DbFaultPoint.BeforeExecution);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        _MaybeThrow(DbTransactionOperation.Commit, DbFaultPoint.BeforeExecution);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        _MaybeThrow(DbTransactionOperation.Commit, DbFaultPoint.AfterExecution);
    }

    /// <inheritdoc />
    public override Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        _MaybeThrow(DbTransactionOperation.Commit, DbFaultPoint.AfterExecution);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override InterceptionResult TransactionRollingBack(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result
    )
    {
        _MaybeThrow(DbTransactionOperation.Rollback, DbFaultPoint.BeforeExecution);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult> TransactionRollingBackAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        _MaybeThrow(DbTransactionOperation.Rollback, DbFaultPoint.BeforeExecution);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData)
    {
        _MaybeThrow(DbTransactionOperation.Rollback, DbFaultPoint.AfterExecution);
    }

    /// <inheritdoc />
    public override Task TransactionRolledBackAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        _MaybeThrow(DbTransactionOperation.Rollback, DbFaultPoint.AfterExecution);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override InterceptionResult CreatingSavepoint(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result
    )
    {
        _MaybeThrow(DbTransactionOperation.CreateSavepoint, DbFaultPoint.BeforeExecution);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult> CreatingSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        _MaybeThrow(DbTransactionOperation.CreateSavepoint, DbFaultPoint.BeforeExecution);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override void CreatedSavepoint(DbTransaction transaction, TransactionEventData eventData)
    {
        _MaybeThrow(DbTransactionOperation.CreateSavepoint, DbFaultPoint.AfterExecution);
    }

    /// <inheritdoc />
    public override Task CreatedSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        _MaybeThrow(DbTransactionOperation.CreateSavepoint, DbFaultPoint.AfterExecution);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override InterceptionResult RollingBackToSavepoint(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result
    )
    {
        _MaybeThrow(DbTransactionOperation.RollbackToSavepoint, DbFaultPoint.BeforeExecution);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult> RollingBackToSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        _MaybeThrow(DbTransactionOperation.RollbackToSavepoint, DbFaultPoint.BeforeExecution);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override void RolledBackToSavepoint(DbTransaction transaction, TransactionEventData eventData)
    {
        _MaybeThrow(DbTransactionOperation.RollbackToSavepoint, DbFaultPoint.AfterExecution);
    }

    /// <inheritdoc />
    public override Task RolledBackToSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        _MaybeThrow(DbTransactionOperation.RollbackToSavepoint, DbFaultPoint.AfterExecution);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override InterceptionResult ReleasingSavepoint(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result
    )
    {
        _MaybeThrow(DbTransactionOperation.ReleaseSavepoint, DbFaultPoint.BeforeExecution);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult> ReleasingSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        _MaybeThrow(DbTransactionOperation.ReleaseSavepoint, DbFaultPoint.BeforeExecution);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override void ReleasedSavepoint(DbTransaction transaction, TransactionEventData eventData)
    {
        _MaybeThrow(DbTransactionOperation.ReleaseSavepoint, DbFaultPoint.AfterExecution);
    }

    /// <inheritdoc />
    public override Task ReleasedSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        _MaybeThrow(DbTransactionOperation.ReleaseSavepoint, DbFaultPoint.AfterExecution);
        return Task.CompletedTask;
    }

    private void _MaybeThrow(DbTransactionOperation operation, DbFaultPoint point)
    {
        if (_TryClaimFailure(operation, point))
        {
            throw _exceptionFactory();
        }
    }

    private bool _TryClaimFailure(DbTransactionOperation operation, DbFaultPoint point)
    {
        if (
            Volatile.Read(ref _armed) == 0
            || point != _faultPoint
            || (_operations & operation) == DbTransactionOperation.None
            || (_shouldFire is not null && !_shouldFire(operation))
        )
        {
            return false;
        }

        var matchNumber = Interlocked.Increment(ref _matchedCount);

        if (matchNumber <= _skipMatches)
        {
            return false;
        }

        return _TryClaimFailureSlot();
    }

    private bool _TryClaimFailureSlot()
    {
        while (true)
        {
            var current = Volatile.Read(ref _failureCount);

            if (current >= _maxFailures)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _failureCount, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private static DbTransactionOperation _ValidateOperations(DbTransactionOperation operations)
    {
        if (
            operations == DbTransactionOperation.None
            || (operations & ~DbTransactionOperation.All) != DbTransactionOperation.None
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(operations),
                operations,
                "At least one valid DbTransactionOperation flag must be specified."
            );
        }

        return operations;
    }
}
