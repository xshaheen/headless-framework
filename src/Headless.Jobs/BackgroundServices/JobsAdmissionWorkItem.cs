// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs.JobsThreadPool;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs.BackgroundServices;

internal static class JobsAdmissionWorkItem
{
    /// <summary>Builds the claim-then-execute delegate: the admission-time
    /// Queued -> InProgress claim happens inside the worker (single-winner fence), with claim failures and
    /// lost races logged because the worker pool swallows delegate exceptions. The function's concurrency permit is
    /// held by the scheduler around this delegate, so a full gate never occupies a worker slot.</summary>
    public static Func<CancellationToken, Task> Create(
        JobsTaskScheduler taskScheduler,
        IInternalJobManager internalJobsManager,
        JobsExecutionTaskHandler taskHandler,
        ILogger logger,
        JobExecutionState function,
        bool isDue,
        bool runNow = false
    )
    {
        // Read now, not when the work runs: a pool that was stopped and started again in between no longer reports the
        // drain, but it gave this item up without its function's permit, so the item must not start a job.
        var lifetime = taskScheduler.Lifetime;

        return async ct =>
        {
            // A graceful stop began after this item was queued: hand the Queued claim back instead of starting it,
            // so the drain waits only for jobs that were already running. The release fences on the claim owner, so
            // it still lands after this node left membership, and it ignores the item's token, which the stop may
            // already have cancelled.
            if (lifetime.IsDraining)
            {
                await internalJobsManager
                    .ReleaseAcquiredResources([function], CancellationToken.None)
                    .ConfigureAwait(false);
                logger.LogJobAdmissionReleasedForDrain(function.JobId, function.FunctionName);
                return;
            }

            JobExecutionState[] claimed;
            try
            {
                claimed = await internalJobsManager.SetTickersInProgress([function], ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The worker pool swallows delegate exceptions; without this log a failed claim write would
                // leave the row Queued with zero operator signal until the fallback sweep re-claims it after
                // its lease lapses.
                logger.LogJobAdmissionClaimFailed(ex, function.JobId, function.FunctionName);
                return;
            }

            if (claimed.Length == 0)
            {
                logger.LogJobAdmissionClaimLost(function.JobId, function.FunctionName);
                return;
            }

            var execution = runNow
                ? taskHandler.ExecuteImmediateTaskAsync(claimed[0], ct)
                : taskHandler.ExecuteTaskAsync(claimed[0], isDue: isDue, cancellationToken: ct);
            await execution.ConfigureAwait(false);
        };
    }
}

// Shared by JobsSchedulerBackgroundService and JobsFallbackBackgroundService — the per-service ILogger
// instance keeps the log category distinct while the message shape stays in one place.
internal static partial class JobsAdmissionClaimLog
{
    [LoggerMessage(
        EventId = 3210,
        Level = LogLevel.Warning,
        Message = "Admission-time claim write for job {JobId} ({FunctionName}) failed; the row stays Queued until the fallback sweep re-claims it after its lease lapses."
    )]
    internal static partial void LogJobAdmissionClaimFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string functionName
    );

    [LoggerMessage(
        EventId = 3211,
        Level = LogLevel.Debug,
        Message = "Admission-time claim for job {JobId} ({FunctionName}) affected no rows (ownership lapsed or another wrapper won); skipping execution."
    )]
    internal static partial void LogJobAdmissionClaimLost(this ILogger logger, Guid jobId, string functionName);

    [LoggerMessage(
        EventId = 3125,
        Level = LogLevel.Information,
        Message = "Job {JobId} ({FunctionName}) was queued when the host began a graceful stop; its claim was released unstarted."
    )]
    internal static partial void LogJobAdmissionReleasedForDrain(this ILogger logger, Guid jobId, string functionName);
}
