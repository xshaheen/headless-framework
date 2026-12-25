// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-store conformance suite for forward workflow retry (<see cref="IJobScheduler.RetryWorkflowAsync"/>).
/// Runs identically on InMemory, PostgreSQL, SQL Server (RC), and SQL Server (RCSI).
/// Every timing-sensitive assertion puts the workflow into the target state first and then moves stored timestamps;
/// no test relies on a short wall-clock race window.
/// </summary>
public static class JobsWorkflowRetryScenarios
{
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(30);
    private static readonly JobOptions _NoRetries = new() { Retries = 0 };

    public static readonly JobStepKey<string> RootResultKey = new("tests.retry.root", "v1");
    public static readonly JobStepKey<string> MidResultKey = new("tests.retry.mid", "v1");
    public static readonly JobCheckpointKey<int> StepCheckpointKey = new("tests.retry.checkpoint", "v1");
    public static readonly JobSignalKey<string> RetrySignalKey = new("tests.retry.signal", "v1");
    public static readonly JobDecisionPath PathAlpha = new("alpha");
    public static readonly JobDecisionPath PathBeta = new("beta");

    // -------------------------------------------------------------------------
    // 1. Topology selection, upstream preservation, handled Catch, joins, deciders
    // -------------------------------------------------------------------------

    public static async Task TopologyScenariosAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        // 1a. Failed root -> retry succeeds, clears failure fields, preserves attempt history.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var ctrl = WorkflowRetryTestModule.Register(correlation);
            var rootAttempts = 0;
            ctrl.SetStepHandler("root", (ctx, _) =>
            {
                if (++rootAttempts == 1)
                {
                    ctx.Fail("root-first-fail");
                }

                return ValueTask.CompletedTask;
            });

