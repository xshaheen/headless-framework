// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-store conformance suite for maximum lateness. Every run is made late by scheduling it in the past, so no
/// scenario waits for a window to open.
/// </summary>
public static class JobsMaxLatenessScenarios
{
    private const string _LateReason = "Maximum lateness elapsed before the first attempt.";
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(30);

    // wall-clock: the stores judge lateness by their real clock, so due times have to be written relative to it.
    private static DateTimeOffset _Now() => DateTimeOffset.UtcNow;

    public static async Task MaxLatenessConformanceScenariosAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();

        // A late run is skipped before its handler: no attempt, no retry charged.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var jobId = await scheduler.ScheduleAsync(
                new LatenessArgs(correlation),
                _Now().AddHours(-1),
                new JobOptions { Retries = 3, MaxLateness = TimeSpan.FromMinutes(5) },
                ct
            );

            var job = await _WaitForJobAsync(store, jobId, JobStatus.Skipped, ct);
            job.SkippedReason.Should().Be(_LateReason);
            job.RetryCount.Should().Be(0);
            (await store.GetTimeJobAttemptsAsync(jobId, ct)).Should().BeEmpty();
            MaxLatenessTestModule.Invocations(correlation).Should().Be(0);

            // A requeue re-stamps the due time, so the run gets a fresh window.
            (await scheduler.RequeueAsync(jobId, ct)).Should().Be(JobRequeueOutcome.Requeued);
            await _WaitForSuccessAsync(store, jobId, ct);
            MaxLatenessTestModule.Invocations(correlation).Should().Be(1);
        }

        // A run past its due time but inside the window runs.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var jobId = await scheduler.ScheduleAsync(
                new LatenessArgs(correlation),
                _Now().AddHours(-1),
                new JobOptions { MaxLateness = TimeSpan.FromDays(1) },
                ct
            );

            await _WaitForSuccessAsync(store, jobId, ct);
            MaxLatenessTestModule.Invocations(correlation).Should().Be(1);
        }

        // A late workflow root ends the whole workflow: nothing runs, its wait closes, and a retry is refused.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var occurrence = $"order-{correlation}";
            var builder = JobWorkflow
                .Start(new LatenessArgs(correlation), _Now().AddHours(-1), new JobOptions { Retries = 0 })
                .MaxLateness(TimeSpan.FromMinutes(5));
            builder
                .Root.WaitFor(JobsSignalScenarios.PaymentKeyV1, occurrence, TimeSpan.FromMinutes(10))
                .Then(new LatenessArgs(correlation));

            var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);

            var run = await Eventually.UntilAsync(
                probeCt => scheduler.GetWorkflowAsync(workflowId, probeCt),
                r => r is not null && r.Status != JobWorkflowStatus.Running,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );

            run!.Status.Should().Be(JobWorkflowStatus.Skipped);
            run.EndReason.Should().Be(JobWorkflowEndReason.MaxLateness);
            run.StepCounts.GetValueOrDefault(JobStatus.Skipped).Should().Be(3);
            run.StepCounts.GetValueOrDefault(JobStatus.Idle).Should().Be(0);
            MaxLatenessTestModule.Invocations(correlation).Should().Be(0);
            (
                await scheduler.SignalAsync(
                    JobsSignalScenarios.PaymentKeyV1,
                    occurrence,
                    new PaymentReceipt("tx-late", 1m),
                    ct
                )
            )
                .Should()
                .Be(JobSignalOutcome.Closed);
            var repair = new JobWorkflowRepair
            {
                ExpectedRevision = run.Revision,
                Actor = "ops",
                Reason = "retry a late workflow",
            };
            (await scheduler.RetryWorkflowAsync(workflowId, repair, ct)).Should().BeFalse();
            var events = await scheduler.GetWorkflowEventsAsync(workflowId, cancellationToken: ct);
            events.Should().NotBeNull();
            events![^1].Kind.Should().Be(JobWorkflowEventKind.Completed);
        }

        // A late standalone parent is judged like any run. No terminal run condition matches Skipped, so even the
        // child that runs after any completed status is skipped with it.
        {
            var manager = services.GetRequiredService<ITimeJobManager>();
            var serialization = services.GetRequiredService<JobsRequestSerializationOptions>();
            var onAny = Guid.NewGuid().ToString("N");
            var onSuccess = Guid.NewGuid().ToString("N");

            TimeJobEntity Node(string correlation, RunCondition? condition) =>
                new()
                {
                    Function = MaxLatenessTestModule.Function,
                    Request = JobsHelper.CreateJobRequest(new LatenessArgs(correlation), serialization),
                    RunCondition = condition,
                    Retries = 0,
                };

            var anyChild = Node(onAny, RunCondition.OnAnyCompletedStatus);
            var successChild = Node(onSuccess, RunCondition.OnSuccess);
            var parent = Node(Guid.NewGuid().ToString("N"), condition: null);
            parent.ScheduledAt = _Now().AddHours(-1);
            parent.MaxLatenessTicks = TimeSpan.FromMinutes(5).Ticks;
            parent.Children = [anyChild, successChild];

            var root = await manager.AddAsync(parent, ct);

            await _WaitForJobAsync(store, root.Id, JobStatus.Skipped, ct);
            await _WaitForJobAsync(store, anyChild.Id, JobStatus.Skipped, ct);
            await _WaitForJobAsync(store, successChild.Id, JobStatus.Skipped, ct);
            MaxLatenessTestModule.Invocations(onAny).Should().Be(0);
            MaxLatenessTestModule.Invocations(onSuccess).Should().Be(0);
        }

        // A workflow that only its deadline can end: the store's deadline queries have to find and claim it.
        {
            var builder = JobWorkflow
                .Named("lateness-deadline")
                .Deadline(TimeSpan.FromMilliseconds(200))
                .Start(
                    new LatenessArgs(Guid.NewGuid().ToString("N")),
                    _Now().AddMinutes(30),
                    new JobOptions { Retries = 0 }
                );
            var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);

            var run = await Eventually.UntilAsync(
                probeCt => scheduler.GetWorkflowAsync(workflowId, probeCt),
                r => r is not null && r.Status != JobWorkflowStatus.Running,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );

            run!.Status.Should().Be(JobWorkflowStatus.Failed);
            run.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
        }
    }

    /// <summary>
    /// What the store refuses to expire. <paramref name="services" /> must run no job background services, so the
    /// claims below are the only ones.
    /// </summary>
    public static async Task StoreProtocolScenariosAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();

        Task<Guid> ScheduleLateAsync() =>
            scheduler.ScheduleAsync(
                new LatenessArgs(Guid.NewGuid().ToString("N")),
                _Now().AddHours(-1),
                new JobOptions { Retries = 0, MaxLateness = TimeSpan.FromMinutes(5) },
                ct
            );

        async Task<(FencedRow<Guid> Row, string Holder)> ClaimAsync(Guid jobId)
        {
            var claimed = (await store.AcquireImmediateTimeJobsAsync([jobId], ct)).Single();

            return (JobsLeaseTables.TimeJob(claimed.Id, claimed.Lease.Generation), claimed.Lease.Holder!);
        }

        // Control: an unstarted late run is reported at renewal and settles as skipped.
        {
            var jobId = await ScheduleLateAsync();
            var (row, holder) = await ClaimAsync(jobId);

            (await store.RenewTimeJobLeaseAsync(row, holder, cancellationToken: ct)).LatenessExpired.Should().BeTrue();
            (await store.SettleMaxLatenessExpiredJobAsync(row, [], ct)).Should().BeTrue();
            await _WaitForJobAsync(store, jobId, JobStatus.Skipped, ct);
        }

        // Attempt history alone, with no retry charged and the due time unchanged, ends the judgement.
        {
            var jobId = await ScheduleLateAsync();
            var (row, holder) = await ClaimAsync(jobId);
            (await store.OpenTimeJobAttemptAsync(row, holder, _Now(), ct)).Should().BeTrue();

            (await store.RenewTimeJobLeaseAsync(row, holder, cancellationToken: ct)).LatenessExpired.Should().BeFalse();
            (await store.SettleMaxLatenessExpiredJobAsync(row, [], ct)).Should().BeFalse();
            (await JobsScenarioReads.ReadAsync(store, jobId, ct))!.Status.Should().Be(JobStatus.InProgress);
        }

        // A requested cancellation takes precedence over lateness.
        {
            var jobId = await ScheduleLateAsync();
            var (row, _) = await ClaimAsync(jobId);
            (await scheduler.CancelAsync(jobId, ct)).Should().BeTrue();

            (await store.SettleMaxLatenessExpiredJobAsync(row, [], ct)).Should().BeFalse();
        }

        // So does an elapsed workflow deadline.
        {
            var builder = JobWorkflow
                .Named("lateness-precedence")
                // Wide enough that the claim below always precedes it: an expired workflow cannot be claimed.
                .Deadline(TimeSpan.FromSeconds(3))
                .Start(
                    new LatenessArgs(Guid.NewGuid().ToString("N")),
                    _Now().AddHours(-1),
                    new JobOptions { Retries = 0 }
                )
                .MaxLateness(TimeSpan.FromMinutes(5));
            var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var deadlineAt = (await scheduler.GetWorkflowAsync(workflowId, ct))!.DeadlineAt!.Value;
            var (row, holder) = await ClaimAsync(workflowId);
            await Eventually.UntilAsync(
                _ => Task.FromResult(_Now()),
                now => now > deadlineAt.AddMilliseconds(100),
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(20),
                cancellationToken: ct
            );

            (await store.RenewTimeJobLeaseAsync(row, holder, cancellationToken: ct)).LatenessExpired.Should().BeFalse();
            (await store.SettleMaxLatenessExpiredJobAsync(row, [], ct)).Should().BeFalse();
            (await JobsScenarioReads.ReadAsync(store, workflowId, ct))!.Status.Should().Be(JobStatus.InProgress);
            (await scheduler.GetWorkflowAsync(workflowId, ct))!.Status.Should().Be(JobWorkflowStatus.Running);
        }

        // A descendant the caller does not name still loses its lease, or retention would wait for it to expire.
        {
            var builder = JobWorkflow
                .Start(
                    new LatenessArgs(Guid.NewGuid().ToString("N")),
                    _Now().AddHours(-1),
                    new JobOptions { Retries = 0 }
                )
                .MaxLateness(TimeSpan.FromMinutes(5));
            builder.Root.Then(new LatenessArgs(Guid.NewGuid().ToString("N")));
            var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var claimed = (await store.AcquireImmediateTimeJobsAsync([workflowId], ct)).Single();
            var child = claimed.Children.Should().ContainSingle().Subject;
            child.Lease.State.Should().Be(RowLeaseState.Active);
            var row = JobsLeaseTables.TimeJob(claimed.Id, claimed.Lease.Generation);

            (await store.SettleMaxLatenessExpiredJobAsync(row, [], ct)).Should().BeTrue();

            var skipped = await _WaitForJobAsync(store, child.Id, JobStatus.Skipped, ct);
            skipped.Lease.State.Should().Be(RowLeaseState.Revoked);
        }
    }

    /// <summary>
    /// What a reclaim does to a late run. <paramref name="services" /> must run no job background services and lease
    /// rows for only a few seconds, so a claim below lapses on its own.
    /// </summary>
    public static async Task ReclaimScenariosAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();

        Task<Guid> ScheduleLateAsync() =>
            scheduler.ScheduleAsync(
                new LatenessArgs(Guid.NewGuid().ToString("N")),
                _Now().AddHours(-1),
                new JobOptions { Retries = 1, MaxLateness = TimeSpan.FromMinutes(5) },
                ct
            );

        // A Queued claim: the row a worker holds before admitting it. Null while the row is not claimable.
        async Task<TimeJobEntity?> TryQueueAsync(Guid jobId)
        {
            TimeJobEntity? found = null;

            await foreach (var claimed in store.QueueTimedOutTimeJobsAsync(ct))
            {
                if (claimed.Id == jobId)
                {
                    found = claimed;
                }
            }

            return found;
        }

        async Task AssertSkippedUnchargedAsync(TimeJobEntity claimed)
        {
            var row = JobsLeaseTables.TimeJob(claimed.Id, claimed.Lease.Generation);

            // Admission marks the Queued row InProgress; the renewal that judges lateness follows it.
            var start = new JobExecutionState
            {
                FunctionName = claimed.Function,
                JobId = claimed.Id,
                Type = JobType.TimeJob,
                ClaimOwner = claimed.Lease.Holder!,
                ClaimGeneration = claimed.Lease.Generation,
            }.SetProperty(x => x.Status, JobStatus.InProgress);
            (await store.UpdateTimeJobAsync(start, ct)).Should().Be(1);

            var renewal = await store.RenewTimeJobLeaseAsync(row, claimed.Lease.Holder!, cancellationToken: ct);

            renewal.LatenessExpired.Should().BeTrue();
            (await store.SettleMaxLatenessExpiredJobAsync(row, [], ct)).Should().BeTrue();
            var job = await _WaitForJobAsync(store, claimed.Id, JobStatus.Skipped, ct);
            job.RetryCount.Should().Be(0);
            (await store.GetTimeJobAttemptsAsync(claimed.Id, ct)).Should().BeEmpty();
        }

        // The owner of a Queued row dies before admitting it: released uncharged, still judged.
        {
            var jobId = await ScheduleLateAsync();
            var first = await TryQueueAsync(jobId);
            first.Should().NotBeNull();

            await store.ReleaseDeadNodeTimeJobResourcesAsync(first!.Lease.Holder!, ct);

            var second = await TryQueueAsync(jobId);
            second.Should().NotBeNull();
            second!.RetryCount.Should().Be(0);
            await AssertSkippedUnchargedAsync(second);
        }

        // The lease of a Queued row lapses before admission: claimed again uncharged, still judged.
        {
            var jobId = await ScheduleLateAsync();
            var first = await TryQueueAsync(jobId);
            first.Should().NotBeNull();

            var second = await Eventually.UntilAsync(
                _ => TryQueueAsync(jobId),
                claimed => claimed is not null,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(200),
                cancellationToken: ct
            );

            second!.Lease.Generation.Should().BeGreaterThan(first!.Lease.Generation);
            await AssertSkippedUnchargedAsync(second);
        }

        // Control: a run lost while InProgress is charged a retry, so it stays runnable however late it is.
        {
            var jobId = await ScheduleLateAsync();
            (await store.AcquireImmediateTimeJobsAsync([jobId], ct)).Should().ContainSingle();

            var released = await Eventually.UntilAsync(
                async probeCt =>
                {
                    await store.ReclaimStalledTimeJobsAsync(probeCt);

                    return await JobsScenarioReads.ReadAsync(store, jobId, probeCt);
                },
                job => job?.Status == JobStatus.Idle,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(200),
                cancellationToken: ct
            );
            released!.RetryCount.Should().Be(1);

            var claimed = (await store.AcquireImmediateTimeJobsAsync([jobId], ct)).Single();
            var row = JobsLeaseTables.TimeJob(claimed.Id, claimed.Lease.Generation);

            (await store.RenewTimeJobLeaseAsync(row, claimed.Lease.Holder!, cancellationToken: ct))
                .LatenessExpired.Should()
                .BeFalse();
            (await store.SettleMaxLatenessExpiredJobAsync(row, [], ct)).Should().BeFalse();
        }
    }

    /// <summary>
    /// The store's clock decides lateness. <paramref name="services" /> must run on a clock one hour behind the store.
    /// </summary>
    public static async Task SlowWorkerClockScenarioAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();
        var correlation = Guid.NewGuid().ToString("N");

        // Three hours late by the store, two by this worker: only the store's reading exceeds the window.
        var jobId = await scheduler.ScheduleAsync(
            new LatenessArgs(correlation),
            _Now().AddHours(-3),
            new JobOptions { MaxLateness = TimeSpan.FromMinutes(150) },
            ct
        );

        await _WaitForJobAsync(store, jobId, JobStatus.Skipped, ct);
        MaxLatenessTestModule.Invocations(correlation).Should().Be(0);
    }

    // A past-due run settles as DueDone when the fallback sweep claims it before immediate dispatch does.
    private static async Task _WaitForSuccessAsync(IJobPersistenceProvider store, Guid jobId, CancellationToken ct)
    {
        await Eventually.UntilAsync(
            probeCt => JobsScenarioReads.ReadAsync(store, jobId, probeCt),
            j => j?.Status is JobStatus.Succeeded or JobStatus.DueDone,
            timeout: _WaitBudget,
            interval: TimeSpan.FromMilliseconds(25),
            cancellationToken: ct
        );
    }

    private static async Task<TimeJobEntity> _WaitForJobAsync(
        IJobPersistenceProvider store,
        Guid jobId,
        JobStatus expected,
        CancellationToken ct
    )
    {
        var job = await Eventually.UntilAsync(
            probeCt => JobsScenarioReads.ReadAsync(store, jobId, probeCt),
            j => j is not null && j.Status == expected,
            timeout: _WaitBudget,
            interval: TimeSpan.FromMilliseconds(25),
            cancellationToken: ct
        );
        job.Should().NotBeNull();
        job!.Status.Should().Be(expected);

        return job;
    }
}

/// <summary>A worker clock that disagrees with the store's by a fixed offset.</summary>
public sealed class BehindStoreTimeProvider(TimeSpan offset) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + offset;
}

public sealed record LatenessArgs(string Correlation);

public sealed class MaxLatenessTestModule : IJobsModule
{
    public const string Function = "tests.lateness.standard";

    private static readonly ConcurrentDictionary<string, int> _Invocations = new(StringComparer.Ordinal);

    public static int Invocations(string correlation) => _Invocations.GetValueOrDefault(correlation);

    public static void Register(JobsCatalogBuilder catalog)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [Function] = new()
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    MaxConcurrency = 0,
                    JobType = typeof(LatenessJob),
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider.GetRequestAsync<LatenessArgs>(ctx, ct).ConfigureAwait(false)
                        )!;
                        _Invocations.AddOrUpdate(args.Correlation, 1, static (_, count) => count + 1);

                        return Result.Success;
                    },
                },
            }
        );

        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [Function] = new(Function, typeof(LatenessArgs), string.Empty, JobPriority.Normal, 0),
            }
        );
    }

    public sealed class LatenessJob : IJob<LatenessArgs>
    {
        public ValueTask<Result> ExecuteAsync(JobContext<LatenessArgs> context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }
}
