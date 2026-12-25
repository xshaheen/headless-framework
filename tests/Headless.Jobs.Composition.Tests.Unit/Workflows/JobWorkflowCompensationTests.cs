// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Headless.Coordination;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Sql.Sqlite;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Tests.Workflows;

/// <summary>
/// Unit tests for compensation builder validation, <see cref="JobWorkflowCompensationPlanner"/> ordering and
/// invariant detection, <c>headless.jobs.workflow.completions</c> metrics for <c>compensated</c> and <c>resolved</c>,
/// and full SQLite EF Core query translation coverage across all compensation, cancellation, dispatch-grace, repair,
/// event, and purge store operations.
/// </summary>
public sealed class JobWorkflowCompensationTests : TestBase
{
    private static readonly JobSignalKey<string> _SignalKey = new("tests.builder.sig", "v1");

    [Fact]
    public void builder_should_reject_compensate_with_on_wait_duplicate_static_undo_and_invalid_options()
    {
        // Wait node cannot declare CompensateWith.
        var waitBuilder = JobWorkflow.Named("invalid-wait-comp").Start(new CompStepArgs("c", "s1", "ok"));
        var waitNode = waitBuilder.Root.WaitFor(_SignalKey, "occ-1", TimeSpan.FromMinutes(5));
        var actWait = () => waitNode.CompensateWith(new CompUndoArgs("c", "u"));
        actWait.Should().Throw<InvalidOperationException>();

        // Duplicate CompensateWith on the same node is rejected.
        var dupBuilder = JobWorkflow.Named("dup-static-comp").Start(new CompStepArgs("c", "s1", "ok"));
        dupBuilder.Root.CompensateWith(new CompUndoArgs("c", "u1"));
        var actDup = () => dupBuilder.Root.CompensateWith(new CompUndoArgs("c", "u2"));
        actDup.Should().Throw<InvalidOperationException>();

        // Invalid options (negative Retries, negative RetryDelays, zero AttemptTimeout, invalid OperationKey).
        var badRetries = () =>
            JobWorkflow
                .Named("bad-retries")
                .Start(new CompStepArgs("c", "s1", "ok"))
                .Root.CompensateWith(new CompUndoArgs("c", "u"), new JobCompensationOptions { Retries = -1 });
        badRetries.Should().Throw<ArgumentOutOfRangeException>();

        var badInterval = () =>
            JobWorkflow
                .Named("bad-interval")
                .Start(new CompStepArgs("c", "s1", "ok"))
                .Root.CompensateWith(
                    new CompUndoArgs("c", "u"),
                    new JobCompensationOptions { RetryDelays = [TimeSpan.FromSeconds(-5)] }
                );
        badInterval.Should().Throw<ArgumentOutOfRangeException>();

        var badTimeout = () =>
            JobWorkflow
                .Named("bad-timeout")
                .Start(new CompStepArgs("c", "s1", "ok"))
                .Root.CompensateWith(
                    new CompUndoArgs("c", "u"),
                    new JobCompensationOptions { AttemptTimeout = TimeSpan.Zero }
                );
        badTimeout.Should().Throw<ArgumentOutOfRangeException>();

        var badOpKey = () =>
            JobWorkflow
                .Named("bad-op")
                .Start(new CompStepArgs("c", "s1", "ok"))
                .Root.CompensateWith(new CompUndoArgs("c", "u"), new JobCompensationOptions { OperationKey = "   " });
        badOpKey.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void planner_should_order_rounds_in_reverse_dag_order_and_descending_ordinal_per_step()
    {
        var rootId = Guid.NewGuid();
        var branch1Id = Guid.NewGuid();
        var branch2Id = Guid.NewGuid();
        var joinId = Guid.NewGuid();

        WorkflowMemberProjection[] members =
        [
            new() { Id = rootId, Status = JobStatus.Succeeded },
            new()
            {
                Id = branch1Id,
                ParentId = rootId,
                JoinId = joinId,
                Status = JobStatus.Succeeded,
            },
            new()
            {
                Id = branch2Id,
                ParentId = rootId,
                JoinId = joinId,
                Status = JobStatus.Succeeded,
            },
            new()
            {
                Id = joinId,
                JoinPolicy = JoinPolicy.AllSucceeded,
                Status = JobStatus.Failed,
            },
        ];

        JobCompensationDescriptorEntity[] descriptors =
        [
            _Desc(rootId, ordinal: 1, armed: true, JobCompensationDescriptorState.Pending),
            _Desc(branch1Id, ordinal: 1, armed: true, JobCompensationDescriptorState.Pending),
            _Desc(branch1Id, ordinal: 2, armed: true, JobCompensationDescriptorState.Pending),
            _Desc(branch2Id, ordinal: 1, armed: true, JobCompensationDescriptorState.Pending),
            _Desc(joinId, ordinal: 1, armed: false, JobCompensationDescriptorState.Pending), // unarmed: excluded
        ];

        // Round 1: branch1 ordinal 2 (highest ordinal on branch1) + branch2 ordinal 1 (in parallel).
        var round1 = JobWorkflowCompensationPlanner.PlanNextRound(members, descriptors);
        round1.HasInvariantViolation.Should().BeFalse();
        round1.ReadyDescriptors.Should().HaveCount(2);
        round1
            .ReadyDescriptors.Select(d => (d.StepId, d.Ordinal))
            .Should()
            .BeEquivalentTo([(branch1Id, 2), (branch2Id, 1)]);

        // Mark round 1 completed -> Round 2 picks branch1 ordinal 1 (must finish before root).
        foreach (var d in round1.ReadyDescriptors)
        {
            d.State = JobCompensationDescriptorState.Completed;
        }

        var round2 = JobWorkflowCompensationPlanner.PlanNextRound(members, descriptors);
        round2.HasInvariantViolation.Should().BeFalse();
        round2.ReadyDescriptors.Should().ContainSingle();
        round2.ReadyDescriptors[0].StepId.Should().Be(branch1Id);
        round2.ReadyDescriptors[0].Ordinal.Should().Be(1);

        // Mark branch1 ordinal 1 completed -> Round 3 picks root ordinal 1.
        round2.ReadyDescriptors[0].State = JobCompensationDescriptorState.Completed;
        var round3 = JobWorkflowCompensationPlanner.PlanNextRound(members, descriptors);
        round3.HasInvariantViolation.Should().BeFalse();
        round3.ReadyDescriptors.Should().ContainSingle();
        round3.ReadyDescriptors[0].StepId.Should().Be(rootId);

        // Mark root completed -> done (empty ready set, no invariant violation).
        round3.ReadyDescriptors[0].State = JobCompensationDescriptorState.Completed;
        var done = JobWorkflowCompensationPlanner.PlanNextRound(members, descriptors);
        done.HasInvariantViolation.Should().BeFalse();
        done.ReadyDescriptors.Should().BeEmpty();
    }

    [Fact]
    public void planner_should_detect_cycle_as_invariant_violation()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        WorkflowMemberProjection[] cyclic =
        [
            new()
            {
                Id = a,
                ParentId = b,
                Status = JobStatus.Failed,
            },
            new()
            {
                Id = b,
                ParentId = a,
                Status = JobStatus.Failed,
            },
        ];
        JobCompensationDescriptorEntity[] descriptors =
        [
            _Desc(a, 1, armed: true, JobCompensationDescriptorState.Pending),
            _Desc(b, 1, armed: true, JobCompensationDescriptorState.Pending),
        ];

        var plan = JobWorkflowCompensationPlanner.PlanNextRound(cyclic, descriptors);
        plan.HasInvariantViolation.Should().BeTrue();
        plan.InvariantDiagnostic.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task workflow_completions_metric_should_record_compensated_and_resolved_statuses()
    {
        var recorded = new ConcurrentQueue<(string Outcome, string? RootFunction)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (string.Equals(instrument.Name, "headless.jobs.workflow.completions", StringComparison.Ordinal))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(
            (_, _, tags, _) =>
            {
                string? outcome = null;
                string? rootFn = null;
                foreach (var tag in tags)
                {
                    if (string.Equals(tag.Key, JobsMetrics.TagWorkflowOutcome, StringComparison.Ordinal))
                    {
                        outcome = tag.Value?.ToString();
                    }
                    else if (string.Equals(tag.Key, JobsMetrics.TagFunction, StringComparison.Ordinal))
                    {
                        rootFn = tag.Value?.ToString();
                    }
                }

                if (outcome is not null)
                {
                    recorded.Enqueue((outcome, rootFn));
                }
            }
        );
        listener.Start();

        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<CompensationTestModule>();
                    jobs.ConfigureScheduler(s => s.FallbackIntervalChecker = TimeSpan.FromMilliseconds(50));
                });
            })
            .Build();
        await host.StartAsync(AbortToken);
        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();

            // 1. Compensated workflow
            var c1 = Guid.NewGuid().ToString("N");
            _ = CompensationTestModule.RegisterRun(c1);
            var b1 = JobWorkflow
                .Named("metric-comp")
                .Start(new CompStepArgs(c1, "s1", "ok"), new JobOptions { Retries = 0 });
            b1.Root.CompensateWith(new CompUndoArgs(c1, "u1"), new JobCompensationOptions { Retries = 0 })
                .Then(new CompStepArgs(c1, "s2", "fail"), new JobOptions { Retries = 0 });
            var wf1 = await scheduler.EnqueueAsync(b1.Build(), AbortToken);
            (
                await Eventually.UntilAsync(
                    ct => scheduler.GetWorkflowAsync(wf1, ct),
                    r => r?.Status == JobWorkflowStatus.Compensated,
                    timeout: TimeSpan.FromSeconds(15),
                    interval: TimeSpan.FromMilliseconds(25),
                    cancellationToken: AbortToken
                )
            )
                .Should()
                .NotBeNull();

            // 2. Resolved workflow
            var c2 = Guid.NewGuid().ToString("N");
            var probe2 = CompensationTestModule.RegisterRun(c2);
            probe2.AlwaysFailUndo.Add("u-fail");
            var b2 = JobWorkflow
                .Named("metric-res")
                .Start(new CompStepArgs(c2, "s1", "ok"), new JobOptions { Retries = 0 });
            b2.Root.CompensateWith(new CompUndoArgs(c2, "u-fail"), new JobCompensationOptions { Retries = 0 })
                .Then(new CompStepArgs(c2, "s2", "fail"), new JobOptions { Retries = 0 });
            var wf2 = await scheduler.EnqueueAsync(b2.Build(), AbortToken);
            var halted = await Eventually.UntilAsync(
                ct => scheduler.GetWorkflowAsync(wf2, ct),
                r => r?.Status == JobWorkflowStatus.CompensationFailed,
                timeout: TimeSpan.FromSeconds(15),
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: AbortToken
            );
            (
                await scheduler.ResolveWorkflowAsync(
                    wf2,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = halted!.Revision,
                        Actor = "ops",
                        Reason = "metric test",
                    },
                    AbortToken
                )
            )
                .Should()
                .BeTrue();

            recorded.Select(r => r.Outcome).Should().Contain("compensated");
            recorded.Select(r => r.Outcome).Should().Contain("resolved");
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task sqlite_ef_core_provider_should_translate_all_compensation_dispatch_grace_repair_and_purge_queries()
    {
        // wall-clock: aligns FakeTimeProvider with SQLite's built-in 'now' clock for portable claim translation.
        var time = new FakeTimeProvider(TimeProvider.System.GetUtcNow());
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(time);
                services.AddSingleton(Substitute.For<INodeMembership>());
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<CompensationTestModule>();
                    jobs.DisableBackgroundServices();
                    jobs.SetWorkflowDispatchGrace(TimeSpan.FromMinutes(10));
                    jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
                    jobs.UseEntityFramework(ef =>
                        ef.UsePortableClaims(SqliteDialect.Instance)
                            .UseJobsDbContext<JobsDbContext>(db =>
                                db.UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
                            )
                    );
                });
                services.AddSingleton<IJobsOwnerIdentity>(new _FixedOwnerIdentity("sqlite-node"));
            })
            .Build();

        await using (
            var db = await host
                .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
                .CreateDbContextAsync(AbortToken)
        )
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
        }

        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var scheduler = host.Services.GetRequiredService<IJobScheduler>();

        // 1. Enqueue with static compensation -> arm -> register dynamic -> fail -> CompleteWorkflow -> publish undo.
        var correlation = Guid.NewGuid().ToString("N");
        var builder = JobWorkflow
            .Named("sqlite-comp")
            .Start(new CompStepArgs(correlation, "s1", "ok"), new JobOptions { Retries = 0 });
        builder
            .Root.Named("s1")
            .CompensateWith(new CompUndoArgs(correlation, "u-static"), new JobCompensationOptions { Retries = 0 });

        var wfId = await scheduler.EnqueueAsync(builder.Build(), AbortToken);
        var step = (await store.AcquireImmediateTimeJobsAsync([wfId], AbortToken)).Single();
        var stepLease = JobsLeaseTables.TimeJob(step.Id, step.Lease.Generation);

        (await store.ArmStaticCompensationAsync(stepLease, step.Id, AbortToken))
            .Should()
            .Be(JobCompensationArmOutcome.Armed);

        var dynReg = await store.RegisterWorkflowCompensationAsync(
            JobsCompensationScenarios.MakeRegistrationRequest(
                wfId,
                step,
                new CompUndoArgs(correlation, "u-dyn"),
                "sqlite-op"
            ),
            AbortToken
        );
        dynReg.Outcome.Should().Be(JobCompensationRegistrationOutcome.Registered);

        // RenewRunningAsync translates both cancellation grace & attempt timeout cutoffs on SQLite.
        (await store.RenewTimeJobLeaseAsync(stepLease, step.Lease.Holder!, cancellationToken: AbortToken))
            .Should()
            .Be(JobLeaseRenewalResult.Active);

        // Fail forward step -> CompleteWorkflow enters Compensating and publishes dynamic undo (ordinal 2).
        var failStep = new JobExecutionState
        {
            JobId = step.Id,
            FunctionName = step.Function,
            ClaimOwner = step.Lease.Holder!,
            ClaimGeneration = step.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, JobStatus.Failed);
        (await store.UpdateTimeJobAsync(failStep, AbortToken)).Should().Be(1);

        await store.ReleaseWorkflowCompletionAsync(wfId, AbortToken);
        var peeked1 = await store.GetEarliestTimeJobsAsync(AbortToken);
        var compCandidate1 = peeked1.Jobs.Single(x =>
            x.WorkflowId == wfId && JobContract.IsWorkflowCompletionFunction(x.Function)
        );
        var compClaim = (
            await store.QueueTimeJobsAsync([compCandidate1], AbortToken).ToArrayAsync(AbortToken)
        ).Single();
        await store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(compClaim.Id, compClaim.Lease.Generation),
            wfId,
            AbortToken
        );

        // Fail undo -> CompleteWorkflow transitions to CompensationFailed.
        var comps = await store.GetWorkflowCompensationsAsync(wfId, false, 10, cancellationToken: AbortToken);
        var undoId = comps.Single(c => c.UndoJobId is not null).UndoJobId!.Value;
        var undoClaim = (await store.AcquireImmediateTimeJobsAsync([undoId], AbortToken)).Single();
        var failUndo = new JobExecutionState
        {
            JobId = undoClaim.Id,
            FunctionName = undoClaim.Function,
            ClaimOwner = undoClaim.Lease.Holder!,
            ClaimGeneration = undoClaim.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, JobStatus.Failed);
        (await store.UpdateTimeJobAsync(failUndo, AbortToken)).Should().Be(1);

        await store.ReleaseWorkflowCompletionAsync(wfId, AbortToken);
        var peeked2 = await store.GetEarliestTimeJobsAsync(AbortToken);
        var compCandidate2 = peeked2.Jobs.Single(x =>
            x.WorkflowId == wfId && JobContract.IsWorkflowCompletionFunction(x.Function)
        );
        compClaim = (await store.QueueTimeJobsAsync([compCandidate2], AbortToken).ToArrayAsync(AbortToken)).Single();
        await store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(compClaim.Id, compClaim.Lease.Generation),
            wfId,
            AbortToken
        );

        // Query workflows, events, and execute ResolveWorkflowAsync on SQLite.
        var halted = await scheduler.GetWorkflowAsync(wfId, AbortToken);
        halted!.Status.Should().Be(JobWorkflowStatus.CompensationFailed);

        var startCursor = await store.GetChangeStartCursorAsync(AbortToken);
        var listPage = await store.GetWorkflowsAsync(
            JobWorkflowStatus.CompensationFailed,
            limit: 10,
            afterCreatedAt: null,
            afterId: null,
            AbortToken
        );
        listPage.Should().Contain(w => w.Id == wfId);

        (
            await scheduler.ResolveWorkflowAsync(
                wfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = halted.Revision,
                    Actor = "sqlite-ops",
                    Reason = "ok",
                },
                AbortToken
            )
        )
            .Should()
            .BeTrue();

        var changePage = await store.ReadChangesAsync(startCursor, pageSize: 50, TimeSpan.FromSeconds(5), AbortToken);
        changePage.Changes.Should().Contain(c => c.Kind == JobChangeKind.Workflow && c.Id == wfId);

        var events = await scheduler.GetWorkflowEventsAsync(wfId, null, 20, AbortToken);
        events!.Should().Contain(e => e.Kind == JobWorkflowEventKind.WorkflowResolved);

        // Dispatch-grace sweep translates cleanly on SQLite.
        (await store.SweepExpiredWorkflowDispatchGraceAsync(TimeSpan.FromMinutes(10), 10, AbortToken))
            .FailedCount.Should()
            .Be(0);

        // Advance FakeTimeProvider past retention and verify bounded workflow purge deletes the Resolved workflow.
        time.Advance(TimeSpan.FromDays(40));
        var purged = await store.PurgeExpiredWorkflowsAsync(maxBatchSize: 10, AbortToken);
        purged.PurgedCount.Should().Be(1);
        (await scheduler.GetWorkflowAsync(wfId, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task sqlite_clamps_initial_undo_lease_grant_handles_max_cap_and_avoids_loading_request_blobs()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        var sqlCommands = new List<string>();
        var interceptor = new _SqlCaptureInterceptor(sqlCommands);

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Substitute.For<INodeMembership>())
            .AddHeadlessJobs(jobs =>
            {
                jobs.UseEntityFramework(ef =>
                    ef.UsePortableClaims(SqliteDialect.Instance)
                        .UseJobsDbContext<JobsDbContext>(options =>
                            options.UseSqlite(connection).AddInterceptors(interceptor)
                        )
                );
                jobs.AddModule<CompensationTestModule>();
                jobs.DisableBackgroundServices();
                jobs.ConfigureScheduler(s =>
                {
                    s.LeaseDuration = TimeSpan.FromMinutes(5);
                    s.DefaultCompensationAttemptTimeout = TimeSpan.FromSeconds(1);
                });
            })
            .AddSingleton<IJobsOwnerIdentity>(new _FixedOwnerIdentity("sqlite-clamp-node"))
            .BuildServiceProvider();

        await using (
            var db = await services
                .GetRequiredService<IDbContextFactory<JobsDbContext>>()
                .CreateDbContextAsync(AbortToken)
        )
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
        }

        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var correlation = Guid.NewGuid().ToString("N");

        // 1. SQLite initial undo lease grant is clamped to AttemptTimeout (1s) even with a 5-min LeaseDuration before any renewal.
        var wfBuilder = JobWorkflow
            .Named("sqlite-undo-clamp")
            .Start(new CompStepArgs(correlation, "s1", "ok"), new JobOptions { Retries = 0 });
        wfBuilder
            .Root.Named("s1")
            .CompensateWith(
                new CompUndoArgs(correlation, "u-short"),
                new JobCompensationOptions { Retries = 0, AttemptTimeout = TimeSpan.FromSeconds(1) }
            );
        var wfId = await scheduler.EnqueueAsync(wfBuilder.Build(), AbortToken);

        var step = (await store.AcquireImmediateTimeJobsAsync([wfId], AbortToken)).Single();
        (
            await store.ArmStaticCompensationAsync(
                JobsLeaseTables.TimeJob(step.Id, step.Lease.Generation),
                wfId,
                AbortToken
            )
        )
            .Should()
            .Be(JobCompensationArmOutcome.Armed);

        // Register a dynamic undo and verify Request column is not selected while checking limits/replay.
        sqlCommands.Clear();
        var reg = await store.RegisterWorkflowCompensationAsync(
            JobsCompensationScenarios.MakeRegistrationRequest(
                wfId,
                step,
                new CompUndoArgs(correlation, "u-dyn"),
                "op-clamp"
            ),
            AbortToken
        );
        reg.Outcome.Should().Be(JobCompensationRegistrationOutcome.Registered);
        sqlCommands
            .Where(static s =>
                s.Contains("JobCompensationDescriptors", StringComparison.OrdinalIgnoreCase)
                && s.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            )
            .Should()
            .AllSatisfy(sql =>
                sql.Should().NotContain("\"Request\"", "limit and replay checks must not load Request blobs")
            );

        // Fail step -> publish round 1 undo (u-dyn at ordinal 1, then u-short at ordinal 0).
        (
            await store.UpdateTimeJobAsync(
                new JobExecutionState
                {
                    JobId = step.Id,
                    FunctionName = step.Function,
                    ClaimOwner = step.Lease.Holder!,
                    ClaimGeneration = step.Lease.Generation,
                    Type = JobType.TimeJob,
                }.SetProperty(x => x.Status, JobStatus.Failed),
                AbortToken
            )
        )
            .Should()
            .Be(1);

        Guid completionId;
        await using (
            var db = await services
                .GetRequiredService<IDbContextFactory<JobsDbContext>>()
                .CreateDbContextAsync(AbortToken)
        )
        {
            completionId = await db.Set<TimeJobEntity>()
                .AsNoTracking()
                .Where(x => x.WorkflowId == wfId && x.Function == JobContract.WorkflowCompletionFunction)
                .Select(x => x.Id)
                .SingleAsync(AbortToken);
        }

        await store.ReleaseWorkflowCompletionAsync(wfId, AbortToken);
        var compClaim = (await store.AcquireImmediateTimeJobsAsync([completionId], AbortToken)).Single();
        await store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(compClaim.Id, compClaim.Lease.Generation),
            wfId,
            AbortToken
        );

        // Complete ordinal 1 so round 2 publishes u-short (1s timeout).
        var comps = await store.GetWorkflowCompensationsAsync(wfId, false, 10, cancellationToken: AbortToken);
        var dynComp = comps.Single(c => c.Ordinal == 1);
        var dynUndo = (await store.AcquireImmediateTimeJobsAsync([dynComp.UndoJobId!.Value], AbortToken)).Single();
        (
            await store.UpdateTimeJobAsync(
                new JobExecutionState
                {
                    JobId = dynUndo.Id,
                    FunctionName = dynUndo.Function,
                    ClaimOwner = dynUndo.Lease.Holder!,
                    ClaimGeneration = dynUndo.Lease.Generation,
                    Type = JobType.TimeJob,
                }.SetProperty(x => x.Status, JobStatus.Succeeded),
                AbortToken
            )
        )
            .Should()
            .Be(1);
        await store.ReleaseWorkflowCompletionAsync(wfId, AbortToken);
        var compClaim2 = (await store.AcquireImmediateTimeJobsAsync([completionId], AbortToken)).Single();
        await store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(compClaim2.Id, compClaim2.Lease.Generation),
            wfId,
            AbortToken
        );

        var comps2 = await store.GetWorkflowCompensationsAsync(wfId, false, 10, cancellationToken: AbortToken);
        var shortUndoId = comps2.Single(c => c.Ordinal == 0).UndoJobId!.Value;
        // wall-clock: compares initial lease expiry against SQLite's built-in 'now' clock.
        var beforeClaim = DateTimeOffset.UtcNow;
        var shortUndo = (await store.AcquireImmediateTimeJobsAsync([shortUndoId], AbortToken)).Single();
        shortUndo.Lease.ExpiresAt.Should().NotBeNull();
        // With a 5-min LeaseDuration and 1-sec AttemptTimeout, initial SQLite grant must be capped well below 5 min.
        (shortUndo.Lease.ExpiresAt!.Value - beforeClaim).Should().BeLessThan(TimeSpan.FromSeconds(15));

        // 2. CountWorkflowsByStatusAsync with cap == int.MaxValue must not overflow.
        var maxCapCount = await store.CountWorkflowsByStatusAsync(
            JobWorkflowStatus.Compensating,
            int.MaxValue,
            AbortToken
        );
        maxCapCount.Count.Should().Be(1);
        maxCapCount.Capped.Should().BeFalse();

        // 3. Successful workflow completion must issue zero JobCompensationDescriptors queries.
        var okWf = JobWorkflow
            .Named("sqlite-ok-no-desc-read")
            .Start(new CompStepArgs(correlation, "ok-only", "ok"), new JobOptions { Retries = 0 });
        var okWfId = await scheduler.EnqueueAsync(okWf.Build(), AbortToken);
        var okRoot = (await store.AcquireImmediateTimeJobsAsync([okWfId], AbortToken)).Single();
        (
            await store.UpdateTimeJobAsync(
                new JobExecutionState
                {
                    JobId = okRoot.Id,
                    FunctionName = okRoot.Function,
                    ClaimOwner = okRoot.Lease.Holder!,
                    ClaimGeneration = okRoot.Lease.Generation,
                    Type = JobType.TimeJob,
                }.SetProperty(x => x.Status, JobStatus.Succeeded),
                AbortToken
            )
        )
            .Should()
            .Be(1);
        Guid okCompId;
        await using (
            var db = await services
                .GetRequiredService<IDbContextFactory<JobsDbContext>>()
                .CreateDbContextAsync(AbortToken)
        )
        {
            okCompId = await db.Set<TimeJobEntity>()
                .AsNoTracking()
                .Where(x => x.WorkflowId == okWfId && x.Function == JobContract.WorkflowCompletionFunction)
                .Select(x => x.Id)
                .SingleAsync(AbortToken);
        }

        await store.ReleaseWorkflowCompletionAsync(okWfId, AbortToken);
        var okCompClaim = (await store.AcquireImmediateTimeJobsAsync([okCompId], AbortToken)).Single();

        sqlCommands.Clear();
        var okComplete = await store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(okCompClaim.Id, okCompClaim.Lease.Generation),
            okWfId,
            AbortToken
        );
        okComplete.FinalStatus.Should().Be(JobWorkflowStatus.Succeeded);
        sqlCommands
            .Should()
            .NotContain(s => s.Contains("JobCompensationDescriptors", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task static_undo_with_only_culture_set_normalizes_ui_culture_and_matches_dynamic_replay()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(time)
            .AddSingleton<IJobsOwnerIdentity>(new _FixedOwnerIdentity("culture-node"))
            .AddHeadlessJobs(jobs =>
            {
                jobs.AddModule<CompensationTestModule>();
                jobs.DisableBackgroundServices();
            })
            .BuildServiceProvider();

        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var correlation = Guid.NewGuid().ToString("N");

        var builder = JobWorkflow
            .Named("culture-parity")
            .Start(
                new CompStepArgs(correlation, "s1", "ok"),
                new JobOptions
                {
                    Retries = 0,
                    Culture = "en-US",
                    UICulture = "en-US",
                }
            );
        builder
            .Root.Named("s1")
            .CompensateWith(
                new CompUndoArgs(correlation, "u-fr"),
                new JobCompensationOptions
                {
                    Retries = 0,
                    Culture = "fr-FR",
                    OperationKey = "op-culture",
                }
            );

        var wfId = await scheduler.EnqueueAsync(builder.Build(), AbortToken);
        var step = (await store.AcquireImmediateTimeJobsAsync([wfId], AbortToken)).Single();

        // Replaying the identical undo dynamically with Culture="fr-FR" must match (Replayed), not Conflict.
        var request = JobsCompensationScenarios.MakeRegistrationRequest(
            wfId,
            step,
            new CompUndoArgs(correlation, "u-fr"),
            operationKey: "op-culture"
        );
        var replay = await store.RegisterWorkflowCompensationAsync(
            request with
            {
                Culture = "fr-FR",
                UICulture = "fr-FR",
            },
            AbortToken
        );
        replay.Outcome.Should().Be(JobCompensationRegistrationOutcome.Replayed);

        // Also verify int.MaxValue cap on InMemory CountWorkflowsByStatusAsync.
        var count = await store.CountWorkflowsByStatusAsync(JobWorkflowStatus.Running, int.MaxValue, AbortToken);
        count.Count.Should().Be(1);
        count.Capped.Should().BeFalse();
    }

    [Fact]
    public async Task relational_undo_timeout_overflow_beyond_200_preserves_frozen_retry_delay()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Substitute.For<INodeMembership>())
            .AddHeadlessJobs(jobs =>
            {
                jobs.UseEntityFramework(ef =>
                    ef.UsePortableClaims(SqliteDialect.Instance)
                        .UseJobsDbContext<JobsDbContext>(options => options.UseSqlite(connection))
                );
                jobs.AddModule<CompensationTestModule>();
                jobs.DisableBackgroundServices();
            })
            .AddSingleton<IJobsOwnerIdentity>(new _FixedOwnerIdentity("overflow-node"))
            .BuildServiceProvider();

        var dbFactory = services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        await using (var db = await dbFactory.CreateDbContextAsync(AbortToken))
        {
            await db.Database.EnsureCreatedAsync(AbortToken);

            // wall-clock: seeds expired rows relative to SQLite's built-in 'now' clock.
            var old = DateTimeOffset.UtcNow.AddMinutes(-10);

            var rows = new List<TimeJobEntity>(201);
            for (var i = 0; i < 201; i++)
            {
                var wfId = Guid.NewGuid();
                rows.Add(
                    new TimeJobEntity
                    {
                        Id = Guid.NewGuid(),
                        WorkflowId = wfId,
                        Function = CompensationTestModule.UndoFunction,
                        ContractVersion = JobContract.InitialVersion,
                        Status = JobStatus.InProgress,
                        OnNodeDeath = NodeDeathPolicy.Retry,
                        Retries = 1,
                        RetryCount = 0,
                        RetryDelays = [TimeSpan.FromSeconds(3600)],
                        CompensationForStepId = Guid.NewGuid(),
                        CompensationOrdinal = 1,
                        CompensationRound = 1,
                        CompensationAttemptTimeoutTicks = TimeSpan.FromSeconds(1).Ticks,
                        AttemptStartedAt = old,
                        ExecutionTime = old.UtcDateTime,
                        EligibleAt = old,
                        Lease = new()
                        {
                            State = RowLeaseState.Active,
                            Holder = "dead-worker",
                            Generation = 1,
                            ExpiresAt = old.AddMinutes(1),
                        },
                        CreatedAt = old,
                        UpdatedAt = old,
                    }
                );
            }

            await db.Set<TimeJobEntity>().AddRangeAsync(rows, AbortToken);
            await db.SaveChangesAsync(AbortToken);
        }

        // wall-clock: asserts frozen retry backoff computed from SQLite's built-in 'now' clock.
        var nowBeforeFirstPass = DateTimeOffset.UtcNow;
        var pass1 = await store.ReclaimStalledTimeJobsAsync(AbortToken);
        pass1.Released.Should().Be(200);

        // The 201st timed-out undo must NOT have been swept to Idle with its old ExecutionTime by the generic Retry arm.
        await using (var db = await dbFactory.CreateDbContextAsync(AbortToken))
        {
            var idleRows = await db.Set<TimeJobEntity>()
                .AsNoTracking()
                .Where(x => x.Status == JobStatus.Idle)
                .ToListAsync(AbortToken);
            idleRows.Should().HaveCount(200);
            idleRows
                .Should()
                .AllSatisfy(r =>
                {
                    r.RetryCount.Should().Be(1);
                    r.ExecutionTime.Should().BeAfter(nowBeforeFirstPass.UtcDateTime.AddMinutes(30));
                });

            var stillInProgress = await db.Set<TimeJobEntity>()
                .AsNoTracking()
                .Where(x => x.Status == JobStatus.InProgress)
                .ToListAsync(AbortToken);
            stillInProgress.Should().ContainSingle();
        }

        // Second pass processes the 201st undo with its 3600s frozen retry delay intact.
        var pass2 = await store.ReclaimStalledTimeJobsAsync(AbortToken);
        pass2.Released.Should().Be(1);

        await using (var db = await dbFactory.CreateDbContextAsync(AbortToken))
        {
            var allRows = await db.Set<TimeJobEntity>().AsNoTracking().ToListAsync(AbortToken);
            allRows.Should().HaveCount(201);
            allRows
                .Should()
                .AllSatisfy(r =>
                {
                    r.Status.Should().Be(JobStatus.Idle);
                    r.RetryCount.Should().Be(1);
                    r.ExecutionTime.Should().BeAfter(nowBeforeFirstPass.UtcDateTime.AddMinutes(30));
                });
        }
    }

    private sealed class _SqlCaptureInterceptor(List<string> commands)
        : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result
        )
        {
            commands.Add(command.CommandText);
            return result;
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private static JobCompensationDescriptorEntity _Desc(
        Guid stepId,
        int ordinal,
        bool armed,
        JobCompensationDescriptorState state
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            WorkflowId = Guid.NewGuid(),
            StepId = stepId,
            Ordinal = ordinal,
            IsStatic = ordinal == 1,
            IsArmed = armed,
            Function = "tests.comp.undo",
            ContractVersion = JobContract.InitialVersion,
            State = state,
        };

    private sealed class _FixedOwnerIdentity(string owner) : IJobsOwnerIdentity
    {
        public string DisplayOwner => owner;

        public bool TryGetStampOwner([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? stampOwner)
        {
            stampOwner = owner;
            return true;
        }

        public CancellationToken MembershipLostToken => CancellationToken.None;

        public CancellationToken GetMembershipLostToken(string? claimOwner) => MembershipLostToken;

        public ValueTask<bool> WaitForMembershipAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(false);
    }
}
