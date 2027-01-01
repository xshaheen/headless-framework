// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Jobs;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.JobsThreadPool;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Execution;

/// <summary>
/// A claimed join reads its branches before it runs: it waits while one is pending, fails under an unmet
/// <see cref="JoinPolicy.AllSucceeded"/>, ends cancelled when a cancel was requested, and otherwise runs its handler.
/// </summary>
public sealed class JoinDecisionTests : TestBase
{
    private static readonly DateTimeOffset _Now = new(2026, 06, 17, 12, 00, 00, TimeSpan.Zero);

    [Fact]
    public async Task join_goes_back_to_wait_without_running_while_a_branch_is_pending()
    {
        var (handler, _, updates) = _Create(
            [_Branch(JobStatus.Succeeded), _Branch(JobStatus.InProgress)],
            cancelRequested: false
        );
        var invoked = 0;

        await handler.ExecuteTaskAsync(_Join(JoinPolicy.AllSucceeded, () => invoked++), isDue: false, AbortToken);

        invoked.Should().Be(0);
        updates.Should().ContainSingle(x => x.Status == JobStatus.Idle && x.ReleaseLock);
        updates.Should().NotContain(x => x.Status == JobStatus.Failed || x.Status == JobStatus.Succeeded);
    }

    [Fact]
    public async Task unmet_all_succeeded_join_fails_without_running()
    {
        var (handler, _, updates) = _Create(
            [_Branch(JobStatus.Failed), _Branch(JobStatus.Succeeded)],
            cancelRequested: false
        );
        var invoked = 0;

        await handler.ExecuteTaskAsync(_Join(JoinPolicy.AllSucceeded, () => invoked++), isDue: false, AbortToken);

        invoked.Should().Be(0, "an unmet AllSucceeded join never runs its handler");
        updates
            .Should()
            .ContainSingle(x =>
                x.Status == JobStatus.Failed && x.FailureFingerprint == JobFailureFingerprints.JoinBranchesNotSucceeded
            );
    }

    [Fact]
    public async Task all_completed_join_runs_with_mixed_branch_outcomes()
    {
        var (handler, _, updates) = _Create(
            [_Branch(JobStatus.Failed), _Branch(JobStatus.Cancelled)],
            cancelRequested: false
        );
        var invoked = 0;

        await handler.ExecuteTaskAsync(_Join(JoinPolicy.AllCompleted, () => invoked++), isDue: false, AbortToken);

        invoked.Should().Be(1);
        updates.Should().Contain(x => x.Status == JobStatus.Succeeded);
    }

    [Fact]
    public async Task join_with_a_requested_cancel_ends_cancelled_without_running()
    {
        var (handler, _, updates) = _Create([_Branch(JobStatus.Succeeded)], cancelRequested: true);
        var invoked = 0;

        await handler.ExecuteTaskAsync(_Join(JoinPolicy.AllSucceeded, () => invoked++), isDue: false, AbortToken);

        invoked.Should().Be(0);
        updates.Should().Contain(x => x.Status == JobStatus.Cancelled);
        updates.Should().NotContain(x => x.Status == JobStatus.Succeeded || x.Status == JobStatus.Failed);
    }

    [Fact]
    public async Task reclaimed_join_with_retries_left_runs_its_handler()
    {
        var (handler, _, updates) = _Create([_Branch(JobStatus.Succeeded)], cancelRequested: false);
        var invoked = 0;

        // A reclaim charged one retry for the lost attempt, which the budget still covers.
        await handler.ExecuteTaskAsync(
            _Join(JoinPolicy.AllSucceeded, () => invoked++, retries: 1, retryCount: 1),
            isDue: false,
            AbortToken
        );

        invoked.Should().Be(1);
        updates.Should().Contain(x => x.Status == JobStatus.Succeeded);
    }

