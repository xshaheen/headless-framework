// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class JobWorkflowTestHarnessTests : TestBase
{
    private sealed record ReserveArgs(string OrderId);

    private sealed record CaptureArgs(string OrderId);

    private sealed record LineArgs(string Sku, decimal Price);

    private sealed record SummaryArgs(string OrderId);

    private sealed record ReservationResult(string HoldId);

    private sealed record LineSubtotal(string Sku, decimal Amount);

    private sealed record CheckpointCursor(int NextIndex);

    private static readonly JobStepKey<ReservationResult> _ReserveKey = new("orders.reserve", "v1");
    private static readonly JobStepKey<LineSubtotal> _LineKey = new("orders.line", "v1");
    private static readonly JobCheckpointKey<CheckpointCursor> _CursorKey = new("cursor", "v1");

    [Fact]
    public async Task should_run_sequential_workflow_with_typed_step_result_and_stubs()
    {
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.reserve", (ctx, _) =>
            {
                ctx.SetResult(_ReserveKey, new ReservationResult($"real-{ctx.Request.OrderId}"));
                return ValueTask.CompletedTask;
            })
            .AddJob<CaptureArgs>("orders.capture", (_, _) => ValueTask.CompletedTask)
            .Build();

        ReservationResult? observed = null;
        harness.Stub(_ReserveKey, (_, _) => ValueTask.FromResult(new ReservationResult("stub-hold-42")));
        harness.Stub("capture", async (ctx, ct) =>
        {
            var prior = await ctx.GetStepResultAsync(_ReserveKey, ct);
            prior.TryGetValue(out observed).Should().BeTrue();
        });

        var builder = JobWorkflow.Named("order-flow").Start(new ReserveArgs("ord-1"));
        builder.Root.Named(_ReserveKey).Then(new CaptureArgs("ord-1")).Named("capture");
        var workflow = builder.Build();

        var workflowId = await harness.Scheduler.EnqueueAsync(workflow, AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        var run = await harness.GetWorkflowAsync(workflowId, AbortToken);
        run.Should().NotBeNull();
        run!.Status.Should().Be(JobWorkflowStatus.Succeeded);
        observed.Should().Be(new ReservationResult("stub-hold-42"));
        harness.InvocationCount(_ReserveKey).Should().Be(1);
        harness.InvocationCount("capture").Should().Be(1);
        harness.Invocations.Should().HaveCount(2);
        harness.Invocations[0].WasStubbed.Should().BeTrue();
        harness.Invocations[1].WasStubbed.Should().BeTrue();
    }

    [Fact]
    public async Task should_support_typed_fan_out_branch_stubs_by_label_and_id_and_ordered_join_results()
    {
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.start", (_, _) => ValueTask.CompletedTask)
            .AddJob<LineArgs>("orders.price-line", (ctx, _) =>
            {
                ctx.SetResult(_LineKey, new LineSubtotal(ctx.Request.Sku, ctx.Request.Price));
                return ValueTask.CompletedTask;
            })
            .AddJob<SummaryArgs>("orders.summarize", (_, _) => ValueTask.CompletedTask)
            .Build();

        var builder = JobWorkflow.Named("fanout-flow").Start(new ReserveArgs("ord-2"));
        builder
            .Root.FanOut(_LineKey, branches =>
            {
                branches.Add(new LineArgs("SKU-A", 10m), b => b.Named("line-a"));
                branches.Add(new LineArgs("SKU-B", 20m), b => b.Named("line-b"));
            })
            .Join(new SummaryArgs("ord-2"), JoinPolicy.AllSucceeded)
            .Named("join-summary");
        var workflow = builder.Build();

        var workflowId = await harness.Scheduler.EnqueueAsync(workflow, AbortToken);
        var steps = await harness.GetWorkflowStepsAsync(workflowId, AbortToken);
        var branchB = steps.Single(s => string.Equals(s.StepName, "line-b", StringComparison.Ordinal));

        // Override only branch B by label + branch ID; branch A runs its real handler.
        harness.Stub("line-b", branchB.Id, (ctx, _) =>
        {
            ctx.SetResult(_LineKey, new LineSubtotal("SKU-B", 99m));
            return ValueTask.CompletedTask;
        });

        IReadOnlyList<JobJoinBranchResult<LineSubtotal>>? joinResults = null;
        harness.Stub("join-summary", async (ctx, ct) =>
        {
            joinResults = await ctx.GetJoinBranchResultsAsync(_LineKey, ct);
        });

        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        var run = await harness.GetWorkflowAsync(workflowId, AbortToken);
        run!.Status.Should().Be(JobWorkflowStatus.Succeeded);

        joinResults.Should().NotBeNull();
        joinResults!.Should().HaveCount(2);
        joinResults.Select(x => x.Id).Should().BeInAscendingOrder();
        joinResults
            .Single(x => string.Equals(x.Label, "line-a", StringComparison.Ordinal))
            .Value.Should()
            .Be(new LineSubtotal("SKU-A", 10m));
        joinResults
            .Single(x => string.Equals(x.Label, "line-b", StringComparison.Ordinal))
            .Value.Should()
            .Be(new LineSubtotal("SKU-B", 99m));

        harness.InvocationCount(_LineKey).Should().Be(2);
        harness.InvocationCount("line-b", branchB.Id).Should().Be(1);
    }

    [Fact]
    public async Task should_preserve_checkpoints_across_simulated_crash_and_reclaim_and_clear_on_success()
    {
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.chunked", (_, _) => ValueTask.CompletedTask)
            .Build();

        var attemptSeen = 0;
        CheckpointCursor? resumedCursor = null;
        harness.StubFunction("orders.chunked", async (ctx, ct) =>
        {
            attemptSeen++;
            var existing = await ctx.GetCheckpointAsync(_CursorKey, ct);
            if (attemptSeen == 1)
            {
                existing.Availability.Should().Be(JobValueAvailability.Missing);
                await ctx.SaveCheckpointAsync(_CursorKey, new CheckpointCursor(5), ct);
                harness.SimulateCrash(ctx);
            }

            existing.TryGetValue(out resumedCursor).Should().BeTrue();
        });

        var jobId = await harness.Scheduler.EnqueueAsync(
            new ReserveArgs("ord-3"),
            new JobOptions { Retries = 2 },
            AbortToken
        );

        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        // Simulated crash left the row InProgress until lease expiry.
        var crashed = await harness.GetTimeJobAsync(jobId, AbortToken);
        crashed!.Status.Should().Be(JobStatus.InProgress);
        harness.InvocationCount(jobId).Should().Be(1);

        // Advance past default 5-minute LeaseDuration to trigger reclaim and re-execution.
        await harness.AdvanceClockAsync(TimeSpan.FromMinutes(6), cancellationToken: AbortToken);

        var finished = await harness.GetTimeJobAsync(jobId, AbortToken);
        finished!.Status.Should().Be(JobStatus.DueDone);
        resumedCursor.Should().Be(new CheckpointCursor(5));
        harness.InvocationCount(jobId).Should().Be(2);
    }

    [Fact]
    public async Task should_advance_clock_for_in_process_workflow_step_retry_and_respect_fatal_fail()
    {
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.flaky", (_, _) => ValueTask.CompletedTask)
            .AddJob<CaptureArgs>("orders.fatal", (_, _) => ValueTask.CompletedTask)
            .Build();

        var flakyAttempts = 0;
        harness.Stub("flaky", (_, _) =>
        {
            flakyAttempts++;
            if (flakyAttempts == 1)
            {
                throw new TimeoutException("transient");
            }

            return ValueTask.CompletedTask;
        });
        harness.Stub("fatal", (ctx, _) =>
        {
            ctx.Fail("permanent business refusal");
            return ValueTask.CompletedTask;
        });

        var builder = JobWorkflow
            .Named("retry-and-fail")
            .Start(new ReserveArgs("ord-4"), new JobOptions { Retries = 2, RetryIntervals = [10, 20] });
        builder
            .Root.Named("flaky")
            .Then(new CaptureArgs("ord-4"), new JobOptions { Retries = 3, RetryIntervals = [1, 1, 1] })
            .Named("fatal");
        var workflow = builder.Build();

        var workflowId = await harness.Scheduler.EnqueueAsync(workflow, AbortToken);

        // Attempt 1 of flaky fails and parks on a 10s retry timer.
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        harness.InvocationCount("flaky").Should().Be(1);
        harness.InvocationCount("fatal").Should().Be(0);

        // Advancing 10s wakes flaky's retry, which succeeds, runs fatal once (no retries!), and fails the workflow.
        await harness.AdvanceClockAsync(TimeSpan.FromSeconds(10), cancellationToken: AbortToken);

        var run = await harness.GetWorkflowAsync(workflowId, AbortToken);
        run!.Status.Should().Be(JobWorkflowStatus.Failed);
        harness.InvocationCount("flaky").Should().Be(2);
        harness.InvocationCount("fatal").Should().Be(1);
    }

    [Fact]
    public async Task should_step_chronologically_across_multiple_retry_deadlines_in_one_advance()
    {
        var observedTimes = new List<DateTimeOffset>();

        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.multi-retry", (_, _) => ValueTask.CompletedTask)
            .Build();

        var startTime = harness.Clock.GetUtcNow();
        harness.StubFunction("orders.multi-retry", async (_, ct) =>
        {
            await Task.Yield();
            observedTimes.Add(harness.Clock.GetUtcNow());
            if (observedTimes.Count < 3)
            {
                throw new TimeoutException("transient");
            }
        });

        var jobId = await harness.Scheduler.EnqueueAsync(
            new ReserveArgs("ord-5"),
            new JobOptions { Retries = 2, RetryIntervals = [10, 20] },
            AbortToken
        );

        // Attempt 1 runs at t = 0 and schedules attempt 2 at t + 10s.
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        observedTimes.Should().Equal([startTime]);

        // A single 30s advance must step to t + 10s (attempt 2, schedules attempt 3 for t + 30s) and then to t + 30s!
        await harness.AdvanceClockAsync(TimeSpan.FromSeconds(30), cancellationToken: AbortToken);

        var job = await harness.GetTimeJobAsync(jobId, AbortToken);
        job!.Status.Should().BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
        observedTimes.Should().Equal([startTime, startTime.AddSeconds(10), startTime.AddSeconds(30)]);
    }

    [Fact]
    public async Task should_release_claimed_work_when_max_steps_is_exceeded_so_next_run_finishes()
    {
        Guid? secondJobId = null;

        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.step1", (_, _) => ValueTask.CompletedTask)
            .AddJob<CaptureArgs>("orders.step2", (_, _) => ValueTask.CompletedTask)
            .Build();

        harness.StubFunction("orders.step1", async (_, ct) =>
        {
            secondJobId = await harness.Scheduler.EnqueueAsync(new CaptureArgs("ord-6"), ct);
        });

        await harness.Scheduler.EnqueueAsync(new ReserveArgs("ord-6"), AbortToken);

        // Step 1 claims and runs step1 (which enqueues step2). Step 2 claims step2, exceeds maxSteps=1, and releases it.
        var act = () => harness.RunUntilIdleAsync(maxSteps: 1, cancellationToken: AbortToken);
        await act.Should().ThrowAsync<TimeoutException>();

        secondJobId.Should().NotBeNull();
        var step2 = await harness.GetTimeJobAsync(secondJobId!.Value, AbortToken);
        step2!.Status.Should().Be(JobStatus.Idle);

        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        var finished = await harness.GetTimeJobAsync(secondJobId.Value, AbortToken);
        finished!.Status.Should().BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
    }

    [Fact]
    public async Task should_persist_step_result_on_terminate_succeeded_and_discard_on_terminate_skipped_or_scope_dispose_fault()
    {
        var disposeFault = false;
        await using var harness = JobWorkflowTestHarness
            .Create()
            .ConfigureServices(services =>
            {
                services.AddScoped(_ => new ThrowingDisposable(() => disposeFault));
            })
            .AddJob<ScopeFaultJob, ReserveArgs>("orders.term")
            .AddJob<CaptureArgs>("orders.reader", (_, _) => ValueTask.CompletedTask)
            .Build();

        JobStepResult<ReservationResult>? observed = null;
        harness.Stub(_ReserveKey, ValueTask (ctx, _) =>
        {
            ctx.SetResult(_ReserveKey, new ReservationResult("early-ok"));
            throw new TerminateExecutionException(JobStatus.Succeeded, "done early");
        });
        harness.Stub("reader", async (ctx, ct) =>
        {
            observed = await ctx.GetStepResultAsync(_ReserveKey, ct);
        });

        var wf1 = JobWorkflow.Named("term-succeeded").Start(new ReserveArgs("ord-7"));
        wf1.Root.Named(_ReserveKey).Then(new CaptureArgs("ord-7")).Named("reader");
        var wf1Id = await harness.Scheduler.EnqueueAsync(wf1.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        (await harness.GetWorkflowAsync(wf1Id, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Succeeded);
        observed!.TryGetValue(out var earlyVal).Should().BeTrue();
        earlyVal.Should().Be(new ReservationResult("early-ok"));

        // TerminateExecutionException(Skipped) must discard buffered result.
        harness.Stub(_ReserveKey, ValueTask (ctx, _) =>
        {
            ctx.SetResult(_ReserveKey, new ReservationResult("must-discard"));
            throw new TerminateExecutionException(JobStatus.Skipped, "skipped");
        });

        var wf2 = JobWorkflow.Named("term-skipped").Start(new ReserveArgs("ord-8"));
        wf2.Root.Named(_ReserveKey).Then(new CaptureArgs("ord-8")).Named("reader");
        var wf2Id = await harness.Scheduler.EnqueueAsync(wf2.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        var wf2Steps = await harness.GetWorkflowStepsAsync(wf2Id, AbortToken);
        var wf2Root = wf2Steps.Single(x => x.Id == wf2Id);
        var wf2Reader = wf2Steps.Single(x => x.Id != wf2Id);
        wf2Root.Status.Should().Be(JobStatus.Skipped);

        var store = harness.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var skippedRead = await store.ReadWorkflowStepResultAsync(
            wf2Id,
            wf2Reader.Id,
            callerTenantId: null,
            rejectCrossTenant: false,
            _ReserveKey.Name,
            AbortToken
        );
        skippedRead.Authorized.Should().BeTrue();
        skippedRead.Payload.Should().BeNull();

        // Scope disposal failure must discard buffered result and settle Failed (runs real DI-scoped ScopeFaultJob).
        harness.ClearStubs();
        disposeFault = true;

        var wf3 = JobWorkflow.Named("dispose-fault").Start(new ReserveArgs("ord-9"));
        wf3.Root.Named(_ReserveKey).Then(new CaptureArgs("ord-9")).Named("reader");
        var wf3Id = await harness.Scheduler.EnqueueAsync(wf3.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        var wf3Steps = await harness.GetWorkflowStepsAsync(wf3Id, AbortToken);
        var wf3Root = wf3Steps.Single(x => x.Id == wf3Id);
        var wf3Reader = wf3Steps.Single(x => x.Id != wf3Id);
        wf3Root.Status.Should().Be(JobStatus.Failed);

        var failedRead = await store.ReadWorkflowStepResultAsync(
            wf3Id,
            wf3Reader.Id,
            callerTenantId: null,
            rejectCrossTenant: false,
            _ReserveKey.Name,
            AbortToken
        );
        failedRead.Authorized.Should().BeTrue();
        failedRead.Payload.Should().BeNull();
    }

    private sealed class ScopeFaultJob(ThrowingDisposable disposable) : IJob<ReserveArgs>
    {
        public ValueTask ExecuteAsync(JobContext<ReserveArgs> context, CancellationToken cancellationToken)
        {
            _ = disposable;
            context.SetResult(_ReserveKey, new ReservationResult("discard-on-dispose"));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingDisposable(Func<bool> shouldThrow) : IDisposable
    {
        public void Dispose()
        {
            if (shouldThrow())
            {
                throw new InvalidOperationException("scope disposal failed");
            }
        }
    }

    [Fact]
    public async Task should_renew_leases_during_long_in_process_retry_and_drain_starting_instant_on_advance()
    {
        var observedTimes = new List<DateTimeOffset>();

        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.long-retry", (_, _) => ValueTask.CompletedTask)
            .AddJob<CaptureArgs>("orders.after", (_, _) => ValueTask.CompletedTask)
            .Build();

        var startTime = harness.Clock.GetUtcNow();
        var rootAttempts = 0;
        harness.Stub("long-retry", (_, _) =>
        {
            rootAttempts++;
            observedTimes.Add(harness.Clock.GetUtcNow());
            if (rootAttempts == 1)
            {
                throw new TimeoutException("transient");
            }

            return ValueTask.CompletedTask;
        });

        // Workflow root with a 6-minute in-process retry exceeds the default 5-minute lease; lease renewal must keep
        // it alive so attempt 2 runs at t+360s as Succeeded rather than being reclaimed early at t+300s.
        var builder = JobWorkflow
            .Named("long-retry-wf")
            .Start(new ReserveArgs("ord-10"), new JobOptions { Retries = 1, RetryIntervals = [360] });
        builder.Root.Named("long-retry").Then(new CaptureArgs("ord-10")).Named("after");
        var workflowId = await harness.Scheduler.EnqueueAsync(builder.Build(), AbortToken);

        // Call AdvanceClockAsync directly without a prior RunUntilIdleAsync: must drain t=0 first, renew leases,
        // and execute attempt 2 at exact t+360s.
        await harness.AdvanceClockAsync(TimeSpan.FromMinutes(6), cancellationToken: AbortToken);

        var run = await harness.GetWorkflowAsync(workflowId, AbortToken);
        run!.Status.Should().Be(JobWorkflowStatus.Succeeded);

        var rootRow = await harness.GetTimeJobAsync(workflowId, AbortToken);
        rootRow!.Status.Should().Be(JobStatus.Succeeded);
        observedTimes.Should().Equal([startTime, startTime.AddMinutes(6)]);
    }

    [Fact]
    public async Task should_not_report_idle_while_alongside_child_is_running_and_parent_is_parked_on_retry()
    {
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.parent", (_, _) => ValueTask.CompletedTask)
            .AddJob<CaptureArgs>("orders.child", (_, _) => ValueTask.CompletedTask)
            .Build();

        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentAttempts = 0;

        harness.StubFunction("orders.parent", (_, _) =>
        {
            parentAttempts++;
            if (parentAttempts == 1)
            {
                throw new TimeoutException("parent-retry");
            }

            return ValueTask.CompletedTask;
        });
        harness.StubFunction("orders.child", async (_, ct) =>
        {
            childStarted.TrySetResult();
            await releaseChild.Task.WaitAsync(ct);
        });

        var root = new TimeJobEntity
        {
            Function = "orders.parent",
            ContractVersion = JobContract.InitialVersion,
            ExecutionTime = harness.Clock.GetUtcNow().UtcDateTime,
            Retries = 1,
            RetryIntervals = [30],
        };
        root.Children.Add(
            new TimeJobEntity
            {
                Function = "orders.child",
                ContractVersion = JobContract.InitialVersion,
                RunCondition = RunCondition.InProgress,
            }
        );
        await harness.TimeJobs.AddAsync(root, AbortToken);

        var idleTask = harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        await childStarted.Task.WaitAsync(AbortToken);

        // Parent is now parked on its 30s retry while the InProgress child is still blocked; RunUntilIdleAsync must wait.
        idleTask.IsCompleted.Should().BeFalse();

        releaseChild.TrySetResult();
        await idleTask;

        // Now advance 30s so parent finishes its retry.
        await harness.AdvanceClockAsync(TimeSpan.FromSeconds(30), cancellationToken: AbortToken);
        (await harness.GetTimeJobAsync(root.Id, AbortToken))!.Status.Should().Be(JobStatus.Succeeded);
    }

    [Fact]
    public async Task should_release_partially_acquired_mixed_batch_when_cancelled_mid_claim()
    {
        using var cancelMidClaim = new CancellationTokenSource();
        var cancelledOnce = 0;

        await using var harness = JobWorkflowTestHarness
            .Create()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IJobStateObserver>(
                    new CancelOnQueuedCronObserver(() =>
                    {
                        if (Interlocked.Exchange(ref cancelledOnce, 1) == 0)
                        {
                            cancelMidClaim.Cancel();
                        }
                    })
                );
            })
            .AddJob<ReserveArgs>("orders.time", (_, _) => ValueTask.CompletedTask)
            .AddJob("orders.cron", (_, _) => ValueTask.CompletedTask)
            .Build();

        var cronId = Guid.NewGuid();
        var store = harness.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        await store.InsertCronJobsAsync(
            [
                new CronJobEntity
                {
                    Id = cronId,
                    Function = "orders.cron",
                    ContractVersion = JobContract.InitialVersion,
                    Expression = "0 0 1 1 *",
                },
            ],
            AbortToken
        );
        var occId = Guid.NewGuid();
        await store.InsertCronJobOccurrencesAsync(
            [
                new CronJobOccurrenceEntity<CronJobEntity>
                {
                    Id = occId,
                    CronJobId = cronId,
                    Function = "orders.cron",
                    ContractVersion = JobContract.InitialVersion,
                    ExecutionTime = harness.Clock.GetUtcNow().UtcDateTime,
                },
            ],
            AbortToken
        );

        var timeJobId = await harness.Scheduler.EnqueueAsync(new ReserveArgs("ord-11"), AbortToken);

        // First RunUntilIdleAsync is cancelled mid-claim right after the cron occurrence transitions to Queued.
        var actCancelled = () => harness.RunUntilIdleAsync(cancellationToken: cancelMidClaim.Token);
        await actCancelled.Should().ThrowAsync<OperationCanceledException>();

        // The cron occurrence must have been released back to Idle, so an immediate resume runs BOTH jobs.
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        (await harness.GetTimeJobAsync(timeJobId, AbortToken))!
            .Status.Should()
            .BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
        var occ = (await store.GetAllCronJobOccurrencesAsync(x => x.Id == occId, AbortToken)).Single();
        occ.Status.Should().BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
    }

    private sealed class CancelOnQueuedCronObserver(Action onQueued) : IJobStateObserver
    {
        public void OnStateChanged(JobStateTransition transition)
        {
            if (transition.Type == JobType.CronJobOccurrence && transition.Status == JobStatus.Queued)
            {
                onQueued();
            }
        }
    }

    [Fact]
    public async Task should_safely_replay_idempotent_external_side_effect_after_crash_before_checkpoint()
    {
        // External ledger keyed by deterministic (jobId, page) operation ID so replayed page 2 is idempotent.
        var committedLedger = new Dictionary<string, int>(StringComparer.Ordinal);
        var totalExternalCalls = 0;
        var crashedOnce = false;

        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.import-pages", (_, _) => ValueTask.CompletedTask)
            .Build();

        harness.StubFunction("orders.import-pages", async (ctx, ct) =>
        {
            var cp = await ctx.GetCheckpointAsync(_CursorKey, ct);
            var startPage = cp.TryGetValue(out var existing) ? existing.NextIndex : 1;

            for (var page = startPage; page <= 3; page++)
            {
                // Commit external side effect idempotently under stable operation ID derived from ctx.Id + page.
                totalExternalCalls++;
                var opKey = $"{ctx.Id:D}:page-{page}";
                committedLedger.TryAdd(opKey, page);

                // Crash right AFTER committing page 2 externally and BEFORE saving page 2's checkpoint.
                if (page == 2 && !crashedOnce)
                {
                    crashedOnce = true;
                    harness.SimulateCrash(ctx);
                }

                await ctx.SaveCheckpointAsync(_CursorKey, new CheckpointCursor(page + 1), ct);
            }
        });

        var jobId = await harness.Scheduler.EnqueueAsync(
            new ReserveArgs("batch-1"),
            new JobOptions { Retries = 2 },
            AbortToken
        );

        // Attempt 1 commits pages 1 and 2, checkpoints page 1, and crashes before checkpointing page 2.
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        committedLedger.Keys.Should().HaveCount(2);

        // Reclaim after lease expiry: attempt 2 resumes at page 2 (replays page 2 idempotently) and finishes page 3.
        await harness.AdvanceClockAsync(TimeSpan.FromMinutes(6), cancellationToken: AbortToken);

        var finished = await harness.GetTimeJobAsync(jobId, AbortToken);
        finished!.Status.Should().BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
        committedLedger
            .Keys.Should()
            .HaveCount(3, "idempotent replay of page 2 must not duplicate external ledger entries");
        totalExternalCalls
            .Should()
            .Be(4, "pages 1,2 on attempt 1 + idempotent replay of page 2 and page 3 on attempt 2");

        // Checkpoints must be cleared atomically on success.
        var store = harness.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, jobId, _CursorKey.Name, AbortToken))
            .Should()
            .BeNull();
    }
}
