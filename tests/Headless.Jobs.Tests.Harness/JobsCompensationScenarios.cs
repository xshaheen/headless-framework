// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.MultiTenancy;
using Headless.Reliability;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-store conformance suite for saga compensation, cancellation drain and grace, dispatch grace,
/// operator repair (<see cref="IJobScheduler.ResumeCompensationAsync"/>,
/// <see cref="IJobScheduler.SkipCompensationAsync"/>, <see cref="IJobScheduler.ResolveWorkflowAsync"/>),
/// append-only workflow events, undo immutability, and workflow deletion/purge rules.
/// Runs identically on InMemory, PostgreSQL, SQL Server (RC), and SQL Server (RCSI).
/// </summary>
public static class JobsCompensationScenarios
{
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(30);
    private static readonly JobOptions _NoRetries = new() { Retries = 0 };

    public static readonly JobStepKey<string> RootValueKey = new("tests.comp.root", "v1");
    public static readonly JobStepKey<string> BranchValueKey = new("tests.comp.branch", "v1");
    public static readonly JobSignalKey<string> PaymentSignalKey = new("tests.comp.signal", "v1");
    public static readonly JobDecisionPath TakePaidPath = new("paid");
    public static readonly JobDecisionPath TakeFreePath = new("free");

    // -------------------------------------------------------------------------
    // 1. Reverse order across topologies (chain, fan-out+join, decision, Catch,
    //    wait, multiple undos per step, undo-less nodes in between)
    // -------------------------------------------------------------------------

    public static async Task ReverseOrderAcrossTopologiesAndCatchAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();

        // 1a. Chain with undo-less node in between and multiple dynamic undos on one step.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = CompensationTestModule.RegisterRun(correlation);

