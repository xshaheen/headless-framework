// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-store conformance suite for workflow deadlines (<see cref="JobWorkflowBuilder.Deadline(TimeSpan)"/> and
/// <see cref="JobWorkflowBuilder.Deadline(DateTimeOffset)"/>).
/// Runs identically on InMemory, PostgreSQL, SQL Server (RC), and SQL Server (RCSI).
/// </summary>
public static class JobsWorkflowDeadlineScenarios
{
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(30);
    private static readonly JobOptions _NoRetries = new() { Retries = 0 };

    // -------------------------------------------------------------------------
    // 1. Live scheduler scenarios: before root due, while running, while waiting
    //    for a signal, during retry backoff, stubborn step past grace, and Catch
    // -------------------------------------------------------------------------

    public static async Task DeadlineLifecycleScenariosAsync(
        IServiceProvider services,
        Func<Guid, DateTimeOffset, CancellationToken, Task> setWorkflowDeadlineAtAsync,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        // 1a. Deadline passes before a delayed root is due, with no armed undos -> Failed (Cause: Deadline).
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = CompensationTestModule.RegisterRun(correlation);
            var storeNow = await _GetStoreUtcNowAsync(store, ct);

            var builder = JobWorkflow
                .Named("dl-before-root-due")
                .Deadline(TimeSpan.FromMilliseconds(250))
                .Start(new CompStepArgs(correlation, "delayed-root", "ok"), storeNow.AddMinutes(30), _NoRetries);
            builder.Root.Named("delayed-root");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var initial = await scheduler.GetWorkflowAsync(wfId, ct);
            initial.Should().NotBeNull();
            initial!.DeadlineAt.Should().NotBeNull();

            var run = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);
            run.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
            run.DeadlineAt.Should().Be(initial.DeadlineAt);
            run.CompletedAt.Should().NotBeNull();
            probe.Steps.Should().BeEmpty();

            // CancelWorkflowAsync past the deadline returns false and changes nothing.
            (await scheduler.CancelWorkflowAsync(wfId, ct)).Should().BeFalse();

