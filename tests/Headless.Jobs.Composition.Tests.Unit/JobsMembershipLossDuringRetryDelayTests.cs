// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.Internal;
using Headless.Jobs.JobsThreadPool;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute.Core;

namespace Tests;

/// <summary>
/// Under <c>MembershipLostBehavior.StopMembershipOnly</c> losing membership stops the jobs loops and nothing else. The
/// Generic Host stops the whole process (<c>BackgroundServiceExceptionBehavior.StopHost</c>) when a background
/// service's <c>ExecuteTask</c> ends faulted or cancelled before the host itself stopped, so each loop must end with
/// <c>ExecuteTask</c> run to completion even when membership is lost while it waits out a restart or an error delay
/// inside one of its <see langword="catch"/> blocks, where its clean-exit handler cannot catch the cancellation.
/// </summary>
public sealed class JobsMembershipLossDuringRetryDelayTests : TestBase
{
    private const int _SchedulerStoppedOnMembershipLossEventId = 3220;
    private const int _FallbackStoppedOnMembershipLossEventId = 3201;
    private const int _SchedulerResumedOnRejoinEventId = 3225;
    private const int _SchedulerReleaseFailedEventId = 3227;
    private const int _FallbackResumedOnRejoinEventId = 3207;

    private static readonly TimeSpan _IdleSleep = TimeSpan.FromDays(1);
    private static readonly TimeSpan _RestartDebounce = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan _RestartDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan _ErrorDelay = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task should_stop_only_the_scheduler_when_membership_is_lost_during_the_restart_delay()
    {
        var manager = Substitute.For<IInternalJobManager>();
        manager.GetNextJobs(Arg.Any<CancellationToken>()).Returns(_Idle());
        await using var fixture = new SchedulerFixture(manager);

        await fixture.Service.StartAsync(AbortToken);
        await fixture.RestartIntoRestartArmAsync(AbortToken);
        await fixture.Clock.WaitForTimerAsync(_RestartDelay, AbortToken);

        await fixture.MembershipLost.CancelAsync();

        await fixture.AssertStoppedOnMembershipLossOnlyAsync();
    }

    [Fact]
    public async Task should_stop_only_the_scheduler_when_membership_is_lost_while_the_restart_releases_claims()
    {
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .GetNextJobs(Arg.Any<CancellationToken>())
            .Returns(_Idle([new JobExecutionState { FunctionName = "membership-probe" }]));

        // The release parks until the test lets it finish, and gives up as soon as its token is cancelled, as a
        // provider's database call would.
        var releaseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager
            .ReleaseAcquiredResources(Arg.Any<JobExecutionState[]?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                releaseEntered.TrySetResult();

                return releaseGate.Task.WaitAsync(call.Arg<CancellationToken>());
            });
        await using var fixture = new SchedulerFixture(manager);

        await fixture.Service.StartAsync(AbortToken);
        await fixture.RestartIntoRestartArmAsync(AbortToken);
        await releaseEntered.Task.Bounded();

        await fixture.MembershipLost.CancelAsync();
        releaseGate.TrySetResult();