            var builder = JobWorkflow
                .Named("comp-chain-multi")
                .Start(new CompStepArgs(correlation, "s1", "ok"), _NoRetries);
            builder
                .Root.Named("s1")
                .CompensateWith(new CompUndoArgs(correlation, "u1-static"), new JobCompensationOptions { Retries = 0 })
                .Then(new CompStepArgs(correlation, "s2-no-undo", "ok"), _NoRetries)
                .Named("s2")
                .Then(new CompStepArgs(correlation, "s3-multi", "register-two"), _NoRetries)
                .Named("s3")
                .CompensateWith(new CompUndoArgs(correlation, "u3-static"), new JobCompensationOptions { Retries = 0 })
                .Then(new CompStepArgs(correlation, "s4-fail", "fail"), _NoRetries)
                .Named("s4");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var run = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Compensated, ct);
            run.EndReason.Should().Be(JobWorkflowEndReason.Failure);
            run.CompletedAt.Should().NotBeNull();
            run.PurgeAfter.Should().NotBeNull();

            // Within s3: dynamic #2 (ordinal 3) -> dynamic #1 (ordinal 2) -> static (ordinal 1), then s1 static.
            probe.Undos.Should().Equal("u3-dyn-2", "u3-dyn-1", "u3-static", "u1-static");

            var events = await scheduler.GetWorkflowEventsAsync(wfId, afterRevision: null, limit: 50, ct);
            events.Should().NotBeNull();
            events!
                .Select(e => e.Kind)
                .Should()
                .ContainInOrder(
                    JobWorkflowEventKind.Enqueued,
                    JobWorkflowEventKind.CompensationStarted,
                    JobWorkflowEventKind.CompensationRoundPublished,
                    JobWorkflowEventKind.Completed
                );
        }

        // 1b. Fan-out with join: join fails -> both branches undo before root undo.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = CompensationTestModule.RegisterRun(correlation);

            var builder = JobWorkflow
                .Named("comp-fanout-join")
                .Start(new CompStepArgs(correlation, "root", "ok"), _NoRetries);
            builder
                .Root.Named("root")
                .CompensateWith(new CompUndoArgs(correlation, "u-root"), new JobCompensationOptions { Retries = 0 })
                .FanOut(branches =>
                {
                    branches.Add(new CompStepArgs(correlation, "b1", "ok"), _NoRetries, b =>
                        b.Named("b1")
                            .CompensateWith(
                                new CompUndoArgs(correlation, "u-b1"),
                                new JobCompensationOptions { Retries = 0 }
                            )
                    );
                    branches.Add(new CompStepArgs(correlation, "b2", "ok"), _NoRetries, b =>
                        b.Named("b2")
                            .CompensateWith(
                                new CompUndoArgs(correlation, "u-b2"),
                                new JobCompensationOptions { Retries = 0 }
                            )
                    );
                })
                .Join(new CompStepArgs(correlation, "join", "fail"), JoinPolicy.AllSucceeded, _NoRetries)
                .Named("join");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var run = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Compensated, ct);
            run.EndReason.Should().Be(JobWorkflowEndReason.Failure);

            probe.Undos.Should().HaveCount(3);
            // Both branch undos must finish in round 1 before root undo runs in round 2.
            probe.Undos.Take(2).Should().BeEquivalentTo(["u-b1", "u-b2"]);
            probe.Undos[^1].Should().Be("u-root");
        }

        // 1c. Decision path: only taken path runs and undos; pruned path is never armed or compensated.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = CompensationTestModule.RegisterRun(correlation);

            var builder = JobWorkflow
                .Named("comp-decision")
                .Start(new CompStepArgs(correlation, "decider", "decide-paid"), _NoRetries);
            builder
                .Root.Named("decider")
                .CompensateWith(new CompUndoArgs(correlation, "u-decider"), new JobCompensationOptions { Retries = 0 })
                .Decide(paths =>
                {
                    paths
                        .Path(TakePaidPath, path =>
                            path.Then(new CompStepArgs(correlation, "charge", "ok"), _NoRetries)
                                .Named("charge")
                                .CompensateWith(
                                    new CompUndoArgs(correlation, "u-charge"),
                                    new JobCompensationOptions { Retries = 0 }
                                )
                                .Then(new CompStepArgs(correlation, "ship-fail", "fail"), _NoRetries)
                        )
                        .Path(TakeFreePath, path =>
                            path.Then(new CompStepArgs(correlation, "free-step", "ok"), _NoRetries)
                                .CompensateWith(
                                    new CompUndoArgs(correlation, "u-free"),
                                    new JobCompensationOptions { Retries = 0 }
                                )
                        );
                });

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Compensated, ct);
            probe.Undos.Should().Equal("u-charge", "u-decider");
        }

        // 1d. Failure handled by Catch runs NO undo and workflow ends Succeeded.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = CompensationTestModule.RegisterRun(correlation);

            var builder = JobWorkflow
                .Named("comp-catch-handled")
                .Start(new CompStepArgs(correlation, "reserve", "ok"), _NoRetries);
            var step2 = builder
                .Root.Named("reserve")
                .CompensateWith(new CompUndoArgs(correlation, "u-reserve"), new JobCompensationOptions { Retries = 0 })
                .Then(new CompStepArgs(correlation, "fragile", "fail"), _NoRetries)
                .Named("fragile");
            step2.Catch(new CompStepArgs(correlation, "recover", "ok"), _NoRetries).Named("recover");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var run = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Succeeded, ct);
            run.EndReason.Should().BeNull();
            probe.Undos.Should().BeEmpty("a failure handled by Catch must not trigger compensation");
        }

        // 1e. Wait in chain: post-wait failure compensates pre-wait steps while wait itself has no undo.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = CompensationTestModule.RegisterRun(correlation);
            var occurrence = $"comp-wait-{correlation}";

            var builder = JobWorkflow
                .Named("comp-with-wait")
                .Start(new CompStepArgs(correlation, "reserve", "ok"), _NoRetries);
            builder
                .Root.Named("reserve")
                .CompensateWith(new CompUndoArgs(correlation, "u-reserve"), new JobCompensationOptions { Retries = 0 })
                .WaitFor(PaymentSignalKey, occurrence, TimeSpan.FromMinutes(10))
                .Named("await-pay")
                .Then(new CompStepArgs(correlation, "ship", "fail"), _NoRetries)
                .Named("ship");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            await _WaitForSignalDeliveredAsync(scheduler, PaymentSignalKey, occurrence, "paid-1", ct);
            await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Compensated, ct);
            probe.Undos.Should().Equal("u-reserve");
        }
    }

    // -------------------------------------------------------------------------
    // 2. Crash points: before arming, between arming and invocation, after
    //    effect, and during round publication
    // -------------------------------------------------------------------------

    public static async Task CrashPointsAroundArmingInvocationEffectAndRoundPublicationAsync(
        IServiceProvider services,
        Func<Guid, CancellationToken, Task> lapseLeaseAsync,
        CancellationToken ct
    )
    {
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var markFailedNoRetries = new JobOptions { Retries = 0, OnNodeDeath = NodeDeathPolicy.MarkFailed };

        // 2a. Crash BEFORE static arming: step claimed, lease expires & reclaimed -> Failed -> NO undo runs.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var builder = JobWorkflow
                .Named("crash-before-arm")
                .Start(new CompStepArgs(correlation, "s1", "ok"), markFailedNoRetries);
            builder
                .Root.Named("s1")
                .CompensateWith(new CompUndoArgs(correlation, "u1"), new JobCompensationOptions { Retries = 0 });

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var step = (await store.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();

            // Do NOT arm static compensation; lapse the claimed lease and recover through ReclaimStalledTimeJobsAsync.
            await _LapseAndReclaimToFailAsync(store, lapseLeaseAsync, step.Id, ct);

            await _RunCompletionStepAsync(store, wfId, ct);
            var run = await scheduler.GetWorkflowAsync(wfId, ct);
            run!.Status.Should().Be(JobWorkflowStatus.Failed);
            var comps = await store.GetWorkflowCompensationsAsync(wfId, false, 10, cancellationToken: ct);
            comps.Should().ContainSingle().Which.IsArmed.Should().BeFalse();
            comps.Single().UndoJobId.Should().BeNull();
        }

        // 2b. Crash BETWEEN arming and invocation: arm succeeds, lease expires & reclaimed -> armed undo IS published.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var builder = JobWorkflow
                .Named("crash-after-arm")
                .Start(new CompStepArgs(correlation, "s1", "ok"), markFailedNoRetries);
            builder
                .Root.Named("s1")
                .CompensateWith(new CompUndoArgs(correlation, "u1"), new JobCompensationOptions { Retries = 0 });

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var step = (await store.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
            var arm = await store.ArmStaticCompensationAsync(
                JobsLeaseTables.TimeJob(step.Id, step.Lease.Generation),
                step.Id,
                ct
            );
            arm.Should().Be(JobCompensationArmOutcome.Armed);

            // Simulate crash before handler runs -> recover via lease expiry and reclaim.
            await _LapseAndReclaimToFailAsync(store, lapseLeaseAsync, step.Id, ct);
            await _RunCompletionStepAsync(store, wfId, ct);

            var run = await scheduler.GetWorkflowAsync(wfId, ct);
            run!.Status.Should().Be(JobWorkflowStatus.Compensating);
            var comps = await store.GetWorkflowCompensationsAsync(wfId, false, 10, cancellationToken: ct);
            var undoId = comps.Should().ContainSingle().Which.UndoJobId.Should().NotBeNull().And.Subject!.Value;

            // Complete 2b's undo so 2b leaves no earlier Idle row in the table before 2c runs.
            var undo2b = (await store.AcquireImmediateTimeJobsAsync([undoId], ct)).Single();
            await _SetStatusAsync(store, undo2b, JobStatus.Succeeded, ct);
            await _RunCompletionStepAsync(store, wfId, ct);
            (await scheduler.GetWorkflowAsync(wfId, ct))!.Status.Should().Be(JobWorkflowStatus.Compensated);
        }

        // 2c. Crash AFTER effect + dynamic registration (ordinal starts at 1 for dynamic-only steps),
        //     reclaim recovery, AND idempotent replay of the original completion token after round publication.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var builder = JobWorkflow
                .Named("crash-after-effect-and-round")
                .Start(new CompStepArgs(correlation, "s1", "ok"), markFailedNoRetries);
            builder.Root.Named("s1");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var step = (await store.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();

            var reg = await store.RegisterWorkflowCompensationAsync(
                MakeRegistrationRequest(wfId, step, new CompUndoArgs(correlation, "u-dyn"), "op-1"),
                ct
            );
            reg.Outcome.Should().Be(JobCompensationRegistrationOutcome.Registered);

            // Step crashes after registering its undo -> lease expires and reclaim settles Failed.
            await _LapseAndReclaimToFailAsync(store, lapseLeaseAsync, step.Id, ct);

            // CompleteWorkflowAsync publishes round 1 atomically with releasing the completion row.
            var completionToken = await _RunCompletionStepReturningTokenAsync(store, wfId, ct);
            var compsAfter1 = await store.GetWorkflowCompensationsAsync(wfId, false, 10, cancellationToken: ct);
            var compItem = compsAfter1.Should().ContainSingle().Subject;
            compItem.Ordinal.Should().Be(1, "ordinal 0 is reserved for static compensations");
            var undoId1 = compItem.UndoJobId!.Value;

            // Replaying the original completion token must be fenced (Lost) and leave exactly 1 undo and 1 CompensationStarted event.
            var replayResult = await store.CompleteWorkflowAsync(completionToken, wfId, ct);
            replayResult.Settled.Should().BeFalse();
            replayResult.PublishedCompensationRound.Should().BeNull();

            // While the round-1 undo is still unfinished (Idle), the completion gate must NOT expose
            // the completion row to normal claims, and no duplicate undo rows or events exist.
            var peekWhileUndoing = await store.GetEarliestTimeJobsAsync(ct);
            peekWhileUndoing
                .Jobs.Should()
                .NotContain(x => x.WorkflowId == wfId && JobContract.IsWorkflowCompletionFunction(x.Function));
            var compsAfter2 = await store.GetWorkflowCompensationsAsync(wfId, false, 10, cancellationToken: ct);
            compsAfter2.Should().ContainSingle().Which.UndoJobId.Should().Be(undoId1);
            var eventsAfterReplay = await scheduler.GetWorkflowEventsAsync(wfId, null, 20, ct);
            eventsAfterReplay!.Count(e => e.Kind == JobWorkflowEventKind.CompensationStarted).Should().Be(1);

            // Complete the undo -> workflow ends Compensated.
            var undoClaim = (await store.AcquireImmediateTimeJobsAsync([undoId1], ct)).Single();
            await _SetStatusAsync(store, undoClaim, JobStatus.Succeeded, ct);
            await _RunCompletionStepAsync(store, wfId, ct);
            (await scheduler.GetWorkflowAsync(wfId, ct))!.Status.Should().Be(JobWorkflowStatus.Compensated);
        }

        // 2d. Fan-out parent commits Succeeded without its release callback -> all-parent reconciliation recovers
        //     missing EligibleAt on timed JoinId branches without resetting existing stamps.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var builder = JobWorkflow
                .Named("fanout-branch-recovery")
                .Start(new CompStepArgs(correlation, "root", "ok"), _NoRetries);
            builder
                .Root.Named("root")
                .FanOut(branches =>
                {
                    branches.Add(new CompStepArgs(correlation, "b1", "ok"), _NoRetries);
                    branches.Add(new CompStepArgs(correlation, "b2", "ok"), _NoRetries);
                })
                .Join(new CompStepArgs(correlation, "join", "ok"), JoinPolicy.AllSucceeded, _NoRetries);

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var rootClaim = (await store.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
            // Commit parent Succeeded directly without invoking child-release callback for root.
            await _SetStatusAsync(store, rootClaim, JobStatus.Succeeded, ct);

            var stepsBefore = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, ct);
            var branchesBefore = stepsBefore.Where(s => s.ParentId == wfId && s.JoinId is not null).ToArray();
            branchesBefore.Should().HaveCount(2);
            branchesBefore.Should().AllSatisfy(b => b.EligibleAt.Should().BeNull());

            // All-parent reconciliation must stamp missing EligibleAt on both timed JoinId branches.
            await store.ApplyParentTerminalRunConditionsAsync(parentId: null, ct);

            var stepsAfterFirst = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, ct);
            var branchesAfterFirst = stepsAfterFirst.Where(s => s.ParentId == wfId && s.JoinId is not null).ToArray();
            branchesAfterFirst.Should().AllSatisfy(b => b.EligibleAt.Should().NotBeNull());
            var originalStamps = branchesAfterFirst.ToDictionary(b => b.Id, b => b.EligibleAt!.Value);

            // A second all-parent reconciliation must preserve existing EligibleAt stamps unchanged.
            await store.ApplyParentTerminalRunConditionsAsync(parentId: null, ct);
            var stepsAfterSecond = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, ct);
            foreach (var b in stepsAfterSecond.Where(s => s.ParentId == wfId && s.JoinId is not null))
            {
                b.EligibleAt.Should().Be(originalStamps[b.Id]);
            }
        }

        // 2e. Cancelled Queued step whose lease expires past dispatch grace must NOT be failed by dispatch sweep;
        //     reclaim settles it Cancelled instead of Failed (never triggering a failure Catch).
        {
            var correlation = Guid.NewGuid().ToString("N");
            var builder = JobWorkflow
                .Named("cancel-queued-before-dispatch")
                .Start(new CompStepArgs(correlation, "s1", "ok"), _NoRetries);
            builder
                .Root.Named("s1")
                .Catch(new CompStepArgs(correlation, "catch-step", "ok"), _NoRetries)
                .Named("catch-step");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var rootRow = (await store.GetTimeJobByIdAsync(wfId, ct))!;
            var claimed = (await store.QueueTimeJobsAsync([rootRow], ct).ToArrayAsync(ct)).Single();
            claimed.Status.Should().Be(JobStatus.Queued);

            (await scheduler.CancelWorkflowAsync(wfId, ct)).Should().BeTrue();

            // Lapse the queued lease deterministically, then run dispatch sweep BEFORE reclaim with a tiny grace.
            await lapseLeaseAsync(wfId, ct);

            var sweep = await store.SweepExpiredWorkflowDispatchGraceAsync(
                TimeSpan.FromMilliseconds(1),
                maxBatchSize: 50,
                ct
            );
            sweep.FailedMemberIds.Should().NotContain(wfId);

            // Reclaim settles the cancelled queued step as Cancelled (not Failed).
            var reclaimed = await store.ReclaimStalledTimeJobsAsync(ct);
            reclaimed.Cancelled.Should().BeGreaterThanOrEqualTo(1);
            var settledStep = await store.GetTimeJobByIdAsync(wfId, ct);
            settledStep!.Status.Should().Be(JobStatus.Cancelled);
        }
    }

    /// <summary>
    /// A node dies while it runs an undo. The recovery takes the undo back and charges the lost attempt, and a surviving
    /// host then runs it once and the workflow ends compensated.
    /// </summary>
    public static async Task LostUndoAttemptIsChargedAndRunsAgainAsync(
        IServiceProvider deadNode,
        IServiceProvider survivor,
        Func<Guid, CancellationToken, Task> lapseLeaseAsync,
        ChainRootEndPath path,
        CancellationToken ct
    )
    {
        var (workflowId, undoId, probe) = await _LoseUndoAttemptAsync(
            deadNode,
            survivor,
            lapseLeaseAsync,
            path,
            retries: 1,
            ct
        );

        await survivor.GetRequiredService<IJobsHostScheduler>().StartAsync(ct);
        await _WaitForStatusAsync(
            survivor.GetRequiredService<IJobScheduler>(),
            workflowId,
            JobWorkflowStatus.Compensated,
            ct
        );

        var store = survivor.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var undo = (await store.GetTimeJobByIdAsync(undoId, ct))!;
        undo.Status.Should().BeOneOf(JobsScenarioReads.Success);
        undo.RetryCount.Should().Be(1, "only the lost attempt was charged");
        probe.Undos.Should().Equal("u1");
        (await store.GetTimeJobAttemptsAsync(undoId, ct))
            .Select(x => x.Outcome)
            .Should()
            .BeEquivalentTo([JobAttemptOutcome.Lost, JobAttemptOutcome.Succeeded]);
    }

    /// <summary>
    /// A node dies while it runs the last attempt an undo has. The recovery only charges it, and the next host to claim
    /// the undo fails it without running the handler, so the workflow ends with a failed compensation.
    /// </summary>
    public static async Task LostLastUndoAttemptFailsTheCompensationAsync(
        IServiceProvider deadNode,
        IServiceProvider survivor,
        Func<Guid, CancellationToken, Task> lapseLeaseAsync,
        ChainRootEndPath path,
        CancellationToken ct
    )
    {
        var (workflowId, undoId, probe) = await _LoseUndoAttemptAsync(
            deadNode,
            survivor,
            lapseLeaseAsync,
            path,
            retries: 0,
            ct
        );

        await survivor.GetRequiredService<IJobsHostScheduler>().StartAsync(ct);
        await _WaitForStatusAsync(
            survivor.GetRequiredService<IJobScheduler>(),
            workflowId,
            JobWorkflowStatus.CompensationFailed,
            ct
        );

        var store = survivor.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var undo = (await store.GetTimeJobByIdAsync(undoId, ct))!;
        undo.Status.Should().Be(JobStatus.Failed);
        undo.RetryCount.Should().Be(1);
        undo.FailureFingerprint.Should().Be(JobFailureFingerprints.RetryBudgetExhaustedByRecovery);
        probe.Undos.Should().BeEmpty("no attempt was left to run the handler");
    }

    // Leaves what a node that died inside an undo leaves: a claimed, started undo whose lease then lapses. Recovers it
    // through the manager call a host makes, and checks the row before any scheduler can claim it: the survivor's
    // scheduler waits for a manual start.
    private static async Task<(Guid WorkflowId, Guid UndoId, CompensationRunProbe Probe)> _LoseUndoAttemptAsync(
        IServiceProvider deadNode,
        IServiceProvider survivor,
        Func<Guid, CancellationToken, Task> lapseLeaseAsync,
        ChainRootEndPath path,
        int retries,
        CancellationToken ct
    )
    {
        var store = deadNode.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var correlation = Guid.NewGuid().ToString("N");
        var probe = CompensationTestModule.RegisterRun(correlation);
        var builder = JobWorkflow
            .Named("lost-undo-attempt")
            .Start(new CompStepArgs(correlation, "s1", "ok"), _NoRetries);
        builder
            .Root.Named("s1")
            .CompensateWith(
                new CompUndoArgs(correlation, "u1"),
                // Longer than any lapse, so the attempt is lost to the crash and never to its own timeout.
                new JobCompensationOptions { Retries = retries, AttemptTimeout = TimeSpan.FromDays(1) }
            );

        // given: a failed workflow that published its undo
        var workflowId = await deadNode.GetRequiredService<IJobScheduler>().EnqueueAsync(builder.Build(), ct);
        var step = (await store.AcquireImmediateTimeJobsAsync([workflowId], ct)).Single();
        (await store.ArmStaticCompensationAsync(JobsLeaseTables.TimeJob(step.Id, step.Lease.Generation), step.Id, ct))
            .Should()
            .Be(JobCompensationArmOutcome.Armed);
        await _SetStatusAsync(store, step, JobStatus.Failed, ct);
        await _RunCompletionStepAsync(store, workflowId, ct);
        var undoId = (await store.GetWorkflowCompensationsAsync(workflowId, false, 10, cancellationToken: ct))
            .Should()
            .ContainSingle()
            .Which.UndoJobId!.Value;

        // and: a node that claimed the undo, started its attempt, and died
        var claimed = (await store.AcquireImmediateTimeJobsAsync([undoId], ct)).Single();
        var holder = claimed.Lease.Holder!;
        var row = JobsLeaseTables.TimeJob(undoId, claimed.Lease.Generation);
        (await store.OpenTimeJobAttemptAsync(row, holder, FixedInstants.LongPast, ct)).Should().BeTrue();
        await lapseLeaseAsync(undoId, ct);

        // when: another host recovers what the dead node held
        var manager = survivor.GetRequiredService<IInternalJobManager>();
        var counts =
            path == ChainRootEndPath.StalledLease
                ? await manager.ReclaimStalledResources(ct)
                : await manager.ReleaseDeadNodeResources(holder, ct);

        // then: the undo waits for its next claim with the lost attempt charged, whatever budget it has left
        counts.Released.Should().Be(1);
        counts.MarkedFailed.Should().Be(0, "a recovery leaves a spent budget to the next claim");
        var survivorStore = survivor.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var released = (await survivorStore.GetTimeJobByIdAsync(undoId, ct))!;
        released.Status.Should().Be(JobStatus.Idle);
        released.RetryCount.Should().Be(1);
        released.AttemptStartedAt.Should().BeNull();
        released.EligibleAt.Should().NotBeNull();
        released.ExceptionMessage.Should().BeNull();
        released.FailureFingerprint.Should().BeNull();
        released
            .Lease.State.Should()
            .Be(path == ChainRootEndPath.StalledLease ? RowLeaseState.Abandoned : RowLeaseState.Revoked);
        (await survivorStore.GetTimeJobAttemptsAsync(undoId, ct))
            .Should()
            .ContainSingle()
            .Which.Outcome.Should()
            .Be(JobAttemptOutcome.Lost);
        (await survivor.GetRequiredService<IJobScheduler>().GetWorkflowAsync(workflowId, ct))!
            .Status.Should()
            .Be(JobWorkflowStatus.Compensating);

        // and: a write the dead node still had in flight changes nothing
        (await _WriteStatusAsync(store, claimed, JobStatus.Succeeded, ct)).Should().Be(0);

        return (workflowId, undoId, probe);
    }

    // -------------------------------------------------------------------------
    // 3. Undo read visibility & write refusal
    // -------------------------------------------------------------------------

    public static async Task UndoReadVisibilityAndWriteRefusalAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var correlation = Guid.NewGuid().ToString("N");
        var probe = CompensationTestModule.RegisterRun(correlation);
        var occurrence = $"vis-sig-{correlation}";

        var builder = JobWorkflow
            .Named("comp-visibility")
            .Start(new CompStepArgs(correlation, "root", "set-root-result"), _NoRetries);
        builder
            .Root.Named(RootValueKey)
            .WaitFor(PaymentSignalKey, occurrence, TimeSpan.FromMinutes(10))
            .Named("wait-pay")
            .FanOut(BranchValueKey, branches =>
            {
                branches.Add(new CompStepArgs(correlation, "b1", "set-branch-result"), _NoRetries, b =>
                    b.Named("b1")
                        .CompensateWith(
                            new CompUndoArgs(correlation, "u-branch-reads"),
                            new JobCompensationOptions { Retries = 0 }
                        )
                );
                branches.Add(new CompStepArgs(correlation, "b2", "ok"), _NoRetries, b => b.Named("b2"));
            })
            .Join(new CompStepArgs(correlation, "join", "fail"), JoinPolicy.AllSucceeded, _NoRetries)
            .Named("join");

        var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
        await _WaitForSignalDeliveredAsync(scheduler, PaymentSignalKey, occurrence, "sig-payload-42", ct);
        await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Compensated, ct);

        probe.ObservedValues.Should().Contain("root=root-val-1");
        probe.ObservedValues.Should().Contain("signal=sig-payload-42");
        probe.ObservedValues.Should().Contain("branch=branch-val-b1");
        probe.ObservedValues.Should().Contain("register-refused");

        // Attempting SetResult or Decide from an undo job throws InvalidOperationException and records a fatal failure.
        var badCorr = Guid.NewGuid().ToString("N");
        var badProbe = CompensationTestModule.RegisterRun(badCorr);
        var badBuilder = JobWorkflow
            .Named("comp-write-refusal")
            .Start(new CompStepArgs(badCorr, "s1", "ok"), _NoRetries);
        badBuilder
            .Root.Named("s1")
            .CompensateWith(new CompUndoArgs(badCorr, "u-write-refuse"), new JobCompensationOptions { Retries = 0 })
            .Then(new CompStepArgs(badCorr, "s2", "fail"), _NoRetries);

        var badWfId = await scheduler.EnqueueAsync(badBuilder.Build(), ct);
        await _WaitForStatusAsync(scheduler, badWfId, JobWorkflowStatus.CompensationFailed, ct);
        badProbe.ObservedValues.Should().Contain("set-result-refused");
        badProbe.ObservedValues.Should().Contain("decide-refused");
    }

    // -------------------------------------------------------------------------
    // 4. Cancellation drain (active, idle, waiting on signal) + grace timeout
    // -------------------------------------------------------------------------

    public static async Task CancellationDrainWaitClosingAndGraceEnforcementAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        // 4a. Cancel while active step is running + idle successor exists: drains active, cancels idle, runs undos.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = CompensationTestModule.RegisterRun(correlation);
            var gate = CompensationTestModule.RegisterGate(correlation);

            var builder = JobWorkflow
                .Named("comp-cancel-active")
                .Start(new CompStepArgs(correlation, "s1", "ok"), _NoRetries);
            builder
                .Root.Named("s1")
                .CompensateWith(new CompUndoArgs(correlation, "u-s1"), new JobCompensationOptions { Retries = 0 })
                .Then(new CompStepArgs(correlation, "s2-active", "wait-gate-coop"), _NoRetries)
                .Named("s2")
                .Then(new CompStepArgs(correlation, "s3-idle", "ok"), _NoRetries)
                .Named("s3");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            await gate.Entered.Task.WaitAsync(_WaitBudget, ct);

            (await scheduler.CancelWorkflowAsync(wfId, ct)).Should().BeTrue();
            var run = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Compensated, ct);
            run.EndReason.Should().Be(JobWorkflowEndReason.Cancellation);
            run.CancelRequested.Should().BeTrue();
            probe.Undos.Should().Equal("u-s1");
            probe.Steps.Should().NotContain("s3-idle");
        }

        // 4b. Cancel while waiting on signal: closes wait & signal key, then runs pre-wait undos.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = CompensationTestModule.RegisterRun(correlation);
            var occurrence = $"cancel-wait-{correlation}";

            var builder = JobWorkflow
                .Named("comp-cancel-wait")
                .Start(new CompStepArgs(correlation, "s1", "ok"), _NoRetries);
            builder
                .Root.Named("s1")
                .CompensateWith(new CompUndoArgs(correlation, "u-s1"), new JobCompensationOptions { Retries = 0 })
                .WaitFor(PaymentSignalKey, occurrence, TimeSpan.FromMinutes(10))
                .Named("await-pay")
                .Then(new CompStepArgs(correlation, "after-wait", "ok"), _NoRetries);

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            await _WaitForWaitArmedAsync(store, wfId, "await-pay", ct);

            (await scheduler.CancelWorkflowAsync(wfId, ct)).Should().BeTrue();
            var run = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Compensated, ct);
            run.EndReason.Should().Be(JobWorkflowEndReason.Cancellation);
            probe.Undos.Should().Equal("u-s1");
            (await scheduler.SignalAsync(PaymentSignalKey, occurrence, "late", ct))
                .Should()
                .Be(JobSignalOutcome.Closed);
        }

        // 4c. Active step holding lease past cancellation grace is terminated by store clock on renew/reclaim.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = CompensationTestModule.RegisterRun(correlation);
            var gate = CompensationTestModule.RegisterGate(correlation);

            var builder = JobWorkflow
                .Named("comp-cancel-grace")
                .Start(new CompStepArgs(correlation, "s1", "ok"), _NoRetries);
            builder
                .Root.Named("s1")
                .CompensateWith(new CompUndoArgs(correlation, "u-s1"), new JobCompensationOptions { Retries = 0 })
                .Then(new CompStepArgs(correlation, "s2-stubborn", "wait-gate-stubborn"), _NoRetries)
                .Named("s2");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            await gate.Entered.Task.WaitAsync(_WaitBudget, ct);

            (await scheduler.CancelWorkflowAsync(wfId, ct)).Should().BeTrue();
            // Assert the store capped s2's active lease expiry against the recorded CancelRequestedAt + grace
            // (well below the host's 30-second LeaseDuration), proving immediate cutoff enforcement.
            var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, ct);
            var s2 = steps.Single(s => string.Equals(s.StepName, "s2", StringComparison.Ordinal));
            s2.CancelRequestedAt.Should().NotBeNull();
            if (s2.Lease.ExpiresAt is { } cappedExpiry && s2.Status is JobStatus.InProgress or JobStatus.Queued)
            {
                (cappedExpiry - s2.CancelRequestedAt!.Value).Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(2));
            }

            // Do NOT release gate — cancellation grace (1s, vs 30s lease) must force-terminate s2 and run u-s1.
            try
            {
                var run = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Compensated, ct);
                run.EndReason.Should().Be(JobWorkflowEndReason.Cancellation);
                probe.Undos.Should().Equal("u-s1");
            }
            finally
            {
                gate.Release.TrySetResult();
            }
        }
    }

    // -------------------------------------------------------------------------
    // 5. Undo failure and attempt timeout; dispatch grace (with incompatibility
    //    backoff; waits and standalone jobs exempt)
    // -------------------------------------------------------------------------

    public static async Task UndoFailureAndAttemptTimeoutAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        // Undo hangs past AttemptTimeout -> lease renewal refused & reclaimed -> CompensationFailed.

        // Long enough for the first claim and dispatch of an undo in a fresh process on a loaded machine: with no
        // retries, a timeout that passes before the handler starts fails the undo and the gate never opens.
        var attemptTimeout = TimeSpan.FromSeconds(5);
        var correlation = Guid.NewGuid().ToString("N");
        var gate = CompensationTestModule.RegisterGate(correlation);

        var builder = JobWorkflow
            .Named("comp-undo-timeout")
            .Start(new CompStepArgs(correlation, "s1", "ok"), _NoRetries);
        builder
            .Root.Named("s1")
            .CompensateWith(
                new CompUndoArgs(correlation, "hang-undo"),
                new JobCompensationOptions { Retries = 0, AttemptTimeout = attemptTimeout }
            )
            .Then(new CompStepArgs(correlation, "s2", "fail"), _NoRetries);

        var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
        await gate.Entered.Task.WaitAsync(_WaitBudget, ct);
        try
        {
            // Verify the undo's stored lease expiry was capped at AttemptStartedAt + AttemptTimeout (well below 30s lease).
            var compItems = await store.GetWorkflowCompensationsAsync(wfId, false, 10, cancellationToken: ct);
            var undoId = compItems.Should().ContainSingle().Subject.UndoJobId!.Value;
            var undoRow = await store.GetTimeJobByIdAsync(undoId, ct);
            undoRow.Should().NotBeNull();
            if (undoRow!.AttemptStartedAt is { } startedAt && undoRow.Lease.ExpiresAt is { } undoExp)
            {
                (undoExp - startedAt).Should().BeLessThanOrEqualTo(attemptTimeout + TimeSpan.FromSeconds(1));
            }

            var failed = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.CompensationFailed, ct);
            failed.TotalFailedCompensationCount.Should().Be(1);
            failed.FailedCompensationJobIds.Should().ContainSingle();

            // Verify all three required dashboard workflow reads reflect the failed undo accurately.
            var listed = await store.GetWorkflowsAsync(
                JobWorkflowStatus.CompensationFailed,
                limit: 50,
                cancellationToken: ct
            );
            listed.Should().Contain(w => w.Id == wfId && w.FailedCompensationCount == 1);
            var count = await store.CountWorkflowsByStatusAsync(
                JobWorkflowStatus.CompensationFailed,
                cap: 100,
                cancellationToken: ct
            );
            count.Count.Should().BeGreaterThanOrEqualTo(1);
            var failedComps = await store.GetWorkflowCompensationsAsync(
                wfId,
                failedOnly: true,
                limit: 10,
                cancellationToken: ct
            );
            failedComps.Should().ContainSingle(c => c.UndoJobId == undoId);
        }
        finally
        {
            gate.Release.TrySetResult();
        }
    }

    public static async Task DispatchGraceAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        // Dispatch grace expires a workflow step whose function has no compatible host,
        // while a standalone job with an unknown function stays exempt.
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var standaloneId = Guid.NewGuid();
        var standalone = new TimeJobEntity
        {
            Id = standaloneId,
            Function = "tests.unregistered.standalone",
            ContractVersion = JobContract.InitialVersion,
            ScheduledAt = now,
            Status = JobStatus.Idle,
            CreatedAt = now,
            UpdatedAt = now,
        };
        await store.AddTimeJobsAsync([standalone], ct);

        // Workflow whose step targets an unregistered function (incompatible on this host).
        var wfId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        var root = new TimeJobEntity
        {
            Id = wfId,
            WorkflowId = wfId,
            Function = "tests.unregistered.workflow-step",
            ContractVersion = JobContract.InitialVersion,
            ScheduledAt = now,
            EligibleAt = now,
            Status = JobStatus.Idle,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var completion = new TimeJobEntity
        {
            Id = completionId,
            WorkflowId = wfId,
            Function = JobContract.WorkflowCompletionFunction,
            ScheduledAt = now,
            Status = JobStatus.Idle,
            OnNodeDeath = NodeDeathPolicy.Retry,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var instance = new JobWorkflowInstanceEntity
        {
            Id = wfId,
            Name = "dispatch-grace-unregistered",
            RootFunction = root.Function,
            Status = JobWorkflowStatus.Running,
            CreatedAt = now,
            ChangedAt = now,
        };
        await store.AddWorkflowAsync(instance, root, completion, [], deadlineDuration: null, seeder: null, ct);

        var failed = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);
        failed.EndReason.Should().Be(JobWorkflowEndReason.Failure);

        // Standalone job is never failed by workflow dispatch grace (it may be momentarily claimed & released by the live worker).
        var standaloneRow = await store.GetTimeJobByIdAsync(standaloneId, ct);
        standaloneRow.Should().NotBeNull();
        standaloneRow!.Status.Should().NotBe(JobStatus.Failed);
        standaloneRow.FailureFingerprint.Should().BeNull();
    }

    // -------------------------------------------------------------------------
    // 6. Operator repair: Resume, Skip (partial + final), Resolve, stale
    //    revision, wrong state, wrong tenant, concurrent operators
    // -------------------------------------------------------------------------

    public static async Task OperatorRepairResumeSkipResolveConcurrencyAndTenancyAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var currentTenant = services.GetService<ICurrentTenant>();

        // 6a. Resume: stale revision refused, two concurrent operators race (only one accepted), retry succeeds -> Compensated.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = CompensationTestModule.RegisterRun(correlation);
            probe.FailUndoOnce.Add("u-flaky");

            var builder = JobWorkflow
                .Named("comp-repair-resume")
                .Start(new CompStepArgs(correlation, "s1", "ok"), _NoRetries);
            builder
                .Root.Named("s1")
                .CompensateWith(new CompUndoArgs(correlation, "u-flaky"), new JobCompensationOptions { Retries = 0 })
                .Then(new CompStepArgs(correlation, "s2", "fail"), _NoRetries);

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var halted = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.CompensationFailed, ct);

            // Stale revision rejected.
            (
                await scheduler.ResumeCompensationAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = halted.Revision - 1,
                        Actor = "op-a",
                        Reason = "stale",
                    },
                    ct
                )
            )
                .Should()
                .BeFalse();

            // Two concurrent operators racing on the exact same revision: exactly one wins.
            var race = await Task.WhenAll(
                scheduler.ResumeCompensationAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = halted.Revision,
                        Actor = "op-1",
                        Reason = "race-1",
                    },
                    ct
                ),
                scheduler.ResumeCompensationAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = halted.Revision,
                        Actor = "op-2",
                        Reason = "race-2",
                    },
                    ct
                )
            );
            race.Count(static accepted => accepted).Should().Be(1);

            var done = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Compensated, ct);
            done.AvailableActions.Should().Be(JobWorkflowActions.None);

            // Wrong state: repair on Compensated returns false.
            (
                await scheduler.ResolveWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = done.Revision,
                        Actor = "op-x",
                        Reason = "too late",
                    },
                    ct
                )
            )
                .Should()
                .BeFalse();
        }

        // 6b. Partial Skip then final Skip resumes earlier round -> Compensated with waiver history.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = CompensationTestModule.RegisterRun(correlation);
            probe.AlwaysFailUndo.Add("u-b1");
            probe.AlwaysFailUndo.Add("u-b2");

            var builder = JobWorkflow
                .Named("comp-repair-skip")
                .Start(new CompStepArgs(correlation, "root", "ok"), _NoRetries);
            builder
                .Root.Named("root")
                .CompensateWith(new CompUndoArgs(correlation, "u-root"), new JobCompensationOptions { Retries = 0 })
                .FanOut(branches =>
                {
                    branches.Add(new CompStepArgs(correlation, "b1", "ok"), _NoRetries, b =>
                        b.CompensateWith(
                            new CompUndoArgs(correlation, "u-b1"),
                            new JobCompensationOptions { Retries = 0 }
                        )
                    );
                    branches.Add(new CompStepArgs(correlation, "b2", "ok"), _NoRetries, b =>
                        b.CompensateWith(
                            new CompUndoArgs(correlation, "u-b2"),
                            new JobCompensationOptions { Retries = 0 }
                        )
                    );
                })
                .Join(new CompStepArgs(correlation, "join", "fail"), JoinPolicy.AllSucceeded, _NoRetries);

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var halted = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.CompensationFailed, ct);
            halted.TotalFailedCompensationCount.Should().Be(2);
            halted.FailedCompensationJobIds.Should().HaveCount(2);

            // Skip first failed undo -> stays CompensationFailed with 1 failed undo remaining.
            var firstUndo = halted.FailedCompensationJobIds[0];
            var secondUndo = halted.FailedCompensationJobIds[1];
            (
                await scheduler.SkipCompensationAsync(
                    wfId,
                    firstUndo,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = halted.Revision,
                        Actor = "ops-a",
                        Reason = "waive 1",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            var afterFirstSkip = await scheduler.GetWorkflowAsync(wfId, ct);
            afterFirstSkip!.Status.Should().Be(JobWorkflowStatus.CompensationFailed);
            afterFirstSkip.TotalFailedCompensationCount.Should().Be(1);
            afterFirstSkip
                .WaivedCompensations.Should()
                .ContainSingle(w => w.CompensationJobId == firstUndo && w.Actor == "ops-a");

            // Skip second failed undo -> round 1 drains, round 2 (u-root) runs -> Compensated!
            (
                await scheduler.SkipCompensationAsync(
                    wfId,
                    secondUndo,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = afterFirstSkip.Revision,
                        Actor = "ops-b",
                        Reason = "waive 2",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            var done = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Compensated, ct);
            done.WaivedCompensations.Should().HaveCount(2);
            probe.Undos.Should().Contain("u-root");
        }

        // 6c. ResolveWorkflowAsync + tenant isolation check.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = CompensationTestModule.RegisterRun(correlation);
            probe.AlwaysFailUndo.Add("u-resolve");

            Guid wfId;
            using (currentTenant?.Change("tenant-alpha"))
            {
                var builder = JobWorkflow
                    .Named("comp-repair-resolve")
                    .Start(new CompStepArgs(correlation, "s1", "ok"), _NoRetries);
                builder
                    .Root.Named("s1")
                    .CompensateWith(
                        new CompUndoArgs(correlation, "u-resolve"),
                        new JobCompensationOptions { Retries = 0 }
                    )
                    .Then(new CompStepArgs(correlation, "s2", "fail"), _NoRetries);

                wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            }

            JobWorkflowRun halted;
            using (currentTenant?.Change("tenant-alpha"))
            {
                halted = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.CompensationFailed, ct);
            }

            // Cross-tenant operator repair is refused when tenancy is active.
            if (currentTenant is not null)
            {
                using (currentTenant.Change("tenant-beta"))
                {
                    (
                        await scheduler.ResolveWorkflowAsync(
                            wfId,
                            new JobWorkflowRepair
                            {
                                ExpectedRevision = halted.Revision,
                                Actor = "beta-op",
                                Reason = "wrong tenant",
                            },
                            ct
                        )
                    )
                        .Should()
                        .BeFalse();
                }
            }

            using (currentTenant?.Change("tenant-alpha"))
            {
                (
                    await scheduler.ResolveWorkflowAsync(
                        wfId,
                        new JobWorkflowRepair
                        {
                            ExpectedRevision = halted.Revision,
                            Actor = "alpha-op",
                            Reason = "accepted risk",
                        },
                        ct
                    )
                )
                    .Should()
                    .BeTrue();

                var resolved = await scheduler.GetWorkflowAsync(wfId, ct);
                resolved!.Status.Should().Be(JobWorkflowStatus.Resolved);
                resolved.CompletedAt.Should().NotBeNull();
                resolved.PurgeAfter.Should().NotBeNull();

                var events = await scheduler.GetWorkflowEventsAsync(wfId, null, 50, ct);
                events!.Should().Contain(e => e.Kind == JobWorkflowEventKind.WorkflowResolved && e.Actor == "alpha-op");
            }
        }
    }

    // -------------------------------------------------------------------------
    // 7. Replayed registration (match vs conflict) & stale attempt fencing
    // -------------------------------------------------------------------------

    public static async Task DynamicRegistrationReplayConflictAndStaleAttemptFencingAsync(
        IServiceProvider services,
        CancellationToken ct
    )
    {
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var correlation = Guid.NewGuid().ToString("N");

        var builder = JobWorkflow
            .Named("comp-replay-fencing")
            .Start(new CompStepArgs(correlation, "s1", "ok"), _NoRetries);
        builder.Root.Named("s1");

        var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
        var step = (await store.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
        var staleLease = JobsLeaseTables.TimeJob(step.Id, step.Lease.Generation + 99);

        var req1 = MakeRegistrationRequest(
            wfId,
            step,
            new CompUndoArgs(correlation, "u-a"),
            "charge-op",
            retries: 1,
            attemptTimeout: TimeSpan.FromMinutes(2)
        );
        var reqDifferentPayload = MakeRegistrationRequest(
            wfId,
            step,
            new CompUndoArgs(correlation, "u-b"),
            "charge-op",
            retries: 1,
            attemptTimeout: TimeSpan.FromMinutes(2)
        );

        // First registration succeeds.
        (await store.RegisterWorkflowCompensationAsync(req1, ct))
            .Outcome.Should()
            .Be(JobCompensationRegistrationOutcome.Registered);

        // Exact replay matches and returns Replayed.
        (await store.RegisterWorkflowCompensationAsync(req1, ct))
            .Outcome.Should()
            .Be(JobCompensationRegistrationOutcome.Replayed);

        // Same OperationKey with different payload -> Conflict.
        (await store.RegisterWorkflowCompensationAsync(reqDifferentPayload, ct))
            .Outcome.Should()
            .Be(JobCompensationRegistrationOutcome.Conflict);

        // Same OperationKey with different policy -> Conflict.
        (await store.RegisterWorkflowCompensationAsync(req1 with { Retries = 5 }, ct))
            .Outcome.Should()
            .Be(JobCompensationRegistrationOutcome.Conflict);

        // Stale attempt lease -> FenceLost.
        (
            await store.RegisterWorkflowCompensationAsync(
                req1 with
                {
                    ClaimGeneration = step.Lease.Generation + 99,
                    OperationKey = "stale-op",
                },
                ct
            )
        )
            .Outcome.Should()
            .Be(JobCompensationRegistrationOutcome.FenceLost);

        // Stale attempt arming -> FenceLost.
        (await store.ArmStaticCompensationAsync(staleLease, wfId, ct))
            .Should()
            .Be(JobCompensationArmOutcome.FenceLost);

        // Stale attempt terminal settlement -> 0 rows updated.
        var staleWrite = new JobExecutionState
        {
            JobId = step.Id,
            FunctionName = step.Function,
            ClaimOwner = step.Lease.Holder!,
            ClaimGeneration = step.Lease.Generation + 99,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, JobStatus.Succeeded);
        (await store.UpdateTimeJobAsync(staleWrite, ct)).Should().Be(0);
    }

    // -------------------------------------------------------------------------
    // 8. Undo immutability, deletion rules, and bounded workflow purge
    // -------------------------------------------------------------------------

    public static async Task UndoImmutabilityDeletionAndPurgeRulesAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var manager = services.GetRequiredService<ITimeJobManager<TimeJobEntity>>();
        var correlation = Guid.NewGuid().ToString("N");
        var probe = CompensationTestModule.RegisterRun(correlation);
        probe.AlwaysFailUndo.Add("u-fail-imm");

        var builder = JobWorkflow.Named("comp-imm-del").Start(new CompStepArgs(correlation, "s1", "ok"), _NoRetries);
        builder
            .Root.Named("s1")
            .CompensateWith(new CompUndoArgs(correlation, "u-fail-imm"), new JobCompensationOptions { Retries = 0 })
            .Then(new CompStepArgs(correlation, "s2", "fail"), _NoRetries);

        var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
        var halted = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.CompensationFailed, ct);
        var undoId = halted.FailedCompensationJobIds.Single();

        // Undo cannot be cancelled, requeued, or deleted individually.
        (await scheduler.CancelAsync(undoId, ct)).Should().BeFalse();
        (await manager.DeleteAsync(undoId, ct)).IsSucceeded.Should().BeFalse();
        (await store.RequeueTimeJobAsync(undoId, traceParent: null, cancellationToken: ct))
            .Should()
            .NotBe(JobRequeueOutcome.Requeued);

        // Deleting a workflow in CompensationFailed is refused.
        (await manager.DeleteAsync(wfId, ct)).IsSucceeded.Should().BeFalse();

        // Purge must NOT delete CompensationFailed workflows.
        _ = await store.PurgeExpiredWorkflowsAsync(50, ct);
        (await scheduler.GetWorkflowAsync(wfId, ct)).Should().NotBeNull();

        // Resolve workflow -> now final (Resolved), deletion succeeds and cascades to descriptors, undo jobs, and events.
        (
            await scheduler.ResolveWorkflowAsync(
                wfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = halted.Revision,
                    Actor = "ops",
                    Reason = "allow delete",
                },
                ct
            )
        )
            .Should()
            .BeTrue();

        (await manager.DeleteAsync(wfId, ct)).IsSucceeded.Should().BeTrue();
        (await scheduler.GetWorkflowAsync(wfId, ct)).Should().BeNull();
        (await store.GetTimeJobByIdAsync(undoId, ct)).Should().BeNull();
        (await store.GetWorkflowCompensationsAsync(wfId, false, 10, cancellationToken: ct)).Should().BeEmpty();
        (await scheduler.GetWorkflowEventsAsync(wfId, null, 10, ct)).Should().BeNull();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    public static JobCompensationRegistrationRequest MakeRegistrationRequest<TPayload>(
        Guid workflowId,
        TimeJobEntity step,
        TPayload payload,
        string operationKey,
        int retries = 0,
        TimeSpan? attemptTimeout = null,
        int maxPerStep = JobValueLimits.DefaultMaxCompensationsPerStep,
        int maxPerWorkflow = JobValueLimits.DefaultMaxCompensationsPerWorkflow
    )
        where TPayload : notnull
    {
        var compressed = JobsHelper.CreateJobRequest(payload, new JobsRequestSerializationOptions());
        var json = JsonSerializer.Serialize(payload);
        var utf8 = Encoding.UTF8.GetBytes(json);
        var digest = Convert.ToHexStringLower(SHA256.HashData(utf8));

        return new JobCompensationRegistrationRequest
        {
            WorkflowId = workflowId,
            StepId = step.Id,
            ClaimGeneration = step.Lease.Generation,
            ClaimOwner = step.Lease.Holder,
            Function = CompensationTestModule.UndoFunction,
            ContractVersion = JobContract.InitialVersion,
            HasExplicitOperationKey = true,
            OperationKey = operationKey,
            Request = compressed,
            RequestDigest = digest,
            RequestPayloadBytes = utf8.Length,
            Retries = retries,
            AttemptTimeoutTicks = (attemptTimeout ?? JobValueLimits.DefaultCompensationAttemptTimeout).Ticks,
            MaxCompensationsPerStep = maxPerStep,
            MaxCompensationsPerWorkflow = maxPerWorkflow,
            MaxWorkflowCompensationBytes = JobValueLimits.DefaultMaxWorkflowCompensationBytes,
        };
    }

    private static async Task<JobWorkflowRun> _WaitForStatusAsync(
        IJobScheduler scheduler,
        Guid workflowId,
        JobWorkflowStatus expected,
        CancellationToken ct
    )
    {
        var observed = await Eventually.UntilAsync(
            probeCt => scheduler.GetWorkflowAsync(workflowId, probeCt),
            run => run is not null && run.Status == expected,
            timeout: _WaitBudget,
            interval: TimeSpan.FromMilliseconds(25),
            cancellationToken: ct
        );

        observed.Should().NotBeNull();
        observed!.Status.Should().Be(expected);
        return observed;
    }

    private static async Task _WaitForSignalDeliveredAsync(
        IJobScheduler scheduler,
        JobSignalKey<string> key,
        string occurrence,
        string payload,
        CancellationToken ct
    )
    {
        var delivered = await Eventually.UntilAsync(
            probeCt => scheduler.SignalAsync(key, occurrence, payload, probeCt),
            outcome => outcome is JobSignalOutcome.Delivered or JobSignalOutcome.AlreadyDelivered,
            timeout: _WaitBudget,
            interval: TimeSpan.FromMilliseconds(25),
            cancellationToken: ct
        );
        delivered.Should().BeOneOf(JobSignalOutcome.Delivered, JobSignalOutcome.AlreadyDelivered);
    }

    private static async Task _WaitForWaitArmedAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid workflowId,
        string stepName,
        CancellationToken ct
    )
    {
        var armed = await Eventually.UntilAsync(
            async probeCt =>
            {
                var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, workflowId, probeCt);
                return steps.FirstOrDefault(s =>
                    string.Equals(s.StepName, stepName, StringComparison.Ordinal) && s.WaitArmedAt is not null
                );
            },
            row => row is not null,
            timeout: _WaitBudget,
            interval: TimeSpan.FromMilliseconds(25),
            cancellationToken: ct
        );
        armed.Should().NotBeNull();
    }

    private static async Task _SetStatusAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        TimeJobEntity claimed,
        JobStatus status,
        CancellationToken ct
    )
    {
        (await _WriteStatusAsync(store, claimed, status, ct)).Should().Be(1);
    }

    private static Task<int> _WriteStatusAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        TimeJobEntity claimed,
        JobStatus status,
        CancellationToken ct
    )
    {
        var state = new JobExecutionState
        {
            JobId = claimed.Id,
            FunctionName = claimed.Function,
            ClaimOwner = claimed.Lease.Holder!,
            ClaimGeneration = claimed.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, status);
        return store.UpdateTimeJobAsync(state, ct);
    }

    private static async Task _LapseAndReclaimToFailAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Func<Guid, CancellationToken, Task> lapseLeaseAsync,
        Guid jobId,
        CancellationToken ct
    )
    {
        await lapseLeaseAsync(jobId, ct);
        await store.ReclaimStalledTimeJobsAsync(ct);
        var settled = await store.GetTimeJobByIdAsync(jobId, ct);
        settled.Should().NotBeNull();
        settled!.Status.Should().Be(JobStatus.Failed);
    }

    private static async Task _RunCompletionStepAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid workflowId,
        CancellationToken ct
    )
    {
        _ = await _RunCompletionStepReturningTokenAsync(store, workflowId, ct);
    }

    private static async Task<FencedRow<Guid>> _RunCompletionStepReturningTokenAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid workflowId,
        CancellationToken ct
    )
    {
        const int attempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            (await store.ReleaseWorkflowCompletionAsync(workflowId, ct))
                .Should()
                .NotBeNull("releasing a ready workflow completion must stamp its due time");
            var peeked = await store.GetEarliestTimeJobsAsync(ct);
            var candidate = peeked.Jobs.SingleOrDefault(x =>
                x.WorkflowId == workflowId && JobContract.IsWorkflowCompletionFunction(x.Function)
            );
            if (candidate is null)
            {
                if (attempt == attempts)
                {
                    throw new InvalidOperationException(
                        $"Workflow {workflowId} completion row did not surface in GetEarliestTimeJobsAsync after {attempts} releases."
                    );
                }

                continue;
            }

            var claimed = (await store.QueueTimeJobsAsync([candidate], ct).ToArrayAsync(ct)).Single();
            var token = JobsLeaseTables.TimeJob(claimed.Id, claimed.Lease.Generation);
            await store.CompleteWorkflowAsync(token, workflowId, ct);
            return token;
        }
    }
}

