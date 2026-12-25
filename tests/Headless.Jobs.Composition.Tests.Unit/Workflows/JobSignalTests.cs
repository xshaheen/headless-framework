// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.Metrics;
using Headless;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Infrastructure;
using Headless.Jobs.Internal;
using Headless.MultiTenancy;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
                    [],
                    deadlineDuration: null,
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
                    [],
                    deadlineDuration: null,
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

            // 5. Claiming a due wait leaves its Catch and OnSuccess descendants' Lease.Holder/Generation untouched.
            var dueCorr = Guid.NewGuid().ToString("N");
            var dueBuilder = JobWorkflow.Named("mem-due-wait-claim").Start(new SignalStepArgs(dueCorr, "start"));
            var dueWaitNode = dueBuilder
                .Root.Named("start")
                .WaitFor(_Payment, $"mem-due-{dueCorr}", TimeSpan.FromSeconds(5))
                .Named("wait");
            dueWaitNode.Then(new SignalStepArgs(dueCorr, "on-success")).Named("on-success");
            dueWaitNode.Catch(new SignalStepArgs(dueCorr, "on-timeout")).Named("on-timeout");
            var dueWfId = await scheduler.EnqueueAsync(dueBuilder.Build(), AbortToken);

            var claimedDueRoot = (await store.AcquireImmediateTimeJobsAsync([dueWfId], AbortToken)).Single();
            await JobsSignalScenarios.SettleSucceededAsync(store, claimedDueRoot, fakeTime, AbortToken);

            fakeTime.Advance(TimeSpan.FromSeconds(10));
            var dueStepsBefore = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, dueWfId, AbortToken);
            var dueWaitRow = dueStepsBefore.Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal));
            var claimedWait = (await store.AcquireImmediateTimeJobsAsync([dueWaitRow.Id], AbortToken)).Single();
            claimedWait.Id.Should().Be(dueWaitRow.Id);
            claimedWait.Children.Should().BeEmpty();

            var dueStepsAfter = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, dueWfId, AbortToken);
            var onSuccessRow = dueStepsAfter.Single(s =>
                string.Equals(s.StepName, "on-success", StringComparison.Ordinal)
            );
            var onTimeoutRow = dueStepsAfter.Single(s =>
                string.Equals(s.StepName, "on-timeout", StringComparison.Ordinal)
            );
            onSuccessRow.Lease.Holder.Should().BeNull();
            onSuccessRow.Lease.Generation.Should().Be(0);
            onTimeoutRow.Lease.Holder.Should().BeNull();
            onTimeoutRow.Lease.Generation.Should().Be(0);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_reject_blank_ambient_tenant_for_implicit_and_explicit_signal_sends()
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<TimeProvider>(fakeTime);
        builder.Services.Configure<JobsTenancyOptions>(options =>
        {
            options.PropagateTenant = true;
            options.RejectCrossTenantEnqueue = true;
        });
        builder.Services.AddHeadlessJobs(jobs => jobs.AddModule<SignalTestModule>());

        using var host = builder.Build();
        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var currentTenant = host.Services.GetRequiredService<ICurrentTenant>();
        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        using (currentTenant.Change("   "))
        {
            var implicitAct = () =>
                scheduler.SignalAsync(_Payment, "blank-ambient-implicit", new PaymentPayload("t1", 1m), AbortToken);
            await implicitAct.Should().ThrowAsync<JobValidationException>();

            var explicitAct = () =>
                scheduler.SignalAsync(
                    _Payment,
                    "blank-ambient-explicit",
                    new PaymentPayload("t2", 2m),
                    new JobSignalOptions { TenantId = "tenant-a" },
                    AbortToken
                );
            await explicitAct.Should().ThrowAsync<JobValidationException>();
        }

        (await store.GetUnmatchedSignalRepliesAsync(10, AbortToken))
            .Should()
            .BeEmpty("rejected sends under a blank ambient tenant must write nothing");
    }

    [Fact]
    public async Task should_redact_identifiers_in_signal_warnings_and_report_enqueue_replaced_expired_replies()
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        var logs = new ConcurrentQueue<(EventId EventId, string Message)>();
        var logProvider = new _CaptureLoggerProvider(logs);

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<TimeProvider>(fakeTime);
        builder.Services.AddSingleton<ILoggerProvider>(logProvider);
        builder.Services.Configure<JobsTenancyOptions>(options => options.PropagateTenant = true);
        builder.Services.AddHeadlessJobs(jobs =>
        {
            jobs.AddModule<SignalTestModule>();
            jobs.SetSignalEarlyReplyLifetime(TimeSpan.FromSeconds(30));
            // The dispatcher runs due jobs even before the host starts, and would race the manual claim below.
            jobs.DisableBackgroundServices();
        });

        using var host = builder.Build();
        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var currentTenant = host.Services.GetRequiredService<ICurrentTenant>();

        const string sensitiveOccurrence = "ssn-999-00-1234";
        const string sensitiveTenant = "acme-secret-tenant";

        var expiredCounter = 0L;
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Name, "headless.jobs.signals.early_replies.expired", StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref expiredCounter, value));
        meterListener.Start();

        using (currentTenant.Change(sensitiveTenant))
        {
            (await scheduler.SignalAsync(_Payment, sensitiveOccurrence, new PaymentPayload("exp", 1m), AbortToken))
                .Should()
                .Be(JobSignalOutcome.Stored);

            // Advance past early-reply lifetime WITHOUT running the sweep, then enqueue a wait reserving the same key.
            fakeTime.Advance(TimeSpan.FromMinutes(2));

            var wf = JobWorkflow.Named("replace-expired").Start(new SignalStepArgs("c1", "start"));
            wf.Root.Named("start").WaitFor(_Payment, sensitiveOccurrence, TimeSpan.FromMinutes(5)).Named("wait");
            await scheduler.EnqueueAsync(wf.Build(), AbortToken);
        }

        Interlocked
            .Read(ref expiredCounter)
            .Should()
            .BeGreaterThanOrEqualTo(1, "enqueue replacing an expired unmatched reply must increment the expiry metric");
        var expiryWarnings = logs.Where(x => x.EventId.Id == 3245).ToArray();
        expiryWarnings.Should().NotBeEmpty();
        expiryWarnings
            .Should()
            .AllSatisfy(w =>
            {
                w.Message.Should().NotContain(sensitiveOccurrence);
                w.Message.Should().NotContain(sensitiveTenant);
                w.Message.Should().Contain(_Payment.Name);
                w.Message.Should().Contain("tenant");
            });

        // Also trigger version-mismatch discard warning (3246) and verify raw occurrence is omitted.
        const string mismatchOccurrence = "account-secret-777";
        (await scheduler.SignalAsync(_PaymentV2, mismatchOccurrence, new PaymentPayload("v2", 2m), AbortToken))
            .Should()
            .Be(JobSignalOutcome.Stored);
        var wf2 = JobWorkflow.Named("discard-v2").Start(new SignalStepArgs("c2", "start"));
        wf2.Root.Named("start").WaitFor(_Payment, mismatchOccurrence, TimeSpan.FromMinutes(5)).Named("wait");
        var wf2Id = await scheduler.EnqueueAsync(wf2.Build(), AbortToken);
        var claimedRoot = (await store.AcquireImmediateTimeJobsAsync([wf2Id], AbortToken)).Single();
        await JobsSignalScenarios.SettleSucceededAsync(store, claimedRoot, fakeTime, AbortToken);

        var mismatchWarnings = logs.Where(x => x.EventId.Id == 3246).ToArray();
        mismatchWarnings.Should().NotBeEmpty();
        mismatchWarnings
            .Should()
            .AllSatisfy(w =>
            {
                w.Message.Should().NotContain(mismatchOccurrence);
                w.Message.Should().Contain(_Payment.Name);
            });
    }

    [Fact]
    public async Task should_arbitrate_stranded_wait_held_reply_against_immutable_deadline_in_memory()
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<TimeProvider>(fakeTime);
        builder.Services.AddHeadlessJobs(jobs => jobs.AddModule<SignalTestModule>());

        using var host = builder.Build();
        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var now = fakeTime.GetUtcNow();

        // Case A: parent settled at T0, wait timeout 10s (due = T0+10s), wait stranded Reserved; signal sent at T0+15s
        // must NOT be delivered — it settles timeout in place and returns Closed.
        var lateWfId = Guid.NewGuid();
        var lateWaitId = Guid.NewGuid();
        var lateOcc = $"stranded-late-{Guid.NewGuid():N}";
        await store.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = lateWfId,
                Name = "stranded-late",
                RootFunction = SignalTestModule.FunctionName,
                Status = JobWorkflowStatus.Running,
            },
            new TimeJobEntity
            {
                Id = lateWfId,
                WorkflowId = lateWfId,
                Function = SignalTestModule.FunctionName,
                Status = JobStatus.Succeeded,
                ExecutedAt = now,
                CreatedAt = now,
                UpdatedAt = now,
                Children =
                [
                    new TimeJobEntity
                    {
                        Id = lateWaitId,
                        WorkflowId = lateWfId,
                        ParentId = lateWfId,
                        Function = JobContract.WorkflowWaitFunction,
                        RunCondition = RunCondition.OnSuccess,
                        Status = JobStatus.Idle,
                        SignalName = _Payment.Name,
                        SignalVersion = _Payment.Version,
                        SignalOccurrence = lateOcc,
                        WaitTimeoutTicks = TimeSpan.FromSeconds(10).Ticks,
                        CreatedAt = now,
                        UpdatedAt = now,
                    },
                ],
            },
            new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                WorkflowId = lateWfId,
                Function = JobContract.WorkflowCompletionFunction,
                Status = JobStatus.Idle,
            },
            [],
            deadlineDuration: null,
            seeder: null,
            AbortToken
        );

        fakeTime.Advance(TimeSpan.FromSeconds(15));
        (await scheduler.SignalAsync(_Payment, lateOcc, new PaymentPayload("too-late", 1m), AbortToken))
            .Should()
            .Be(JobSignalOutcome.Closed);
        var lateWait = (await store.GetTimeJobByIdAsync(lateWaitId, AbortToken))!;
        lateWait.Status.Should().Be(JobStatus.Failed);
        lateWait.FailureFingerprint.Should().Be(JobFailureFingerprints.WaitTimedOut);

        // Case B: on-time held reply (ReceivedAt = T0+5s < due T0+10s) must still be consumed when recovery runs at T0+30s.
        var onTimeBase = fakeTime.GetUtcNow();
        var onTimeWfId = Guid.NewGuid();
        var onTimeWaitId = Guid.NewGuid();
        var onTimeOcc = $"stranded-ontime-{Guid.NewGuid():N}";
        await store.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = onTimeWfId,
                Name = "stranded-ontime",
                RootFunction = SignalTestModule.FunctionName,
                Status = JobWorkflowStatus.Running,
            },
            new TimeJobEntity
            {
                Id = onTimeWfId,
                WorkflowId = onTimeWfId,
                Function = SignalTestModule.FunctionName,
                Status = JobStatus.Succeeded,
                ExecutedAt = onTimeBase,
                CreatedAt = onTimeBase,
                UpdatedAt = onTimeBase,
                Children =
                [
                    new TimeJobEntity
                    {
                        Id = onTimeWaitId,
                        WorkflowId = onTimeWfId,
                        ParentId = onTimeWfId,
                        Function = JobContract.WorkflowWaitFunction,
                        RunCondition = RunCondition.OnSuccess,
                        Status = JobStatus.Idle,
                        SignalName = _Payment.Name,
                        SignalVersion = _Payment.Version,
                        SignalOccurrence = onTimeOcc,
                        WaitTimeoutTicks = TimeSpan.FromSeconds(10).Ticks,
                        CreatedAt = onTimeBase,
                        UpdatedAt = onTimeBase,
                    },
                ],
            },
            new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                WorkflowId = onTimeWfId,
                Function = JobContract.WorkflowCompletionFunction,
                Status = JobStatus.Idle,
            },
            [],
            deadlineDuration: null,
            seeder: null,
            AbortToken
        );

        fakeTime.Advance(TimeSpan.FromSeconds(5));
        (await scheduler.SignalAsync(_Payment, onTimeOcc, new PaymentPayload("on-time", 2m), AbortToken))
            .Should()
            .Be(JobSignalOutcome.Stored);

        fakeTime.Advance(TimeSpan.FromSeconds(25));
        await store.ReclaimStalledTimeJobsAsync(AbortToken);
        var recoveredWait = (await store.GetTimeJobByIdAsync(onTimeWaitId, AbortToken))!;
        recoveredWait.Status.Should().Be(JobStatus.Succeeded);
    }

    [Fact]
    public async Task should_persist_list_attach_and_sweep_signals_on_sqlite_and_skip_wait_probe_on_wait_free_steps()
    {
        // Use a past instant relative to SQLite's built-in 'now' so AcquireImmediateTimeJobsAsync sees the step due.
        var clock = new FakeTimeProvider(new DateTimeOffset(2020, 1, 1, 12, 0, 0, TimeSpan.Zero));
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        var commandCounter = new _SqlCaptureInterceptor();
        var options = new DbContextOptionsBuilder<JobsDbContext>()
            .UseSqlite(connection)
            .UseApplicationServiceProvider(
                new ServiceCollection()
                    .AddSingleton(new JobsStorageOptions())
                    .AddSingleton(new JobsSqlDialect(SqliteDialect.Instance))
                    .BuildServiceProvider()
            )
            .AddInterceptors(commandCounter)
            .Options;

        await using (var schema = new JobsDbContext(options))
        {
            await schema.Database.EnsureCreatedAsync(AbortToken);
        }

        var contexts = new _OptionsDbContextFactory(options);
        var guids = new SequentialGuidGenerator(SequentialGuidType.Version7);
        var ownerIdentity = new _FixedOwnerIdentity("sqlite-signal-node");
        var schedulerOptions = new SchedulerOptionsBuilder();
        var store = new JobsEfCorePersistenceProvider<JobsDbContext, TimeJobEntity, CronJobEntity>(
            contexts,
            options,
            clock,
            guids,
            ownerIdentity,
            schedulerOptions,
            cache: null,
            new EfCoreCasJobsClaimStrategy<JobsDbContext, TimeJobEntity, CronJobEntity>(
                contexts,
                clock,
                guids,
                ownerIdentity,
                schedulerOptions
            ),
            NullLogger.Instance
        );

        // 1. SQLite portable signal send, keyset-paged list, expiry sweep, and live attachment on enqueue.
        var payload = "{\"tx\":\"sq-1\"}"u8.ToArray();
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(payload));
        var send1 = await store.SendWorkflowSignalAsync(
            new JobSignalSendRequest
            {
                SignalName = _Payment.Name,
                Version = _Payment.Version,
                Occurrence = "sq-occ-1",
                Payload = payload,
                PayloadDigest = digest,
                EarlyReplyLifetime = TimeSpan.FromMinutes(1),
                MaxUnmatchedReplies = 10,
            },
            AbortToken
        );
        send1.Outcome.Should().Be(JobSignalOutcome.Stored);

        clock.Advance(TimeSpan.FromSeconds(5));
        var send2 = await store.SendWorkflowSignalAsync(
            new JobSignalSendRequest
            {
                SignalName = _Payment.Name,
                Version = _Payment.Version,
                Occurrence = "sq-occ-2",
                Payload = payload,
                PayloadDigest = digest,
                EarlyReplyLifetime = TimeSpan.FromHours(1),
                MaxUnmatchedReplies = 10,
            },
            AbortToken
        );
        send2.Outcome.Should().Be(JobSignalOutcome.Stored);

        var page1 = await store.GetUnmatchedSignalRepliesAsync(1, after: null, AbortToken);
        page1.Should().ContainSingle().Which.Occurrence.Should().Be("sq-occ-2");
        var cursor = new JobUnmatchedSignalCursor
        {
            ReceivedAt = page1[0].ReceivedAt,
            ScopeKey = JobContract.CanonicalScopeKey(page1[0].TenantId),
            SignalName = page1[0].SignalName,
            Occurrence = page1[0].Occurrence,
        };
        var page2 = await store.GetUnmatchedSignalRepliesAsync(10, cursor, AbortToken);
        page2.Should().ContainSingle().Which.Occurrence.Should().Be("sq-occ-1");

        // Advance past sq-occ-1's 1-minute lifetime (sq-occ-2 still live) and sweep.
        clock.Advance(TimeSpan.FromMinutes(2));
        var swept = await store.SweepExpiredSignalKeysAsync(10, AbortToken);
        swept.ExpiredUnmatchedReplies.Should().ContainSingle().Which.Occurrence.Should().Be("sq-occ-1");

        // Enqueue attaches still-live sq-occ-2.
        var wfId = Guid.NewGuid();
        var waitId = Guid.NewGuid();
        var now = clock.GetUtcNow();
        await store.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = wfId,
                Name = "sqlite-attach",
                RootFunction = SignalTestModule.FunctionName,
                Status = JobWorkflowStatus.Running,
            },
            new TimeJobEntity
            {
                Id = wfId,
                WorkflowId = wfId,
                Function = SignalTestModule.FunctionName,
                Status = JobStatus.Idle,
                ExecutionTime = now.UtcDateTime,
                CreatedAt = now,
                UpdatedAt = now,
                Children =
                [
                    new TimeJobEntity
                    {
                        Id = waitId,
                        WorkflowId = wfId,
                        ParentId = wfId,
                        Function = JobContract.WorkflowWaitFunction,
                        RunCondition = RunCondition.OnSuccess,
                        Status = JobStatus.Idle,
                        SignalName = _Payment.Name,
                        SignalVersion = _Payment.Version,
                        SignalOccurrence = "sq-occ-2",
                        WaitTimeoutTicks = TimeSpan.FromMinutes(5).Ticks,
                        CreatedAt = now,
                        UpdatedAt = now,
                    },
                ],
            },
            new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                WorkflowId = wfId,
                Function = JobContract.WorkflowCompletionFunction,
                Status = JobStatus.Idle,
            },
            [],
            deadlineDuration: null,
            seeder: null,
            AbortToken
        );

        (await store.GetUnmatchedSignalRepliesAsync(10, after: null, AbortToken)).Should().BeEmpty();

        // 2. Wait-free workflow step carries HasDirectWaitChild == false and settles WITHOUT probing JobSignalKeys
        //    or querying for unarmed wait children.
        var wfNoWaitId = Guid.NewGuid();
        await store.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = wfNoWaitId,
                Name = "sqlite-no-wait",
                RootFunction = SignalTestModule.FunctionName,
                Status = JobWorkflowStatus.Running,
            },
            new TimeJobEntity
            {
                Id = wfNoWaitId,
                WorkflowId = wfNoWaitId,
                Function = SignalTestModule.FunctionName,
                Status = JobStatus.Idle,
                ExecutionTime = now.UtcDateTime,
                CreatedAt = now,
                UpdatedAt = now,
            },
            new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                WorkflowId = wfNoWaitId,
                Function = JobContract.WorkflowCompletionFunction,
                Status = JobStatus.Idle,
            },
            [],
            deadlineDuration: null,
            seeder: null,
            AbortToken
        );

        var claimedNoWait = (await store.AcquireImmediateTimeJobsAsync([wfNoWaitId], AbortToken)).Single();
        claimedNoWait.HasDirectWaitChild.Should().BeFalse();

        commandCounter.Clear();
        var settleState = new JobExecutionState
        {
            JobId = claimedNoWait.Id,
            WorkflowId = wfNoWaitId,
            FunctionName = claimedNoWait.Function,
            Type = JobType.TimeJob,
            ClaimOwner = claimedNoWait.Lease.Holder,
            ClaimGeneration = claimedNoWait.Lease.Generation,
            HasDirectWaitChild = claimedNoWait.HasDirectWaitChild,
        };
        settleState.SetProperty(static x => x.Status, JobStatus.Succeeded).SetProperty(static x => x.ExecutedAt, now);

        (await store.UpdateTimeJobAsync(settleState, AbortToken)).Should().Be(1);
        commandCounter
            .ExecutedSql.Should()
            .NotContain(
                static sql =>
                    sql.Contains("JobSignalKeys", StringComparison.OrdinalIgnoreCase)
                    || sql.Contains(JobContract.WorkflowWaitFunction, StringComparison.Ordinal),
                "wait-free workflow steps must skip the wait-arming probe"
            );
    }

    [Fact]
    public async Task scheduler_restart_cancelling_right_after_delay_completes_releases_or_dispatches_parked_claims()
    {
        var clock = new _ControlledTimerTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var parkedJobId = Guid.NewGuid();
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var manager = Substitute.For<IInternalJobManager>();
        var callCount = 0;
        manager
            .GetNextJobs(Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    var now = clock.GetUtcNow().UtcDateTime;
                    var item = new JobExecutionState
                    {
                        JobId = parkedJobId,
                        FunctionName = SignalTestModule.FunctionName,
                        Type = JobType.TimeJob,
                        ClaimOwner = "node-a",
                        ClaimGeneration = 1,
                    };
                    return Task.FromResult((new JobsWakeSchedule(now, now), new[] { item }));
                }

                return Task.FromResult((JobsWakeSchedule.Idle, Array.Empty<JobExecutionState>()));
            });
        manager
            .SetTickersInProgress(Arg.Any<JobExecutionState[]>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var items = ci.Arg<JobExecutionState[]>();
                if (items.Any(x => x.JobId == parkedJobId))
                {
                    dispatched.TrySetResult();
                }

                return Task.FromResult(Array.Empty<JobExecutionState>());
            });
        manager
            .ReleaseAcquiredResources(Arg.Any<JobExecutionState[]?>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var items = ci.Arg<JobExecutionState[]?>();
                if (items?.Any(x => x.JobId == parkedJobId) == true)
                {
                    released.TrySetResult();
                }

                return Task.CompletedTask;
            });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessJobs(jobs => jobs.AddModule<SignalTestModule>());
        services.AddSingleton(manager);

        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<JobsActivationBarrier>().MarkCompleted();
        var service = provider.GetRequiredService<JobsSchedulerBackgroundService>();

        await service.StartAsync(AbortToken);
        try
        {
            // Wait until the loop has claimed the due row and parked on the 1ms pre-dispatch delay.
            var delayTimer = await clock.WaitForTimerAsync(TimeSpan.FromMilliseconds(1), AbortToken);

            // Schedule a debounced restart so its 50ms timer is armed, then fire the 1ms delay and immediately
            // fire the restart callback before the delay continuation can re-enter the while loop.
            service.Restart();
            var restartTimer = await clock.WaitForTimerAsync(TimeSpan.FromMilliseconds(50), AbortToken);

            delayTimer.Fire();
            restartTimer.Fire();

            var settled = await Task.WhenAny(dispatched.Task, released.Task)
                .WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
            settled.Should().NotBeNull("a parked Queued claim must be either dispatched or released, never dropped");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    // create-timer: fires the 1ms pre-dispatch delay and the 50ms restart debounce timer back-to-back to exercise cancellation right after Delay completes.
    private sealed class _ControlledTimerTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private readonly ConcurrentQueue<(_ControlledTimer Timer, TimeSpan DueTime)> _created = new();
        private readonly Lock _waitersLock = new();
        private readonly List<(TimeSpan Expected, TaskCompletionSource<_ControlledTimer> Tcs)> _waiters = [];

        public override DateTimeOffset GetUtcNow() => start;

        public Task<_ControlledTimer> WaitForTimerAsync(TimeSpan dueTime, CancellationToken ct)
        {
            lock (_waitersLock)
            {
                if (_TryTake(dueTime, out var existing))
                {
                    return Task.FromResult(existing);
                }

                var tcs = new TaskCompletionSource<_ControlledTimer>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                _waiters.Add((dueTime, tcs));
                return tcs.Task.WaitAsync(ct);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new _ControlledTimer(callback, state);
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                _Publish(timer, dueTime);
            }

            return timer;
        }

        private void _Publish(_ControlledTimer timer, TimeSpan dueTime)
        {
            lock (_waitersLock)
            {
                for (var i = 0; i < _waiters.Count; i++)
                {
                    if (_waiters[i].Expected == dueTime)
                    {
                        var tcs = _waiters[i].Tcs;
                        _waiters.RemoveAt(i);
                        tcs.TrySetResult(timer);
                        return;
                    }
                }

                _created.Enqueue((timer, dueTime));
            }
        }

        private bool _TryTake(TimeSpan dueTime, [NotNullWhen(true)] out _ControlledTimer? found)
        {
            var skipped = new List<(_ControlledTimer, TimeSpan)>();
            found = null;
            while (_created.TryDequeue(out var entry))
            {
                if (found is null && entry.DueTime == dueTime)
                {
                    found = entry.Timer;
                }
                else
                {
                    skipped.Add(entry);
                }
            }

            foreach (var item in skipped)
            {
                _created.Enqueue(item);
            }

            return found is not null;
        }

        internal sealed class _ControlledTimer(TimerCallback callback, object? state) : ITimer
        {
            private int _disposed;

            public void Fire()
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    callback(state);
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => Volatile.Read(ref _disposed) == 0;

            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class _CaptureLoggerProvider(ConcurrentQueue<(EventId EventId, string Message)> logs)
        : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new _CaptureLogger(logs);

        public void Dispose() { }

        private sealed class _CaptureLogger(ConcurrentQueue<(EventId EventId, string Message)> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            ) => logs.Enqueue((eventId, formatter(state, exception)));
        }
    }

    private sealed class _SqlCaptureInterceptor : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> _commands = new();

        public IReadOnlyList<string> ExecutedSql => [.. _commands];

        public void Clear() => _commands.Clear();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            _commands.Enqueue(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default
        )
        {
            _commands.Enqueue(command.CommandText);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class _OptionsDbContextFactory(DbContextOptions<JobsDbContext> options)
        : IDbContextFactory<JobsDbContext>
    {
        public JobsDbContext CreateDbContext() => new(options);
    }

    private sealed class _FixedOwnerIdentity(string owner) : IJobsOwnerIdentity
    {
        public string DisplayOwner => owner;

        public CancellationToken MembershipLostToken => CancellationToken.None;

        public CancellationToken GetMembershipLostToken(string? claimOwner) => MembershipLostToken;

        public ValueTask<bool> WaitForMembershipAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(false);

        public bool TryGetStampOwner([NotNullWhen(true)] out string? stampOwner)
        {
            stampOwner = owner;
            return true;
        }
    }
}
