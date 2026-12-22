// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.MultiTenancy;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Provider-neutral relational conformance suite for durable workflow waits and typed external signals:
/// all <see cref="JobsSignalScenarios"/> plus relational <c>unit.Jobs</c> commit/rollback/savepoint collision
/// isolation, ordinal collation case-sensitivity, zero-slack wait claim gates across native SQL / portable EF CAS /
/// immediate acquisition, subtree lease walk stopping at waits, and <c>RunOnly</c> admission of waits.
/// Runs on PostgreSQL, SQL Server (RC), and SQL Server (RCSI).
/// </summary>
public abstract class JobsSignalConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual async Task outcomes_redelivery_and_post_delete_tombstone()
    {
        await using var host = await _StartLiveHostAsync("sig-outcomes", AbortToken);
        await JobsSignalScenarios.OutcomesRedeliveryAndPostDeleteTombstoneAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task signal_timing_matrix_live()
    {
        await using var host = await _StartLiveHostAsync("sig-timing", AbortToken);
        await JobsSignalScenarios.SignalTimingMatrixLiveAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task signal_after_due_time_before_sweep_times_out_in_place_and_after_closing_returns_closed()
    {
        await using var host = await _StartStoppedHostAsync("sig-overdue", AbortToken);
        await JobsSignalScenarios.SignalAfterDueTimeBeforeSweepTimesOutInPlaceAndAfterClosingReturnsClosedAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task concurrent_races_signal_vs_timeout_cancel_and_early_reply_vs_enqueue()
    {
        await using var host = await _StartLiveHostAsync("sig-races", AbortToken);
        await JobsSignalScenarios.ConcurrentRacesSignalVsTimeoutCancelAndEarlyReplyVsEnqueueAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task crash_recovery_stranded_wait_and_version_mismatch_discard()
    {
        await using var host = await _StartStoppedHostAsync("sig-recovery", AbortToken);
        await JobsSignalScenarios.CrashRecoveryStrandedWaitAndVersionMismatchDiscardAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task graph_topologies_two_waits_leaf_pruned_failed_parent_and_fan_out_join_catch()
    {
        await using var host = await _StartLiveHostAsync("sig-topo", AbortToken);
        await JobsSignalScenarios.GraphTopologiesTwoWaitsLeafPrunedFailedParentAndFanOutJoinCatchAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task tenancy_system_targeting_missing_tenant_and_strict_cross_tenant()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "sig-tenant",
            configureServices: static services =>
            {
                services.AddJobStateObserver();
                services.Configure<JobsTenancyOptions>(options =>
                {
                    options.PropagateTenant = true;
                    options.RejectCrossTenantEnqueue = true;
                });
            },
            configureJobs: static jobs =>
            {
                jobs.AddModule<SignalTestModule>();
                jobs.ConfigureScheduler(scheduler =>
                {
                    scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100);
                    scheduler.MaxConcurrency = Math.Max(Environment.ProcessorCount, 8);
                });
            },
            runBackgroundServices: true,
            cancellationToken: ct
        );

        await JobsSignalScenarios.TenancySystemTargetingMissingTenantAndStrictCrossTenantAsync(host.Services, ct);
    }

    [Fact]
    public virtual async Task held_reply_outlives_early_reply_lifetime_cap_and_bounded_sweep()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "sig-ttl",
            configureJobs: static jobs =>
            {
                jobs.AddModule<SignalTestModule>();
                jobs.SetSignalEarlyReplyLifetime(TimeSpan.FromMilliseconds(1500));
                jobs.SetSignalTombstoneRetention(TimeSpan.FromMilliseconds(1500));
                jobs.ConfigureScheduler(scheduler =>
                {
                    scheduler.MaxUnmatchedSignalReplies = 3;
                    scheduler.LeaseDuration = TimeSpan.FromSeconds(1);
                });
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );

        await JobsSignalScenarios.HeldReplyOutlivesEarlyReplyLifetimeCapAndBoundedSweepAsync(host.Services, ct);
    }

    [Fact]
    public virtual async Task dashboard_wait_metadata_and_unmatched_replies_list()
    {
        await using var host = await _StartStoppedHostAsync("sig-dash", AbortToken);
        await JobsSignalScenarios.DashboardWaitMetadataAndUnmatchedRepliesListAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task unit_of_work_signal_commit_rollback_and_key_collision_leaves_transaction_usable()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "sig-uow",
            configureServices: static services =>
            {
                services.AddJobStateObserver();
                services.Configure<JobsTenancyOptions>(options =>
                {
                    options.PropagateTenant = true;
                    options.RejectCrossTenantEnqueue = true;
                });
            },
            configureJobs: static jobs =>
            {
                jobs.AddModule<SignalTestModule>();
                jobs.ConfigureScheduler(scheduler => scheduler.MaxUnmatchedSignalReplies = 2);
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var corr = Guid.NewGuid().ToString("N");
        var occ = $"uow-{corr}";
        var receipt = new PaymentReceipt("uow-tx", 100m);
        await fixture.CreateProbeTableAsync(ct);

        // Enqueue and arm a wait inside tenant-a.
        Guid wfId;
        var currentTenant = host.Services.GetRequiredService<ICurrentTenant>();
        using (currentTenant.Change("tenant-a"))
        {
            var builder = JobWorkflow.Named("uow-wait").Start(new SignalStepArgs(corr, "start"));
            builder
                .Root.Named("start")
                .WaitFor(JobsSignalScenarios.PaymentKeyV1, occ, TimeSpan.FromMinutes(10))
                .Named("wait")
                .Then(new SignalStepArgs(corr, "after"))
                .Named("after");
            wfId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);
        }

        // Settle root so wait is armed.
        var claimedRoot = (await host.Persistence.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
        await JobsSignalScenarios.SettleSucceededAsync(
            host.Persistence,
            claimedRoot,
            host.Services.GetRequiredService<TimeProvider>(),
            ct
        );

        var stepsBefore = await JobsSignalScenarios.LoadWorkflowStepsAsync(host.Persistence, wfId, ct);
        var waitId = stepsBefore.Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal)).Id;
        var afterId = stepsBefore.Single(s => string.Equals(s.StepName, "after", StringComparison.Ordinal)).Id;

        // 1. Rollback: unit.Jobs.SignalAsync rolls back cleanly with business probe write; wait stays Armed.
        var sentinel = new InvalidOperationException("rollback-signal");
        var rollbackAct = () =>
            fixture.RunCoordinatedTransactionAsync(
                host.Services,
                async (scopeServices, unitOfWork, connection, transaction, innerCt) =>
                {
                    var scopeTenant = scopeServices.GetRequiredService<ICurrentTenant>();
                    using (scopeTenant.Change("tenant-a"))
                    {
                        await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, innerCt);
                        var outcome = await unitOfWork.Jobs.SignalAsync(
                            JobsSignalScenarios.PaymentKeyV1,
                            occ,
                            receipt,
                            innerCt
                        );
                        outcome.Should().Be(JobSignalOutcome.Delivered);
                        throw sentinel;
                    }
                },
                ct
            );
        (await rollbackAct.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(sentinel);
        (await fixture.CountProbeRowsAsync(ct)).Should().Be(0);
        (await host.Persistence.GetTimeJobByIdAsync(waitId, ct))!.Status.Should().Be(JobStatus.Idle);

        // 2. Commit: unit.Jobs.SignalAsync resolves ambient tenant-a and commits atomically with business probe write.
        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (scopeServices, unitOfWork, connection, transaction, innerCt) =>
            {
                var scopeTenant = scopeServices.GetRequiredService<ICurrentTenant>();
                using (scopeTenant.Change("tenant-a"))
                {
                    await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, innerCt);
                    var outcome = await unitOfWork.Jobs.SignalAsync(
                        JobsSignalScenarios.PaymentKeyV1,
                        occ,
                        receipt,
                        innerCt
                    );
                    outcome.Should().Be(JobSignalOutcome.Delivered);
                }
            },
            ct
        );

        (await fixture.CountProbeRowsAsync(ct)).Should().Be(1);
        (await host.Persistence.GetTimeJobByIdAsync(waitId, ct))!.Status.Should().Be(JobStatus.Succeeded);
        (await host.Persistence.GetTimeJobByIdAsync(afterId, ct))!.ExecutionTime.Should().NotBeNull();

        // 3. Key collision inside unit.Jobs.EnqueueAsync MUST roll back only its savepoint so the caller's
        //    PostgreSQL / SQL Server transaction remains usable for subsequent writes and commits cleanly!
        var collidingWf = JobWorkflow.Named("uow-collide").Start(new SignalStepArgs(corr, "start"));
        collidingWf.Root.Named("start").WaitFor(JobsSignalScenarios.PaymentKeyV1, occ, TimeSpan.FromMinutes(10));
        var builtColliding = collidingWf.Build();

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (scopeServices, unitOfWork, connection, transaction, innerCt) =>
            {
                var scopeTenant = scopeServices.GetRequiredService<ICurrentTenant>();
                using (scopeTenant.Change("tenant-a"))
                {
                    var collide = () => unitOfWork.Jobs.EnqueueAsync(builtColliding, innerCt);
                    await collide.Should().ThrowAsync<InvalidOperationException>();

                    // Caller transaction MUST still be usable after the key collision!
                    await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, innerCt);
                }
            },
            ct
        );
        (await fixture.CountProbeRowsAsync(ct)).Should().Be(2);

        // 4. Unmatched-reply cap rejection inside unit.Jobs.SignalAsync also leaves the caller transaction usable!
        await host.Scheduler.SignalAsync(
            JobsSignalScenarios.PaymentKeyV1,
            $"cap-a-{corr}",
            new PaymentReceipt("a", 1m),
            ct
        );
        await host.Scheduler.SignalAsync(
            JobsSignalScenarios.PaymentKeyV1,
            $"cap-b-{corr}",
            new PaymentReceipt("b", 2m),
            ct
        );

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, connection, transaction, innerCt) =>
            {
                var overflow = () =>
                    unitOfWork.Jobs.SignalAsync(
                        JobsSignalScenarios.PaymentKeyV1,
                        $"cap-c-{corr}",
                        new PaymentReceipt("c", 3m),
                        innerCt
                    );
                await overflow.Should().ThrowAsync<InvalidOperationException>();

                await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, innerCt);
            },
            ct
        );
        (await fixture.CountProbeRowsAsync(ct)).Should().Be(3);
    }

    [Fact]
    public virtual async Task ordinal_collation_distinguishes_occurrence_case()
    {
        var ct = AbortToken;
        await using var host = await _StartLiveHostAsync("sig-ordinal", ct);
        var corr = Guid.NewGuid().ToString("N");
        var probe = SignalTestModule.RegisterRun(corr);

        var upperOcc = $"Order-{corr}";
        var lowerOcc = $"order-{corr}";
        var upperReceipt = new PaymentReceipt("UPPER", 10m);
        var lowerReceipt = new PaymentReceipt("lower", 20m);

        var b1 = JobWorkflow.Named("ordinal-upper").Start(new SignalStepArgs(corr, "start-u"));
        b1.Root.Named("start")
            .WaitFor(JobsSignalScenarios.PaymentKeyV1, upperOcc, TimeSpan.FromMinutes(10))
            .Named("wait")
            .Then(new SignalStepArgs(corr, "read-payment"));

        var b2 = JobWorkflow.Named("ordinal-lower").Start(new SignalStepArgs(corr, "start-l"));
        b2.Root.Named("start")
            .WaitFor(JobsSignalScenarios.PaymentKeyV1, lowerOcc, TimeSpan.FromMinutes(10))
            .Named("wait")
            .Then(new SignalStepArgs(corr, "read-payment"));

        var wf1 = await host.Scheduler.EnqueueAsync(b1.Build(), ct);
        var wf2 = await host.Scheduler.EnqueueAsync(b2.Build(), ct);

        await Eventually.UntilAsync(
            async probeCt =>
            {
                var s1 = await JobsSignalScenarios.LoadWorkflowStepsAsync(host.Persistence, wf1, probeCt);
                var s2 = await JobsSignalScenarios.LoadWorkflowStepsAsync(host.Persistence, wf2, probeCt);
                return s1.Any(x => x.WaitArmedAt is not null) && s2.Any(x => x.WaitArmedAt is not null);
            },
            ready => ready,
            timeout: TimeSpan.FromSeconds(15),
            interval: TimeSpan.FromMilliseconds(30),
            cancellationToken: ct
        );

        // Signaling upperOcc must deliver ONLY to wf1; wf2 stays Running until lowerOcc is signaled.
        (await host.Scheduler.SignalAsync(JobsSignalScenarios.PaymentKeyV1, upperOcc, upperReceipt, ct))
            .Should()
            .Be(JobSignalOutcome.Delivered);
        (
            await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                host.Scheduler,
                wf1,
                TimeSpan.FromSeconds(15),
                ct
            )
        )
            .Status.Should()
            .Be(JobWorkflowStatus.Succeeded);

        (await host.Scheduler.GetWorkflowAsync(wf2, ct))!.Status.Should().Be(JobWorkflowStatus.Running);

        (await host.Scheduler.SignalAsync(JobsSignalScenarios.PaymentKeyV1, lowerOcc, lowerReceipt, ct))
            .Should()
            .Be(JobSignalOutcome.Delivered);
        (
            await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                host.Scheduler,
                wf2,
                TimeSpan.FromSeconds(15),
                ct
            )
        )
            .Status.Should()
            .Be(JobWorkflowStatus.Succeeded);

        probe.PaymentReceipts.Should().BeEquivalentTo([upperReceipt, lowerReceipt]);
    }

    [Fact]
    public virtual async Task zero_slack_and_subtree_lease_walk_stop_at_wait_across_all_claim_paths()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("sig-gates", ct);
        var nowOffset = host.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var now = nowOffset.UtcDateTime;

        // 1. Subtree lease walk MUST stop at a wait child: claiming a due parent must NEVER pre-lease the wait or its child.
        var corr = Guid.NewGuid().ToString("N");
        var occ = $"walk-stop-{corr}";
        var builder = JobWorkflow
            .Named("walk-stop")
            .Start(new SignalStepArgs(corr, "start"), new DateTimeOffset(now.AddSeconds(-5), TimeSpan.Zero));
        builder
            .Root.Named("start")
            .WaitFor(JobsSignalScenarios.PaymentKeyV1, occ, TimeSpan.FromMinutes(10))
            .Named("wait")
            .Then(new SignalStepArgs(corr, "after"))
            .Named("after");
        var wfId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);

        var claimed = await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
        claimed.Select(x => x.Id).Should().Contain(wfId);

        var stepsAfterClaim = await JobsSignalScenarios.LoadWorkflowStepsAsync(host.Persistence, wfId, ct);
        var waitAfterParentClaim = stepsAfterClaim.Single(s =>
            string.Equals(s.StepName, "wait", StringComparison.Ordinal)
        );
        var afterAfterParentClaim = stepsAfterClaim.Single(s =>
            string.Equals(s.StepName, "after", StringComparison.Ordinal)
        );
        waitAfterParentClaim.Lease.Holder.Should().BeNull("subtree lease walk must stop at a wait");
        afterAfterParentClaim.Lease.Holder.Should().BeNull("subtree lease walk must not cross a wait");

        // 2. Zero-slack wait claim gate across native SQL QueueTimeJobsAsync, portable EF CAS, and immediate
        //    acquisition: an ordinary control job due ~900ms ahead (inside JobsDueSlack = 1s) IS claimed, while an
        //    armed wait at the exact same due time AND an unarmed wait (ExecutionTime == null) are NOT.
        var unarmedWaitId = waitAfterParentClaim.Id;
        var unarmedCandidate = (await host.Persistence.GetTimeJobByIdAsync(unarmedWaitId, ct))!;
        (await host.Persistence.QueueTimeJobsAsync([unarmedCandidate], ct).ToArrayAsync(ct)).Should().BeEmpty();
        (await host.Persistence.AcquireImmediateTimeJobsAsync([unarmedWaitId], ct)).Should().BeEmpty();

        var freshNowOffset = host.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var futureDue = freshNowOffset.UtcDateTime.AddMilliseconds(900);
        var futureWaitId = Guid.NewGuid();
        var controlJobId = Guid.NewGuid();
        await using (
            var db = await host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(ct)
        )
        {
            db.Set<TimeJobEntity>()
                .AddRange(
                    new TimeJobEntity
                    {
                        Id = futureWaitId,
                        Function = JobContract.WorkflowWaitFunction,
                        Status = JobStatus.Idle,
                        ExecutionTime = futureDue,
                        WaitArmedAt = freshNowOffset,
                        SignalName = JobsSignalScenarios.PaymentKeyV1.Name,
                        SignalVersion = JobsSignalScenarios.PaymentKeyV1.Version,
                        SignalOccurrence = $"zero-slack-{corr}",
                        WaitTimeoutTicks = TimeSpan.FromMinutes(1).Ticks,
                    },
                    new TimeJobEntity
                    {
                        Id = controlJobId,
                        Function = SignalTestModule.FunctionName,
                        Status = JobStatus.Idle,
                        ExecutionTime = futureDue,
                    }
                );
            await db.SaveChangesAsync(ct);
        }

        var futureWaitCandidate = (await host.Persistence.GetTimeJobByIdAsync(futureWaitId, ct))!;
        var controlCandidate = (await host.Persistence.GetTimeJobByIdAsync(controlJobId, ct))!;

        // Native SQL QueueTimeJobsAsync (with 1s slack for ordinary jobs) claims controlJobId and refuses futureWaitId.
        var nativeDirectClaimed = await host
            .Persistence.QueueTimeJobsAsync([controlCandidate, futureWaitCandidate], ct)
            .ToArrayAsync(ct);
        nativeDirectClaimed.Select(static x => x.Id).Should().Equal(controlJobId);

        // Immediate acquisition must NOT claim futureWaitId.
        var immediateClaimed = await host.Persistence.AcquireImmediateTimeJobsAsync([futureWaitId], ct);
        immediateClaimed.Should().BeEmpty();

        // Portable EF CAS claim strategy must NOT claim futureWaitId.
        var casStrategy = new EfCoreCasJobsClaimStrategy<JobsDbContext, TimeJobEntity, CronJobEntity>(
            host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>(),
            host.Services.GetRequiredService<TimeProvider>(),
            host.Services.GetRequiredService<IGuidGenerator>(),
            new HarnessFixedOwnerIdentity("sig-ef-cas"),
            host.Services.GetRequiredService<SchedulerOptionsBuilder>()
        );
        var casClaimed = await casStrategy.ClaimTimeJobsAsync([futureWaitCandidate], ct).ToArrayAsync(ct);
        casClaimed.Should().BeEmpty();
    }

    [Fact]
    public virtual async Task run_only_filter_still_claims_workflow_wait_function()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "sig-run-only",
            configureJobs: static jobs =>
            {
                jobs.AddModule<SignalTestModule>();
                jobs.RunOnly(SignalTestModule.FunctionName);
                jobs.ConfigureScheduler(scheduler =>
                    scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100)
                );
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var pastDueOffset = host.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddSeconds(-5);
        var pastDue = pastDueOffset.UtcDateTime;
        var waitId1 = Guid.NewGuid();
        var waitId2 = Guid.NewGuid();
        var waitId3 = Guid.NewGuid();
        await using (
            var db = await host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(ct)
        )
        {
            db.Set<TimeJobEntity>()
                .AddRange(
                    new TimeJobEntity
                    {
                        Id = waitId1,
                        Function = JobContract.WorkflowWaitFunction,
                        Status = JobStatus.Idle,
                        ExecutionTime = pastDue,
                        WaitArmedAt = pastDueOffset.AddMinutes(-1),
                        SignalName = JobsSignalScenarios.PaymentKeyV1.Name,
                        SignalVersion = JobsSignalScenarios.PaymentKeyV1.Version,
                        SignalOccurrence = $"run-only-1-{Guid.NewGuid():N}",
                        WaitTimeoutTicks = TimeSpan.FromMinutes(1).Ticks,
                    },
                    new TimeJobEntity
                    {
                        Id = waitId2,
                        Function = JobContract.WorkflowWaitFunction,
                        Status = JobStatus.Idle,
                        ExecutionTime = pastDue,
                        WaitArmedAt = pastDueOffset.AddMinutes(-1),
                        SignalName = JobsSignalScenarios.PaymentKeyV1.Name,
                        SignalVersion = JobsSignalScenarios.PaymentKeyV1.Version,
                        SignalOccurrence = $"run-only-2-{Guid.NewGuid():N}",
                        WaitTimeoutTicks = TimeSpan.FromMinutes(1).Ticks,
                    },
                    new TimeJobEntity
                    {
                        Id = waitId3,
                        Function = JobContract.WorkflowWaitFunction,
                        Status = JobStatus.Idle,
                        ExecutionTime = pastDue,
                        WaitArmedAt = pastDueOffset.AddMinutes(-1),
                        SignalName = JobsSignalScenarios.PaymentKeyV1.Name,
                        SignalVersion = JobsSignalScenarios.PaymentKeyV1.Version,
                        SignalOccurrence = $"run-only-3-{Guid.NewGuid():N}",
                        WaitTimeoutTicks = TimeSpan.FromMinutes(1).Ticks,
                    }
                );
            await db.SaveChangesAsync(ct);
        }

        // Verify RunOnly admits WorkflowWaitFunction across direct QueueTimeJobsAsync, AcquireImmediateTimeJobsAsync,
        // and fallback QueueTimedOutTimeJobsAsync.
        var wait2Candidate = (await host.Persistence.GetTimeJobByIdAsync(waitId2, ct))!;
        (await host.Persistence.QueueTimeJobsAsync([wait2Candidate], ct).ToArrayAsync(ct))
            .Select(static x => x.Id)
            .Should()
            .Equal(waitId2);
        (await host.Persistence.AcquireImmediateTimeJobsAsync([waitId3], ct))
            .Select(static x => x.Id)
            .Should()
            .Equal(waitId3);
        var claimed = await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
        claimed.Select(x => x.Id).Should().Contain(waitId1);
    }

    private Task<StartedJobsHost> _StartLiveHostAsync(string nodeId, CancellationToken ct) =>
        fixture.StartHostAsync(
            nodeId,
            configureServices: static services => services.AddJobStateObserver(),
            configureJobs: static jobs =>
            {
                jobs.AddModule<SignalTestModule>();
                jobs.ConfigureScheduler(scheduler =>
                {
                    scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100);
                    scheduler.MaxConcurrency = Math.Max(Environment.ProcessorCount, 8);
                });
            },
            runBackgroundServices: true,
            cancellationToken: ct
        );

    private Task<StartedJobsHost> _StartStoppedHostAsync(string nodeId, CancellationToken ct) =>
        fixture.StartHostAsync(
            nodeId,
            configureJobs: static jobs =>
            {
                jobs.AddModule<SignalTestModule>();
                jobs.ConfigureScheduler(scheduler => scheduler.LeaseDuration = TimeSpan.FromSeconds(1));
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );
}