public sealed record CompStepArgs(string Correlation, string StepLabel, string Action);

public sealed record CompUndoArgs(string Correlation, string UndoLabel);

public sealed class CompensationRunProbe
{
    private readonly ConcurrentQueue<string> _steps = new();
    private readonly ConcurrentQueue<string> _undos = new();
    private readonly ConcurrentQueue<string> _observedValues = new();

    public ConcurrentBag<string> FailUndoOnce { get; } = [];
    public ConcurrentBag<string> AlwaysFailUndo { get; } = [];
    private readonly ConcurrentDictionary<string, int> _failedOnce = new(StringComparer.Ordinal);

    public IReadOnlyList<string> Steps => [.. _steps];
    public IReadOnlyList<string> Undos => [.. _undos];
    public IReadOnlyList<string> ObservedValues => [.. _observedValues];

    public void RecordStep(string label) => _steps.Enqueue(label);

    public void RecordUndo(string label) => _undos.Enqueue(label);

    public void RecordObserved(string value) => _observedValues.Enqueue(value);

    public bool ShouldFailUndo(string label)
    {
        if (AlwaysFailUndo.Contains(label))
        {
            return true;
        }

        if (FailUndoOnce.Contains(label))
        {
            return _failedOnce.TryAdd(label, 1);
        }

        return false;
    }
}

