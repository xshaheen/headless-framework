// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;

namespace Tests;

/// <summary>What a retention scenario needs from the store it runs against.</summary>
public interface IJobsRetentionBackend
{
    IJobPersistenceProvider Store { get; }

    /// <summary>The store's current instant, which every seeded age counts back from.</summary>
    DateTimeOffset Now { get; }

    /// <summary>Makes a finished job look as if it had finished that much earlier.</summary>
    Task AgeJobAsync(Guid jobId, TimeSpan age, CancellationToken cancellationToken);

    /// <summary>Adds a definition whose schedule is reconciled through the given time before <see cref="Now"/>.</summary>
    Task<Guid> AddCronJobAsync(TimeSpan reconciledThroughAge, CancellationToken cancellationToken);
}

/// <summary>
/// Which finished runs a retention purge deletes and which it keeps. Every store must draw the line in the same place,
/// so these scenarios run against memory, SQLite, PostgreSQL, and SQL Server.
/// </summary>
public static class JobsRetentionScenarios
{
    private const string _Function = "billing.charge";

    private static readonly FinishedJobPurgeRequest _Request = new()
    {
        SucceededRetention = TimeSpan.FromHours(24),
        FailedRetention = TimeSpan.FromDays(15),
        MaxBatchSize = 500,
        MaxBatches = 1,
    };

    private static readonly TimeSpan _PastSucceeded = TimeSpan.FromHours(25);
    private static readonly TimeSpan _PastFailed = TimeSpan.FromDays(16);

    /// <summary>Each finished status is held to its own window, and unfinished jobs are kept whatever their age.</summary>
    public static async Task DeletesEachStatusPastItsOwnWindowAsync(
        IJobsRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        TimeJobEntity[] expired =
        [
            _Job(backend, JobStatus.Succeeded, _PastSucceeded),
            _Job(backend, JobStatus.DueDone, _PastSucceeded),
            _Job(backend, JobStatus.Cancelled, _PastSucceeded),
            _Job(backend, JobStatus.Skipped, _PastSucceeded),
            _Job(backend, JobStatus.Failed, _PastFailed),
        ];
        TimeJobEntity[] kept =
        [
            _Job(backend, JobStatus.Succeeded, TimeSpan.FromHours(23)),
            _Job(backend, JobStatus.Failed, _PastSucceeded),
            _Job(backend, JobStatus.Idle, finishedAge: null),
            _Job(backend, JobStatus.Queued, finishedAge: null),
            _Job(backend, JobStatus.InProgress, finishedAge: null),
        ];
        await backend.Store.AddTimeJobsAsync([.. expired, .. kept], cancellationToken);

        var result = await backend.Store.PurgeFinishedJobsAsync(_Request, cancellationToken);

        result.Should().Be(new FinishedJobPurgeResult { PurgedTimeJobs = expired.Length });
        await _AssertOnlyRemainAsync(backend, expired, kept, cancellationToken);
    }

    /// <summary>A status without a window is kept forever, so setting one window never deletes the other's runs.</summary>
    public static async Task KeepsAStatusWithoutAWindowAsync(
        IJobsRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        var succeeded = _Job(backend, JobStatus.Succeeded, _PastFailed);
        var failed = _Job(backend, JobStatus.Failed, _PastFailed);
        await backend.Store.AddTimeJobsAsync([succeeded, failed], cancellationToken);

        (
            await backend.Store.PurgeFinishedJobsAsync(
                new FinishedJobPurgeRequest { MaxBatchSize = 500, MaxBatches = 1 },
                cancellationToken
            )
        )
            .Should()
            .Be(default(FinishedJobPurgeResult));
        await backend.Store.PurgeFinishedJobsAsync(_Request with { SucceededRetention = null }, cancellationToken);

        await _AssertOnlyRemainAsync(backend, [failed], [succeeded], cancellationToken);
    }

    /// <summary>One pass deletes at most the batches it was given, oldest first; the next pass goes on from there.</summary>
    public static async Task DeletesInBoundedBatchesAsync(
        IJobsRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        var jobs = Enumerable
            .Range(0, 5)
            .Select(i => _Job(backend, JobStatus.Succeeded, _PastSucceeded + TimeSpan.FromHours(5 - i)))
            .ToArray();
        await backend.Store.AddTimeJobsAsync(jobs, cancellationToken);
        var request = _Request with { MaxBatchSize = 1, MaxBatches = 3 };

        var first = await backend.Store.PurgeFinishedJobsAsync(request, cancellationToken);

        first.Should().Be(new FinishedJobPurgeResult { PurgedTimeJobs = 3 });
        await _AssertOnlyRemainAsync(backend, jobs[..3], jobs[3..], cancellationToken);

        var second = await backend.Store.PurgeFinishedJobsAsync(request, cancellationToken);
        second.Should().Be(new FinishedJobPurgeResult { PurgedTimeJobs = 2 });
    }

