// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Transactions;
using Headless.Checks;
using Headless.Threading;
using Headless.UnitOfWork;
using IsolationLevel = System.Data.IsolationLevel;

namespace Headless.Sql;

/// <summary>
/// Runs one store call on its own connection and READ COMMITTED transaction, commits it, and retries a transient
/// fault raised before the commit started: whatever <see cref="RelationalTransientFaults" /> classifies as transient
/// (a deadlock, a serialization conflict, a lock timeout, a dropped connection, a capacity fault), except a command
/// that ran past its timeout.
/// </summary>
/// <remarks>
/// <para>
/// A command that ran past its timeout is never repeated, although PostgreSQL's driver calls it transient: another
/// attempt would hold the caller, and load the database, for the whole timeout again. A timeout raised while the
/// connection opens is retried, because no statement ran.
/// </para>
/// <para>
/// A fault raised once the commit started is never retried, whatever its classification: the commit may have
/// succeeded on the server before it failed on the wire, and a retry would apply the call twice. It surfaces
/// unchanged. This is the rule the unit-of-work runner applies to its own replays.
/// </para>
/// <para>
/// A call cancelled before its commit started throws <see cref="OperationCanceledException" /> carrying the caller's
/// token, also when the driver reports the cancelled command as a database exception (SQL Server's <c>SqlException</c>
/// "Operation cancelled by user"). The <see cref="Exception.InnerException" /> is then the driver's
/// <see cref="DbException" />, also when the body threw it wrapped (EF's <c>DbUpdateException</c> around a
/// <c>SqlException</c>). A fault from the commit keeps its own type even then, because the commit may have landed.
/// </para>
/// <para>
/// The call never joins the caller's <see cref="TransactionScope" />: it commits, and stays committed, whether that
/// scope completes or rolls back. <see cref="Transaction.Current" /> is <see langword="null" /> while an attempt runs.
/// </para>
/// <para>
/// Only autonomous calls retry. A call running on a caller's connection and transaction must never be retried by the
/// store: a deadlock has already rolled that transaction back (on SQL Server later statements on the connection would
/// even autocommit one by one), so only the transaction's owner can run the whole unit again.
/// </para>
/// </remarks>
[PublicAPI]
public static class SqlAutonomousTransaction
{
    /// <summary>Runs <paramref name="body" /> in a new transaction, retrying a transient fault raised before the commit.</summary>
    /// <param name="operation">
    /// The store call this is, in <c>feature.verb</c> form (<c>fencing.grant</c>); the span and every metric carry it as
    /// <c>headless.sql.operation</c>. Pass a constant: each distinct value is a separate metric series.
    /// </param>
    /// <param name="createConnection">Creates an unopened connection; each attempt gets a new one.</param>
    /// <param name="body">The statements; they must decide everything the result reports.</param>
    /// <param name="timeProvider">The clock retries wait on.</param>
    /// <param name="cancellationToken">Token used to cancel the call and the waits between attempts.</param>
    /// <returns>The committed attempt's result.</returns>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken" /> was cancelled before the commit started, including when the driver reported
    /// the cancelled command as a database exception, which is then the <see cref="Exception.InnerException" /> (the
    /// <see cref="DbException" /> itself, not a wrapper around it).
    /// </exception>
    public static ValueTask<T> RunAsync<T>(
        string operation,
        Func<DbConnection> createConnection,
        Func<DbConnection, DbTransaction, CancellationToken, Task<T>> body,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(operation);
        Argument.IsNotNull(createConnection);
        Argument.IsNotNull(body);

        // Each attempt opens its own connection and transaction, so the victim's rolled-back transaction is already
        // disposed and the retry starts clean.
        return RetryAsync(
            operation,
            (attempt, ct) => _RunOnceAsync(createConnection, body, attempt, ct),
            timeProvider,
            onRetry: null,
            cancellationToken
        );
    }

    /// <summary>
    /// Runs <paramref name="attempt" />, and runs it again when it fails with a transient fault before it marked its
    /// commit as started, up to <see cref="TransientRetry.MaxAttempts" /> attempts in total.
    /// </summary>
    /// <param name="operation">
    /// The store call this is, in <c>feature.verb</c> form (<c>jobs.claim</c>); the span and every metric carry it as
    /// <c>headless.sql.operation</c>. Pass a constant: each distinct value is a separate metric series.
    /// </param>
    /// <param name="attempt">
    /// One self-contained attempt: it opens its own connection and transaction, calls
    /// <see cref="SqlAutonomousAttempt.MarkConnectionOpened" /> immediately after the open, and calls
    /// <see cref="SqlAutonomousAttempt.MarkCommitStarted" /> immediately before it commits.
    /// </param>
    /// <param name="timeProvider">The clock retries wait on.</param>
    /// <param name="onRetry">
    /// Called with the fault and the number of the attempt about to run, once per retry; for logging.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the call and the waits between attempts.</param>
    /// <returns>The successful attempt's result.</returns>
    /// <remarks>
    /// The fault that ends the call (a non-transient one, a command timeout, one raised after the commit started, or the
    /// last attempt's) propagates unchanged, except a database fault raised before the commit started after
    /// <paramref name="cancellationToken" /> was cancelled, which surfaces as the cancellation.
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken" /> was cancelled before the commit started, including when the driver reported
    /// the cancelled command as a database exception, which is then the <see cref="Exception.InnerException" /> (the
    /// <see cref="DbException" /> itself, not a wrapper around it).
    /// </exception>
    public static ValueTask<T> RetryAsync<T>(
        string operation,
        Func<SqlAutonomousAttempt, CancellationToken, Task<T>> attempt,
        TimeProvider timeProvider,
        Action<Exception, int>? onRetry = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(operation);
        Argument.IsNotNull(attempt);
        Argument.IsNotNull(timeProvider);

        // Unobserved calls keep the plain path: no span, no clock read, no tag building.
        return SqlAutonomousTelemetry.IsEnabled
            ? SqlAutonomousTelemetry.ObserveAsync(
                operation,
                observer => _RetryAsync(attempt, timeProvider, onRetry, observer, cancellationToken),
                timeProvider,
                cancellationToken
            )
            : _RetryAsync(attempt, timeProvider, onRetry, observer: null, cancellationToken);
    }

