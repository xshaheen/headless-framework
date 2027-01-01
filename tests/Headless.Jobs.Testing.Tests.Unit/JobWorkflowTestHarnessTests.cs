// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using System.Text.Json.Serialization.Metadata;
using Headless.Jobs;
using Headless.Jobs.Testing;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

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
                return ValueTask.FromResult(Result.Success);
            })
            .AddJob<CaptureArgs>("orders.capture", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        ReservationResult? observed = null;
        harness.Stub(_ReserveKey, (_, _) => ValueTask.FromResult(new ReservationResult("stub-hold-42")));
        harness.Stub("capture", async (ctx, ct) =>
        {
            var prior = await ctx.GetStepResultAsync(_ReserveKey, ct);
            prior.TryGetValue(out observed).Should().BeTrue();

            return Result.Success;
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
    public async Task should_report_a_late_workflow_as_skipped_without_running_a_step()
    {
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.reserve", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CaptureArgs>("orders.capture", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        var builder = JobWorkflow
            .Named("order-flow")
            .Start(new ReserveArgs("ord-1"), harness.Clock.GetUtcNow().AddHours(-1))
            .MaxLateness(TimeSpan.FromMinutes(5));
        builder.Root.Then(new CaptureArgs("ord-1"));

        var workflowId = await harness.Scheduler.EnqueueAsync(builder.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        var run = await harness.GetWorkflowAsync(workflowId, AbortToken);
        run!.Status.Should().Be(JobWorkflowStatus.Skipped);
        run.EndReason.Should().Be(JobWorkflowEndReason.MaxLateness);
        harness.Invocations.Should().BeEmpty();
        (await harness.GetSkippedWorkflowStepsAsync(workflowId, AbortToken)).Should().HaveCount(2);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    public async Task should_run_an_inline_job_that_states_no_policy_under_the_harness_default(
        bool setDefault,
        int expectedAttempts
    )
    {
        var attempts = 0;
        await using var harness = JobWorkflowTestHarness
            .Create()
            .ConfigureJobs(jobs =>
            {
                if (setDefault)
                {
                    jobs.DefaultFailurePolicy(policy => policy.Immediate(2));
                }
            })
            .AddJob<ReserveArgs>("orders.reserve", (_, _) =>
            {
                attempts++;
                throw new InvalidOperationException("reserve failed");
            })
            .Build();

        await harness.Scheduler.EnqueueAsync(new ReserveArgs("ord-1"), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        attempts.Should().Be(expectedAttempts);
    }

    [Fact]
    public async Task should_pass_startup_validation_when_every_argument_type_has_json_metadata()
    {
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.reserve", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        var validate = () => harness.ValidateStartupAsync(AbortToken);

        await validate.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_name_every_argument_type_that_has_no_json_metadata()
    {
        // An empty resolver is what a trimmed or native AOT host has for a type no context declares.
        await using var harness = JobWorkflowTestHarness
            .Create()
            .ConfigureJobs(jobs =>
                jobs.ConfigureRequestJsonOptions(json => json.TypeInfoResolver = JsonTypeInfoResolver.Combine())
            )
            .AddJob<ReserveArgs>("orders.reserve", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CaptureArgs>("orders.capture", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        var validate = () => harness.ValidateStartupAsync(AbortToken);

        var error = (await validate.Should().ThrowExactlyAsync<InvalidOperationException>()).Which;
        error
            .Message.Should()
            .ContainAll(
                nameof(ReserveArgs),
                "orders.reserve",
                nameof(CaptureArgs),
                "orders.capture",
                "ConfigureRequestJsonOptions",
                "JsonSerializerContext"
            );
    }

    [Fact]
    public async Task should_fail_startup_validation_for_an_option_validated_on_start()
    {
        await using var harness = JobWorkflowTestHarness
            .Create()
            .ConfigureServices(services =>
                services.AddOptions<CarrierOptions>().Validate(_ => false, "carrier is required").ValidateOnStart()
            )
            .Build();

        var validate = () => harness.ValidateStartupAsync(AbortToken);

        var error = (await validate.Should().ThrowExactlyAsync<OptionsValidationException>()).Which;
        error.OptionsType.Should().Be<CarrierOptions>();
    }

    [Fact]
    public async Task should_refuse_startup_validation_on_a_disposed_harness()
    {
        var harness = JobWorkflowTestHarness.Create().Build();
        await harness.DisposeAsync();

        var validate = () => harness.ValidateStartupAsync(AbortToken);

        await validate.Should().ThrowExactlyAsync<ObjectDisposedException>();
    }

    [Fact]
    public void should_refuse_a_module_job_that_states_no_policy()
    {
        var builder = JobWorkflowTestHarness.Create().ConfigureJobs(jobs => jobs.AddModule<UndecidedJobsModule>());

        var build = () => builder.Build();

        build.Should().Throw<InvalidOperationException>().WithMessage("*no failure policy: 'orders.undecided'*");
    }

    private sealed class CarrierOptions;

    private sealed class UndecidedJobsModule : IJobsModule
    {
        private UndecidedJobsModule() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog)
        {
            catalog.AddFunctions(
                new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                {
                    ["orders.undecided"] = new()
                    {
                        CronExpression = string.Empty,
                        Priority = JobPriority.Normal,
                        Delegate = static (_, _, _) => Task.FromResult(Result.Success),
                        MaxConcurrency = 0,
                    },
                }
            );
            catalog.AddDescriptors(
                new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                {
                    ["orders.undecided"] = new("orders.undecided", null, string.Empty, JobPriority.Normal, 0),
                }
            );
        }
    }

    [Fact]
    public async Task should_support_typed_fan_out_branch_stubs_by_label_and_id_and_ordered_join_results()
    {
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.start", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<LineArgs>("orders.price-line", (ctx, _) =>
            {
                ctx.SetResult(_LineKey, new LineSubtotal(ctx.Request.Sku, ctx.Request.Price));
                return ValueTask.FromResult(Result.Success);
            })
            .AddJob<SummaryArgs>("orders.summarize", (_, _) => ValueTask.FromResult(Result.Success))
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
            return ValueTask.FromResult(Result.Success);
        });

        IReadOnlyList<JobJoinBranchResult<LineSubtotal>>? joinResults = null;
        harness.Stub("join-summary", async (ctx, ct) =>
        {
            joinResults = await ctx.GetJoinBranchResultsAsync(_LineKey, ct);

            return Result.Success;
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
            .AddJob<ReserveArgs>("orders.chunked", (_, _) => ValueTask.FromResult(Result.Success))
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

            return Result.Success;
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
            .AddJob<ReserveArgs>("orders.flaky", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CaptureArgs>("orders.fatal", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        var flakyAttempts = 0;
        harness.Stub("flaky", (_, _) =>
        {
            flakyAttempts++;
            if (flakyAttempts == 1)
            {
                throw new TimeoutException("transient");
            }

            return ValueTask.FromResult(Result.Success);
        });
        harness.Stub("fatal", (ctx, _) =>
        {
            ctx.Fail("permanent business refusal");
            return ValueTask.FromResult(Result.Success);
        });

        var builder = JobWorkflow
            .Named("retry-and-fail")
            .Start(
                new ReserveArgs("ord-4"),
                new JobOptions { Retries = 2, RetryDelays = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)] }
            );
        builder
            .Root.Named("flaky")
            .Then(
                new CaptureArgs("ord-4"),
                new JobOptions
                {
                    Retries = 3,
                    RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)],
                }
            )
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
            .AddJob<ReserveArgs>("orders.multi-retry", (_, _) => ValueTask.FromResult(Result.Success))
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

            return Result.Success;
        });

        var jobId = await harness.Scheduler.EnqueueAsync(
            new ReserveArgs("ord-5"),
            new JobOptions { Retries = 2, RetryDelays = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)] },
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
            .AddJob<ReserveArgs>("orders.step1", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CaptureArgs>("orders.step2", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        harness.StubFunction("orders.step1", async (_, ct) =>
        {
            secondJobId = await harness.Scheduler.EnqueueAsync(new CaptureArgs("ord-6"), ct);

            return Result.Success;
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
            .AddJob<CaptureArgs>("orders.reader", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        JobStepResult<ReservationResult>? observed = null;
        harness.Stub(_ReserveKey, ValueTask<Result> (ctx, _) =>
        {
            ctx.SetResult(_ReserveKey, new ReservationResult("early-ok"));
            throw new TerminateExecutionException(JobStatus.Succeeded, "done early");
        });
        harness.Stub("reader", async (ctx, ct) =>
        {
            observed = await ctx.GetStepResultAsync(_ReserveKey, ct);

            return Result.Success;
        });

        var wf1 = JobWorkflow.Named("term-succeeded").Start(new ReserveArgs("ord-7"));
        wf1.Root.Named(_ReserveKey).Then(new CaptureArgs("ord-7")).Named("reader");
        var wf1Id = await harness.Scheduler.EnqueueAsync(wf1.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        (await harness.GetWorkflowAsync(wf1Id, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Succeeded);
        observed!.TryGetValue(out var earlyVal).Should().BeTrue();
        earlyVal.Should().Be(new ReservationResult("early-ok"));

        // TerminateExecutionException(Skipped) must discard buffered result.
        harness.Stub(_ReserveKey, ValueTask<Result> (ctx, _) =>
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

        var store = harness.Services.GetRequiredService<IJobPersistenceProvider>();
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
        public ValueTask<Result> ExecuteAsync(JobContext<ReserveArgs> context, CancellationToken cancellationToken)
        {
            _ = disposable;
            context.SetResult(_ReserveKey, new ReservationResult("discard-on-dispose"));
            return ValueTask.FromResult(Result.Success);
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
            .AddJob<ReserveArgs>("orders.long-retry", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CaptureArgs>("orders.after", (_, _) => ValueTask.FromResult(Result.Success))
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

            return ValueTask.FromResult(Result.Success);
        });

        // Workflow root with a 6-minute in-process retry exceeds the default 5-minute lease; lease renewal must keep
        // it alive so attempt 2 runs at t+360s as Succeeded rather than being reclaimed early at t+300s.
        var builder = JobWorkflow
            .Named("long-retry-wf")
            .Start(
                new ReserveArgs("ord-10"),
                new JobOptions { Retries = 1, RetryDelays = [TimeSpan.FromSeconds(360)] }
            );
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
            .AddJob<ReserveArgs>("orders.parent", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CaptureArgs>("orders.child", (_, _) => ValueTask.FromResult(Result.Success))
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

            return ValueTask.FromResult(Result.Success);
        });
        harness.StubFunction("orders.child", async (_, ct) =>
        {
            childStarted.TrySetResult();
            await releaseChild.Task.WaitAsync(ct);

            return Result.Success;
        });

        var root = new TimeJobEntity
        {
            Function = "orders.parent",
            ContractVersion = JobContract.InitialVersion,
            ScheduledAt = harness.Clock.GetUtcNow(),
            Retries = 1,
            RetryDelays = [TimeSpan.FromSeconds(30)],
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
        Guid? targetTimeJobId = null;

        await using var harness = JobWorkflowTestHarness
            .Create()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IJobStateObserver>(
                    new CancelOnQueuedJobObserver(jobId =>
                    {
                        if (jobId == targetTimeJobId && Interlocked.Exchange(ref cancelledOnce, 1) == 0)
                        {
                            cancelMidClaim.Cancel();
                        }
                    })
                );
            })
            .AddJob<ReserveArgs>("orders.time", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob("orders.cron", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        var overdueAt = harness.Clock.GetUtcNow().AddMinutes(-1);
        var cronId = Guid.NewGuid();
        var store = harness.Services.GetRequiredService<IJobPersistenceProvider>();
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
                new CronJobOccurrenceEntity
                {
                    Id = occId,
                    CronJobId = cronId,
                    Function = "orders.cron",
                    ContractVersion = JobContract.InitialVersion,
                    ScheduledAt = overdueAt,
                },
            ],
            AbortToken
        );

        var preClaimed = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "orders.time",
            ContractVersion = JobContract.InitialVersion,
            ScheduledAt = harness.Clock.GetUtcNow().AddMinutes(-2),
        };
        await store.AddTimeJobsAsync([preClaimed], AbortToken);
        var heldBeforeCancel = await store.QueueTimedOutTimeJobsAsync(AbortToken).SingleAsync(AbortToken);

        var timeJobId = await harness.Scheduler.ScheduleAsync(new ReserveArgs("ord-11"), overdueAt, AbortToken);
        targetTimeJobId = timeJobId;

        // First RunUntilIdleAsync is cancelled mid-claim inside RunTimedOutTickers right after timeJobId transitions
        // to Queued and before occId is claimed.
        var actCancelled = () => harness.RunUntilIdleAsync(cancellationToken: cancelMidClaim.Token);
        await actCancelled.Should().ThrowAsync<OperationCanceledException>();

        // Only the partially acquired time job from the failed claim was handed back; a separate Queued claim
        // held before the step is left untouched until explicitly released.
        (await harness.GetTimeJobAsync(timeJobId, AbortToken))!.Status.Should().Be(JobStatus.Idle);
        (await store.GetAllCronJobOccurrencesAsync(x => x.Id == occId, AbortToken))
            .Single()
            .Status.Should()
            .Be(JobStatus.Idle);
        (await harness.GetTimeJobAsync(heldBeforeCancel.Id, AbortToken))!.Status.Should().Be(JobStatus.Queued);
        await store.ReleaseAcquiredTimeJobsAsync(
            [JobsLeaseTables.TimeJob(heldBeforeCancel.Id, heldBeforeCancel.Lease.Generation)],
            heldBeforeCancel.Lease.Holder!,
            AbortToken
        );

        // The partially claimed time job was released back to Idle, so an immediate resume runs all due jobs.
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        (await harness.GetTimeJobAsync(timeJobId, AbortToken))!
            .Status.Should()
            .BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
        var occ = (await store.GetAllCronJobOccurrencesAsync(x => x.Id == occId, AbortToken)).Single();
        occ.Status.Should().BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
    }

    private sealed class CancelOnQueuedJobObserver(Action<Guid> onQueued) : IJobStateObserver
    {
        public void OnStateChanged(JobStateTransition transition)
        {
            if (transition.Type == JobType.TimeJob && transition.Status == JobStatus.Queued)
            {
                onQueued(transition.JobId);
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
            .AddJob<ReserveArgs>("orders.import-pages", (_, _) => ValueTask.FromResult(Result.Success))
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

            return Result.Success;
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
        var store = harness.Services.GetRequiredService<IJobPersistenceProvider>();
        (await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, jobId, _CursorKey.Name, AbortToken))
            .Should()
            .BeNull();
    }

    [Fact]
    public async Task should_drive_decisions_and_assert_selected_path_and_pruned_fan_out_join_subtree()
    {
        var approve = new JobDecisionPath("approve");
        var review = new JobDecisionPath("review");

        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.score", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CaptureArgs>("orders.ship", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<LineArgs>("orders.review-branch", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<SummaryArgs>("orders.review-join", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        harness.StubDecision("score", approve);

        var builder = JobWorkflow.Named("risk-routing").Start(new ReserveArgs("ord-10"));
        builder
            .Root.Named("score")
            .Decide(paths =>
            {
                paths
                    .Path(approve, p => p.Then(new CaptureArgs("ord-10")).Named("ship"))
                    .Path(review, p =>
                        p.Then(new CaptureArgs("ord-10-hold"))
                            .Named("hold")
                            .FanOut(b =>
                                b.Add(new LineArgs("check-a", 1m), n => n.Named("branch-a"))
                                    .Add(new LineArgs("check-b", 2m), n => n.Named("branch-b"))
                            )
                            .Join(new SummaryArgs("ord-10"), JoinPolicy.AllSucceeded)
                            .Named("review-join")
                            .Then(new CaptureArgs("ord-10-after"))
                            .Named("after-review-join")
                    );
            });

        var workflowId = await harness.Scheduler.EnqueueAsync(builder.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        var run = await harness.GetWorkflowAsync(workflowId, AbortToken);
        run!.Status.Should().Be(JobWorkflowStatus.Succeeded);

        var selectedByLabel = await harness.GetSelectedDecisionAsync(workflowId, "score", AbortToken);
        selectedByLabel.Should().Be(approve);
        var selectedById = await harness.GetSelectedDecisionAsync(workflowId, AbortToken);
        selectedById.Should().Be(approve);

        harness.InvocationCount("score").Should().Be(1);
        harness.InvocationCount("ship").Should().Be(1);
        harness.InvocationCount("hold").Should().Be(0);
        harness.InvocationCount("branch-a").Should().Be(0);
        harness.InvocationCount("branch-b").Should().Be(0);
        harness.InvocationCount("review-join").Should().Be(0);
        harness.InvocationCount("after-review-join").Should().Be(0);

        var scoreInvocation = harness.Invocations.Single(i =>
            string.Equals(i.StepName, "score", StringComparison.Ordinal)
        );
        scoreInvocation.SelectedDecisionPath.Should().Be("approve");
        var shipInvocation = harness.Invocations.Single(i =>
            string.Equals(i.StepName, "ship", StringComparison.Ordinal)
        );
        shipInvocation.DecisionPath.Should().Be("approve");

        var skipped = await harness.GetSkippedWorkflowStepsAsync(workflowId, AbortToken);
        skipped
            .Select(s => s.StepName)
            .Should()
            .BeEquivalentTo(["hold", "branch-a", "branch-b", "review-join", "after-review-join"]);
        skipped.Should().OnlyContain(s => !string.IsNullOrWhiteSpace(s.SkippedReason));
    }

    [Fact]
    public async Task should_support_empty_decision_path_dynamic_selector_and_decider_catch_pruning()
    {
        var proceed = new JobDecisionPath("proceed");
        var skipAll = new JobDecisionPath("skip-all");

        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.decide", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CaptureArgs>("orders.proceed", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<SummaryArgs>("orders.catch", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        // 1. Dynamic selector picks empty path -> all other paths pruned, workflow succeeds.
        harness.StubDecision("decide", (ctx, _) => ValueTask.FromResult(skipAll));

        var emptyBuilder = JobWorkflow.Named("empty-choice").Start(new ReserveArgs("ord-11"));
        emptyBuilder
            .Root.Named("decide")
            .Decide(paths =>
            {
                paths.Path(proceed, p => p.Then(new CaptureArgs("ord-11")).Named("proceed")).Path(skipAll);
            })
            .Catch(new SummaryArgs("ord-11"))
            .Named("catch");

        var workflow = emptyBuilder.Build();
        var emptyWfId = await harness.Scheduler.EnqueueAsync(workflow, AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        (await harness.GetWorkflowAsync(emptyWfId, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Succeeded);
        (await harness.GetSelectedDecisionAsync(emptyWfId, "decide", AbortToken)).Should().Be(skipAll);
        harness.InvocationCount("proceed").Should().Be(0);
        harness.InvocationCount("catch").Should().Be(0);

        var skipped = await harness.GetSkippedWorkflowStepsAsync(emptyWfId, AbortToken);
        skipped.Should().ContainSingle(s => string.Equals(s.StepName, "proceed", StringComparison.Ordinal));

        // 2. Decider fails without choosing -> Catch runs and all decision paths are pruned.
        harness.ClearStubs();
        harness.Stub("decide", (ctx, _) =>
        {
            ctx.Fail("risk engine unavailable");
            return ValueTask.FromResult(Result.Success);
        });

        var failWfId = await harness.Scheduler.EnqueueAsync(workflow, AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        (await harness.GetWorkflowAsync(failWfId, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Succeeded);
        (await harness.GetSelectedDecisionAsync(failWfId, "decide", AbortToken)).Should().BeNull();
        harness.InvocationCount("catch").Should().Be(1);
        harness.InvocationCount("proceed").Should().Be(0);
        (await harness.GetSkippedWorkflowStepsAsync(failWfId, AbortToken))
            .Should()
            .ContainSingle(s => string.Equals(s.StepName, "proceed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_persist_step_result_and_decision_atomically_discard_on_crash_and_prioritize_cancel_over_invalid_decision()
    {
        var approve = new JobDecisionPath("approve");
        var reject = new JobDecisionPath("reject");
        var unknown = new JobDecisionPath("not-declared");

        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.score", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CaptureArgs>("orders.branch", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<SummaryArgs>("orders.catch", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        // 1. Attempt 1 calls SetResult + Decide(reject) then crashes before settlement; attempt 2 picks approve and
        // persists both the step result and SelectedDecisionPath atomically on success.
        var attempts = 0;
        ReservationResult? downstreamResult = null;
        harness.Stub("score", (ctx, _) =>
        {
            attempts++;
            if (attempts == 1)
            {
                ctx.SetResult(_ReserveKey, new ReservationResult("crashed-hold"));
                ctx.Decide(reject);
                harness.SimulateCrash(ctx);
            }

            ctx.SetResult(_ReserveKey, new ReservationResult("committed-hold"));
            ctx.Decide(approve);
            return ValueTask.FromResult(Result.Success);
        });
        harness.Stub("approve-step", async (ctx, ct) =>
        {
            var res = await ctx.GetStepResultAsync(_ReserveKey, ct);
            res.TryGetValue(out downstreamResult).Should().BeTrue();

            return Result.Success;
        });

        var builder = JobWorkflow
            .Named("atomic-decision-result")
            .Start(new ReserveArgs("ord-20"), new JobOptions { Retries = 1 });
        builder
            .Root.Named(_ReserveKey)
            .Named("score")
            .Decide(paths =>
            {
                paths
                    .Path(approve, p => p.Then(new CaptureArgs("ord-20")).Named("approve-step"))
                    .Path(reject, p => p.Then(new CaptureArgs("ord-20")).Named("reject-step"));
            })
            .Catch(new SummaryArgs("ord-20"))
            .Named("catch-step");

        var wf = builder.Build();
        var wfId = await harness.Scheduler.EnqueueAsync(wf, AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        // Crash left decider InProgress with no decision or step result persisted and no path pruned yet.
        var crashedDecider = await harness.GetTimeJobAsync(wfId, AbortToken);
        crashedDecider!.Status.Should().Be(JobStatus.InProgress);
        (await harness.GetSelectedDecisionAsync(wfId, AbortToken)).Should().BeNull();
        var approveStepId = (await harness.GetWorkflowStepsAsync(wfId, AbortToken))
            .Single(static s => string.Equals(s.StepName, "approve-step", StringComparison.Ordinal))
            .Id;
        var provider = harness.Services.GetRequiredService<IJobPersistenceProvider>();
        var preRetryResult = await provider.ReadWorkflowStepResultAsync(
            wfId,
            approveStepId,
            callerTenantId: null,
            rejectCrossTenant: false,
            _ReserveKey.Name,
            AbortToken
        );
        preRetryResult.Authorized.Should().BeTrue();
        preRetryResult.ProducerStatus.Should().Be(JobStatus.InProgress);
        preRetryResult.Payload.Should().BeNull("a crashed attempt must not leak its buffered step result before retry");
        harness.InvocationCount("approve-step").Should().Be(0);
        harness.InvocationCount("reject-step").Should().Be(0);

        // Reclaim after lease expiry: retry succeeds with approve + committed-hold.
        await harness.AdvanceClockAsync(TimeSpan.FromMinutes(6), cancellationToken: AbortToken);

        (await harness.GetWorkflowAsync(wfId, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Succeeded);
        (await harness.GetSelectedDecisionAsync(wfId, "score", AbortToken)).Should().Be(approve);
        downstreamResult.Should().Be(new ReservationResult("committed-hold"));
        harness.InvocationCount("approve-step").Should().Be(1);
        harness.InvocationCount("reject-step").Should().Be(0);

        // 2. Durable cancellation requested during an InvalidDecision exit settles Cancelled (never Failed/Catch).
        harness.ClearStubs();
        harness.Stub("score", async (ctx, ct) =>
        {
            (await ctx.RequestCancellationAsync(ct)).Should().BeTrue();
            ctx.Decide(unknown);

            return Result.Success;
        });

        var cancelWfId = await harness.Scheduler.EnqueueAsync(wf, AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        var cancelledDecider = await harness.GetTimeJobAsync(cancelWfId, AbortToken);
        cancelledDecider!.Status.Should().Be(JobStatus.Cancelled);
        cancelledDecider.SelectedDecisionPath.Should().BeNull();
        harness.InvocationCount("catch-step").Should().Be(0);

        // 3. StubDecisionById, StubDecisionForFunction, and duplicate-label ambiguity on GetSelectedDecisionAsync.
        harness.ClearStubs();
        harness.StubDecisionForFunction("orders.score", reject);
        var byFnWfId = await harness.Scheduler.EnqueueAsync(wf, AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        (await harness.GetSelectedDecisionAsync(byFnWfId, "score", AbortToken)).Should().Be(reject);

        var dupLabelBuilder = JobWorkflow.Named("dup-label").Start(new ReserveArgs("ord-21"));
        dupLabelBuilder
            .Root.Named("same")
            .Decide(paths => paths.Path(approve, p => p.Then(new CaptureArgs("ord-21")).Named("same")));
        var dupLabelWfId = await harness.Scheduler.EnqueueAsync(dupLabelBuilder.Build(), AbortToken);
        harness.ClearStubs();
        harness.StubDecisionById(dupLabelWfId, approve);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        (await harness.GetSelectedDecisionAsync(dupLabelWfId, AbortToken)).Should().Be(approve);
        var ambiguous = () => harness.GetSelectedDecisionAsync(dupLabelWfId, "same", AbortToken);
        await ambiguous.Should().ThrowAsync<InvalidOperationException>();
    }

    private sealed record PaymentSignal(string TransactionId, decimal Amount);

    private static readonly JobSignalKey<PaymentSignal> _PaymentSignalKey = new("orders.payment.captured", "v1");

    [Fact]
    public async Task should_support_waits_signals_early_replies_and_clock_advance_timeouts_through_real_scheduler()
    {
        PaymentSignal? observed = null;
        var timedOutCaught = false;

        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.reserve", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CaptureArgs>("orders.fulfill", async (ctx, ct) =>
            {
                var sig = await ctx.GetSignalAsync(_PaymentSignalKey, ct);
                sig.TryGetValue(out observed).Should().BeTrue();

                return Result.Success;
            })
            .AddJob<SummaryArgs>("orders.cancel-unpaid", (_, _) =>
            {
                timedOutCaught = true;
                return ValueTask.FromResult(Result.Success);
            })
            .Build();

        // 1. Live wait: arms after root, SignalAsync delivers through real scheduler, downstream reads GetSignalAsync.
        var builder1 = JobWorkflow.Named("harness-wait-deliver").Start(new ReserveArgs("ord-w1"));
        builder1
            .Root.Named("reserve")
            .WaitFor(_PaymentSignalKey, "ord-w1", TimeSpan.FromMinutes(15))
            .Named("await-pay")
            .Then(new CaptureArgs("ord-w1"))
            .Named("fulfill");

        var wf1 = await harness.Scheduler.EnqueueAsync(builder1.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        (await harness.GetWorkflowAsync(wf1, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Running);
        harness.InvocationCount("fulfill").Should().Be(0);

        var receipt = new PaymentSignal("tx-h1", 55m);
        (await harness.Scheduler.SignalAsync(_PaymentSignalKey, "ord-w1", receipt, AbortToken))
            .Should()
            .Be(JobSignalOutcome.Delivered);
        (await harness.Scheduler.SignalAsync(_PaymentSignalKey, "ord-w1", receipt, AbortToken))
            .Should()
            .Be(JobSignalOutcome.AlreadyDelivered);
        (await harness.Scheduler.SignalAsync(_PaymentSignalKey, "ord-w1", new PaymentSignal("diff", 1m), AbortToken))
            .Should()
            .Be(JobSignalOutcome.Conflict);

        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        (await harness.GetWorkflowAsync(wf1, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Succeeded);
        observed.Should().Be(receipt);
        harness.InvocationCount("fulfill").Should().Be(1);

        // 2. Early reply arriving BEFORE enqueue is stored and consumed automatically when wait arms.
        observed = null;
        var earlyReceipt = new PaymentSignal("tx-early", 88m);
        (await harness.Scheduler.SignalAsync(_PaymentSignalKey, "ord-w2", earlyReceipt, AbortToken))
            .Should()
            .Be(JobSignalOutcome.Stored);

        var builder2 = JobWorkflow.Named("harness-wait-early").Start(new ReserveArgs("ord-w2"));
        builder2
            .Root.Named("reserve")
            .WaitFor(_PaymentSignalKey, "ord-w2", TimeSpan.FromMinutes(15))
            .Named("await-pay")
            .Then(new CaptureArgs("ord-w2"))
            .Named("fulfill");

        var wf2 = await harness.Scheduler.EnqueueAsync(builder2.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        (await harness.GetWorkflowAsync(wf2, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Succeeded);
        observed.Should().Be(earlyReceipt);

        // 3. Timeout via deterministic clock advance settles wait Failed (WaitTimedOut) and runs Catch branch.
        var builder3 = JobWorkflow.Named("harness-wait-timeout").Start(new ReserveArgs("ord-w3"));
        var wait3 = builder3
            .Root.Named("reserve")
            .WaitFor(_PaymentSignalKey, "ord-w3", TimeSpan.FromMinutes(10))
            .Named("await-pay");
        wait3.Then(new CaptureArgs("ord-w3")).Named("fulfill");
        wait3.Catch(new SummaryArgs("ord-w3")).Named("cancel-unpaid");

        var wf3 = await harness.Scheduler.EnqueueAsync(builder3.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        (await harness.GetWorkflowAsync(wf3, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Running);

        // Advancing 5 minutes does not time out a 10-minute wait (zero-slack).
        await harness.AdvanceClockAsync(TimeSpan.FromMinutes(5), cancellationToken: AbortToken);
        (await harness.GetWorkflowAsync(wf3, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Running);
        timedOutCaught.Should().BeFalse();

        // Advancing another 5 minutes hits the due time, times out wait, runs Catch, and closes key.
        await harness.AdvanceClockAsync(TimeSpan.FromMinutes(5), cancellationToken: AbortToken);
        (await harness.GetWorkflowAsync(wf3, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Succeeded);
        timedOutCaught.Should().BeTrue();
        (await harness.Scheduler.SignalAsync(_PaymentSignalKey, "ord-w3", receipt, AbortToken))
            .Should()
            .Be(JobSignalOutcome.Closed);

        // 4. Signal arriving AFTER due time and BEFORE the timeout sweep settles timeout in place.
        timedOutCaught = false;
        var builder4 = JobWorkflow.Named("harness-wait-overdue-signal").Start(new ReserveArgs("ord-w4"));
        var wait4 = builder4
            .Root.Named("reserve")
            .WaitFor(_PaymentSignalKey, "ord-w4", TimeSpan.FromMinutes(10))
            .Named("await-pay");
        wait4.Then(new CaptureArgs("ord-w4")).Named("fulfill");
        wait4.Catch(new SummaryArgs("ord-w4")).Named("cancel-unpaid");

        var wf4 = await harness.Scheduler.EnqueueAsync(builder4.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        await harness.AdvanceClockAsync(TimeSpan.FromMinutes(11), runUntilIdle: false, cancellationToken: AbortToken);
        (await harness.Scheduler.SignalAsync(_PaymentSignalKey, "ord-w4", receipt, AbortToken))
            .Should()
            .Be(JobSignalOutcome.Closed);

        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        (await harness.GetWorkflowAsync(wf4, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Succeeded);
        timedOutCaught.Should().BeTrue();
        var wf4Steps = await harness.GetWorkflowStepsAsync(wf4, AbortToken);
        wf4Steps
            .Single(static s => string.Equals(s.StepName, "await-pay", StringComparison.Ordinal))
            .FailureFingerprint.Should()
            .Be(JobFailureFingerprints.WaitTimedOut);
    }

    private sealed record UndoReserveArgs(string OrderId);

    private sealed record UndoCaptureArgs(string OrderId);

    [Fact]
    public async Task should_support_compensation_crash_scripts_undo_order_and_operator_repair_in_harness()
    {
        var refundShouldFail = true;
        var executedUndos = new List<string>();

        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.reserve", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<UndoReserveArgs>("orders.release-stock", (_, _) =>
            {
                executedUndos.Add("orders.release-stock");
                return ValueTask.FromResult(Result.Success);
            })
            .AddJob<CaptureArgs>("orders.capture", async (ctx, ct) =>
            {
                await ctx.RegisterCompensationAsync(
                    new UndoCaptureArgs(ctx.Request.OrderId),
                    new JobCompensationOptions { OperationKey = "refund", Retries = 0 },
                    ct
                );

                return Result.Success;
            })
            .AddJob<UndoCaptureArgs>("orders.refund-payment", (_, _) =>
            {
                executedUndos.Add("orders.refund-payment");
                if (refundShouldFail)
                {
                    throw new InvalidOperationException("gateway 503");
                }

                return ValueTask.FromResult(Result.Success);
            })
            .AddJob<SummaryArgs>("orders.ship", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        // 1. Crash before arming: static undo never runs when step fails permanently without retries.
        harness.CrashBeforeArming("reserve");
        var wfCrashBefore = JobWorkflow
            .Named("crash-before-arm")
            .Start(new ReserveArgs("ord-cb"), new JobOptions { Retries = 0 });
        wfCrashBefore
            .Root.Named("reserve")
            .CompensateWith(new UndoReserveArgs("ord-cb"), new JobCompensationOptions { Retries = 0 });

        var wf1 = await harness.Scheduler.EnqueueAsync(wfCrashBefore.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        // Advance past lease expiry so the crashed attempt is reclaimed and settled.
        await harness.AdvanceClockAsync(TimeSpan.FromMinutes(10), cancellationToken: AbortToken);
        (await harness.GetWorkflowAsync(wf1, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Failed);
        harness.GetCompensationOrder(wf1).Should().BeEmpty();

        // 2. Crash after arming (before invocation): static undo IS armed, so after failure it runs.
        harness.ClearCrashScripts();
        harness.CrashAfterArming("reserve");
        var wfCrashAfterArm = JobWorkflow
            .Named("crash-after-arm")
            .Start(new ReserveArgs("ord-ca"), new JobOptions { Retries = 0 });
        wfCrashAfterArm
            .Root.Named("reserve")
            .CompensateWith(new UndoReserveArgs("ord-ca"), new JobCompensationOptions { Retries = 0 });

        var wf2 = await harness.Scheduler.EnqueueAsync(wfCrashAfterArm.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        await harness.AdvanceClockAsync(TimeSpan.FromMinutes(10), cancellationToken: AbortToken);
        (await harness.GetWorkflowAsync(wf2, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Compensated);
        harness.GetCompensationOrder(wf2).Should().Equal("orders.release-stock");

        // 3. StubFail on ship triggers reverse-order rollback; refund fails -> CompensationFailed -> Resume -> Compensated.
        harness.ClearCrashScripts();
        harness.ClearInvocations();
        executedUndos.Clear();
        harness.StubFail("ship", "carrier rejected shipment");

        var wfRepair = JobWorkflow
            .Named("saga-repair")
            .Start(new ReserveArgs("ord-r1"), new JobOptions { Retries = 0 });
        wfRepair
            .Root.Named("reserve")
            .CompensateWith(new UndoReserveArgs("ord-r1"), new JobCompensationOptions { Retries = 0 })
            .Then(new CaptureArgs("ord-r1"), new JobOptions { Retries = 0 })
            .Named("capture")
            .Then(new SummaryArgs("ord-r1"), new JobOptions { Retries = 0 })
            .Named("ship");

        var wf3 = await harness.Scheduler.EnqueueAsync(wfRepair.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        var failedRun = await harness.GetWorkflowAsync(wf3, AbortToken);
        failedRun.Should().NotBeNull();
        failedRun!.Status.Should().Be(JobWorkflowStatus.CompensationFailed);
        failedRun.EndReason.Should().Be(JobWorkflowEndReason.Failure);
        failedRun.FailedCompensationJobIds.Should().ContainSingle();
        failedRun.AvailableActions.Should().HaveFlag(JobWorkflowActions.ResumeCompensation);
        failedRun.AvailableActions.Should().HaveFlag(JobWorkflowActions.SkipCompensation);
        failedRun.AvailableActions.Should().HaveFlag(JobWorkflowActions.Resolve);

        // Fix gateway and resume compensation via harness repair command.
        refundShouldFail = false;
        var resumed = await harness.ResumeCompensationAsync(
            wf3,
            new JobWorkflowRepair
            {
                ExpectedRevision = failedRun.Revision,
                Actor = "ops-harness",
                Reason = "gateway recovered",
            },
            AbortToken
        );
        resumed.Should().BeTrue();

        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        var done = await harness.GetWorkflowAsync(wf3, AbortToken);
        done!.Status.Should().Be(JobWorkflowStatus.Compensated);
        harness
            .GetCompensationOrder(wf3)
            .Should()
            .Equal("orders.refund-payment", "orders.refund-payment", "orders.release-stock");

        var events = await harness.GetWorkflowEventsAsync(wf3, cancellationToken: AbortToken);
        events.Should().NotBeNull();
        events!.Should().Contain(e => e.Kind == JobWorkflowEventKind.CompensationResumed && e.Actor == "ops-harness");
        events
            .Should()
            .Contain(e => e.Kind == JobWorkflowEventKind.Completed && e.Status == JobWorkflowStatus.Compensated);

        // 4. StubFail on a step with static CompensateWith still durably arms the undo before invoking the stub,
        // and an unconsumed CrashAfterEffect("reserve") left after the forward step threw never crashes its undo.
        harness.ClearStubs();
        harness.ClearCrashScripts();
        harness.ClearInvocations();
        harness.StubFail("reserve", "stubbed failure after arming");
        harness.CrashAfterEffect("reserve");

        var wfStubArm = JobWorkflow
            .Named("stub-arms-static")
            .Start(new ReserveArgs("ord-sa"), new JobOptions { Retries = 0 });
        wfStubArm
            .Root.Named("reserve")
            .CompensateWith(new UndoReserveArgs("ord-sa"), new JobCompensationOptions { Retries = 0 });

        var wf4 = await harness.Scheduler.EnqueueAsync(wfStubArm.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        (await harness.GetWorkflowAsync(wf4, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Compensated);
        harness.GetCompensationOrder(wf4).Should().Equal("orders.release-stock");
    }

    [Fact]
    public async Task harness_orders_compensation_by_invocation_entry_and_fires_crash_after_explicit_success_exit()
    {
        // 1. Overlapping async branch undos where the first started awaits the second finishing at the same fake-clock
        // instant still report invocation-start order, not finish order.
        var undoBFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entryOrder = new List<string>();
        var orderGate = new Lock();

        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.reserve", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CaptureArgs>("orders.capture", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<SummaryArgs>("orders.ship", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<UndoReserveArgs>("orders.release-stock", async (_, ct) =>
            {
                bool isFirst;
                lock (orderGate)
                {
                    isFirst = entryOrder.Count == 0;
                    entryOrder.Add("orders.release-stock");
                }

                if (isFirst)
                {
                    await undoBFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                else
                {
                    undoBFinished.TrySetResult();
                }

                return Result.Success;
            })
            .AddJob<UndoCaptureArgs>("orders.refund-payment", async (_, ct) =>
            {
                bool isFirst;
                lock (orderGate)
                {
                    isFirst = entryOrder.Count == 0;
                    entryOrder.Add("orders.refund-payment");
                }

                if (isFirst)
                {
                    await undoBFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                else
                {
                    undoBFinished.TrySetResult();
                }

                return Result.Success;
            })
            .Build();

        var fanOutWf = JobWorkflow
            .Named("overlap-undo-order")
            .Start(new ReserveArgs("ord-ov"), new JobOptions { Retries = 0 });
        fanOutWf
            .Root.Named("root")
            .FanOut(branches =>
            {
                branches.Add(new CaptureArgs("ord-ov"), new JobOptions { Retries = 0 }, b =>
                    b.Named("b1")
                        .CompensateWith(new UndoReserveArgs("ord-ov"), new JobCompensationOptions { Retries = 0 })
                );
                branches.Add(new SummaryArgs("ord-ov"), new JobOptions { Retries = 0 }, b =>
                    b.Named("b2")
                        .CompensateWith(new UndoCaptureArgs("ord-ov"), new JobCompensationOptions { Retries = 0 })
                );
            })
            .Join(new SummaryArgs("ord-ov-join"), JoinPolicy.AllSucceeded, new JobOptions { Retries = 0 })
            .Named("join");
        harness.StubFail("join", "trigger rollback");

        var wfOverlap = await harness.Scheduler.EnqueueAsync(fanOutWf.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        (await harness.GetWorkflowAsync(wfOverlap, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Compensated);
        entryOrder.Should().HaveCount(2);
        harness.GetCompensationOrder(wfOverlap).Should().Equal(entryOrder);

        // 2. CrashAfterEffect fires even when a handler exits via TerminateExecutionException(JobStatus.Succeeded).
        await using var explicitHarness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.reserve", (_, _) =>
                throw new TerminateExecutionException(JobStatus.Succeeded, "explicit-done")
            )
            .AddJob<UndoReserveArgs>("orders.release-stock", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();
        explicitHarness.CrashAfterEffect("reserve-explicit");

        var explicitWf = JobWorkflow
            .Named("crash-after-explicit-success")
            .Start(new ReserveArgs("ord-exp"), new JobOptions { Retries = 0 });
        explicitWf
            .Root.Named("reserve-explicit")
            .CompensateWith(new UndoReserveArgs("ord-exp"), new JobCompensationOptions { Retries = 0 });

        var wfExplicit = await explicitHarness.Scheduler.EnqueueAsync(explicitWf.Build(), AbortToken);
        await explicitHarness.RunUntilIdleAsync(cancellationToken: AbortToken);
        // Before lease expiry & reclaim, the crashed step must remain unsettled (workflow still Running).
        (await explicitHarness.GetWorkflowAsync(wfExplicit, AbortToken))!
            .Status.Should()
            .Be(JobWorkflowStatus.Running);

        await explicitHarness.AdvanceClockAsync(TimeSpan.FromMinutes(10), cancellationToken: AbortToken);
        (await explicitHarness.GetWorkflowAsync(wfExplicit, AbortToken))!
            .Status.Should()
            .Be(JobWorkflowStatus.Compensated);
        explicitHarness.GetCompensationOrder(wfExplicit).Should().Equal("orders.release-stock");
    }

    [Fact]
    public async Task workflow_deadlines_drive_deterministically_with_advance_clock()
    {
        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.reserve", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<UndoReserveArgs>("orders.release-stock", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CaptureArgs>("orders.capture", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        // 1. Deadline expires while waiting for a delayed step with an armed undo -> Compensated (Cause: Deadline).
        var compWf = JobWorkflow
            .Named("harness-dl-comp")
            .Deadline(TimeSpan.FromMinutes(5))
            .Start(new ReserveArgs("ord-dl-1"), new JobOptions { Retries = 0 });
        compWf
            .Root.Named("reserve")
            .CompensateWith(new UndoReserveArgs("ord-dl-1"), new JobCompensationOptions { Retries = 0 })
            .Then(new CaptureArgs("ord-dl-1"), harness.Clock.GetUtcNow().AddMinutes(10), new JobOptions { Retries = 0 })
            .Named("capture");

        var compId = await harness.Scheduler.EnqueueAsync(compWf.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        var mid = await harness.GetWorkflowAsync(compId, AbortToken);
        mid!.Status.Should().Be(JobWorkflowStatus.Running);
        mid.DeadlineAt.Should().Be(harness.Clock.GetUtcNow().AddMinutes(5));

        await harness.AdvanceClockAsync(TimeSpan.FromMinutes(6), cancellationToken: AbortToken);
        var doneComp = await harness.GetWorkflowAsync(compId, AbortToken);
        doneComp!.Status.Should().Be(JobWorkflowStatus.Compensated);
        doneComp.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
        harness.GetCompensationOrder(compId).Should().Equal("orders.release-stock");
        harness.InvocationCount("capture").Should().Be(0);

        // 2. Deadline expires before a delayed root is due with no armed undo -> Failed (Cause: Deadline).
        var failWf = JobWorkflow
            .Named("harness-dl-fail")
            .Deadline(TimeSpan.FromMinutes(2))
            .Start(
                new ReserveArgs("ord-dl-2"),
                harness.Clock.GetUtcNow().AddMinutes(10),
                new JobOptions { Retries = 0 }
            );
        failWf.Root.Named("delayed-reserve");

        var failId = await harness.Scheduler.EnqueueAsync(failWf.Build(), AbortToken);
        await harness.AdvanceClockAsync(TimeSpan.FromMinutes(3), cancellationToken: AbortToken);
        var doneFail = await harness.GetWorkflowAsync(failId, AbortToken);
        doneFail!.Status.Should().Be(JobWorkflowStatus.Failed);
        doneFail.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
        harness.InvocationCount("delayed-reserve").Should().Be(0);

        // 3. Workflow finishing before its deadline succeeds with EndReason = null.
        var okWf = JobWorkflow
            .Named("harness-dl-ok")
            .Deadline(TimeSpan.FromMinutes(5))
            .Start(new ReserveArgs("ord-dl-3"), new JobOptions { Retries = 0 });
        var okId = await harness.Scheduler.EnqueueAsync(okWf.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);
        var doneOk = await harness.GetWorkflowAsync(okId, AbortToken);
        doneOk!.Status.Should().Be(JobWorkflowStatus.Succeeded);
        doneOk.EndReason.Should().BeNull();
    }

    [Fact]
    public async Task executor_settles_deadline_expired_steps_before_child_execution_and_during_retry_backoff()
    {
        // 1. Pre-execution deadline settlement: step 1 advances the clock past the 30-second DeadlineAt (staying well
        // inside the 2-minute lease duration) before returning, so pre-leased untimed child step 2 hits
        // leaseVerification.DeadlineExpired and settles Cancelled without running.
        JobWorkflowTestHarness? chainHarness = null;
        chainHarness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.reserve", (_, _) =>
            {
                chainHarness!.Clock.Advance(TimeSpan.FromSeconds(45));
                return ValueTask.FromResult(Result.Success);
            })
            .AddJob<CaptureArgs>("orders.capture", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<UndoReserveArgs>("orders.release-stock", (_, _) => ValueTask.FromResult(Result.Success))
            .Build();

        await using (chainHarness)
        {
            var chainWf = JobWorkflow
                .Named("harness-dl-pre-exec")
                .Deadline(TimeSpan.FromSeconds(30))
                .Start(new ReserveArgs("ord-pre"), new JobOptions { Retries = 0 });
            chainWf
                .Root.Named("reserve")
                .CompensateWith(new UndoReserveArgs("ord-pre"), new JobCompensationOptions { Retries = 0 })
                .Then(new CaptureArgs("ord-pre"), new JobOptions { Retries = 0 })
                .Named("capture");

            var chainId = await chainHarness.Scheduler.EnqueueAsync(chainWf.Build(), AbortToken);
            await chainHarness.RunUntilIdleAsync(cancellationToken: AbortToken);

            chainHarness.InvocationCount("reserve").Should().Be(1);
            chainHarness.InvocationCount("capture").Should().Be(0);
            var chainRun = await chainHarness.GetWorkflowAsync(chainId, AbortToken);
            chainRun!.Status.Should().Be(JobWorkflowStatus.Compensated);
            chainRun.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
            chainHarness.GetCompensationOrder(chainId).Should().Equal("orders.release-stock");
        }

        // 2. Retry-backoff deadline settlement: attempt 1 fails and schedules an in-process retry; advancing the clock
        // past DeadlineAt during retry backoff settles the step Cancelled without invoking attempt 2.
        var attempts = 0;
        JobWorkflowTestHarness? retryHarness = null;
        retryHarness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.reserve", (_, _) =>
            {
                attempts++;
                // Advance past the 2-second deadline right before throwing so the retry-backoff renewal sees
                // DeadlineExpired immediately after the 1-second retry delay without invoking attempt 2.
                retryHarness!.Clock.Advance(TimeSpan.FromSeconds(3));
                throw new InvalidOperationException("transient-failure");
            })
            .Build();

        await using (retryHarness)
        {
            var retryWf = JobWorkflow
                .Named("harness-dl-retry-backoff")
                .Deadline(TimeSpan.FromSeconds(2))
                .Start(
                    new ReserveArgs("ord-retry"),
                    new JobOptions { Retries = 2, RetryDelays = [TimeSpan.FromSeconds(1)] }
                );
            retryWf.Root.Named("retry-step");

            var retryId = await retryHarness.Scheduler.EnqueueAsync(retryWf.Build(), AbortToken);
            await retryHarness.RunUntilIdleAsync(cancellationToken: AbortToken);
            await retryHarness.AdvanceClockAsync(TimeSpan.FromSeconds(2), cancellationToken: AbortToken);

            attempts.Should().Be(1);
            var retryRun = await retryHarness.GetWorkflowAsync(retryId, AbortToken);
            retryRun!.Status.Should().Be(JobWorkflowStatus.Failed);
            retryRun.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
        }
    }

    [Fact]
    public async Task retry_workflow_reruns_failed_frontier_preserves_upstream_and_checkpoints_rearms_wait_and_emits_metrics()
    {
        var checkpointKey = new JobCheckpointKey<int>("retry-progress", "v1");
        var chargeAttempt = 0;
        ReservationResult? upstreamSeenOnRetry = null;
        int? checkpointSeenOnRetry = null;
        PaymentSignal? signalSeenAfterRetry = null;

        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.reserve", (ctx, _) =>
            {
                ctx.SetResult(_ReserveKey, new ReservationResult("res-retry-1"));
                return ValueTask.FromResult(Result.Success);
            })
            .AddJob<CaptureArgs>("orders.charge", async (ctx, ct) =>
            {
                chargeAttempt++;
                var upstream = await ctx.GetStepResultAsync(_ReserveKey, ct);
                upstream.TryGetValue(out upstreamSeenOnRetry).Should().BeTrue();

                var cp = await ctx.GetCheckpointAsync(checkpointKey, ct);
                if (cp.TryGetValue(out var existing))
                {
                    checkpointSeenOnRetry = existing;
                }

                if (chargeAttempt == 1)
                {
                    await ctx.SaveCheckpointAsync(checkpointKey, 42, ct);
                    ctx.Fail("gateway down attempt 1");
                    return Result.Success;
                }

                if (chargeAttempt == 2)
                {
                    ctx.Fail("gateway down attempt 2");
                }

                return Result.Success;
            })
            .AddJob<SummaryArgs>("orders.ship", async (ctx, ct) =>
            {
                var sig = await ctx.GetSignalAsync(_PaymentSignalKey, ct);
                sig.TryGetValue(out signalSeenAfterRetry).Should().BeTrue();

                return Result.Success;
            })
            .ConfigureServices(services => services.AddMetrics())
            .Build();
        using var recorder = TelemetryRecorder.ForMeterFactory(
            harness.Services.GetRequiredService<IMeterFactory>(),
            JobsDiagnostics.SourceName
        );

        var futureShipTime = harness.Clock.GetUtcNow().AddMinutes(20);
        var builder = JobWorkflow
            .Named("harness-retry-full")
            .Deadline(TimeSpan.FromHours(2))
            .Start(new ReserveArgs("ord-r1"), new JobOptions { Retries = 0 });
        builder
            .Root.Named(_ReserveKey)
            .Named("reserve")
            .Then(new CaptureArgs("ord-r1"), new JobOptions { Retries = 0 })
            .Named("charge")
            .WaitFor(_PaymentSignalKey, "ord-r1", TimeSpan.FromMinutes(30))
            .Named("await-pay")
            .Then(new SummaryArgs("ord-r1"), futureShipTime, new JobOptions { Retries = 0 })
            .Named("ship");

        var wfId = await harness.Scheduler.EnqueueAsync(builder.Build(), AbortToken);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        var failed1 = await harness.GetWorkflowAsync(wfId, AbortToken);
        failed1!.Status.Should().Be(JobWorkflowStatus.Failed);
        failed1.EndReason.Should().Be(JobWorkflowEndReason.Failure);
        failed1.AvailableActions.HasFlag(JobWorkflowActions.Retry).Should().BeTrue();
        harness.InvocationCount("reserve").Should().Be(1);
        harness.InvocationCount("charge").Should().Be(1);

        // First retry: charge sees upstream result & saved checkpoint, then fails a second time.
        (
            await harness.RetryWorkflowAsync(
                wfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = failed1.Revision,
                    Actor = "ops-1",
                    Reason = "gateway back attempt 1",
                },
                AbortToken
            )
        )
            .Should()
            .BeTrue();
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        var failed2 = await harness.GetWorkflowAsync(wfId, AbortToken);
        failed2!.Status.Should().Be(JobWorkflowStatus.Failed);
        failed2.EndReason.Should().Be(JobWorkflowEndReason.Failure);
        failed2.AvailableActions.HasFlag(JobWorkflowActions.Retry).Should().BeTrue();
        upstreamSeenOnRetry.Should().Be(new ReservationResult("res-retry-1"));
        checkpointSeenOnRetry.Should().Be(42);
        harness.InvocationCount("reserve").Should().Be(1, "succeeded root must not rerun");
        harness.InvocationCount("charge").Should().Be(2);

        // Second retry: charge succeeds, untouched wait arms and receives signal, future-authored ship waits until due.
        (
            await harness.RetryWorkflowAsync(
                wfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = failed2.Revision,
                    Actor = "ops-2",
                    Reason = "gateway recovered",
                },
                AbortToken
            )
        )
            .Should()
            .BeTrue();
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        var runningAfterRetry2 = await harness.GetWorkflowAsync(wfId, AbortToken);
        runningAfterRetry2!.Status.Should().Be(JobWorkflowStatus.Running);

        var expectedSignal = new PaymentSignal("tx-after-retry", 99m);
        (await harness.Scheduler.SignalAsync(_PaymentSignalKey, "ord-r1", expectedSignal, AbortToken))
            .Should()
            .Be(JobSignalOutcome.Delivered);
        await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        // Future authored time inside the reset set was preserved: ship has not run yet.
        harness.InvocationCount("ship").Should().Be(0);
        await harness.AdvanceClockAsync(TimeSpan.FromMinutes(21), cancellationToken: AbortToken);

        var succeeded = await harness.GetWorkflowAsync(wfId, AbortToken);
        succeeded!.Status.Should().Be(JobWorkflowStatus.Succeeded);
        succeeded.EndReason.Should().BeNull();
        succeeded.AvailableActions.HasFlag(JobWorkflowActions.Retry).Should().BeFalse();
        harness.InvocationCount("reserve").Should().Be(1);
        harness.InvocationCount("charge").Should().Be(3);
        harness.InvocationCount("ship").Should().Be(1);
        signalSeenAfterRetry.Should().Be(expectedSignal);

        // Metrics: 2 retries counted, and all 3 observed final transitions (failed, failed, succeeded) counted.
        recorder.Of(JobsMetrics.WorkflowRetriesName).Sum(static x => x.Value).Should().Be(2);
        recorder
            .Of(JobsMetrics.WorkflowCompletionsName)
            .Select(static x => x.Tags[JobsMetrics.TagWorkflowOutcome])
            .Should()
            .Equal(JobsMetrics.OutcomeFailed, JobsMetrics.OutcomeFailed, JobsMetrics.OutcomeSucceeded);
    }

    [Fact]
    public async Task retry_workflow_honors_original_deadline_cancellation_and_newly_armed_compensation()
    {
        // 1. Retry followed by original deadline passing -> Failed (Deadline), and second retry refused.
        var failStep = true;
        await using (
            var harness = JobWorkflowTestHarness
                .Create()
                .AddJob<ReserveArgs>("orders.reserve", (ctx, _) =>
                {
                    if (failStep)
                    {
                        ctx.Fail("boom");
                    }

                    return ValueTask.FromResult(Result.Success);
                })
                .Build()
        )
        {
            var futureChild = harness.Clock.GetUtcNow().AddMinutes(10);
            var wf = JobWorkflow
                .Named("harness-retry-deadline")
                .Deadline(TimeSpan.FromMinutes(5))
                .Start(new ReserveArgs("ord-rd1"), new JobOptions { Retries = 0 });
            wf.Root.Named("reserve").Then(new ReserveArgs("ord-rd2"), futureChild, new JobOptions { Retries = 0 });

            var wfId = await harness.Scheduler.EnqueueAsync(wf.Build(), AbortToken);
            await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

            var failed = (await harness.GetWorkflowAsync(wfId, AbortToken))!;
            failed.Status.Should().Be(JobWorkflowStatus.Failed);
            var originalDeadline = failed.DeadlineAt!.Value;

            failStep = false;
            (
                await harness.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed.Revision,
                        Actor = "ops",
                        Reason = "retry",
                    },
                    AbortToken
                )
            )
                .Should()
                .BeTrue();
            await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

            // Original deadline was never extended.
            (await harness.GetWorkflowAsync(wfId, AbortToken))!.DeadlineAt.Should().Be(originalDeadline);

            await harness.AdvanceClockAsync(TimeSpan.FromMinutes(6), cancellationToken: AbortToken);
            var deadlineEnded = (await harness.GetWorkflowAsync(wfId, AbortToken))!;
            deadlineEnded.Status.Should().Be(JobWorkflowStatus.Failed);
            deadlineEnded.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
            deadlineEnded.AvailableActions.HasFlag(JobWorkflowActions.Retry).Should().BeFalse();

            (
                await harness.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = deadlineEnded.Revision,
                        Actor = "ops",
                        Reason = "too late",
                    },
                    AbortToken
                )
            )
                .Should()
                .BeFalse();
        }

        // 2. Retry followed by a failure on a later step after arming dynamic + static compensation -> Compensated.
        var failReserve = true;
        await using (
            var harness = JobWorkflowTestHarness
                .Create()
                .AddJob<ReserveArgs>("orders.reserve", async (ctx, ct) =>
                {
                    if (failReserve)
                    {
                        ctx.Fail("reserve down");
                        return Result.Success;
                    }

                    await ctx.RegisterCompensationAsync(
                        new UndoReserveArgs("ord-rc1-dyn"),
                        new JobCompensationOptions { OperationKey = "dyn-1", Retries = 0 },
                        ct
                    );

                    return Result.Success;
                })
                .AddJob<CaptureArgs>("orders.capture", (_, _) => ValueTask.FromResult(Result.Success))
                .AddJob<SummaryArgs>("orders.ship", (ctx, _) =>
                {
                    ctx.Fail("ship down");
                    return ValueTask.FromResult(Result.Success);
                })
                .AddJob<UndoReserveArgs>("orders.release-stock", (_, _) => ValueTask.FromResult(Result.Success))
                .Build()
        )
        {
            var wf = JobWorkflow
                .Named("harness-retry-compensates")
                .Start(new ReserveArgs("ord-rc1"), new JobOptions { Retries = 0 });
            wf.Root.Named("reserve")
                .Then(new CaptureArgs("ord-rc1"), new JobOptions { Retries = 0 })
                .Named("capture")
                .CompensateWith(new UndoReserveArgs("ord-rc1-static"), new JobCompensationOptions { Retries = 0 })
                .Then(new SummaryArgs("ord-rc1"), new JobOptions { Retries = 0 })
                .Named("ship");

            var wfId = await harness.Scheduler.EnqueueAsync(wf.Build(), AbortToken);
            await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

            var failed = (await harness.GetWorkflowAsync(wfId, AbortToken))!;
            failed.Status.Should().Be(JobWorkflowStatus.Failed);
            failed.EndReason.Should().Be(JobWorkflowEndReason.Failure);

            failReserve = false;
            (
                await harness.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed.Revision,
                        Actor = "ops",
                        Reason = "retry",
                    },
                    AbortToken
                )
            )
                .Should()
                .BeTrue();
            await harness.RunUntilIdleAsync(cancellationToken: AbortToken);

            var compensated = (await harness.GetWorkflowAsync(wfId, AbortToken))!;
            compensated.Status.Should().Be(JobWorkflowStatus.Compensated);
            compensated.EndReason.Should().Be(JobWorkflowEndReason.Failure);
            harness.GetCompensationOrder(wfId).Should().Equal("orders.release-stock", "orders.release-stock");
            compensated.AvailableActions.HasFlag(JobWorkflowActions.Retry).Should().BeFalse();
        }
    }

    [Fact]
    public async Task should_settle_and_fire_execution_timeout_during_advance_clock()
    {
        var timeoutObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var harness = JobWorkflowTestHarness
            .Create()
            .ConfigureJobs(jobs => jobs.DefaultTimeout(TimeSpan.FromSeconds(30)))
            .AddJob<ReserveArgs>("orders.slow", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob<CaptureArgs>("orders.fast", (_, _) => ValueTask.FromResult(Result.Success))
            .ConfigureJobs(jobs => jobs.Tune("orders.slow", j => j.Timeout(TimeSpan.FromSeconds(5))))
            .Build();

        harness.StubFunction("orders.slow", async (_, ct) =>
        {
            try
            {
                await harness.Clock.Delay(TimeSpan.FromSeconds(30), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                timeoutObserved.TrySetResult();
                throw;
            }

            return Result.Success;
        });

        var slowId = await harness.Scheduler.EnqueueAsync(new ReserveArgs("ord-to-1"), AbortToken);
        var fastId = await harness.Scheduler.EnqueueAsync(new CaptureArgs("ord-to-1"), AbortToken);

        await harness.RunUntilIdleAsync(cancellationToken: AbortToken).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // Fast job with DefaultTimeout(30s) must have completed; slow job is still running awaiting its 5s timeout.
        (await harness.GetTimeJobAsync(fastId, AbortToken))!.Status.Should().Be(JobStatus.Succeeded);
        (await harness.GetTimeJobAsync(slowId, AbortToken))!.Status.Should().Be(JobStatus.InProgress);

        // Advancing 5s fires the attempt timeout and settles the slow job.
        await harness
            .AdvanceClockAsync(TimeSpan.FromSeconds(5), cancellationToken: AbortToken)
            .WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        await timeoutObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        (await harness.GetTimeJobAsync(slowId, AbortToken))!.Status.Should().Be(JobStatus.Failed);
    }

    [Fact]
    public async Task should_not_let_unrelated_timer_with_same_due_time_steal_pending_retry_slot()
    {
        var start = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(start);
        var hook = new Headless.Jobs.Testing.Internal.HarnessLifecycleHook();
        var jobA = Guid.NewGuid();
        var jobB = Guid.NewGuid();
        var delay = TimeSpan.FromSeconds(10);

        hook.OnExecutionStarted(jobA);
        hook.OnExecutionStarted(jobB);
        hook.OnRetryDelayStarted(jobA, delay);

        // An unrelated timer (for example another job's attempt timeout or user TimeProvider.Delay) fires with the
        // exact same dueTime while jobA's retry timer has not been armed by Polly yet.
        hook.OnTimerCreated(delay, clock.GetUtcNow() + delay);

        // jobA must NOT be promoted to parked by the unrelated timer.
        hook.GetNextTimerWakeAt(clock.GetUtcNow()).Should().BeNull();

        var settleTask = hook.WaitForActiveProgressToSettleAsync(() => clock.GetUtcNow(), AbortToken);
        settleTask.IsCompleted.Should().BeFalse();

        hook.OnExecutionFinished(jobA);
        hook.OnExecutionFinished(jobB);
        await settleTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
    }

    [Fact]
    public async Task should_not_deadlock_when_parent_finishes_and_child_parks_on_retry_synchronously()
    {
        var childAttempts = 0;

        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob("orders.parent-fast", (_, _) => ValueTask.FromResult(Result.Success))
            .AddJob("orders.child-retry", (_, _) =>
            {
                if (Interlocked.Increment(ref childAttempts) == 1)
                {
                    throw new TimeoutException("child-transient");
                }

                return ValueTask.FromResult(Result.Success);
            })
            .Build();

        var root = new TimeJobEntity
        {
            Function = "orders.parent-fast",
            ContractVersion = JobContract.InitialVersion,
            ScheduledAt = harness.Clock.GetUtcNow(),
            Retries = 0,
        };
        root.Children.Add(
            new TimeJobEntity
            {
                Function = "orders.child-retry",
                ContractVersion = JobContract.InitialVersion,
                RunCondition = RunCondition.OnSuccess,
                Retries = 1,
                RetryDelays = [TimeSpan.FromSeconds(1)],
            }
        );
        await harness.TimeJobs.AddAsync(root, AbortToken);

        await harness.RunUntilIdleAsync(cancellationToken: AbortToken).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        Volatile.Read(ref childAttempts).Should().Be(1);
        (await harness.GetTimeJobAsync(root.Id, AbortToken))!.Status.Should().Be(JobStatus.Succeeded);

        await harness
            .AdvanceClockAsync(TimeSpan.FromSeconds(1), cancellationToken: AbortToken)
            .WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        Volatile.Read(ref childAttempts).Should().Be(2);
        var children = (await harness.GetTimeJobAsync(root.Id, AbortToken))!.Children;
        children.Should().ContainSingle().Which.Status.Should().Be(JobStatus.Succeeded);
    }

    [Fact]
    public async Task should_not_deadlock_when_root_finishes_before_track_execution_while_child_parks_on_retry()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero)
        );
        var hook = new Headless.Jobs.Testing.Internal.HarnessLifecycleHook();
        var rootId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var executionTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delay = TimeSpan.FromSeconds(10);

        hook.OnExecutionStarted(rootId);
        hook.OnExecutionStarted(childId);
        hook.OnExecutionFinished(rootId);
        using (hook.BeginExecutionTimerScope(childId))
        {
            hook.OnRetryDelayStarted(childId, delay);
            hook.OnTimerCreated(delay, clock.GetUtcNow() + delay);
        }

        // Calling TrackExecution after root already finished must not re-add rootId to _pendingRootStarts.
        hook.TrackExecution(rootId, executionTcs.Task);

        await hook.WaitForActiveProgressToSettleAsync(() => clock.GetUtcNow(), AbortToken)
            .WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        hook.OnExecutionFinished(childId);
        executionTcs.TrySetResult();
    }

    [Fact]
    public async Task should_wait_for_running_job_that_reports_progress_before_returning_from_run_until_idle()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var harness = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.progress-job", async (ctx, ct) =>
            {
                ctx.ReportProgress(10);
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                ctx.ReportProgress(100);

                return Result.Success;
            })
            .Build();

        var jobId = await harness.Scheduler.EnqueueAsync(new ReserveArgs("ord-progress"), AbortToken);
        var runTask = harness.RunUntilIdleAsync(cancellationToken: AbortToken);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // Wait until the progress writer persists the first report and enters its throttle delay.
        while ((await harness.GetTimeJobAsync(jobId, AbortToken))?.ProgressPercent is null)
        {
            await Task.Yield();
        }

        // The throttle delay is framework-owned and must not mark the executing job as parked.
        runTask.IsCompleted.Should().BeFalse();

        release.TrySetResult();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        var finished = await harness.GetTimeJobAsync(jobId, AbortToken);
        finished.Should().NotBeNull();
        finished!.Status.Should().Be(JobStatus.Succeeded);
    }

    [Fact]
    public async Task should_not_treat_progress_throttle_timer_as_parked_or_steal_pending_retry_delay()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero)
        );
        var hook = new Headless.Jobs.Testing.Internal.HarnessLifecycleHook();
        var jobId = Guid.NewGuid();
        var delay = TimeSpan.FromSeconds(2);

        hook.OnExecutionStarted(jobId);

        using (hook.BeginExecutionTimerScope(jobId))
        {
            hook.OnRetryDelayStarted(jobId, delay);

            using (hook.EnterTimerScope(jobId, Headless.Jobs.Internal.JobsLifecycleTimerKind.ProgressThrottle))
            {
                var cleanup = hook.OnTimerCreated(delay, clock.GetUtcNow() + delay);
                cleanup.Should().BeNull();
            }

            // ProgressThrottle must neither park the job nor consume the pending retry delay.
            hook.GetNextTimerWakeAt(clock.GetUtcNow()).Should().BeNull();

            var retryWakeAt = clock.GetUtcNow() + delay;
            hook.OnTimerCreated(delay, retryWakeAt).Should().BeNull();
            hook.GetNextTimerWakeAt(clock.GetUtcNow()).Should().Be(retryWakeAt);
        }

        await hook.WaitForActiveProgressToSettleAsync(() => clock.GetUtcNow(), AbortToken)
            .WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        hook.OnExecutionFinished(jobId);
    }

    [Fact]
    public async Task should_preserve_in_flight_sibling_state_when_earlier_root_task_completes_before_sibling_attaches()
    {
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(now);
        var hook = new Headless.Jobs.Testing.Internal.HarnessLifecycleHook();
        var fastId = Guid.NewGuid();
        var slowId = Guid.NewGuid();
        var fastTcs = new TaskCompletionSource();
        var slowTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // First job in the batch starts and attaches its execution task.
        hook.BeginTrackExecution(fastId);
        hook.OnExecutionStarted(fastId);
        hook.AttachExecutionTask(fastId, fastTcs.Task);

        // Second job begins execution and parks on an attempt timeout + handler delay, before AttachExecutionTask runs.
        hook.BeginTrackExecution(slowId);
        hook.OnExecutionStarted(slowId);
        using (hook.BeginExecutionTimerScope(slowId))
        {
            using (hook.EnterTimerScope(slowId, Headless.Jobs.Internal.JobsLifecycleTimerKind.AttemptTimeout))
            {
                hook.OnTimerCreated(TimeSpan.FromSeconds(5), now + TimeSpan.FromSeconds(5));
            }

            hook.OnTimerCreated(TimeSpan.FromSeconds(30), now + TimeSpan.FromSeconds(30));
        }

        // First job finishes on another thread while the second job is still unattached.
        hook.OnExecutionFinished(fastId);
        fastTcs.SetResult();

        // Second job now finishes attaching its execution task.
        hook.AttachExecutionTask(slowId, slowTcs.Task);

        // Second job's executing/timer state must still be intact so WaitForActiveProgressToSettleAsync settles
        // instead of deadlocking with _activeTasks non-empty and _executingJobIds wiped out.
        hook.GetNextTimerWakeAt(now).Should().Be(now + TimeSpan.FromSeconds(5));
        await hook.WaitForActiveProgressToSettleAsync(() => clock.GetUtcNow(), AbortToken)
            .WaitAsync(TimeSpan.FromSeconds(1), AbortToken);

        hook.OnExecutionFinished(slowId);
        slowTcs.SetResult();
    }

    [Fact]
    public async Task should_wait_for_finishing_or_handing_off_sibling_task_even_when_another_task_is_parked()
    {
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(now);
        var hook = new Headless.Jobs.Testing.Internal.HarnessLifecycleHook();
        var parkedRootId = Guid.NewGuid();
        var finishingRootId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var parkedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishingTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryDelay = TimeSpan.FromSeconds(10);

        // Task A starts and parks on a future retry timer.
        hook.BeginTrackExecution(parkedRootId);
        hook.OnExecutionStarted(parkedRootId);
        using (hook.BeginExecutionTimerScope(parkedRootId))
        {
            hook.OnRetryDelayStarted(parkedRootId, retryDelay);
            hook.OnTimerCreated(retryDelay, now + retryDelay);
        }

        hook.AttachExecutionTask(parkedRootId, parkedTcs.Task);

        // Task B runs in its own async execution context, calls OnExecutionFinished before either completing or
        // starting its child task, while Task A remains parked.
        var rootBFinishedParent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hook.BeginTrackExecution(finishingRootId);
        var taskB = Task.Run(
            async () =>
            {
                hook.OnExecutionStarted(finishingRootId);
                hook.OnExecutionFinished(finishingRootId);
                rootBFinishedParent.TrySetResult();

                await childGate.Task.ConfigureAwait(false);
                hook.OnExecutionStarted(childId);
                using (hook.BeginExecutionTimerScope(childId))
                {
                    hook.OnRetryDelayStarted(childId, retryDelay);
                    hook.OnTimerCreated(retryDelay, now + retryDelay);
                }

                await finishingTcs.Task.ConfigureAwait(false);
                hook.OnExecutionFinished(childId);
            },
            AbortToken
        );
        hook.AttachExecutionTask(finishingRootId, taskB);

        await rootBFinishedParent.Task;

        // Task B is still active and has no parked job of its own yet, so settlement must wait.
        var settleTask = hook.WaitForActiveProgressToSettleAsync(() => clock.GetUtcNow(), AbortToken);
        settleTask.IsCompleted.Should().BeFalse();

        // Once Task B's child starts and parks on its retry timer, both active tasks are parked and settle completes.
        childGate.TrySetResult();
        await settleTask;

        // When Task B's child finishes and Task B's task has not yet completed, settlement must wait again until
        // Task B's tracked task actually completes.
        var finishingRoot2Id = Guid.NewGuid();
        var finishingRoot2Tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hook.BeginTrackExecution(finishingRoot2Id);
        hook.OnExecutionStarted(finishingRoot2Id);
        hook.AttachExecutionTask(finishingRoot2Id, finishingRoot2Tcs.Task);
        hook.OnExecutionFinished(finishingRoot2Id);

        var settleAfterFinish = hook.WaitForActiveProgressToSettleAsync(() => clock.GetUtcNow(), AbortToken);
        settleAfterFinish.IsCompleted.Should().BeFalse();

        finishingRoot2Tcs.SetResult();
        await settleAfterFinish;

        finishingTcs.SetResult();
        await taskB;
        hook.OnExecutionFinished(parkedRootId);
        parkedTcs.SetResult();
    }

    [Fact]
    public async Task should_remove_handler_timer_when_callback_fires_before_create_timer_returns_and_update_on_change()
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new Headless.Jobs.Testing.Internal.HarnessTimeProvider(start);
        var hook = new Headless.Jobs.Testing.Internal.HarnessLifecycleHook();
        var jobId = Guid.NewGuid();
        var firedCount = 0;

        // Simulate the test thread advancing FakeTimeProvider to wakeAt as soon as OnTimerCreated signals,
        // before CreateTimer has finished wiring its tracked wrapper.
        clock.AttachTimerObserver(
            (dueTime, wakeAt) =>
            {
                var cleanup = hook.OnTimerCreated(dueTime, wakeAt);
                clock.Advance(dueTime);
                return cleanup;
            }
        );

        using (hook.BeginExecutionTimerScope(jobId))
        {
            using var immediateTimer = clock.CreateTimer(
                _ => firedCount++,
                state: null,
                TimeSpan.FromSeconds(5),
                Timeout.InfiniteTimeSpan
            );

            firedCount.Should().Be(1);
            hook.GetNextTimerWakeAt(start).Should().BeNull("a timer that fired during registration must not leak");
        }

        // Now attach the normal hook observer and verify ITimer.Change updates the tracked wake time.
        clock.AttachTimerObserver(hook.OnTimerCreated);

        using (hook.BeginExecutionTimerScope(jobId))
        {
            var baseTime = clock.GetUtcNow();
            using var rescheduledTimer = clock.CreateTimer(
                _ => { },
                state: null,
                TimeSpan.FromSeconds(30),
                Timeout.InfiniteTimeSpan
            );

            hook.GetNextTimerWakeAt(baseTime).Should().Be(baseTime.AddSeconds(30));

            rescheduledTimer.Change(TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan).Should().BeTrue();
            hook.GetNextTimerWakeAt(baseTime).Should().Be(baseTime.AddSeconds(10));

            rescheduledTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan).Should().BeTrue();
            hook.GetNextTimerWakeAt(baseTime).Should().BeNull();

            // Concurrent Change and Dispose must never re-insert a disposed timer entry into the hook.
            for (var i = 0; i < 100; i++)
            {
                var racingTimer = clock.CreateTimer(
                    _ => { },
                    state: null,
                    TimeSpan.FromSeconds(30),
                    Timeout.InfiniteTimeSpan
                );
                using var barrier = new Barrier(2);
                var changeTask = Task.Run(
                    () =>
                    {
                        barrier.SignalAndWait(AbortToken);
                        racingTimer.Change(TimeSpan.FromSeconds(15), Timeout.InfiniteTimeSpan);
                    },
                    AbortToken
                );
                var disposeTask = Task.Run(
                    () =>
                    {
                        barrier.SignalAndWait(AbortToken);
                        racingTimer.Dispose();
                    },
                    AbortToken
                );

                await Task.WhenAll(changeTask, disposeTask).WaitAsync(AbortToken);
                hook.GetNextTimerWakeAt(baseTime).Should().BeNull("a disposed timer must never leak a wake entry");
            }
        }
    }

    [Fact]
    public async Task should_isolate_default_failure_policy_across_repeated_builds_of_one_builder()
    {
        var harness1Attempts = 0;
        var harness2Attempts = 0;
        var currentHarness = 0;

        var builder = JobWorkflowTestHarness
            .Create()
            .AddJob<ReserveArgs>("orders.reserve", (_, _) =>
            {
                if (currentHarness == 1)
                {
                    harness1Attempts++;
                }
                else
                {
                    harness2Attempts++;
                }

                throw new InvalidOperationException("reserve failed");
            });

        // Build harness1 before changing DefaultFailurePolicy on the same builder, then build harness2.
        await using var harness1 = builder.Build();
        builder.ConfigureJobs(jobs => jobs.DefaultFailurePolicy(policy => policy.Immediate(2)));
        await using var harness2 = builder.Build();

        // harness1's registered catalog contribution must remain isolated from harness2's build.
        var harness1Catalog = new JobsCatalogBuilder();
        foreach (var contribution in harness1.Services.GetRequiredService<IEnumerable<JobsModuleContribution>>())
        {
            contribution.Register(harness1Catalog);
        }

        harness1Catalog
            .Functions.Single(entry => string.Equals(entry.Name, "orders.reserve", StringComparison.Ordinal))
            .Registration.FailurePolicy.Should()
            .NotBeNull(
                "building a second harness with DefaultFailurePolicy must not overwrite harness1's inline policy"
            );

        currentHarness = 1;
        await harness1.Scheduler.EnqueueAsync(new ReserveArgs("ord-1"), AbortToken);
        await harness1.RunUntilIdleAsync(cancellationToken: AbortToken);

        currentHarness = 2;
        await harness2.Scheduler.EnqueueAsync(new ReserveArgs("ord-2"), AbortToken);
        await harness2.RunUntilIdleAsync(cancellationToken: AbortToken);

        harness1Attempts.Should().Be(1);
        harness2Attempts.Should().Be(3);
    }
}