    /// <summary>
    /// A chain goes whole once every member is past its own window; until then every member stays, however deep the
    /// member that holds it.
    /// </summary>
    public static async Task DeletesAChainWholeOrNotAtAllAsync(
        IJobsRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        var expired = _Chain(
            _Job(backend, JobStatus.Succeeded, _PastFailed),
            _Job(backend, JobStatus.Failed, _PastFailed),
            _Job(backend, JobStatus.Skipped, _PastFailed)
        );
        var recentChild = _Chain(
            _Job(backend, JobStatus.Succeeded, _PastFailed),
            _Job(backend, JobStatus.Failed, _PastSucceeded)
        );
        var activeGrandchild = _Chain(
            _Job(backend, JobStatus.Succeeded, _PastFailed),
            _Job(backend, JobStatus.Succeeded, _PastFailed),
            _Job(backend, JobStatus.Idle, finishedAge: null)
        );
        await backend.Store.AddTimeJobsAsync([expired[0], recentChild[0], activeGrandchild[0]], cancellationToken);

        var result = await backend.Store.PurgeFinishedJobsAsync(_Request, cancellationToken);

        result.PurgedTimeJobs.Should().Be(expired.Length);
        await _AssertOnlyRemainAsync(backend, expired, [.. recentChild, .. activeGrandchild], cancellationToken);
    }

    /// <summary>
    /// Old chains that must stay do not keep the purge from reaching the expired jobs behind them, and do not count
    /// toward its batch.
    /// </summary>
    public static async Task ReachesExpiredJobsBehindChainsItMustKeepAsync(
        IJobsRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        var blocked = Enumerable
            .Range(0, 3)
            .Select(_ =>
                _Chain(
                    _Job(backend, JobStatus.Succeeded, _PastFailed),
                    _Job(backend, JobStatus.Succeeded, _PastFailed),
                    _Job(backend, JobStatus.Idle, finishedAge: null)
                )
            )
            .ToArray();
        var expired = Enumerable
            .Range(0, 3)
            .Select(i => _Job(backend, JobStatus.Succeeded, _PastSucceeded + TimeSpan.FromHours(3 - i)))
            .ToArray();
        await backend.Store.AddTimeJobsAsync([.. blocked.Select(chain => chain[0]), .. expired], cancellationToken);

        var result = await backend.Store.PurgeFinishedJobsAsync(_Request with { MaxBatchSize = 2 }, cancellationToken);

        result.Should().Be(new FinishedJobPurgeResult { PurgedTimeJobs = 2 });
        await _AssertOnlyRemainAsync(
            backend,
            expired[..2],
            [.. blocked.SelectMany(chain => chain), expired[2]],
            cancellationToken
        );
    }

    /// <summary>
    /// A long prefix of chains that must stay bounds how many expired roots one pass scans instead of scanning the
    /// entire expired history in a single fallback tick.
    /// </summary>
    public static async Task BoundsBlockedChainScanningPerPassAsync(
        IJobsRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        // MaxBatchSize = 2, MaxBatches = 1 -> MaxPerPass = 2 -> scan ceiling is 4x (8 roots).
        // Place 9 blocked chains ahead of 2 expired standalone jobs so a bounded pass stops at 8 scanned roots.
        var blocked = Enumerable
            .Range(0, 9)
            .Select(i =>
                _Chain(
                    _Job(backend, JobStatus.Succeeded, _PastFailed + TimeSpan.FromMinutes(20 - i)),
                    _Job(backend, JobStatus.Idle, finishedAge: null)
                )
            )
            .ToArray();
        var expired = Enumerable
            .Range(0, 2)
            .Select(i => _Job(backend, JobStatus.Succeeded, _PastSucceeded + TimeSpan.FromMinutes(5 - i)))
            .ToArray();
        await backend.Store.AddTimeJobsAsync([.. blocked.Select(chain => chain[0]), .. expired], cancellationToken);

        var result = await backend.Store.PurgeFinishedJobsAsync(
            _Request with
            {
                MaxBatchSize = 2,
                MaxBatches = 1,
            },
            cancellationToken
        );

        result
            .PurgedTimeJobs.Should()
            .Be(0, "the pass must stop at its scan ceiling instead of walking every blocked page");
        await _AssertOnlyRemainAsync(
            backend,
            [],
            [.. blocked.SelectMany(chain => chain), .. expired],
            cancellationToken
        );
    }

