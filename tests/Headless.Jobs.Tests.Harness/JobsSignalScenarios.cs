// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.MultiTenancy;
using Headless.Reliability;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-store conformance scenarios for durable workflow waits and typed external signals:
/// every <see cref="JobSignalOutcome"/>, redelivery before and after workflow deletion, signal timing
/// (before enqueue, before arming, while armed, overdue before sweep, after closing), concurrent races
/// (signal vs timeout, signal vs cancel, early reply vs enqueue), crash recovery around arming and
/// version-mismatched early replies, graph topologies (chained waits, leaf wait, pruned decision path,
/// failed parent keeping key reserved, wait followed by fan-out + join + catch), tenancy rules,
/// held-reply lifetime preservation, bounded sweeps, metrics/logs, and dashboard projections.
/// Runs identically on InMemory, PostgreSQL, SQL Server (RC), and SQL Server (RCSI).
/// </summary>
public static class JobsSignalScenarios
{
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Early-reply lifetime of the host that runs <see cref="HeldReplyOutlivesEarlyReplyLifetimeCapAndBoundedSweepAsync" />.
    /// A reply that expires before the enqueue attaches it is discarded by design, so the lifetime leaves room for a
    /// slow database between the two calls.
    /// </summary>
    public static readonly TimeSpan EarlyReplyLifetime = TimeSpan.FromSeconds(5);

    public static readonly JobSignalKey<PaymentReceipt> PaymentKeyV1 = new("tests.payment.captured", "v1");
    public static readonly JobSignalKey<PaymentReceipt> PaymentKeyV2 = new("tests.payment.captured", "v2");
    public static readonly JobSignalKey<ShipmentReceipt> ShipmentKeyV1 = new("tests.shipment.confirmed", "v1");
    public static readonly JobDecisionPath ChooseWaitPath = new("wait-path");
    public static readonly JobDecisionPath ChooseSkipPath = new("skip-path");

    public static async Task OutcomesRedeliveryAndPostDeleteTombstoneAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var manager = services.GetRequiredService<ITimeJobManager<TimeJobEntity>>();
        var correlation = Guid.NewGuid().ToString("N");
        var probe = SignalTestModule.RegisterRun(correlation);
        var occurrence = $"ord-{correlation}";

        var builder = JobWorkflow.Named("signal-outcomes").Start(new SignalStepArgs(correlation, "start"));
        builder
            .Root.Named("start")
            .WaitFor(PaymentKeyV1, occurrence, TimeSpan.FromMinutes(10))
            .Named("await-payment")
            .Then(new SignalStepArgs(correlation, "read-payment"))
            .Named("after-payment");

