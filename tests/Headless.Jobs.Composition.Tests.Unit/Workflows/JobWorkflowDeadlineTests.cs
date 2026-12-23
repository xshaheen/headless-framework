// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Headless.Coordination;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Jobs.Internal;
using Headless.Jobs.Provider;
using Headless.Sql.Sqlite;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Tests.Workflows;

/// <summary>
/// Unit tests for workflow deadline builder validation, <see cref="JobWorkflowOutcomeEvaluator.EvaluateOutcome"/>,
/// portable SQLite EF query translation, and <c>headless.jobs.workflow.completions</c> metric emission.
/// </summary>
public sealed class JobWorkflowDeadlineTests : TestBase
{
    private sealed record StepA(string Id);

    private sealed record StepB(string Id);

    [Fact]
    public void builder_validates_relative_and_absolute_deadlines_and_rejects_invalid_or_duplicate_calls()
    {
        var start = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.FromHours(2));

        // 1. Relative deadline via JobWorkflowBuilder.Deadline(TimeSpan).
        var relative = JobWorkflow.Start(new StepA("1")).Deadline(TimeSpan.FromMinutes(15)).Build();
        relative.DeadlineDuration.Should().Be(TimeSpan.FromMinutes(15));
        relative.DeadlineAt.Should().BeNull();

        // 2. Absolute deadline normalized to UTC via JobWorkflowBuilder.Deadline(DateTimeOffset).
        var absolute = JobWorkflow.Start(new StepA("2")).Deadline(start).Build();
        absolute.DeadlineDuration.Should().BeNull();
        absolute.DeadlineAt.Should().Be(start.ToUniversalTime());
        absolute.DeadlineAt!.Value.Offset.Should().Be(TimeSpan.Zero);

        // 3. Relative and absolute via JobWorkflowStarter (JobWorkflow.Named(...).Deadline(...).Start(...)).
        var starterRel = JobWorkflow
            .Named("starter-rel")
            .Deadline(TimeSpan.FromSeconds(30))
            .Start(new StepA("3"))
            .Build();
        starterRel.Name.Should().Be("starter-rel");
        starterRel.DeadlineDuration.Should().Be(TimeSpan.FromSeconds(30));

        var starterAbs = JobWorkflow.Named("starter-abs").Deadline(start).Start(new StepA("4")).Build();
        starterAbs.DeadlineAt.Should().Be(start.ToUniversalTime());

        // 4. Non-positive durations throw ArgumentOutOfRangeException.
        Action zeroOnBuilder = () => JobWorkflow.Start(new StepA("z")).Deadline(TimeSpan.Zero);
        zeroOnBuilder.Should().Throw<ArgumentOutOfRangeException>();

        Action negOnBuilder = () => JobWorkflow.Start(new StepA("n")).Deadline(TimeSpan.FromMilliseconds(-1));
        negOnBuilder.Should().Throw<ArgumentOutOfRangeException>();

        Action zeroOnStarter = () => JobWorkflow.Named("z").Deadline(TimeSpan.Zero);
        zeroOnStarter.Should().Throw<ArgumentOutOfRangeException>();

        Action negOnStarter = () => JobWorkflow.Named("n").Deadline(TimeSpan.FromSeconds(-5));
        negOnStarter.Should().Throw<ArgumentOutOfRangeException>();

        // 5. Duplicate deadline calls throw InvalidOperationException across all combinations.
        Action dupBuilder = () =>
            JobWorkflow.Start(new StepA("d1")).Deadline(TimeSpan.FromMinutes(1)).Deadline(TimeSpan.FromMinutes(2));
        dupBuilder.Should().Throw<InvalidOperationException>();

        Action dupMixed = () => JobWorkflow.Start(new StepA("d2")).Deadline(TimeSpan.FromMinutes(1)).Deadline(start);
        dupMixed.Should().Throw<InvalidOperationException>();

        Action dupStarter = () =>
            JobWorkflow.Named("d3").Deadline(TimeSpan.FromMinutes(1)).Deadline(TimeSpan.FromMinutes(2));
        dupStarter.Should().Throw<InvalidOperationException>();

