// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Runtime.ExceptionServices;
using Headless.Sql;

namespace Headless.Jobs.Internal;

/// <summary>
/// Runs the store's autonomous operations: each opens its own connection, outside the caller's ambient transaction, and
/// retries what the database rolled back. A write enlisted in a caller's transaction never goes through here, because
/// only the caller can repeat that transaction.
/// </summary>
/// <remarks>
/// Retries wait real time, never the registered application clock: that clock may never advance, which would hang a
/// recovery from a deadlock.
/// </remarks>
internal sealed class JobsSqlRunner(RelationalJobsStorage storage)
{
    public JobsSession Session(DbConnection connection, DbTransaction? transaction)
    {
        return new JobsSession(connection, transaction, storage.Tables, storage.CommandTimeoutSeconds);
    }

    /// <summary>Runs reads only, so any transient fault is safe to repeat.</summary>
    public Task<T> ReadAsync<T>(
        string operation,
        Func<JobsSession, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    )
    {
        return SqlAutonomousRead
            .RunAsync(
                operation,
                storage.CreateConnection,
                (connection, ct) => body(Session(connection, transaction: null), ct),
                TimeProvider.System,
                cancellationToken
            )
            .AsTask();
    }

    /// <summary>Runs the body in one READ COMMITTED transaction and commits it.</summary>
    public Task<T> TransactionAsync<T>(
        string operation,
        Func<JobsSession, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    )
    {
        return SqlAutonomousTransaction
            .RunAsync(
                operation,
                storage.CreateConnection,
                (connection, transaction, ct) => body(Session(connection, transaction), ct),
                TimeProvider.System,
                cancellationToken
            )
            .AsTask();
    }

    /// <summary>
    /// Runs a write of one statement without a transaction around it, where the engine allows that. A body of several
    /// statements starts over from its first on a retry, so each must be safe to repeat after it committed.
    /// </summary>
    public Task<T> StatementAsync<T>(
        string operation,
        Func<JobsSession, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    )
    {
        return _StatementAsync(operation, body, retryBudget: null, cancellationToken);
    }

    /// <summary>
    /// <see cref="StatementAsync{T}" /> whose retries all finish within <paramref name="retryBudget" />, so a renewal
    /// never outlives its own cadence recovering from a deadlock.
    /// </summary>
    public Task<T> StatementWithinAsync<T>(
        string operation,
        TimeSpan retryBudget,
        Func<JobsSession, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    )
    {
        return _StatementAsync(operation, body, retryBudget, cancellationToken);
    }

    private async Task<T> _StatementAsync<T>(
        string operation,
        Func<JobsSession, CancellationToken, Task<T>> body,
        TimeSpan? retryBudget,
        CancellationToken cancellationToken
    )
    {
        // A SQLite RETURNING write reports its rows before it commits, and a concurrent rollback-journal reader can
        // still make that commit fail, so the write needs a transaction whose commit is observed.
        var transactional = storage.Tables.IsSqlite;
        var startedAt = TimeProvider.System.GetTimestamp();
        ExceptionDispatchInfo? lastFault = null;

        return await SqlAutonomousTransaction
            .RetryAsync(
                operation,
                async (attempt, ct) =>
                {
                    using var budget = _RemainingBudget(attempt, retryBudget, startedAt, lastFault);
                    using var linked = budget is null
                        ? null
                        : CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
                    var token = linked?.Token ?? ct;

                    try
                    {
                        if (transactional)
                        {
                            // Microsoft.Data.Sqlite waits out another writer's lock on the calling thread.
                            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                        }

                        await using var connection = storage.CreateConnection();
                        await SqlCancellation.ObserveAsync(connection.OpenAsync(token), token).ConfigureAwait(false);
                        attempt.MarkConnectionOpened();

                        if (!transactional)
                        {
                            return await body(Session(connection, transaction: null), token).ConfigureAwait(false);
                        }

                        await using var transaction = await connection
                            .BeginTransactionAsync(IsolationLevel.ReadCommitted, token)
                            .ConfigureAwait(false);
                        var result = await body(Session(connection, transaction), token).ConfigureAwait(false);
                        attempt.MarkCommitStarted();
                        // The result describes what the statements decided, so a late cancel must not undo it.
                        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);

                        return result;
                    }
                    catch (Exception exception)
                        when (!attempt.CommitStarted
                            && budget is { IsCancellationRequested: true }
                            && !ct.IsCancellationRequested
                            && (
                                exception is OperationCanceledException
                                || SqlCancellation.IsCancellation(exception, budget.Token)
                            )
                        )
                    {
                        attempt.MarkCommitStarted();
                        lastFault!.Throw();

                        throw;
                    }
                    catch (Exception exception)
                        when (exception is not OperationCanceledException
                            && !SqlCancellation.IsCancellation(exception, ct)
                        )
                    {
                        lastFault = ExceptionDispatchInfo.Capture(exception);

                        // Without a transaction the statement may have committed, so once the connection is open only a
                        // fault the database rolled back is repeated. A spent budget ends the call before the next delay.
                        if (
                            (!transactional && attempt.ConnectionOpened && !_IsRolledBack(exception))
                            || _IsSpent(retryBudget, startedAt)
                        )
                        {
                            attempt.MarkCommitStarted();
                        }

                        throw;
                    }
                },
                TimeProvider.System,
                onRetry: null,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static bool _IsSpent(TimeSpan? retryBudget, long startedAt)
    {
        return retryBudget is { } budget && TimeProvider.System.GetElapsedTime(startedAt) >= budget;
    }

    private static CancellationTokenSource? _RemainingBudget(
        SqlAutonomousAttempt attempt,
        TimeSpan? retryBudget,
        long startedAt,
        ExceptionDispatchInfo? lastFault
    )
    {
        // The budget bounds only the retries; the first attempt is bounded by the caller like any other call.
        if (retryBudget is not { } budget || lastFault is null)
        {
            return null;
        }

        var remaining = budget - TimeProvider.System.GetElapsedTime(startedAt);

        if (remaining <= TimeSpan.Zero)
        {
            // Without this the fault would be judged transient again and every remaining attempt would be spent.
            attempt.MarkCommitStarted();
            lastFault.Throw();
        }

        return new CancellationTokenSource(remaining, TimeProvider.System);
    }

    private bool _IsRolledBack(Exception exception)
    {
        return exception is JobsKeyLockDeadlockException
            || storage.Dialect.Classify(exception) is SqlErrorKind.Deadlock or SqlErrorKind.SerializationConflict;
    }
}
