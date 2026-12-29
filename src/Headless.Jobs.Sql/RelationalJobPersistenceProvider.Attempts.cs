// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;

namespace Headless.Jobs;

/// <summary>
/// Attempt history: the open, the reads, and how an attempt the store ends itself is described.
/// </summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    // The reasons the sweeps write on the run; an attempt they close carries the same text.
    private const string _NodeNotAliveReason = "Node is not alive!";
    private const string _LeaseLapsedReason = "Lease lapsed while running!";

    public Task<bool> OpenTimeJobAttemptAsync(
        FencedRow<Guid> row,
        string claimOwner,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken = default
    )
    {
        return _OpenAttemptAsync(
            Tables.TimeJobs,
            Tables.TimeJobAttempts,
            row,
            claimOwner,
            startedAt,
            cancellationToken
        );
    }

    public Task<bool> OpenCronJobOccurrenceAttemptAsync(
        FencedRow<Guid> row,
        string claimOwner,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken = default
    )
    {
        return _OpenAttemptAsync(
            Tables.CronJobOccurrences,
            Tables.CronJobOccurrenceAttempts,
            row,
            claimOwner,
            startedAt,
            cancellationToken
        );
    }

    public Task<IReadOnlyList<TimeJobAttemptEntity>> GetTimeJobAttemptsAsync(
        Guid timeJobId,
        CancellationToken cancellationToken = default
    )
    {
        return _runner.ReadAsync(
            "jobs.read-time-job-attempts",
            (session, ct) =>
                JobsAttemptLedger.ReadAsync<TimeJobAttemptEntity>(session, Tables.TimeJobAttempts, timeJobId, ct),
            cancellationToken
        );
    }

    public Task<IReadOnlyList<CronJobOccurrenceAttemptEntity>> GetCronJobOccurrenceAttemptsAsync(
        Guid occurrenceId,
        CancellationToken cancellationToken = default
    )
    {
        return _runner.ReadAsync(
            "jobs.read-cron-occurrence-attempts",
            (session, ct) =>
                JobsAttemptLedger.ReadAsync<CronJobOccurrenceAttemptEntity>(
                    session,
                    Tables.CronJobOccurrenceAttempts,
                    occurrenceId,
                    ct
                ),
            cancellationToken
        );
    }

    // Stamping the change marker shows the open in change reads and locks the run row, so the open waits for, or blocks,
    // any write that moves the run out of InProgress and closes its attempt. It is fenced on the claim's generation still
    // holding an active lease, so an attempt that lost the row opens nothing. Expiry alone does not refuse it: the open
    // records history and extends nothing, and the sweep that ends an expired lease closes the attempt it finds.
    private Task<bool> _OpenAttemptAsync(
        IJobsLeasedTable table,
        JobAttemptsTable attempts,
        FencedRow<Guid> row,
        string claimOwner,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(row);
        Argument.IsNotNullOrEmpty(claimOwner);

        return _runner.TransactionAsync(
            "jobs.open-attempt",
            async (session, ct) =>
            {
                var set = JobsRowSet.For(Tables, table);

                await using (
                    var update = session.Command(
                        $"""
                        UPDATE {table.Sql}
                        SET {set.Assignments()}
                        WHERE {table.Id} = @id AND {table.LeaseGeneration} = @generation
                            AND {table.Status} = {_Literal(JobStatus.InProgress)}
                            AND {table.LeaseState} = {_ActiveLease} AND {table.LeaseHolder} = @owner
                        """
                    )
                )
                {
                    set.Bind(update);
                    var locked = await update
                        .Guid("id", row.Key)
                        .Int64("generation", row.Generation)
                        .Text("owner", claimOwner)
                        .ExecuteAsync(ct)
                        .ConfigureAwait(false);

                    if (locked == 0)
                    {
                        return false;
                    }
                }

                await JobsAttemptLedger
                    .OpenAsync(session, attempts, row.Key, claimOwner, startedAt, ct)
                    .ConfigureAwait(false);

                return true;
            },
            cancellationToken
        );
    }

    // The attempt end an executor write carries, or null when the write ends none.
    private static JobAttemptEnd? _EndedAttempt(JobExecutionState state)
    {
        return state.AttemptEnd is { } end && state.PropertiesToUpdate.Contains(nameof(JobExecutionState.AttemptEnd))
            ? end
            : null;
    }

    // The end of an attempt the store ends itself, stamped now on the registered clock.
    private JobAttemptEnd _StoreAttemptEnd(JobAttemptOutcome outcome, string? reason, string? failureFingerprint = null)
    {
        return new JobAttemptEnd
        {
            Outcome = outcome,
            EndedAt = timeProvider.GetUtcNow(),
            ExceptionMessage = reason,
            FailureFingerprint = failureFingerprint,
        };
    }

    // The end of an attempt a graceful stop settled, by the status the settle wrote: a hand-back to Idle is a release,
    // and Failed and Skipped follow the run's node-death policy.
    private JobAttemptEnd _SettledAttemptEnd(JobStatus settledStatus, string reason)
    {
        return settledStatus switch
        {
            JobStatus.Failed => _StoreAttemptEnd(
                JobAttemptOutcome.Failed,
                reason,
                JobFailureFingerprints.InterruptedByShutdown
            ),
            JobStatus.Skipped => _StoreAttemptEnd(JobAttemptOutcome.Skipped, reason),
            JobStatus.Cancelled => _StoreAttemptEnd(JobAttemptOutcome.Cancelled, reason),
            _ => _StoreAttemptEnd(JobAttemptOutcome.Released, reason),
        };
    }
}
