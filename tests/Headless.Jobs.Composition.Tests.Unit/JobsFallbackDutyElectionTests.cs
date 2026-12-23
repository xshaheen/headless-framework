// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Coordination;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Coordination;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.JobsThreadPool;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>
/// Pins how the fallback loop's three maintenance sweeps follow the cluster duty election: which duties a host
/// declares, that only the holding host sweeps, when progress is recorded, and that the in-memory path and a frozen
/// scheduler opt out. The election's own ranking and takeover bounds are covered in the Coordination tests.
/// </summary>
public sealed class JobsFallbackDutyElectionTests : TestBase
{
    private static readonly TimeSpan _period = TimeSpan.FromSeconds(30);

    private static readonly string[] _allDuties =
    [
        JobsFallbackBackgroundService.StallReclaimDuty,
        JobsFallbackBackgroundService.ReservationsDuty,
        JobsFallbackBackgroundService.OrphanReclaimDuty,
        JobsFallbackBackgroundService.WorkflowRetentionDuty,
    ];

    [Fact]
    public async Task should_run_each_maintenance_sweep_on_the_holding_host_only()
    {
        // given
        var duties = new SharedDuties { Holder = "host-a" };
        var clock = new TimerSignalingFakeTimeProvider();
        await using var hostA = _Host("host-a", duties, clock);
        await using var hostB = _Host("host-b", duties, clock);
        await using var hostC = _Host("host-c", duties, clock);

        // when
        foreach (var host in new[] { hostA, hostB, hostC })
        {
            await host.Service.StartAsync(AbortToken);
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);
        }

