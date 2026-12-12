// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>
/// In-memory coverage of stored job progress: the ownership fence on progress writes, the terminal write carrying the
/// throttled final report, progress kept through crash recovery, and a requeue clearing it. The relational providers
/// prove the same contract in the EF conformance harness.
/// </summary>
public sealed class JobProgressProviderTests : TestBase
{
    private const string _NodeA = "node-a";
    private const string _NodeB = "node-b";
    private static readonly DateTimeOffset _Now = new(2026, 10, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan _Lease = TimeSpan.FromMinutes(5);

    // The generation this node's claim drew. A row another node holds was granted to it under a later generation, so
    // this node's writes are stale for it.
    private const long _ClaimGeneration = 1;

    [Fact]
    public async Task should_store_and_replace_progress_on_an_owned_running_time_job_using_provider_clock()
    {
        using var fixture = new Fixture();
        var job = await fixture.AddTimeJobAsync(JobStatus.InProgress, _NodeA);
        fixture.Time.Advance(TimeSpan.FromSeconds(30));

        (await fixture.Provider.UpdateTimeJobProgressAsync(_Claimed(job), new(42.5, "halfway"), AbortToken))
            .Should()
            .BeTrue();
        var stored = (await fixture.Provider.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        stored.ProgressPercent.Should().Be(42.5);
        stored.ProgressMessage.Should().Be("halfway");
        stored.ProgressUpdatedAt.Should().Be(_Now.AddSeconds(30));

        // Replacing with a report without a message clears the previous message.
        (await fixture.Provider.UpdateTimeJobProgressAsync(_Claimed(job), new(60), AbortToken))
            .Should()
            .BeTrue();
        var replaced = (await fixture.Provider.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        replaced.ProgressPercent.Should().Be(60);
        replaced.ProgressMessage.Should().BeNull();
    }

    [Theory]
    [InlineData(JobStatus.InProgress, _NodeB)]
    [InlineData(JobStatus.Queued, _NodeA)]
    [InlineData(JobStatus.Succeeded, _NodeA)]
    [InlineData(JobStatus.Idle, null)]
    [InlineData(null, null)]
    public async Task should_not_store_progress_on_an_unowned_non_running_or_unknown_time_job(
        JobStatus? status,
        string? owner
    )
    {
        using var fixture = new Fixture();
        var id = status is { } existing ? (await fixture.AddTimeJobAsync(existing, owner)).Id : Guid.NewGuid();

        var written = await fixture.Provider.UpdateTimeJobProgressAsync(
            JobsLeaseTables.TimeJob(id, _ClaimGeneration),
            new(50),
            AbortToken
        );

        written.Should().BeFalse();
        if (status is not null)
        {
            (await fixture.Provider.GetTimeJobByIdAsync(id, AbortToken))!.ProgressPercent.Should().BeNull();
        }
    }

    [Fact]
    public async Task should_store_progress_on_an_owned_running_cron_occurrence_only()
    {
        using var fixture = new Fixture();
        var definition = await fixture.AddCronJobAsync();
        var owned = fixture.Occurrence(definition, JobStatus.InProgress, _NodeA, _Now.UtcDateTime);
        var foreign = fixture.Occurrence(definition, JobStatus.InProgress, _NodeB, _Now.UtcDateTime.AddMinutes(1));
        await fixture.Provider.InsertCronJobOccurrencesAsync([owned, foreign], AbortToken);

        (await fixture.Provider.UpdateCronJobOccurrenceProgressAsync(_Claimed(owned), new(75, "nearly"), AbortToken))
            .Should()
            .BeTrue();
        (await fixture.Provider.UpdateCronJobOccurrenceProgressAsync(_Claimed(foreign), new(75), AbortToken))
            .Should()
            .BeFalse();

        var stored = await fixture.Provider.GetAllCronJobOccurrencesAsync(_ => true, AbortToken);
        var ownedRow = stored.Single(x => x.Id == owned.Id);
        ownedRow.ProgressPercent.Should().Be(75);
        ownedRow.ProgressMessage.Should().Be("nearly");
        ownedRow.ProgressUpdatedAt.Should().Be(_Now);
        stored.Single(x => x.Id == foreign.Id).ProgressPercent.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_apply_or_preserve_progress_on_a_time_job_terminal_write(bool includeFinalReport)
    {
        using var fixture = new Fixture();
        var job = await fixture.AddTimeJobAsync(JobStatus.InProgress, _NodeA);
        await fixture.Provider.UpdateTimeJobProgressAsync(_Claimed(job), new(35, "in flight"), AbortToken);
        fixture.Time.Advance(TimeSpan.FromSeconds(5));
        var state = _State(job.Id, JobType.TimeJob)
            .SetProperty(x => x.Status, includeFinalReport ? JobStatus.Succeeded : JobStatus.Failed);
        if (includeFinalReport)
        {
            state.SetProperty(x => x.Progress, new JobProgress(100, "done"));
        }

        (await fixture.Provider.UpdateTimeJobAsync(state, AbortToken)).Should().Be(1);

        var stored = (await fixture.Provider.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        stored.Status.Should().Be(includeFinalReport ? JobStatus.Succeeded : JobStatus.Failed);
        stored.ProgressPercent.Should().Be(includeFinalReport ? 100 : 35);
        stored.ProgressMessage.Should().Be(includeFinalReport ? "done" : "in flight");
        stored.ProgressUpdatedAt.Should().Be(includeFinalReport ? _Now.AddSeconds(5) : _Now);
    }

    [Fact]
    public async Task should_write_the_unflushed_report_with_a_cron_occurrence_terminal_status()
    {
        using var fixture = new Fixture();
        var occurrence = await fixture.AddOccurrenceAsync(JobStatus.InProgress, _NodeA);
        var state = _State(occurrence.Id, JobType.CronJobOccurrence)
            .SetProperty(x => x.Status, JobStatus.Succeeded)
            .SetProperty(x => x.Progress, new JobProgress(100));

        (await fixture.Provider.UpdateCronJobOccurrenceAsync(state, AbortToken)).Should().Be(1);

        var stored = (await fixture.Provider.GetAllCronJobOccurrencesAsync(_ => true, AbortToken)).Single();
        stored.ProgressPercent.Should().Be(100);
        stored.ProgressUpdatedAt.Should().Be(_Now);
    }

    [Theory]
    [InlineData(JobStatus.InProgress, _NodeB)]
    [InlineData(JobStatus.Succeeded, _NodeA)]
    public async Task should_refuse_a_cron_occurrence_completion_this_node_does_not_own(JobStatus status, string owner)
    {
        using var fixture = new Fixture();
        var occurrence = await fixture.AddOccurrenceAsync(status, owner);
        var state = _State(occurrence.Id, JobType.CronJobOccurrence)
            .SetProperty(x => x.Status, JobStatus.Failed)
            .SetProperty(x => x.Progress, new JobProgress(50));

        // Bounded: the fence must answer 0 rather than spin on its compare-and-swap retry.
        var affected = await Task.Run(
                () => fixture.Provider.UpdateCronJobOccurrenceAsync(state, AbortToken),
                AbortToken
            )
            .WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        affected.Should().Be(0);
        var stored = (await fixture.Provider.GetAllCronJobOccurrencesAsync(_ => true, AbortToken)).Single();
        stored.Status.Should().Be(status);
        stored.ProgressPercent.Should().BeNull();
    }

    [Fact]
    public async Task should_keep_progress_when_crash_recovery_releases_the_run_for_another_attempt()
    {
        using var fixture = new Fixture();
        var job = await fixture.AddTimeJobAsync(JobStatus.InProgress, _NodeA);
        await fixture.Provider.UpdateTimeJobProgressAsync(_Claimed(job), new(80, "before the crash"), AbortToken);
        fixture.Time.Advance(_Lease + TimeSpan.FromMinutes(1));

        (await fixture.Provider.ReclaimStalledTimeJobsAsync(AbortToken)).Total.Should().Be(1);

        var stored = (await fixture.Provider.GetTimeJobByIdAsync(job.Id, AbortToken))!;
        stored.Status.Should().Be(JobStatus.Idle);
        stored.RetryCount.Should().Be(1);
        stored.ProgressPercent.Should().Be(80);
        stored.ProgressMessage.Should().Be("before the crash");
    }

    [Theory]
    [InlineData(JobType.TimeJob)]
    [InlineData(JobType.CronJobOccurrence)]
    public async Task should_clear_progress_when_a_failed_run_is_requeued(JobType type)
    {
        using var fixture = new Fixture();
        if (type == JobType.TimeJob)
        {
            var job = await fixture.AddTimeJobAsync(JobStatus.InProgress, _NodeA);
            await fixture.Provider.UpdateTimeJobProgressAsync(_Claimed(job), new(40, "failed here"), AbortToken);
            await fixture.Provider.UpdateTimeJobAsync(
                _State(job.Id, JobType.TimeJob).SetProperty(x => x.Status, JobStatus.Failed),
                AbortToken
            );

            (await fixture.Provider.RequeueTimeJobAsync(job.Id, traceParent: null, AbortToken))
                .Should()
                .Be(JobRequeueOutcome.Requeued);

            var stored = (await fixture.Provider.GetTimeJobByIdAsync(job.Id, AbortToken))!;
            stored.ProgressPercent.Should().BeNull();
            stored.ProgressMessage.Should().BeNull();
            stored.ProgressUpdatedAt.Should().BeNull();
        }
        else
        {
            var occurrence = await fixture.AddOccurrenceAsync(JobStatus.InProgress, _NodeA);
            await fixture.Provider.UpdateCronJobOccurrenceProgressAsync(
                _Claimed(occurrence),
                new(40, "failed"),
                AbortToken
            );
            await fixture.Provider.UpdateCronJobOccurrenceAsync(
                _State(occurrence.Id, JobType.CronJobOccurrence).SetProperty(x => x.Status, JobStatus.Failed),
                AbortToken
            );

            (await fixture.Provider.RequeueCronJobOccurrenceAsync(occurrence.Id, traceParent: null, AbortToken))
                .Should()
                .Be(JobRequeueOutcome.Requeued);

            var stored = (await fixture.Provider.GetAllCronJobOccurrencesAsync(_ => true, AbortToken)).Single();
            stored.ProgressPercent.Should().BeNull();
            stored.ProgressMessage.Should().BeNull();
            stored.ProgressUpdatedAt.Should().BeNull();
        }
    }

    [Fact]
    public async Task should_not_report_a_lost_lease_when_progress_and_renewal_write_the_same_row_concurrently()
    {
        using var fixture = new Fixture();
        var job = await fixture.AddTimeJobAsync(JobStatus.InProgress, _NodeA);

        // Both writes replace the row by compare-and-swap; a swap lost to the other writer must retry, not read as
        // "not owned", or the renewal loop would cancel a healthy job.
        var renewals = Enumerable
            .Range(0, 200)
            .Select(_ =>
                Task.Run(
                    () => fixture.Provider.RenewTimeJobLeaseAsync(_Claimed(job), _NodeA, cancellationToken: AbortToken),
                    AbortToken
                )
            );
        var progress = Enumerable
            .Range(0, 200)
            .Select(i =>
                Task.Run(
                    () => fixture.Provider.UpdateTimeJobProgressAsync(_Claimed(job), new(i % 101), AbortToken),
                    AbortToken
                )
            );

        (await Task.WhenAll(renewals)).Should().AllBeEquivalentTo(JobLeaseRenewalResult.Active);
        (await Task.WhenAll(progress)).Should().AllBeEquivalentTo(true);
    }

    private static TimeJobEntity _TimeJob(JobStatus status, string? owner)
    {
        return new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "fn",
            Status = status,
            Lease = TestLeases.Held(owner, owner is null ? null : _Now.AddMinutes(1), _GenerationHeldBy(owner)),
            ExecutionTime = _Now.UtcDateTime.AddMinutes(-2),
        };
    }

    private static JobExecutionState _State(Guid id, JobType type)
    {
        return new JobExecutionState
        {
            JobId = id,
            FunctionName = "fn",
            Type = type,
            ClaimOwner = _NodeA,
            ClaimGeneration = _ClaimGeneration,
        };
    }

    private static long _GenerationHeldBy(string? owner) =>
        string.Equals(owner, _NodeB, StringComparison.Ordinal) ? _ClaimGeneration + 1 : _ClaimGeneration;

    private static FencedRow<Guid> _Claimed(TimeJobEntity job) => JobsLeaseTables.TimeJob(job.Id, _ClaimGeneration);

    private static FencedRow<Guid> _Claimed(CronJobOccurrenceEntity<CronJobEntity> occurrence) =>
        JobsLeaseTables.CronOccurrence(occurrence.Id, _ClaimGeneration);

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider _services;

        public Fixture()
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(Time);
            services.AddHeadlessGuidGenerator();
            services.AddSingleton(new SchedulerOptionsBuilder { NodeId = _NodeA, LeaseDuration = _Lease });
            _services = services.BuildServiceProvider();
            Provider = new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(_services);
        }

        public FakeTimeProvider Time { get; } = new(_Now);

        public JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> Provider { get; }

        public async Task<TimeJobEntity> AddTimeJobAsync(JobStatus status, string? owner)
        {
            var job = _TimeJob(status, owner);
            await Provider.AddTimeJobsAsync([job], AbortToken);
            return job;
        }

        public async Task<CronJobEntity> AddCronJobAsync()
        {
            var definition = new CronJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "cron-job",
                Expression = "* * * * *",
            };
            await Provider.InsertCronJobsAsync([definition], AbortToken);
            return definition;
        }

        public async Task<CronJobOccurrenceEntity<CronJobEntity>> AddOccurrenceAsync(JobStatus status, string ownerId)
        {
            var definition = await AddCronJobAsync();
            var occurrence = Occurrence(definition, status, ownerId, _Now.UtcDateTime);
            await Provider.InsertCronJobOccurrencesAsync([occurrence], AbortToken);
            return occurrence;
        }

        public CronJobOccurrenceEntity<CronJobEntity> Occurrence(
            CronJobEntity cron,
            JobStatus status,
            string ownerId,
            DateTime executionTime
        ) =>
            new()
            {
                Id = Guid.NewGuid(),
                CronJobId = cron.Id,
                CronJob = cron,
                ExecutionTime = executionTime,
                Status = status,
                Lease = TestLeases.Held(ownerId, _Now.AddMinutes(1), _GenerationHeldBy(ownerId)),
            };

        public void Dispose() => _services.Dispose();
    }
}