            var builder = JobWorkflow
                .Named("retry-failed-root")
                .Start(new RetryStepArgs(correlation, "root"), _NoRetries);
            builder.Root.Named("root");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var failed = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);
            failed.EndReason.Should().Be(JobWorkflowEndReason.Failure);
            failed.AvailableActions.HasFlag(JobWorkflowActions.Retry).Should().BeTrue();
            failed.PurgeAfter.Should().NotBeNull();

            (
                await scheduler.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed.Revision,
                        Actor = "ops",
                        Reason = "retry root",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            var succeeded = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Succeeded, ct);
            succeeded.EndReason.Should().BeNull();
            succeeded.PurgeAfter.Should().NotBeNull();
            ctrl.Count("root").Should().Be(2);

            var rootRow = (await store.GetTimeJobByIdAsync(wfId, ct))!;
            rootRow.ExceptionMessage.Should().BeNull();
            rootRow.FailureFingerprint.Should().BeNull();
            var attempts = await store.GetTimeJobAttemptsAsync(wfId, ct);
            attempts.Should().HaveCountGreaterThanOrEqualTo(2, "attempt history from both runs must survive");

            var events = await scheduler.GetWorkflowEventsAsync(wfId, afterRevision: null, limit: 20, ct);
            events!
                .Select(static e => e.Kind)
                .Should()
                .ContainInOrder(
                    JobWorkflowEventKind.Enqueued,
                    JobWorkflowEventKind.Completed,
                    JobWorkflowEventKind.WorkflowRetried,
                    JobWorkflowEventKind.Completed
                );
        }

        // 1b. Failed middle step -> upstream root NOT rerun; root result, attempts, checkpoints survive;
        //     rerun middle step reads upstream result and its own checkpoint; root ChangedAt advances.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var ctrl = WorkflowRetryTestModule.Register(correlation);
            var midAttempts = 0;

            ctrl.SetStepHandler("root", async (ctx, innerCt) =>
            {
                ctx.SetResult(RootResultKey, "upstream-payload-42");
                await ctx.SaveCheckpointAsync(StepCheckpointKey, 100, innerCt).ConfigureAwait(false);
            });
            ctrl.SetStepHandler("mid", async (ctx, innerCt) =>
            {
                var up = await ctx.GetStepResultAsync(RootResultKey, innerCt).ConfigureAwait(false);
                if (up.TryGetValue(out var v))
                {
                    ctrl.RecordObserved($"mid-up={v}");
                }

                var cp = await ctx.GetCheckpointAsync(StepCheckpointKey, innerCt).ConfigureAwait(false);
                if (cp.TryGetValue(out var existing))
                {
                    ctrl.RecordObserved($"mid-cp={existing}");
                }

                if (++midAttempts == 1)
                {
                    await ctx.SaveCheckpointAsync(StepCheckpointKey, 77, innerCt).ConfigureAwait(false);
                    ctx.Fail("mid-transient");
                    return;
                }

                ctx.SetResult(MidResultKey, "mid-done");
            });
            ctrl.SetStepHandler("leaf", async (ctx, innerCt) =>
            {
                var m = await ctx.GetStepResultAsync(MidResultKey, innerCt).ConfigureAwait(false);
                if (m.TryGetValue(out var v))
                {
                    ctrl.RecordObserved($"leaf-mid={v}");
                }
            });

            var builder = JobWorkflow
                .Named("retry-middle-step")
                .Start(new RetryStepArgs(correlation, "root"), _NoRetries);
            builder
                .Root.Named(RootResultKey)
                .Named("root")
                .Then(new RetryStepArgs(correlation, "mid"), _NoRetries)
                .Named(MidResultKey)
                .Named("mid")
                .Then(new RetryStepArgs(correlation, "leaf"), _NoRetries)
                .Named("leaf");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var failed = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);

            var rootBefore = (await store.GetTimeJobByIdAsync(wfId, ct))!;
            var rootAttemptsBefore = await store.GetTimeJobAttemptsAsync(wfId, ct);

            (
                await scheduler.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed.Revision,
                        Actor = "ops",
                        Reason = "retry mid",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Succeeded, ct);

            ctrl.Count("root").Should().Be(1, "succeeded root must never rerun");
            ctrl.Count("mid").Should().Be(2);
            ctrl.Count("leaf").Should().Be(1);
            ctrl.Observed.Should().Contain("mid-up=upstream-payload-42");
            ctrl.Observed.Should().Contain("mid-cp=77");
            ctrl.Observed.Should().Contain("leaf-mid=mid-done");

            var rootAfter = (await store.GetTimeJobByIdAsync(wfId, ct))!;
            rootAfter.ChangedAt.Should().BeAfter(rootBefore.ChangedAt);
            (await store.GetTimeJobAttemptsAsync(wfId, ct)).Should().HaveCount(rootAttemptsBefore.Count);
        }

        // 1c. Parallel failed branches (fan-out with AllSucceeded policy failure):
        //     only failed branches + policy-failed join + downstream reset; succeeded sibling branch stays untouched.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var ctrl = WorkflowRetryTestModule.Register(correlation);
            var b2Attempts = 0;
            var b3Attempts = 0;

            ctrl.SetStepHandler("b2", (ctx, _) =>
            {
                if (++b2Attempts == 1)
                {
                    ctx.Fail("b2-fail");
                }

                return ValueTask.CompletedTask;
            });
            ctrl.SetStepHandler("b3", (ctx, _) =>
            {
                if (++b3Attempts == 1)
                {
                    ctx.Fail("b3-fail");
                }

                return ValueTask.CompletedTask;
            });

            var builder = JobWorkflow
                .Named("retry-policy-join")
                .Start(new RetryStepArgs(correlation, "root"), _NoRetries);
            builder
                .Root.Named("root")
                .FanOut(branches =>
                {
                    branches.Add(new RetryStepArgs(correlation, "b1"), _NoRetries, b => b.Named("b1"));
                    branches.Add(new RetryStepArgs(correlation, "b2"), _NoRetries, b => b.Named("b2"));
                    branches.Add(new RetryStepArgs(correlation, "b3"), _NoRetries, b => b.Named("b3"));
                })
                .Join(new RetryStepArgs(correlation, "join"), JoinPolicy.AllSucceeded, _NoRetries)
                .Named("join")
                .Then(new RetryStepArgs(correlation, "after-join"), _NoRetries)
                .Named("after-join");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var failed = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);

            ctrl.Count("root").Should().Be(1);
            ctrl.Count("b1").Should().Be(1);
            ctrl.Count("b2").Should().Be(1);
            ctrl.Count("b3").Should().Be(1);
            ctrl.Count("join").Should().Be(0, "policy-failed join never invoked its handler");

            (
                await scheduler.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed.Revision,
                        Actor = "ops",
                        Reason = "retry branches",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Succeeded, ct);

            ctrl.Count("root").Should().Be(1);
            ctrl.Count("b1").Should().Be(1, "succeeded branch must not rerun");
            ctrl.Count("b2").Should().Be(2);
            ctrl.Count("b3").Should().Be(2);
            ctrl.Count("join").Should().Be(1);
            ctrl.Count("after-join").Should().Be(1);
        }

        // 1d. Handler-failed join: join's own handler failed after branches succeeded -> ONLY join + downstream rerun.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var ctrl = WorkflowRetryTestModule.Register(correlation);
            var joinAttempts = 0;

            ctrl.SetStepHandler("join", (ctx, _) =>
            {
                if (++joinAttempts == 1)
                {
                    ctx.Fail("join-handler-boom");
                }

                return ValueTask.CompletedTask;
            });

            var builder = JobWorkflow
                .Named("retry-handler-join")
                .Start(new RetryStepArgs(correlation, "root"), _NoRetries);
            builder
                .Root.Named("root")
                .FanOut(branches =>
                {
                    branches.Add(new RetryStepArgs(correlation, "b1"), _NoRetries, b => b.Named("b1"));
                    branches.Add(new RetryStepArgs(correlation, "b2"), _NoRetries, b => b.Named("b2"));
                })
                .Join(new RetryStepArgs(correlation, "join"), JoinPolicy.AllSucceeded, _NoRetries)
                .Named("join")
                .Then(new RetryStepArgs(correlation, "after-join"), _NoRetries)
                .Named("after-join");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var failed = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);

            (
                await scheduler.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed.Revision,
                        Actor = "ops",
                        Reason = "retry join",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Succeeded, ct);

            ctrl.Count("root").Should().Be(1);
            ctrl.Count("b1").Should().Be(1, "branches must stay untouched when join handler failed");
            ctrl.Count("b2").Should().Be(1);
            ctrl.Count("join").Should().Be(2);
            ctrl.Count("after-join").Should().Be(1);
        }

        // 1e. Failed step with failed Catch below it (frontier reduction) AND failure handled by successful Catch (excluded).
        {
            var correlation = Guid.NewGuid().ToString("N");
            var ctrl = WorkflowRetryTestModule.Register(correlation);
            var fragileAttempts = 0;

            ctrl.SetStepHandler("handled-fail", (ctx, _) =>
            {
                ctx.Fail("handled-by-catch");
                return ValueTask.CompletedTask;
            });
            ctrl.SetStepHandler("fragile", (ctx, _) =>
            {
                if (++fragileAttempts == 1)
                {
                    ctx.Fail("fragile-first-fail");
                }

                return ValueTask.CompletedTask;
            });
            ctrl.SetStepHandler("fragile-catch", (ctx, _) =>
            {
                ctx.Fail("catch-also-failed");
                return ValueTask.CompletedTask;
            });

            var builder = JobWorkflow
                .Named("retry-catch-frontier")
                .Start(new RetryStepArgs(correlation, "root"), _NoRetries);

            // Step 1: failed step handled by successful Catch -> must NOT be selected on retry.
            var handled = builder
                .Root.Named("root")
                .Then(new RetryStepArgs(correlation, "handled-fail"), _NoRetries)
                .Named("handled-fail");
            var handledCatch = handled
                .Catch(new RetryStepArgs(correlation, "handled-catch"), _NoRetries)
                .Named("handled-catch");

            // Step 2: failed step with failed Catch below it -> frontier reduces to fragile; on retry fragile succeeds and catch skips.
            var fragile = handledCatch.Then(new RetryStepArgs(correlation, "fragile"), _NoRetries).Named("fragile");
            fragile.Catch(new RetryStepArgs(correlation, "fragile-catch"), _NoRetries).Named("fragile-catch");
            fragile.Then(new RetryStepArgs(correlation, "after-fragile"), _NoRetries).Named("after-fragile");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var failed = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);

            ctrl.Count("handled-fail").Should().Be(1);
            ctrl.Count("handled-catch").Should().Be(1);
            ctrl.Count("fragile").Should().Be(1);
            ctrl.Count("fragile-catch").Should().Be(1);

            (
                await scheduler.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed.Revision,
                        Actor = "ops",
                        Reason = "retry fragile",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Succeeded, ct);

            ctrl.Count("handled-fail").Should().Be(1, "failure handled by successful Catch must not rerun");
            ctrl.Count("handled-catch").Should().Be(1);
            ctrl.Count("fragile").Should().Be(2);
            ctrl.Count("fragile-catch").Should().Be(1, "after fragile succeeds on retry, its Catch stays skipped");
            ctrl.Count("after-fragile").Should().Be(1);
        }

        // 1f. Failed decider -> decider + pruned decision paths reset so decider picks a path on retry.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var ctrl = WorkflowRetryTestModule.Register(correlation);
            var decideAttempts = 0;

            ctrl.SetStepHandler("decider", (ctx, _) =>
            {
                if (++decideAttempts == 1)
                {
                    ctx.Fail("risk-service-down");
                    return ValueTask.CompletedTask;
                }

                ctx.Decide(PathAlpha);
                return ValueTask.CompletedTask;
            });

            var builder = JobWorkflow
                .Named("retry-failed-decider")
                .Start(new RetryStepArgs(correlation, "decider"), _NoRetries);
            builder
                .Root.Named("decider")
                .Decide(paths =>
                {
                    paths
                        .Path(PathAlpha, p =>
                            p.Then(new RetryStepArgs(correlation, "alpha-step"), _NoRetries).Named("alpha-step")
                        )
                        .Path(PathBeta, p =>
                            p.Then(new RetryStepArgs(correlation, "beta-step"), _NoRetries).Named("beta-step")
                        );
                });

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var failed = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);

            (
                await scheduler.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed.Revision,
                        Actor = "ops",
                        Reason = "retry decider",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Succeeded, ct);

            ctrl.Count("decider").Should().Be(2);
            ctrl.Count("alpha-step").Should().Be(1);
            ctrl.Count("beta-step").Should().Be(0);
        }

        // 1g. Succeeded decider with failed step on chosen path -> decider & pruned path remain untouched.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var ctrl = WorkflowRetryTestModule.Register(correlation);
            var alphaAttempts = 0;

            ctrl.SetStepHandler("decider", (ctx, _) =>
            {
                ctx.Decide(PathAlpha);
                return ValueTask.CompletedTask;
            });
            ctrl.SetStepHandler("alpha-step", (ctx, _) =>
            {
                if (++alphaAttempts == 1)
                {
                    ctx.Fail("alpha-fail");
                }

                return ValueTask.CompletedTask;
            });

            var builder = JobWorkflow
                .Named("retry-chosen-decision-path")
                .Start(new RetryStepArgs(correlation, "decider"), _NoRetries);
            builder
                .Root.Named("decider")
                .Decide(paths =>
                {
                    paths
                        .Path(PathAlpha, p =>
                            p.Then(new RetryStepArgs(correlation, "alpha-step"), _NoRetries).Named("alpha-step")
                        )
                        .Path(PathBeta, p =>
                            p.Then(new RetryStepArgs(correlation, "beta-step"), _NoRetries).Named("beta-step")
                        );
                });

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var failed = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);

            var stepsBefore = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, ct);
            var betaBefore = stepsBefore.Single(static s =>
                string.Equals(s.StepName, "beta-step", StringComparison.Ordinal)
            );
            betaBefore.Status.Should().Be(JobStatus.Skipped);

            (
                await scheduler.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed.Revision,
                        Actor = "ops",
                        Reason = "retry alpha",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Succeeded, ct);

            ctrl.Count("decider").Should().Be(1, "succeeded decider must not rerun");
            ctrl.Count("alpha-step").Should().Be(2);
            ctrl.Count("beta-step").Should().Be(0);

            var deciderAfter = (await store.GetTimeJobByIdAsync(wfId, ct))!;
            deciderAfter.SelectedDecisionPath.Should().Be(PathAlpha.Name);

            var betaAfter = (await store.GetTimeJobByIdAsync(betaBefore.Id, ct))!;
            betaAfter.Status.Should().Be(JobStatus.Skipped);
            betaAfter.SkippedReason.Should().Be(betaBefore.SkippedReason);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Future authored execution time inside reset set & untouched wait re-init
    // -------------------------------------------------------------------------

    public static async Task TimingAndWaitScenariosAsync(
        IServiceProvider services,
        Func<Guid, DateTime, CancellationToken, Task> setStepExecutionTimeAsync,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        // 2a. Future authored time inside the reset set is preserved (not promoted to now), then runs when due.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var ctrl = WorkflowRetryTestModule.Register(correlation);
            var s1Attempts = 0;

            ctrl.SetStepHandler("s1", (ctx, _) =>
            {
                if (++s1Attempts == 1)
                {
                    ctx.Fail("s1-fail");
                }

                return ValueTask.CompletedTask;
            });

            var storeNow = await _GetStoreUtcNowAsync(store, ct);
            var futureDue = storeNow.AddHours(4);

            var builder = JobWorkflow
                .Named("retry-future-authored")
                .Start(new RetryStepArgs(correlation, "s1"), _NoRetries);
            builder
                .Root.Named("s1")
                .Then(new RetryStepArgs(correlation, "s2-future"), futureDue, _NoRetries)
                .Named("s2-future");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var failed = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);

            (
                await scheduler.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed.Revision,
                        Actor = "ops",
                        Reason = "retry s1",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            // Wait deterministically for s1 to succeed and s2-future to become released (Idle with EligibleAt != null).
            TimeJobEntity? s2Released = null;
            var released = await Eventually.UntilAsync(
                async probeCt =>
                {
                    var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, probeCt);
                    var s1 = steps.Single(static s => string.Equals(s.StepName, "s1", StringComparison.Ordinal));
                    var s2 = steps.Single(static s => string.Equals(s.StepName, "s2-future", StringComparison.Ordinal));
                    if (
                        JobsScenarioReads.Success.Contains(s1.Status)
                        && s2.Status == JobStatus.Idle
                        && s2.EligibleAt is not null
                    )
                    {
                        s2Released = s2;
                        return true;
                    }

                    return false;
                },
                static ok => ok,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );
            released.Should().BeTrue();
            s2Released!.AuthoredExecutionTime.Should().NotBeNull();
            s2Released.ExecutionTime.Should().BeAfter(storeNow.UtcDateTime.AddHours(3));
            ctrl.Count("s2-future").Should().Be(0, "future authored child must wait until its authored time");

            // Move s2's stored ExecutionTime into the past and wake the scheduler -> completes Succeeded.
            var nowAgain = await _GetStoreUtcNowAsync(store, ct);
            await setStepExecutionTimeAsync(s2Released.Id, nowAgain.UtcDateTime.AddSeconds(-5), ct);

            await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Succeeded, ct);
            ctrl.Count("s2-future").Should().Be(1);
        }

        // 2b. Untouched wait downstream of failed step is reinitialized, arms after retry, and receives its signal.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var occurrence = $"retry-wait-{correlation[..12]}";
            var ctrl = WorkflowRetryTestModule.Register(correlation);
            var s1Attempts = 0;

            ctrl.SetStepHandler("s1", (ctx, _) =>
            {
                if (++s1Attempts == 1)
                {
                    ctx.Fail("s1-fail-before-wait");
                }

                return ValueTask.CompletedTask;
            });
            ctrl.SetStepHandler("after-wait", async (ctx, innerCt) =>
            {
                var sig = await ctx.GetSignalAsync(RetrySignalKey, innerCt).ConfigureAwait(false);
                if (sig.TryGetValue(out var payload))
                {
                    ctrl.RecordObserved($"sig={payload}");
                }
            });

            var builder = JobWorkflow
                .Named("retry-untouched-wait")
                .Start(new RetryStepArgs(correlation, "s1"), _NoRetries);
            builder
                .Root.Named("s1")
                .WaitFor(RetrySignalKey, occurrence, TimeSpan.FromMinutes(30))
                .Named("await-sig")
                .Then(new RetryStepArgs(correlation, "after-wait"), _NoRetries)
                .Named("after-wait");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var failed = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);
            failed.AvailableActions.HasFlag(JobWorkflowActions.Retry).Should().BeTrue();

            (
                await scheduler.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed.Revision,
                        Actor = "ops",
                        Reason = "retry before wait",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            // Wait until s1 succeeded and the wait step armed.
            var armed = await Eventually.UntilAsync(
                async probeCt =>
                {
                    var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, probeCt);
                    return steps.Any(static s =>
                        JobContract.IsWorkflowWaitFunction(s.Function)
                        && s.Status == JobStatus.Idle
                        && s.WaitArmedAt is not null
                    );
                },
                static ok => ok,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );
            armed.Should().BeTrue();

            (await scheduler.SignalAsync(RetrySignalKey, occurrence, "paid-ok", ct))
                .Should()
                .Be(JobSignalOutcome.Delivered);

            await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Succeeded, ct);
            ctrl.Observed.Should().Contain("sig=paid-ok");
        }

        // 2c. Wait already armed and timed out (WaitArmedAt != null, signal key Closed) -> Retry refused with zero mutations.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var occurrence = $"retry-armed-wait-{correlation[..12]}";
            WorkflowRetryTestModule.Register(correlation);

            var builder = JobWorkflow
                .Named("retry-refuse-armed-wait")
                .Start(new RetryStepArgs(correlation, "s1"), _NoRetries);
            builder.Root.Named("s1").WaitFor(RetrySignalKey, occurrence, TimeSpan.FromMinutes(30)).Named("await-sig");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);

            TimeJobEntity? armedWait = null;
            var armed = await Eventually.UntilAsync(
                async probeCt =>
                {
                    var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, probeCt);
                    armedWait = steps.FirstOrDefault(static s =>
                        JobContract.IsWorkflowWaitFunction(s.Function)
                        && s.Status == JobStatus.Idle
                        && s.WaitArmedAt is not null
                    );
                    return armedWait is not null;
                },
                static ok => ok,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );
            armed.Should().BeTrue();

            var now = await _GetStoreUtcNowAsync(store, ct);
            await setStepExecutionTimeAsync(armedWait!.Id, now.UtcDateTime.AddSeconds(-5), ct);

            var failed = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);
            failed.EndReason.Should().Be(JobWorkflowEndReason.Failure);
            failed.AvailableActions.HasFlag(JobWorkflowActions.Retry).Should().BeFalse();

            var eventsBefore = (await scheduler.GetWorkflowEventsAsync(wfId, null, 20, ct))!;
            (
                await scheduler.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed.Revision,
                        Actor = "ops",
                        Reason = "should refuse armed wait",
                    },
                    ct
                )
            )
                .Should()
                .BeFalse();

            var after = (await scheduler.GetWorkflowAsync(wfId, ct))!;
            after.Status.Should().Be(JobWorkflowStatus.Failed);
            after.Revision.Should().Be(failed.Revision);
            (await scheduler.GetWorkflowEventsAsync(wfId, null, 20, ct))!.Should().HaveCount(eventsBefore.Count);
        }
    }

    // -------------------------------------------------------------------------
    // 3. Second failure + retry, retry -> cancel, retry -> deadline, retry -> compensation
    // -------------------------------------------------------------------------

    public static async Task PostRetryLifecycleScenariosAsync(
        IServiceProvider services,
        Func<Guid, DateTimeOffset, CancellationToken, Task> setWorkflowDeadlineAtAsync,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        // 3a. Second failure and second retry -> succeeds on third run.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var ctrl = WorkflowRetryTestModule.Register(correlation);
            var stepAttempts = 0;

            ctrl.SetStepHandler("s1", (ctx, _) =>
            {
                if (++stepAttempts <= 2)
                {
                    ctx.Fail($"fail-{stepAttempts}");
                }

                return ValueTask.CompletedTask;
            });

            var builder = JobWorkflow.Named("retry-twice").Start(new RetryStepArgs(correlation, "s1"), _NoRetries);
            builder.Root.Named("s1");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var failed1 = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);

            (
                await scheduler.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed1.Revision,
                        Actor = "ops",
                        Reason = "retry #1",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            // Wait for revision > failed1.Revision + 1 and Failed again.
            var failed2 = await Eventually.UntilAsync(
                probeCt => scheduler.GetWorkflowAsync(wfId, probeCt),
                r => r is not null && r.Status == JobWorkflowStatus.Failed && r.Revision > failed1.Revision + 1,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );
            failed2.Should().NotBeNull();
            failed2!.AvailableActions.HasFlag(JobWorkflowActions.Retry).Should().BeTrue();

            (
                await scheduler.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed2.Revision,
                        Actor = "ops",
                        Reason = "retry #2",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Succeeded, ct);
            ctrl.Count("s1").Should().Be(3);
        }

        // 3b. Retry followed by cancellation while rerun step is active -> Cancelled, subsequent retry refused.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var ctrl = WorkflowRetryTestModule.Register(correlation);
            var gate = ctrl.CreateGate();
            var attempts = 0;

            ctrl.SetStepHandler("s1", async (ctx, innerCt) =>
            {
                if (++attempts == 1)
                {
                    ctx.Fail("fail-before-cancel");
                    return;
                }

                gate.Entered.TrySetResult();
                await gate.Release.Task.WaitAsync(innerCt).ConfigureAwait(false);
            });

            var builder = JobWorkflow
                .Named("retry-then-cancel")
                .Start(new RetryStepArgs(correlation, "s1"), _NoRetries);
            builder.Root.Named("s1");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var failed = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);

            (
                await scheduler.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed.Revision,
                        Actor = "ops",
                        Reason = "retry then cancel",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            await gate.Entered.Task.WaitAsync(_WaitBudget, ct);
            (await scheduler.CancelWorkflowAsync(wfId, ct)).Should().BeTrue();

            var cancelled = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Cancelled, ct);
            cancelled.EndReason.Should().Be(JobWorkflowEndReason.Cancellation);
            cancelled.AvailableActions.HasFlag(JobWorkflowActions.Retry).Should().BeFalse();
        }

        // 3c. Retry followed by original deadline passing -> original DeadlineAt kept, indexed deadline scan wakes and fails with Deadline.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var ctrl = WorkflowRetryTestModule.Register(correlation);
            var gate = ctrl.CreateGate();
            var attempts = 0;

            ctrl.SetStepHandler("s1", async (ctx, innerCt) =>
            {
                if (++attempts == 1)
                {
                    ctx.Fail("fail-before-deadline");
                    return;
                }

                gate.Entered.TrySetResult();
                await gate.Release.Task.WaitAsync(innerCt).ConfigureAwait(false);
            });

            var builder = JobWorkflow
                .Named("retry-then-deadline")
                .Deadline(TimeSpan.FromMinutes(30))
                .Start(new RetryStepArgs(correlation, "s1"), _NoRetries);
            builder.Root.Named("s1");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var failed = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);
            var originalDeadline = failed.DeadlineAt!.Value;

            (
                await scheduler.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed.Revision,
                        Actor = "ops",
                        Reason = "retry before deadline",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            await gate.Entered.Task.WaitAsync(_WaitBudget, ct);
            var running = (await scheduler.GetWorkflowAsync(wfId, ct))!;
            running.DeadlineAt.Should().Be(originalDeadline, "retry must never extend the original deadline");

            // Expire the stored deadline deterministically without waiting 30 minutes.
            var storeNow = await _GetStoreUtcNowAsync(store, ct);
            await setWorkflowDeadlineAtAsync(wfId, storeNow.AddSeconds(-5), ct);

            var deadlineEnded = await Eventually.UntilAsync(
                probeCt => scheduler.GetWorkflowAsync(wfId, probeCt),
                r =>
                    r is not null
                    && r.Status == JobWorkflowStatus.Failed
                    && r.EndReason == JobWorkflowEndReason.Deadline,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );
            deadlineEnded.Should().NotBeNull();
            deadlineEnded!.AvailableActions.HasFlag(JobWorkflowActions.Retry).Should().BeFalse();
        }

        // 3d. Retry followed by a failure that now arms static & dynamic compensation -> rolls back to Compensated.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var ctrl = WorkflowRetryTestModule.Register(correlation);
            var s1Attempts = 0;

            ctrl.SetStepHandler("s1", async (ctx, innerCt) =>
            {
                if (++s1Attempts == 1)
                {
                    ctx.Fail("s1-fail-before-arming");
                    return;
                }

                await ctx.RegisterCompensationAsync(
                        new RetryUndoArgs(correlation, "u1-dynamic"),
                        new JobCompensationOptions { OperationKey = "dyn-1", Retries = 0 },
                        innerCt
                    )
                    .ConfigureAwait(false);
            });
            ctrl.SetStepHandler("s3", (ctx, _) =>
            {
                ctx.Fail("s3-fails-after-s1-and-s2-armed");
                return ValueTask.CompletedTask;
            });

            var builder = JobWorkflow
                .Named("retry-then-compensate")
                .Start(new RetryStepArgs(correlation, "s1"), _NoRetries);
            builder
                .Root.Named("s1")
                .Then(new RetryStepArgs(correlation, "s2"), _NoRetries)
                .Named("s2")
                .CompensateWith(new RetryUndoArgs(correlation, "u2-static"), new JobCompensationOptions { Retries = 0 })
                .Then(new RetryStepArgs(correlation, "s3"), _NoRetries)
                .Named("s3");

            var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
            var failed = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Failed, ct);
            ctrl.Undos.Should().BeEmpty();

            (
                await scheduler.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = failed.Revision,
                        Actor = "ops",
                        Reason = "retry s1",
                    },
                    ct
                )
            )
                .Should()
                .BeTrue();

            var compensated = await _WaitForStatusAsync(scheduler, wfId, JobWorkflowStatus.Compensated, ct);
            compensated.EndReason.Should().Be(JobWorkflowEndReason.Failure);
            ctrl.Undos.Should().Equal("u2-static", "u1-dynamic");
        }
    }

    // -------------------------------------------------------------------------
    // 4. Every refusal (stopped host): proves zero row, revision, or event changes
    // -------------------------------------------------------------------------

    public static async Task RefusalScenariosAsync(
        IServiceProvider services,
        Func<Guid, DateTimeOffset, CancellationToken, Task> setWorkflowDeadlineAtAsync,
        Func<Guid, JobWorkflowEndReason?, CancellationToken, Task> setWorkflowEndReasonAsync,
        CancellationToken ct
    )
    {
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var storeNow = await _GetStoreUtcNowAsync(store, ct);

        async Task AssertRefusedUnchangedAsync(
            Guid wfId,
            long? expectedRevisionOverride = null,
            string? callerTenantId = null,
            bool rejectCrossTenant = false,
            bool assertAvailableActionFalse = true
        )
        {
            var before = (await store.GetWorkflowAsync(wfId, ct))!;
            var eventsBefore = (await store.GetWorkflowEventsAsync(wfId, null, 50, null, false, ct))!;
            var stepsBefore = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, ct);

            if (assertAvailableActionFalse)
            {
                before.AvailableActions.HasFlag(JobWorkflowActions.Retry).Should().BeFalse();
            }

            var result = await store.RetryWorkflowAsync(
                wfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = expectedRevisionOverride ?? before.Revision,
                    Actor = "ops",
                    Reason = "should refuse",
                },
                callerTenantId,
                rejectCrossTenant,
                ct
            );
            result.Accepted.Should().BeFalse();

            var after = (await store.GetWorkflowAsync(wfId, ct))!;
            var eventsAfter = (await store.GetWorkflowEventsAsync(wfId, null, 50, null, false, ct))!;
            var stepsAfter = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, ct);

            after.Revision.Should().Be(before.Revision);
            after.Status.Should().Be(before.Status);
            after.EndReason.Should().Be(before.EndReason);
            after.PurgeAfter.Should().Be(before.PurgeAfter);
            eventsAfter.Should().HaveCount(eventsBefore.Count);
            stepsAfter
                .Select(static s => (s.Id, s.Status, s.SkippedReason))
                .Should()
                .BeEquivalentTo(stepsBefore.Select(static s => (s.Id, s.Status, s.SkippedReason)));
        }

        // 4a. Non-Failed statuses: Running, Succeeded, Cancelled, Compensating, Compensated, CompensationFailed, Resolved.
        foreach (
            var status in new[]
            {
                JobWorkflowStatus.Running,
                JobWorkflowStatus.Succeeded,
                JobWorkflowStatus.Cancelled,
                JobWorkflowStatus.Compensating,
                JobWorkflowStatus.Compensated,
                JobWorkflowStatus.CompensationFailed,
                JobWorkflowStatus.Resolved,
            }
        )
        {
            var wfId = await _SeedWorkflowAsync(store, storeNow, status, endReason: null, ct: ct);
            await AssertRefusedUnchangedAsync(wfId);
        }

        // 4b. Failed with EndReason = Deadline.
        {
            var wfId = await _SeedWorkflowAsync(
                store,
                storeNow,
                JobWorkflowStatus.Failed,
                JobWorkflowEndReason.Deadline,
                setWorkflowEndReasonAsync: setWorkflowEndReasonAsync,
                ct: ct
            );
            await AssertRefusedUnchangedAsync(wfId);
        }

        // 4c. Failed with EndReason = Failure, but DeadlineAt <= storeNow (expired deadline checked inside transition).
        {
            var wfId = await _SeedWorkflowAsync(
                store,
                storeNow,
                JobWorkflowStatus.Failed,
                JobWorkflowEndReason.Failure,
                deadlineAt: storeNow.AddMinutes(5),
                setWorkflowEndReasonAsync: setWorkflowEndReasonAsync,
                ct: ct
            );
            await setWorkflowDeadlineAtAsync(wfId, storeNow.AddSeconds(-5), ct);
            await AssertRefusedUnchangedAsync(wfId);
        }

        // 4d. Failed with rollback jobs present.
        {
            var wfId = await _SeedWorkflowAsync(
                store,
                storeNow,
                JobWorkflowStatus.Failed,
                JobWorkflowEndReason.Failure,
                includeUndoJob: true,
                setWorkflowEndReasonAsync: setWorkflowEndReasonAsync,
                ct: ct
            );
            await AssertRefusedUnchangedAsync(wfId);
        }

        // 4e. Empty reset set (Failed instance header, but all members Succeeded).
        {
            var wfId = await _SeedWorkflowAsync(
                store,
                storeNow,
                JobWorkflowStatus.Failed,
                JobWorkflowEndReason.Failure,
                rootStatus: JobStatus.Succeeded,
                setWorkflowEndReasonAsync: setWorkflowEndReasonAsync,
                ct: ct
            );
            await AssertRefusedUnchangedAsync(wfId);
        }

        // 4f. Reset set includes a Succeeded descendant (OnAny child succeeded under failed root).
        {
            var wfId = await _SeedWorkflowAsync(
                store,
                storeNow,
                JobWorkflowStatus.Failed,
                JobWorkflowEndReason.Failure,
                childRunCondition: RunCondition.OnAnyCompletedStatus,
                childStatus: JobStatus.Succeeded,
                setWorkflowEndReasonAsync: setWorkflowEndReasonAsync,
                ct: ct
            );
            await AssertRefusedUnchangedAsync(wfId);
        }

        // 4g. Reset set includes a Cancelled member (OnAny cancelled child under failed root).
        {
            var wfId = await _SeedWorkflowAsync(
                store,
                storeNow,
                JobWorkflowStatus.Failed,
                JobWorkflowEndReason.Failure,
                childRunCondition: RunCondition.OnAnyCompletedStatus,
                childStatus: JobStatus.Cancelled,
                setWorkflowEndReasonAsync: setWorkflowEndReasonAsync,
                ct: ct
            );
            await AssertRefusedUnchangedAsync(wfId);
        }

        // 4h. Reset set includes a non-run-condition skip (NodeDeathPolicy.Skip / WaitBranchNotTaken).
        {
            var wfId = await _SeedWorkflowAsync(
                store,
                storeNow,
                JobWorkflowStatus.Failed,
                JobWorkflowEndReason.Failure,
                childRunCondition: RunCondition.OnSuccess,
                childStatus: JobStatus.Skipped,
                childSkippedReason: "Node died (NodeDeathPolicy.Skip)",
                setWorkflowEndReasonAsync: setWorkflowEndReasonAsync,
                ct: ct
            );
            await AssertRefusedUnchangedAsync(wfId);
        }

        // 4i. Stale revision AND cross-tenant refusal on an otherwise eligible Failed workflow.
        {
            var wfId = await _SeedWorkflowAsync(
                store,
                storeNow,
                JobWorkflowStatus.Failed,
                JobWorkflowEndReason.Failure,
                tenantId: "tenant-alpha",
                setWorkflowEndReasonAsync: setWorkflowEndReasonAsync,
                ct: ct
            );
            await AssertRefusedUnchangedAsync(wfId, expectedRevisionOverride: 999, assertAvailableActionFalse: false);
            await AssertRefusedUnchangedAsync(
                wfId,
                callerTenantId: "tenant-beta",
                rejectCrossTenant: true,
                assertAvailableActionFalse: false
            );
        }
    }

    // -------------------------------------------------------------------------
    // 5. Concurrency, purge race, cancel race, generation fencing, crash atomicity
    // -------------------------------------------------------------------------

    public static async Task ConcurrencyAndAtomicityScenariosAsync(
        IServiceProvider services,
        Func<Guid, DateTimeOffset, CancellationToken, Task> setWorkflowPurgeAfterAsync,
        Func<Guid, JobWorkflowEndReason?, CancellationToken, Task> setWorkflowEndReasonAsync,
        Action<Func<int, Task>?> setBeforeCommitHook,
        CancellationToken ct
    )
    {
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var storeNow = await _GetStoreUtcNowAsync(store, ct);

        // 5a. Two operators retrying concurrently at the same ExpectedRevision -> exactly one wins.
        {
            var wfId = await _SeedWorkflowAsync(
                store,
                storeNow,
                JobWorkflowStatus.Failed,
                JobWorkflowEndReason.Failure,
                setWorkflowEndReasonAsync: setWorkflowEndReasonAsync,
                ct: ct
            );
            var rev = (await store.GetWorkflowAsync(wfId, ct))!.Revision;

            var t1 = store.RetryWorkflowAsync(
                wfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = rev,
                    Actor = "op-1",
                    Reason = "race 1",
                },
                null,
                false,
                ct
            );
            var t2 = store.RetryWorkflowAsync(
                wfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = rev,
                    Actor = "op-2",
                    Reason = "race 2",
                },
                null,
                false,
                ct
            );
            var results = await Task.WhenAll(t1, t2);

            results.Count(static r => r.Accepted).Should().Be(1);
            var after = (await store.GetWorkflowAsync(wfId, ct))!;
            after.Status.Should().Be(JobWorkflowStatus.Running);
            after.Revision.Should().Be(rev + 1);
            var events = (await store.GetWorkflowEventsAsync(wfId, null, 20, null, false, ct))!;
            events.Count(static e => e.Kind == JobWorkflowEventKind.WorkflowRetried).Should().Be(1);
        }

        // 5b. Retry racing PurgeExpiredWorkflowsAsync on an expired Failed workflow -> strictly mutually exclusive.
        //     Run several iterations so both orderings are exercised cleanly; never half-deleted or reopened-then-deleted.
        for (var i = 0; i < 6; i++)
        {
            var wfId = await _SeedWorkflowAsync(
                store,
                storeNow,
                JobWorkflowStatus.Failed,
                JobWorkflowEndReason.Failure,
                retentionSeconds: 3600,
                purgeAfter: storeNow.AddHours(-2),
                setWorkflowEndReasonAsync: setWorkflowEndReasonAsync,
                ct: ct
            );
            await setWorkflowPurgeAfterAsync(wfId, storeNow.AddHours(-2), ct);
            var rev = (await store.GetWorkflowAsync(wfId, ct))!.Revision;

            var retryTask = store.RetryWorkflowAsync(
                wfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = rev,
                    Actor = "ops",
                    Reason = "race purge",
                },
                null,
                false,
                ct
            );
            var purgeTask = store.PurgeExpiredWorkflowsAsync(maxBatchSize: 50, ct);

            await Task.WhenAll(retryTask, purgeTask);
            var retryRes = await retryTask;
            var purgeRes = await purgeTask;

            var purgedThis = purgeRes.PurgedWorkflowIds.Contains(wfId);
            (retryRes.Accepted ^ purgedThis)
                .Should()
                .BeTrue("exactly one of RetryWorkflowAsync or PurgeExpiredWorkflowsAsync must win");

            var after = await store.GetWorkflowAsync(wfId, ct);
            if (retryRes.Accepted)
            {
                after.Should().NotBeNull("a retried workflow must never be deleted by a racing purge");
                after!.Status.Should().Be(JobWorkflowStatus.Running);
                after.PurgeAfter.Should().BeNull();
                var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, ct);
                steps.Should().Contain(s => s.Id == wfId, "workflow member rows must survive when retry wins");

                // A subsequent purge pass must also keep the reopened workflow.
                var secondPurge = await store.PurgeExpiredWorkflowsAsync(maxBatchSize: 50, ct);
                secondPurge.PurgedWorkflowIds.Should().NotContain(wfId);
            }
            else
            {
                after.Should().BeNull("when purge wins, the workflow must be completely deleted");
                var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, ct);
                steps.Should().BeEmpty("no orphaned member rows may remain when purge wins");
            }
        }

        // 5c. Retry racing CancelWorkflowAsync -> strictly consistent final state.
        {
            var wfId = await _SeedWorkflowAsync(
                store,
                storeNow,
                JobWorkflowStatus.Failed,
                JobWorkflowEndReason.Failure,
                setWorkflowEndReasonAsync: setWorkflowEndReasonAsync,
                ct: ct
            );
            var rev = (await store.GetWorkflowAsync(wfId, ct))!.Revision;

            var retryTask = store.RetryWorkflowAsync(
                wfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = rev,
                    Actor = "ops",
                    Reason = "race cancel",
                },
                null,
                false,
                ct
            );
            var cancelTask = store.CancelWorkflowAsync(wfId, null, false, ct);
            await Task.WhenAll(retryTask, cancelTask);

            var retryRes = await retryTask;
            var cancelRes = await cancelTask;
            retryRes.Accepted.Should().BeTrue("Failed workflow ignores cancel before retry, so retry always succeeds");

            var after = (await store.GetWorkflowAsync(wfId, ct))!;
            if (cancelRes.Accepted)
            {
                after.EndReason.Should().Be(JobWorkflowEndReason.Cancellation);
                after.Revision.Should().BeGreaterThan(rev + 1);
            }
            else
            {
                after.Status.Should().Be(JobWorkflowStatus.Running);
                after.Revision.Should().Be(rev + 1);
            }
        }

        // 5d. Late completion write from old attempt is refused by its lease generation after retry.
        {
            var wfId = await _SeedWorkflowAsync(
                store,
                storeNow,
                JobWorkflowStatus.Failed,
                JobWorkflowEndReason.Failure,
                setWorkflowEndReasonAsync: setWorkflowEndReasonAsync,
                ct: ct
            );
            var rootBefore = (await store.GetTimeJobByIdAsync(wfId, ct))!;
            var oldGeneration = rootBefore.Lease.Generation;
            var oldHolder = rootBefore.Lease.Holder ?? "old-node";
            var rev = (await store.GetWorkflowAsync(wfId, ct))!.Revision;

            (
                await store.RetryWorkflowAsync(
                    wfId,
                    new JobWorkflowRepair
                    {
                        ExpectedRevision = rev,
                        Actor = "ops",
                        Reason = "fence check",
                    },
                    null,
                    false,
                    ct
                )
            )
                .Accepted.Should()
                .BeTrue();

            var rootAfterRetry = (await store.GetTimeJobByIdAsync(wfId, ct))!;
            rootAfterRetry.Status.Should().Be(JobStatus.Idle);
            rootAfterRetry.Lease.State.Should().Be(RowLeaseState.Revoked);
            rootAfterRetry.Lease.Holder.Should().BeNull();
            rootAfterRetry.Lease.Generation.Should().Be(oldGeneration);

            // Late completion write from old attempt using old generation & holder MUST be fenced (0 rows affected).
            var lateWrite = new JobExecutionState
            {
                JobId = wfId,
                FunctionName = rootBefore.Function,
                ClaimOwner = oldHolder,
                ClaimGeneration = oldGeneration,
                Type = JobType.TimeJob,
            }.SetProperty(static x => x.Status, JobStatus.Succeeded);

            (await store.UpdateTimeJobAsync(lateWrite, ct))
                .Should()
                .Be(0, "a late write from the pre-retry attempt must be refused because the lease is Revoked");

            // After a new claim acquires the reset row, generation advances strictly above oldGeneration.
            var reclaimed = (await store.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
            reclaimed.Lease.Generation.Should().BeGreaterThan(oldGeneration);
            (await store.UpdateTimeJobAsync(lateWrite, ct))
                .Should()
                .Be(0, "a late write with the old generation must still be fenced after reclaim");
        }

        // 5e. Crash/abort mid-reset rolls back completely (zero partial mutation), and subsequent retry succeeds.
        {
            var wfId = await _SeedWorkflowAsync(
                store,
                storeNow,
                JobWorkflowStatus.Failed,
                JobWorkflowEndReason.Failure,
                retentionSeconds: 3600,
                purgeAfter: storeNow.AddDays(7),
                setWorkflowEndReasonAsync: setWorkflowEndReasonAsync,
                ct: ct
            );
            var before = (await store.GetWorkflowAsync(wfId, ct))!;
            var eventsBefore = (await store.GetWorkflowEventsAsync(wfId, null, 20, null, false, ct))!;

            setBeforeCommitHook(_ => throw new InvalidOperationException("simulated mid-reset crash"));
            try
            {
                var act = () =>
                    store.RetryWorkflowAsync(
                        wfId,
                        new JobWorkflowRepair
                        {
                            ExpectedRevision = before.Revision,
                            Actor = "ops",
                            Reason = "crash",
                        },
                        null,
                        false,
                        ct
                    );
                await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("simulated mid-reset crash");
            }
            finally
            {
                setBeforeCommitHook(null);
            }

            // Prove nothing changed at all.
            var afterCrash = (await store.GetWorkflowAsync(wfId, ct))!;
            afterCrash.Status.Should().Be(JobWorkflowStatus.Failed);
            afterCrash.Revision.Should().Be(before.Revision);
            afterCrash.PurgeAfter.Should().Be(before.PurgeAfter);
            (await store.GetTimeJobByIdAsync(wfId, ct))!.Status.Should().Be(JobStatus.Failed);
            (await store.GetWorkflowEventsAsync(wfId, null, 20, null, false, ct))!
                .Should()
                .HaveCount(eventsBefore.Count);

            // Subsequent retry succeeds cleanly.
            var ok = await store.RetryWorkflowAsync(
                wfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = before.Revision,
                    Actor = "ops",
                    Reason = "retry after crash",
                },
                null,
                false,
                ct
            );
            ok.Accepted.Should().BeTrue();
            (await store.GetWorkflowAsync(wfId, ct))!.Status.Should().Be(JobWorkflowStatus.Running);
        }
    }

    /// <summary>
    /// Seeds a single terminal <c>Failed</c> (<c>EndReason = Failure</c>) workflow directly in the store for
    /// provider-specific SQL plan and deadlock-retry tests.
    /// </summary>
    public static async Task<Guid> SeedFailedWorkflowForRetryTestAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Func<Guid, JobWorkflowEndReason?, CancellationToken, Task> setWorkflowEndReasonAsync,
        bool includeWaitAndDescriptor,
        string? waitOccurrence,
        CancellationToken ct
    )
    {
        var now = await _GetStoreUtcNowAsync(store, ct);
        var wfId = Guid.NewGuid();
        var compId = Guid.NewGuid();
        var children = new List<TimeJobEntity>();
        var descriptors = new List<JobCompensationDescriptorEntity>();

        if (includeWaitAndDescriptor)
        {
            children.Add(
                new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    ParentId = wfId,
                    WorkflowId = wfId,
                    Function = JobContract.WorkflowWaitFunction,
                    RunCondition = RunCondition.OnSuccess,
                    SignalName = RetrySignalKey.Name,
                    SignalVersion = RetrySignalKey.Version,
                    SignalOccurrence = waitOccurrence ?? $"plan-{wfId:N}",
                    WaitTimeoutTicks = TimeSpan.FromMinutes(10).Ticks,
                    Status = JobStatus.Skipped,
                    SkippedReason = ChainRunConditionRules.RunConditionMismatchReason,
                    CreatedAt = now,
                    UpdatedAt = now,
                    ExecutedAt = now,
                }
            );
            descriptors.Add(
                new JobCompensationDescriptorEntity
                {
                    Id = Guid.NewGuid(),
                    WorkflowId = wfId,
                    StepId = wfId,
                    Ordinal = 1,
                    OperationKey = "static:1",
                    RequestDigest = new string('0', 64),
                    IsStatic = true,
                    IsArmed = false,
                    Function = WorkflowRetryTestModule.UndoFunction,
                    ContractVersion = JobContract.InitialVersion,
                    State = JobCompensationDescriptorState.Pending,
                    CreatedAt = now,
                }
            );
        }

        var root = new TimeJobEntity
        {
            Id = wfId,
            WorkflowId = wfId,
            Function = WorkflowRetryTestModule.StepFunction,
            Status = JobStatus.Failed,
            ExecutionTime = now.UtcDateTime,
            AuthoredExecutionTime = now.UtcDateTime,
            CreatedAt = now,
            UpdatedAt = now,
            ExecutedAt = now,
            Children = children,
        };
        var completion = new TimeJobEntity
        {
            Id = compId,
            WorkflowId = wfId,
            Function = JobContract.WorkflowCompletionFunction,
            Status = JobStatus.Succeeded,
            ExecutionTime = now.UtcDateTime,
            OnNodeDeath = NodeDeathPolicy.Retry,
            CreatedAt = now,
            UpdatedAt = now,
            ExecutedAt = now,
        };
        var instance = new JobWorkflowInstanceEntity
        {
            Id = wfId,
            Name = $"sql-retry-{wfId:N}",
            RootFunction = WorkflowRetryTestModule.StepFunction,
            Status = JobWorkflowStatus.Failed,
            EndReason = JobWorkflowEndReason.Failure,
            Revision = 2,
            CreatedAt = now,
            CompletedAt = now,
            ChangedAt = now.UtcDateTime,
        };

        await store.AddWorkflowAsync(instance, root, completion, descriptors, null, null, ct);
        await setWorkflowEndReasonAsync(wfId, JobWorkflowEndReason.Failure, ct);
        return wfId;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static async Task<Guid> _SeedWorkflowAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        DateTimeOffset now,
        JobWorkflowStatus status,
        JobWorkflowEndReason? endReason,
        DateTimeOffset? deadlineAt = null,
        int? retentionSeconds = null,
        DateTimeOffset? purgeAfter = null,
        string? tenantId = null,
        JobStatus rootStatus = JobStatus.Failed,
        RunCondition? childRunCondition = null,
        JobStatus? childStatus = null,
        string? childSkippedReason = null,
        bool childIsWait = false,
        DateTimeOffset? childWaitArmedAt = null,
        bool includeUndoJob = false,
        Func<Guid, JobWorkflowEndReason?, CancellationToken, Task>? setWorkflowEndReasonAsync = null,
        CancellationToken ct = default
    )
    {
        var wfId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        var children = new List<TimeJobEntity>();

        if (childStatus is { } cs)
        {
            children.Add(
                new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    ParentId = wfId,
                    WorkflowId = wfId,
                    TenantId = tenantId,
                    Function = childIsWait ? JobContract.WorkflowWaitFunction : WorkflowRetryTestModule.StepFunction,
                    RunCondition = childRunCondition ?? RunCondition.OnSuccess,
                    Status = cs,
                    SkippedReason = childSkippedReason,
                    WaitArmedAt = childWaitArmedAt,
                    CreatedAt = now,
                    UpdatedAt = now,
                    ExecutedAt = now,
                }
            );
        }

        if (includeUndoJob)
        {
            children.Add(
                new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    ParentId = wfId,
                    WorkflowId = wfId,
                    TenantId = tenantId,
                    Function = WorkflowRetryTestModule.UndoFunction,
                    CompensationForStepId = wfId,
                    Status = JobStatus.Failed,
                    CreatedAt = now,
                    UpdatedAt = now,
                    ExecutedAt = now,
                }
            );
        }

        var root = new TimeJobEntity
        {
            Id = wfId,
            WorkflowId = wfId,
            TenantId = tenantId,
            Function = WorkflowRetryTestModule.StepFunction,
            Status = rootStatus,
            ExecutionTime = now.UtcDateTime,
            AuthoredExecutionTime = now.UtcDateTime,
            ExceptionMessage = rootStatus == JobStatus.Failed ? "seeded-fail" : null,
            FailureFingerprint = rootStatus == JobStatus.Failed ? "app:SeededFail" : null,
            Lease = new RowLeaseSnapshot(
                Generation: 3,
                State: RowLeaseState.Revoked,
                Holder: "old-node",
                ExpiresAt: null,
                TakeoverCount: 1
            ),
            CreatedAt = now,
            UpdatedAt = now,
            ExecutedAt = now,
            Children = children,
        };

        var completion = new TimeJobEntity
        {
            Id = completionId,
            WorkflowId = wfId,
            TenantId = tenantId,
            Function = JobContract.WorkflowCompletionFunction,
            Status = status == JobWorkflowStatus.Running ? JobStatus.Idle : JobStatus.Succeeded,
            ExecutionTime = now.UtcDateTime,
            OnNodeDeath = NodeDeathPolicy.Retry,
            CreatedAt = now,
            UpdatedAt = now,
            ExecutedAt = status == JobWorkflowStatus.Running ? null : now,
        };

        var instance = new JobWorkflowInstanceEntity
        {
            Id = wfId,
            Name = $"seed-{status}",
            RootFunction = WorkflowRetryTestModule.StepFunction,
            TenantId = tenantId,
            Status = status,
            EndReason = endReason,
            DeadlineAt = deadlineAt,
            RetentionSeconds = retentionSeconds,
            PurgeAfter = purgeAfter,
            Revision = 2,
            CreatedAt = now,
            CompletedAt = status
                is JobWorkflowStatus.Running
                    or JobWorkflowStatus.Compensating
                    or JobWorkflowStatus.CompensationFailed
                ? null
                : now,
            ChangedAt = now.UtcDateTime,
        };

        await store.AddWorkflowAsync(instance, root, completion, [], deadlineDuration: null, seeder: null, ct);
        if (endReason is not null && setWorkflowEndReasonAsync is not null)
        {
            await setWorkflowEndReasonAsync(wfId, endReason, ct);
        }

        return wfId;
    }

    private static async Task<DateTimeOffset> _GetStoreUtcNowAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CancellationToken ct
    )
    {
        var peek = await store.GetNextWorkflowDeadlineAsync(ct);
        peek.StoreUtcNow.Should().NotBeNull();
        return new DateTimeOffset(DateTime.SpecifyKind(peek.StoreUtcNow!.Value, DateTimeKind.Utc));
    }

    private static async Task<JobWorkflowRun> _WaitForStatusAsync(
        IJobScheduler scheduler,
        Guid wfId,
        JobWorkflowStatus expected,
        CancellationToken ct
    )
    {
        var run = await Eventually.UntilAsync(
            probeCt => scheduler.GetWorkflowAsync(wfId, probeCt),
            r => r is not null && r.Status == expected,
            timeout: _WaitBudget,
            interval: TimeSpan.FromMilliseconds(25),
            cancellationToken: ct
        );
        run.Should().NotBeNull($"workflow {wfId} did not reach {expected}");
        return run!;
    }
}

