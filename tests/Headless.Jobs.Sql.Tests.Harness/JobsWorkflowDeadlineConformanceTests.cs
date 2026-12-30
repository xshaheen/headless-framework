// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Globalization;
using Headless;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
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
        var storeA = nodeA.Services.GetRequiredService<IJobPersistenceProvider>();
        var storeB = nodeB.Services.GetRequiredService<IJobPersistenceProvider>();

        var peek = await storeA.GetNextWorkflowDeadlineAsync(ct);
        var storeNow = peek.StoreNow!.Value;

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
                return p.StoreNow!.Value >= run.DeadlineAt!.Value.AddMilliseconds(25);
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

    protected async Task VerifyWorkerClockAheadAndBehindStoreClockFollowsStoreClockAsync()
    {
        var ct = AbortToken;

        // 1. Worker clock 1 hour AHEAD of store clock: relative deadline must be computed from DB clock, and step
        //    must still succeed because DB clock has not reached DeadlineAt.
        await using (
            var aheadHost = await _StartLiveHostAsync(
                "dl-skew-ahead",
                ct,
                timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromHours(1), ct)
            )
        )
        {
            var scheduler = aheadHost.Services.GetRequiredService<IJobScheduler>();
            var store = aheadHost.Services.GetRequiredService<IJobPersistenceProvider>();
            var beforeStore = (await store.GetNextWorkflowDeadlineAsync(ct)).StoreNow!.Value;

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
                timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromHours(-1), ct)
            )
        )
        {
            var scheduler = behindHost.Services.GetRequiredService<IJobScheduler>();
            var store = behindHost.Services.GetRequiredService<IJobPersistenceProvider>();
            var storeNow = (await store.GetNextWorkflowDeadlineAsync(ct)).StoreNow!.Value;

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
        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var store = host.Services.GetRequiredService<IJobPersistenceProvider>();

        var beforeStore = (await store.GetNextWorkflowDeadlineAsync(ct)).StoreNow!.Value;

        var rolledBackWf = JobWorkflow
            .Named("dl-uow-rollback")
            .Deadline(TimeSpan.FromMinutes(5))
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), _NoRetries);

        Guid rolledBackId = default!;
        await using (var connection = host.CreateStoreConnection())
        {
            await connection.OpenAsync(ct);
            await fixture.RunUnitAsync(
                host.Services,
                connection,
                async (unit, _, _, _) =>
                {
                    rolledBackId = await unit.Jobs.EnqueueAsync(rolledBackWf.Build(), ct);
                    await unit.RollbackAsync();
                },
                ct
            );
        }

        (await scheduler.GetWorkflowAsync(rolledBackId, ct)).Should().BeNull();

        var committedWf = JobWorkflow
            .Named("dl-uow-commit")
            .Deadline(TimeSpan.FromMinutes(5))
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), _NoRetries);

        Guid committedId = default!;
        await using (var connection = host.CreateStoreConnection())
        {
            await connection.OpenAsync(ct);
            await fixture.RunUnitAsync(
                host.Services,
                connection,
                async (unit, _, _, _) =>
                {
                    committedId = await unit.Jobs.EnqueueAsync(committedWf.Build(), ct);
                },
                ct
            );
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
            var store = sameHost.Services.GetRequiredService<IJobPersistenceProvider>();
            var storeNow = (await store.GetNextWorkflowDeadlineAsync(ct)).StoreNow!.Value;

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
        var workerStore = workerNode.Services.GetRequiredService<IJobPersistenceProvider>();
        var nowUtc = (await workerStore.GetNextWorkflowDeadlineAsync(ct)).StoreNow!.Value;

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

        var remoteRun = await UntilWorkflowAsync(
            producerNode.Services,
            remoteId,
            r => r is not null && r.Status == JobWorkflowStatus.Failed,
            timeout: remainingBeforeTick2,
            sampleAfter: deadlineFromEnqueue,
            describeContext: async token =>
            {
                var elapsed = workerClock.GetElapsedTime(workerReadyAt);
                var peek = await workerStore.GetNextWorkflowDeadlineAsync(token);

                return $"elapsed={elapsed.TotalSeconds:F2}s deadlineFromEnqueue={deadlineFromEnqueue.TotalSeconds:F2}s "
                    + $"peek=(now={peek.StoreNow:O}, next={peek.NextWakeAt:O}, due={peek.HasDueExpired})";
            },
            ct
        );

        remoteRun.Should().NotBeNull();
        remoteRun!.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
    }

    /// <summary>
    /// Describes what the store is doing about a workflow whose wait is about to fail, or <see langword="null"/> when
    /// the provider has nothing to add. It runs while the wait is still blocked and again after it times out, so it
    /// must not take a lock the blocked wait could be holding up.
    /// </summary>
    protected virtual Task<string?> DiagnoseTimeoutAsync(
        IServiceProvider services,
        Guid workflowId,
        CancellationToken cancellationToken
    ) => Task.FromResult<string?>(null);

    /// <summary>
    /// Waits for the workflow to satisfy <paramref name="condition"/>, and on a timeout reports the store's state both
    /// during the wait and after it.
    /// </summary>
    protected async Task<JobWorkflowRun?> UntilWorkflowAsync(
        IServiceProvider services,
        Guid workflowId,
        Func<JobWorkflowRun?, bool> condition,
        TimeSpan timeout,
        TimeSpan sampleAfter,
        Func<CancellationToken, Task<string?>>? describeContext,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        using var stopSampling = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The wait cancels a hung read before it throws, which releases whatever the read was blocked on. Only a sample
        // taken beside the wait can show the block.
        var sampling = _SampleWhileWaitingAsync(services, workflowId, sampleAfter, stopSampling.Token);

        try
        {
            return await Eventually.UntilAsync(
                async probeCt =>
                {
                    try
                    {
                        return await scheduler.GetWorkflowAsync(workflowId, probeCt);
                    }
                    // A driver can report a cancelled command as its own error, which would end the wait without
                    // reaching the timeout path below.
                    catch (Exception e) when (e is not OperationCanceledException && probeCt.IsCancellationRequested)
                    {
                        throw new OperationCanceledException("The workflow read was cancelled.", e, probeCt);
                    }
                },
                condition,
                timeout: timeout,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );
        }
        catch (TimeoutException ex)
        {
            await stopSampling.CancelAsync();
            using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var token = bounded.Token;

            // The provider's view goes first: it is the one that changes as locks are released.
            var atTimeout = await _BestEffortAsync(() => DiagnoseTimeoutAsync(services, workflowId, token));
            var liveSample = await sampling;
            var rows = await _BestEffortAsync(() => _DescribeWorkflowRowsAsync(services, workflowId, token));
            var context = describeContext is null ? null : await _BestEffortAsync(() => describeContext(token));

            throw new TimeoutException(
                $"{ex.Message}\n[diag] {context}\n[diag:at-timeout] {atTimeout}\n[diag:live-sample] {liveSample}\n[diag:rows] {rows}",
                ex
            );
        }
        finally
        {
            await stopSampling.CancelAsync();
            await sampling;
        }
    }

    /// <summary>Returns the last two non-empty descriptions read before <paramref name="stopToken"/> fired.</summary>
    /// <remarks>
    /// Two, because a sample can run in the moment after the hung read is cancelled and before the sampler is stopped.
    /// It no longer shows the block, so it must not be the only one kept.
    /// </remarks>
    private async Task<string?> _SampleWhileWaitingAsync(
        IServiceProvider services,
        Guid workflowId,
        TimeSpan startAfter,
        CancellationToken stopToken
    )
    {
        var last = new Queue<string>(capacity: 2);

        try
        {
            // real-wait: a diagnostic sampler has no signal to await; it observes a wait that may never complete.
            await Task.Delay(startAfter, stopToken);

            while (!stopToken.IsCancellationRequested)
            {
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
                bounded.CancelAfter(TimeSpan.FromSeconds(5));
                var sample = await _BestEffortAsync(() => DiagnoseTimeoutAsync(services, workflowId, bounded.Token));

                // A sample cut off by the stop only reports the cancellation, so it must not replace a complete one.
                if (!string.IsNullOrEmpty(sample) && !stopToken.IsCancellationRequested)
                {
                    if (last.Count == 2)
                    {
                        last.Dequeue();
                    }

                    last.Enqueue(sample);
                }

                // real-wait: the sampling cadence; the stop token ends it as soon as the wait ends.
                await Task.Delay(TimeSpan.FromSeconds(1), stopToken);
            }
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested) { }

        return string.Join("\n[earlier sample above, later below]", last);
    }

    private static async Task<string?> _BestEffortAsync(Func<Task<string?>> describe)
    {
        try
        {
            return await describe();
        }
#pragma warning disable CA1031 // A failed diagnostic must never replace the timeout it describes.
        catch (Exception e)
#pragma warning restore CA1031
        {
            return $"unavailable ({e})";
        }
    }

    private static async Task<string?> _DescribeWorkflowRowsAsync(
        IServiceProvider services,
        Guid workflowId,
        CancellationToken ct
    )
    {
        var storage = services.GetRequiredService<RelationalJobsStorage>();
        var instances = storage.Tables.WorkflowInstances;
        var jobs = storage.Tables.TimeJobs;
        await using var connection = storage.CreateConnection();
        await connection.OpenAsync(ct);
        try
        {
            // Read uncommitted, so a lock held by the transaction under suspicion cannot block this read.
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadUncommitted, ct);
            var session = new JobsSession(connection, transaction, storage.Tables, commandTimeoutSeconds: 5);
            var instance = await _DescribeRowAsync(
                session,
                $"SELECT {instances.Status}, {instances.Revision}, {instances.DeadlineAt} FROM {instances.Sql} WHERE {instances.Id} = @id",
                workflowId,
                ["status", "revision", "deadlineAt"],
                ct
            );
            var completion = await _DescribeRowAsync(
                session,
                $"SELECT {jobs.Status}, {jobs.LeaseState}, {jobs.LeaseHolder}, {jobs.RetryCount}, {jobs.ScheduledAt}, {jobs.UpdatedAt} "
                    + $"FROM {jobs.Sql} WHERE {jobs.WorkflowId} = @id AND {jobs.Function} = '{JobContract.WorkflowCompletionFunction}'",
                workflowId,
                ["status", "leaseState", "holder", "retries", "scheduledAt", "updatedAt"],
                ct
            );

            return $"instance=({instance}) completion=({completion})";
        }
        finally
        {
            // SQL Server keeps a session's isolation level when the pool reuses the connection, so put it back.
            // A failed or cancelled read must not skip this.
            await using var restore = await connection.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                CancellationToken.None
            );
            await restore.CommitAsync(CancellationToken.None);
        }
    }

    private static async Task<string> _DescribeRowAsync(
        JobsSession session,
        string sql,
        Guid workflowId,
        string[] labels,
        CancellationToken ct
    )
    {
        await using var command = session.Command(sql);
        var row = await command
            .Guid("id", workflowId)
            .ReadFirstAsync(
                reader =>
                    string.Join(", ", labels.Select((label, index) => $"{label}={_Describe(reader.GetValue(index))}")),
                ct
            );

        return row ?? "no row";
    }

    private static string? _Describe(object value) =>
        value switch
        {
            DateTime instant => instant.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset instant => instant.ToString("O", CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        };

    [Fact]
    public virtual async Task timed_out_workflow_wait_reports_the_instance_and_completion_job_rows()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("dl-diag-rows", ct);
        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var workflow = JobWorkflow
            .Named("dl-diag-rows")
            .Deadline(TimeSpan.FromMinutes(10))
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), _NoRetries);
        var workflowId = await scheduler.EnqueueAsync(workflow.Build(), ct);

        // No scheduler runs, so the workflow cannot fail and the wait must time out.
        var wait = () =>
            UntilWorkflowAsync(
                host.Services,
                workflowId,
                static run => run is { Status: JobWorkflowStatus.Failed },
                timeout: TimeSpan.FromMilliseconds(200),
                sampleAfter: TimeSpan.Zero,
                describeContext: null,
                ct
            );

        var message = (await wait.Should().ThrowAsync<TimeoutException>()).Which.Message;

        message.Should().Contain("instance=(status=Running").And.Contain("completion=(status=Idle");
        message.Should().NotContain("unavailable (");
    }

    private static async Task _SetWorkflowDeadlineAtAsync(
        IServiceProvider services,
        Guid workflowId,
        DateTimeOffset deadlineAt,
        CancellationToken ct
    )
    {
        var dbFactory = services.GetRequiredService<JobsTestDbFactory>();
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
}

/// <summary>
/// Adds the facts that need a database server: a second writer while a transaction is open, a clock of its own, command
/// events, or keyed jobs.
/// </summary>
public abstract class JobsServerWorkflowDeadlineConformanceTests<TFixture>(TFixture fixture)
    : JobsWorkflowDeadlineConformanceTests<TFixture>(fixture)
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual Task worker_clock_ahead_and_behind_store_clock_follows_store_clock() =>
        VerifyWorkerClockAheadAndBehindStoreClockFollowsStoreClockAsync();
}
