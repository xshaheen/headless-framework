// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Workflows;

/// <summary>
/// Unit tests for workflow wait/signal public contracts, build-time &amp; enqueue-time validation, options validation,
/// compression-independent payload digests, <see cref="TimeJobEditGuard"/> protection of wait metadata, and
/// direct-store validation parity on the in-memory provider.
/// </summary>
public sealed class JobSignalTests : TestBase
{
    private sealed record StepArgs(string Id);

    private sealed record PaymentPayload(string TxId, decimal Amount);

    private sealed record StepOutput(string Value);

    private static readonly JobSignalKey<PaymentPayload> _Payment = new("orders.payment", "v1");
    private static readonly JobSignalKey<PaymentPayload> _PaymentV2 = new("orders.payment", "v2");
    private static readonly JobSignalKey<PaymentPayload> _OtherSignal = new("orders.shipping", "v1");
    private static readonly JobStepKey<StepOutput> _TypedStep = new("orders.step", "v1");
    private static readonly JobDecisionPath _PathA = new("path-a");
    private static readonly JobDecisionPath _PathB = new("path-b");

    [Fact]
    public void signal_key_validates_name_and_version_and_uses_ordinal_equality()
    {
        var actEmptyName = () => new JobSignalKey<PaymentPayload>("", "v1");
        actEmptyName.Should().Throw<ArgumentException>();

        var actEmptyVersion = () => new JobSignalKey<PaymentPayload>("orders.payment", " ");
        actEmptyVersion.Should().Throw<ArgumentException>();

        var k1 = new JobSignalKey<PaymentPayload>("orders.payment", "v1");
        var k2 = new JobSignalKey<PaymentPayload>("orders.payment", "v1");
        var kUpper = new JobSignalKey<PaymentPayload>("Orders.payment", "v1");

        k1.Should().Be(k2);
        k1.GetHashCode().Should().Be(k2.GetHashCode());
        k1.Should().NotBe(kUpper);
        k1.Should().NotBe(_PaymentV2);
    }

    [Fact]
    public void builder_rejects_duplicate_signal_name_on_same_ancestor_chain()
    {
        var builder = JobWorkflow.Named("dup-ancestor").Start(new StepArgs("1"));
        builder
            .Root.WaitFor(_Payment, "occ-1", TimeSpan.FromMinutes(5))
            .Then(new StepArgs("2"))
            .WaitFor(_PaymentV2, "occ-2", TimeSpan.FromMinutes(5));

        var act = () => builder.Build();
        act.Should().Throw<InvalidOperationException>().WithMessage("*ancestor*");
    }

    [Fact]
    public void builder_allows_same_signal_name_on_parallel_decision_branches_with_distinct_occurrences()
    {
        var builder = JobWorkflow.Named("parallel-decision-waits").Start(new StepArgs("1"));
        builder.Root.Decide(paths =>
        {
            paths
                .Path(_PathA, p => p.WaitFor(_Payment, "occ-a", TimeSpan.FromMinutes(5)))
                .Path(_PathB, p => p.WaitFor(_Payment, "occ-b", TimeSpan.FromMinutes(5)));
        });

        var workflow = builder.Build();
        workflow.Root.DecisionPaths.Should().HaveCount(2);
    }

    [Fact]
    public void builder_rejects_duplicate_signal_name_and_occurrence_even_across_parallel_branches()
    {
        var builder = JobWorkflow.Named("dup-occ-parallel").Start(new StepArgs("1"));
        builder.Root.Decide(paths =>
        {
            paths
                .Path(_PathA, p => p.WaitFor(_Payment, "same-occ", TimeSpan.FromMinutes(5)))
                .Path(_PathB, p => p.WaitFor(_Payment, "same-occ", TimeSpan.FromMinutes(5)));
        });

        var act = () => builder.Build();
        act.Should().Throw<InvalidOperationException>().WithMessage("*occurrence*");
    }

