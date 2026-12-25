// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs.Instrumentation;

internal abstract class JobsBaseLoggerInstrumentation(ILogger logger, IJobsOwnerIdentity ownerIdentity)
{
    // Live read so telemetry reflects the cluster/node@incarnation owner once registration completes (DisplayOwner never throws).
    protected string InstanceIdentifier => ownerIdentity.DisplayOwner;

    public abstract Activity? StartJobActivity(string activityName, JobExecutionState context);

    public virtual void LogJobStarted(Guid jobId, string functionName, string jobType)
    {
        logger.JobStarted(jobType, functionName, jobId);
    }

    public virtual void LogJobCompleted(Guid jobId, string functionName, long executionTimeMs, bool success)
    {
        logger.JobCompleted(functionName, jobId, executionTimeMs, success);
    }

    public virtual void LogJobFailed(Guid jobId, string functionName, Exception exception, int retryCount)
    {
        logger.JobFailed(exception, functionName, jobId, retryCount, exception.Message);
    }

    public virtual void LogJobCancelled(Guid jobId, string functionName, string reason)
    {
        logger.JobCancelled(functionName, jobId, reason);
    }

    public virtual void LogJobSkipped(Guid jobId, string functionName, string reason)
    {
        logger.JobSkipped(functionName, jobId, reason);
    }

    public virtual void LogCronRecoveryApplied(
        Guid cronJobId,
        string functionName,
        MissedRunPolicy policy,
        int missedCount,
        bool countIsLowerBound,
        DateTimeOffset earliestMissedAt,
        DateTimeOffset latestMissedAt,
        int skippedOccurrenceCount
    )
    {
        logger.CronRecoveryApplied(
            cronJobId,
            functionName,
            policy.ToString(),
            missedCount,
            countIsLowerBound,
            earliestMissedAt,
            latestMissedAt,
            skippedOccurrenceCount
        );
    }

    public virtual void LogCronOccurrenceSkippedForOverlap(
        Guid cronJobId,
        string functionName,
        Guid occurrenceId,
        DateTimeOffset scheduledAt,
        bool isRecoveryRun
    )
    {
        logger.CronOccurrenceSkippedForOverlap(cronJobId, functionName, occurrenceId, scheduledAt, isRecoveryRun);
    }

    public virtual void LogCronFingerprintRebased(
        Guid cronJobId,
        string functionName,
        string? previousFingerprint,
        string currentFingerprint,
        DateTimeOffset reconciledThrough,
        DateTimeOffset previousNextDueAt,
        DateTimeOffset rebasedNextDueAt
    )
    {
        logger.CronFingerprintRebased(
            cronJobId,
            functionName,
            previousFingerprint,
            currentFingerprint,
            reconciledThrough,
            previousNextDueAt,
            rebasedNextDueAt
        );
    }

    public virtual void LogSeedingDataStarted(string seedingDataType)
    {
        logger.SeedingDataStarted(seedingDataType, InstanceIdentifier);
    }

    public virtual void LogSeedingDataCompleted(string seedingDataType)
    {
        logger.SeedingDataCompleted(seedingDataType, InstanceIdentifier);
    }

    public virtual void LogRequestDeserializationFailure(
        string requestType,
        string functionName,
        Guid jobId,
        JobType type,
        Exception exception
    )
    {
        logger.RequestDeserializationFailed(exception, requestType, jobId, type);
    }
}

internal static partial class JobsBaseLoggerInstrumentationLog
{
    [LoggerMessage(
        EventId = 1001,
        Level = LogLevel.Information,
        Message = "Jobs Job started: {JobType} - {Function} ({JobId})"
    )]
    internal static partial void JobStarted(this ILogger logger, string jobType, string function, Guid jobId);

    [LoggerMessage(
        EventId = 1002,
        Level = LogLevel.Information,
        Message = "Jobs Job completed: {Function} ({JobId}) in {ExecutionTime}ms - Success: {Success}"
    )]
    internal static partial void JobCompleted(
        this ILogger logger,
        string function,
        Guid jobId,
        long executionTime,
        bool success
    );

