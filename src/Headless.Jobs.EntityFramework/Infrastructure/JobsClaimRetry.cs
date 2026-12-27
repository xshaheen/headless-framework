// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Internal;
using Headless.Sql;
using Headless.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// Retries a native claim scope that failed with a transient fault before its commit started, on the rule
/// <see cref="SqlAutonomousTransaction.RetryAsync{T}" /> applies to every autonomous store call. Each attempt opens
/// its own <see cref="JobsClaimTransaction{TDbContext}" />, so a retry starts clean and keeps the root/descendant and
/// definition/occurrence atomicity boundaries; claims never run inside a caller's transaction, so retrying one is
/// safe. A fault from the commit is never retried, because the claim may already be durable, and neither is a statement
/// that ran past its timeout. The read that loads the claimed
/// rows after the commit runs through the same retry as its own scope.
/// </summary>
internal static partial class JobsClaimRetry
{
    // Shared by every provider's claim strategy, so one claim reports under one operation whatever the database.
    public const string ClaimTimeJobs = "jobs.claim_time_jobs";
    public const string ClaimTimedOutTimeJobs = "jobs.claim_timed_out_time_jobs";
    public const string LoadImmediateTimeJobs = "jobs.load_immediate_time_jobs";
    public const string LoadImmediateCronOccurrences = "jobs.load_immediate_cron_occurrences";
    public const string ClaimCronJobOccurrences = "jobs.claim_cron_job_occurrences";
    public const string ClaimTimedOutCronJobOccurrences = "jobs.claim_timed_out_cron_job_occurrences";

    /// <summary>Runs <paramref name="scope" />, retrying a transient fault raised before its commit.</summary>
    public static Task<TResult> RunAsync<TDbContext, TResult>(
        string operation,
        IDbContextFactory<TDbContext> dbContextFactory,
        Func<SqlAutonomousAttempt, CancellationToken, Task<TResult>> scope,
        TimeProvider timeProvider,
        ILogger logger,
        CancellationToken cancellationToken
    )
        where TDbContext : DbContext
    {
        // A claim commits on its own, so the caller's TransactionScope must not be able to undo it.
        return AmbientTransaction.RunSuppressedAsync(
            (operation, dbContextFactory, scope, timeProvider, logger, cancellationToken),
            static async state =>
            {
                // The claim owns its retry. The context's configured strategy (EnableRetryOnFailure) would refuse the attempt's
                // transaction, or replay a commit fault this retry deliberately surfaces, so the claim runs under a strategy
                // that never retries. EF runs every strategy nested inside an executing one as a pass-through.
                await using var strategyContext = await state
                    .dbContextFactory.CreateDbContextAsync(state.cancellationToken)
                    .ConfigureAwait(false);

                return await new ClaimExecutionStrategy(strategyContext)
                    .ExecuteAsync(
                        async ct =>
                            await SqlAutonomousTransaction
                                .RetryAsync(
                                    state.operation,
                                    state.scope,
                                    state.timeProvider,
                                    (ex, attemptNumber) =>
                                        LogClaimRetry(state.logger, attemptNumber, TransientRetry.MaxAttempts, ex),
                                    ct
                                )
                                .ConfigureAwait(false),
                        state.cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        );
    }

    private sealed class ClaimExecutionStrategy(DbContext context)
        : ExecutionStrategy(context, maxRetryCount: 0, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => false;
    }

    [LoggerMessage(
        EventId = 20102,
        EventName = "JobsClaimTransientRetry",
        Level = LogLevel.Warning,
        Message = "Jobs claim, or the read of the rows it claimed, failed with a transient fault; retrying attempt {AttemptNumber}/{MaxAttempts}."
    )]
    private static partial void LogClaimRetry(ILogger logger, int attemptNumber, int maxAttempts, Exception exception);
}