        try
        {
            // then
            await hostA.Manager.Received(1).ReclaimStalledResources(Arg.Any<CancellationToken>());
            await hostA.Manager.Received(1).DeleteExpiredIdempotencyReservationsAsync(Arg.Any<CancellationToken>());
            await hostA.Manager.Received(1).GetActiveOwnerIdsAsync(Arg.Any<CancellationToken>());
            await hostA.Manager.Received(1).PurgeExpiredWorkflowsAsync(Arg.Any<CancellationToken>());

            foreach (var standby in new[] { hostB, hostC })
            {
                await standby.Manager.DidNotReceive().ReclaimStalledResources(Arg.Any<CancellationToken>());
                await standby
                    .Manager.DidNotReceive()
                    .DeleteExpiredIdempotencyReservationsAsync(Arg.Any<CancellationToken>());
                await standby.Manager.DidNotReceive().GetActiveOwnerIdsAsync(Arg.Any<CancellationToken>());
                await standby.Manager.DidNotReceive().PurgeExpiredWorkflowsAsync(Arg.Any<CancellationToken>());

                // Re-dispatching timed-out work is not a duty: every host still does it.
                await standby.Manager.Received(1).RunTimedOutTickers(Arg.Any<CancellationToken>());
            }

            duties.Declared("host-a").Should().BeEquivalentTo(_allDuties);
            duties.Declared("host-b").Should().BeEquivalentTo(_allDuties);
            duties.Progress("host-a").Should().BeEquivalentTo(_allDuties);
            duties.Progress("host-b").Should().BeEmpty();
        }
        finally
        {
            await hostA.Service.StopAsync(CancellationToken.None);
            await hostB.Service.StopAsync(CancellationToken.None);
            await hostC.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_record_no_progress_while_a_sweep_is_blocked_or_after_it_throws()
    {
        // given a stall sweep that throws once, then blocks, then returns
        var duties = new SharedDuties { Holder = "host-a" };
        var clock = new TimerSignalingFakeTimeProvider();
        await using var host = _Host("host-a", duties, clock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<JobReclaimCounts>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var manager = host.Manager;
        manager
            .ReclaimStalledResources(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new InvalidOperationException("store unavailable");
                }

                entered.TrySetResult();

                return release.Task;
            });

        await host.Service.StartAsync(AbortToken);

        try
        {
            // when the sweep throws
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            // then
            duties.Progress("host-a").Should().NotContain(JobsFallbackBackgroundService.StallReclaimDuty);

            // when the next sweep blocks
            clock.Advance(_period);
            await entered.Task.WaitAsync(AbortToken);

            // then
            duties.Progress("host-a").Should().NotContain(JobsFallbackBackgroundService.StallReclaimDuty);

            // when it returns
            release.SetResult(default);
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            // then
            duties.Progress("host-a").Should().Contain(JobsFallbackBackgroundService.StallReclaimDuty);
        }
        finally
        {
            await host.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_sweep_on_every_host_on_the_in_memory_path()
    {
        // given an election that would never pick this host, on a host without a dead-owner reclaimer
        var duties = new SharedDuties { Holder = "someone-else" };
        var clock = new TimerSignalingFakeTimeProvider();
        await using var host = _Host("host-a", duties, clock, durable: false);

        // when
        await host.Service.StartAsync(AbortToken);

        try
        {
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            // then
            await host.Manager.Received(1).ReclaimStalledResources(Arg.Any<CancellationToken>());
            await host.Manager.Received(1).DeleteExpiredIdempotencyReservationsAsync(Arg.Any<CancellationToken>());
            await host.Manager.Received(1).PurgeExpiredWorkflowsAsync(Arg.Any<CancellationToken>());
            duties.Declared("host-a").Should().BeEmpty();
        }
        finally
        {
            await host.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_read_its_own_liveness_snapshot_after_the_owner_scan_when_holding_the_orphan_sweep()
    {
        // given
        var duties = new SharedDuties { Holder = "host-a" };
        var clock = new TimerSignalingFakeTimeProvider();
        await using var host = _Host("host-a", duties, clock);
        var manager = host.Manager;
        manager.GetActiveOwnerIdsAsync(Arg.Any<CancellationToken>()).Returns(["default/node-gone@1"]);

        // when
        await host.Service.StartAsync(AbortToken);

        try
        {
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            // then
            Received.InOrder(() =>
            {
                _ = host.Manager.GetActiveOwnerIdsAsync(Arg.Any<CancellationToken>());
                _ = host.Membership.GetLivenessSnapshotAsync(Arg.Any<CancellationToken>());
                _ = host.Manager.ReleaseDeadNodeResources(
                    Arg.Is<IReadOnlyCollection<string>>(owners => owners.Single() == "default/node-gone@1"),
                    Arg.Any<CancellationToken>()
                );
            });

            duties.Progress("host-a").Should().Contain(JobsFallbackBackgroundService.OrphanReclaimDuty);
        }
        finally
        {
            await host.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_withdraw_its_duties_while_frozen_and_declare_them_again_after_resume()
    {
        // given
        var duties = new SharedDuties { Holder = "host-a" };
        var clock = new TimerSignalingFakeTimeProvider();
        await using var host = _Host("host-a", duties, clock);
        await host.Service.StartAsync(AbortToken);

        try
        {
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);
            duties.Declared("host-a").Should().BeEquivalentTo(_allDuties);

            // when
            host.TaskScheduler.Freeze();
            clock.Advance(_period);
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            // then
            duties.Declared("host-a").Should().BeEmpty();

            // when
            host.TaskScheduler.Resume();
            clock.Advance(_period);
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            // then
            duties.Declared("host-a").Should().BeEquivalentTo(_allDuties);
        }
        finally
        {
            await host.Service.StopAsync(CancellationToken.None);
        }

        duties.Declared("host-a").Should().BeEmpty("a stopped loop withdraws every duty it held");
    }

    [Fact]
    public async Task should_purge_finished_jobs_on_the_holding_host_only()
    {
        // given
        var duties = new SharedDuties { Holder = "host-a" };
        var clock = new TimerSignalingFakeTimeProvider();
        var retention = new JobsRetentionOptions { Succeeded = TimeSpan.FromHours(24) };
        await using var holder = _Host("host-a", duties, clock, retention: retention);
        await using var standby = _Host("host-b", duties, clock, retention: retention);

        // when
        await holder.Service.StartAsync(AbortToken);
        (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);
        await standby.Service.StartAsync(AbortToken);
        (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

        try
        {
            // then
            await holder
                .Manager.Received(1)
                .PurgeFinishedJobsAsync(
                    retention.Succeeded,
                    failedRetention: null,
                    cronOccurrenceSucceededRetention: null,
                    cronOccurrenceFailedRetention: null,
                    Arg.Any<CancellationToken>()
                );
            await standby
                .Manager.DidNotReceiveWithAnyArgs()
                .PurgeFinishedJobsAsync(
                    succeededRetention: null,
                    failedRetention: null,
                    cronOccurrenceSucceededRetention: null,
                    cronOccurrenceFailedRetention: null,
                    AbortToken
                );
            duties.Declared("host-b").Should().Contain(JobsFallbackBackgroundService.RetentionDuty);
            duties.Progress("host-a").Should().Contain(JobsFallbackBackgroundService.RetentionDuty);
        }
        finally
        {
            await holder.Service.StopAsync(CancellationToken.None);
            await standby.Service.StopAsync(CancellationToken.None);
        }

        duties.Declared("host-a").Should().BeEmpty("a stopped loop withdraws every duty it held");
    }

    [Fact]
    public async Task should_record_progress_independently_when_one_retention_purge_fails()
    {
        // given a host holding both retention duties where workflow purge throws and finished-job purge succeeds
        var duties = new SharedDuties { Holder = "host-a" };
        var clock = new TimerSignalingFakeTimeProvider();
        var retention = new JobsRetentionOptions { Succeeded = TimeSpan.FromHours(24) };
        await using var host = _Host("host-a", duties, clock, retention: retention);
        host.Manager.PurgeExpiredWorkflowsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<WorkflowPurgeResult>(new TimeoutException("workflow store busy")));

        await host.Service.StartAsync(AbortToken);

        try
        {
            (await clock.WaitForTimerAsync(AbortToken)).Should().Be(_period);

            duties.Progress("host-a").Should().Contain(JobsFallbackBackgroundService.RetentionDuty);
            duties.Progress("host-a").Should().NotContain(JobsFallbackBackgroundService.WorkflowRetentionDuty);
            await host.Manager.Received(1).RunTimedOutTickers(Arg.Any<CancellationToken>());
        }
        finally
        {
            await host.Service.StopAsync(CancellationToken.None);
        }
    }

    private static FallbackHost _Host(
        string name,
        SharedDuties duties,
        TimeProvider clock,
        bool durable = true,
        JobsRetentionOptions? retention = null
    )
    {
        var manager = Substitute.For<IInternalJobManager>();
        manager
            .ReclaimStalledResources(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(default(JobReclaimCounts)));
        manager
            .RunTimedOutTickers(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Array.Empty<JobExecutionState>()));
        manager.GetActiveOwnerIdsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Array.Empty<string>()));
        manager
            .ReleaseDeadNodeResources(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(default(JobReclaimCounts)));

        var membership = Substitute.For<INodeMembership>();
        membership.ClusterName.Returns(CoordinationOptions.DefaultClusterName);
        membership
            .GetLivenessSnapshotAsync(Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IReadOnlyList<NodeLivenessSnapshot>>([]));

        var services = new ServiceCollection();
        services.AddSingleton(manager);
        var serviceProvider = services.BuildServiceProvider();
        var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: TimeProvider.System);
        var schedulerOptions = new SchedulerOptionsBuilder { FallbackIntervalChecker = _period };
        var handler = new JobsExecutionTaskHandler(
            serviceProvider,
            TimeProvider.System,
            Substitute.For<IJobsInstrumentation>(),
            manager,
            JobFunctionRegistryBuilder.Build([], [], []),
            new JobsExecutionCancellationRegistry(),
            schedulerOptions,
            NullLogger<JobsExecutionTaskHandler>.Instance,
            new JobsFunctionTagBound(JobFunctionRegistryBuilder.Build([], [], []))
        );

        var ownerIdentity = Substitute.For<IJobsOwnerIdentity>();
        ownerIdentity.MembershipLostToken.Returns(CancellationToken.None);

        var service = new JobsFallbackBackgroundService(
            manager,
            schedulerOptions,
            handler,
            taskScheduler,
            new JobFunctionConcurrencyGate(),
            JobFunctionRegistryBuilder.Build([], [], []),
            clock,
            ownerIdentity,
            TestActivationBarrier.Opened(),
            NullLogger<JobsFallbackBackgroundService>.Instance,
            durable ? membership : null,
            durable ? new JobsDeadOwnerReclaimer(manager, schedulerOptions) : null,
            durable ? Options.Create(new CoordinationOptions()) : null,
            wake: null,
            duties.For(name),
            retentionOptions: retention is null ? null : Options.Create(retention)
        );

        return new FallbackHost(service, manager, membership, taskScheduler, serviceProvider);
    }

    private sealed class FallbackHost(
        JobsFallbackBackgroundService service,
        IInternalJobManager manager,
        INodeMembership membership,
        JobsTaskScheduler taskScheduler,
        ServiceProvider serviceProvider
    ) : IAsyncDisposable
    {
        public JobsFallbackBackgroundService Service => service;

        public IInternalJobManager Manager => manager;

        public INodeMembership Membership => membership;

        public JobsTaskScheduler TaskScheduler => taskScheduler;

        public async ValueTask DisposeAsync()
        {
            service.Dispose();
            await taskScheduler.DisposeAsync().ConfigureAwait(false);
            await serviceProvider.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>One election state shared by several hosts: the named holder runs every duty, the rest skip.</summary>
    private sealed class SharedDuties
    {
        private readonly ConcurrentDictionary<(string Host, string Duty), byte> _declared = new();
        private readonly ConcurrentDictionary<(string Host, string Duty), byte> _progress = new();

        public required string Holder { get; init; }

        public IClusterDutyElection For(string host)
        {
            return new HostElection(this, host);
        }

        public IReadOnlyList<string> Declared(string host)
        {
            return
            [
                .. _declared
                    .Keys.Where(key => string.Equals(key.Host, host, StringComparison.Ordinal))
                    .Select(static key => key.Duty),
            ];
        }

        public IReadOnlyList<string> Progress(string host)
        {
            return
            [
                .. _progress
                    .Keys.Where(key => string.Equals(key.Host, host, StringComparison.Ordinal))
                    .Select(static key => key.Duty),
            ];
        }

        private sealed class HostElection(SharedDuties shared, string host) : IClusterDutyElection
        {
            public IClusterDuty Declare(string name, TimeSpan interval)
            {
                if (!shared._declared.TryAdd((host, name), 0))
                {
                    throw new InvalidOperationException($"{name} is already declared on {host}.");
                }

                return new Duty(shared, host, name);
            }
        }

        private sealed class Duty(SharedDuties shared, string host, string name) : IClusterDuty
        {
            public string Name => name;

            public bool ShouldRun()
            {
                return string.Equals(shared.Holder, host, StringComparison.Ordinal);
            }

            public void RecordProgress()
            {
                shared._progress.TryAdd((host, name), 0);
            }

            public void Dispose()
            {
                shared._declared.TryRemove((host, name), out _);
            }
        }
    }
}