        var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);
        await _WaitForWaitArmedAsync(store, workflowId, "await-payment", ct);

        var receipt = new PaymentReceipt("tx-100", 42.50m);
        (await scheduler.SignalAsync(PaymentKeyV1, occurrence, receipt, ct)).Should().Be(JobSignalOutcome.Delivered);

        var completed = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
            scheduler,
            workflowId,
            _WaitBudget,
            ct
        );
        completed.Status.Should().Be(JobWorkflowStatus.Succeeded);
        probe.Executed.Should().Equal("start", "read-payment");
        probe.PaymentReceipts.Should().Equal(receipt);

        // Identical redelivery returns AlreadyDelivered; different payload or different version returns Conflict.
        (await scheduler.SignalAsync(PaymentKeyV1, occurrence, receipt, ct))
            .Should()
            .Be(JobSignalOutcome.AlreadyDelivered);
        (await scheduler.SignalAsync(PaymentKeyV1, occurrence, new PaymentReceipt("tx-999", 99m), ct))
            .Should()
            .Be(JobSignalOutcome.Conflict);
        (await scheduler.SignalAsync(PaymentKeyV2, occurrence, receipt, ct)).Should().Be(JobSignalOutcome.Conflict);

        // Cross-workflow collision while Consumed must fail at enqueue.
        var dupActiveBuilder = JobWorkflow.Named("signal-dup-active").Start(new SignalStepArgs(correlation, "start"));
        dupActiveBuilder.Root.WaitFor(PaymentKeyV1, occurrence, TimeSpan.FromMinutes(10));
        var dupActiveAct = () => scheduler.EnqueueAsync(dupActiveBuilder.Build(), ct);
        await dupActiveAct.Should().ThrowAsync<InvalidOperationException>();

        // Deleting the finished workflow drops its JobValues payload but retains the detached tombstone.
        var steps = await LoadWorkflowStepsAsync(store, workflowId, ct);
        var waitStep = steps.Single(s => string.Equals(s.StepName, "await-payment", StringComparison.Ordinal));
        var afterStep = steps.Single(s => string.Equals(s.StepName, "after-payment", StringComparison.Ordinal));

        var deleteResult = await manager.DeleteAsync(workflowId, ct);
        deleteResult.IsSucceeded.Should().BeTrue();

        var valueAfterDelete = await store.ReadWorkflowSignalAsync(
            workflowId,
            afterStep.Id,
            callerTenantId: null,
            rejectCrossTenant: false,
            PaymentKeyV1.Name,
            ct
        );
        valueAfterDelete.Payload.Should().BeNull();
        (await store.GetTimeJobByIdAsync(waitStep.Id, ct)).Should().BeNull();

        // Post-delete tombstone still blocks cross-workflow reuse and answers redelivery with AlreadyDelivered/Conflict.
        var dupDeletedBuilder = JobWorkflow.Named("signal-dup-deleted").Start(new SignalStepArgs(correlation, "start"));
        dupDeletedBuilder.Root.WaitFor(PaymentKeyV1, occurrence, TimeSpan.FromMinutes(10));
        var dupDeletedAct = () => scheduler.EnqueueAsync(dupDeletedBuilder.Build(), ct);
        await dupDeletedAct.Should().ThrowAsync<InvalidOperationException>();

        // Post-delete tombstone still answers identical redelivery with AlreadyDelivered and mismatch with Conflict.
        (await scheduler.SignalAsync(PaymentKeyV1, occurrence, receipt, ct))
            .Should()
            .Be(JobSignalOutcome.AlreadyDelivered);
        (await scheduler.SignalAsync(PaymentKeyV1, occurrence, new PaymentReceipt("tx-other", 1m), ct))
            .Should()
            .Be(JobSignalOutcome.Conflict);
        (await scheduler.SignalAsync(PaymentKeyV2, occurrence, receipt, ct)).Should().Be(JobSignalOutcome.Conflict);

        // Closed outcome via workflow cancellation.
        var cancelOccurrence = $"cancel-{correlation}";
        var cancelBuilder = JobWorkflow.Named("signal-cancel-closed").Start(new SignalStepArgs(correlation, "start-c"));
        cancelBuilder
            .Root.Named("start-c")
            .WaitFor(PaymentKeyV1, cancelOccurrence, TimeSpan.FromMinutes(10))
            .Named("await-c");

        var cancelWfId = await scheduler.EnqueueAsync(cancelBuilder.Build(), ct);
        await _WaitForWaitArmedAsync(store, cancelWfId, "await-c", ct);
        (await scheduler.CancelWorkflowAsync(cancelWfId, ct)).Should().BeTrue();
        await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(scheduler, cancelWfId, _WaitBudget, ct);

        (await scheduler.SignalAsync(PaymentKeyV1, cancelOccurrence, receipt, ct)).Should().Be(JobSignalOutcome.Closed);
    }

    public static async Task SignalTimingMatrixLiveAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        // 1. Signal BEFORE enqueue (Unmatched -> attached on enqueue -> consumed when armed).
        {
            var corr = Guid.NewGuid().ToString("N");
            var probe = SignalTestModule.RegisterRun(corr);
            var occurrence = $"before-enq-{corr}";
            var receipt = new PaymentReceipt("early-1", 10m);

            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, receipt, ct)).Should().Be(JobSignalOutcome.Stored);
            // Identical resend while Unmatched returns Stored; different payload/version returns Conflict.
            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, receipt, ct)).Should().Be(JobSignalOutcome.Stored);
            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, new PaymentReceipt("diff", 1m), ct))
                .Should()
                .Be(JobSignalOutcome.Conflict);

            var builder = JobWorkflow.Named("sig-before-enqueue").Start(new SignalStepArgs(corr, "start"));
            builder
                .Root.Named("start")
                .WaitFor(PaymentKeyV1, occurrence, TimeSpan.FromMinutes(10))
                .Named("wait")
                .Then(new SignalStepArgs(corr, "read-payment"))
                .Named("after");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );

            done.Status.Should().Be(JobWorkflowStatus.Succeeded);
            probe.Executed.Should().Equal("start", "read-payment");
            probe.PaymentReceipts.Should().Equal(receipt);
            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, receipt, ct))
                .Should()
                .Be(JobSignalOutcome.AlreadyDelivered);
        }

        // 2. Signal BEFORE arming (parent is running, wait is Reserved -> Stored, consumed atomically on parent settle).
        {
            var corr = Guid.NewGuid().ToString("N");
            var probe = SignalTestModule.RegisterRun(corr);
            var occurrence = $"before-arm-{corr}";
            var receipt = new PaymentReceipt("held-2", 20m);
            var gate = SignalTestModule.RegisterGate(corr);

            var builder = JobWorkflow.Named("sig-before-arm").Start(new SignalStepArgs(corr, "wait-gate"));
            builder
                .Root.Named("gated-parent")
                .WaitFor(PaymentKeyV1, occurrence, TimeSpan.FromMinutes(10))
                .Named("wait")
                .Then(new SignalStepArgs(corr, "read-payment"))
                .Named("after");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            await gate.Entered.Task.WaitAsync(_WaitBudget, ct);

            // Parent is still running, so the wait is Reserved.
            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, receipt, ct)).Should().Be(JobSignalOutcome.Stored);
            // Identical resend while Reserved with held reply returns Stored; different payload returns Conflict.
            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, receipt, ct)).Should().Be(JobSignalOutcome.Stored);
            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, new PaymentReceipt("wrong", 2m), ct))
                .Should()
                .Be(JobSignalOutcome.Conflict);

            // Release parent -> parent settlement must atomically consume the held reply and release successor.
            gate.Release.TrySetResult();

            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );
            done.Status.Should().Be(JobWorkflowStatus.Succeeded);
            probe.Executed.Should().Equal("wait-gate", "read-payment");
            probe.PaymentReceipts.Should().Equal(receipt);
        }

        // 3. Signal WHILE armed -> Delivered.
        {
            var corr = Guid.NewGuid().ToString("N");
            var probe = SignalTestModule.RegisterRun(corr);
            var occurrence = $"while-armed-{corr}";
            var receipt = new PaymentReceipt("armed-3", 30m);

            var builder = JobWorkflow.Named("sig-while-armed").Start(new SignalStepArgs(corr, "start"));
            builder
                .Root.Named("start")
                .WaitFor(PaymentKeyV1, occurrence, TimeSpan.FromMinutes(10))
                .Named("wait")
                .Then(new SignalStepArgs(corr, "read-payment"))
                .Named("after");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            await _WaitForWaitArmedAsync(store, wfId, "wait", ct);

            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, receipt, ct))
                .Should()
                .Be(JobSignalOutcome.Delivered);

            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );
            done.Status.Should().Be(JobWorkflowStatus.Succeeded);
            probe.Executed.Should().Equal("start", "read-payment");
            probe.PaymentReceipts.Should().Equal(receipt);
        }
    }

    public static async Task SignalAfterDueTimeBeforeSweepTimesOutInPlaceAndAfterClosingReturnsClosedAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var corr = Guid.NewGuid().ToString("N");
        var occurrence = $"overdue-{corr}";

        // Host is stopped so no timeout sweep runs. Enqueue root -> wait (50ms timeout) -> OnSuccess + Catch.
        var builder = JobWorkflow.Named("sig-overdue-before-sweep").Start(new SignalStepArgs(corr, "start"));
        var wait = builder
            .Root.Named("start")
            .WaitFor(PaymentKeyV1, occurrence, TimeSpan.FromMilliseconds(500))
            .Named("wait");
        wait.Then(new SignalStepArgs(corr, "after-signal")).Named("after-signal");
        wait.Catch(new SignalStepArgs(corr, "catch-timeout")).Named("catch-timeout");

        var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);

        // Claim and settle root manually so wait becomes Armed with due time = ExecutedAt + 50ms.
        var timeProvider = services.GetRequiredService<TimeProvider>();
        var claimedRoot = (await store.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
        await SettleSucceededAsync(store, claimedRoot, timeProvider, ct);

        var steps = await LoadWorkflowStepsAsync(store, wfId, ct);
        var waitRow = steps.Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal));
        waitRow.Status.Should().Be(JobStatus.Idle);
        waitRow.WaitArmedAt.Should().NotBeNull();
        waitRow.ScheduledAt.Should().NotBeNull();

        // Wait until the store's own clock advances past the armed wait deadline so host/container clock skew
        // cannot make the send land before timeout. The deadline peek reads the clock the store judges a wait by; the
        // earliest-job lookup reads GETUTCDATE() on SQL Server, which can run a few milliseconds ahead of it.
        var deadlineAt = waitRow.ScheduledAt!.Value;
        await Eventually.UntilAsync(
            probeCt => store.GetNextWorkflowDeadlineAsync(probeCt),
            peek => peek.StoreNow >= deadlineAt,
            timeout: TimeSpan.FromSeconds(5),
            interval: TimeSpan.FromMilliseconds(25),
            cancellationToken: ct
        );

        // Sending a signal after the due time but before the timeout sweep must settle timeout in place and return Closed.
        var outcome = await scheduler.SignalAsync(PaymentKeyV1, occurrence, new PaymentReceipt("late", 1m), ct);
        outcome.Should().Be(JobSignalOutcome.Closed);

        var updatedSteps = await LoadWorkflowStepsAsync(store, wfId, ct);
        var settledWait = updatedSteps.Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal));
        settledWait.Status.Should().Be(JobStatus.Failed);
        settledWait.FailureFingerprint.Should().Be(JobFailureFingerprints.WaitTimedOut);

        var onSuccess = updatedSteps.Single(s => string.Equals(s.StepName, "after-signal", StringComparison.Ordinal));
        onSuccess.Status.Should().Be(JobStatus.Skipped);
        onSuccess.SkippedReason.Should().Be(ChainRunConditionRules.WaitBranchNotTakenReason);

        var catchStep = updatedSteps.Single(s => string.Equals(s.StepName, "catch-timeout", StringComparison.Ordinal));
        catchStep.Status.Should().Be(JobStatus.Idle);
        catchStep.ScheduledAt.Should().NotBeNull("Catch branch must be released immediately on in-place timeout");

        // Sending again after closing still returns Closed.
        (await scheduler.SignalAsync(PaymentKeyV1, occurrence, new PaymentReceipt("late-2", 2m), ct))
            .Should()
            .Be(JobSignalOutcome.Closed);
    }

    public static async Task ConcurrentRacesSignalVsTimeoutCancelAndEarlyReplyVsEnqueueAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        // Race 1: Signal vs Timeout (5 iterations with short timeout, host running).
        for (var i = 0; i < 5; i++)
        {
            var corr = Guid.NewGuid().ToString("N");
            var probe = SignalTestModule.RegisterRun(corr);
            var occurrence = $"race-to-{i}-{corr}";
            var receipt = new PaymentReceipt($"r-{i}", 5m);

            var builder = JobWorkflow.Named($"race-timeout-{i}").Start(new SignalStepArgs(corr, "start"));
            var wait = builder
                .Root.Named("start")
                .WaitFor(PaymentKeyV1, occurrence, TimeSpan.FromMilliseconds(80))
                .Named("wait");
            wait.Then(new SignalStepArgs(corr, "read-payment")).Named("on-signal");
            wait.Catch(new SignalStepArgs(corr, "on-timeout")).Named("on-timeout");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            await _WaitForWaitArmedAsync(store, wfId, "wait", ct);

            // real-wait: staggers SignalAsync across the 80ms real-database timeout boundary to exercise both race winners.
            await Task.Delay(TimeSpan.FromMilliseconds(40 + (i * 15)), ct);
            var outcome = await scheduler.SignalAsync(PaymentKeyV1, occurrence, receipt, ct);

            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );
            done.Status.Should().Be(JobWorkflowStatus.Succeeded);

            var steps = await LoadWorkflowStepsAsync(store, wfId, ct);
            var waitStep = steps.Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal));
            var onSignal = steps.Single(s => string.Equals(s.StepName, "on-signal", StringComparison.Ordinal));
            var onTimeout = steps.Single(s => string.Equals(s.StepName, "on-timeout", StringComparison.Ordinal));

            if (outcome == JobSignalOutcome.Delivered)
            {
                waitStep.Status.Should().Be(JobStatus.Succeeded);
                onSignal.Status.Should().BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
                onTimeout.Status.Should().Be(JobStatus.Skipped);
                probe.PaymentReceipts.Should().Equal(receipt);
            }
            else
            {
                outcome.Should().Be(JobSignalOutcome.Closed);
                waitStep.Status.Should().Be(JobStatus.Failed);
                waitStep.FailureFingerprint.Should().Be(JobFailureFingerprints.WaitTimedOut);
                onTimeout.Status.Should().BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
                onSignal.Status.Should().Be(JobStatus.Skipped);
                probe.PaymentReceipts.Should().BeEmpty();
            }
        }

        // Race 2: Signal vs CancelWorkflowAsync and Signal vs CancelAsync on the wait row.
        for (var i = 0; i < 4; i++)
        {
            var corr = Guid.NewGuid().ToString("N");
            SignalTestModule.RegisterRun(corr);
            var occurrence = $"race-cancel-{i}-{corr}";
            var receipt = new PaymentReceipt($"c-{i}", 7m);

            var builder = JobWorkflow.Named($"race-cancel-{i}").Start(new SignalStepArgs(corr, "start"));
            builder
                .Root.Named("start")
                .WaitFor(PaymentKeyV1, occurrence, TimeSpan.FromMinutes(10))
                .Named("wait")
                .Then(new SignalStepArgs(corr, "read-payment"))
                .Named("after");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var waitRow = await _WaitForWaitArmedAsync(store, wfId, "wait", ct);

            var cancelDirectly = i % 2 == 1;
            var signalTask = Task.Run(() => scheduler.SignalAsync(PaymentKeyV1, occurrence, receipt, ct), ct);
            var cancelTask = Task.Run(
                () => cancelDirectly ? scheduler.CancelAsync(waitRow.Id, ct) : scheduler.CancelWorkflowAsync(wfId, ct),
                ct
            );

            await Task.WhenAll(signalTask, cancelTask);
            var outcome = await signalTask;

            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );
            var steps = await LoadWorkflowStepsAsync(store, wfId, ct);
            var waitStep = steps.Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal));

            if (outcome == JobSignalOutcome.Delivered)
            {
                waitStep.Status.Should().Be(JobStatus.Succeeded);
                done.Status.Should().BeOneOf(JobWorkflowStatus.Succeeded, JobWorkflowStatus.Cancelled);
            }
            else
            {
                outcome.Should().Be(JobSignalOutcome.Closed);
                waitStep.Status.Should().Be(JobStatus.Cancelled);
                done.Status.Should().Be(JobWorkflowStatus.Cancelled);
            }
        }

        // Race 3: Early reply vs EnqueueAsync sharing the same key.
        for (var i = 0; i < 5; i++)
        {
            var corr = Guid.NewGuid().ToString("N");
            var probe = SignalTestModule.RegisterRun(corr);
            var occurrence = $"race-enq-{i}-{corr}";
            var receipt = new PaymentReceipt($"e-{i}", 11m);

            var builder = JobWorkflow.Named($"race-enqueue-{i}").Start(new SignalStepArgs(corr, "start"));
            builder
                .Root.Named("start")
                .WaitFor(PaymentKeyV1, occurrence, TimeSpan.FromMinutes(10))
                .Named("wait")
                .Then(new SignalStepArgs(corr, "read-payment"))
                .Named("after");
            var workflow = builder.Build();

            var enqueueTask = Task.Run(() => scheduler.EnqueueAsync(workflow, ct), ct);
            var signalTask = Task.Run(() => scheduler.SignalAsync(PaymentKeyV1, occurrence, receipt, ct), ct);

            await Task.WhenAll(enqueueTask, signalTask);
            var wfId = await enqueueTask;
            var outcome = await signalTask;
            outcome.Should().BeOneOf(JobSignalOutcome.Stored, JobSignalOutcome.Delivered);

            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );
            done.Status.Should().Be(JobWorkflowStatus.Succeeded);
            probe.Executed.Should().Equal("start", "read-payment");
            probe.PaymentReceipts.Should().Equal(receipt);
        }
    }

    public static async Task CrashRecoveryStrandedWaitAndVersionMismatchDiscardAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var timeProvider = services.GetRequiredService<TimeProvider>();

        // 0. Timeout on a claimed wait with CancelRequested skips timed descendants and releases completion.
        // Run first against an empty store so GetEarliestTimeJobsAsync observes this workflow's completion row
        // without being shadowed by earlier idle rows, then complete it to keep the store clean.
        {
            var corr = Guid.NewGuid().ToString("N");
            var occurrence = $"cancel-timeout-{corr}";
            var builder = JobWorkflow.Named("cancel-claimed-wait-timeout").Start(new SignalStepArgs(corr, "start"));
            builder
                .Root.Named("start")
                .WaitFor(PaymentKeyV1, occurrence, TimeSpan.FromMilliseconds(500))
                .Named("wait")
                .Then(new SignalStepArgs(corr, "timed-after"), timeProvider.GetUtcNow().AddMinutes(5))
                .Named("timed-after");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var claimedRoot = (await store.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
            await SettleSucceededAsync(store, claimedRoot, timeProvider, ct);

            var steps = await LoadWorkflowStepsAsync(store, wfId, ct);
            var waitStep = steps.Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal));
            var afterStep = steps.Single(s => string.Equals(s.StepName, "timed-after", StringComparison.Ordinal));
            waitStep.Status.Should().Be(JobStatus.Idle);

            var claimedWaits = await Eventually.UntilAsync(
                probeCt => store.AcquireImmediateTimeJobsAsync([waitStep.Id], probeCt),
                static rows => rows.Length > 0,
                timeout: TimeSpan.FromSeconds(5),
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );
            var claimedWait = claimedWaits.Single();
            var waitFenced = JobsLeaseTables.TimeJob(claimedWait.Id, claimedWait.Lease.Generation);

            (await store.RequestTimeJobCancellationAsync(waitStep.Id, ct)).Should().BeTrue();

            var beforeRelease = timeProvider.GetUtcNow();
            var timeoutResult = await store.TimeoutWorkflowWaitAsync(waitFenced, ct);
            timeoutResult.Outcome.Should().Be(WorkflowWaitTimeoutOutcome.Cancelled);

            var waitAfter = (await store.GetTimeJobByIdAsync(waitStep.Id, ct))!;
            waitAfter.Status.Should().Be(JobStatus.Cancelled);
            var childAfter = (await store.GetTimeJobByIdAsync(afterStep.Id, ct))!;
            childAfter.Status.Should().Be(JobStatus.Skipped);

            var claimedComp = await JobsScenarioClaims.ClaimDueAsync(
                store,
                x => x.WorkflowId == wfId && JobContract.IsWorkflowCompletionFunction(x.Function),
                ct
            );
            claimedComp.ScheduledAt.Should().NotBeNull();
            // The margins cover a store clock that differs from the node's.
            claimedComp
                .ScheduledAt!.Value.Should()
                .BeAfter(beforeRelease.AddSeconds(-10), "a completion is due when its last step settles")
                .And.BeBefore(timeProvider.GetUtcNow().AddMinutes(1));

            await store.CompleteWorkflowAsync(
                JobsLeaseTables.TimeJob(claimedComp.Id, claimedComp.Lease.Generation),
                wfId,
                ct
            );
        }

        // 1. Stranded wait without and with held reply: parent Succeeded (ExecutedAt set), wait still Idle with null
        // ScheduledAt and Reserved key -> ReclaimStalledTimeJobsAsync arms wait with WaitArmedAt == parent.ExecutedAt
        // (or immediately consumes the held reply).
        await _VerifyStrandedWaitRecoveryAsync(store, scheduler, timeProvider, hasHeldReply: false, ct);
        await _VerifyStrandedWaitRecoveryAsync(store, scheduler, timeProvider, hasHeldReply: true, ct);

        // 2. Version-mismatched early reply attached to Reserved wait is discarded on arming; wait stays Armed for v2.
        {
            var corr = Guid.NewGuid().ToString("N");
            var occurrence = $"ver-mismatch-{corr}";

            // Send v1 early reply BEFORE enqueueing a workflow expecting v2.
            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, new PaymentReceipt("old-v1", 1m), ct))
                .Should()
                .Be(JobSignalOutcome.Stored);

            var builder = JobWorkflow.Named("version-mismatch").Start(new SignalStepArgs(corr, "start"));
            builder
                .Root.Named("start")
                .WaitFor(PaymentKeyV2, occurrence, TimeSpan.FromMinutes(10))
                .Named("wait")
                .Then(new SignalStepArgs(corr, "after"))
                .Named("after");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);

            // Settle parent -> arming discards mismatched v1 payload and leaves wait Armed.
            var claimedRoot = (await store.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
            await SettleSucceededAsync(store, claimedRoot, timeProvider, ct);

            var steps = await LoadWorkflowStepsAsync(store, wfId, ct);
            var waitRow = steps.Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal));
            waitRow.Status.Should().Be(JobStatus.Idle, "wait must stay Armed after discarding version mismatch");
            waitRow.WaitArmedAt.Should().NotBeNull();
            waitRow.ScheduledAt.Should().NotBeNull();

            // Delivering v2 now succeeds cleanly.
            var v2Receipt = new PaymentReceipt("fresh-v2", 99m);
            (await scheduler.SignalAsync(PaymentKeyV2, occurrence, v2Receipt, ct))
                .Should()
                .Be(JobSignalOutcome.Delivered);

            var updatedWait = (await store.GetTimeJobByIdAsync(waitRow.Id, ct))!;
            updatedWait.Status.Should().Be(JobStatus.Succeeded);

            var afterStep = steps.Single(s => string.Equals(s.StepName, "after", StringComparison.Ordinal));
            var stored = await store.ReadWorkflowSignalAsync(
                wfId,
                afterStep.Id,
                callerTenantId: null,
                rejectCrossTenant: false,
                PaymentKeyV2.Name,
                ct
            );
            stored.Authorized.Should().BeTrue();
            stored.Payload.Should().NotBeNull();
            stored.Version.Should().Be("v2");
        }

        // 3. Early-reply wait auto-settlement inside parent settlement still surfaces successor wake time.
        {
            var corr = Guid.NewGuid().ToString("N");
            var occurrence = $"early-wake-{corr}";
            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, new PaymentReceipt("wake-1", 10m), ct))
                .Should()
                .Be(JobSignalOutcome.Stored);

            var builder = JobWorkflow.Named("early-reply-wake").Start(new SignalStepArgs(corr, "start"));
            builder
                .Root.Named("start")
                .WaitFor(PaymentKeyV1, occurrence, TimeSpan.FromMinutes(10))
                .Named("wait")
                .Then(new SignalStepArgs(corr, "after"))
                .Named("after");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var claimedRoot = (await store.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
            await SettleSucceededAsync(store, claimedRoot, timeProvider, ct);

            var steps = await LoadWorkflowStepsAsync(store, wfId, ct);
            steps
                .Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal))
                .Status.Should()
                .Be(JobStatus.Succeeded);

            var wakeUtc = await store.ApplyParentTerminalRunConditionsAsync(wfId, ct);
            wakeUtc.Should().NotBeNull("early-reply auto-settled wait must surface released successor wake time");
        }
    }

    public static async Task GraphTopologiesTwoWaitsLeafPrunedFailedParentAndFanOutJoinCatchAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var manager = services.GetRequiredService<ITimeJobManager<TimeJobEntity>>();

        // 1. Two waits in one chain (including wait 2 signaled early before wait 1 resolves).
        {
            var corr = Guid.NewGuid().ToString("N");
            var probe = SignalTestModule.RegisterRun(corr);
            var occ1 = $"chain1-{corr}";
            var occ2 = $"chain2-{corr}";
            var pay = new PaymentReceipt("p-1", 50m);
            var ship = new ShipmentReceipt("trk-1");

            var builder = JobWorkflow.Named("two-waits-chain").Start(new SignalStepArgs(corr, "start"));
            builder
                .Root.Named("start")
                .WaitFor(PaymentKeyV1, occ1, TimeSpan.FromMinutes(10))
                .Named("wait-1")
                .Then(new SignalStepArgs(corr, "read-payment"))
                .Named("mid")
                .WaitFor(ShipmentKeyV1, occ2, TimeSpan.FromMinutes(10))
                .Named("wait-2")
                .Then(new SignalStepArgs(corr, "read-both"))
                .Named("final");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            await _WaitForWaitArmedAsync(store, wfId, "wait-1", ct);

            // Signal wait 2 early while it is still Reserved!
            (await scheduler.SignalAsync(ShipmentKeyV1, occ2, ship, ct)).Should().Be(JobSignalOutcome.Stored);
            // Now deliver wait 1 -> mid runs -> wait 2 immediately consumes held ship reply -> final reads both!
            (await scheduler.SignalAsync(PaymentKeyV1, occ1, pay, ct)).Should().Be(JobSignalOutcome.Delivered);

            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );
            done.Status.Should().Be(JobWorkflowStatus.Succeeded);
            probe.Executed.Should().Equal("start", "read-payment", "read-both");
            probe.PaymentReceipts.Should().Equal(pay, pay);
            probe.ShipmentReceipts.Should().Equal(ship);
        }

        // 2. Leaf wait (delivered -> workflow Succeeded; timed out without Catch -> workflow Failed with WaitTimedOut).
        {
            var corr1 = Guid.NewGuid().ToString("N");
            SignalTestModule.RegisterRun(corr1);
            var occ1 = $"leaf-ok-{corr1}";
            var b1 = JobWorkflow.Named("leaf-wait-ok").Start(new SignalStepArgs(corr1, "start"));
            b1.Root.Named("start").WaitFor(PaymentKeyV1, occ1, TimeSpan.FromMinutes(10)).Named("leaf-wait");
            var wf1 = await scheduler.EnqueueAsync(b1.Build(), ct);
            await _WaitForWaitArmedAsync(store, wf1, "leaf-wait", ct);
            (await scheduler.SignalAsync(PaymentKeyV1, occ1, new PaymentReceipt("leaf", 1m), ct))
                .Should()
                .Be(JobSignalOutcome.Delivered);
            (await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(scheduler, wf1, _WaitBudget, ct))
                .Status.Should()
                .Be(JobWorkflowStatus.Succeeded);

            var corr2 = Guid.NewGuid().ToString("N");
            SignalTestModule.RegisterRun(corr2);
            var occ2 = $"leaf-to-{corr2}";
            var b2 = JobWorkflow.Named("leaf-wait-timeout").Start(new SignalStepArgs(corr2, "start"));
            b2.Root.Named("start").WaitFor(PaymentKeyV1, occ2, TimeSpan.FromMilliseconds(120)).Named("leaf-wait");
            var wf2 = await scheduler.EnqueueAsync(b2.Build(), ct);
            (await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(scheduler, wf2, _WaitBudget, ct))
                .Status.Should()
                .Be(JobWorkflowStatus.Failed);
            var wf2Steps = await LoadWorkflowStepsAsync(store, wf2, ct);
            wf2Steps
                .Single(s => string.Equals(s.StepName, "leaf-wait", StringComparison.Ordinal))
                .FailureFingerprint.Should()
                .Be(JobFailureFingerprints.WaitTimedOut);
            (await scheduler.SignalAsync(PaymentKeyV1, occ2, new PaymentReceipt("late", 1m), ct))
                .Should()
                .Be(JobSignalOutcome.Closed);
        }

        // 3. Wait inside a pruned decision path -> wait skipped AND key closed!
        {
            var corr = Guid.NewGuid().ToString("N");
            var probe = SignalTestModule.RegisterRun(corr);
            var prunedOcc = $"pruned-dec-{corr}";

            var builder = JobWorkflow.Named("wait-pruned-decision").Start(new SignalStepArgs(corr, "decide-skip"));
            builder
                .Root.Named("decider")
                .Decide(paths =>
                {
                    paths
                        .Path(ChooseWaitPath, p =>
                            p.WaitFor(PaymentKeyV1, prunedOcc, TimeSpan.FromMinutes(10))
                                .Named("pruned-wait")
                                .Then(new SignalStepArgs(corr, "never"))
                                .Named("never")
                        )
                        .Path(ChooseSkipPath, p => p.Then(new SignalStepArgs(corr, "taken")).Named("taken"));
                });

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );
            done.Status.Should().Be(JobWorkflowStatus.Succeeded);
            probe.Executed.Should().Equal("decide-skip", "taken");

            var steps = await LoadWorkflowStepsAsync(store, wfId, ct);
            steps
                .Single(s => string.Equals(s.StepName, "pruned-wait", StringComparison.Ordinal))
                .Status.Should()
                .Be(JobStatus.Skipped);
            (await scheduler.SignalAsync(PaymentKeyV1, prunedOcc, new PaymentReceipt("late", 1m), ct))
                .Should()
                .Be(JobSignalOutcome.Closed);
        }

        // 4. Wait skipped because non-wait parent FAILED -> key stays Reserved with any held reply!
        {
            var corr = Guid.NewGuid().ToString("N");
            SignalTestModule.RegisterRun(corr);
            var occ = $"failed-parent-{corr}";

            var builder = JobWorkflow.Named("wait-failed-parent").Start(new SignalStepArgs(corr, "fail-fatal"));
            builder
                .Root.Named("failing-root")
                .WaitFor(PaymentKeyV1, occ, TimeSpan.FromMinutes(10))
                .Named("skipped-wait")
                .Then(new SignalStepArgs(corr, "never"))
                .Named("never");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );
            done.Status.Should().Be(JobWorkflowStatus.Failed);

            var steps = await LoadWorkflowStepsAsync(store, wfId, ct);
            steps
                .Single(s => string.Equals(s.StepName, "skipped-wait", StringComparison.Ordinal))
                .Status.Should()
                .Be(JobStatus.Skipped);

            // Key MUST remain Reserved (not Closed) when skipped solely due to parent failure, so a signal is held (Stored).
            var held = new PaymentReceipt("held-after-parent-fail", 88m);
            (await scheduler.SignalAsync(PaymentKeyV1, occ, held, ct)).Should().Be(JobSignalOutcome.Stored);
            (await scheduler.SignalAsync(PaymentKeyV1, occ, held, ct)).Should().Be(JobSignalOutcome.Stored);

            // Deleting the failed workflow detaches and closes that Reserved key.
            (await manager.DeleteAsync(wfId, ct)).IsSucceeded.Should().BeTrue();
            (await scheduler.SignalAsync(PaymentKeyV1, occ, held, ct)).Should().Be(JobSignalOutcome.Closed);
        }

        // 5. Wait followed by fan-out + join + Catch (both Delivered path and Timeout path).
        {
            // 5a: Delivered -> fan-out branches and join read GetSignalAsync, Catch skipped.
            var corr = Guid.NewGuid().ToString("N");
            var probe = SignalTestModule.RegisterRun(corr);
            var occ = $"fanout-del-{corr}";
            var receipt = new PaymentReceipt("fo-ok", 77m);

            var builder = JobWorkflow.Named("wait-fanout-delivered").Start(new SignalStepArgs(corr, "start"));
            var wait = builder.Root.Named("start").WaitFor(PaymentKeyV1, occ, TimeSpan.FromMinutes(10)).Named("wait");
            wait.FanOut(b =>
                    b.Add(new SignalStepArgs(corr, "read-payment"), n => n.Named("branch-a"))
                        .Add(new SignalStepArgs(corr, "read-payment"), n => n.Named("branch-b"))
                )
                .Join(new SignalStepArgs(corr, "read-payment"), JoinPolicy.AllSucceeded)
                .Named("join");
            wait.Catch(new SignalStepArgs(corr, "catch-timeout")).Named("catch");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            await _WaitForWaitArmedAsync(store, wfId, "wait", ct);
            (await scheduler.SignalAsync(PaymentKeyV1, occ, receipt, ct)).Should().Be(JobSignalOutcome.Delivered);

            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );
            done.Status.Should().Be(JobWorkflowStatus.Succeeded);
            probe.PaymentReceipts.Should().HaveCount(3);
            probe.PaymentReceipts.Should().AllBeEquivalentTo(receipt);

            var steps = await LoadWorkflowStepsAsync(store, wfId, ct);
            steps
                .Single(s => string.Equals(s.StepName, "catch", StringComparison.Ordinal))
                .Status.Should()
                .Be(JobStatus.Skipped);
        }

        {
            // 5b: Timeout -> Catch runs, fan-out branches and join are all skipped.
            var corr = Guid.NewGuid().ToString("N");
            var probe = SignalTestModule.RegisterRun(corr);
            var occ = $"fanout-to-{corr}";

            var builder = JobWorkflow.Named("wait-fanout-timeout").Start(new SignalStepArgs(corr, "start"));
            var wait = builder
                .Root.Named("start")
                .WaitFor(PaymentKeyV1, occ, TimeSpan.FromMilliseconds(120))
                .Named("wait");
            wait.FanOut(b =>
                    b.Add(new SignalStepArgs(corr, "branch-a"), n => n.Named("branch-a"))
                        .Add(new SignalStepArgs(corr, "branch-b"), n => n.Named("branch-b"))
                )
                .Join(new SignalStepArgs(corr, "join"), JoinPolicy.AllSucceeded)
                .Named("join");
            wait.Catch(new SignalStepArgs(corr, "catch-timeout")).Named("catch");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );
            done.Status.Should().Be(JobWorkflowStatus.Succeeded);
            probe.Executed.Should().Equal("start", "catch-timeout");

            var steps = await LoadWorkflowStepsAsync(store, wfId, ct);
            foreach (var name in new[] { "branch-a", "branch-b", "join" })
            {
                steps
                    .Single(s => string.Equals(s.StepName, name, StringComparison.Ordinal))
                    .Status.Should()
                    .Be(JobStatus.Skipped, "untaken fan-out/join step '{0}' must be skipped on wait timeout", name);
            }
        }

        // 6. Wait inside a Catch branch of a step that SUCCEEDS (and a later step fails so workflow ends Failed) MUST
        //    close its signal key because an already-succeeded parent can never reopen its Catch branch.
        {
            var corr = Guid.NewGuid().ToString("N");
            SignalTestModule.RegisterRun(corr);
            var catchOcc = $"catch-skipped-{corr}";

            var builder = JobWorkflow.Named("wait-catch-succeeded-parent").Start(new SignalStepArgs(corr, "start"));
            builder.Root.Named("ok-root").Then(new SignalStepArgs(corr, "fail-fatal")).Named("later-fail");
            builder
                .Root.Catch(new SignalStepArgs(corr, "never-catch"))
                .Named("catch-root")
                .WaitFor(PaymentKeyV1, catchOcc, TimeSpan.FromMinutes(10))
                .Named("catch-wait");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );
            done.Status.Should().Be(JobWorkflowStatus.Failed);
            (await scheduler.SignalAsync(PaymentKeyV1, catchOcc, new PaymentReceipt("late", 1m), ct))
                .Should()
                .Be(JobSignalOutcome.Closed);
        }

        // 7. Wait with Catch chained directly into a leaf wait that has an early reply must skip Catch and complete
        //    the workflow immediately without stranding completion.
        {
            var corr = Guid.NewGuid().ToString("N");
            SignalTestModule.RegisterRun(corr);
            var occ1 = $"chain-catch-1-{corr}";
            var occ2 = $"chain-catch-2-{corr}";

            (await scheduler.SignalAsync(ShipmentKeyV1, occ2, new ShipmentReceipt("trk-early"), ct))
                .Should()
                .Be(JobSignalOutcome.Stored);

            var builder = JobWorkflow.Named("wait-catch-chained-early").Start(new SignalStepArgs(corr, "start"));
            var wait1 = builder
                .Root.Named("start")
                .WaitFor(PaymentKeyV1, occ1, TimeSpan.FromMinutes(10))
                .Named("wait-1");
            wait1.WaitFor(ShipmentKeyV1, occ2, TimeSpan.FromMinutes(10)).Named("wait-2");
            wait1.Catch(new SignalStepArgs(corr, "catch-1")).Named("catch-1");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            await _WaitForWaitArmedAsync(store, wfId, "wait-1", ct);
            (await scheduler.SignalAsync(PaymentKeyV1, occ1, new PaymentReceipt("p-1", 5m), ct))
                .Should()
                .Be(JobSignalOutcome.Delivered);

            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );
            done.Status.Should().Be(JobWorkflowStatus.Succeeded);
        }

        // 8. Direct CancelAsync on an armed wait settles Cancelled, skips downstream, and closes its signal key.
        {
            var corr = Guid.NewGuid().ToString("N");
            SignalTestModule.RegisterRun(corr);
            var cancelOcc = $"direct-cancel-{corr}";

            var builder = JobWorkflow.Named("direct-cancel-wait").Start(new SignalStepArgs(corr, "start"));
            builder
                .Root.Named("start")
                .WaitFor(PaymentKeyV1, cancelOcc, TimeSpan.FromMinutes(10))
                .Named("wait")
                .Then(new SignalStepArgs(corr, "after"))
                .Named("after");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var waitRow = await _WaitForWaitArmedAsync(store, wfId, "wait", ct);
            (await scheduler.CancelAsync(waitRow.Id, ct)).Should().BeTrue();

            var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                _WaitBudget,
                ct
            );
            done.Status.Should().Be(JobWorkflowStatus.Cancelled);
            var steps = await LoadWorkflowStepsAsync(store, wfId, ct);
            steps
                .Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal))
                .Status.Should()
                .Be(JobStatus.Cancelled);
            steps
                .Single(s => string.Equals(s.StepName, "after", StringComparison.Ordinal))
                .Status.Should()
                .Be(JobStatus.Skipped);
            (await scheduler.SignalAsync(PaymentKeyV1, cancelOcc, new PaymentReceipt("late", 1m), ct))
                .Should()
                .Be(JobSignalOutcome.Closed);
        }
    }

    public static async Task TenancySystemTargetingMissingTenantAndStrictCrossTenantAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var currentTenant = services.GetRequiredService<ICurrentTenant>();
        var corr = Guid.NewGuid().ToString("N");
        var probe = SignalTestModule.RegisterRun(corr);
        var occ = $"tenant-{corr}";
        var receipt = new PaymentReceipt("t-1", 15m);

        Guid wfId;
        using (currentTenant.Change("tenant-a"))
        {
            var builder = JobWorkflow.Named("tenant-wait").Start(new SignalStepArgs(corr, "start"));
            builder
                .Root.Named("start")
                .WaitFor(PaymentKeyV1, occ, TimeSpan.FromMinutes(10))
                .Named("wait")
                .Then(new SignalStepArgs(corr, "read-payment"))
                .Named("after");
            wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
        }

        await _WaitForWaitArmedAsync(store, wfId, "wait", ct);

        // 1. System-scope sender omitting TenantId lands in system scope (Stored unmatched); tenant-a's wait stays Armed!
        (await scheduler.SignalAsync(PaymentKeyV1, occ, new PaymentReceipt("sys-wrong", 1m), ct))
            .Should()
            .Be(JobSignalOutcome.Stored);

        var stillArmed = (await LoadWorkflowStepsAsync(store, wfId, ct)).Single(s =>
            string.Equals(s.StepName, "wait", StringComparison.Ordinal)
        );
        stillArmed.Status.Should().Be(JobStatus.Idle);

        // 2. Strict cross-tenant mode: ambient tenant-b targeting tenant-a throws JobValidationException!
        using (currentTenant.Change("tenant-b"))
        {
            var crossTenantAct = () =>
                scheduler.SignalAsync(PaymentKeyV1, occ, receipt, new JobSignalOptions { TenantId = "tenant-a" }, ct);
            await crossTenantAct.Should().ThrowAsync<JobValidationException>();
        }

        // 3. System-scope sender targeting tenant-a explicitly delivers and completes tenant-a's workflow!
        (await scheduler.SignalAsync(PaymentKeyV1, occ, receipt, new JobSignalOptions { TenantId = "tenant-a" }, ct))
            .Should()
            .Be(JobSignalOutcome.Delivered);

        var done = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(scheduler, wfId, _WaitBudget, ct);
        done.Status.Should().Be(JobWorkflowStatus.Succeeded);
        probe.PaymentReceipts.Should().Equal(receipt);

        // 4. Unrelated reader (wrong workflowId) and cross-tenant reader (rejectCrossTenant=true) are refused.
        var completedSteps = await LoadWorkflowStepsAsync(store, wfId, ct);
        var readerStep = completedSteps.Single(s => string.Equals(s.StepName, "after", StringComparison.Ordinal));
        var wrongTenantRead = await store.ReadWorkflowSignalAsync(
            wfId,
            readerStep.Id,
            callerTenantId: "tenant-b",
            rejectCrossTenant: true,
            PaymentKeyV1.Name,
            ct
        );
        wrongTenantRead.Authorized.Should().BeFalse();
        wrongTenantRead.Payload.Should().BeNull();

        var unrelatedWorkflowRead = await store.ReadWorkflowSignalAsync(
            Guid.NewGuid(),
            readerStep.Id,
            callerTenantId: "tenant-a",
            rejectCrossTenant: true,
            PaymentKeyV1.Name,
            ct
        );
        unrelatedWorkflowRead.Authorized.Should().BeFalse();
        unrelatedWorkflowRead.Payload.Should().BeNull();

        var authorizedRead = await store.ReadWorkflowSignalAsync(
            wfId,
            readerStep.Id,
            callerTenantId: "tenant-a",
            rejectCrossTenant: true,
            PaymentKeyV1.Name,
            ct
        );
        authorizedRead.Authorized.Should().BeTrue();
        authorizedRead.Payload.Should().NotBeNull();
    }

    public static async Task HeldReplyOutlivesEarlyReplyLifetimeCapAndBoundedSweepAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var manager = services.GetRequiredService<ITimeJobManager<TimeJobEntity>>();
        var internalManager = services.GetRequiredService<IInternalJobManager>();
        var corr = Guid.NewGuid().ToString("N");
        var heldOcc = $"held-long-{corr}";
        var heldReceipt = new PaymentReceipt("held-survives", 33m);

        // Note: test host configures SignalEarlyReplyLifetime = EarlyReplyLifetime, SignalTombstoneRetention = 1.5s,
        // MaxUnmatchedSignalReplies = 3, background services stopped.

        // 1. Send an early reply and immediately attach it to a Reserved wait (workflow root parked).
        (await scheduler.SignalAsync(PaymentKeyV1, heldOcc, heldReceipt, ct)).Should().Be(JobSignalOutcome.Stored);
        var builder = JobWorkflow.Named("held-outlives-ttl").Start(new SignalStepArgs(corr, "start"));
        builder
            .Root.Named("start")
            .WaitFor(PaymentKeyV1, heldOcc, TimeSpan.FromMinutes(10))
            .Named("wait")
            .Then(new SignalStepArgs(corr, "after"))
            .Named("after");
        var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);

        // 2. Fill the per-(scope, signal) unmatched early-reply cap (3) and verify the 4th is rejected before write.
        var capOcc1 = $"cap-1-{corr}";
        var capOcc2 = $"cap-2-{corr}";
        var capOcc3 = $"cap-3-{corr}";
        var capOcc4 = $"cap-4-{corr}";
        (await scheduler.SignalAsync(PaymentKeyV1, capOcc1, new PaymentReceipt("u1", 1m), ct))
            .Should()
            .Be(JobSignalOutcome.Stored);
        (await scheduler.SignalAsync(PaymentKeyV1, capOcc2, new PaymentReceipt("u2", 2m), ct))
            .Should()
            .Be(JobSignalOutcome.Stored);
        (await scheduler.SignalAsync(PaymentKeyV1, capOcc3, new PaymentReceipt("u3", 3m), ct))
            .Should()
            .Be(JobSignalOutcome.Stored);

        var exceedCap = () => scheduler.SignalAsync(PaymentKeyV1, capOcc4, new PaymentReceipt("u4", 4m), ct);
        await exceedCap.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unmatched*");

        // real-wait: lets the real database clock advance past the early-reply lifetime.
        await Task.Delay(EarlyReplyLifetime + TimeSpan.FromMilliseconds(300), ct);

        // Expired unmatched replies do not count toward the cap and can be overwritten in place.
        (await scheduler.SignalAsync(PaymentKeyV1, capOcc1, new PaymentReceipt("u1-fresh", 10m), ct))
            .Should()
            .Be(JobSignalOutcome.Stored);

        // 4. Bounded sweep removes at most maxBatchSize = 1 expired unmatched reply per pass and records metric + warning log.
        long expiredMetricCount = 0;
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Name, "headless.jobs.signals.early_replies.expired", StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>(
            (_, measurement, _, _) => Interlocked.Add(ref expiredMetricCount, measurement)
        );
        meterListener.Start();

        var batch1 = await store.SweepExpiredSignalKeysAsync(maxBatchSize: 1, ct);
        batch1.ExpiredUnmatchedReplies.Should().ContainSingle();

        // Internal manager sweep records the metric and warning log for remaining expired unmatched reply (capOcc2 or capOcc3).
        var managerSweep = await internalManager.SweepExpiredSignalKeysAsync(ct);
        managerSweep.ExpiredUnmatchedReplies.Should().ContainSingle();
        Interlocked.Read(ref expiredMetricCount).Should().BeGreaterThanOrEqualTo(1);

        // 5. The held reply on the Reserved wait survived both TTL expiry and the sweeps!
        // Settle the workflow root -> wait must atomically consume heldReceipt and succeed!
        var timeProvider = services.GetRequiredService<TimeProvider>();
        var claimedRoot = (await store.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
        await SettleSucceededAsync(store, claimedRoot, timeProvider, ct);

        var steps = await LoadWorkflowStepsAsync(store, wfId, ct);
        steps
            .Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal))
            .Status.Should()
            .Be(JobStatus.Succeeded, "held reply attached to Reserved wait must survive early-reply TTL and sweep");

        var afterStep = steps.Single(s => string.Equals(s.StepName, "after", StringComparison.Ordinal));
        var storedSignal = await store.ReadWorkflowSignalAsync(
            wfId,
            afterStep.Id,
            callerTenantId: null,
            rejectCrossTenant: false,
            PaymentKeyV1.Name,
            ct
        );
        storedSignal.Authorized.Should().BeTrue();
        storedSignal.Payload.Should().NotBeNull();

        // 6. Detached tombstone sweep: finish and delete the workflow, wait past the 1.5s TombstoneRetention, sweep removes it.
        var claimedAfter = (await store.AcquireImmediateTimeJobsAsync([afterStep.Id], ct)).Single();
        await SettleSucceededAsync(store, claimedAfter, timeProvider, ct);
        await store.ReleaseWorkflowCompletionAsync(wfId, ct);
        var claimedComp = await JobsScenarioClaims.ClaimDueAsync(
            store,
            x => x.WorkflowId == wfId && JobContract.IsWorkflowCompletionFunction(x.Function),
            ct
        );
        await store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(claimedComp.Id, claimedComp.Lease.Generation),
            wfId,
            ct
        );

        (await manager.DeleteAsync(wfId, ct)).IsSucceeded.Should().BeTrue();
        // real-wait: lets the real database clock advance past the 1.5s detached tombstone retention window.
        await Task.Delay(TimeSpan.FromMilliseconds(1800), ct);

        var tombstoneSweep = await store.SweepExpiredSignalKeysAsync(maxBatchSize: 10, ct);
        tombstoneSweep.DeletedTombstones.Should().BeGreaterThanOrEqualTo(1);
    }

    public static async Task DashboardWaitMetadataAndUnmatchedRepliesListAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var corr = Guid.NewGuid().ToString("N");
        var armedOcc = $"dash-armed-{corr}";
        var unmatched1 = $"dash-u1-{corr}";
        var unmatched2 = $"dash-u2-{corr}";

        var builder = JobWorkflow.Named("dash-wait").Start(new SignalStepArgs(corr, "start"));
        builder.Root.Named("start").WaitFor(PaymentKeyV1, armedOcc, TimeSpan.FromMinutes(10)).Named("wait");
        var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);

        // Settle root so wait is armed.
        var timeProvider = services.GetRequiredService<TimeProvider>();
        var claimedRoot = (await store.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
        await SettleSucceededAsync(store, claimedRoot, timeProvider, ct);

        var steps = await LoadWorkflowStepsAsync(store, wfId, ct);
        var waitStep = steps.Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal));
        var run = await store.GetJobRunAsync(waitStep.Id, ct);
        run.Should().NotBeNull();
        run!.SignalName.Should().Be(PaymentKeyV1.Name);
        run.SignalOccurrence.Should().Be(armedOcc);
        run.WaitArmedAt.Should().NotBeNull();
        run.ScheduledAt.Should().NotBeNull();

        (await scheduler.SignalAsync(PaymentKeyV1, unmatched1, new PaymentReceipt("u1", 1m), ct))
            .Should()
            .Be(JobSignalOutcome.Stored);
        // real-wait: separates database-clock ReceivedAt timestamps of two unmatched replies to verify newest-first ordering.
        await Task.Delay(TimeSpan.FromMilliseconds(25), ct);
        (await scheduler.SignalAsync(PaymentKeyV1, unmatched2, new PaymentReceipt("u2", 2m), ct))
            .Should()
            .Be(JobSignalOutcome.Stored);

        var allUnmatched = await store.GetUnmatchedSignalRepliesAsync(limit: 50, ct);
        var ours = allUnmatched
            .Where(x =>
                string.Equals(x.Occurrence, unmatched1, StringComparison.Ordinal)
                || string.Equals(x.Occurrence, unmatched2, StringComparison.Ordinal)
            )
            .ToArray();
        ours.Should().HaveCount(2);
        ours[0].Occurrence.Should().Be(unmatched2, "unmatched replies must be ordered newest-first");
        ours[1].Occurrence.Should().Be(unmatched1);
        ours[0].SignalName.Should().Be(PaymentKeyV1.Name);
        ours[0].Version.Should().Be(PaymentKeyV1.Version);

        var limited = await store.GetUnmatchedSignalRepliesAsync(limit: 1, ct);
        limited.Should().ContainSingle();
    }

    /// <summary>
    /// A wait's parent ended but nothing armed the wait yet, and its timeout has passed. A reply the store already
    /// holds is judged by when it arrived, so one that came in time is still delivered however late the next send is.
    /// </summary>
    public static async Task HeldReplyOfAnUnarmedWaitIsJudgedByItsArrivalAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var held = new PaymentReceipt("held", 1m);
        var other = new PaymentReceipt("other", 2m);
        // Shorter than any two store calls, and longer than the coarsest stored timestamp.
        var justAfter = TimeSpan.FromMicroseconds(10);

        // The same reply sent again is a redelivery, and the recovery delivers the held one.
        {
            var occurrence = $"held-same-{Guid.NewGuid():N}";
            var receivedAt = await _HoldReplyAsync(scheduler, store, PaymentKeyV1, occurrence, held, ct);
            var wait = await _SeedUnarmedWaitAsync(store, occurrence, receivedAt + justAfter, ct);

            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, held, ct)).Should().Be(JobSignalOutcome.Stored);

            await store.ReclaimStalledTimeJobsAsync(ct);
            (await store.GetTimeJobByIdAsync(wait.Id, ct))!.Status.Should().Be(JobStatus.Succeeded);
        }

        // Another reply conflicts with the held one, which is still the one delivered.
        {
            var occurrence = $"held-other-{Guid.NewGuid():N}";
            var receivedAt = await _HoldReplyAsync(scheduler, store, PaymentKeyV1, occurrence, held, ct);
            var wait = await _SeedUnarmedWaitAsync(store, occurrence, receivedAt + justAfter, ct);

            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, other, ct)).Should().Be(JobSignalOutcome.Conflict);

            await store.ReclaimStalledTimeJobsAsync(ct);
            (await store.GetTimeJobByIdAsync(wait.Id, ct))!.Status.Should().Be(JobStatus.Succeeded);
            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, held, ct))
                .Should()
                .Be(JobSignalOutcome.AlreadyDelivered, "the first reply was the one delivered");
        }

        // With no reply held, the deadline has passed.
        {
            var occurrence = $"held-none-{Guid.NewGuid():N}";
            var wait = await _SeedUnarmedWaitAsync(store, occurrence, FixedInstants.LongPast, ct);

            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, held, ct)).Should().Be(JobSignalOutcome.Closed);
            (await store.GetTimeJobByIdAsync(wait.Id, ct))!.Status.Should().Be(JobStatus.Failed);
        }

        // A reply that arrived at the deadline is late.
        {
            var occurrence = $"held-late-{Guid.NewGuid():N}";
            var receivedAt = await _HoldReplyAsync(scheduler, store, PaymentKeyV1, occurrence, held, ct);
            var wait = await _SeedUnarmedWaitAsync(store, occurrence, receivedAt, ct);

            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, held, ct)).Should().Be(JobSignalOutcome.Closed);
            (await store.GetTimeJobByIdAsync(wait.Id, ct))!.Status.Should().Be(JobStatus.Failed);
        }

        // A held reply of the wrong version still holds the wait's place until the recovery discards it.
        {
            var occurrence = $"held-version-{Guid.NewGuid():N}";
            var receivedAt = await _HoldReplyAsync(scheduler, store, PaymentKeyV2, occurrence, held, ct);
            var wait = await _SeedUnarmedWaitAsync(store, occurrence, receivedAt + justAfter, ct);

            (await scheduler.SignalAsync(PaymentKeyV1, occurrence, held, ct)).Should().Be(JobSignalOutcome.Conflict);

            await store.ReclaimStalledTimeJobsAsync(ct);
            (await store.GetTimeJobByIdAsync(wait.Id, ct))!.Status.Should().Be(JobStatus.Failed);
        }
    }

    // Sends a reply before its workflow exists and reads when the store received it.
    private static async Task<DateTimeOffset> _HoldReplyAsync(
        IJobScheduler scheduler,
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        JobSignalKey<PaymentReceipt> key,
        string occurrence,
        PaymentReceipt receipt,
        CancellationToken ct
    )
    {
        (await scheduler.SignalAsync(key, occurrence, receipt, ct)).Should().Be(JobSignalOutcome.Stored);

        return (await store.GetUnmatchedSignalRepliesAsync(limit: 50, ct))
            .Should()
            .ContainSingle(x => x.Occurrence == occurrence)
            .Subject.ReceivedAt;
    }

    // A wait its parent's end should have armed, as a crash between the two writes leaves it.
    private static async Task<TimeJobEntity> _SeedUnarmedWaitAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        string occurrence,
        DateTimeOffset dueAt,
        CancellationToken ct
    )
    {
        var timeout = TimeSpan.FromMinutes(5);
        var workflowId = Guid.NewGuid();
        var wait = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            WorkflowId = workflowId,
            ParentId = workflowId,
            StepName = "wait",
            Function = JobContract.WorkflowWaitFunction,
            RunCondition = RunCondition.OnSuccess,
            Status = JobStatus.Idle,
            SignalName = PaymentKeyV1.Name,
            SignalVersion = PaymentKeyV1.Version,
            SignalOccurrence = occurrence,
            WaitTimeoutTicks = timeout.Ticks,
        };
        var root = new TimeJobEntity
        {
            Id = workflowId,
            WorkflowId = workflowId,
            StepName = "start",
            Function = SignalTestModule.FunctionName,
            Status = JobStatus.Succeeded,
            ExecutedAt = dueAt - timeout,
            Children = [wait],
        };
        var completion = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            WorkflowId = workflowId,
            Function = JobContract.WorkflowCompletionFunction,
            Status = JobStatus.Idle,
        };
        var instance = new JobWorkflowInstanceEntity
        {
            Id = workflowId,
            Name = "unarmed-wait",
            RootFunction = SignalTestModule.FunctionName,
            Status = JobWorkflowStatus.Running,
        };

        await store.AddWorkflowAsync(instance, root, completion, [], deadlineDuration: null, seeder: null, ct);

        return wait;
    }

    private static async Task _VerifyStrandedWaitRecoveryAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        IJobScheduler scheduler,
        TimeProvider timeProvider,
        bool hasHeldReply,
        CancellationToken ct
    )
    {
        var corr = Guid.NewGuid().ToString("N");
        var occ = $"stranded-{(hasHeldReply ? "held" : "arm")}-{corr}";
        var timeout = TimeSpan.FromMinutes(5);
        var receipt = new PaymentReceipt("stranded-reply", 55m);

        if (hasHeldReply)
        {
            (await scheduler.SignalAsync(PaymentKeyV1, occ, receipt, ct)).Should().Be(JobSignalOutcome.Stored);
        }

        var parentId = Guid.NewGuid();
        var waitId = Guid.NewGuid();
        var afterId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        var executedAt = timeProvider.GetUtcNow().AddSeconds(-10);

        var root = new TimeJobEntity
        {
            Id = parentId,
            WorkflowId = parentId,
            StepName = "start",
            Function = SignalTestModule.FunctionName,
            Status = JobStatus.Succeeded,
            ExecutedAt = executedAt,
            Children =
            [
                new TimeJobEntity
                {
                    Id = waitId,
                    WorkflowId = parentId,
                    ParentId = parentId,
                    StepName = "wait",
                    Function = JobContract.WorkflowWaitFunction,
                    RunCondition = RunCondition.OnSuccess,
                    Status = JobStatus.Idle,
                    SignalName = PaymentKeyV1.Name,
                    SignalVersion = PaymentKeyV1.Version,
                    SignalOccurrence = occ,
                    WaitTimeoutTicks = timeout.Ticks,
                    Children =
                    [
                        new TimeJobEntity
                        {
                            Id = afterId,
                            WorkflowId = parentId,
                            ParentId = waitId,
                            StepName = "after",
                            Function = SignalTestModule.FunctionName,
                            RunCondition = RunCondition.OnSuccess,
                            Status = JobStatus.Idle,
                        },
                    ],
                },
            ],
        };
        var completion = new TimeJobEntity
        {
            Id = completionId,
            WorkflowId = parentId,
            Function = JobContract.WorkflowCompletionFunction,
            Status = JobStatus.Idle,
        };
        var instance = new JobWorkflowInstanceEntity
        {
            Id = parentId,
            Name = $"stranded-{(hasHeldReply ? "held" : "arm")}",
            RootFunction = SignalTestModule.FunctionName,
            Status = JobWorkflowStatus.Running,
        };

        await store.AddWorkflowAsync(instance, root, completion, [], deadlineDuration: null, seeder: null, ct);

        // Stranded recovery runs inside ReclaimStalledTimeJobsAsync.
        await store.ReclaimStalledTimeJobsAsync(ct);

        var recoveredWait = (await store.GetTimeJobByIdAsync(waitId, ct))!;
        var recoveredAfter = (await store.GetTimeJobByIdAsync(afterId, ct))!;

        if (hasHeldReply)
        {
            recoveredWait.Status.Should().Be(JobStatus.Succeeded);
            recoveredWait.WaitArmedAt.Should().NotBeNull();
            recoveredAfter.ScheduledAt.Should().NotBeNull();

            var stored = await store.ReadWorkflowSignalAsync(
                parentId,
                afterId,
                callerTenantId: null,
                rejectCrossTenant: false,
                PaymentKeyV1.Name,
                ct
            );
            stored.Authorized.Should().BeTrue();
            stored.Payload.Should().NotBeNull();
        }
        else
        {
            recoveredWait.Status.Should().Be(JobStatus.Idle);
            recoveredWait.WaitArmedAt.Should().NotBeNull();
            recoveredWait.WaitArmedAt!.Value.Should().BeCloseTo(executedAt, TimeSpan.FromSeconds(1));
            recoveredWait.ScheduledAt.Should().NotBeNull();
            recoveredWait
                .ScheduledAt!.Value.Should()
                .BeCloseTo(recoveredWait.WaitArmedAt.Value + timeout, TimeSpan.FromSeconds(1));
            recoveredAfter.ScheduledAt.Should().BeNull();
        }
    }

    private static async Task<TimeJobEntity> _WaitForWaitArmedAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid workflowId,
        string stepName,
        CancellationToken ct
    )
    {
        var armed = await Eventually.UntilAsync(
            async probeCt =>
            {
                var steps = await LoadWorkflowStepsAsync(store, workflowId, probeCt);
                return steps.FirstOrDefault(s =>
                    string.Equals(s.StepName, stepName, StringComparison.Ordinal) && s.WaitArmedAt is not null
                );
            },
            row => row is not null,
            timeout: _WaitBudget,
            interval: TimeSpan.FromMilliseconds(30),
            cancellationToken: ct
        );

        return armed
            ?? throw new InvalidOperationException(
                $"Wait step '{stepName}' in workflow {workflowId} did not arm within {_WaitBudget}."
            );
    }

    public static async Task SettleSucceededAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        TimeJobEntity claimed,
        TimeProvider timeProvider,
        CancellationToken ct
    )
    {
        var state = new JobExecutionState
        {
            JobId = claimed.Id,
            WorkflowId = claimed.WorkflowId,
            FunctionName = claimed.Function,
            Type = JobType.TimeJob,
            ClaimGeneration = claimed.Lease.Generation,
            ClaimOwner = claimed.Lease.Holder,
        };
        state.SetProperty(static x => x.Status, JobStatus.Succeeded);
        state.SetProperty(static x => x.ExecutedAt, timeProvider.GetUtcNow());
        (await store.UpdateTimeJobAsync(state, ct)).Should().Be(1);
    }

    public static async Task<IReadOnlyList<TimeJobEntity>> LoadWorkflowStepsAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid workflowId,
        CancellationToken ct
    )
    {
        var roots = await store.GetTimeJobsAsync(x => x.WorkflowId == workflowId, ct);
        var seen = new HashSet<Guid>();
        var list = new List<TimeJobEntity>();
        var pending = new Queue<Guid>();

        foreach (var root in roots)
        {
            pending.Enqueue(root.Id);
        }

        while (pending.TryDequeue(out var id))
        {
            if (!seen.Add(id))
            {
                continue;
            }

            var node = await JobsScenarioReads.ReadAsync(store, id, ct);
            if (node is null || JobContract.IsWorkflowCompletionFunction(node.Function))
            {
                continue;
            }

            list.Add(node);
            foreach (var child in node.Children)
            {
                pending.Enqueue(child.Id);
            }
        }

        return list;
    }
}