    /// <summary>
    /// An expired occurrence goes unless the scheduler could still create its instant again, or it is its definition's
    /// last run.
    /// </summary>
    public static async Task DeletesOccurrencesButKeepsTheLastRunAndTheUnreconciledOnesAsync(
        IJobsRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        // The first definition runs on schedule; the second one's schedule was reconciled only through 40 days ago.
        var current = await backend.AddCronJobAsync(TimeSpan.FromMinutes(1), cancellationToken);
        var lagging = await backend.AddCronJobAsync(TimeSpan.FromDays(40), cancellationToken);
        CronJobOccurrenceEntity[] expired =
        [
            _Occurrence(backend, current, JobStatus.Succeeded, TimeSpan.FromDays(33)),
            _Occurrence(backend, current, JobStatus.Failed, TimeSpan.FromDays(32)),
            _Occurrence(backend, lagging, JobStatus.Succeeded, TimeSpan.FromDays(41)),
        ];
        CronJobOccurrenceEntity[] kept =
        [
            _Occurrence(backend, current, JobStatus.Failed, TimeSpan.FromDays(3)),
            // The definition's last run, long past its window; the occurrence after it never started.
            _Occurrence(backend, current, JobStatus.Succeeded, TimeSpan.FromDays(2)),
            _Occurrence(backend, current, JobStatus.Idle, TimeSpan.FromMinutes(2)),
            _Occurrence(backend, lagging, JobStatus.Succeeded, TimeSpan.FromDays(31)),
            _Occurrence(backend, lagging, JobStatus.Succeeded, TimeSpan.FromDays(30)),
        ];
        await backend.Store.InsertCronJobOccurrencesAsync([.. expired, .. kept], cancellationToken);

        var result = await backend.Store.PurgeFinishedJobsAsync(_Request, cancellationToken);

        result.Should().Be(new FinishedJobPurgeResult { PurgedCronJobOccurrences = expired.Length });
        var remaining = await backend.Store.GetAllCronJobOccurrencesAsync(
            x => x.CronJobId == current || x.CronJobId == lagging,
            cancellationToken
        );
        remaining.Select(x => x.Id).Should().BeEquivalentTo(kept.Select(x => x.Id));
    }

    /// <summary>
    /// A cron occurrence is held to the cron window of its status when one is set, and time jobs never are. The
    /// definition's last run stays whatever its age.
    /// </summary>
    public static async Task HoldsOccurrencesToTheirOwnWindowsAsync(
        IJobsRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        var cron = await backend.AddCronJobAsync(TimeSpan.FromMinutes(1), cancellationToken);
        var idleCron = await backend.AddCronJobAsync(TimeSpan.FromMinutes(1), cancellationToken);
        TimeJobEntity[] expiredJobs =
        [
            _Job(backend, JobStatus.Succeeded, TimeSpan.FromHours(48)),
            _Job(backend, JobStatus.Failed, TimeSpan.FromDays(16)),
        ];
        var keptJob = _Job(backend, JobStatus.Failed, TimeSpan.FromDays(6));
        await backend.Store.AddTimeJobsAsync([.. expiredJobs, keptJob], cancellationToken);
        CronJobOccurrenceEntity[] expired =
        [
            _Occurrence(backend, cron, JobStatus.Succeeded, TimeSpan.FromDays(16)),
            _Occurrence(backend, cron, JobStatus.Failed, TimeSpan.FromDays(6)),
        ];
        CronJobOccurrenceEntity[] kept =
        [
            _Occurrence(backend, cron, JobStatus.Failed, TimeSpan.FromDays(4)),
            _Occurrence(backend, cron, JobStatus.Succeeded, TimeSpan.FromHours(48)),
            _Occurrence(backend, cron, JobStatus.Succeeded, TimeSpan.FromHours(1)),
            _Occurrence(backend, idleCron, JobStatus.Succeeded, TimeSpan.FromDays(17)),
        ];
        await backend.Store.InsertCronJobOccurrencesAsync([.. expired, .. kept], cancellationToken);

        var result = await backend.Store.PurgeFinishedJobsAsync(
            _Request with
            {
                CronOccurrenceSucceededRetention = TimeSpan.FromDays(15),
                CronOccurrenceFailedRetention = TimeSpan.FromDays(5),
            },
            cancellationToken
        );

        result
            .Should()
            .Be(
                new FinishedJobPurgeResult
                {
                    PurgedTimeJobs = expiredJobs.Length,
                    PurgedCronJobOccurrences = expired.Length,
                }
            );
        await _AssertOnlyRemainAsync(backend, expiredJobs, [keptJob], cancellationToken);
        await _AssertOnlyOccurrencesRemainAsync(backend, [cron, idleCron], kept, cancellationToken);
    }

