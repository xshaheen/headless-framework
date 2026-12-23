// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Provider-neutral relational conformance suite for workflow deadlines, including two-node contention,
/// skewed worker clocks (ahead of and behind the store clock), coordinated <c>unit.Jobs</c> writes, and
/// same-process / cross-process sleeping scheduler wakes.
/// Runs on PostgreSQL, SQL Server (RC), and SQL Server (RCSI).
/// </summary>
public abstract class JobsWorkflowDeadlineConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private static readonly JobOptions _NoRetries = new() { Retries = 0 };

    protected TFixture Fixture => fixture;

    [Fact]
    public virtual async Task deadline_lifecycle_scenarios()
    {
        await using var host = await _StartLiveHostAsync(
            "dl-life",
            AbortToken,
            cancellationGrace: TimeSpan.FromSeconds(1),
            leaseDuration: TimeSpan.FromSeconds(30)
        );
        await JobsWorkflowDeadlineScenarios.DeadlineLifecycleScenariosAsync(
            host.Services,
            (wfId, deadlineAt, ct) => _SetWorkflowDeadlineAtAsync(host.Services, wfId, deadlineAt, ct),
            AbortToken
        );
    }

    [Fact]
    public virtual async Task deadline_store_protocol_scenarios()
    {
        await using var host = await _StartStoppedHostAsync("dl-proto", AbortToken);
        await JobsWorkflowDeadlineScenarios.DeadlineStoreProtocolScenariosAsync(
            host.Services,
            (wfId, deadlineAt, ct) => _SetWorkflowDeadlineAtAsync(host.Services, wfId, deadlineAt, ct),
            AbortToken
        );
    }

    [Fact]
    public virtual async Task deadline_retention_scenarios()
    {
        await using var host = await _StartStoppedHostAsync(
            "dl-ret",
            AbortToken,
            workflowRetention: TimeSpan.FromSeconds(1)
        );
        await JobsWorkflowDeadlineScenarios.DeadlineRetentionScenariosAsync(
            host.Services,
            (wfId, deadlineAt, ct) => _SetWorkflowDeadlineAtAsync(host.Services, wfId, deadlineAt, ct),
            AbortToken
        );
    }

    [Fact]
    public virtual async Task two_nodes_finding_same_expired_workflow_claim_exactly_once()
    {
        var ct = AbortToken;
        await using var nodeA = await _StartStoppedHostAsync("dl-race-a", ct);
        await using var nodeB = await _StartStoppedHostAsync("dl-race-b", ct, resetDatabase: false);

        var scheduler = nodeA.Services.GetRequiredService<IJobScheduler>();
        var storeA = nodeA.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var storeB = nodeB.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        var peek = await storeA.GetNextWorkflowDeadlineAsync(ct);
        var storeNow = new DateTimeOffset(DateTime.SpecifyKind(peek.StoreUtcNow!.Value, DateTimeKind.Utc));

        var wf = JobWorkflow
            .Named("dl-two-nodes")
            .Deadline(TimeSpan.FromMilliseconds(120))
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "root", "ok"), storeNow.AddMinutes(30), _NoRetries);

        var wfId = await scheduler.EnqueueAsync(wf.Build(), ct);
        var run = (await scheduler.GetWorkflowAsync(wfId, ct))!;

        var passed = await Eventually.UntilAsync(
            async probeCt =>
            {
                var p = await storeA.GetNextWorkflowDeadlineAsync(probeCt);
                return new DateTimeOffset(DateTime.SpecifyKind(p.StoreUtcNow!.Value, DateTimeKind.Utc))
                    >= run.DeadlineAt!.Value.AddMilliseconds(25);
            },
            static ok => ok,
            timeout: TimeSpan.FromSeconds(15),
            interval: TimeSpan.FromMilliseconds(20),
            cancellationToken: ct
        );
        passed.Should().BeTrue();

        var claimA = storeA.ClaimExpiredWorkflowCompletionsAsync(10, ct).ToArrayAsync(ct).AsTask();
        var claimB = storeB.ClaimExpiredWorkflowCompletionsAsync(10, ct).ToArrayAsync(ct).AsTask();
        var results = await Task.WhenAll(claimA, claimB);

        var winnersA = results[0].Where(j => j.WorkflowId == wfId).ToArray();
        var winnersB = results[1].Where(j => j.WorkflowId == wfId).ToArray();
        (winnersA.Length + winnersB.Length).Should().Be(1);

        var winnerStore = winnersA.Length == 1 ? storeA : storeB;
        var winnerRow = winnersA.Length == 1 ? winnersA[0] : winnersB[0];
        var done = await winnerStore.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(winnerRow.Id, winnerRow.Lease.Generation),
            wfId,
            ct
        );
        done.FinalStatus.Should().Be(JobWorkflowStatus.Failed);
        (await scheduler.GetWorkflowAsync(wfId, ct))!.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
    }

    [Fact]
    public virtual async Task worker_clock_ahead_and_behind_store_clock_follows_store_clock()
    {
        var ct = AbortToken;

        // 1. Worker clock 1 hour AHEAD of store clock: relative deadline must be computed from DB clock, and step
        //    must still succeed because DB clock has not reached DeadlineAt.
        await using (
            var aheadHost = await _StartLiveHostAsync(
                "dl-skew-ahead",
                ct,
                timeProvider: new _SkewedTimeProvider(TimeSpan.FromHours(1))
            )
        )
        {
            var scheduler = aheadHost.Services.GetRequiredService<IJobScheduler>();
            var store = aheadHost.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var beforeStore = new DateTimeOffset(
                DateTime.SpecifyKind(
                    (await store.GetNextWorkflowDeadlineAsync(ct)).StoreUtcNow!.Value,
                    DateTimeKind.Utc
                )
            );

            var wf = JobWorkflow
                .Named("dl-skew-ahead-ok")
                .Deadline(TimeSpan.FromSeconds(60))
                .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), _NoRetries);

            var wfId = await scheduler.EnqueueAsync(wf.Build(), ct);
            var run = await Eventually.UntilAsync(
                probeCt => scheduler.GetWorkflowAsync(wfId, probeCt),
                r => r is not null && r.Status == JobWorkflowStatus.Succeeded,
                timeout: TimeSpan.FromSeconds(30),
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );

            run.Should().NotBeNull();
            run!.EndReason.Should().BeNull();
            run.DeadlineAt.Should().NotBeNull();
            // Stored deadline is near DB clock + 60s, NOT worker clock (+1 hour).
            (run.DeadlineAt!.Value - beforeStore).Should().BeLessThan(TimeSpan.FromMinutes(5));
        }

        // 2. Worker clock 1 hour BEHIND store clock: deadline still expires on DB clock and ends Failed (Deadline).
        await using (
            var behindHost = await _StartLiveHostAsync(
                "dl-skew-behind",
                ct,
                timeProvider: new _SkewedTimeProvider(TimeSpan.FromHours(-1))
            )
        )
        {
            var scheduler = behindHost.Services.GetRequiredService<IJobScheduler>();
            var store = behindHost.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var storeNow = new DateTimeOffset(
                DateTime.SpecifyKind(
                    (await store.GetNextWorkflowDeadlineAsync(ct)).StoreUtcNow!.Value,
                    DateTimeKind.Utc
                )
            );

            var wf = JobWorkflow
                .Named("dl-skew-behind-exp")
                .Deadline(TimeSpan.FromMilliseconds(350))
                .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), storeNow.AddMinutes(30), _NoRetries);

            var wfId = await scheduler.EnqueueAsync(wf.Build(), ct);
            var run = await Eventually.UntilAsync(
                probeCt => scheduler.GetWorkflowAsync(wfId, probeCt),
                r => r is not null && r.Status == JobWorkflowStatus.Failed,
                timeout: TimeSpan.FromSeconds(30),
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );

            run.Should().NotBeNull();
            run!.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
        }
    }

    [Fact]
    public virtual async Task coordinated_unit_of_work_enqueue_with_deadline_honors_commit_and_rollback()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("dl-uow", ct);
        var uowFactory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        var beforeStore = new DateTimeOffset(
            DateTime.SpecifyKind((await store.GetNextWorkflowDeadlineAsync(ct)).StoreUtcNow!.Value, DateTimeKind.Utc)
        );

        var rolledBackWf = JobWorkflow
            .Named("dl-uow-rollback")
            .Deadline(TimeSpan.FromMinutes(5))
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), _NoRetries);

        Guid rolledBackId;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        await using (var unit = await uowFactory.BeginAsync(db, ct))
        {
            rolledBackId = await unit.Jobs.EnqueueAsync(rolledBackWf.Build(), ct);
            await unit.RollbackAsync();
        }

        (await scheduler.GetWorkflowAsync(rolledBackId, ct)).Should().BeNull();

        var committedWf = JobWorkflow
            .Named("dl-uow-commit")
            .Deadline(TimeSpan.FromMinutes(5))
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), _NoRetries);

        Guid committedId;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        await using (var unit = await uowFactory.BeginAsync(db, ct))
        {
            committedId = await unit.Jobs.EnqueueAsync(committedWf.Build(), ct);
            await unit.CompleteAsync(ct);
        }

        var run = await scheduler.GetWorkflowAsync(committedId, ct);
        run.Should().NotBeNull();
        run!.DeadlineAt.Should().NotBeNull();
        (run.DeadlineAt!.Value - beforeStore).Should().BeGreaterThan(TimeSpan.FromMinutes(4));
        (run.DeadlineAt.Value - beforeStore).Should().BeLessThan(TimeSpan.FromMinutes(6));
    }

    [Fact]
    public virtual async Task sleeping_scheduler_wakes_for_nearer_deadline_in_same_process_and_other_process()
    {
        var ct = AbortToken;

        // 1. Same-process wake: scheduler has a 30s fallback interval, yet expires a 350ms deadline well before
        //    fallback fires (15s timeout < 30s fallback proves the enqueue wake drove adjudication).
        await using (
            var sameHost = await _StartLiveHostAsync("dl-wake-same", ct, fallbackInterval: TimeSpan.FromSeconds(30))
        )
        {
            await sameHost.Services.WaitForWarmupAsync(ct);
            await JobsCoordinationFixtureExtensions.WaitForStampOwnerAsync(sameHost.Host, ct);
            var scheduler = sameHost.Services.GetRequiredService<IJobScheduler>();
            var store = sameHost.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var storeNow = new DateTimeOffset(
                DateTime.SpecifyKind(
                    (await store.GetNextWorkflowDeadlineAsync(ct)).StoreUtcNow!.Value,
                    DateTimeKind.Utc
                )
            );

            var wf = JobWorkflow
                .Named("dl-wake-same-proc")
                .Deadline(TimeSpan.FromMilliseconds(350))
                .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), storeNow.AddHours(1), _NoRetries);

            var wfId = await scheduler.EnqueueAsync(wf.Build(), ct);
            var run = await Eventually.UntilAsync(
                probeCt => scheduler.GetWorkflowAsync(wfId, probeCt),
                r => r is not null && r.Status == JobWorkflowStatus.Failed,
                timeout: TimeSpan.FromSeconds(15),
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );

            run.Should().NotBeNull();
            run!.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
        }

        // 2. Cross-process wake: producer node B (stopped) boots first so its startup does not eat worker node A's
        // fallback period. Worker node A sleeps with a 10s fallback interval; once warmup opens its activation barrier,
        // producer enqueues a workflow whose deadline lands ~11.5s after warmup (after fallback tick 1 at ~10s, well
        // before tick 2 at ~20s). Tick 1 finds 0 expired rows and updates the sleeping scheduler's wake from
        // GetNextWorkflowDeadlineAsync so the workflow finishes strictly before tick 2.
        await using var producerNode = await _StartStoppedHostAsync("dl-wake-producer", ct, resetDatabase: true);
        await using var workerNode = await _StartLiveHostAsync(
            "dl-wake-worker",
            ct,
            resetDatabase: false,
            fallbackInterval: TimeSpan.FromSeconds(10)
        );
        await workerNode.Services.WaitForWarmupAsync(ct);
        var workerClock = workerNode.Services.GetRequiredService<TimeProvider>();
        var workerReadyAt = workerClock.GetTimestamp();
        await JobsCoordinationFixtureExtensions.WaitForStampOwnerAsync(workerNode.Host, ct);

        var producerScheduler = producerNode.Services.GetRequiredService<IJobScheduler>();
        var workerStore = workerNode.Services.GetRequiredService<
            IJobPersistenceProvider<TimeJobEntity, CronJobEntity>
        >();
        var nowUtc = new DateTimeOffset(
            DateTime.SpecifyKind(
                (await workerStore.GetNextWorkflowDeadlineAsync(ct)).StoreUtcNow!.Value,
                DateTimeKind.Utc
            )
        );

        var elapsedSinceWorkerReady = workerClock.GetElapsedTime(workerReadyAt);
        var deadlineFromEnqueue = TimeSpan.FromMilliseconds(11500) - elapsedSinceWorkerReady;
        if (deadlineFromEnqueue < TimeSpan.FromSeconds(2))
        {
            deadlineFromEnqueue = TimeSpan.FromSeconds(2);
        }

        var remoteWf = JobWorkflow
            .Named("dl-wake-other-proc")
            .Deadline(deadlineFromEnqueue)
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), nowUtc.AddHours(1), _NoRetries);

        var remoteId = await producerScheduler.EnqueueAsync(remoteWf.Build(), ct);
        var remainingBeforeTick2 = TimeSpan.FromMilliseconds(18500) - workerClock.GetElapsedTime(workerReadyAt);
        if (remainingBeforeTick2 < TimeSpan.FromSeconds(5))
        {
            remainingBeforeTick2 = TimeSpan.FromSeconds(5);
        }

        JobWorkflowRun? remoteRun;
        try
        {
            remoteRun = await Eventually.UntilAsync(
                probeCt => producerScheduler.GetWorkflowAsync(remoteId, probeCt),
                r => r is not null && r.Status == JobWorkflowStatus.Failed,
                timeout: remainingBeforeTick2,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );
        }
        catch (TimeoutException ex)
        {
            var diagPeek = await workerStore.GetNextWorkflowDeadlineAsync(ct);
            var diagSteps = await JobsSignalScenarios.LoadWorkflowStepsAsync(workerStore, remoteId, ct);
            var diagComp = diagSteps.FirstOrDefault(static s => JobContract.IsWorkflowCompletionFunction(s.Function));
            var diagElapsed = workerClock.GetElapsedTime(workerReadyAt);
            throw new TimeoutException(
                $"{ex.Message}\n[diag] elapsed={diagElapsed.TotalSeconds:F2}s deadlineFromEnqueue={deadlineFromEnqueue.TotalSeconds:F2}s "
                    + $"peek=(now={diagPeek.StoreUtcNow:O}, next={diagPeek.NextWakeUtc:O}, due={diagPeek.HasDueExpired}) "
                    + $"comp=(status={diagComp?.Status}, leaseState={diagComp?.Lease.State}, holder={diagComp?.Lease.Holder}, retries={diagComp?.RetryCount}, exec={diagComp?.ExecutionTime:O})",
                ex
            );
        }

        remoteRun.Should().NotBeNull();
        remoteRun!.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
    }

    private static async Task _SetWorkflowDeadlineAtAsync(
        IServiceProvider services,
        Guid workflowId,
        DateTimeOffset deadlineAt,
        CancellationToken ct
    )
    {
        var dbFactory = services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var updated = await db.Set<JobWorkflowInstanceEntity>()
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DeadlineAt, deadlineAt), ct);
        updated.Should().Be(1);
    }

    private Task<StartedJobsHost> _StartLiveHostAsync(
        string nodePrefix,
        CancellationToken ct,
        bool resetDatabase = true,
        TimeSpan? cancellationGrace = null,
        TimeSpan? leaseDuration = null,
        TimeSpan? fallbackInterval = null,
        TimeProvider? timeProvider = null
    ) =>
        fixture.StartHostAsync(
            nodePrefix,
            resetDatabase: resetDatabase,
            createSchema: resetDatabase,
            timeProvider: timeProvider,
            configureServices: static services => services.AddJobStateObserver(),
            configureJobs: jobs =>
            {
                jobs.AddModule<CompensationTestModule>();
                jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
                if (cancellationGrace is { } cg)
                {
                    jobs.SetWorkflowCancellationGrace(cg);
                }

                jobs.ConfigureScheduler(scheduler =>
                {
                    scheduler.FallbackIntervalChecker = fallbackInterval ?? TimeSpan.FromMilliseconds(100);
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
        bool resetDatabase = true,
        TimeSpan? workflowRetention = null
    ) =>
        fixture.StartHostAsync(
            nodePrefix,
            resetDatabase: resetDatabase,
            createSchema: resetDatabase,
            configureJobs: jobs =>
            {
                jobs.AddModule<CompensationTestModule>();
                jobs.SetWorkflowRetention(workflowRetention ?? TimeSpan.FromDays(7));
                jobs.SetWorkflowCancellationGrace(TimeSpan.FromSeconds(30));
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );

    private sealed class _SkewedTimeProvider(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + offset;
    }
}
