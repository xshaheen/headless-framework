// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.UnitOfWork;

namespace Tests;

/// <summary>
/// Store reads for the scenarios that run a real host: a read made while the scheduler writes, and the terminal states a
/// run can end in.
/// </summary>
public static class JobsScenarioReads
{
    private const int _ReadAttempts = 3;

    /// <summary>
    /// A run the timed-out fallback sweep claims ends <see cref="JobStatus.DueDone"/> instead of
    /// <see cref="JobStatus.Succeeded"/>. A loaded host reaches that sweep, so a scenario that asserts success accepts both.
    /// </summary>
    public static readonly JobStatus[] Success = [JobStatus.Succeeded, JobStatus.DueDone];

    public static bool IsTerminal(JobStatus status)
    {
        return status
            is JobStatus.Succeeded
                or JobStatus.DueDone
                or JobStatus.Failed
                or JobStatus.Cancelled
                or JobStatus.Skipped;
    }

    /// <summary>Reports a success that the fallback sweep recorded as a plain success, so branch lists compare by outcome.</summary>
    public static IEnumerable<JobJoinBranch> ByOutcome(IEnumerable<JobJoinBranch> branches)
    {
        return branches.Select(branch =>
            branch.Status == JobStatus.DueDone ? branch with { Status = JobStatus.Succeeded } : branch
        );
    }

    /// <summary>
    /// Reads one job by id. On SQL Server without read-committed snapshot, this read takes shared locks and can be chosen
    /// as a deadlock victim against the scheduler's own writes; the store leaves that replay to the caller, so the read is
    /// repeated a bounded number of times.
    /// </summary>
    public static async Task<TimeJobEntity?> ReadAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await store.GetTimeJobByIdAsync(id, cancellationToken);
            }
            catch (Exception exception)
                when (attempt < _ReadAttempts && RelationalTransientFaults.IsTransient(exception, cancellationToken))
            {
                // A deadlock victim's transaction is already rolled back, so the next attempt starts clean.
            }
        }
    }

    public static async Task<TimeJobEntity> WaitForTerminalAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid id,
        TimeSpan budget,
        CancellationToken cancellationToken
    )
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(budget);
        TimeJobEntity? stored = null;

        while (!deadline.IsCancellationRequested)
        {
            stored = await ReadAsync(store, id, cancellationToken);

            if (stored is not null && IsTerminal(stored.Status))
            {
                return stored;
            }

            // real-wait: the terminal write lands on a store the scheduler owns; no signal reports it.
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }

        throw new TimeoutException(
            $"Job {id} did not settle within {budget}: status {stored?.Status}, execution time "
                + $"{stored?.ExecutionTime:O}."
        );
    }
}