    private static ValueTask<T> _RetryAsync<T>(
        Func<SqlAutonomousAttempt, CancellationToken, Task<T>> attempt,
        TimeProvider timeProvider,
        Action<Exception, int>? onRetry,
        SqlAutonomousTelemetry.Observer? observer,
        CancellationToken cancellationToken
    )
    {
        if (!_HasAmbientTransaction())
        {
            return _ExecuteRetryAsync(attempt, timeProvider, onRetry, observer, cancellationToken);
        }

        // A connection opened inside the caller's scope would join it, and the caller's rollback would then undo a
        // write this call already reported as committed. Entering a suppressing TransactionScope directly on a thread
        // holding a thread-bound TransactionScope (without AsyncFlowOption.Enabled) leaves Dispose() restoring that
        // saved transaction into thread-local storage; when the outer scope has already disposed, that poisons the
        // thread with a disposed Transaction. Moving to a ThreadPool thread first drops any thread-bound scope before
        // suppressing any async-flowing one.
        return new ValueTask<T>(
            Task.Run(
                async () =>
                {
                    if (!_HasAmbientTransaction())
                    {
                        return await _ExecuteRetryAsync(attempt, timeProvider, onRetry, observer, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    using var _ = new TransactionScope(
                        TransactionScopeOption.Suppress,
                        TransactionScopeAsyncFlowOption.Enabled
                    );

                    return await _ExecuteRetryAsync(attempt, timeProvider, onRetry, observer, cancellationToken)
                        .ConfigureAwait(false);
                },
                CancellationToken.None
            )
        );
    }

    private static bool _HasAmbientTransaction()
    {
        try
        {
            return Transaction.Current is not null;
        }
        catch (InvalidOperationException)
        {
            // Reading Transaction.Current inside a completed TransactionScope throws InvalidOperationException.
            return true;
        }
    }

    private static async ValueTask<T> _ExecuteRetryAsync<T>(
        Func<SqlAutonomousAttempt, CancellationToken, Task<T>> attempt,
        TimeProvider timeProvider,
        Action<Exception, int>? onRetry,
        SqlAutonomousTelemetry.Observer? observer,
        CancellationToken cancellationToken
    )
    {
        // TransientRetry runs attempts one at a time and asks about a failure before starting the next, so the
        // attempt being judged is always the latest one.
        SqlAutonomousAttempt current = null!;
        var attemptNumber = 0;

        try
        {
            return await TransientRetry
                .RunAsync(
                    ct =>
                    {
                        current = new SqlAutonomousAttempt();
                        attemptNumber++;
                        observer?.AttemptStarted(current);

                        return new ValueTask<T>(attempt(current, ct));
                    },
                    ex =>
                    {
                        if (!current.MayRetry(ex, cancellationToken))
                        {
                            return false;
                        }

                        // TransientRetry asks only when another attempt will run, so this reports each retry once.
                        observer?.Retrying(ex, attemptNumber + 1);
                        onRetry?.Invoke(ex, attemptNumber + 1);

                        return true;
                    },
                    timeProvider,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        // SqlClient reports a command it cancelled mid-flight as a provider error ("Operation cancelled by user", "the
        // batch is aborted"); surface the cancellation the caller asked for. A commit fault keeps its own type, because
        // that commit may have landed and a cancellation would tell the caller it did not.
        catch (Exception ex)
            when (current is { CommitStarted: false } && SqlCancellation.IsCancellation(ex, cancellationToken))
        {
            throw SqlCancellation.ToOperationCanceled(ex, cancellationToken);
        }
    }

    private static async Task<T> _RunOnceAsync<T>(
        Func<DbConnection> createConnection,
        Func<DbConnection, DbTransaction, CancellationToken, Task<T>> body,
        SqlAutonomousAttempt attempt,
        CancellationToken cancellationToken
    )
    {
        // Microsoft.Data.Sqlite completes every call synchronously, waiting out another writer's lock on the calling
        // thread; yielding first hands the caller a pending task instead of blocking it through that wait.
        await Task.Yield();
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        attempt.MarkConnectionOpened();
        // Explicit so the call runs at READ COMMITTED whatever the server default or a pooled session last used: a
        // stricter level turns a lock wait or a lost insert race into a conflict, and SQL Server refuses READPAST.
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);

        var result = await body(connection, transaction, cancellationToken).ConfigureAwait(false);

        attempt.MarkCommitStarted();
        // The statements already decided and the result describes them; a late cancel must not roll back a write the
        // caller is about to be told happened.
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);

        return result;
    }
}
