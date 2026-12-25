// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Workflows;

/// <summary>Runs the saga compensation, cancellation drain, dispatch grace, and operator repair conformance suite on the in-memory store.</summary>
public sealed class InMemoryCompensationConformanceTests : TestBase
{
    [Fact]
    public Task reverse_order_across_topologies_and_catch() =>
        _RunLiveAsync(JobsCompensationScenarios.ReverseOrderAcrossTopologiesAndCatchAsync);

    [Fact]
    public Task crash_points_around_arming_invocation_effect_and_round_publication()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 17, 12, 0, 0, TimeSpan.Zero));
        return _RunStoppedAsync(
            (services, ct) =>
                JobsCompensationScenarios.CrashPointsAroundArmingInvocationEffectAndRoundPublicationAsync(
                    services,
                    (_, _) =>
                    {
                        clock.Advance(TimeSpan.FromMinutes(10));
                        return Task.CompletedTask;
                    },
                    ct
                ),
            timeProvider: clock
        );
    }

    [Theory]
    [InlineData(ChainRootEndPath.DeadNode)]
    [InlineData(ChainRootEndPath.StalledLease)]
    public Task undo_attempt_lost_to_a_crash_is_charged_and_runs_again(ChainRootEndPath path) =>
        _RunWithDeadNodeAsync(
            (services, lapseLeaseAsync, ct) =>
                JobsCompensationScenarios.LostUndoAttemptIsChargedAndRunsAgainAsync(
                    services,
                    services,
                    lapseLeaseAsync,
                    path,
                    ct
                )
        );

    [Theory]
    [InlineData(ChainRootEndPath.DeadNode)]
    [InlineData(ChainRootEndPath.StalledLease)]
    public Task last_undo_attempt_lost_to_a_crash_fails_the_compensation(ChainRootEndPath path) =>
        _RunWithDeadNodeAsync(
            (services, lapseLeaseAsync, ct) =>
                JobsCompensationScenarios.LostLastUndoAttemptFailsTheCompensationAsync(
                    services,
                    services,
                    lapseLeaseAsync,
                    path,
                    ct
                )
        );

    [Fact]
    public Task undo_read_visibility_and_write_refusal() =>
        _RunLiveAsync(JobsCompensationScenarios.UndoReadVisibilityAndWriteRefusalAsync);

    [Fact]
    public Task cancellation_drain_wait_closing_and_grace_enforcement() =>
        _RunLiveAsync(
            JobsCompensationScenarios.CancellationDrainWaitClosingAndGraceEnforcementAsync,
            cancellationGrace: TimeSpan.FromSeconds(1),
            leaseDuration: TimeSpan.FromSeconds(30)
        );

    [Fact]
    public Task undo_failure_and_attempt_timeout() =>
        _RunLiveAsync(
            JobsCompensationScenarios.UndoFailureAndAttemptTimeoutAsync,
            leaseDuration: TimeSpan.FromSeconds(30)
        );

    [Fact]
    public Task dispatch_grace_fails_an_unclaimable_step_and_exempts_standalone_jobs() =>
        _RunLiveAsync(
            JobsCompensationScenarios.DispatchGraceAsync,
            dispatchGrace: TimeSpan.FromSeconds(1),
            leaseDuration: TimeSpan.FromSeconds(30)
        );

    [Fact]
    public Task operator_repair_resume_skip_resolve_concurrency_and_tenancy() =>
        _RunLiveAsync(
            JobsCompensationScenarios.OperatorRepairResumeSkipResolveConcurrencyAndTenancyAsync,
            enableTenancy: true
        );

    [Fact]
    public Task dynamic_registration_replay_conflict_and_stale_attempt_fencing() =>
        _RunStoppedAsync(JobsCompensationScenarios.DynamicRegistrationReplayConflictAndStaleAttemptFencingAsync);

    [Fact]
    public Task undo_immutability_deletion_and_purge_rules() =>
        _RunLiveAsync(JobsCompensationScenarios.UndoImmutabilityDeletionAndPurgeRulesAsync);

    // One process is the only node an in-memory store has, so it plays the dead node and the survivor. Its scheduler
    // waits for a manual start, so nothing but the scenario claims a row before that.
    private Task _RunWithDeadNodeAsync(
        Func<IServiceProvider, Func<Guid, CancellationToken, Task>, CancellationToken, Task> scenario
    )
    {
        var clock = new ShiftedSystemClock();
        return _RunLiveAsync(
            (services, ct) =>
                scenario(
                    services,
                    (_, _) =>
                    {
                        clock.Advance(TimeSpan.FromMinutes(10));
                        return Task.CompletedTask;
                    },
                    ct
                ),
            startMode: JobsStartMode.Manual,
            timeProvider: clock
        );
    }

    private async Task _RunLiveAsync(
        Func<IServiceProvider, CancellationToken, Task> scenario,
        TimeSpan? cancellationGrace = null,
        TimeSpan? dispatchGrace = null,
        TimeSpan? leaseDuration = null,
        bool enableTenancy = false,
        JobsStartMode startMode = JobsStartMode.Immediate,
        TimeProvider? timeProvider = null
    )
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                if (timeProvider is not null)
                {
                    services.AddSingleton(timeProvider);
                }

                services.AddJobStateObserver();
                if (enableTenancy)
                {
                    services.Configure<JobsTenancyOptions>(options =>
                    {
                        options.PropagateTenant = true;
                        options.RejectCrossTenantEnqueue = true;
                    });
                }

                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<CompensationTestModule>();
                    jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
                    if (cancellationGrace is { } cg)
                    {
                        jobs.SetWorkflowCancellationGrace(cg);
                    }

                    if (dispatchGrace is { } dg)
                    {
                        jobs.SetWorkflowDispatchGrace(dg);
                    }

                    jobs.ConfigureScheduler(scheduler =>
                    {
                        scheduler.StartMode = startMode;
                        scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(50);
                        scheduler.MaxConcurrency = Math.Max(Environment.ProcessorCount, 8);
                        if (leaseDuration is { } ld)
                        {
                            scheduler.LeaseDuration = ld;
                        }
                    });
                });
            })
            .Build();

        await host.StartAsync(AbortToken);
        try
        {
            await scenario(host.Services, AbortToken);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private async Task _RunStoppedAsync(
        Func<IServiceProvider, CancellationToken, Task> scenario,
        TimeSpan? leaseDuration = null,
        TimeProvider? timeProvider = null
    )
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                if (timeProvider is not null)
                {
                    services.AddSingleton(timeProvider);
                }

                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<CompensationTestModule>();
                    jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
                    jobs.SetWorkflowCancellationGrace(TimeSpan.FromSeconds(1));
                    if (leaseDuration is { } ld)
                    {
                        jobs.ConfigureScheduler(scheduler => scheduler.LeaseDuration = ld);
                    }

                    jobs.DisableBackgroundServices();
                });
            })
            .Build();

        await host.StartAsync(AbortToken);
        try
        {
            await scenario(host.Services, AbortToken);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    // Moves the time the store reads. Timers stay on real time, so the scheduler's own loops keep running.
    private sealed class ShiftedSystemClock : TimeProvider
    {
        private long _offsetTicks;

        public void Advance(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);

        public override DateTimeOffset GetUtcNow() =>
            System.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));
    }
}
