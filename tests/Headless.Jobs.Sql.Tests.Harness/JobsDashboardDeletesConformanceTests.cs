// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// The two conditional deletes behind the dashboard's Force delete and cron Delete on a relational store: each checks
/// its condition and deletes in one commit, so a time job that finished, or a cron occurrence that started, after the
/// caller read the row keeps the rows in place.
/// </summary>
public abstract class JobsDashboardDeletesConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private const string _Function = "billing.charge";
    private const string _CronFunction = "report.build";

    private int _hoursBack;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task a_force_delete_only_removes_a_running_job_with_cancel_requested(bool cancelRequested)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("deletes-force", ct);
        var (job, _) = await _StartAsync(host.Persistence, cancelRequested, ct);

        (await host.Persistence.RemoveCancelRequestedTimeJobAsync(job, ct)).Should().Be(cancelRequested);
        if (cancelRequested)
        {
            (await host.Persistence.GetTimeJobByIdAsync(job, ct)).Should().BeNull();
        }
        else
        {
            (await host.Persistence.GetJobRunAsync(job, ct))!.Status.Should().Be(JobStatus.InProgress);
        }
    }

    [Fact]
    public virtual async Task a_force_delete_keeps_a_job_that_finished_after_it_was_read()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("deletes-force-finished", ct);
        var (job, lease) = await _StartAsync(host.Persistence, cancel: true, ct);

        var completion = new JobExecutionState
        {
            FunctionName = _Function,
            JobId = job,
            ClaimOwner = lease.Holder,
            ClaimGeneration = lease.Generation,
        }.SetProperty(x => x.Status, JobStatus.Succeeded);
        (await host.Persistence.UpdateTimeJobAsync(completion, ct)).Should().Be(1);

        (await host.Persistence.RemoveCancelRequestedTimeJobAsync(job, ct)).Should().BeFalse();
        (await host.Persistence.GetJobRunAsync(job, ct))!.Status.Should().Be(JobStatus.Succeeded);
    }

    protected async Task VerifyAForceDeleteKeepsARunningKeyedJobWithCancelRequestedAsync()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("deletes-force-keyed", ct);
        var scheduled = await host.Persistence.ScheduleKeyedTimeJobAsync(
            new JobKey("invoice-42"),
            _Job(),
            cancellationToken: ct
        );
        var job = scheduled.RunId!.Value;
        await _ClaimAsync(host.Persistence, job, cancel: true, ct);

        (await host.Persistence.RemoveCancelRequestedTimeJobAsync(job, ct)).Should().BeFalse();
        (await host.Persistence.GetTimeJobByIdAsync(job, ct)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task a_force_delete_keeps_a_running_chain_member_with_cancel_requested(bool deleteStep)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("deletes-force-chain", ct);
        var root = _Job();
        var step = _Job();
        step.RunCondition = RunCondition.OnSuccess;
        if (deleteStep)
        {
            // The root finished, so its step was claimed and is running.
            root.Status = JobStatus.Succeeded;
            root.ExecutedAt = FixedInstants.LongPast;
        }
        else
        {
            step.ScheduledAt = null;
        }

        root.Children.Add(step);
        await host.Persistence.AddTimeJobsAsync([root], ct);
        var targetId = deleteStep ? step.Id : root.Id;
        await _ClaimAsync(host.Persistence, targetId, cancel: true, ct);

        (await host.Persistence.RemoveCancelRequestedTimeJobAsync(targetId, ct)).Should().BeFalse();
        (await host.Persistence.GetTimeJobByIdAsync(root.Id, ct)).Should().NotBeNull();
        (await host.Persistence.GetTimeJobByIdAsync(step.Id, ct)).Should().NotBeNull();
    }

    [Fact]
    public virtual async Task a_cron_delete_removes_the_job_with_its_twelve_stored_occurrences()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("deletes-cron", ct);
        var cron = await _SeedCronAsync(ct);
        await _AddOccurrencesAsync(host.Persistence, cron, JobStatus.Succeeded, 9, ct);
        await _AddOccurrencesAsync(host.Persistence, cron, JobStatus.Failed, 2, ct);
        await _AddOccurrencesAsync(host.Persistence, cron, JobStatus.Idle, 1, ct);

        (await host.Persistence.RemoveIdleCronJobAsync(cron, ct)).Should().Be(12);
        (await host.Persistence.GetCronJobByIdAsync(cron, ct)).Should().BeNull();
        (await host.Persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cron, ct)).Should().BeEmpty();
    }

    [Fact]
    public virtual async Task a_cron_delete_keeps_the_job_and_its_occurrences_when_one_started_after_the_read()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("deletes-cron-running", ct);
        var cron = await _SeedCronAsync(ct);
        await _AddOccurrencesAsync(host.Persistence, cron, JobStatus.Succeeded, 3, ct);
        var running = await host.Persistence.CountJobRunsAsync(
            new JobRunQuery { CronJobId = cron, Statuses = [JobStatus.InProgress] },
            cancellationToken: ct
        );
        running.Count.Should().Be(0);
        await _AddOccurrencesAsync(host.Persistence, cron, JobStatus.InProgress, 1, ct);

        (await host.Persistence.RemoveIdleCronJobAsync(cron, ct)).Should().BeNull();
        (await host.Persistence.GetCronJobByIdAsync(cron, ct)).Should().NotBeNull();
        (await host.Persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cron, ct)).Should().HaveCount(4);
    }

    private static async Task<(Guid Job, RowLeaseSnapshot Lease)> _StartAsync(
        IJobPersistenceProvider store,
        bool cancel,
        CancellationToken cancellationToken
    )
    {
        var job = _Job();
        (await store.AddTimeJobsAsync([job], cancellationToken)).Should().Be(1);
        return await _ClaimAsync(store, job.Id, cancel, cancellationToken);
    }

    private static async Task<(Guid Job, RowLeaseSnapshot Lease)> _ClaimAsync(
        IJobPersistenceProvider store,
        Guid jobId,
        bool cancel,
        CancellationToken cancellationToken
    )
    {
        var claimed = (await store.AcquireImmediateTimeJobsAsync([jobId], cancellationToken))
            .Should()
            .ContainSingle()
            .Subject;

        if (cancel)
        {
            (await store.RequestTimeJobCancellationAsync(jobId, cancellationToken)).Should().BeTrue();
            var running = (await store.GetJobRunAsync(jobId, cancellationToken))!;
            running.Status.Should().Be(JobStatus.InProgress);
            running.CancelRequested.Should().BeTrue();
        }

        return (jobId, claimed.Lease);
    }

    private static TimeJobEntity _Job()
    {
        var now = FixedInstants.LongPast;
        return new()
        {
            Id = Guid.NewGuid(),
            Function = _Function,
            Status = JobStatus.Idle,
            ScheduledAt = now.AddMinutes(-1),
            CreatedAt = now.AddMinutes(-2),
            UpdatedAt = now.AddMinutes(-2),
        };
    }

    private async Task<Guid> _SeedCronAsync(CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        await fixture.SeedCronJobAsync(
            id,
            _CronFunction,
            "0 0 * * * *",
            NodeDeathPolicy.Retry,
            cancellationToken,
            reconciledThroughOffsetSeconds: -3600,
            nextDueOffsetSeconds: 3600
        );

        return id;
    }

    private async Task _AddOccurrencesAsync(
        IJobPersistenceProvider store,
        Guid cronJobId,
        JobStatus status,
        int count,
        CancellationToken cancellationToken
    )
    {
        // Whole hours, each one earlier than the last, so no two rows share a scheduled time and both providers keep
        // the instant.
        var now = FixedInstants.LongPast;
        var hour = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
        var occurrences = Enumerable
            .Range(0, count)
            .Select(_ => new CronJobOccurrenceEntity
            {
                Id = Guid.NewGuid(),
                CronJobId = cronJobId,
                Status = status,
                ScheduledAt = hour.AddHours(-++_hoursBack),
                CreatedAt = now.AddHours(-2),
                UpdatedAt = now.AddHours(-2),
            })
            .ToArray();

        (await store.InsertCronJobOccurrencesAsync(occurrences, cancellationToken)).Should().Be(count);
    }
}

/// <summary>
/// The delete facts that need keyed jobs, which only server backends support.
/// </summary>
public abstract class JobsServerDashboardDeletesConformanceTests<TFixture>(TFixture fixture)
    : JobsDashboardDeletesConformanceTests<TFixture>(fixture)
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual Task a_force_delete_keeps_a_running_keyed_job_with_cancel_requested() =>
        VerifyAForceDeleteKeepsARunningKeyedJobWithCancelRequestedAsync();
}
