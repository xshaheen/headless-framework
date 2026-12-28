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
    protected TFixture Fixture => fixture;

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
    public virtual async Task held_reply_of_an_unarmed_wait_is_judged_by_its_arrival()
    {
        await using var host = await _StartStoppedHostAsync("sig-held", AbortToken);
        await JobsSignalScenarios.HeldReplyOfAnUnarmedWaitIsJudgedByItsArrivalAsync(host.Services, AbortToken);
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
                jobs.SetSignalEarlyReplyLifetime(JobsSignalScenarios.EarlyReplyLifetime);
                jobs.SetSignalTombstoneRetention(TimeSpan.FromMilliseconds(1500));
                jobs.ConfigureScheduler(scheduler => scheduler.MaxUnmatchedSignalReplies = 3);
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
        (await host.Persistence.GetTimeJobByIdAsync(afterId, ct))!.ScheduledAt.Should().NotBeNull();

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
    public virtual async Task rehearsed_block_delivers_its_signal_once()
    {
        // given an armed wait on a host that rehearses, as an application does in Test
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "sig-rehearsed",
            // The test projects turn the rehearsal off for the whole process.
            configureServices: static services =>
                services.Configure<UnitOfWorkRehearsalOptions>(options => options.Enabled = true),
            configureJobs: static jobs => jobs.AddModule<SignalTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );
        var corr = Guid.NewGuid().ToString("N");
        var occurrence = $"rehearsed-{corr}";
        var receipt = new PaymentReceipt("rehearsed-tx", 100m);
        var builder = JobWorkflow.Named("rehearsed-wait").Start(new SignalStepArgs(corr, "start"));
        builder
            .Root.Named("start")
            .WaitFor(JobsSignalScenarios.PaymentKeyV1, occurrence, TimeSpan.FromMinutes(10))
            .Named("wait");
        var workflowId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);
        var root = (await host.Persistence.AcquireImmediateTimeJobsAsync([workflowId], ct)).Single();
        await JobsSignalScenarios.SettleSucceededAsync(
            host.Persistence,
            root,
            host.Services.GetRequiredService<TimeProvider>(),
            ct
        );
        var contexts = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using var db = await contexts.CreateDbContextAsync(ct);
        List<JobSignalOutcome> outcomes = [];

        // when
        await host
            .Services.GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                db,
                async (unit, innerCt) =>
                    outcomes.Add(
                        await unit.Jobs.SignalAsync(JobsSignalScenarios.PaymentKeyV1, occurrence, receipt, innerCt)
                    ),
                cancellationToken: ct
            );

        // then each pass found the wait still armed, so the first pass left no delivery behind
        outcomes.Should().Equal(JobSignalOutcome.Delivered, JobSignalOutcome.Delivered);

        // and the wait took the signal, so sending it again finds it delivered
        var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(host.Persistence, workflowId, ct);
        steps
            .Single(step => string.Equals(step.StepName, "wait", StringComparison.Ordinal))
            .Status.Should()
            .Be(JobStatus.Succeeded);
        (await host.Scheduler.SignalAsync(JobsSignalScenarios.PaymentKeyV1, occurrence, receipt, ct))
            .Should()
            .Be(JobSignalOutcome.AlreadyDelivered);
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
        var now = nowOffset;

        // 1. Subtree lease walk MUST stop at a wait child: claiming a due parent must NEVER pre-lease the wait or its child.
        var corr = Guid.NewGuid().ToString("N");
        var occ = $"walk-stop-{corr}";
        var builder = JobWorkflow.Named("walk-stop").Start(new SignalStepArgs(corr, "start"), now.AddSeconds(-5));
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
        //    armed wait at the exact same due time AND an unarmed wait (ScheduledAt == null) are NOT.
        var unarmedWaitId = waitAfterParentClaim.Id;
        var unarmedCandidate = (await host.Persistence.GetTimeJobByIdAsync(unarmedWaitId, ct))!;
        (await host.Persistence.QueueTimeJobsAsync([unarmedCandidate], ct).ToArrayAsync(ct)).Should().BeEmpty();
        (await host.Persistence.AcquireImmediateTimeJobsAsync([unarmedWaitId], ct)).Should().BeEmpty();

        var farFuture = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);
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
                        ScheduledAt = farFuture,
                        WaitArmedAt = nowOffset,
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
                        ScheduledAt = farFuture,
                    }
                );
            await db.SaveChangesAsync(ct);
        }

        // Stamp ScheduledAt to db_now + 1s right before each claim path instead of sharing one 900ms window across
        // seeding and all three paths (which expires under heavy DB load). Because JobsDueSlack is 1s, db_now + 1s sits
        // inside the ordinary-job slack window while staying strictly in the future for zero-slack waits; only if a
        // single DB call stalls past 900ms and genuinely crosses the 1s boundary do we reset and re-stamp.
        var nativeDirectClaimed = await _RunWithinOneSecondWindowAsync(
            [controlJobId, futureWaitId],
            async () =>
            {
                var controlCandidate = (await host.Persistence.GetTimeJobByIdAsync(controlJobId, ct))!;
                var futureWaitCandidate = (await host.Persistence.GetTimeJobByIdAsync(futureWaitId, ct))!;
                return await host
                    .Persistence.QueueTimeJobsAsync([controlCandidate, futureWaitCandidate], ct)
                    .ToArrayAsync(ct);
            },
            claimed => claimed.Any(x => x.Id == futureWaitId),
            ct
        );
        nativeDirectClaimed.Select(static x => x.Id).Should().Equal(controlJobId);

        // Immediate acquisition must NOT claim futureWaitId within the 1s ordinary-job slack window.
        var immediateClaimed = await _RunWithinOneSecondWindowAsync(
            [futureWaitId],
            () => host.Persistence.AcquireImmediateTimeJobsAsync([futureWaitId], ct),
            static claimed => claimed.Length > 0,
            ct
        );
        immediateClaimed.Should().BeEmpty();

        // Portable EF CAS claim strategy must NOT claim futureWaitId within the 1s ordinary-job slack window.
        var casStrategy = new EfCoreCasJobsClaimStrategy<JobsDbContext, TimeJobEntity, CronJobEntity>(
            host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>(),
            host.Services.GetRequiredService<TimeProvider>(),
            host.Services.GetRequiredService<IGuidGenerator>(),
            new HarnessFixedOwnerIdentity("sig-ef-cas"),
            host.Services.GetRequiredService<SchedulerOptionsBuilder>()
        );
        var casClaimed = await _RunWithinOneSecondWindowAsync(
            [futureWaitId],
            async () =>
            {
                var futureWaitCandidate = (await host.Persistence.GetTimeJobByIdAsync(futureWaitId, ct))!;
                return await casStrategy.ClaimTimeJobsAsync([futureWaitCandidate], ct).ToArrayAsync(ct);
            },
            static claimed => claimed.Length > 0,
            ct
        );
        casClaimed.Should().BeEmpty();
    }

    private async Task<TimeJobEntity[]> _RunWithinOneSecondWindowAsync(
        Guid[] jobIds,
        Func<Task<TimeJobEntity[]>> claimAsync,
        Func<TimeJobEntity[], bool> waitWasClaimed,
        CancellationToken ct
    )
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            // wall-clock: measures real elapsed time against the database's fixed 1-second JobsDueSlack window.
            var started = TimeProvider.System.GetTimestamp();
            foreach (var jobId in jobIds)
            {
                await fixture.ExecuteSqlAsync(
                    $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = 'Idle', \"LeaseState\" = 0, \"LeaseHolder\" = NULL, \"LeaseExpiresAt\" = NULL, \"ScheduledAt\" = {fixture.UtcNowOffsetSqlExpression(1)} WHERE \"Id\" = @id;",
                    ct,
                    ("@id", jobId)
                );
            }

            var claimed = await claimAsync();
            // wall-clock: matches the real-time start stamp above to detect when DB latency crossed the 1s boundary.
            var elapsed = TimeProvider.System.GetElapsedTime(started);

            if (!waitWasClaimed(claimed) || elapsed < TimeSpan.FromMilliseconds(900))
            {
                return claimed;
            }
        }

        return await claimAsync();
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
        var pastDue = pastDueOffset;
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
                        ScheduledAt = pastDue,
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
                        ScheduledAt = pastDue,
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
                        ScheduledAt = pastDue,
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

    [Fact]
    public virtual async Task database_clock_governs_wait_deadline_despite_skewed_worker_clock()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("sig-skew", ct);
        var timeProvider = host.Services.GetRequiredService<TimeProvider>();

        async Task<(
            DateTimeOffset WaitArmedAt,
            DateTimeOffset ScheduledAt,
            DateTimeOffset DbNow
        )> armWithSkewedWorkerAsync(TimeSpan workerSkew)
        {
            var corr = Guid.NewGuid().ToString("N");
            var occ = $"skew-{corr}";
            var builder = JobWorkflow.Named("sig-skew-test").Start(new SignalStepArgs(corr, "start"));
            builder
                .Root.Named("start")
                .WaitFor(JobsSignalScenarios.PaymentKeyV1, occ, TimeSpan.FromSeconds(30))
                .Named("wait");
            var wfId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);

            var claimedRoot = (await host.Persistence.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
            var dbBefore = timeProvider.GetUtcNow();
            var state = new JobExecutionState
            {
                JobId = claimedRoot.Id,
                WorkflowId = claimedRoot.WorkflowId,
                FunctionName = claimedRoot.Function,
                Type = JobType.TimeJob,
                ClaimOwner = claimedRoot.Lease.Holder,
                ClaimGeneration = claimedRoot.Lease.Generation,
                HasDirectWaitChild = claimedRoot.HasDirectWaitChild,
            };
            // Deliberately supply a skewed worker ExecutedAt (-60s behind or +60s ahead).
            state
                .SetProperty(static x => x.Status, JobStatus.Succeeded)
                .SetProperty(static x => x.ExecutedAt, dbBefore.Add(workerSkew))
                .SetProperty(static x => x.ElapsedMilliseconds, 1L);

            (await host.Persistence.UpdateTimeJobAsync(state, ct)).Should().Be(1);

            var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(host.Persistence, wfId, ct);
            var wait = steps.Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal));
            wait.Status.Should()
                .Be(JobStatus.Idle, "a 30s wait must not expire immediately under a -60s skewed worker");
            return (wait.WaitArmedAt!.Value, wait.ScheduledAt!.Value, dbBefore);
        }

        // Behind worker (-60s): 30s wait must NOT expire immediately and must arm near database clock.
        var (behindArmedAt, behindScheduledAt, behindDbNow) = await armWithSkewedWorkerAsync(TimeSpan.FromSeconds(-60));
        behindArmedAt.Should().BeCloseTo(behindDbNow, TimeSpan.FromSeconds(15));
        behindScheduledAt.Should().Be(behindArmedAt.AddSeconds(30));

        // Ahead worker (+60s): 30s wait must NOT stretch to 90s; it must arm near database clock.
        var (aheadArmedAt, aheadScheduledAt, aheadDbNow) = await armWithSkewedWorkerAsync(TimeSpan.FromSeconds(60));
        aheadArmedAt.Should().BeCloseTo(aheadDbNow, TimeSpan.FromSeconds(15));
        aheadScheduledAt.Should().Be(aheadArmedAt.AddSeconds(30));
    }

    [Fact]
    public virtual async Task max_width_unicode_signal_keys_succeed_for_enqueue_and_unmatched_send()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "sig-maxwidth",
            configureServices: static services =>
                services.Configure<JobsTenancyOptions>(options => options.PropagateTenant = true),
            configureJobs: static jobs => jobs.AddModule<SignalTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        // 200-char tenantId + 200-char signalName + 200-char occurrence = 1,204 UTF-16 bytes (> SQL Server 900-byte clustered PK limit).
        var maxTenant = new string('t', JobsTenancyOptions.TenantIdMaxLength);
        var maxSignal = new string('s', JobContract.NameMaxLength);
        var maxOccUnmatched = "u" + new string('o', JobContract.NameMaxLength - 1);
        var maxOccEnqueue = "e" + new string('o', JobContract.NameMaxLength - 1);
        var key = new JobSignalKey<PaymentReceipt>(maxSignal, "v1");

        var currentTenant = host.Services.GetRequiredService<ICurrentTenant>();
        using (currentTenant.Change(maxTenant))
        {
            (await host.Scheduler.SignalAsync(key, maxOccUnmatched, new PaymentReceipt("mw-1", 1m), ct))
                .Should()
                .Be(JobSignalOutcome.Stored);

            var builder = JobWorkflow.Named("max-width").Start(new SignalStepArgs("mw", "start"));
            builder.Root.Named("start").WaitFor(key, maxOccEnqueue, TimeSpan.FromMinutes(5)).Named("wait");
            var wfId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);
            wfId.Should().NotBe(Guid.Empty);
        }
    }

    [Fact]
    public virtual async Task early_reply_attach_preserves_max_length_expected_version()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("sig-maxver", ct);

        var maxVersion = "v" + new string('1', JobContract.VersionMaxLength - 1);
        var key = new JobSignalKey<PaymentReceipt>(JobsSignalScenarios.PaymentKeyV1.Name, maxVersion);
        var occ = $"max-ver-{Guid.NewGuid():N}";
        var receipt = new PaymentReceipt("max-ver-payload", 42m);

        // Send an unmatched early reply carrying the 100-char contract version before the workflow is enqueued.
        (await host.Scheduler.SignalAsync(key, occ, receipt, ct)).Should().Be(JobSignalOutcome.Stored);

        var builder = JobWorkflow.Named("max-version-attach").Start(new SignalStepArgs("mv", "start"));
        builder
            .Root.Named("start")
            .WaitFor(key, occ, TimeSpan.FromMinutes(5))
            .Named("wait")
            .Then(new SignalStepArgs("mv", "after"))
            .Named("after");
        var wfId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);

        // The stored ExpectedVersion must not be truncated, and an idempotent resend while Reserved must return Stored.
        await using (
            var db = await host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(ct)
        )
        {
            var storedKey = await db.Set<JobSignalKeyEntity>()
                .AsNoTracking()
                .SingleAsync(x => x.SignalName == key.Name && x.Occurrence == occ, ct);
            storedKey.ExpectedVersion.Should().Be(maxVersion);
        }

        (await host.Scheduler.SignalAsync(key, occ, receipt, ct)).Should().Be(JobSignalOutcome.Stored);

        // Settling the parent must match PayloadVersion == ExpectedVersion and consume the held reply.
        var claimedRoot = (await host.Persistence.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
        await JobsSignalScenarios.SettleSucceededAsync(
            host.Persistence,
            claimedRoot,
            host.Services.GetRequiredService<TimeProvider>(),
            ct
        );

        var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(host.Persistence, wfId, ct);
        steps
            .Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal))
            .Status.Should()
            .Be(JobStatus.Succeeded);
    }

    [Fact]
    public virtual async Task claiming_due_wait_leaves_descendant_leases_untouched()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("sig-due-claim", ct);
        var corr = Guid.NewGuid().ToString("N");
        var occ = $"due-claim-{corr}";

        var builder = JobWorkflow.Named("due-wait-claim").Start(new SignalStepArgs(corr, "start"));
        var waitNode = builder
            .Root.Named("start")
            .WaitFor(JobsSignalScenarios.PaymentKeyV1, occ, TimeSpan.FromMilliseconds(500))
            .Named("wait");
        waitNode.Then(new SignalStepArgs(corr, "on-success")).Named("on-success");
        waitNode.Catch(new SignalStepArgs(corr, "on-timeout")).Named("on-timeout");
        var wfId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);

        var claimedRoot = (await host.Persistence.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
        await JobsSignalScenarios.SettleSucceededAsync(
            host.Persistence,
            claimedRoot,
            host.Services.GetRequiredService<TimeProvider>(),
            ct
        );

        var stepsBefore = await JobsSignalScenarios.LoadWorkflowStepsAsync(host.Persistence, wfId, ct);
        var waitRow = stepsBefore.Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal));
        waitRow.Status.Should().Be(JobStatus.Idle);

        var claimed = await Eventually.UntilAsync(
            async probeCt => await host.Persistence.QueueTimeJobsAsync([waitRow], probeCt).ToArrayAsync(probeCt),
            static rows => rows.Length > 0,
            timeout: TimeSpan.FromSeconds(5),
            interval: TimeSpan.FromMilliseconds(25),
            cancellationToken: ct
        );
        claimed.Select(static x => x.Id).Should().Equal(waitRow.Id);
        claimed[0].Children.Should().BeEmpty();

        var stepsAfter = await JobsSignalScenarios.LoadWorkflowStepsAsync(host.Persistence, wfId, ct);
        var onSuccess = stepsAfter.Single(s => string.Equals(s.StepName, "on-success", StringComparison.Ordinal));
        var onTimeout = stepsAfter.Single(s => string.Equals(s.StepName, "on-timeout", StringComparison.Ordinal));
        onSuccess.Lease.Holder.Should().BeNull("claiming a due wait must not pre-lease OnSuccess descendants");
        onSuccess.Lease.Generation.Should().Be(0);
        onTimeout.Lease.Holder.Should().BeNull("claiming a due wait must not pre-lease Catch descendants");
        onTimeout.Lease.Generation.Should().Be(0);
    }

    [Fact]
    public virtual async Task two_enlisted_sends_in_one_unit_and_owned_redelivery_vs_delete_and_backward_clock_tombstone()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "sig-locks",
            configureJobs: static jobs =>
            {
                jobs.AddModule<SignalTestModule>();
                jobs.SetSignalTombstoneRetention(TimeSpan.FromDays(10));
                jobs.ConfigureScheduler(scheduler => scheduler.MaxUnmatchedSignalReplies = 20);
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var corr = Guid.NewGuid().ToString("N");
        var occ1 = $"uow-lock-1-{corr}";
        var occ2 = $"uow-lock-2-{corr}";
        var receipt = new PaymentReceipt("lock-ok", 5m);

        // 1. Two enlisted sends in one UoW (occ1, occ2 in the same bucket) racing a concurrent send to occ2 must not deadlock.
        var send1Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unitTask = fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, _, _, innerCt) =>
            {
                (await unitOfWork.Jobs.SignalAsync(JobsSignalScenarios.PaymentKeyV1, occ1, receipt, innerCt))
                    .Should()
                    .Be(JobSignalOutcome.Stored);
                send1Done.TrySetResult();
                // real-wait: yields briefly so the competing sender races the held bucket lock before Send 2 runs.
                await Task.Delay(TimeSpan.FromMilliseconds(40), innerCt);
                (await unitOfWork.Jobs.SignalAsync(JobsSignalScenarios.PaymentKeyV1, occ2, receipt, innerCt))
                    .Should()
                    .Be(JobSignalOutcome.Stored);
            },
            ct
        );

        await send1Done.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var competingOutcome = await host.Scheduler.SignalAsync(JobsSignalScenarios.PaymentKeyV1, occ2, receipt, ct);
        await unitTask;
        competingOutcome.Should().Be(JobSignalOutcome.Stored);

        // 2. Owned redelivery vs workflow deletion + physical JobValues removal + backward clock tombstone retention.
        var delOcc = $"del-race-{corr}";
        var delBuilder = JobWorkflow.Named("sig-del-race").Start(new SignalStepArgs(corr, "start"));
        delBuilder
            .Root.Named("start")
            .WaitFor(JobsSignalScenarios.PaymentKeyV1, delOcc, TimeSpan.FromMinutes(5))
            .Named("wait")
            .Then(new SignalStepArgs(corr, "after"))
            .Named("after");
        var delWfId = await host.Scheduler.EnqueueAsync(delBuilder.Build(), ct);

        var claimedRoot = (await host.Persistence.AcquireImmediateTimeJobsAsync([delWfId], ct)).Single();
        await JobsSignalScenarios.SettleSucceededAsync(
            host.Persistence,
            claimedRoot,
            host.Services.GetRequiredService<TimeProvider>(),
            ct
        );
        (await host.Scheduler.SignalAsync(JobsSignalScenarios.PaymentKeyV1, delOcc, receipt, ct))
            .Should()
            .Be(JobSignalOutcome.Delivered);

        var delSteps = await JobsSignalScenarios.LoadWorkflowStepsAsync(host.Persistence, delWfId, ct);
        var delWaitId = delSteps.Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal)).Id;
        var delAfterId = delSteps.Single(s => string.Equals(s.StepName, "after", StringComparison.Ordinal)).Id;
        var claimedAfter = (await host.Persistence.AcquireImmediateTimeJobsAsync([delAfterId], ct)).Single();
        await JobsSignalScenarios.SettleSucceededAsync(
            host.Persistence,
            claimedAfter,
            host.Services.GetRequiredService<TimeProvider>(),
            ct
        );

        // Finalize workflow instance and set ClosedAt 2 hours ahead to verify max(ClosedAt, WorkflowDeletedAt) + retention.
        var futureClosedAt = host.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddHours(2);
        await using (
            var db = await host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(ct)
        )
        {
            await db.Set<JobWorkflowInstanceEntity>()
                .Where(x => x.Id == delWfId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, JobWorkflowStatus.Succeeded), ct);
            await db.Set<JobSignalKeyEntity>()
                .Where(x => x.OwnerJobId == delWaitId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ClosedAt, futureClosedAt), ct);

            // Confirm signal payload row physically exists in JobValues before deletion.
            (
                await db.Set<JobValueEntity>()
                    .CountAsync(x => x.OwnerId == delWaitId && x.ValueKind == JobValueKind.Signal, ct)
            )
                .Should()
                .Be(1);
        }

        // Race workflow deletion against concurrent owned redeliveries.
        var manager = host.Services.GetRequiredService<ITimeJobManager<TimeJobEntity>>();
        var deleteTask = manager.DeleteAsync(delWfId, ct);
        var redeliveryTasks = Enumerable
            .Range(0, 4)
            .Select(_ => host.Scheduler.SignalAsync(JobsSignalScenarios.PaymentKeyV1, delOcc, receipt, ct))
            .ToArray();

        var deleteResult = await deleteTask;
        deleteResult.IsSucceeded.Should().BeTrue();
        var redeliveries = await Task.WhenAll(redeliveryTasks);
        redeliveries.Should().OnlyContain(o => o == JobSignalOutcome.AlreadyDelivered);

        // Verify physical JobValues deletion AND TombstoneExpiresAt >= futureClosedAt + 10 days (backward clock safety).
        await using (
            var db = await host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(ct)
        )
        {
            (
                await db.Set<JobValueEntity>()
                    .CountAsync(x => x.OwnerId == delWaitId && x.ValueKind == JobValueKind.Signal, ct)
            )
                .Should()
                .Be(0, "workflow deletion must physically delete signal payload rows from JobValues");

            var tombstone = await db.Set<JobSignalKeyEntity>()
                .AsNoTracking()
                .SingleAsync(x => x.SignalName == JobsSignalScenarios.PaymentKeyV1.Name && x.Occurrence == delOcc, ct);
            tombstone.OwnerJobId.Should().BeNull();
            tombstone.TombstoneExpiresAt.Should().BeOnOrAfter(futureClosedAt.AddDays(10).AddSeconds(-1));
        }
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
            configureJobs: static jobs => jobs.AddModule<SignalTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );
}