public sealed record SignalStepArgs(string Correlation, string Action);

public sealed record PaymentReceipt(string TransactionId, decimal Amount);

public sealed record ShipmentReceipt(string TrackingCode);

public sealed class SignalRunGate
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class SignalRunProbe
{
    private readonly ConcurrentQueue<string> _executed = new();
    private readonly ConcurrentQueue<PaymentReceipt> _paymentReceipts = new();
    private readonly ConcurrentQueue<ShipmentReceipt> _shipmentReceipts = new();

    public IReadOnlyList<string> Executed => [.. _executed];

    public IReadOnlyList<PaymentReceipt> PaymentReceipts => [.. _paymentReceipts];

    public IReadOnlyList<ShipmentReceipt> ShipmentReceipts => [.. _shipmentReceipts];

    public void Record(string action) => _executed.Enqueue(action);

    public void RecordPayment(PaymentReceipt receipt) => _paymentReceipts.Enqueue(receipt);

    public void RecordShipment(ShipmentReceipt receipt) => _shipmentReceipts.Enqueue(receipt);
}

public sealed class SignalTestModule : IJobsModule
{
    public const string FunctionName = "tests.signal.step";

    private static readonly ConcurrentDictionary<string, SignalRunProbe> _Probes = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, SignalRunGate> _Gates = new(StringComparer.Ordinal);