        await fixture.AssertStoppedOnMembershipLossOnlyAsync();
    }

    [Fact]
    public async Task should_stop_only_the_scheduler_when_membership_is_lost_during_the_error_delay()
    {
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .GetNextJobs(Arg.Any<CancellationToken>())
            .Returns(
                Task.FromException<(JobsWakeSchedule, JobExecutionState[])>(
                    new InvalidOperationException("store unavailable")
                )
            );
        await using var fixture = new SchedulerFixture(manager);

        await fixture.Service.StartAsync(AbortToken);
        await fixture.Clock.WaitForTimerAsync(_ErrorDelay, AbortToken);

        await fixture.MembershipLost.CancelAsync();

        await fixture.AssertStoppedOnMembershipLossOnlyAsync();
    }

    [Fact]
    public async Task should_release_nothing_when_a_poll_fails_before_it_claimed_anything()
    {
        // given: the empty form of the release takes back every row this node holds, among them the one an enqueue has
        // just claimed for immediate dispatch
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .GetNextJobs(Arg.Any<CancellationToken>())
            .Returns(
                Task.FromException<(JobsWakeSchedule, JobExecutionState[])>(
                    new InvalidOperationException("deadlock victim")
                )
            );
        await using var fixture = new SchedulerFixture(manager);

        // when: the error delay is armed only after the failed poll was cleaned up
        await fixture.Service.StartAsync(AbortToken);
        await fixture.Clock.WaitForTimerAsync(_ErrorDelay, AbortToken);

        // then
        await manager.DidNotReceiveWithAnyArgs().ReleaseAcquiredResources(default!, AbortToken);
    }

    [Fact]
    public async Task should_release_only_the_claims_of_a_pass_that_fails_after_its_poll()
    {
        // given: the pass fails while it still holds the run its poll claimed
        var claimed = new JobExecutionState { FunctionName = "membership-probe" };
        var manager = Substitute.For<IInternalJobManager>();
        manager.GetNextJobs(Arg.Any<CancellationToken>()).Returns(_Idle([claimed]));
        await using var fixture = new SchedulerFixture(manager);
        fixture.ExecutionContext.NotifyCoreAction = (_, type) =>
        {
            if (type == CoreNotifyActionType.NotifyNextOccurence)
            {
                throw new InvalidOperationException("notification failed");
            }
        };

        // when: the error delay is armed only after the failed pass was cleaned up
        await fixture.Service.StartAsync(AbortToken);
        await fixture.Clock.WaitForTimerAsync(_ErrorDelay, AbortToken);

        // then
        await manager
            .Received(1)
            .ReleaseAcquiredResources(
                Arg.Is<JobExecutionState[]>(x => x.Length == 1 && ReferenceEquals(x[0], claimed)),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_stop_only_the_fallback_when_membership_is_lost_during_the_error_delay()
    {
        var fallbackPeriod = TimeSpan.FromSeconds(7);
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using var membershipLost = new CancellationTokenSource();
        var ownerIdentity = Substitute.For<IJobsOwnerIdentity>();
        ownerIdentity.MembershipLostToken.Returns(membershipLost.Token);
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .RunTimedOutTickers(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<JobExecutionState[]>(new InvalidOperationException("store unavailable")));
        var logger = new CapturingLogger<JobsFallbackBackgroundService>();

        await using var serviceProvider = _ServiceProvider(manager);
        await using var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        using var service = new JobsFallbackBackgroundService(
            manager,
            new SchedulerOptionsBuilder { FallbackIntervalChecker = fallbackPeriod },
            _Handler(serviceProvider, manager),
            taskScheduler,
            new JobFunctionConcurrencyGate(),
            JobFunctionRegistryBuilder.Build([], [], []),
            clock,
            ownerIdentity,
            TestActivationBarrier.Opened(),
            logger
        );

        await service.StartAsync(AbortToken);
        await clock.WaitForTimerAsync(fallbackPeriod, AbortToken);

        await membershipLost.CancelAsync();

        await _AssertCompletedAsync(service.ExecuteTask);
        logger
            .Entries.Should()
            .ContainSingle(entry =>
                entry.EventId == _FallbackStoppedOnMembershipLossEventId && entry.Level == LogLevel.Warning
            );

        await service.StopAsync(AbortToken);
    }

    [Theory]
    [InlineData(nameof(IInternalJobManager.ReclaimStalledResources))]
    [InlineData(nameof(IInternalJobManager.GetActiveOwnerIdsAsync))]
    public async Task should_claim_nothing_when_membership_is_lost_during_a_reclaim_sweep(string sweepStep)
    {
        // given: the node loses its membership while the store answers one of the reclaim sweeps
        using var membershipLost = new CancellationTokenSource();
        var manager = Substitute.For<IInternalJobManager>();
        if (string.Equals(sweepStep, nameof(IInternalJobManager.ReclaimStalledResources), StringComparison.Ordinal))
        {
            manager.ReclaimStalledResources(Arg.Any<CancellationToken>()).Returns(loseMembership<JobReclaimCounts>);
        }
        else
        {
            manager.GetActiveOwnerIdsAsync(Arg.Any<CancellationToken>()).Returns(loseMembership<string[]>);
        }

        var logger = new CapturingLogger<JobsFallbackBackgroundService>();
        await using var serviceProvider = _ServiceProvider(manager);
        await using var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        using var service = _ClusteredFallback(
            manager,
            serviceProvider,
            taskScheduler,
            Substitute.For<INodeMembership>(),
            logger,
            membershipLost.Token
        );

        // when
        await service.StartAsync(AbortToken);

        // then: the loop stops on the loss alone, and does not report the interrupted sweep as a failure
        await _AssertCompletedAsync(service.ExecuteTask);
        logger.Entries.Should().ContainSingle().Which.EventId.Should().Be(_FallbackStoppedOnMembershipLossEventId);
        await manager.DidNotReceive().RunTimedOutTickers(Arg.Any<CancellationToken>());

        await service.StopAsync(AbortToken);

        async Task<T> loseMembership<T>(CallInfo call)
        {
            await membershipLost.CancelAsync();

            return await Task.FromCanceled<T>(call.Arg<CancellationToken>());
        }
    }

    [Theory]
    [InlineData(
        nameof(IInternalJobManager.ReclaimStalledResources),
        nameof(IInternalJobManager.GetActiveOwnerIdsAsync)
    )]
    [InlineData(
        nameof(IInternalJobManager.ReleaseDeadNodeResources),
        nameof(IInternalJobManager.DeleteExpiredIdempotencyReservationsAsync)
    )]
    public async Task should_not_start_the_next_sweep_when_a_reclaim_fails_after_membership_is_lost(
        string failingStep,
        string nextSweepStep
    )
    {
        // given: one outage costs the node its membership and then fails the reclaim
        using var membershipLost = new CancellationTokenSource();
        var membership = Substitute.For<INodeMembership>();
        membership.ClusterName.Returns("orders");
        membership
            .GetLivenessSnapshotAsync(Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IReadOnlyList<NodeLivenessSnapshot>>([]));
        var manager = Substitute.For<IInternalJobManager>();
        if (string.Equals(failingStep, nameof(IInternalJobManager.ReclaimStalledResources), StringComparison.Ordinal))
        {
            manager.ReclaimStalledResources(Arg.Any<CancellationToken>()).Returns(failAfterMembershipLoss);
        }
        else
        {
            manager
                .GetActiveOwnerIdsAsync(Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string[]>([NodeOwnerTag.Format("orders", NodeIdentity.Parse("ghost@1"))]));
            manager
                .ReleaseDeadNodeResources(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(failAfterMembershipLoss);
        }

        await using var serviceProvider = _ServiceProvider(manager);
        await using var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        using var service = _ClusteredFallback(
            manager,
            serviceProvider,
            taskScheduler,
            membership,
            new CapturingLogger<JobsFallbackBackgroundService>(),
            membershipLost.Token
        );

        // when
        await service.StartAsync(AbortToken);

        // then: starting the next sweep would stamp its interval, and the node would wait that out after it rejoins
        await _AssertCompletedAsync(service.ExecuteTask);
        var steps = manager.ReceivedCalls().Select(call => call.GetMethodInfo().Name).ToList();
        steps.Should().Contain(failingStep).And.NotContain(nextSweepStep);
        steps.Should().NotContain(nameof(IInternalJobManager.RunTimedOutTickers));

        await service.StopAsync(AbortToken);

        async Task<JobReclaimCounts> failAfterMembershipLoss(CallInfo call)
        {
            await membershipLost.CancelAsync();

            throw new JobReclaimException(default, [new TimeoutException("store is down")]);
        }
    }

    [Fact]
    public async Task should_poll_again_under_the_new_incarnation_once_the_node_rejoins()
    {
        // given: a scheduler that lost its membership
        var manager = Substitute.For<IInternalJobManager>();
        manager.GetNextJobs(Arg.Any<CancellationToken>()).Returns(_Idle());
        await using var fixture = new SchedulerFixture(manager);
        using var secondLost = new CancellationTokenSource();
        var rejoin = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = fixture.WaitForRejoinOn(rejoin.Task);
        await fixture.Service.StartAsync(AbortToken);
        await fixture.Clock.WaitForTimerAsync(_IdleSleep, AbortToken);
        await fixture.MembershipLost.CancelAsync();
        await waiting.Bounded();
        manager
            .ReceivedCalls()
            .Count(call =>
                string.Equals(call.GetMethodInfo().Name, nameof(manager.GetNextJobs), StringComparison.Ordinal)
            )
            .Should()
            .Be(1);

        // when
        fixture.OwnerIdentity.MembershipLostToken.Returns(secondLost.Token);
        rejoin.SetResult(true);

        // then: it schedules again, and the next loss stops it again
        await fixture.Clock.WaitForTimerAsync(_IdleSleep, AbortToken);
        fixture.Logger.Entries.Should().ContainSingle(entry => entry.EventId == _SchedulerResumedOnRejoinEventId);
        fixture.OwnerIdentity.WaitForMembershipAsync(Arg.Any<CancellationToken>()).Returns(false);
        await secondLost.CancelAsync();
        await _AssertCompletedAsync(fixture.Service.ExecuteTask);
        fixture.Logger.Entries.Count(entry => entry.EventId == _SchedulerStoppedOnMembershipLossEventId).Should().Be(2);
    }

    [Fact]
    public async Task should_end_the_scheduler_cleanly_when_the_host_stops_while_it_waits_to_rejoin()
    {
        var manager = Substitute.For<IInternalJobManager>();
        manager.GetNextJobs(Arg.Any<CancellationToken>()).Returns(_Idle());
        await using var fixture = new SchedulerFixture(manager);
        var waiting = fixture.WaitForRejoinOn(new TaskCompletionSource<bool>().Task);
        await fixture.Service.StartAsync(AbortToken);
        await fixture.Clock.WaitForTimerAsync(_IdleSleep, AbortToken);
        await fixture.MembershipLost.CancelAsync();
        await waiting.Bounded();

        await fixture.Service.StopAsync(AbortToken);

        await _AssertCompletedAsync(fixture.Service.ExecuteTask);
    }

    [Fact]
    public async Task should_keep_the_scheduler_alive_when_releasing_its_claims_fails()
    {
        // given: the store that cost the node its membership also refuses the release
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .GetNextJobs(Arg.Any<CancellationToken>())
            .Returns(_Idle([new JobExecutionState { FunctionName = "membership-probe" }]));
        manager
            .ReleaseAcquiredResources(Arg.Any<JobExecutionState[]?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("store unavailable")));
        await using var fixture = new SchedulerFixture(manager);
        await fixture.Service.StartAsync(AbortToken);
        await fixture.Clock.WaitForTimerAsync(_IdleSleep, AbortToken);

        // when
        await fixture.MembershipLost.CancelAsync();

        // then
        await fixture.AssertStoppedOnMembershipLossOnlyAsync();
        fixture.Logger.Entries.Should().ContainSingle(entry => entry.EventId == _SchedulerReleaseFailedEventId);
    }

    [Fact]
    public async Task should_sweep_again_under_the_new_incarnation_once_the_node_rejoins()
    {
        // given
        var fallbackPeriod = TimeSpan.FromSeconds(7);
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using var firstLost = new CancellationTokenSource();
        using var secondLost = new CancellationTokenSource();
        var ownerIdentity = Substitute.For<IJobsOwnerIdentity>();
        ownerIdentity.MembershipLostToken.Returns(firstLost.Token);
        ownerIdentity
            .WaitForMembershipAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                ownerIdentity.MembershipLostToken.Returns(secondLost.Token);

                return ValueTask.FromResult(true);
            });
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .RunTimedOutTickers(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Array.Empty<JobExecutionState>()));
        var logger = new CapturingLogger<JobsFallbackBackgroundService>();
        await using var serviceProvider = _ServiceProvider(manager);
        await using var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        using var service = new JobsFallbackBackgroundService(
            manager,
            new SchedulerOptionsBuilder { FallbackIntervalChecker = fallbackPeriod },
            _Handler(serviceProvider, manager),
            taskScheduler,
            new JobFunctionConcurrencyGate(),
            JobFunctionRegistryBuilder.Build([], [], []),
            clock,
            ownerIdentity,
            TestActivationBarrier.Opened(),
            logger
        );
        await service.StartAsync(AbortToken);
        await clock.WaitForTimerAsync(fallbackPeriod, AbortToken);

        // when
        await firstLost.CancelAsync();

        // then
        await clock.WaitForTimerAsync(fallbackPeriod, AbortToken);
        logger.Entries.Should().ContainSingle(entry => entry.EventId == _FallbackResumedOnRejoinEventId);
        service.ExecuteTask!.IsCompleted.Should().BeFalse();

        await service.StopAsync(AbortToken);
        await _AssertCompletedAsync(service.ExecuteTask);
    }

    private static Task<(JobsWakeSchedule, JobExecutionState[])> _Idle(JobExecutionState[]? functions = null)
    {
        // No next wake: the loop sleeps its one-day idle period until a restart cuts it short.
        return Task.FromResult((JobsWakeSchedule.Idle, functions ?? []));
    }

    private static async Task _AssertCompletedAsync(Task? executeTask)
    {
        executeTask.Should().NotBeNull();

        // Awaited without rethrowing so a cancelled or faulted loop fails on the status assertion below, which names
        // the outcome the host would have reacted to.
        await Task.WhenAny(executeTask!).Bounded();

        executeTask
            .Status.Should()
            .Be(
                TaskStatus.RanToCompletion,
                "a cancelled or faulted ExecuteTask makes the host stop the whole process under StopHost, {0}",
                executeTask.Exception?.InnerException?.ToString() ?? "the loop was cancelled"
            );
    }

    private static ServiceProvider _ServiceProvider(IInternalJobManager manager)
    {
        var services = new ServiceCollection();
        services.AddSingleton(manager);

        return services.BuildServiceProvider();
    }

    /// <summary>The fallback loop of a node in a cluster, so its passes include the orphaned-owner sweep.</summary>
    private static JobsFallbackBackgroundService _ClusteredFallback(
        IInternalJobManager manager,
        IServiceProvider serviceProvider,
        JobsTaskScheduler taskScheduler,
        INodeMembership membership,
        ILogger<JobsFallbackBackgroundService> logger,
        CancellationToken membershipLost
    )
    {
        var ownerIdentity = Substitute.For<IJobsOwnerIdentity>();
        ownerIdentity.MembershipLostToken.Returns(membershipLost);

        return new JobsFallbackBackgroundService(
            manager,
            new SchedulerOptionsBuilder(),
            _Handler(serviceProvider, manager),
            taskScheduler,
            new JobFunctionConcurrencyGate(),
            JobFunctionRegistryBuilder.Build([], [], []),
            new TimerSignalingFakeTimeProvider(),
            ownerIdentity,
            TestActivationBarrier.Opened(),
            logger,
            membership
        );
    }

    private static JobsExecutionTaskHandler _Handler(IServiceProvider serviceProvider, IInternalJobManager manager)
    {
        return new JobsExecutionTaskHandler(
            serviceProvider,
            TimeProvider.System,
            Substitute.For<IJobsInstrumentation>(),
            manager,
            JobFunctionRegistryBuilder.Build([], [], []),
            new JobsExecutionCancellationRegistry(),
            new SchedulerOptionsBuilder(),
            NullLogger<JobsExecutionTaskHandler>.Instance,
            new JobsFunctionTagBound(JobFunctionRegistryBuilder.Build([], [], []))
        );
    }

    private sealed class SchedulerFixture : IAsyncDisposable
    {
        private readonly ServiceProvider _serviceProvider;
        private readonly JobsTaskScheduler _taskScheduler;

        public SchedulerFixture(IInternalJobManager manager)
        {
            Manager = manager;
            OwnerIdentity.MembershipLostToken.Returns(MembershipLost.Token);

            _serviceProvider = _ServiceProvider(Manager);
            _taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
            Service = new JobsSchedulerBackgroundService(
                ExecutionContext,
                JobFunctionRegistryBuilder.Build([], [], []),
                _Handler(_serviceProvider, Manager),
                _taskScheduler,
                Manager,
                new JobFunctionConcurrencyGate(),
                Clock,
                OwnerIdentity,
                new SchedulerOptionsBuilder(),
                TestActivationBarrier.Opened(),
                Logger
            );
        }

        public TimerSignalingFakeTimeProvider Clock { get; } =
            new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        public JobsExecutionContext ExecutionContext { get; } = new();

        public CancellationTokenSource MembershipLost { get; } = new();

        public IJobsOwnerIdentity OwnerIdentity { get; } = Substitute.For<IJobsOwnerIdentity>();

        public IInternalJobManager Manager { get; }

        public CapturingLogger<JobsSchedulerBackgroundService> Logger { get; } = new();

        public JobsSchedulerBackgroundService Service { get; }

        /// <summary>
        /// Waits for the loop to park in its idle sleep, then requests a restart and lets its debounce fire, which
        /// cancels the sleep and sends the loop into its restart arm.
        /// </summary>
        public async Task RestartIntoRestartArmAsync(CancellationToken cancellationToken)
        {
            await Clock.WaitForTimerAsync(_IdleSleep, cancellationToken);
            Service.Restart();
            await Clock.WaitForTimerAsync(_RestartDebounce, cancellationToken);
            Clock.Advance(_RestartDebounce);
        }

        /// <summary>
        /// Makes the loop wait on <paramref name="rejoin"/> after a loss, and returns a task that completes once it does.
        /// </summary>
        public Task WaitForRejoinOn(Task<bool> rejoin)
        {
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            OwnerIdentity
                .WaitForMembershipAsync(Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    waiting.TrySetResult();

                    return new ValueTask<bool>(rejoin.WaitAsync(call.Arg<CancellationToken>()));
                });

            return waiting.Task;
        }

        public async Task AssertStoppedOnMembershipLossOnlyAsync()
        {
            await _AssertCompletedAsync(Service.ExecuteTask);
            Logger
                .Entries.Should()
                .ContainSingle(entry =>
                    entry.EventId == _SchedulerStoppedOnMembershipLossEventId && entry.Level == LogLevel.Warning
                );
        }

        public async ValueTask DisposeAsync()
        {
            await Service.StopAsync(CancellationToken.None);
            Service.Dispose();
            await _taskScheduler.DisposeAsync();
            await _serviceProvider.DisposeAsync();
            MembershipLost.Dispose();
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly Lock _lock = new();
        private readonly List<(LogLevel Level, int EventId)> _entries = [];

        public IReadOnlyList<(LogLevel Level, int EventId)> Entries
        {
            get
            {
                lock (_lock)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            lock (_lock)
            {
                _entries.Add((logLevel, eventId.Id));
            }
        }
    }
}