public sealed record RetryStepArgs(string Correlation, string StepLabel);

public sealed record RetryUndoArgs(string Correlation, string UndoLabel);

public sealed class RetryScenarioGate
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class RetryScenarioController
{
    private readonly ConcurrentDictionary<string, Func<JobContext, CancellationToken, ValueTask>> _handlers = new(
        StringComparer.Ordinal
    );
    private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _observed = new();
    private readonly ConcurrentQueue<string> _undos = new();

    public IReadOnlyList<string> Observed => [.. _observed];

    public IReadOnlyList<string> Undos => [.. _undos];

    public void SetStepHandler(string label, Func<JobContext, CancellationToken, ValueTask> handler) =>
        _handlers[label] = handler;

    public int Count(string label) => _counts.GetValueOrDefault(label, 0);

    public RetryScenarioGate CreateGate() => new();

    public void RecordObserved(string value) => _observed.Enqueue(value);

    internal void RecordStep(string label) => _counts.AddOrUpdate(label, 1, static (_, c) => c + 1);

    internal void RecordUndo(string label) => _undos.Enqueue(label);

    internal ValueTask InvokeAsync(string label, JobContext ctx, CancellationToken ct) =>
        _handlers.TryGetValue(label, out var handler) ? handler(ctx, ct) : ValueTask.CompletedTask;
}