    public static SignalRunProbe RegisterRun(string correlation)
    {
        var probe = new SignalRunProbe();
        _Probes[correlation] = probe;
        return probe;
    }

    public static SignalRunGate RegisterGate(string correlation)
    {
        var gate = new SignalRunGate();
        _Gates[correlation] = gate;
        return gate;
    }

    public static void Register(JobsCatalogBuilder catalog)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [FunctionName] = new()
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    MaxConcurrency = 0,
                    JobType = typeof(SignalStepJob),
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider.GetRequestAsync<SignalStepArgs>(ctx, ct).ConfigureAwait(false)
                        )!;
                        _Probes.TryGetValue(args.Correlation, out var probe);
                        probe?.Record(args.Action);

                        switch (args.Action)
                        {
                            case "wait-gate":
                                if (_Gates.TryGetValue(args.Correlation, out var gate))
                                {
                                    gate.Entered.TrySetResult();
                                    await gate.Release.Task.WaitAsync(ct).ConfigureAwait(false);
                                }
                                break;
                            case "read-payment":
                            {
                                var val = await ctx.GetSignalAsync(JobsSignalScenarios.PaymentKeyV1, ct)
                                    .ConfigureAwait(false);
                                if (val.TryGetValue(out var receipt) && receipt is not null)
                                {
                                    probe?.RecordPayment(receipt);
                                }
                                break;
                            }
                            case "read-both":
                            {
                                var p = await ctx.GetSignalAsync(JobsSignalScenarios.PaymentKeyV1, ct)
                                    .ConfigureAwait(false);
                                if (p.TryGetValue(out var receipt) && receipt is not null)
                                {
                                    probe?.RecordPayment(receipt);
                                }
                                var s = await ctx.GetSignalAsync(JobsSignalScenarios.ShipmentKeyV1, ct)
                                    .ConfigureAwait(false);
                                if (s.TryGetValue(out var shipment) && shipment is not null)
                                {
                                    probe?.RecordShipment(shipment);
                                }
                                break;
                            }
                            case "decide-skip":
                                ctx.Decide(JobsSignalScenarios.ChooseSkipPath);
                                break;
                            case "fail-fatal":
                                ctx.Fail("parent failed fatally");
                                break;
                        }
                    },
                },
            }
        );

        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [FunctionName] = new(FunctionName, typeof(SignalStepArgs), string.Empty, JobPriority.Normal, 0),
            }
        );
    }

    public sealed class SignalStepJob : IJob<SignalStepArgs>
    {
        public ValueTask ExecuteAsync(JobContext<SignalStepArgs> context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
