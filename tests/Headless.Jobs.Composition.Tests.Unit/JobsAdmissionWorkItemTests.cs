// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.JobsThreadPool;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class JobsAdmissionWorkItemTests : TestBase
{
    private static readonly DateTimeOffset _Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly JobExecutionState _Function = new() { FunctionName = "fn", JobId = Guid.NewGuid() };

    [Fact]
    public async Task claim_write_failure_is_swallowed_without_executing()
    {
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .SetTickersInProgress(Arg.Any<JobExecutionState[]>(), Arg.Any<CancellationToken>())
            .Returns<Task<JobExecutionState[]>>(_ => throw new InvalidOperationException("store down"));
        await using var pool = new JobsTaskScheduler(maxConcurrency: 1, TimeProvider.System);
        var work = JobsAdmissionWorkItem.Create(pool, manager, null!, NullLogger.Instance, _Function, isDue: false);

        await work(AbortToken);

        await manager.Received(1).SetTickersInProgress(Arg.Any<JobExecutionState[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task lost_claim_race_skips_execution()
    {
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .SetTickersInProgress(Arg.Any<JobExecutionState[]>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Array.Empty<JobExecutionState>()));

        // A null handler proves execution is never reached: the delegate would throw on it.
        await using var pool = new JobsTaskScheduler(maxConcurrency: 1, TimeProvider.System);
        var work = JobsAdmissionWorkItem.Create(pool, manager, null!, NullLogger.Instance, _Function, isDue: false);

        await work(AbortToken);

        await manager.Received(1).SetTickersInProgress(Arg.Any<JobExecutionState[]>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task draining_pool_hands_the_queued_claim_back_without_starting_it(bool startedAgain)
    {
        // given: a row this node claimed (Queued, owned, leased) and queued before a graceful stop drained the pool
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
        services.AddHeadlessJobs(options => options.DisableBackgroundServices());
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var owner = provider.GetRequiredService<SchedulerOptionsBuilder>().NodeId;
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "fn",
            Status = JobStatus.Queued,
            Lease = TestLeases.Held(owner, _Now.AddMinutes(5)),
            ScheduledAt = _Now,
        };
        await store.AddTimeJobsAsync([job], AbortToken);
        var claim = new JobExecutionState
        {
            FunctionName = "fn",
            JobId = job.Id,
            Type = JobType.TimeJob,
            ClaimOwner = owner,
            ClaimGeneration = job.Lease.Generation,
        };
        await using var pool = new JobsTaskScheduler(maxConcurrency: 1, TimeProvider.System);

        // A null handler proves execution is never reached: the delegate would throw on it.
        var work = JobsAdmissionWorkItem.Create(
            pool,
            provider.GetRequiredService<IInternalJobManager>(),
            null!,
            NullLogger.Instance,
            claim,
            isDue: false
        );
        pool.BeginDrain();
        if (startedAgain)
        {
            // The pool gave the item up without its function's permit, so a new start must not let it run a job.
            pool.Resume();
        }

        // when: the stop already cancelled the item's token
        await work(new CancellationToken(canceled: true));

        // then
        var stored = await store.GetTimeJobByIdAsync(job.Id, AbortToken);
        stored!.Status.Should().Be(JobStatus.Idle);
        stored.Lease.State.Should().NotBe(RowLeaseState.Active);
        stored.RetryCount.Should().Be(0);
    }
}