    /// <summary>
    /// An unset cron window applies the general one of the same status, and a cron window alone deletes no time job.
    /// </summary>
    public static async Task AppliesTheGeneralWindowToOccurrencesWithoutTheirOwnAsync(
        IJobsRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        var cron = await backend.AddCronJobAsync(TimeSpan.FromMinutes(1), cancellationToken);
        TimeJobEntity[] jobs =
        [
            _Job(backend, JobStatus.Succeeded, _PastFailed),
            _Job(backend, JobStatus.Failed, _PastFailed),
        ];
        await backend.Store.AddTimeJobsAsync(jobs, cancellationToken);
        var succeeded = _Occurrence(backend, cron, JobStatus.Succeeded, TimeSpan.FromHours(48));
        var failed = _Occurrence(backend, cron, JobStatus.Failed, _PastFailed);
        var last = _Occurrence(backend, cron, JobStatus.Succeeded, TimeSpan.FromHours(1));
        await backend.Store.InsertCronJobOccurrencesAsync([succeeded, failed, last], cancellationToken);

        var cronOnly = await backend.Store.PurgeFinishedJobsAsync(
            new FinishedJobPurgeRequest
            {
                CronOccurrenceFailedRetention = TimeSpan.FromDays(15),
                MaxBatchSize = 500,
                MaxBatches = 1,
            },
            cancellationToken
        );

        cronOnly.Should().Be(new FinishedJobPurgeResult { PurgedCronJobOccurrences = 1 });
        await _AssertOnlyRemainAsync(backend, [], jobs, cancellationToken);
        await _AssertOnlyOccurrencesRemainAsync(backend, [cron], [succeeded, last], cancellationToken);

        var general = await backend.Store.PurgeFinishedJobsAsync(
            _Request with
            {
                CronOccurrenceFailedRetention = TimeSpan.FromDays(30),
            },
            cancellationToken
        );

        general.Should().Be(new FinishedJobPurgeResult { PurgedTimeJobs = 2, PurgedCronJobOccurrences = 1 });
        await _AssertOnlyOccurrencesRemainAsync(backend, [cron], [last], cancellationToken);

        var otherCron = await backend.AddCronJobAsync(TimeSpan.FromMinutes(1), cancellationToken);
        var otherFailed = _Occurrence(backend, otherCron, JobStatus.Failed, _PastFailed);
        var otherKept = _Occurrence(backend, otherCron, JobStatus.Skipped, _PastFailed);
        var otherLast = _Occurrence(backend, otherCron, JobStatus.Succeeded, TimeSpan.FromHours(1));
        await backend.Store.InsertCronJobOccurrencesAsync([otherFailed, otherKept, otherLast], cancellationToken);

        var failedFollowsGeneral = await backend.Store.PurgeFinishedJobsAsync(
            _Request with
            {
                CronOccurrenceSucceededRetention = TimeSpan.FromDays(30),
            },
            cancellationToken
        );

        failedFollowsGeneral.Should().Be(new FinishedJobPurgeResult { PurgedCronJobOccurrences = 1 });
        await _AssertOnlyOccurrencesRemainAsync(backend, [otherCron], [otherKept, otherLast], cancellationToken);
    }

    /// <summary>Occurrences are bounded by the same batch size, oldest first.</summary>
    public static async Task DeletesOccurrencesInBoundedBatchesAsync(
        IJobsRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        var cron = await backend.AddCronJobAsync(TimeSpan.FromMinutes(1), cancellationToken);
        var occurrences = Enumerable
            .Range(0, 4)
            .Select(i => _Occurrence(backend, cron, JobStatus.Succeeded, TimeSpan.FromDays(30 - i)))
            .ToArray();
        await backend.Store.InsertCronJobOccurrencesAsync(occurrences, cancellationToken);
        var request = _Request with { MaxBatchSize = 1, MaxBatches = 2 };

        var first = await backend.Store.PurgeFinishedJobsAsync(request, cancellationToken);

        first.Should().Be(new FinishedJobPurgeResult { PurgedCronJobOccurrences = 2 });
        var remaining = await backend.Store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cron, cancellationToken);
        remaining.Select(x => x.Id).Should().BeEquivalentTo(occurrences[2..].Select(x => x.Id));