    [Fact]
    public void builder_rejects_typed_named_decide_and_invalid_wait_arguments()
    {
        var b1 = JobWorkflow.Named("wait-typed-name").Start(new StepArgs("1"));
        var wait = b1.Root.WaitFor(_Payment, "occ-1", TimeSpan.FromMinutes(5));

        var actTypedName = () => wait.Named(_TypedStep);
        actTypedName.Should().Throw<InvalidOperationException>();

        var actDecide = () => wait.Decide(paths => paths.Path(_PathA));
        actDecide.Should().Throw<InvalidOperationException>();

        var actBadTimeoutZero = () => b1.Root.WaitFor(_OtherSignal, "occ-2", TimeSpan.Zero);
        actBadTimeoutZero.Should().Throw<ArgumentOutOfRangeException>();

        var actBadTimeoutHuge = () =>
            b1.Root.WaitFor(_OtherSignal, "occ-2", JobContract.MaxSafeWaitTimeout + TimeSpan.FromSeconds(1));
        actBadTimeoutHuge.Should().Throw<ArgumentOutOfRangeException>();

        var actBadOccurrence = () => b1.Root.WaitFor(_OtherSignal, "   ", TimeSpan.FromMinutes(1));
        actBadOccurrence.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void builder_allows_wait_on_decision_path_and_chaining_distinct_signals()
    {
        var builder = JobWorkflow.Named("distinct-chain").Start(new StepArgs("1"));
        builder
            .Root.WaitFor(_Payment, "occ-1", TimeSpan.FromMinutes(5))
            .Named("await-pay")
            .WaitFor(_OtherSignal, "occ-2", TimeSpan.FromMinutes(5))
            .Named("await-ship");

        var wf = builder.Build();
        var wait1 = wf.Root.OnSuccess!;
        wait1.IsWait.Should().BeTrue();
        wait1.StepName.Should().Be("await-pay");
        wait1.OnSuccess!.IsWait.Should().BeTrue();
        wait1.OnSuccess.StepName.Should().Be("await-ship");
    }

    [Fact]
    public void options_builder_validates_signal_lifetimes_and_unmatched_reply_limit()
    {
        var scheduler = new SchedulerOptionsBuilder();
        var jobsBuilder = new JobsOptionsBuilder<TimeJobEntity, CronJobEntity>(
            new JobsExecutionContext(),
            scheduler,
            new ServiceCollection()
        );

        jobsBuilder.SetSignalEarlyReplyLifetime(TimeSpan.FromHours(12));
        jobsBuilder.SetSignalTombstoneRetention(TimeSpan.FromDays(7));
        scheduler.SignalEarlyReplyLifetime.Should().Be(TimeSpan.FromHours(12));
        scheduler.SignalTombstoneRetention.Should().Be(TimeSpan.FromDays(7));

        var badEarly = () => jobsBuilder.SetSignalEarlyReplyLifetime(TimeSpan.Zero);
        badEarly.Should().Throw<ArgumentOutOfRangeException>();

        var badTombstone = () => jobsBuilder.SetSignalTombstoneRetention(TimeSpan.FromSeconds(-1));
        badTombstone.Should().Throw<ArgumentOutOfRangeException>();

        scheduler.MaxUnmatchedSignalReplies.Should().Be(SchedulerOptionsBuilder.DefaultMaxUnmatchedSignalReplies);
        var badCapServices = new ServiceCollection();
        var badCap = () =>
            badCapServices.AddHeadlessJobs(jobs => jobs.ConfigureScheduler(s => s.MaxUnmatchedSignalReplies = 0));
        badCap.Should().Throw<InvalidOperationException>().WithMessage("*MaxUnmatchedSignalReplies*");
    }

    [Fact]
    public void payload_digest_is_identical_with_gzip_on_and_off()
    {
        var payload = new PaymentPayload("tx-abc", 123.45m);
        var plainOptions = new JobsRequestSerializationOptions { UseGZipCompression = false };
        var gzipOptions = new JobsRequestSerializationOptions { UseGZipCompression = true };

        var (uncompressedPayload, uncompressedDigest) = JobsValueSerialization.SerializeWithDigest(
            payload,
            typeof(PaymentPayload),
            plainOptions,
            maxUncompressedBytes: 1024 * 1024
        );
        var (compressedPayload, compressedDigest) = JobsValueSerialization.SerializeWithDigest(
            payload,
            typeof(PaymentPayload),
            gzipOptions,
            maxUncompressedBytes: 1024 * 1024
        );

        uncompressedDigest.Should().Be(compressedDigest);
        uncompressedDigest.Should().HaveLength(64);
        uncompressedPayload.Should().NotEqual(compressedPayload);

        JobsValueSerialization
            .Deserialize<PaymentPayload>(uncompressedPayload, plainOptions, 1024 * 1024)
            .Should()
            .Be(payload);
        JobsValueSerialization
            .Deserialize<PaymentPayload>(compressedPayload, plainOptions, 1024 * 1024)
            .Should()
            .Be(payload);
    }

    [Fact]
    public void edit_guard_blocks_mutating_wait_fields_on_workflow_steps()
    {
        var waitRow = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            WorkflowId = Guid.NewGuid(),
            Function = JobContract.WorkflowWaitFunction,
            SignalName = _Payment.Name,
            SignalVersion = _Payment.Version,
            SignalOccurrence = "occ-1",
            WaitTimeoutTicks = TimeSpan.FromMinutes(5).Ticks,
        };

        TimeJobEditGuard.IsEditable(waitRow).Should().BeFalse();
        TimeJobEditGuard.HasCallerSuppliedWorkflowMetadata(waitRow).Should().BeTrue();
        TimeJobEditGuard.RuntimeProperties.Should().Contain(nameof(TimeJobEntity.WaitArmedAt));
    }

