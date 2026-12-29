// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Provider-neutral relational conformance suite for saga compensation, cancellation drain/grace, dispatch grace,
/// operator repair, append-only events, undo immutability, workflow deletion/purge, and coordinated
/// <c>unit.Jobs</c> writes with static compensations.
/// Runs on PostgreSQL, SQL Server (RC), and SQL Server (RCSI).
/// </summary>
public abstract class JobsCompensationConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    protected TFixture Fixture => fixture;

    [Fact]
    public virtual async Task reverse_order_across_topologies_and_catch()
    {
        await using var host = await _StartLiveHostAsync("comp-topo", AbortToken);
        await JobsCompensationScenarios.ReverseOrderAcrossTopologiesAndCatchAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task crash_points_around_arming_invocation_effect_and_round_publication()
    {
        await using var host = await _StartStoppedHostAsync("comp-crash", AbortToken);
        await JobsCompensationScenarios.CrashPointsAroundArmingInvocationEffectAndRoundPublicationAsync(
            host.Services,
            _LapseLeaseAsync,
            AbortToken
        );
    }

    [Theory]
    [InlineData(ChainRootEndPath.DeadNode)]
    [InlineData(ChainRootEndPath.StalledLease)]
    public virtual Task undo_attempt_lost_to_a_crash_is_charged_and_runs_again(ChainRootEndPath path) =>
        _RunWithDeadNodeAsync(
            (deadNode, survivor) =>
                JobsCompensationScenarios.LostUndoAttemptIsChargedAndRunsAgainAsync(
                    deadNode,
                    survivor,
                    _LapseLeaseAsync,
                    path,
                    AbortToken
                )
        );

    [Theory]
    [InlineData(ChainRootEndPath.DeadNode)]
    [InlineData(ChainRootEndPath.StalledLease)]
    public virtual Task last_undo_attempt_lost_to_a_crash_fails_the_compensation(ChainRootEndPath path) =>
        _RunWithDeadNodeAsync(
            (deadNode, survivor) =>
                JobsCompensationScenarios.LostLastUndoAttemptFailsTheCompensationAsync(
                    deadNode,
                    survivor,
                    _LapseLeaseAsync,
                    path,
                    AbortToken
                )
        );

    [Fact]
    public virtual async Task undo_read_visibility_and_write_refusal()
    {
        await using var host = await _StartLiveHostAsync("comp-vis", AbortToken);
        await JobsCompensationScenarios.UndoReadVisibilityAndWriteRefusalAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task cancellation_drain_wait_closing_and_grace_enforcement()
    {
        await using var host = await _StartLiveHostAsync(
            "comp-cancel",
            AbortToken,
            cancellationGrace: TimeSpan.FromSeconds(1),
            leaseDuration: TimeSpan.FromSeconds(30)
        );
        await JobsCompensationScenarios.CancellationDrainWaitClosingAndGraceEnforcementAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task undo_failure_and_attempt_timeout()
    {
        await using var host = await _StartLiveHostAsync(
            "comp-timeout",
            AbortToken,
            leaseDuration: TimeSpan.FromSeconds(30)
        );
        await JobsCompensationScenarios.UndoFailureAndAttemptTimeoutAsync(host.Services, AbortToken);
    }

    // On its own host: the grace also ends a compatible step no worker claims in time, so a scenario that needs its
    // steps to run cannot share a grace this short.
    [Fact]
    public virtual async Task dispatch_grace_fails_an_unclaimable_step_and_exempts_standalone_jobs()
    {
        await using var host = await _StartLiveHostAsync(
            "comp-grace",
            AbortToken,
            dispatchGrace: TimeSpan.FromSeconds(1),
            leaseDuration: TimeSpan.FromSeconds(30)
        );
        await JobsCompensationScenarios.DispatchGraceAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task operator_repair_resume_skip_resolve_concurrency_and_tenancy()
    {
        await using var host = await _StartLiveHostAsync("comp-repair", AbortToken, enableTenancy: true);
        await JobsCompensationScenarios.OperatorRepairResumeSkipResolveConcurrencyAndTenancyAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task dynamic_registration_replay_conflict_and_stale_attempt_fencing()
    {
        await using var host = await _StartStoppedHostAsync("comp-fence", AbortToken);
        await JobsCompensationScenarios.DynamicRegistrationReplayConflictAndStaleAttemptFencingAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task undo_immutability_deletion_and_purge_rules()
    {
        await using var host = await _StartLiveHostAsync("comp-imm", AbortToken);
        await JobsCompensationScenarios.UndoImmutabilityDeletionAndPurgeRulesAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task coordinated_unit_of_work_enqueue_with_static_compensation_honors_commit_and_rollback()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("comp-uow", ct);
        var uowFactory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        // 1. Rolled-back transaction leaves neither workflow nor compensation descriptor behind.
        var rollbackCorrelation = Guid.NewGuid().ToString("N");
        var rolledBackWf = JobWorkflow
            .Named("uow-comp-rollback")
            .Start(new CompStepArgs(rollbackCorrelation, "s1", "ok"), new JobOptions { Retries = 0 });
        rolledBackWf.Root.CompensateWith(
            new CompUndoArgs(rollbackCorrelation, "u1"),
            new JobCompensationOptions { Retries = 0 }
        );

        Guid rolledBackId = default!;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await uowFactory.RunAsync(
                db,
                async (unit, _) =>
                {
                    rolledBackId = await unit.Jobs.EnqueueAsync(rolledBackWf.Build(), ct);
                    await unit.RollbackAsync();
                },
                ct
            );
        }

        (await scheduler.GetWorkflowAsync(rolledBackId, ct)).Should().BeNull();
        (await store.GetWorkflowCompensationsAsync(rolledBackId, false, 10, cancellationToken: ct)).Should().BeEmpty();

        // 2. Committed transaction persists workflow, Enqueued event, and static descriptor atomically.
        var commitCorrelation = Guid.NewGuid().ToString("N");
        var committedWf = JobWorkflow
            .Named("uow-comp-commit")
            .Start(new CompStepArgs(commitCorrelation, "s1", "ok"), new JobOptions { Retries = 0 });
        committedWf.Root.CompensateWith(
            new CompUndoArgs(commitCorrelation, "u1"),
            new JobCompensationOptions { Retries = 0 }
        );

        Guid committedId = default!;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await uowFactory.RunAsync(
                db,
                async (unit, _) =>
                {
                    committedId = await unit.Jobs.EnqueueAsync(committedWf.Build(), ct);
                },
                ct
            );
        }

        (await scheduler.GetWorkflowAsync(committedId, ct)).Should().NotBeNull();
        var comps = await store.GetWorkflowCompensationsAsync(committedId, false, 10, cancellationToken: ct);
        comps.Should().ContainSingle().Which.IsStatic.Should().BeTrue();
        var events = await scheduler.GetWorkflowEventsAsync(committedId, null, 10, ct);
        events.Should().ContainSingle(e => e.Kind == JobWorkflowEventKind.Enqueued);
    }

    private async Task _LapseLeaseAsync(Guid jobId, CancellationToken ct)
    {
        _ = await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"LeaseExpiresAt\" = {fixture.UtcNowOffsetSqlExpression(-60)}, "
                + $"\"EligibleAt\" = CASE WHEN \"EligibleAt\" IS NOT NULL THEN {fixture.UtcNowOffsetSqlExpression(-60)} ELSE NULL END "
                + "WHERE \"Id\" = @id;",
            ct,
            ("@id", jobId)
        );
    }

    // The dead node only claims through its store, so it never runs or renews anything. The survivor schedules nothing
    // until the scenario starts its scheduler.
    private async Task _RunWithDeadNodeAsync(Func<IServiceProvider, IServiceProvider, Task> scenario)
    {
        await using var deadNode = await _StartStoppedHostAsync("comp-dead", AbortToken);
        await using var survivor = await fixture.StartHostAsync(
            "comp-survivor",
            resetDatabase: false,
            createSchema: false,
            configureJobs: jobs =>
            {
                jobs.AddModule<CompensationTestModule>();
                jobs.ConfigureScheduler(scheduler =>
                {
                    scheduler.StartMode = JobsStartMode.Manual;
                    scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100);
                });
            },
            runBackgroundServices: true,
            cancellationToken: AbortToken
        );

        await scenario(deadNode.Services, survivor.Services);
    }

    private Task<StartedJobsHost> _StartLiveHostAsync(
        string nodePrefix,
        CancellationToken ct,
        TimeSpan? cancellationGrace = null,
        TimeSpan? dispatchGrace = null,
        TimeSpan? leaseDuration = null,
        bool enableTenancy = false
    ) =>
        fixture.StartHostAsync(
            nodePrefix,
            configureServices: services =>
            {
                services.AddJobStateObserver();
                if (enableTenancy)
                {
                    services.Configure<JobsTenancyOptions>(options =>
                    {
                        options.PropagateTenant = true;
                        options.RejectCrossTenantEnqueue = true;
                    });
                }
            },
            configureJobs: jobs =>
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
                    scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100);
                    scheduler.MaxConcurrency = Math.Max(Environment.ProcessorCount, 8);
                    if (leaseDuration is { } ld)
                    {
                        scheduler.LeaseDuration = ld;
                    }
                });
            },
            runBackgroundServices: true,
            cancellationToken: ct
        );

    private Task<StartedJobsHost> _StartStoppedHostAsync(
        string nodePrefix,
        CancellationToken ct,
        TimeSpan? leaseDuration = null
    ) =>
        fixture.StartHostAsync(
            nodePrefix,
            configureJobs: jobs =>
            {
                jobs.AddModule<CompensationTestModule>();
                jobs.SetWorkflowCancellationGrace(TimeSpan.FromSeconds(1));
                if (leaseDuration is { } ld)
                {
                    jobs.ConfigureScheduler(scheduler => scheduler.LeaseDuration = ld);
                }
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );
}