        // The definition's last run stays, so the second pass has one left to delete.
        var second = await backend.Store.PurgeFinishedJobsAsync(request, cancellationToken);
        second.Should().Be(new FinishedJobPurgeResult { PurgedCronJobOccurrences = 1 });
    }

    /// <summary>A keyed job is kept whatever its age, because its generation history decides later scheduling.</summary>
    public static async Task KeepsKeyedJobsAsync(IJobsRetentionBackend backend, CancellationToken cancellationToken)
    {
        var scheduled = await backend.Store.ScheduleKeyedTimeJobAsync(
            new JobKey("invoice-42"),
            _Job(backend, JobStatus.Idle, finishedAge: null),
            cancellationToken: cancellationToken
        );
        var jobId = scheduled.RunId!.Value;
        await _RunAsync(backend, jobId, JobStatus.Succeeded, cancellationToken);
        var expired = _Job(backend, JobStatus.Succeeded, _PastSucceeded);
        await backend.Store.AddTimeJobsAsync([expired], cancellationToken);

        await backend.AgeJobAsync(jobId, _PastSucceeded, cancellationToken);

        var result = await backend.Store.PurgeFinishedJobsAsync(_Request, cancellationToken);

        result.PurgedTimeJobs.Should().Be(1);
        (await backend.Store.GetTimeJobByIdAsync(expired.Id, cancellationToken)).Should().BeNull();
        (await backend.Store.GetTimeJobByIdAsync(jobId, cancellationToken)).Should().NotBeNull();
    }

    /// <summary>A workflow's jobs are kept whatever their age, because the workflow's own retention deletes them.</summary>
    public static async Task KeepsWorkflowJobsAsync(IJobsRetentionBackend backend, CancellationToken cancellationToken)
    {
        var member = _Job(backend, JobStatus.Succeeded, _PastFailed);
        member.WorkflowId = member.Id;
        var completion = _Job(backend, JobStatus.Succeeded, _PastFailed);
        completion.WorkflowId = member.Id;
        completion.Function = JobContract.WorkflowCompletionFunction;
        var instance = new JobWorkflowInstanceEntity
        {
            Id = member.Id,
            Name = "retention",
            RootFunction = _Function,
            Status = JobWorkflowStatus.Succeeded,
        };
        await backend.Store.AddWorkflowAsync(
            instance,
            member,
            completion,
            [],
            deadlineDuration: null,
            seeder: null,
            cancellationToken
        );
        var expired = _Job(backend, JobStatus.Succeeded, _PastFailed);
        await backend.Store.AddTimeJobsAsync([expired], cancellationToken);

        var result = await backend.Store.PurgeFinishedJobsAsync(_Request, cancellationToken);

        // Reads hide the workflow's completion job, so the count is what shows that it was kept too.
        result.PurgedTimeJobs.Should().Be(1);
        await _AssertOnlyRemainAsync(backend, [expired], [member], cancellationToken);
    }

    /// <summary>A purged job takes its attempt history and its checkpoint with it.</summary>
    public static async Task DeletesAttemptsAndCheckpointsWithTheirJobAsync(
        IJobsRetentionBackend backend,
        CancellationToken cancellationToken
    )
    {
        var job = _Job(backend, JobStatus.Idle, finishedAge: null);
        await backend.Store.AddTimeJobsAsync([job], cancellationToken);
        // A successful run drops its checkpoint itself; a failed one keeps it for a later retry.
        await _RunAsync(backend, job.Id, JobStatus.Failed, cancellationToken);
        (await backend.Store.GetTimeJobAttemptsAsync(job.Id, cancellationToken)).Should().ContainSingle();
        (await _ReadCheckpointAsync(backend, job.Id, cancellationToken)).Should().NotBeNull();
        await backend.AgeJobAsync(job.Id, _PastFailed, cancellationToken);

        await backend.Store.PurgeFinishedJobsAsync(_Request, cancellationToken);

        (await backend.Store.GetTimeJobByIdAsync(job.Id, cancellationToken)).Should().BeNull();
        (await backend.Store.GetTimeJobAttemptsAsync(job.Id, cancellationToken)).Should().BeEmpty();
        (await _ReadCheckpointAsync(backend, job.Id, cancellationToken)).Should().BeNull();
    }

    private static Task<JobStoredCheckpoint?> _ReadCheckpointAsync(
        IJobsRetentionBackend backend,
        Guid jobId,
        CancellationToken cancellationToken
    ) => backend.Store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, jobId, "cursor", cancellationToken);

    private static async Task _RunAsync(
        IJobsRetentionBackend backend,
        Guid jobId,
        JobStatus finalStatus,
        CancellationToken cancellationToken
    )
    {
        var claimed = (await backend.Store.AcquireImmediateTimeJobsAsync([jobId], cancellationToken))
            .Should()
            .ContainSingle()
            .Subject;
        var completion = new JobExecutionState
        {
            FunctionName = _Function,
            JobId = jobId,
            ClaimOwner = claimed.Lease.Holder,
            ClaimGeneration = claimed.Lease.Generation,
        }
            .SetProperty(x => x.Status, finalStatus)
            .SetProperty(x => x.ExecutedAt, backend.Now);
        (
            await backend.Store.OpenTimeJobAttemptAsync(
                completion.ClaimedRow!,
                claimed.Lease.Holder!,
                backend.Now,
                cancellationToken
            )
        )
            .Should()
            .BeTrue();
        (
            await backend.Store.SaveJobCheckpointAsync(
                JobValueOwnerKind.TimeJob,
                jobId,
                claimed.Lease.Generation,
                "cursor",
                "v1",
                [1],
                maxKeysPerRow: 10,
                cancellationToken
            )
        )
            .Should()
            .BeTrue();
        (await backend.Store.UpdateTimeJobAsync(completion, cancellationToken)).Should().Be(1);
    }

    private static async Task _AssertOnlyRemainAsync(
        IJobsRetentionBackend backend,
        TimeJobEntity[] deleted,
        TimeJobEntity[] kept,
        CancellationToken cancellationToken
    )
    {
        foreach (var job in deleted)
        {
            (await backend.Store.GetTimeJobByIdAsync(job.Id, cancellationToken))
                .Should()
                .BeNull("the {0} job was past its window", job.Status);
        }

        foreach (var job in kept)
        {
            (await backend.Store.GetTimeJobByIdAsync(job.Id, cancellationToken))
                .Should()
                .NotBeNull("the {0} job must be kept", job.Status);
        }
    }

    private static async Task _AssertOnlyOccurrencesRemainAsync(
        IJobsRetentionBackend backend,
        Guid[] cronJobIds,
        CronJobOccurrenceEntity[] kept,
        CancellationToken cancellationToken
    )
    {
        var remaining = await backend.Store.GetAllCronJobOccurrencesAsync(
            x => ((IEnumerable<Guid>)cronJobIds).Contains(x.CronJobId),
            cancellationToken
        );
        remaining.Select(x => x.Id).Should().BeEquivalentTo(kept.Select(x => x.Id));
    }

    /// <summary>Links the jobs parent to child in order, so the first one is the root.</summary>
    private static TimeJobEntity[] _Chain(params TimeJobEntity[] members)
    {
        for (var i = 1; i < members.Length; i++)
        {
            members[i].RunCondition = RunCondition.OnAnyCompletedStatus;
            members[i].ScheduledAt = null;
            members[i - 1].Children.Add(members[i]);
        }

        return members;
    }

    private static TimeJobEntity _Job(IJobsRetentionBackend backend, JobStatus status, TimeSpan? finishedAge)
    {
        var createdAt = backend.Now - (finishedAge ?? _PastFailed);

        return new()
        {
            Id = Guid.NewGuid(),
            Function = _Function,
            Status = status,
            ScheduledAt = createdAt,
            ExecutedAt = finishedAge is null ? null : createdAt,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
        };
    }

    private static CronJobOccurrenceEntity _Occurrence(
        IJobsRetentionBackend backend,
        Guid cronJobId,
        JobStatus status,
        TimeSpan age
    )
    {
        var dueAt = backend.Now - age;

        return new()
        {
            Id = Guid.NewGuid(),
            CronJobId = cronJobId,
            Function = "report.build",
            Status = status,
            ScheduledAt = dueAt,
            ExecutedAt = status is JobStatus.Idle ? null : dueAt,
            CreatedAt = dueAt,
            UpdatedAt = dueAt,
        };
    }
}