    [Fact]
    public async Task in_memory_store_enforces_direct_validation_zero_slack_and_subtree_walk_stop()
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(fakeTime);
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<SignalTestModule>();
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var now = host.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;

            // 1. Direct store validation rejects malformed wait entity (missing signal metadata).
            var malformedWfId = Guid.NewGuid();
            var malformedRoot = new TimeJobEntity
            {
                Id = malformedWfId,
                WorkflowId = malformedWfId,
                Function = SignalTestModule.FunctionName,
                Status = JobStatus.Idle,
                ExecutionTime = now,
                Children =
                [
                    new TimeJobEntity
                    {
                        Id = Guid.NewGuid(),
                        WorkflowId = malformedWfId,
                        ParentId = malformedWfId,
                        Function = JobContract.WorkflowWaitFunction,
                        RunCondition = RunCondition.OnSuccess,
                        Status = JobStatus.Idle,
                        // Missing SignalName / SignalVersion / SignalOccurrence / WaitTimeoutTicks!
                    },
                ],
            };
            var malformedAdd = () =>
                store.AddWorkflowAsync(
                    new JobWorkflowInstanceEntity
                    {
                        Id = malformedWfId,
                        Name = "malformed",
                        RootFunction = SignalTestModule.FunctionName,
                        Status = JobWorkflowStatus.Running,
                    },
                    malformedRoot,
                    new TimeJobEntity
                    {
                        Id = Guid.NewGuid(),
                        WorkflowId = malformedWfId,
                        Function = JobContract.WorkflowCompletionFunction,
                        Status = JobStatus.Idle,
                    },
                    seeder: null,
                    AbortToken
                );
            await malformedAdd.Should().ThrowAsync<InvalidOperationException>();

            // 2. Direct store rejects wait with JoinGroupId (fan-out branch wait).
            var fanOutWaitWfId = Guid.NewGuid();
            var fanOutWaitRoot = new TimeJobEntity
            {
                Id = fanOutWaitWfId,
                WorkflowId = fanOutWaitWfId,
                Function = SignalTestModule.FunctionName,
                Status = JobStatus.Idle,
                ExecutionTime = now,
                Children =
                [
                    new TimeJobEntity
                    {
                        Id = Guid.NewGuid(),
                        WorkflowId = fanOutWaitWfId,
                        ParentId = fanOutWaitWfId,
                        Function = JobContract.WorkflowWaitFunction,
                        RunCondition = RunCondition.OnSuccess,
                        Status = JobStatus.Idle,
                        JoinId = Guid.NewGuid(),
                        SignalName = _Payment.Name,
                        SignalVersion = _Payment.Version,
                        SignalOccurrence = "fanout-occ",
                        WaitTimeoutTicks = TimeSpan.FromMinutes(1).Ticks,
                    },
                ],
            };
            var fanOutWaitAdd = () =>
                store.AddWorkflowAsync(
                    new JobWorkflowInstanceEntity
                    {
                        Id = fanOutWaitWfId,
                        Name = "fanout-wait",
                        RootFunction = SignalTestModule.FunctionName,
                        Status = JobWorkflowStatus.Running,
                    },
                    fanOutWaitRoot,
                    new TimeJobEntity
                    {
                        Id = Guid.NewGuid(),
                        WorkflowId = fanOutWaitWfId,
                        Function = JobContract.WorkflowCompletionFunction,
                        Status = JobStatus.Idle,
                    },
                    seeder: null,
                    AbortToken
                );
            await fanOutWaitAdd.Should().ThrowAsync<InvalidOperationException>();