public sealed class WorkflowRetryTestModule : IJobsModule
{
    public const string StepFunction = "tests.retry.step";
    public const string UndoFunction = "tests.retry.undo";

    private static readonly ConcurrentDictionary<string, RetryScenarioController> _Controllers = new(
        StringComparer.Ordinal
    );

    public static RetryScenarioController Register(string correlation)
    {
        var ctrl = new RetryScenarioController();
        _Controllers[correlation] = ctrl;
        return ctrl;
    }

    public static void Register(JobsCatalogBuilder catalog)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [StepFunction] = new()
                {
                    CronExpression = string.Empty,
                    Priority = JobPriority.Normal,
                    MaxConcurrency = 0,
                    JobType = typeof(RetryStepJob),
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider.GetRequestAsync<RetryStepArgs>(ctx, ct).ConfigureAwait(false)
                        )!;
                        if (_Controllers.TryGetValue(args.Correlation, out var ctrl))
                        {
                            ctrl.RecordStep(args.StepLabel);
                            await ctrl.InvokeAsync(args.StepLabel, ctx, ct).ConfigureAwait(false);
                        }
                    },
                },
                [UndoFunction] = new()
                {
                    CronExpression = string.Empty,
                    Priority = JobPriority.Normal,
                    MaxConcurrency = 0,
                    JobType = typeof(RetryUndoJob),
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider.GetRequestAsync<RetryUndoArgs>(ctx, ct).ConfigureAwait(false)
                        )!;
                        if (_Controllers.TryGetValue(args.Correlation, out var ctrl))
                        {
                            ctrl.RecordUndo(args.UndoLabel);
                        }
                    },
                },
            }
        );

        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [StepFunction] = new(StepFunction, typeof(RetryStepArgs), string.Empty, JobPriority.Normal, 0),
                [UndoFunction] = new(UndoFunction, typeof(RetryUndoArgs), string.Empty, JobPriority.Normal, 0),
            }
        );
    }

    public sealed class RetryStepJob : IJob<RetryStepArgs>
    {
        public ValueTask ExecuteAsync(JobContext<RetryStepArgs> context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    public sealed class RetryUndoJob : IJob<RetryUndoArgs>
    {
        public ValueTask ExecuteAsync(JobContext<RetryUndoArgs> context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