public sealed class CompensationRunGate
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class CompensationTestModule : IJobsModule
{
    public const string StepFunction = "tests.comp.step";
    public const string UndoFunction = "tests.comp.undo";

    private static readonly ConcurrentDictionary<string, CompensationRunProbe> _Probes = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, CompensationRunGate> _Gates = new(StringComparer.Ordinal);

    public static CompensationRunProbe RegisterRun(string correlation)
    {
        var probe = new CompensationRunProbe();
        _Probes[correlation] = probe;
        return probe;
    }

    public static CompensationRunGate RegisterGate(string correlation)
    {
        var gate = new CompensationRunGate();
        _Gates[correlation] = gate;
        return gate;
    }

    public static void Register(JobsCatalogBuilder catalog)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [StepFunction] = new()
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    MaxConcurrency = 0,
                    JobType = typeof(CompStepJob),
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider.GetRequestAsync<CompStepArgs>(ctx, ct).ConfigureAwait(false)
                        )!;
                        _Probes.TryGetValue(args.Correlation, out var probe);
                        probe?.RecordStep(args.StepLabel);

                        switch (args.Action)
                        {
                            case "ok":
                                break;
                            case "fail":
                                ctx.Fail($"intentional failure in {args.StepLabel}");
                                break;
                            case "fail-retryable":
                                throw new InvalidOperationException($"retryable failure in {args.StepLabel}");
                            case "register-two":
                                await ctx.RegisterCompensationAsync(
                                        new CompUndoArgs(args.Correlation, "u3-dyn-1"),
                                        new JobCompensationOptions { OperationKey = "dyn-1", Retries = 0 },
                                        ct
                                    )
                                    .ConfigureAwait(false);
                                await ctx.RegisterCompensationAsync(
                                        new CompUndoArgs(args.Correlation, "u3-dyn-2"),
                                        new JobCompensationOptions { OperationKey = "dyn-2", Retries = 0 },
                                        ct
                                    )
                                    .ConfigureAwait(false);
                                break;
                            case "decide-paid":
                                ctx.Decide(JobsCompensationScenarios.TakePaidPath);
                                break;
                            case "set-root-result":
                                ctx.SetResult(JobsCompensationScenarios.RootValueKey, "root-val-1");
                                break;
                            case "set-branch-result":
                                ctx.SetResult(JobsCompensationScenarios.BranchValueKey, "branch-val-b1");
                                break;
                            case "wait-gate-coop":
                                if (_Gates.TryGetValue(args.Correlation, out var coopGate))
                                {
                                    coopGate.Entered.TrySetResult();
                                    await coopGate.Release.Task.WaitAsync(ct).ConfigureAwait(false);
                                }
                                break;
                            case "wait-gate-stubborn":
                                if (_Gates.TryGetValue(args.Correlation, out var stubGate))
                                {
                                    stubGate.Entered.TrySetResult();
                                    // Intentionally ignore ct so store cancellation grace enforces termination.
                                    await stubGate.Release.Task.ConfigureAwait(false);
                                }
                                break;
                        }
                    },
                },
                [UndoFunction] = new()
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    MaxConcurrency = 0,
                    JobType = typeof(CompUndoJob),
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider.GetRequestAsync<CompUndoArgs>(ctx, ct).ConfigureAwait(false)
                        )!;
                        _Probes.TryGetValue(args.Correlation, out var probe);

                        if (string.Equals(args.UndoLabel, "hang-undo", StringComparison.Ordinal))
                        {
                            if (_Gates.TryGetValue(args.Correlation, out var undoGate))
                            {
                                undoGate.Entered.TrySetResult();
                                // Intentionally ignore ct so store AttemptTimeout enforces lease loss/reclaim.
                                await undoGate.Release.Task.ConfigureAwait(false);
                            }

                            return;
                        }

                        if (string.Equals(args.UndoLabel, "u-branch-reads", StringComparison.Ordinal))
                        {
                            var rootVal = await ctx.GetStepResultAsync(JobsCompensationScenarios.RootValueKey, ct)
                                .ConfigureAwait(false);
                            if (rootVal.TryGetValue(out var rv))
                            {
                                probe?.RecordObserved($"root={rv}");
                            }

                            var sigVal = await ctx.GetSignalAsync(JobsCompensationScenarios.PaymentSignalKey, ct)
                                .ConfigureAwait(false);
                            if (sigVal.TryGetValue(out var sv))
                            {
                                probe?.RecordObserved($"signal={sv}");
                            }

                            var brVal = await ctx.GetStepResultAsync(JobsCompensationScenarios.BranchValueKey, ct)
                                .ConfigureAwait(false);
                            if (brVal.TryGetValue(out var bv))
                            {
                                probe?.RecordObserved($"branch={bv}");
                            }

                            try
                            {
                                await ctx.RegisterCompensationAsync(
                                        new CompUndoArgs(args.Correlation, "nested"),
                                        cancellationToken: ct
                                    )
                                    .ConfigureAwait(false);
                            }
                            catch (InvalidOperationException)
                            {
                                probe?.RecordObserved("register-refused");
                            }
                        }

                        if (string.Equals(args.UndoLabel, "u-write-refuse", StringComparison.Ordinal))
                        {
                            try
                            {
                                ctx.SetResult(JobsCompensationScenarios.RootValueKey, "forbidden");
                            }
                            catch (InvalidOperationException)
                            {
                                probe?.RecordObserved("set-result-refused");
                            }

                            try
                            {
                                ctx.Decide(JobsCompensationScenarios.TakePaidPath);
                            }
                            catch (InvalidOperationException)
                            {
                                probe?.RecordObserved("decide-refused");
                            }
                        }

                        probe?.RecordUndo(args.UndoLabel);

                        if (probe is not null && probe.ShouldFailUndo(args.UndoLabel))
                        {
                            throw new InvalidOperationException($"simulated undo failure for {args.UndoLabel}");
                        }
                    },
                },
            }
        );

        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [StepFunction] = new(StepFunction, typeof(CompStepArgs), string.Empty, JobPriority.Normal, 0),
                [UndoFunction] = new(UndoFunction, typeof(CompUndoArgs), string.Empty, JobPriority.Normal, 0),
            }
        );
    }

    public sealed class CompStepJob : IJob<CompStepArgs>
    {
        public ValueTask ExecuteAsync(JobContext<CompStepArgs> context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    public sealed class CompUndoJob : IJob<CompUndoArgs>
    {
        public ValueTask ExecuteAsync(JobContext<CompUndoArgs> context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