        Action dupStarterThenBuilder = () =>
            JobWorkflow.Named("d4").Deadline(TimeSpan.FromMinutes(1)).Start(new StepA("d4")).Deadline(start);
        dupStarterThenBuilder.Should().Throw<InvalidOperationException>();

        // 6. Calling Deadline after Build() throws InvalidOperationException.
        var built = JobWorkflow.Start(new StepA("post"));
        _ = built.Build();
        Action postBuild = () => built.Deadline(TimeSpan.FromMinutes(1));
        postBuild.Should().Throw<InvalidOperationException>();

        // 7. Overflow helper and dual-deadline validator reject overflow and simultaneous relative+absolute deadlines.
        Action overflow = () =>
            JobContract.SafeAddOffsetStrict(DateTimeOffset.MaxValue.AddSeconds(-5), TimeSpan.FromSeconds(10), "d");
        overflow.Should().Throw<ArgumentOutOfRangeException>();

        Action dualPair = () => JobContract.ValidateWorkflowDeadlinePair(TimeSpan.FromMinutes(1), start);
        dualPair.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void outcome_evaluator_enforces_cancellation_precedence_and_terminal_stamp_deadline_rules()
    {
        var deadline = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        var rootId = Guid.NewGuid();
        var catchId = Guid.NewGuid();

        // 1. All steps finished strictly BEFORE deadline -> Succeeded with EndReason = null (even if evaluated late).
        var beforeMembers = new[]
        {
            new WorkflowMemberProjection
            {
                Id = rootId,
                Status = JobStatus.Succeeded,
                ExecutedAt = deadline.AddTicks(-1),
            },
        };
        var (beforeStatus, beforeReason) = JobWorkflowOutcomeEvaluator.EvaluateOutcome(
            recordedEndReason: null,
            deadlineAt: deadline,
            beforeMembers
        );
        beforeStatus.Should().Be(JobWorkflowStatus.Succeeded);
        beforeReason.Should().BeNull();

        // 2. Step finished AT deadline (ExecutedAt == DeadlineAt) -> Failed with EndReason = Deadline.
        var atMembers = new[]
        {
            new WorkflowMemberProjection
            {
                Id = rootId,
                Status = JobStatus.Succeeded,
                ExecutedAt = deadline,
            },
        };
        var (atStatus, atReason) = JobWorkflowOutcomeEvaluator.EvaluateOutcome(
            recordedEndReason: null,
            deadlineAt: deadline,
            atMembers
        );
        atStatus.Should().Be(JobWorkflowStatus.Failed);
        atReason.Should().Be(JobWorkflowEndReason.Deadline);

        // 3. Step finished AFTER deadline -> Failed with EndReason = Deadline.
        var afterMembers = new[]
        {
            new WorkflowMemberProjection
            {
                Id = rootId,
                Status = JobStatus.Succeeded,
                ExecutedAt = deadline.AddSeconds(5),
            },
        };
        var (afterStatus, afterReason) = JobWorkflowOutcomeEvaluator.EvaluateOutcome(
            recordedEndReason: null,
            deadlineAt: deadline,
            afterMembers
        );
        afterStatus.Should().Be(JobWorkflowStatus.Failed);
        afterReason.Should().Be(JobWorkflowEndReason.Deadline);

        // 4. Cancellation recorded first beats deadline even if a member stamped at/after DeadlineAt.
        var (cancelStatus, cancelReason) = JobWorkflowOutcomeEvaluator.EvaluateOutcome(
            recordedEndReason: JobWorkflowEndReason.Cancellation,
            deadlineAt: deadline,
            afterMembers
        );
        cancelStatus.Should().Be(JobWorkflowStatus.Cancelled);
        cancelReason.Should().Be(JobWorkflowEndReason.Cancellation);

        // 5. Failure handled by Catch strictly before deadline -> Succeeded, EndReason = null.
        var catchHandledBefore = new[]
        {
            new WorkflowMemberProjection
            {
                Id = rootId,
                Status = JobStatus.Failed,
                ExecutedAt = deadline.AddSeconds(-5),
            },
            new WorkflowMemberProjection
            {
                Id = catchId,
                ParentId = rootId,
                RunCondition = RunCondition.OnFailure,
                Status = JobStatus.Succeeded,
                ExecutedAt = deadline.AddSeconds(-1),
            },
        };
        var (catchOkStatus, catchOkReason) = JobWorkflowOutcomeEvaluator.EvaluateOutcome(
            recordedEndReason: null,
            deadlineAt: deadline,
            catchHandledBefore
        );
        catchOkStatus.Should().Be(JobWorkflowStatus.Succeeded);
        catchOkReason.Should().BeNull();

        // 6. Failure handled by Catch whose Catch finished at/after deadline -> Failed, EndReason = Deadline.
        var catchAfterDeadline = new[]
        {
            new WorkflowMemberProjection
            {
                Id = rootId,
                Status = JobStatus.Failed,
                ExecutedAt = deadline.AddSeconds(-5),
            },
            new WorkflowMemberProjection
            {
                Id = catchId,
                ParentId = rootId,
                RunCondition = RunCondition.OnFailure,
                Status = JobStatus.Succeeded,
                ExecutedAt = deadline.AddMilliseconds(1),
            },
        };
        var (catchLateStatus, catchLateReason) = JobWorkflowOutcomeEvaluator.EvaluateOutcome(
            recordedEndReason: null,
            deadlineAt: deadline,
            catchAfterDeadline
        );
        catchLateStatus.Should().Be(JobWorkflowStatus.Failed);
        catchLateReason.Should().Be(JobWorkflowEndReason.Deadline);

        // 7. Recorded Deadline end reason always produces Failed + Deadline even if steps finished earlier.
        var (recDlStatus, recDlReason) = JobWorkflowOutcomeEvaluator.EvaluateOutcome(
            recordedEndReason: JobWorkflowEndReason.Deadline,
            deadlineAt: deadline,
            beforeMembers
        );
        recDlStatus.Should().Be(JobWorkflowStatus.Failed);
        recDlReason.Should().Be(JobWorkflowEndReason.Deadline);

        // 8. Pruned untaken Catch/Decision branch skipped at/after DeadlineAt does NOT fail an already-succeeded run.
        var prunedDeadBranchMembers = new[]
        {
            new WorkflowMemberProjection
            {
                Id = rootId,
                Status = JobStatus.Succeeded,
                ExecutedAt = deadline.AddSeconds(-1),
            },
            new WorkflowMemberProjection
            {
                Id = catchId,
                ParentId = rootId,
                RunCondition = RunCondition.OnFailure,
                Status = JobStatus.Skipped,
                SkippedReason = ChainRunConditionRules.RunConditionMismatchReason,
                ExecutedAt = deadline.AddSeconds(2),
            },
        };
        var (prunedStatus, prunedReason) = JobWorkflowOutcomeEvaluator.EvaluateOutcome(
            recordedEndReason: null,
            deadlineAt: deadline,
            prunedDeadBranchMembers
        );
        prunedStatus.Should().Be(JobWorkflowStatus.Succeeded);
        prunedReason.Should().BeNull();

        // 9. Deeper dead-branch descendant skipped by FinishInterruptedSkipCascadesAsync after DeadlineAt -> Succeeded.
        var interruptedCascadeMembers = new[]
        {
            new WorkflowMemberProjection
            {
                Id = rootId,
                Status = JobStatus.Succeeded,
                ExecutedAt = deadline.AddSeconds(-1),
            },
            new WorkflowMemberProjection
            {
                Id = catchId,
                ParentId = rootId,
                RunCondition = RunCondition.OnFailure,
                Status = JobStatus.Skipped,
                SkippedReason = ChainRunConditionRules.InterruptedCascadeSkippedReason,
                ExecutedAt = deadline.AddSeconds(3),
            },
        };
        var (cascadeStatus, cascadeReason) = JobWorkflowOutcomeEvaluator.EvaluateOutcome(
            recordedEndReason: null,
            deadlineAt: deadline,
            interruptedCascadeMembers
        );
        cascadeStatus.Should().Be(JobWorkflowStatus.Succeeded);
        cascadeReason.Should().BeNull();
    }

