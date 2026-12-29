// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Managers;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute.ExceptionExtensions;

namespace Tests.Managers;

/// <summary>
/// The internal manager wraps the provider reconcile with the post-commit scheduler nudge
/// (<c>IJobsHostScheduler.RestartIfNeeded</c>) and runs the poll-time skip-only safety net inside
/// <c>GetNextJobs</c>. Uses the real in-memory provider so the release/skip semantics and the wiring are exercised
/// together; a substitute host scheduler captures the wake.
/// </summary>
public sealed class TimedDescendantReconcileManagerTests : TestBase
{
    private const string _NodeA = "node-a";
    private static readonly DateTimeOffset _Now = new(2026, 06, 17, 12, 00, 00, TimeSpan.Zero);

    private static (
        InternalJobsManager Manager,
        JobsInMemoryPersistenceProvider Provider,
        IJobsHostScheduler Scheduler
    ) _Create()
    {
        var time = new FakeTimeProvider(_Now);
        var scheduler = Substitute.For<IJobsHostScheduler>();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = _NodeA });
        services.AddSingleton(scheduler);
        var sp = services.BuildServiceProvider();

        var provider = new JobsInMemoryPersistenceProvider(sp);
        var manager = new InternalJobsManager(
            provider,
            time,
            Substitute.For<IJobsNotificationHubSender>(),
            new CronScheduleCache(TimeZoneInfo.Utc),
            NullLogger<InternalJobsManager>.Instance,
            JobsRequestSerializationOptions.Default,
            sp.GetRequiredService<IGuidGenerator>(),
            sp,
            sp.GetRequiredService<SchedulerOptionsBuilder>()
        );

        return (manager, provider, scheduler);
    }

    private static TimeJobEntity _Parent(JobStatus status) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "parent",
            Status = status,
            ScheduledAt = _Now.AddMinutes(-1),
        };

    private static TimeJobEntity _TimedChild(Guid parentId, RunCondition condition, DateTimeOffset scheduledAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "child",
            Status = JobStatus.Idle,
            ParentId = parentId,
            RunCondition = condition,
            ScheduledAt = scheduledAt,
        };

    private static TimeJobEntity _NonTimedChild(Guid parentId, RunCondition condition) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "descendant",
            Status = JobStatus.Idle,
            ParentId = parentId,
            RunCondition = condition,
            ScheduledAt = null,
        };

    [Fact]
    public async Task apply_parent_terminal_run_conditions_wakes_the_scheduler_for_the_released_child()
    {
        var (manager, provider, scheduler) = _Create();
        var parent = _Parent(JobStatus.Succeeded);
        var child = _TimedChild(parent.Id, RunCondition.OnSuccess, _Now.AddMinutes(-2));
        await provider.AddTimeJobsAsync([parent, child], AbortToken);

        await manager.ApplyParentTerminalRunConditionsAsync(parent.Id, AbortToken);

        // The provider commits the release before the manager nudges the scheduler with the earliest released time.
        scheduler.Received(1).RestartIfNeeded(_Now);
        (await provider.GetTimeJobByIdAsync(child.Id, AbortToken))!.ScheduledAt.Should().Be(_Now);
    }

    [Fact]
    public async Task apply_parent_terminal_run_conditions_does_not_wake_the_scheduler_when_nothing_is_released()
    {
        var (manager, provider, scheduler) = _Create();
        var parent = _Parent(JobStatus.Failed);
        var child = _TimedChild(parent.Id, RunCondition.OnSuccess, _Now);
        await provider.AddTimeJobsAsync([parent, child], AbortToken);

        await manager.ApplyParentTerminalRunConditionsAsync(parent.Id, AbortToken);

        scheduler.DidNotReceive().RestartIfNeeded(Arg.Any<DateTimeOffset?>());
        (await provider.GetTimeJobByIdAsync(child.Id, AbortToken))!.Status.Should().Be(JobStatus.Skipped);
    }

    [Fact]
    public async Task cancelling_an_idle_parent_skips_its_timed_on_success_children_with_their_subtree()
    {
        var (manager, provider, scheduler) = _Create();
        var parent = _Parent(JobStatus.Idle);
        var child = _TimedChild(parent.Id, RunCondition.OnSuccess, _Now);
        var grandChild = _NonTimedChild(child.Id, RunCondition.OnSuccess);
        await provider.AddTimeJobsAsync([parent, child, grandChild], AbortToken);

        var cancelled = await manager.RequestTimeJobCancellationAsync(parent.Id, AbortToken);

        cancelled.Should().BeTrue();
        (await provider.GetTimeJobByIdAsync(parent.Id, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
        // No timed child (nor its subtree) strands Idle behind the new gate.
        (await provider.GetTimeJobByIdAsync(child.Id, AbortToken))!.Status.Should().Be(JobStatus.Skipped);
        (await provider.GetTimeJobByIdAsync(grandChild.Id, AbortToken))!.Status.Should().Be(JobStatus.Skipped);
        scheduler.DidNotReceive().RestartIfNeeded(Arg.Any<DateTimeOffset?>());
    }

    [Fact]
    public async Task cancelling_an_idle_parent_releases_a_matching_on_cancelled_child_and_wakes_the_scheduler()
    {
        var (manager, provider, scheduler) = _Create();
        var parent = _Parent(JobStatus.Idle);
        var child = _TimedChild(parent.Id, RunCondition.OnCancelled, _Now.AddMinutes(-2));
        await provider.AddTimeJobsAsync([parent, child], AbortToken);

        await manager.RequestTimeJobCancellationAsync(parent.Id, AbortToken);

        var stored = await provider.GetTimeJobByIdAsync(child.Id, AbortToken);
        stored!.Status.Should().Be(JobStatus.Idle, "OnCancelled matches a cancelled parent and is released");
        stored.ScheduledAt.Should().Be(_Now, "the past-due released child is re-stamped to now");
        // Finding 3: the cancellation-release earliest time reaches the same post-commit RestartIfNeeded wake.
        scheduler.Received(1).RestartIfNeeded(_Now);
    }

    [Fact]
    public async Task request_time_job_cancellation_returns_true_even_when_the_post_commit_reconcile_throws()
    {
        // The provider accepts (commits) the cancellation, then the post-commit timed-descendant reconcile throws. The
        // cancellation is already durable, so the recoverable reconcile failure must NOT fail the accepted call.
        var time = new FakeTimeProvider(_Now);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = _NodeA });
        var sp = services.BuildServiceProvider();

        var provider = Substitute.For<IJobPersistenceProvider>();
        var jobId = Guid.NewGuid();
        provider.RequestTimeJobCancellationAsync(jobId, Arg.Any<CancellationToken>()).Returns(true);
        provider
            .ApplyParentTerminalRunConditionsAsync(Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("post-commit reconcile boom"));

        var manager = new InternalJobsManager(
            provider,
            time,
            Substitute.For<IJobsNotificationHubSender>(),
            new CronScheduleCache(TimeZoneInfo.Utc),
            NullLogger<InternalJobsManager>.Instance,
            JobsRequestSerializationOptions.Default,
            sp.GetRequiredService<IGuidGenerator>(),
            sp,
            sp.GetRequiredService<SchedulerOptionsBuilder>()
        );

        var accepted = await manager.RequestTimeJobCancellationAsync(jobId, AbortToken);

        accepted.Should().BeTrue("a failing post-commit reconcile must not fail the already-committed cancellation");
        // The committed cancellation's follow-up runs under CancellationToken.None, not the caller's token.
        await provider.Received(1).ApplyParentTerminalRunConditionsAsync(jobId, CancellationToken.None);
    }

    [Fact]
    public async Task get_next_jobs_runs_the_poll_time_skip_only_safety_net()
    {
        var (manager, provider, scheduler) = _Create();
        // Parent seeded directly terminal — a terminalization path that never invoked the per-parent reconcile.
        var parent = _Parent(JobStatus.Failed);
        var child = _TimedChild(parent.Id, RunCondition.OnSuccess, _Now);
        await provider.AddTimeJobsAsync([parent, child], AbortToken);

        await manager.GetNextJobs(AbortToken);

        (await provider.GetTimeJobByIdAsync(child.Id, AbortToken))!
            .Status.Should()
            .Be(JobStatus.Skipped, "the poll-time safety net skips a stranded non-matching timed child");
        scheduler.DidNotReceive().RestartIfNeeded(Arg.Any<DateTimeOffset?>());
    }

    [Fact]
    public async Task get_next_jobs_surfaces_a_store_fault_the_cancel_caused_in_the_safety_net()
    {
        var time = new FakeTimeProvider(_Now);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = _NodeA });
        await using var sp = services.BuildServiceProvider();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var fault = Substitute.For<DbException>();
        var provider = Substitute.For<IJobPersistenceProvider>();
        provider
            .SkipStrandedTimedChildrenAsync(Arg.Any<CancellationToken>())
            .Returns<int>(_ =>
            {
                stop.Cancel();

                throw fault;
            });

        var manager = new InternalJobsManager(
            provider,
            time,
            Substitute.For<IJobsNotificationHubSender>(),
            new CronScheduleCache(TimeZoneInfo.Utc),
            NullLogger<InternalJobsManager>.Instance,
            JobsRequestSerializationOptions.Default,
            sp.GetRequiredService<IGuidGenerator>(),
            sp,
            sp.GetRequiredService<SchedulerOptionsBuilder>()
        );

        var thrown = await FluentActions
            .Awaiting(() => manager.GetNextJobs(stop.Token))
            .Should()
            .ThrowAsync<DbException>();

        thrown.Which.Should().BeSameAs(fault);
        await provider.DidNotReceive().GetEarliestTimeJobsAsync(Arg.Any<CancellationToken>());
    }
}