    [Fact]
    public async Task reclaimed_join_past_its_retries_fails_without_running()
    {
        var (handler, _, updates) = _Create([_Branch(JobStatus.Succeeded)], cancelRequested: false);
        var invoked = 0;

        await handler.ExecuteTaskAsync(
            _Join(JoinPolicy.AllSucceeded, () => invoked++, retries: 1, retryCount: 2),
            isDue: false,
            AbortToken
        );

        invoked.Should().Be(0);
        updates
            .Should()
            .ContainSingle(x =>
                x.Status == JobStatus.Failed
                && x.FailureFingerprint == JobFailureFingerprints.RetryBudgetExhaustedByRecovery
            );
    }

    [Fact]
    public async Task reclaimed_join_past_its_retries_still_waits_while_a_branch_is_pending()
    {
        var (handler, _, updates) = _Create([_Branch(JobStatus.InProgress)], cancelRequested: false);
        var invoked = 0;

        await handler.ExecuteTaskAsync(
            _Join(JoinPolicy.AllSucceeded, () => invoked++, retries: 1, retryCount: 2),
            isDue: false,
            AbortToken
        );

        invoked.Should().Be(0);
        updates.Should().ContainSingle(x => x.Status == JobStatus.Idle && x.ReleaseLock);
        updates.Should().NotContain(x => x.Status == JobStatus.Failed, "the group decides before the retry budget");
    }

    [Fact]
    public async Task reclaimed_join_past_its_retries_with_a_requested_cancel_ends_cancelled()
    {
        var (handler, _, updates) = _Create([_Branch(JobStatus.Succeeded)], cancelRequested: true);
        var invoked = 0;

        await handler.ExecuteTaskAsync(
            _Join(JoinPolicy.AllSucceeded, () => invoked++, retries: 1, retryCount: 2),
            isDue: false,
            AbortToken
        );

        invoked.Should().Be(0);
        updates.Should().Contain(x => x.Status == JobStatus.Cancelled);
        updates.Should().NotContain(x => x.Status == JobStatus.Failed);
    }

    private static JobJoinBranch _Branch(JobStatus status) => new(Guid.NewGuid(), "branch", status);

    private static JobExecutionState _Join(JoinPolicy policy, Action onRun, int retries = 0, int retryCount = 0) =>
        new()
        {
            Retries = retries,
            RetryCount = retryCount,
            JobId = Guid.NewGuid(),
            ParentId = Guid.NewGuid(),
            FunctionName = "join",
            Type = JobType.TimeJob,
            ScheduledAt = _Now,
            RetryDelays = [TimeSpan.Zero],
            Status = JobStatus.Queued,
            RunCondition = RunCondition.OnSuccess,
            JoinPolicy = policy,
            CachedDelegate = (_, _, _) =>
            {
                onRun();
                return Task.FromResult(Result.Success);
            },
        };

    private static (
        JobsExecutionTaskHandler Handler,
        IInternalJobManager Manager,
        ConcurrentQueue<(JobStatus Status, bool ReleaseLock, string? FailureFingerprint)> Updates
    ) _Create(JobJoinBranch[] branches, bool cancelRequested)
    {
        var updates = new ConcurrentQueue<(JobStatus, bool, string?)>();
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .RenewLeaseAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(JobLeaseRenewalResult.Active));
        manager
            .UpdateTickerAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var state = call.Arg<JobExecutionState>();
                updates.Enqueue((state.Status, state.ReleaseLock, state.FailureFingerprint));
                return Task.FromResult(1);
            });
        manager
            .IsTimeJobCancellationRequestedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<bool?>(cancelRequested));
        manager.GetJoinBranchesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(branches);
        var services = new ServiceCollection();
        services.AddSingleton(manager);
        var registry = JobFunctionRegistryBuilder.Build([], [], []);
        var handler = new JobsExecutionTaskHandler(
            services.BuildServiceProvider(),
            new FakeTimeProvider(_Now),
            Substitute.For<IJobsInstrumentation>(),
            manager,
            registry,
            new JobsExecutionCancellationRegistry(),
            new SchedulerOptionsBuilder(),
            NullLogger<JobsExecutionTaskHandler>.Instance,
            new JobsFunctionTagBound(registry)
        );

        return (handler, manager, updates);
    }
}
