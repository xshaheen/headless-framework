// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Fencing;
using Microsoft.EntityFrameworkCore;

namespace Headless.Jobs.Infrastructure;

internal sealed partial class JobsEfCorePersistenceProvider<TDbContext>
    where TDbContext : DbContext
{
    public async Task<JobScheduleResult> ScheduleKeyedTimeJobAsync(
        JobKey key,
        TimeJobEntity job,
        long? expectedGeneration = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(job);
        var intent = job.Clone();
        var (writeResult, persisted) = await _ExecuteKeyedTransactionAsync(
                async (context, ct) =>
                {
                    // The kernel stamps durable metadata, which must not survive a rolled-back attempt.
                    var candidate = intent.Clone();
                    var writeResult = await _ScheduleKeyedAsync(context, key, candidate, expectedGeneration, ct)
                        .ConfigureAwait(false);
                    return (writeResult, candidate);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        // Preserve the successful input-entity updates without exposing a failed or rejected attempt to the caller.
        if (writeResult.Result.Disposition is JobScheduleDisposition.Created or JobScheduleDisposition.Replaced)
        {
            _CopyPersistedKeyedState(job, persisted);
        }

        return writeResult.Result;
    }

    private static void _CopyPersistedKeyedState(TimeJobEntity target, TimeJobEntity persisted)
    {
        target.ScheduledAt = persisted.ScheduledAt;
        target.Request = persisted.Request;
        target.RetryDelays = persisted.RetryDelays;
        target.Id = persisted.Id;
        target.BusinessKey = persisted.BusinessKey;
        target.IntentFingerprint = persisted.IntentFingerprint;
        target.FingerprintAlgorithm = persisted.FingerprintAlgorithm;
        target.Generation = persisted.Generation;
        target.IsCurrentGeneration = persisted.IsCurrentGeneration;
        target.Status = persisted.Status;
        target.Lease = persisted.Lease;
        target.CreatedAt = persisted.CreatedAt;
        target.UpdatedAt = persisted.UpdatedAt;
    }

    // The supplied-context kernel also serves a caller-owned transaction; it never commits or starts a transaction.
    private async Task<KeyedJobWriteResult> _ScheduleKeyedAsync(
        TDbContext context,
        JobKey key,
        TimeJobEntity job,
        long? expectedGeneration,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(key);
        Argument.IsNotNull(job);
        Argument.IsPositive(expectedGeneration);
        JobIntentFingerprint.RejectOrdinaryMutation(job);
        _RejectCallerWorkflowMetadata(job);
        JobIntentFingerprint.Normalize(job);
        JobsKeyedModelConfiguration.ValidateOrdinalScope(context);
        var scope = new JobKeyScope(job.Function, job.TenantId);
        await JobsKeyLock.AcquireAsync(context, scope, key, cancellationToken).ConfigureAwait(false);
        var current = await _CurrentKey(context, scope, key)
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (current is not null && expectedGeneration is null)
        {
            return new KeyedJobWriteResult(
                JobIntentFingerprint.Result(
                    current,
                    JobIntentFingerprint.Matches(job, current)
                        ? JobScheduleDisposition.Existing
                        : JobScheduleDisposition.Conflict
                )
            );
        }

        if (expectedGeneration is not null)
        {
            if (current is null)
            {
                return new KeyedJobWriteResult(JobIntentFingerprint.Result(job: null, JobScheduleDisposition.NotFound));
            }

            if (current.Generation != expectedGeneration)
            {
                return new KeyedJobWriteResult(
                    JobIntentFingerprint.Result(current, JobScheduleDisposition.StaleGeneration)
                );
            }

            if (
                current.Status != JobStatus.Idle
                || current.Lease.State == RowLeaseState.Active
                || current.CancelRequested
            )
            {
                return new KeyedJobWriteResult(JobIntentFingerprint.Result(current, JobScheduleDisposition.Conflict));
            }
        }

        job.Id = job.Id == Guid.Empty ? GuidGenerator.Create() : job.Id;
        await JobsKeyLock
            .AcquireRunsAsync(context, current is null ? [job.Id] : [job.Id, current.Id], cancellationToken)
            .ConfigureAwait(false);
        var now = await JobsStoreClock.GetStatementUtcNowAsync(context, cancellationToken).ConfigureAwait(false);
        if (current is not null)
        {
            var affected = await context
                .Set<TimeJobEntity>()
                .Where(row =>
                    row.Id == current.Id
                    && row.IsCurrentGeneration == true
                    && row.Generation == expectedGeneration
                    && row.Status == JobStatus.Idle
                    && row.Lease.State != RowLeaseState.Active
                    && !row.CancelRequested
                )
                .ExecuteUpdateAsync(
                    setter =>
                        setter
                            .SetChangedAt()
                            .SetProperty(row => row.IsCurrentGeneration, valueExpression: false)
                            .SetProperty(row => row.Status, JobStatus.Skipped)
                            .SetProperty(row => row.SkippedReason, "Superseded by a newer keyed generation.")
                            .SetProperty(row => row.ExecutedAt, now)
                            .SetProperty(row => row.UpdatedAt, now),
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (affected != 1)
            {
                return new KeyedJobWriteResult(
                    JobIntentFingerprint.Result(
                        await _CurrentKey(context, scope, key).SingleAsync(cancellationToken).ConfigureAwait(false),
                        JobScheduleDisposition.Conflict
                    )
                );
            }

            // Replacing a keyed generation clears the superseded generation's checkpoints in the same transaction.
            await DeleteOwnerCheckpointsAsync(context, JobValueOwnerKind.TimeJob, [current.Id], cancellationToken)
                .ConfigureAwait(false);
        }

        job.BusinessKey = key.Value;
        job.IntentFingerprint = JobIntentFingerprint.Compute(job, JobIntentFingerprint.Algorithm);
        job.FingerprintAlgorithm = JobIntentFingerprint.Algorithm;
        job.Generation = checked((current?.Generation ?? 0) + 1);
        job.IsCurrentGeneration = true;
        job.Status = JobStatus.Idle;
        job.CreatedAt = job.UpdatedAt = now;
        await context.Set<TimeJobEntity>().AddAsync(job, cancellationToken).ConfigureAwait(false);
        await context.SaveChangesAndStampAsync(cancellationToken).ConfigureAwait(false);
        return new KeyedJobWriteResult(
            JobIntentFingerprint.Result(
                job,
                current is null ? JobScheduleDisposition.Created : JobScheduleDisposition.Replaced
            ),
            ReplacedRunId: current?.Id
        );
    }

    public Task<JobScheduleResult> CancelKeyedTimeJobAsync(
        JobKeyScope scope,
        JobKey key,
        long expectedGeneration,
        CancellationToken cancellationToken = default
    ) =>
        _ExecuteKeyedTransactionAsync(
            (context, ct) => _CancelKeyedAsync(context, scope, key, expectedGeneration, ct),
            cancellationToken
        );

    private Task<TResult> _ExecuteKeyedTransactionAsync<TResult>(
        Func<TDbContext, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken
    )
    {
        return ExecuteTransactionWithDeadlockRetryAsync(
            async (attempt, markCommitStarted, ct) =>
            {
                var result = await operation(attempt.DbContext, ct).ConfigureAwait(false);
                markCommitStarted();
                await attempt.CommitAsync(ct).ConfigureAwait(false);
                return result;
            },
            cancellationToken
        );
    }

    private static async Task<JobScheduleResult> _CancelKeyedAsync(
        TDbContext context,
        JobKeyScope scope,
        JobKey key,
        long expectedGeneration,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(scope);
        Argument.IsNotNull(key);
        Argument.IsPositive(expectedGeneration);
        JobsKeyedModelConfiguration.ValidateOrdinalScope(context);
        await JobsKeyLock.AcquireAsync(context, scope, key, cancellationToken).ConfigureAwait(false);
        var current = await _CurrentKey(context, scope, key)
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (current is null)
        {
            return JobIntentFingerprint.Result(job: null, JobScheduleDisposition.NotFound);
        }

        if (current.Generation != expectedGeneration)
        {
            return JobIntentFingerprint.Result(current, JobScheduleDisposition.StaleGeneration);
        }

        var now = await JobsStoreClock.GetStatementUtcNowAsync(context, cancellationToken).ConfigureAwait(false);
        var pending = await _CurrentKey(context, scope, key)
            .Where(row =>
                row.Generation == expectedGeneration
                && row.Status == JobStatus.Idle
                && row.Lease.State != RowLeaseState.Active
            )
            .ExecuteUpdateAsync(
                setter =>
                    setter
                        .SetChangedAt()
                        .SetProperty(row => row.CancelRequested, valueExpression: true)
                        .SetProperty(row => row.CancelRequestedAt, row => row.CancelRequestedAt ?? now)
                        .SetProperty(row => row.Status, JobStatus.Cancelled)
                        .SetProperty(row => row.ExecutedAt, now)
                        .SetProperty(row => row.UpdatedAt, now),
                cancellationToken
            )
            .ConfigureAwait(false);
        var requested = 0;
        if (pending == 0)
        {
            requested = await _CurrentKey(context, scope, key)
                .Where(row =>
                    row.Generation == expectedGeneration
                    && (
                        row.Status == JobStatus.Idle
                        || row.Status == JobStatus.Queued
                        || row.Status == JobStatus.InProgress
                    )
                )
                .ExecuteUpdateAsync(
                    setter =>
                        setter
                            .SetChangedAt()
                            .SetProperty(row => row.CancelRequested, valueExpression: true)
                            .SetProperty(row => row.CancelRequestedAt, row => row.CancelRequestedAt ?? now)
                            .SetProperty(row => row.UpdatedAt, now),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        var observed = await _CurrentKey(context, scope, key).SingleAsync(cancellationToken).ConfigureAwait(false);
        return JobIntentFingerprint.Result(
            observed,
            pending == 1 ? JobScheduleDisposition.Cancelled
                : requested == 1 ? JobScheduleDisposition.CancellationRequested
                : JobScheduleDisposition.Terminal
        );
    }

    private static IQueryable<TimeJobEntity> _CurrentKey(TDbContext context, JobKeyScope scope, JobKey key) =>
        context
            .Set<TimeJobEntity>()
            .AsNoTracking()
            .Where(row =>
                row.TenantId == scope.TenantId
                && row.Function == scope.Function
                && row.BusinessKey == key.Value
                && row.IsCurrentGeneration == true
            );
}