            var events = await scheduler.GetWorkflowEventsAsync(wfId, afterRevision: null, limit: 20, ct);
            events.Should().NotBeNull();
            events!
                .Select(static e => e.Kind)
                .Should()
                .ContainInOrder(JobWorkflowEventKind.Enqueued, JobWorkflowEventKind.Completed);
            events![^1].EndReason.Should().Be(JobWorkflowEndReason.Deadline);
        }

        // 1b. Deadline passes while a step runs cooperatively with an armed static undo -> Compensated (Cause: Deadline).
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = CompensationTestModule.RegisterRun(correlation);
            var gate = CompensationTestModule.RegisterGate(correlation);

            var builder = JobWorkflow
                .Named("dl-while-running")
                .Deadline(TimeSpan.FromMinutes(10))
                .Start(new CompStepArgs(correlation, "s1", "ok"), _NoRetries);
            builder
                .Root.Named("s1")
                .CompensateWith(new CompUndoArgs(correlation, "u1"), new JobCompensationOptions { Retries = 0 })
                .Then(new CompStepArgs(correlation, "s2", "wait-gate-coop"), _NoRetries)
                .Named("s2");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            await gate.Entered.Task.WaitAsync(_WaitBudget, ct);
            await _ExpireDeadlineNowAsync(store, setWorkflowDeadlineAtAsync, wfId, ct);

            var run = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Compensated, ct);
            run.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
            probe.Undos.Should().Equal("u1");

            var events = await scheduler.GetWorkflowEventsAsync(wfId, afterRevision: null, limit: 20, ct);
            events.Should().NotBeNull();
            events!
                .Should()
                .Contain(e =>
                    e.Kind == JobWorkflowEventKind.DeadlineExceeded && e.EndReason == JobWorkflowEndReason.Deadline
                );
            events![^1].Kind.Should().Be(JobWorkflowEventKind.Completed);
            events![^1].EndReason.Should().Be(JobWorkflowEndReason.Deadline);
        }

        // 1c. Deadline passes while a step waits for a signal with an armed undo -> wait cancelled, key closed, Compensated.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var occurrence = $"dl-wait-{correlation[..12]}";
            var probe = CompensationTestModule.RegisterRun(correlation);

            var builder = JobWorkflow
                .Named("dl-while-waiting")
                .Deadline(TimeSpan.FromMinutes(10))
                .Start(new CompStepArgs(correlation, "s1", "ok"), _NoRetries);
            builder
                .Root.Named("s1")
                .CompensateWith(new CompUndoArgs(correlation, "u1"), new JobCompensationOptions { Retries = 0 })
                .WaitFor(JobsCompensationScenarios.PaymentSignalKey, occurrence, TimeSpan.FromMinutes(10))
                .Named("await-pay")
                .Then(new CompStepArgs(correlation, "after-wait", "ok"), _NoRetries)
                .Named("after-wait");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var waitArmed = await Eventually.UntilAsync(
                async probeCt =>
                {
                    var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, probeCt);
                    return steps.Any(static s =>
                            string.Equals(s.StepName, "s1", StringComparison.Ordinal)
                            && JobsScenarioReads.Success.Contains(s.Status)
                        )
                        && steps.Any(static s =>
                            JobContract.IsWorkflowWaitFunction(s.Function)
                            && s.Status == JobStatus.Idle
                            && s.WaitArmedAt is not null
                        );
                },
                static ready => ready,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );
            waitArmed.Should().BeTrue();
            await _ExpireDeadlineNowAsync(store, setWorkflowDeadlineAtAsync, wfId, ct);

            var run = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Compensated, ct);
            run.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
            probe.Undos.Should().Equal("u1");
            probe.Steps.Should().NotContain("after-wait");

            var lateSignal = await scheduler.SignalAsync(
                JobsCompensationScenarios.PaymentSignalKey,
                occurrence,
                "late-payload",
                ct
            );
            lateSignal.Should().Be(JobSignalOutcome.Closed);
        }

        // 1d. Deadline passes during a step's retry backoff -> retry never runs again, armed undo runs -> Compensated.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = CompensationTestModule.RegisterRun(correlation);

            var builder = JobWorkflow
                .Named("dl-during-retry")
                .Deadline(TimeSpan.FromMinutes(10))
                .Start(new CompStepArgs(correlation, "s1", "ok"), _NoRetries);
            builder
                .Root.Named("s1")
                .CompensateWith(new CompUndoArgs(correlation, "u1"), new JobCompensationOptions { Retries = 0 })
                .Then(
                    new CompStepArgs(correlation, "s2-retry", "fail-retryable"),
                    new JobOptions
                    {
                        Retries = 3,
                        RetryDelays = [TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)],
                    }
                )
                .Named("s2-retry");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var inRetryBackoff = await Eventually.UntilAsync(
                async probeCt =>
                {
                    var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, probeCt);
                    return steps.Any(static s =>
                        string.Equals(s.StepName, "s2-retry", StringComparison.Ordinal)
                        && s.RetryCount >= 1
                        && (s.Status == JobStatus.InProgress || s.Status == JobStatus.Idle)
                    );
                },
                static ready => ready,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );
            inRetryBackoff.Should().BeTrue();
            await _ExpireDeadlineNowAsync(store, setWorkflowDeadlineAtAsync, wfId, ct);

            var run = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Compensated, ct);
            run.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
            probe.Steps.Count(static s => string.Equals(s, "s2-retry", StringComparison.Ordinal)).Should().Be(1);
            probe.Undos.Should().Equal("u1");
        }

        // 1e. Running step ignores cancellation past WorkflowCancellationGrace -> force-terminated -> Compensated.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = CompensationTestModule.RegisterRun(correlation);
            var gate = CompensationTestModule.RegisterGate(correlation);

            try
            {
                var builder = JobWorkflow
                    .Named("dl-stubborn-past-grace")
                    .Deadline(TimeSpan.FromMinutes(10))
                    .Start(new CompStepArgs(correlation, "s1", "ok"), _NoRetries);
                builder
                    .Root.Named("s1")
                    .CompensateWith(new CompUndoArgs(correlation, "u1"), new JobCompensationOptions { Retries = 0 })
                    .Then(new CompStepArgs(correlation, "s2-stubborn", "wait-gate-stubborn"), _NoRetries)
                    .Named("s2-stubborn");

                var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
                await gate.Entered.Task.WaitAsync(_WaitBudget, ct);
                await _ExpireDeadlineNowAsync(store, setWorkflowDeadlineAtAsync, wfId, ct);

                var run = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Compensated, ct);
                run.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
                probe.Undos.Should().Equal("u1");
            }
            finally
            {
                gate.Release.TrySetResult();
            }
        }

        // 1f. Failure handled by Catch before deadline succeeds cleanly; Catch stalling past deadline ends Failed (Deadline).
        {
            var handledCorr = Guid.NewGuid().ToString("N");
            var handledProbe = CompensationTestModule.RegisterRun(handledCorr);

            var handled = JobWorkflow
                .Named("dl-catch-handled-in-time")
                .Deadline(TimeSpan.FromMinutes(5))
                .Start(new CompStepArgs(handledCorr, "s1-fail", "fail"), _NoRetries);
            handled
                .Root.Named("s1-fail")
                .CompensateWith(new CompUndoArgs(handledCorr, "u1"), new JobCompensationOptions { Retries = 0 })
                .Catch(new CompStepArgs(handledCorr, "c1-recover", "ok"), _NoRetries)
                .Named("c1-recover");

            var handledId = await scheduler.EnqueueAsync(handled.Build(), ct);
            var handledRun = await _WaitForStatusAsync(scheduler, handledId, JobWorkflowStatus.Succeeded, ct);
            handledRun.EndReason.Should().BeNull();
            handledProbe.Undos.Should().BeEmpty();

            var expiredCatchCorr = Guid.NewGuid().ToString("N");
            var catchGate = CompensationTestModule.RegisterGate(expiredCatchCorr);
            var expiredCatch = JobWorkflow
                .Named("dl-catch-expires")
                .Deadline(TimeSpan.FromMinutes(10))
                .Start(new CompStepArgs(expiredCatchCorr, "s1-fail", "fail"), _NoRetries);
            expiredCatch
                .Root.Named("s1-fail")
                .Catch(new CompStepArgs(expiredCatchCorr, "c1-slow", "wait-gate-coop"), _NoRetries)
                .Named("c1-slow");

            var expiredCatchId = await scheduler.EnqueueAsync(expiredCatch.Build(), ct);
            await catchGate.Entered.Task.WaitAsync(_WaitBudget, ct);
            await _ExpireDeadlineNowAsync(store, setWorkflowDeadlineAtAsync, expiredCatchId, ct);

            var expiredCatchRun = await _WaitForStatusAsync(scheduler, expiredCatchId, JobWorkflowStatus.Failed, ct);
            expiredCatchRun.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Deterministic store-protocol scenarios (stopped host):
    //    completion backoff, cancel race, signal race, arming/registration race,
    //    finish-before-deadline vs finish-after-deadline, crash after cause,
    //    batch overflow, pre-execution renewal & SettleDeadlineExpiredMemberAsync
    // -------------------------------------------------------------------------

    public static async Task DeadlineStoreProtocolScenariosAsync(
        IServiceProvider services,
        Func<Guid, DateTimeOffset, CancellationToken, Task> setWorkflowDeadlineAtAsync,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        // 2a. Completion store-error backoff neither spins nor starves other expired workflows.
        {
            var corrA = Guid.NewGuid().ToString("N");
            var corrB = Guid.NewGuid().ToString("N");
            var now = await _GetStoreUtcNowAsync(store, ct);

            var wfA = JobWorkflow
                .Named("dl-backoff-a")
                .Deadline(TimeSpan.FromMilliseconds(100))
                .Start(new CompStepArgs(corrA, "s1", "ok"), now.AddMinutes(30), _NoRetries);
            var wfB = JobWorkflow
                .Named("dl-backoff-b")
                .Deadline(TimeSpan.FromMilliseconds(180))
                .Start(new CompStepArgs(corrB, "s1", "ok"), now.AddMinutes(30), _NoRetries);

            var idA = await scheduler.EnqueueAsync(wfA.Build(), ct);
            var idB = await scheduler.EnqueueAsync(wfB.Build(), ct);
            var runB = (await scheduler.GetWorkflowAsync(idB, ct))!;
            await _WaitForStoreClockPastAsync(store, runB.DeadlineAt!.Value, ct);

            // Claim only A (batch 1), then reschedule A's completion row into a 30s store-error backoff.
            var claimedA = (await store.ClaimExpiredWorkflowCompletionsAsync(1, ct).ToArrayAsync(ct)).Single();
            claimedA.WorkflowId.Should().Be(idA);
            var backoffNow = await _GetStoreUtcNowAsync(store, ct);
            var backoffState = new JobExecutionState
            {
                JobId = claimedA.Id,
                FunctionName = claimedA.Function,
                ClaimOwner = claimedA.Lease.Holder!,
                ClaimGeneration = claimedA.Lease.Generation,
                Type = JobType.TimeJob,
            }
                .SetProperty(x => x.Status, JobStatus.Idle)
                .SetProperty(x => x.RetryCount, 1)
                .SetProperty(x => x.ExecutionTime, backoffNow.AddSeconds(30).UtcDateTime);
            (await store.UpdateTimeJobAsync(backoffState, ct)).Should().Be(1);

            // Peek must still see B as due (A's backoff does not starve B), and claim must return B (skipping A).
            var peekWithB = await store.GetNextWorkflowDeadlineAsync(ct);
            peekWithB.HasDueExpired.Should().BeTrue();

            var claimedPeers = await store.ClaimExpiredWorkflowCompletionsAsync(10, ct).ToArrayAsync(ct);
            claimedPeers.Select(static j => j.WorkflowId).Should().Contain(idB).And.NotContain(idA);

            var compB = claimedPeers.Single(j => j.WorkflowId == idB);
            var doneB = await store.CompleteWorkflowAsync(
                JobsLeaseTables.TimeJob(compB.Id, compB.Lease.Generation),
                idB,
                ct
            );
            doneB.FinalStatus.Should().Be(JobWorkflowStatus.Failed);

            // Now only backed-off A remains: peek must NOT report HasDueExpired (no spin) and must return A's retry wake.
            var peekOnlyBackedOff = await store.GetNextWorkflowDeadlineAsync(ct);
            peekOnlyBackedOff.HasDueExpired.Should().BeFalse();
            peekOnlyBackedOff.NextWakeUtc.Should().NotBeNull();
            peekOnlyBackedOff.NextWakeUtc!.Value.Should().BeAfter(peekOnlyBackedOff.StoreUtcNow!.Value);

            // Clear A's backoff so later sub-scenarios have a clean deadline scan.
            await _ClearCompletionBackoffAndFinishAsync(store, idA, ct);
        }

        // 2b. Cancel before deadline wins over deadline; cancel after deadline returns false and changes nothing.
        {
            var corrBefore = Guid.NewGuid().ToString("N");
            var now = await _GetStoreUtcNowAsync(store, ct);
            var wfBefore = JobWorkflow
                .Named("dl-cancel-before")
                .Deadline(TimeSpan.FromMinutes(10))
                .Start(new CompStepArgs(corrBefore, "s1", "ok"), _NoRetries);
            var idBefore = await scheduler.EnqueueAsync(wfBefore.Build(), ct);

            // Claim s1 and move InProgress BEFORE cancelling so cancel leaves workflow Running with EndReason=Cancellation.
            var claimedBefore = await _ClaimWorkflowStepAsync(store, idBefore, ct);
            await _SetStatusAsync(store, claimedBefore, JobStatus.InProgress, ct);

            (await scheduler.CancelWorkflowAsync(idBefore, ct)).Should().BeTrue();
            var runBefore = (await scheduler.GetWorkflowAsync(idBefore, ct))!;
            runBefore.EndReason.Should().Be(JobWorkflowEndReason.Cancellation);

            await _ExpireDeadlineNowAsync(store, setWorkflowDeadlineAtAsync, idBefore, ct);
            await _SetStatusAsync(store, claimedBefore, JobStatus.Cancelled, ct);
            await _RunReadyCompletionAsync(store, idBefore, ct);

            var finalBefore = (await scheduler.GetWorkflowAsync(idBefore, ct))!;
            finalBefore.Status.Should().Be(JobWorkflowStatus.Cancelled);
            finalBefore.EndReason.Should().Be(JobWorkflowEndReason.Cancellation);

            // Cancel AFTER deadline (before adjudication) returns false and leaves EndReason unset until adjudication.
            var corrAfter = Guid.NewGuid().ToString("N");
            var wfAfter = JobWorkflow
                .Named("dl-cancel-after")
                .Deadline(TimeSpan.FromMilliseconds(120))
                .Start(new CompStepArgs(corrAfter, "s1", "ok"), now.AddMinutes(30), _NoRetries);
            var idAfter = await scheduler.EnqueueAsync(wfAfter.Build(), ct);
            var runAfter = (await scheduler.GetWorkflowAsync(idAfter, ct))!;
            await _WaitForStoreClockPastAsync(store, runAfter.DeadlineAt!.Value, ct);

            (await scheduler.CancelWorkflowAsync(idAfter, ct)).Should().BeFalse();
            (await scheduler.GetWorkflowAsync(idAfter, ct))!.EndReason.Should().BeNull();

            await _ClaimAndCompleteExpiredAsync(store, idAfter, ct);
            var finalAfter = (await scheduler.GetWorkflowAsync(idAfter, ct))!;
            finalAfter.Status.Should().Be(JobWorkflowStatus.Failed);
            finalAfter.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
        }

        // 2c. Deadline racing signal delivery on Reserved and Armed waits -> Closed.
        {
            var corrRes = Guid.NewGuid().ToString("N");
            var occRes = $"dl-res-{corrRes[..12]}";
            var now = await _GetStoreUtcNowAsync(store, ct);
            var wfRes = JobWorkflow
                .Named("dl-sig-reserved")
                .Deadline(TimeSpan.FromMilliseconds(120))
                .Start(new CompStepArgs(corrRes, "s1", "ok"), now.AddMinutes(30), _NoRetries);
            wfRes.Root.WaitFor(JobsCompensationScenarios.PaymentSignalKey, occRes, TimeSpan.FromMinutes(10));
            var idRes = await scheduler.EnqueueAsync(wfRes.Build(), ct);
            var runRes = (await scheduler.GetWorkflowAsync(idRes, ct))!;
            await _WaitForStoreClockPastAsync(store, runRes.DeadlineAt!.Value, ct);

            (await scheduler.SignalAsync(JobsCompensationScenarios.PaymentSignalKey, occRes, "late-reserved", ct))
                .Should()
                .Be(JobSignalOutcome.Closed);

            await _ClaimAndCompleteExpiredAsync(store, idRes, ct);
            (await scheduler.GetWorkflowAsync(idRes, ct))!.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
        }

        // 2d. Deadline racing ArmStaticCompensationAsync and RegisterWorkflowCompensationAsync -> DeadlineExpired.
        {
            var corrArm = Guid.NewGuid().ToString("N");
            var wfArm = JobWorkflow
                .Named("dl-arm-race")
                .Deadline(TimeSpan.FromMinutes(10))
                .Start(new CompStepArgs(corrArm, "s1", "ok"), _NoRetries);
            wfArm.Root.CompensateWith(new CompUndoArgs(corrArm, "u1"), new JobCompensationOptions { Retries = 0 });
            var idArm = await scheduler.EnqueueAsync(wfArm.Build(), ct);

            var claimedStep = await _ClaimWorkflowStepAsync(store, idArm, ct);
            await _SetStatusAsync(store, claimedStep, JobStatus.InProgress, ct);
            var expiredArmAt = await _ExpireDeadlineNowAsync(store, setWorkflowDeadlineAtAsync, idArm, ct);

            var token = JobsLeaseTables.TimeJob(claimedStep.Id, claimedStep.Lease.Generation);
            (await store.ArmStaticCompensationAsync(token, idArm, ct))
                .Should()
                .Be(JobCompensationArmOutcome.DeadlineExpired);

            var regReq = JobsCompensationScenarios.MakeRegistrationRequest(
                idArm,
                claimedStep,
                new CompUndoArgs(corrArm, "late-dyn"),
                "late-dyn"
            );
            (await store.RegisterWorkflowCompensationAsync(regReq, ct))
                .Outcome.Should()
                .Be(JobCompensationRegistrationOutcome.DeadlineExpired);

            // Even AFTER deadline drain records EndReason = Deadline and CancelRequested = true on the still-running
            // step, ArmStaticCompensationAsync and RegisterWorkflowCompensationAsync still report DeadlineExpired
            // rather than false lease loss.
            var armComp = (await store.ClaimExpiredWorkflowCompletionsAsync(10, ct).ToArrayAsync(ct)).Single(j =>
                j.WorkflowId == idArm
            );
            (
                await store.CompleteWorkflowAsync(
                    JobsLeaseTables.TimeJob(armComp.Id, armComp.Lease.Generation),
                    idArm,
                    ct
                )
            )
                .ReleasedWaiting.Should()
                .BeTrue();

            (await store.ArmStaticCompensationAsync(token, idArm, ct))
                .Should()
                .Be(JobCompensationArmOutcome.DeadlineExpired);
            (await store.RegisterWorkflowCompensationAsync(regReq, ct))
                .Outcome.Should()
                .Be(JobCompensationRegistrationOutcome.DeadlineExpired);

            // Open attempt #1 (matching JobsExecutionTaskHandler opening the attempt before ArmStaticCompensationAsync),
            // then settle via SettleDeadlineExpiredMemberAsync and verify the open attempt closes cleanly as Cancelled.
            var startedAt = expiredArmAt.AddMilliseconds(-50).UtcDateTime;
            (await store.OpenTimeJobAttemptAsync(token, claimedStep.Lease.Holder!, startedAt, ct)).Should().BeTrue();

            var armSettled = await store.SettleDeadlineExpiredMemberAsync(token, [], idArm, ct);
            armSettled.Should().Equal(claimedStep.Id);
            (await store.GetTimeJobByIdAsync(claimedStep.Id, ct))!.Status.Should().Be(JobStatus.Cancelled);

            var armAttempts = await store.GetTimeJobAttemptsAsync(claimedStep.Id, ct);
            armAttempts.Should().ContainSingle();
            armAttempts[0].Outcome.Should().Be(JobAttemptOutcome.Cancelled);
            armAttempts[0].EndedAt.Should().NotBeNull();

            await _RunReadyCompletionAsync(store, idArm, ct);
        }

        // 2e. Work finished before deadline stands even if completion runs after deadline;
        //     last step finishing at/after deadline yields Deadline.
        {
            // Subcase i: finished strictly before deadline.
            var corrEarly = Guid.NewGuid().ToString("N");
            var wfEarly = JobWorkflow
                .Named("dl-finished-before")
                .Deadline(TimeSpan.FromMinutes(10))
                .Start(new CompStepArgs(corrEarly, "s1", "ok"), _NoRetries);
            var idEarly = await scheduler.EnqueueAsync(wfEarly.Build(), ct);

            var claimedEarly = await _ClaimWorkflowStepAsync(store, idEarly, ct);
            await _SetStatusAsync(store, claimedEarly, JobStatus.InProgress, ct);
            await _SetStatusAsync(store, claimedEarly, JobStatus.Succeeded, ct);

            await _SetDeadlineStrictlyAfterStepExecutedAndWaitPastAsync(
                store,
                setWorkflowDeadlineAtAsync,
                idEarly,
                claimedEarly.Id,
                ct
            );

            await _ClaimAndCompleteExpiredAsync(store, idEarly, ct);
            var finalEarly = (await scheduler.GetWorkflowAsync(idEarly, ct))!;
            finalEarly.Status.Should().Be(JobWorkflowStatus.Succeeded);
            finalEarly.EndReason.Should().BeNull();

            // Subcase ii: step succeeds AFTER deadline -> completion adjudicates Deadline.
            var corrLate = Guid.NewGuid().ToString("N");
            var wfLate = JobWorkflow
                .Named("dl-finished-after")
                .Deadline(TimeSpan.FromMinutes(10))
                .Start(new CompStepArgs(corrLate, "s1", "ok"), _NoRetries);
            var idLate = await scheduler.EnqueueAsync(wfLate.Build(), ct);

            var claimedLate = await _ClaimWorkflowStepAsync(store, idLate, ct);
            await _SetStatusAsync(store, claimedLate, JobStatus.InProgress, ct);
            await _ExpireDeadlineNowAsync(store, setWorkflowDeadlineAtAsync, idLate, ct);

            await _SetStatusAsync(store, claimedLate, JobStatus.Succeeded, ct);
            await _ClaimAndCompleteExpiredAsync(store, idLate, ct);
            var finalLate = (await scheduler.GetWorkflowAsync(idLate, ct))!;
            finalLate.Status.Should().Be(JobWorkflowStatus.Failed);
            finalLate.EndReason.Should().Be(JobWorkflowEndReason.Deadline);

            // Subcase iii: root succeeds BEFORE deadline while an untaken Catch branch is still Idle (or pruned AFTER
            // deadline) -> completion prunes the dead branch and workflow stands as Succeeded with EndReason = null.
            var corrCatchIdle = Guid.NewGuid().ToString("N");
            var wfCatchIdle = JobWorkflow
                .Named("dl-untaken-catch-idle")
                .Deadline(TimeSpan.FromMinutes(10))
                .Start(new CompStepArgs(corrCatchIdle, "s1", "ok"), _NoRetries);
            wfCatchIdle.Root.Catch(new CompStepArgs(corrCatchIdle, "catch", "ok"), _NoRetries);
            var idCatchIdle = await scheduler.EnqueueAsync(wfCatchIdle.Build(), ct);

            var claimedCatchRoot = await _ClaimWorkflowStepAsync(store, idCatchIdle, ct);
            await _SetStatusAsync(store, claimedCatchRoot, JobStatus.InProgress, ct);
            await _SetStatusAsync(store, claimedCatchRoot, JobStatus.Succeeded, ct);

            await _SetDeadlineStrictlyAfterStepExecutedAndWaitPastAsync(
                store,
                setWorkflowDeadlineAtAsync,
                idCatchIdle,
                claimedCatchRoot.Id,
                ct
            );

            await _ClaimAndCompleteExpiredAsync(store, idCatchIdle, ct);
            var finalCatchIdle = (await scheduler.GetWorkflowAsync(idCatchIdle, ct))!;
            finalCatchIdle.Status.Should().Be(JobWorkflowStatus.Succeeded);
            finalCatchIdle.EndReason.Should().BeNull();

            // Subcase iv: untaken Catch branch skipped via parent reconcile AFTER deadline -> still Succeeded.
            var corrCatchPruned = Guid.NewGuid().ToString("N");
            var wfCatchPruned = JobWorkflow
                .Named("dl-untaken-catch-pruned")
                .Deadline(TimeSpan.FromMinutes(10))
                .Start(new CompStepArgs(corrCatchPruned, "s1", "ok"), _NoRetries);
            wfCatchPruned.Root.Catch(new CompStepArgs(corrCatchPruned, "catch", "ok"), _NoRetries);
            var idCatchPruned = await scheduler.EnqueueAsync(wfCatchPruned.Build(), ct);

            var claimedPrunedRoot = await _ClaimWorkflowStepAsync(store, idCatchPruned, ct);
            await _SetStatusAsync(store, claimedPrunedRoot, JobStatus.InProgress, ct);
            await _SetStatusAsync(store, claimedPrunedRoot, JobStatus.Succeeded, ct);

            await _SetDeadlineStrictlyAfterStepExecutedAndWaitPastAsync(
                store,
                setWorkflowDeadlineAtAsync,
                idCatchPruned,
                claimedPrunedRoot.Id,
                ct
            );

            // Reconcile runs AFTER deadline, stamping the dead Catch branch Skipped with ExecutedAt >= DeadlineAt.
            await store.ApplyParentTerminalRunConditionsAsync(claimedPrunedRoot.Id, ct);
            await _ClaimAndCompleteExpiredAsync(store, idCatchPruned, ct);
            var finalCatchPruned = (await scheduler.GetWorkflowAsync(idCatchPruned, ct))!;
            finalCatchPruned.Status.Should().Be(JobWorkflowStatus.Succeeded);
            finalCatchPruned.EndReason.Should().BeNull();
        }

        // 2f. Crash after recording DeadlineExceeded cause -> later completion finishes cleanly without duplicating cause.
        {
            var corrCrash = Guid.NewGuid().ToString("N");
            var wfCrash = JobWorkflow
                .Named("dl-crash-after-cause")
                .Deadline(TimeSpan.FromMinutes(10))
                .Start(new CompStepArgs(corrCrash, "s1", "ok"), _NoRetries);
            var idCrash = await scheduler.EnqueueAsync(wfCrash.Build(), ct);

            var stepCrash = await _ClaimWorkflowStepAsync(store, idCrash, ct);
            await _SetStatusAsync(store, stepCrash, JobStatus.InProgress, ct);
            await _ExpireDeadlineNowAsync(store, setWorkflowDeadlineAtAsync, idCrash, ct);

            // First completion pass records EndReason = Deadline, marks s1 CancelRequested, releases completion row.
            var comp1 = (await store.ClaimExpiredWorkflowCompletionsAsync(10, ct).ToArrayAsync(ct)).Single(j =>
                j.WorkflowId == idCrash
            );
            var res1 = await store.CompleteWorkflowAsync(
                JobsLeaseTables.TimeJob(comp1.Id, comp1.Lease.Generation),
                idCrash,
                ct
            );
            res1.ReleasedWaiting.Should().BeTrue();
            var midRun = (await scheduler.GetWorkflowAsync(idCrash, ct))!;
            midRun.Status.Should().Be(JobWorkflowStatus.Running);
            midRun.EndReason.Should().Be(JobWorkflowEndReason.Deadline);

            // Crash simulated: step later ends Cancelled and a fresh completion claim finishes the workflow.
            await _SetStatusAsync(store, stepCrash, JobStatus.Cancelled, ct);
            await _RunReadyCompletionAsync(store, idCrash, ct);

            var finalCrash = (await scheduler.GetWorkflowAsync(idCrash, ct))!;
            finalCrash.Status.Should().Be(JobWorkflowStatus.Failed);
            finalCrash.EndReason.Should().Be(JobWorkflowEndReason.Deadline);

            var events = await scheduler.GetWorkflowEventsAsync(idCrash, afterRevision: null, limit: 20, ct);
            events!.Count(static e => e.Kind == JobWorkflowEventKind.DeadlineExceeded).Should().Be(1);
            events![^1].Kind.Should().Be(JobWorkflowEventKind.Completed);
        }

        // 2g. More expired workflows than one pass allows (maxBatchSize = 2 across 5 expired workflows).
        {
            var now = await _GetStoreUtcNowAsync(store, ct);
            var ids = new List<Guid>(5);
            for (var i = 0; i < 5; i++)
            {
                var wf = JobWorkflow
                    .Named($"dl-batch-{i}")
                    .Deadline(TimeSpan.FromMilliseconds(80 + (i * 25)))
                    .Start(
                        new CompStepArgs(Guid.NewGuid().ToString("N"), $"s{i}", "ok"),
                        now.AddMinutes(30),
                        _NoRetries
                    );
                ids.Add(await scheduler.EnqueueAsync(wf.Build(), ct));
            }

            var lastRun = (await scheduler.GetWorkflowAsync(ids[^1], ct))!;
            await _WaitForStoreClockPastAsync(store, lastRun.DeadlineAt!.Value, ct);

            var pass1 = await store.ClaimExpiredWorkflowCompletionsAsync(maxBatchSize: 2, ct).ToArrayAsync(ct);
            pass1.Should().HaveCount(2);

            var pass2 = await store.ClaimExpiredWorkflowCompletionsAsync(maxBatchSize: 2, ct).ToArrayAsync(ct);
            pass2.Should().HaveCount(2);

            var pass3 = await store.ClaimExpiredWorkflowCompletionsAsync(maxBatchSize: 2, ct).ToArrayAsync(ct);
            pass3.Should().ContainSingle();

            var allClaimed = pass1.Concat(pass2).Concat(pass3).ToArray();
            allClaimed.Select(static c => c.WorkflowId!.Value).Should().Equal(ids);

            foreach (var comp in allClaimed)
            {
                var done = await store.CompleteWorkflowAsync(
                    JobsLeaseTables.TimeJob(comp.Id, comp.Lease.Generation),
                    comp.WorkflowId!.Value,
                    ct
                );
                done.FinalStatus.Should().Be(JobWorkflowStatus.Failed);
            }
        }

        // 2h. Pre-execution renewal surfaces DeadlineExpired, SettleDeadlineExpiredMemberAsync cancels root + untimed
        //     child, and all claim paths refuse expired forward members.
        {
            var corrPre = Guid.NewGuid().ToString("N");
            var wfPre = JobWorkflow
                .Named("dl-pre-exec-settle")
                .Deadline(TimeSpan.FromMinutes(10))
                .Start(new CompStepArgs(corrPre, "root", "ok"), _NoRetries);
            wfPre.Root.Then(new CompStepArgs(corrPre, "child", "ok"), _NoRetries);
            var idPre = await scheduler.EnqueueAsync(wfPre.Build(), ct);

            var claimedRoot = await _ClaimWorkflowStepAsync(store, idPre, ct);
            await _SetStatusAsync(store, claimedRoot, JobStatus.InProgress, ct);
            var child = claimedRoot.Children.Single();
            await _ExpireDeadlineNowAsync(store, setWorkflowDeadlineAtAsync, idPre, ct);

            var renewal = await store.RenewTimeJobLeaseAsync(
                JobsLeaseTables.TimeJob(claimedRoot.Id, claimedRoot.Lease.Generation),
                claimedRoot.Lease.Holder!,
                slideDescendants: false,
                ct
            );
            renewal.Renewed.Should().BeTrue();
            renewal.DeadlineExpired.Should().BeTrue();

            var settled = await store.SettleDeadlineExpiredMemberAsync(
                JobsLeaseTables.TimeJob(claimedRoot.Id, claimedRoot.Lease.Generation),
                [JobsLeaseTables.TimeJob(child.Id, child.Lease.Generation)],
                idPre,
                ct
            );
            settled.Should().BeEquivalentTo([claimedRoot.Id, child.Id]);
            (await store.GetTimeJobByIdAsync(claimedRoot.Id, ct))!.Status.Should().Be(JobStatus.Cancelled);
            (await store.GetTimeJobByIdAsync(child.Id, ct))!.Status.Should().Be(JobStatus.Cancelled);
            // Pre-execution settle never opened an attempt and must not fabricate a closed attempt row.
            (await store.GetTimeJobAttemptsAsync(claimedRoot.Id, ct)).Should().BeEmpty();
            (await store.GetTimeJobAttemptsAsync(child.Id, ct)).Should().BeEmpty();

            await _RunReadyCompletionAsync(store, idPre, ct);
            (await scheduler.GetWorkflowAsync(idPre, ct))!.EndReason.Should().Be(JobWorkflowEndReason.Deadline);

            // Expired idle forward member is refused by peek, direct claim, immediate acquire, and overdue fallback.
            var corrGate = Guid.NewGuid().ToString("N");
            var wfGate = JobWorkflow
                .Named("dl-claim-gate")
                .Deadline(TimeSpan.FromMilliseconds(120))
                .Start(new CompStepArgs(corrGate, "root", "ok"), _NoRetries);
            var idGate = await scheduler.EnqueueAsync(wfGate.Build(), ct);
            var runGate = (await scheduler.GetWorkflowAsync(idGate, ct))!;
            await _WaitForStoreClockPastAsync(store, runGate.DeadlineAt!.Value, ct);

            var peeked = await store.GetEarliestTimeJobsAsync(ct);
            peeked.Jobs.Should().NotContain(j => j.Id == idGate);

            var acquiredImmediate = await store.AcquireImmediateTimeJobsAsync([idGate], ct);
            acquiredImmediate.Should().BeEmpty();

            var fallbackClaimed = await store.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
            fallbackClaimed.Should().NotContain(j => j.Id == idGate);

            await _ClaimAndCompleteExpiredAsync(store, idGate, ct);
        }
    }

    private static async Task<DateTimeOffset> _ExpireDeadlineNowAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Func<Guid, DateTimeOffset, CancellationToken, Task> setWorkflowDeadlineAtAsync,
        Guid workflowId,
        CancellationToken ct
    )
    {
        var storeNow = await _GetStoreUtcNowAsync(store, ct);
        var expiredAt = storeNow.AddMilliseconds(-50);
        await setWorkflowDeadlineAtAsync(workflowId, expiredAt, ct);
        return expiredAt;
    }

    private static async Task _SetDeadlineStrictlyAfterStepExecutedAndWaitPastAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Func<Guid, DateTimeOffset, CancellationToken, Task> setWorkflowDeadlineAtAsync,
        Guid workflowId,
        Guid stepId,
        CancellationToken ct
    )
    {
        var step = (await store.GetTimeJobByIdAsync(stepId, ct))!;
        step.ExecutedAt.Should().NotBeNull();
        var deadlineAfterExec = step.ExecutedAt!.Value.AddMilliseconds(25);
        await setWorkflowDeadlineAtAsync(workflowId, deadlineAfterExec, ct);
        await _WaitForStoreClockPastAsync(store, deadlineAfterExec, ct);
    }

    private static async Task<DateTimeOffset> _GetStoreUtcNowAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CancellationToken ct
    )
    {
        var peek = await store.GetNextWorkflowDeadlineAsync(ct);
        return new DateTimeOffset(DateTime.SpecifyKind(peek.StoreUtcNow!.Value, DateTimeKind.Utc));
    }

    private static async Task _WaitForStoreClockPastAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        DateTimeOffset targetUtc,
        CancellationToken ct
    )
    {
        var passed = await Eventually.UntilAsync(
            async probeCt =>
            {
                var now = await _GetStoreUtcNowAsync(store, probeCt);
                return now >= targetUtc.AddMilliseconds(25);
            },
            static ok => ok,
            timeout: _WaitBudget,
            interval: TimeSpan.FromMilliseconds(20),
            cancellationToken: ct
        );
        passed.Should().BeTrue();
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

    private static async Task<TimeJobEntity> _ClaimWorkflowStepAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid workflowId,
        CancellationToken ct
    )
    {
        var peeked = await store.GetEarliestTimeJobsAsync(ct);
        var candidate = peeked.Jobs.Single(j => j.Id == workflowId);
        return (await store.QueueTimeJobsAsync([candidate], ct).ToArrayAsync(ct)).Single();
    }

    private static async Task _SetStatusAsync(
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
        if (ChainRunConditionRules.IsTerminal(status))
        {
            state.SetProperty(x => x.ExecutedAt, DateTimeOffset.UnixEpoch);
        }

        (await store.UpdateTimeJobAsync(state, ct)).Should().Be(1);
    }

    private static async Task _RunReadyCompletionAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid workflowId,
        CancellationToken ct
    )
    {
        await store.ReleaseWorkflowCompletionAsync(workflowId, ct);
        var peeked = await store.GetEarliestTimeJobsAsync(ct);
        var candidate = peeked.Jobs.Single(x =>
            x.WorkflowId == workflowId && JobContract.IsWorkflowCompletionFunction(x.Function)
        );
        var claimed = (await store.QueueTimeJobsAsync([candidate], ct).ToArrayAsync(ct)).Single();
        await store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(claimed.Id, claimed.Lease.Generation),
            workflowId,
            ct
        );
    }

    private static async Task _ClaimAndCompleteExpiredAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid workflowId,
        CancellationToken ct
    )
    {
        var claimed = await store.ClaimExpiredWorkflowCompletionsAsync(50, ct).ToArrayAsync(ct);
        var comp = claimed.Single(x => x.WorkflowId == workflowId);
        await store.CompleteWorkflowAsync(JobsLeaseTables.TimeJob(comp.Id, comp.Lease.Generation), workflowId, ct);
    }

    private static async Task _ClearCompletionBackoffAndFinishAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid workflowId,
        CancellationToken ct
    )
    {
        var now = await _GetStoreUtcNowAsync(store, ct);
        var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, workflowId, ct);
        foreach (var step in steps)
        {
            await store.RequestTimeJobCancellationAsync(step.Id, ct);
        }

        await store.ReleaseWorkflowCompletionAsync(workflowId, ct);
        var peeked = await store.GetEarliestTimeJobsAsync(ct);
        var comp = peeked.Jobs.FirstOrDefault(x =>
            x.WorkflowId == workflowId && JobContract.IsWorkflowCompletionFunction(x.Function)
        );
        if (comp is not null)
        {
            var claimed = (await store.QueueTimeJobsAsync([comp], ct).ToArrayAsync(ct)).Single();
            await store.CompleteWorkflowAsync(
                JobsLeaseTables.TimeJob(claimed.Id, claimed.Lease.Generation),
                workflowId,
                ct
            );
        }
        else
        {
            _ = now;
        }
    }

    /// <summary>
    /// Verifies deadline + retention interaction across in-memory and relational stores:
    /// a workflow past its deadline that is still <c>Running</c> or <c>Compensating</c> is never purged,
    /// while a workflow that ends <c>Failed</c> or <c>Compensated</c> due to its deadline stamps
    /// <c>PurgeAfter</c> and is deleted by <see cref="IJobPersistenceProvider{TTimeJob,TCronJob}.PurgeExpiredWorkflowsAsync"/>
    /// once retention elapses. Requires host retention configured to 1 second.
    /// </summary>
    public static async Task DeadlineRetentionScenariosAsync(
        IServiceProvider services,
        Func<Guid, DateTimeOffset, CancellationToken, Task> setWorkflowDeadlineAtAsync,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        // 1. Running past deadline -> never purged; after deadline Failed finalization -> PurgeAfter stamped & purged.
        {
            var now = await _GetStoreUtcNowAsync(store, ct);
            var wf = JobWorkflow
                .Named("dl-ret-failed")
                .Deadline(TimeSpan.FromMilliseconds(120))
                .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "root", "ok"), now.AddMinutes(30), _NoRetries);
            var wfId = await scheduler.EnqueueAsync(wf.Build(), ct);
            var running = (await scheduler.GetWorkflowAsync(wfId, ct))!;
            await _WaitForStoreClockPastAsync(store, running.DeadlineAt!.Value, ct);

            // Still Running past DeadlineAt: PurgeAfter must be null and purge sweep must keep it.
            var stillRunning = (await scheduler.GetWorkflowAsync(wfId, ct))!;
            stillRunning.Status.Should().Be(JobWorkflowStatus.Running);
            stillRunning.PurgeAfter.Should().BeNull();
            var earlyPurge = await store.PurgeExpiredWorkflowsAsync(50, ct);
            earlyPurge.PurgedWorkflowIds.Should().NotContain(wfId);
            (await scheduler.GetWorkflowAsync(wfId, ct)).Should().NotBeNull();

            // Finalize as Failed / Deadline -> PurgeAfter stamped -> deleted once retention passes.
            await _ClaimAndCompleteExpiredAsync(store, wfId, ct);
            var failed = (await scheduler.GetWorkflowAsync(wfId, ct))!;
            failed.Status.Should().Be(JobWorkflowStatus.Failed);
            failed.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
            failed.CompletedAt.Should().NotBeNull();
            failed.PurgeAfter.Should().NotBeNull();

            await _WaitForStoreClockPastAsync(store, failed.PurgeAfter!.Value, ct);
            var purged = await store.PurgeExpiredWorkflowsAsync(50, ct);
            purged.PurgedWorkflowIds.Should().Contain(wfId);
            (await scheduler.GetWorkflowAsync(wfId, ct)).Should().BeNull();
        }

        // 2. Compensating past deadline -> never purged; after Compensated finalization -> PurgeAfter stamped & purged.
        {
            var corr = Guid.NewGuid().ToString("N");
            var now = await _GetStoreUtcNowAsync(store, ct);
            var wf = JobWorkflow
                .Named("dl-ret-comp")
                .Deadline(TimeSpan.FromMinutes(10))
                .Start(new CompStepArgs(corr, "s1", "ok"), _NoRetries);
            wf.Root.CompensateWith(new CompUndoArgs(corr, "u1"), new JobCompensationOptions { Retries = 0 })
                .Then(new CompStepArgs(corr, "s2", "ok"), now.AddMinutes(30), _NoRetries);
            var wfId = await scheduler.EnqueueAsync(wf.Build(), ct);

            // Arm static compensation on step 1 and complete step 1 before the deadline.
            var s1 = await _ClaimWorkflowStepAsync(store, wfId, ct);
            await _SetStatusAsync(store, s1, JobStatus.InProgress, ct);
            var s1Token = JobsLeaseTables.TimeJob(s1.Id, s1.Lease.Generation);
            (await store.ArmStaticCompensationAsync(s1Token, wfId, ct)).Should().Be(JobCompensationArmOutcome.Armed);
            await _SetStatusAsync(store, s1, JobStatus.Succeeded, ct);

            // Expire the deadline and enter Compensating.
            await _ExpireDeadlineNowAsync(store, setWorkflowDeadlineAtAsync, wfId, ct);
            await _ClaimAndCompleteExpiredAsync(store, wfId, ct);

            var compensating = (await scheduler.GetWorkflowAsync(wfId, ct))!;
            compensating.Status.Should().Be(JobWorkflowStatus.Compensating);
            compensating.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
            compensating.PurgeAfter.Should().BeNull();

            // Even after waiting longer than the 1-second retention window, Compensating must never be purged.
            var compNow = await _GetStoreUtcNowAsync(store, ct);
            await _WaitForStoreClockPastAsync(store, compNow.AddSeconds(1.1), ct);
            var midPurge = await store.PurgeExpiredWorkflowsAsync(50, ct);
            midPurge.PurgedWorkflowIds.Should().NotContain(wfId);
            (await scheduler.GetWorkflowAsync(wfId, ct))!.Status.Should().Be(JobWorkflowStatus.Compensating);

            // Complete the undo job and finalize as Compensated / Deadline -> PurgeAfter stamped & purged.
            var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, ct);
            var undoRow = steps.Single(x => x.IsCompensationJob);
            var claimedUndo = (await store.QueueTimeJobsAsync([undoRow], ct).ToArrayAsync(ct)).Single();
            await _SetStatusAsync(store, claimedUndo, JobStatus.InProgress, ct);
            await _SetStatusAsync(store, claimedUndo, JobStatus.Succeeded, ct);
            await _RunReadyCompletionAsync(store, wfId, ct);

            var compensated = (await scheduler.GetWorkflowAsync(wfId, ct))!;
            compensated.Status.Should().Be(JobWorkflowStatus.Compensated);
            compensated.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
            compensated.CompletedAt.Should().NotBeNull();
            compensated.PurgeAfter.Should().NotBeNull();

            await _WaitForStoreClockPastAsync(store, compensated.PurgeAfter!.Value, ct);
            var finalPurge = await store.PurgeExpiredWorkflowsAsync(50, ct);
            finalPurge.PurgedWorkflowIds.Should().Contain(wfId);
            (await scheduler.GetWorkflowAsync(wfId, ct)).Should().BeNull();
        }
    }
}
