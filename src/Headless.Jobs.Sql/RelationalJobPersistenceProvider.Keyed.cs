// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.UnitOfWork;

namespace Headless.Jobs;

/// <summary>
/// Keyed scheduling: one transaction-owned lock per business key, then a locked read and a fenced transition. No write
/// here opens a savepoint, so a replacement orders its statements such that a rejected insert leaves the current
/// generation as it was, also on an engine that keeps a caller's transaction usable after a failed statement.
/// </summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    private const string _KeyedSupersededReason = "Superseded by a newer keyed generation.";

    public async Task<JobScheduleResult> ScheduleKeyedTimeJobAsync(
        JobKey key,
        TimeJobEntity job,
        long? expectedGeneration = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(job);
        var intent = job.Clone();

        var (writeResult, persisted) = await _runner
            .TransactionAsync(
                "jobs.schedule-keyed",
                async (session, ct) =>
                {
                    // The write stamps durable metadata, which must not survive a rolled-back attempt.
                    var candidate = intent.Clone();
                    var result = await _KeyedScheduleAsync(session, key, candidate, expectedGeneration, ct)
                        .ConfigureAwait(false);

                    return (result, candidate);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        _CopyPersistedKeyedState(job, persisted, writeResult.Result.Disposition);

        return writeResult.Result;
    }

    // Only a write that stored this intent is visible on the caller's entity.
    private static void _CopyPersistedKeyedState(
        TimeJobEntity target,
        TimeJobEntity persisted,
        JobScheduleDisposition disposition
    )
    {
        if (disposition is not (JobScheduleDisposition.Created or JobScheduleDisposition.Replaced))
        {
            return;
        }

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

    public Task<JobScheduleResult> CancelKeyedTimeJobAsync(
        JobKeyScope scope,
        JobKey key,
        long expectedGeneration,
        CancellationToken cancellationToken = default
    )
    {
        return _runner.TransactionAsync(
            "jobs.cancel-keyed",
            (session, ct) => _KeyedCancelAsync(session, scope, key, expectedGeneration, ct),
            cancellationToken
        );
    }

    public async Task<KeyedJobWriteResult> WriteKeyedTimeJobAsync(
        JobKey key,
        TimeJobEntity job,
        long? expectedGeneration,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        ValidateContext(relationalResource, CoordinatedContextValidation.Keyed);
        var session = _runner.Session(relationalResource.Connection, relationalResource.Transaction);

        Argument.IsNotNull(job);
        // A failed or refused write must leave the caller's entity as it was.
        var candidate = job.Clone();
        var write = await _KeyedScheduleAsync(session, key, candidate, expectedGeneration, cancellationToken)
            .ConfigureAwait(false);
        _CopyPersistedKeyedState(job, candidate, write.Result.Disposition);

        return write with
        {
            Result = write.Result with { IsProvisional = true },
        };
    }

    public async Task<JobScheduleResult> CancelKeyedTimeJobAsync(
        JobKeyScope scope,
        JobKey key,
        long expectedGeneration,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        ValidateContext(relationalResource, CoordinatedContextValidation.Keyed);
        var session = _runner.Session(relationalResource.Connection, relationalResource.Transaction);

        var result = await _KeyedCancelAsync(session, scope, key, expectedGeneration, cancellationToken)
            .ConfigureAwait(false);

        return result with
        {
            IsProvisional = true,
        };
    }

    // Runs on an autonomous or a caller-owned transaction; it never starts or commits one.
    private async Task<KeyedJobWriteResult> _KeyedScheduleAsync(
        JobsSession session,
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

        var scope = new JobKeyScope(job.Function, job.TenantId);
        await JobsKeyLock.AcquireAsync(session, scope, key, cancellationToken).ConfigureAwait(false);
        var current = await _KeyedReadCurrentAsync(session, scope, key, cancellationToken).ConfigureAwait(false);

        if (current is not null && expectedGeneration is null)
        {
            var disposition = JobIntentFingerprint.Matches(job, current)
                ? JobScheduleDisposition.Existing
                : JobScheduleDisposition.Conflict;

            return new KeyedJobWriteResult(JobIntentFingerprint.Result(current, disposition));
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

        job.Id = job.Id == Guid.Empty ? guidGenerator.Create() : job.Id;
        await JobsKeyLock
            .AcquireRunsAsync(session, current is null ? [job.Id] : [job.Id, current.Id], cancellationToken)
            .ConfigureAwait(false);
        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);

        job.BusinessKey = key.Value;
        job.IntentFingerprint = JobIntentFingerprint.Compute(job, JobIntentFingerprint.Algorithm);
        job.FingerprintAlgorithm = JobIntentFingerprint.Algorithm;
        job.Generation = checked((current?.Generation ?? 0) + 1);
        job.Status = JobStatus.Idle;
        job.CreatedAt = job.UpdatedAt = now;
        // A replacement starts beside the current generation, which still holds the key's unique current slot.
        job.IsCurrentGeneration = current is null;
        await session.InsertTimeJobsAsync([job], cancellationToken).ConfigureAwait(false);

        if (current is null)
        {
            return new KeyedJobWriteResult(JobIntentFingerprint.Result(job, JobScheduleDisposition.Created));
        }

        if (!await _KeyedSupersedeAsync(session, current, now, cancellationToken).ConfigureAwait(false))
        {
            await _KeyedDiscardAsync(session, job.Id, cancellationToken).ConfigureAwait(false);
            var observed = await _KeyedReadCurrentAsync(session, scope, key, cancellationToken).ConfigureAwait(false);

            return new KeyedJobWriteResult(JobIntentFingerprint.Result(observed, JobScheduleDisposition.Conflict));
        }

        await _KeyedPromoteAsync(session, job.Id, cancellationToken).ConfigureAwait(false);
        job.IsCurrentGeneration = true;
        await _DeleteOwnerCheckpointsAsync(session, JobValueOwnerKind.TimeJob, [current.Id], cancellationToken)
            .ConfigureAwait(false);

        return new KeyedJobWriteResult(
            JobIntentFingerprint.Result(job, JobScheduleDisposition.Replaced),
            ReplacedRunId: current.Id
        );
    }

    private async Task<JobScheduleResult> _KeyedCancelAsync(
        JobsSession session,
        JobKeyScope scope,
        JobKey key,
        long expectedGeneration,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(scope);
        Argument.IsNotNull(key);
        Argument.IsPositive(expectedGeneration);

        await JobsKeyLock.AcquireAsync(session, scope, key, cancellationToken).ConfigureAwait(false);
        var current = await _KeyedReadCurrentAsync(session, scope, key, cancellationToken).ConfigureAwait(false);

        if (current is null)
        {
            return JobIntentFingerprint.Result(job: null, JobScheduleDisposition.NotFound);
        }

        if (current.Generation != expectedGeneration)
        {
            return JobIntentFingerprint.Result(current, JobScheduleDisposition.StaleGeneration);
        }

        var table = Tables.TimeJobs;
        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);

        var cancel = JobsRowSet.For(Tables, table).Expression(table.CancelRequested, Tables.True);
        cancel.Expression(
            table.CancelRequestedAt,
            $"COALESCE({table.CancelRequestedAt}, {cancel.Parameter((c, name) => c.Instant(name, now))})"
        );
        cancel
            .Expression(table.Status, _Literal(JobStatus.Cancelled))
            .Value(table.ExecutedAt, (c, name) => c.Instant(name, now))
            .Value(table.UpdatedAt, (c, name) => c.Instant(name, now));

        var pending = await _KeyedUpdateCurrentAsync(
                session,
                scope,
                key,
                expectedGeneration,
                cancel,
                $"{table.Status} = {_Literal(JobStatus.Idle)} AND {table.LeaseState} <> {_ActiveLease}",
                cancellationToken
            )
            .ConfigureAwait(false);
        var requested = 0;

        if (pending == 0)
        {
            var request = JobsRowSet.For(Tables, table).Expression(table.CancelRequested, Tables.True);
            request.Expression(
                table.CancelRequestedAt,
                $"COALESCE({table.CancelRequestedAt}, {request.Parameter((c, name) => c.Instant(name, now))})"
            );
            request.Value(table.UpdatedAt, (c, name) => c.Instant(name, now));

            requested = await _KeyedUpdateCurrentAsync(
                    session,
                    scope,
                    key,
                    expectedGeneration,
                    request,
                    $"{table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)}, {_Literal(JobStatus.InProgress)})",
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        var observed = await _KeyedReadCurrentAsync(session, scope, key, cancellationToken).ConfigureAwait(false);

        return JobIntentFingerprint.Result(
            observed,
            pending == 1 ? JobScheduleDisposition.Cancelled
                : requested == 1 ? JobScheduleDisposition.CancellationRequested
                : JobScheduleDisposition.Terminal
        );
    }

    private string _KeyedCurrentFilter(JobKeyScope scope)
    {
        var table = Tables.TimeJobs;
        var tenant = scope.TenantId is null ? $"{table.TenantId} IS NULL" : $"{table.TenantId} = @keyTenant";

        return $"{tenant} AND {table.Function} = @keyFunction AND {table.BusinessKey} = @keyValue "
            + $"AND {table.IsCurrentGeneration} = {Tables.True}";
    }

    private static JobsCommand _KeyedBindCurrent(JobsCommand command, JobKeyScope scope, JobKey key)
    {
        if (scope.TenantId is not null)
        {
            command.Text("keyTenant", scope.TenantId, JobsColumnLengths.Name);
        }

        return command
            .Text("keyFunction", scope.Function, JobsColumnLengths.Name)
            .Text("keyValue", key.Value, JobsColumnLengths.Name);
    }

    private async Task<TimeJobEntity?> _KeyedReadCurrentAsync(
        JobsSession session,
        JobKeyScope scope,
        JobKey key,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        await using var command = session.Command(
            $"SELECT {table.ColumnList} FROM {table.Sql} WHERE {_KeyedCurrentFilter(scope)}"
        );

        return await _KeyedBindCurrent(command, scope, key)
            .ReadFirstAsync(JobsRows.TimeJob, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<int> _KeyedUpdateCurrentAsync(
        JobsSession session,
        JobKeyScope scope,
        JobKey key,
        long generation,
        JobsRowSet set,
        string condition,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        await using var command = session.Command(
            $"""
            UPDATE {table.Sql}
            SET {set.Assignments()}
            WHERE {_KeyedCurrentFilter(scope)} AND {table.Generation} = @keyGeneration AND {condition}
            """
        );
        set.Bind(command);

        return await _KeyedBindCurrent(command, scope, key)
            .Int64("keyGeneration", generation)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    // Retires the pending generation a replacement was judged against, and only while it is still pending.
    private async Task<bool> _KeyedSupersedeAsync(
        JobsSession session,
        TimeJobEntity current,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var set = JobsRowSet
            .For(Tables, table)
            .Expression(table.IsCurrentGeneration, Tables.False)
            .Expression(table.Status, _Literal(JobStatus.Skipped))
            .Value(table.SkippedReason, static (c, name) => c.Text(name, _KeyedSupersededReason))
            .Value(table.ExecutedAt, (c, name) => c.Instant(name, now))
            .Value(table.UpdatedAt, (c, name) => c.Instant(name, now));

        await using var command = session.Command(
            $"""
            UPDATE {table.Sql}
            SET {set.Assignments()}
            WHERE {table.Id} = @id AND {table.IsCurrentGeneration} = {Tables.True}
              AND {table.Generation} = @generation AND {table.Status} = {_Literal(JobStatus.Idle)}
              AND {table.LeaseState} <> {_ActiveLease} AND {table.CancelRequested} = {Tables.False}
            """
        );
        set.Bind(command);
        var affected = await command
            .Guid("id", current.Id)
            .Int64("generation", current.Generation)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);

        return affected == 1;
    }

    private async Task _KeyedPromoteAsync(JobsSession session, Guid id, CancellationToken cancellationToken)
    {
        var table = Tables.TimeJobs;
        var set = JobsRowSet.For(Tables, table).Expression(table.IsCurrentGeneration, Tables.True);

        await using var command = session.Command($"UPDATE {table.Sql} SET {set.Assignments()} WHERE {table.Id} = @id");
        set.Bind(command);
        await command.Guid("id", id).ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task _KeyedDiscardAsync(JobsSession session, Guid id, CancellationToken cancellationToken)
    {
        var table = Tables.TimeJobs;
        await using var command = session.Command($"DELETE FROM {table.Sql} WHERE {table.Id} = @id");
        await command.Guid("id", id).ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }
}