    [Fact]
    public async Task sqlite_ef_core_provider_translates_all_workflow_deadline_queries_and_gates()
    {
        // Starts FakeTimeProvider at SQLite's 'now' so FencedRows leases stay live, then advances FakeTimeProvider
        // +6 minutes ahead to prove every SQLite deadline predicate binds TimeProvider instead of julianday('now').
        // wall-clock: aligns FakeTimeProvider with SQLite's built-in 'now' clock before advancing past it.
        var time = new FakeTimeProvider(TimeProvider.System.GetUtcNow());
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);

        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(time);
                services.AddSingleton(Substitute.For<INodeMembership>());
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<CompensationTestModule>();
                    jobs.DisableBackgroundServices();
                    jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
                    jobs.UseEntityFramework(ef =>
                        ef.UsePortableClaims(SqliteDialect.Instance)
                            .UseJobsDbContext<JobsDbContext>(db =>
                                db.UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
                            )
                    );
                });
                services.AddSingleton<IJobsOwnerIdentity>(new _FixedOwnerIdentity("sqlite-dl-node"));
            })
            .Build();

        await using (
            var db = await host
                .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
                .CreateDbContextAsync(AbortToken)
        )
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
        }

        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var scheduler = host.Services.GetRequiredService<IJobScheduler>();

        // 1. Future deadline: peek returns future NextWakeUtc and HasDueExpired = false.
        var corrFuture = Guid.NewGuid().ToString("N");
        var futureWf = JobWorkflow
            .Named("sqlite-dl-future")
            .Deadline(TimeSpan.FromMinutes(10))
            .Start(
                new CompStepArgs(corrFuture, "s1", "ok"),
                time.GetUtcNow().AddMinutes(30),
                new JobOptions { Retries = 0 }
            );
        var futureId = await scheduler.EnqueueAsync(futureWf.Build(), AbortToken);

        var peekFuture = await store.GetNextWorkflowDeadlineAsync(AbortToken);
        peekFuture.HasDueExpired.Should().BeFalse();
        peekFuture.NextWakeUtc.Should().NotBeNull();

        // 2. Expired absolute deadline (in the past): peek, claim, renewal, settle, cancel, and claim gates all translate.
        var corrExp = Guid.NewGuid().ToString("N");
        var expiredInstant = time.GetUtcNow().AddSeconds(-10);
        var expiredWf = JobWorkflow
            .Named("sqlite-dl-expired")
            .Deadline(expiredInstant)
            .Start(new CompStepArgs(corrExp, "s1", "ok"), new JobOptions { Retries = 0 });
        var expiredId = await scheduler.EnqueueAsync(expiredWf.Build(), AbortToken);

        // Claim gates on SQLite refuse expired forward member across peek, immediate acquire, and fallback.
        var earliest = await store.GetEarliestTimeJobsAsync(AbortToken);
        earliest.Jobs.Should().NotContain(j => j.Id == expiredId);
        (await store.AcquireImmediateTimeJobsAsync([expiredId], AbortToken)).Should().BeEmpty();
        (await store.QueueTimedOutTimeJobsAsync(AbortToken).ToArrayAsync(AbortToken))
            .Should()
            .NotContain(j => j.Id == expiredId);

        // Cancel past deadline returns false.
        (await scheduler.CancelWorkflowAsync(expiredId, AbortToken)).Should().BeFalse();

        // Deadline peek + claim + CompleteWorkflowAsync translate and finalize cleanly on SQLite.
        var peekExp = await store.GetNextWorkflowDeadlineAsync(AbortToken);
        peekExp.HasDueExpired.Should().BeTrue();

        var claimedCompletions = await store
            .ClaimExpiredWorkflowCompletionsAsync(10, AbortToken)
            .ToArrayAsync(AbortToken);
        claimedCompletions.Should().ContainSingle(j => j.WorkflowId == expiredId);

        var comp = claimedCompletions.Single();
        var done = await store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(comp.Id, comp.Lease.Generation),
            expiredId,
            AbortToken
        );
        done.FinalStatus.Should().Be(JobWorkflowStatus.Failed);
        (await scheduler.GetWorkflowAsync(expiredId, AbortToken))!.EndReason.Should().Be(JobWorkflowEndReason.Deadline);

        // 3. RenewTimeJobLeaseAsync + SettleDeadlineExpiredMemberAsync translate on SQLite.
        var corrRenew = Guid.NewGuid().ToString("N");
        var renewWf = JobWorkflow
            .Named("sqlite-dl-renew")
            .Deadline(time.GetUtcNow().AddMinutes(5))
            .Start(new CompStepArgs(corrRenew, "s1", "ok"), new JobOptions { Retries = 0 });
        var renewId = await scheduler.EnqueueAsync(renewWf.Build(), AbortToken);
        var claimedStep = (await store.AcquireImmediateTimeJobsAsync([renewId], AbortToken)).Single();
        var stepToken = JobsLeaseTables.TimeJob(claimedStep.Id, claimedStep.Lease.Generation);

        var activeRenewal = await store.RenewTimeJobLeaseAsync(
            stepToken,
            claimedStep.Lease.Holder!,
            slideDescendants: false,
            AbortToken
        );
        activeRenewal.Renewed.Should().BeTrue();
        activeRenewal.DeadlineExpired.Should().BeFalse();

        // Advance FakeTimeProvider +6 minutes ahead of SQLite's 'now' — no raw SQL mutation needed because SQLite
        // binds TimeProvider across deadline claim gates, renewal, expired completion claims, and settlement.
        time.Advance(TimeSpan.FromMinutes(6));

        var expiredRenewal = await store.RenewTimeJobLeaseAsync(
            stepToken,
            claimedStep.Lease.Holder!,
            slideDescendants: false,
            AbortToken
        );
        expiredRenewal.Renewed.Should().BeTrue();
        expiredRenewal.DeadlineExpired.Should().BeTrue();

        var settled = await store.SettleDeadlineExpiredMemberAsync(stepToken, [], renewId, AbortToken);
        settled.Should().Equal(claimedStep.Id);
        (await store.GetTimeJobByIdAsync(claimedStep.Id, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);

        // Complete renewId on SQLite and verify ExecutedAt was stamped with TimeProvider (not wall-clock 'now'),
        // so EvaluateOutcome adjudicates Failed / Deadline rather than Cancelled / Cancellation.
        var renewComp = (
            await store.ClaimExpiredWorkflowCompletionsAsync(10, AbortToken).ToArrayAsync(AbortToken)
        ).Single(j => j.WorkflowId == renewId);
        var renewDone = await store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(renewComp.Id, renewComp.Lease.Generation),
            renewId,
            AbortToken
        );
        renewDone.FinalStatus.Should().Be(JobWorkflowStatus.Failed);
        (await scheduler.GetWorkflowAsync(renewId, AbortToken))!.EndReason.Should().Be(JobWorkflowEndReason.Deadline);

        // Even though SQLite's julianday('now') is still 6 minutes behind FakeTimeProvider, a newly enqueued workflow
        // whose DeadlineAt is between julianday('now') and FakeTimeProvider is already refused by the claim gate.
        var skewWf = JobWorkflow
            .Named("sqlite-dl-skew-gate")
            .Deadline(time.GetUtcNow().AddSeconds(-30))
            .Start(
                new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"),
                time.GetUtcNow().AddMinutes(-10),
                new JobOptions { Retries = 0 }
            );
        var skewId = await scheduler.EnqueueAsync(skewWf.Build(), AbortToken);
        (await store.AcquireImmediateTimeJobsAsync([skewId], AbortToken)).Should().BeEmpty();
        (await store.ClaimExpiredWorkflowCompletionsAsync(10, AbortToken).ToArrayAsync(AbortToken))
            .Should()
            .Contain(j => j.WorkflowId == skewId);

        // Clean reference to futureId so compiler is happy.
        (await scheduler.GetWorkflowAsync(futureId, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Running);
    }

    [Fact]
    public async Task workflow_completions_metric_records_failed_and_compensated_deadline_outcomes()
    {
        var recorded = new ConcurrentQueue<(string Function, string Outcome)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (string.Equals(instrument.Name, "headless.jobs.workflow.completions", StringComparison.Ordinal))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(
            (_, _, tags, _) =>
            {
                string? fn = null;
                string? outcome = null;
                foreach (var tag in tags)
                {
                    if (string.Equals(tag.Key, "headless.jobs.function", StringComparison.Ordinal))
                    {
                        fn = tag.Value?.ToString();
                    }
                    else if (string.Equals(tag.Key, "headless.jobs.workflow.outcome", StringComparison.Ordinal))
                    {
                        outcome = tag.Value?.ToString();
                    }
                }

                if (fn is not null && outcome is not null)
                {
                    recorded.Enqueue((fn, outcome));
                }
            }
        );
        listener.Start();

        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<CompensationTestModule>();
                    jobs.ConfigureScheduler(scheduler =>
                    {
                        scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(50);
                    });
                });
            })
            .Build();

        await host.StartAsync(AbortToken);
        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            var now = new DateTimeOffset(
                DateTime.SpecifyKind(
                    (await store.GetNextWorkflowDeadlineAsync(AbortToken)).StoreUtcNow!.Value,
                    DateTimeKind.Utc
                )
            );

            // 1. Expired workflow without armed undo -> Failed outcome metric.
            var failedWf = JobWorkflow
                .Named("metric-dl-failed")
                .Deadline(TimeSpan.FromMilliseconds(120))
                .Start(
                    new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"),
                    now.AddMinutes(30),
                    new JobOptions { Retries = 0 }
                );
            var failedId = await scheduler.EnqueueAsync(failedWf.Build(), AbortToken);

            // 2. Expired workflow with armed undo -> Compensated outcome metric.
            var corrComp = Guid.NewGuid().ToString("N");
            var occ = $"metric-dl-{corrComp[..12]}";
            var compWf = JobWorkflow
                .Named("metric-dl-comp")
                .Deadline(TimeSpan.FromMinutes(10))
                .Start(new CompStepArgs(corrComp, "s1", "ok"), new JobOptions { Retries = 0 });
            compWf
                .Root.CompensateWith(new CompUndoArgs(corrComp, "u1"), new JobCompensationOptions { Retries = 0 })
                .WaitFor(JobsCompensationScenarios.PaymentSignalKey, occ, TimeSpan.FromMinutes(10));
            var compId = await scheduler.EnqueueAsync(compWf.Build(), AbortToken);

            var waitArmed = await Eventually.UntilAsync(
                async ct =>
                {
                    var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, compId, ct);
                    return steps.Any(static s =>
                        JobContract.IsWorkflowWaitFunction(s.Function)
                        && s.Status == JobStatus.Idle
                        && s.WaitArmedAt is not null
                    );
                },
                static ready => ready,
                timeout: TimeSpan.FromSeconds(10),
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: AbortToken
            );
            waitArmed.Should().BeTrue();

            var inMemoryStore = (JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>)store;
            var currentNow = new DateTimeOffset(
                DateTime.SpecifyKind(
                    (await store.GetNextWorkflowDeadlineAsync(AbortToken)).StoreUtcNow!.Value,
                    DateTimeKind.Utc
                )
            );
            inMemoryStore.SetWorkflowDeadlineAtForTest(compId, currentNow.AddMilliseconds(-50));
            host.Services.GetService<IJobsHostScheduler>()
                ?.RestartIfNeeded(currentNow.AddMilliseconds(-50).UtcDateTime);

            var doneFailed = await Eventually.UntilAsync(
                ct => scheduler.GetWorkflowAsync(failedId, ct),
                r => r is not null && r.Status == JobWorkflowStatus.Failed,
                timeout: TimeSpan.FromSeconds(10),
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: AbortToken
            );
            doneFailed!.EndReason.Should().Be(JobWorkflowEndReason.Deadline);

            var doneComp = await Eventually.UntilAsync(
                ct => scheduler.GetWorkflowAsync(compId, ct),
                r => r is not null && r.Status == JobWorkflowStatus.Compensated,
                timeout: TimeSpan.FromSeconds(10),
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: AbortToken
            );
            doneComp!.EndReason.Should().Be(JobWorkflowEndReason.Deadline);

            recorded.Should().Contain((CompensationTestModule.StepFunction, "failed"));
            recorded.Should().Contain((CompensationTestModule.StepFunction, "compensated"));
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("Parent cancellation did not satisfy the job run condition.")]
    [InlineData("Ancestor job was skipped after parent cancellation.")]
    [InlineData("Ancestor job was cancelled.")]
    public void outcome_evaluator_ignores_late_parent_cancelled_child_skip_reasons(string childSkipReason)
    {
        var deadline = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        var parentId = Guid.NewGuid();
        var childId = Guid.NewGuid();

        var members = new[]
        {
            new WorkflowMemberProjection
            {
                Id = parentId,
                Status = JobStatus.Cancelled,
                ExecutedAt = deadline.AddMilliseconds(-50),
            },
            new WorkflowMemberProjection
            {
                Id = childId,
                ParentId = parentId,
                Status = JobStatus.Skipped,
                SkippedReason = childSkipReason,
                ExecutedAt = deadline.AddSeconds(2),
            },
        };

        var (status, reason) = JobWorkflowOutcomeEvaluator.EvaluateOutcome(
            recordedEndReason: null,
            deadlineAt: deadline,
            members
        );
        status.Should().Be(JobWorkflowStatus.Cancelled);
        reason.Should().Be(JobWorkflowEndReason.Cancellation);

        // When the parent itself cancelled at or after DeadlineAt, the deadline still wins.
        var lateParentMembers = new[]
        {
            new WorkflowMemberProjection
            {
                Id = parentId,
                Status = JobStatus.Cancelled,
                ExecutedAt = deadline,
            },
            members[1],
        };
        var (lateStatus, lateReason) = JobWorkflowOutcomeEvaluator.EvaluateOutcome(
            recordedEndReason: null,
            deadlineAt: deadline,
            lateParentMembers
        );
        lateStatus.Should().Be(JobWorkflowStatus.Failed);
        lateReason.Should().Be(JobWorkflowEndReason.Deadline);
    }

    [Fact]
    public async Task in_memory_earliest_pending_wake_finds_upcoming_deadline_past_more_than_256_past_due_entries()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
        var owner = new _FixedOwnerIdentity("test/node-a@1");

        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(time);
                services.AddSingleton<IJobsOwnerIdentity>(owner);
                services.AddHeadlessJobs(jobs => jobs.AddModule<CompensationTestModule>());
            })
            .Build();

        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var baseNow = time.GetUtcNow();

        // Enqueue 270 workflows with short deadlines that will all be past-due once the clock advances.
        for (var i = 0; i < 270; i++)
        {
            var wf = JobWorkflow
                .Named($"past-due-{i}")
                .Deadline(TimeSpan.FromSeconds(10))
                .Start(
                    new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"),
                    baseNow.AddHours(2),
                    new JobOptions { Retries = 0 }
                );
            await scheduler.EnqueueAsync(wf.Build(), AbortToken);
        }

        // Enqueue 1 workflow with an upcoming deadline beyond the past-due set.
        var upcomingDeadline = baseNow.AddMinutes(5);
        var upcomingWf = JobWorkflow
            .Named("upcoming-past-270")
            .Deadline(upcomingDeadline)
            .Start(
                new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"),
                baseNow.AddHours(2),
                new JobOptions { Retries = 0 }
            );
        await scheduler.EnqueueAsync(upcomingWf.Build(), AbortToken);

        time.Advance(TimeSpan.FromSeconds(30));

        var inMemoryStore = (JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>)store;
        var earliestWake = inMemoryStore.GetNextScheduledDeadline(time.GetUtcNow());
        earliestWake.Should().Be(upcomingDeadline);
    }

    private sealed class _FixedOwnerIdentity(string owner) : IJobsOwnerIdentity
    {
        public string DisplayOwner => owner;

        public CancellationToken MembershipLostToken => CancellationToken.None;

        public CancellationToken GetMembershipLostToken(string? claimOwner) => CancellationToken.None;

        public ValueTask<bool> WaitForMembershipAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(true);

        public bool TryGetStampOwner(out string stampOwner)
        {
            stampOwner = owner;
            return true;
        }
    }
}