    [LoggerMessage(
        EventId = 1003,
        Level = LogLevel.Warning,
        Message = "Jobs Job cancelled: {Function} ({JobId}) - {Reason}"
    )]
    internal static partial void JobCancelled(this ILogger logger, string function, Guid jobId, string reason);

    [LoggerMessage(
        EventId = 1004,
        Level = LogLevel.Information,
        Message = "Jobs Job skipped: {Function} ({JobId}) - {Reason}"
    )]
    internal static partial void JobSkipped(this ILogger logger, string function, Guid jobId, string reason);

    // MissedCount and CountIsLowerBound are emitted as a PAIR on purpose: "1000 missed" and "at least 1000 missed"
    // call for different operator responses, and nothing downstream can recover the distinction once it is lost.
    [LoggerMessage(
        EventId = 3240,
        Level = LogLevel.Warning,
        Message = "Cron {Function} ({CronJobId}) fell behind and was resolved by policy {Policy}: {MissedCount} "
            + "missed occurrence(s) (lower bound: {CountIsLowerBound}) spanning {EarliestMissedAt:O} to "
            + "{LatestMissedAt:O}; {SkippedOccurrenceCount} pending occurrence(s) retired."
    )]
    internal static partial void CronRecoveryApplied(
        this ILogger logger,
        Guid cronJobId,
        string function,
        string policy,
        int missedCount,
        bool countIsLowerBound,
        DateTimeOffset earliestMissedAt,
        DateTimeOffset latestMissedAt,
        int skippedOccurrenceCount
    );

    [LoggerMessage(
        EventId = 3242,
        Level = LogLevel.Information,
        Message = "Cron {Function} ({CronJobId}) occurrence {OccurrenceId} at {ScheduledAt:O} skipped by overlap "
            + "policy: an earlier occurrence was still unfinished (recovery run: {IsRecoveryRun})."
    )]
    internal static partial void CronOccurrenceSkippedForOverlap(
        this ILogger logger,
        Guid cronJobId,
        string function,
        Guid occurrenceId,
        DateTimeOffset scheduledAt,
        bool isRecoveryRun
    );

    [LoggerMessage(
        EventId = 3241,
        Level = LogLevel.Warning,
        Message = "Cron {Function} ({CronJobId}) changed evaluation fingerprint from {PreviousFingerprint} to "
            + "{CurrentFingerprint}; projection {PreviousNextDueAt:O} was re-derived from the kept watermark "
            + "{ReconciledThrough:O} to {RebasedNextDueAt:O}, and any instant the new rules place before now is "
            + "handled by the missed-run policy."
    )]
    internal static partial void CronFingerprintRebased(
        this ILogger logger,
        Guid cronJobId,
        string function,
        string? previousFingerprint,
        string currentFingerprint,
        DateTimeOffset reconciledThrough,
        DateTimeOffset previousNextDueAt,
        DateTimeOffset rebasedNextDueAt
    );

    [LoggerMessage(
        EventId = 1005,
        Level = LogLevel.Information,
        Message = "Jobs start seeding data: {JobType} ({EnvironmentName})"
    )]
    internal static partial void SeedingDataStarted(this ILogger logger, string jobType, string environmentName);

    [LoggerMessage(
        EventId = 1006,
        Level = LogLevel.Information,
        Message = "Jobs completed seeding data: {JobType} ({EnvironmentName})"
    )]
    internal static partial void SeedingDataCompleted(this ILogger logger, string jobType, string environmentName);

    [LoggerMessage(
        EventId = 1007,
        Level = LogLevel.Error,
        Message = "Jobs Job failed: {Function} ({JobId}) - Retry {RetryCount} - {Error}"
    )]
    internal static partial void JobFailed(
        this ILogger logger,
        Exception exception,
        string function,
        Guid jobId,
        int retryCount,
        string error
    );

    [LoggerMessage(
        EventId = 1008,
        Level = LogLevel.Error,
        Message = "Failed to deserialize request to {RequestType} - {JobId} - {JobType}"
    )]
    internal static partial void RequestDeserializationFailed(
        this ILogger logger,
        Exception exception,
        string requestType,
        Guid jobId,
        JobType jobType
    );
}