            // 3. Zero-slack wait claim on InMemory via QueueTimeJobsAsync & AcquireImmediateTimeJobsAsync:
            //    with FakeTimeProvider, an ordinary job due 600ms ahead (inside 1s due slack) IS claimed, while an
            //    armed wait at the exact same future due time AND an unarmed wait (ExecutionTime == null) are NOT.
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var zsCorr = Guid.NewGuid().ToString("N");
            var zsBuilder = JobWorkflow.Named("mem-zero-slack").Start(new SignalStepArgs(zsCorr, "start"));
            zsBuilder
                .Root.Named("start")
                .WaitFor(_Payment, $"mem-zs-{zsCorr}", TimeSpan.FromMilliseconds(600))
                .Named("wait");
            var zsWfId = await scheduler.EnqueueAsync(zsBuilder.Build(), AbortToken);

            // Unarmed wait (before parent settles) must NOT be claimed by QueueTimeJobsAsync or AcquireImmediateTimeJobsAsync.
            var unarmedWait = (await JobsSignalScenarios.LoadWorkflowStepsAsync(store, zsWfId, AbortToken)).Single(s =>
                string.Equals(s.StepName, "wait", StringComparison.Ordinal)
            );
            (await store.QueueTimeJobsAsync([unarmedWait], AbortToken).ToArrayAsync(AbortToken)).Should().BeEmpty();
            (await store.AcquireImmediateTimeJobsAsync([unarmedWait.Id], AbortToken)).Should().BeEmpty();

            var claimedZsRoot = (await store.AcquireImmediateTimeJobsAsync([zsWfId], AbortToken)).Single();
            await JobsSignalScenarios.SettleSucceededAsync(store, claimedZsRoot, fakeTime, AbortToken);
            var futureWait = (await JobsSignalScenarios.LoadWorkflowStepsAsync(store, zsWfId, AbortToken)).Single(s =>
                string.Equals(s.StepName, "wait", StringComparison.Ordinal)
            );
            var controlId = await scheduler.ScheduleAsync(
                new SignalStepArgs(zsCorr, "control"),
                new DateTimeOffset(futureWait.ExecutionTime!.Value, TimeSpan.Zero),
                AbortToken
            );
            var controlRow = (await store.GetTimeJobByIdAsync(controlId, AbortToken))!;

            // Ordinary control job at the exact same future due time inside JobsDueSlack IS claimed; wait is NOT.
            var directClaimed = await store
                .QueueTimeJobsAsync([controlRow, futureWait], AbortToken)
                .ToArrayAsync(AbortToken);
            directClaimed.Select(static x => x.Id).Should().Equal(controlId);
            (await store.AcquireImmediateTimeJobsAsync([futureWait.Id], AbortToken)).Should().BeEmpty();

            // 4. Subtree lease walk stops at wait on InMemory.
            var corr = Guid.NewGuid().ToString("N");
            var b = JobWorkflow
                .Named("mem-walk")
                .Start(new SignalStepArgs(corr, "start"), new DateTimeOffset(now.AddSeconds(-5), TimeSpan.Zero));
            b.Root.Named("start")
                .WaitFor(_Payment, $"mem-walk-{corr}", TimeSpan.FromMinutes(5))
                .Named("wait")
                .Then(new SignalStepArgs(corr, "after"))
                .Named("after");
            var walkWfId = await scheduler.EnqueueAsync(b.Build(), AbortToken);

            var claimed = await store.QueueTimedOutTimeJobsAsync(AbortToken).ToArrayAsync(AbortToken);
            claimed.Select(x => x.Id).Should().Contain(walkWfId);

            var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, walkWfId, AbortToken);
            steps
                .Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal))
                .Lease.Holder.Should()
                .BeNull();
            steps
                .Single(s => string.Equals(s.StepName, "after", StringComparison.Ordinal))
                .Lease.Holder.Should()
                .BeNull();
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }
}
