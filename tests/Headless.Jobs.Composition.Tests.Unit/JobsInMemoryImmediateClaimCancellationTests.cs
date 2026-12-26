// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// A caller that stops waiting while the in-memory store claims several rows gets the rows claimed so far, so none is
/// left under a lease that nobody runs.
/// </summary>
public sealed class JobsInMemoryImmediateClaimCancellationTests : TestBase
{
    [Fact]
    public async Task cancel_between_time_job_claims_returns_the_claimed_row()
    {
        var (store, time) = _Create();
        TimeJobEntity[] jobs = [_TimeJob(), _TimeJob()];
        await store.AddTimeJobsAsync(jobs, AbortToken);
        using var cts = new CancellationTokenSource();
        time.CancelDuringFirstClaim(cts);

        var acquired = await store.AcquireImmediateTimeJobsAsync([jobs[0].Id, jobs[1].Id], cts.Token);

        cts.IsCancellationRequested.Should().BeTrue();
        acquired.Should().ContainSingle().Which.Id.Should().Be(jobs[0].Id);
        (await store.GetTimeJobByIdAsync(jobs[0].Id, AbortToken))!.Status.Should().Be(JobStatus.InProgress);
        (await store.GetTimeJobByIdAsync(jobs[1].Id, AbortToken))!.Status.Should().Be(JobStatus.Idle);
    }

    [Fact]
    public async Task cancel_between_cron_occurrence_claims_returns_the_claimed_row()
    {
        var (store, time) = _Create();
        var definition = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "immediate-claim-cron",
            Expression = "0 0 12 * * *",
        };
        await store.InsertCronJobsAsync([definition], AbortToken);
        var first = _Occurrence(definition, time.GetUtcNow().AddMinutes(-2));
        var second = _Occurrence(definition, time.GetUtcNow().AddMinutes(-1));
        await store.InsertCronJobOccurrencesAsync([first, second], AbortToken);
        using var cts = new CancellationTokenSource();
        time.CancelDuringFirstClaim(cts);

        var acquired = await store.AcquireImmediateCronOccurrencesAsync([first.Id, second.Id], cts.Token);

        cts.IsCancellationRequested.Should().BeTrue();
        acquired.Should().ContainSingle().Which.Id.Should().Be(first.Id);
        var statuses = await store.GetCronOccurrenceStatusCountsAsync(AbortToken);
        statuses.Should().BeEquivalentTo([(JobStatus.InProgress, 1), (JobStatus.Idle, 1)]);
    }

    [Fact]
    public async Task cancel_before_the_first_claim_throws_and_claims_nothing()
    {
        var (store, _) = _Create();
        var job = _TimeJob();
        await store.AddTimeJobsAsync([job], AbortToken);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => store.AcquireImmediateTimeJobsAsync([job.Id], cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await store.GetTimeJobByIdAsync(job.Id, AbortToken))!.Status.Should().Be(JobStatus.Idle);
    }

    [Fact]
    public async Task cancel_before_the_first_cron_claim_throws_and_claims_nothing()
    {
        var (store, time) = _Create();
        var definition = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "immediate-claim-cron",
            Expression = "0 0 12 * * *",
        };
        await store.InsertCronJobsAsync([definition], AbortToken);
        var occurrence = _Occurrence(definition, time.GetUtcNow().AddMinutes(-1));
        await store.InsertCronJobOccurrencesAsync([occurrence], AbortToken);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => store.AcquireImmediateCronOccurrencesAsync([occurrence.Id], cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        var statuses = await store.GetCronOccurrenceStatusCountsAsync(AbortToken);
        statuses.Should().BeEquivalentTo([(JobStatus.Idle, 1)]);
    }

    [Fact]
    public async Task cancel_between_queued_admission_claims_returns_the_queued_row()
    {
        var (store, time) = _Create();
        TimeJobEntity[] jobs = [_TimeJob(), _TimeJob()];
        await store.AddTimeJobsAsync(jobs, AbortToken);
        IJobImmediateAdmission<CronJobEntity> admission = store;
        using var cts = new CancellationTokenSource();
        time.CancelDuringFirstClaim(cts);

        var acquired = await admission.QueueImmediateTimeJobsAsync([jobs[0].Id, jobs[1].Id], cts.Token);

        acquired.Should().ContainSingle().Which.Id.Should().Be(jobs[0].Id);
        (await store.GetTimeJobByIdAsync(jobs[0].Id, AbortToken))!.Status.Should().Be(JobStatus.Queued);
        (await store.GetTimeJobByIdAsync(jobs[1].Id, AbortToken))!.Status.Should().Be(JobStatus.Idle);
    }

    private static TimeJobEntity _TimeJob() => new() { Id = Guid.NewGuid(), Function = "immediate-claim" };

    private static CronJobOccurrenceEntity<CronJobEntity> _Occurrence(CronJobEntity definition, DateTimeOffset dueAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            CronJobId = definition.Id,
            Function = definition.Function,
            Status = JobStatus.Idle,
            ScheduledAt = dueAt,
            CreatedAt = dueAt,
            UpdatedAt = dueAt,
        };

    private static (
        JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> Store,
        CancellingTimeProvider Time
    ) _Create()
    {
        var time = new CancellingTimeProvider();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "node-a@incarnation" });

        return (
            new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(services.BuildServiceProvider()),
            time
        );
    }

    // The store reads the clock once before its claim loop and again while it judges each row, so the second read after
    // arming falls inside the first row's claim: the one point a test can cancel a synchronous claim from within.
    private sealed class CancellingTimeProvider : FakeTimeProvider
    {
        private CancellationTokenSource? _cancel;
        private int _reads;

        public CancellingTimeProvider()
            : base(new DateTimeOffset(2026, 10, 2, 12, 0, 0, TimeSpan.Zero)) { }

        public void CancelDuringFirstClaim(CancellationTokenSource cancel) => _cancel = cancel;

        public override DateTimeOffset GetUtcNow()
        {
            if (_cancel is { } cancel && ++_reads == 2)
            {
                cancel.Cancel();
            }

            return base.GetUtcNow();
        }
    }
}
