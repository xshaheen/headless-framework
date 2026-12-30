// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.MultiTenancy;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Provider-neutral relational conformance suite for workflow instances, running on PostgreSQL, SQL Server, and SQL
/// Server with READ_COMMITTED_SNAPSHOT enabled.
/// </summary>
public abstract class JobsWorkflowInstanceConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether a plain read sees the last committed rows instead of waiting for an uncommitted write.
    /// <see cref="concurrent_delete_does_not_remove_uncommitted_coordinated_workflow_enqueue"/> fails when a store declares
    /// it and its reads wait.
    /// </summary>
    protected virtual bool SupportsNonBlockingSnapshotReads => true;

    [Fact]
    public virtual async Task named_workflow_succeeds_and_completion_row_is_invisible()
    {
        await using var host = await _StartLiveHostAsync("wf-named", AbortToken);
        await JobsWorkflowInstanceScenarios.NamedWorkflowSucceedsAndCompletionRowIsInvisibleAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task catch_and_transitive_catch_recovery_end_workflow_succeeded()
    {
        await using var host = await _StartLiveHostAsync("wf-catch", AbortToken);
        await JobsWorkflowInstanceScenarios.CatchAndTransitiveCatchRecoveryEndWorkflowSucceededAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task fan_out_join_outcomes_end_workflow_correctly()
    {
        await using var host = await _StartLiveHostAsync("wf-fanout", AbortToken);
        await JobsWorkflowInstanceScenarios.FanOutJoinOutcomesEndWorkflowCorrectlyAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task cancel_workflow_stops_running_step_and_cancels_idle_descendants()
    {
        await using var host = await _StartLiveHostAsync("wf-cancel", AbortToken);
        await JobsWorkflowInstanceScenarios.CancelWorkflowStopsRunningStepAndCancelsIdleDescendantsAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task cancel_workflow_against_stubborn_handler_still_ends_workflow_cancelled()
    {
        await using var host = await _StartLiveHostAsync("wf-stubborn", AbortToken);
        await JobsWorkflowInstanceScenarios.CancelWorkflowAgainstStubbornHandlerStillEndsWorkflowCancelledAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task frozen_workflow_refuses_edits_attaches_requeue_force_delete_and_running_delete()
    {
        await using var host = await _StartLiveHostAsync("wf-frozen", AbortToken);
        await JobsWorkflowInstanceScenarios.FrozenWorkflowRefusesEditsAttachesRequeueForceDeleteAndRunningDeleteAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task cancel_before_future_root_without_release_completes_promptly()
    {
        await using var host = await _StartLiveHostAsync("wf-future-cancel", AbortToken);
        await JobsWorkflowInstanceScenarios.CancelBeforeFutureRootWithoutReleaseCompletesPromptlyAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task cancel_after_all_members_finished_returns_false_and_preserves_real_outcome()
    {
        await using var host = await _StartStoppedHostAsync("wf-late-cancel", AbortToken);
        await JobsWorkflowInstanceScenarios.CancelAfterAllMembersFinishedReturnsFalseAndPreservesRealOutcomeAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task cancel_settlement_covers_every_release_path_for_workflow_members()
    {
        await using var host = await _StartStoppedHostAsync("wf-cancel-settle", AbortToken);
        await JobsWorkflowInstanceScenarios.CancelSettlementCoversEveryReleasePathForWorkflowMembersAsync(
            host.Services,
            AbortToken
        );
    }

    [Fact]
    public virtual async Task retention_of_at_least_one_day_stamps_exact_purge_after_on_store_clock()
    {
        var ct = AbortToken;
        var retention = TimeSpan.FromDays(7);
        await using var host = await fixture.StartHostAsync(
            "wf-retention",
            configureJobs: jobs =>
            {
                jobs.AddModule<WorkflowInstanceTestModule>();
                jobs.SetWorkflowRetention(retention);
                jobs.ConfigureScheduler(s => s.FallbackIntervalChecker = TimeSpan.FromMilliseconds(250));
            },
            runBackgroundServices: true,
            cancellationToken: ct
        );

        var wfId = await host.Scheduler.EnqueueAsync(
            JobWorkflow.Named("retention-test").Start(new WorkflowStepArgs("retention-7d", "root")).Build(),
            ct
        );

        var finished = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
            host.Scheduler,
            wfId,
            _WaitBudget,
            ct
        );
        finished.Status.Should().Be(JobWorkflowStatus.Succeeded);

        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<JobsTestDb>();
        var stored = await db.Set<JobWorkflowInstanceEntity>().AsNoTracking().SingleAsync(x => x.Id == wfId, ct);
        stored.RetentionSeconds.Should().Be(7 * 86_400);
        stored.CompletedAt.Should().NotBeNull();
        stored.PurgeAfter.Should().NotBeNull();
        (stored.PurgeAfter!.Value - stored.CompletedAt!.Value).Should().Be(retention);
    }

    [Fact]
    public virtual async Task lost_release_is_recovered_by_overdue_fallback_claim()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("wf-lost-rel", ct);
        var wfId = await host.Scheduler.EnqueueAsync(
            JobWorkflow.Start(new WorkflowStepArgs("lost-release", "r")).Build(),
            ct
        );

        var root = (await host.Persistence.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
        await _CompleteRowAsync(host.Persistence, root, JobStatus.Succeeded, ct);

        // Move the completion row into the overdue window (> 1s past store now) without calling ReleaseWorkflowCompletionAsync.
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ScheduledAt\" = {fixture.UtcNowOffsetSqlExpression(-10)} "
                + $"WHERE \"WorkflowId\" = @wfId AND \"Function\" = @fn;",
            ct,
            ("@wfId", wfId),
            ("@fn", JobContract.WorkflowCompletionFunction)
        );

        var overdue = await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
        var completion = overdue
            .Should()
            .ContainSingle(x => x.WorkflowId == wfId && JobContract.IsWorkflowCompletionFunction(x.Function))
            .Subject;

        var completed = await host.Persistence.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(completion.Id, completion.Lease.Generation),
            wfId,
            ct
        );
        completed.InstanceTransitioned.Should().BeTrue();
        completed.FinalStatus.Should().Be(JobWorkflowStatus.Succeeded);
    }

    [Fact]
    public virtual async Task join_skipped_by_reclaim_after_branch_failed_ends_workflow_failed()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("wf-join-skip", ct);

        var builder = JobWorkflow.Start(new WorkflowStepArgs("skip-join", "start"));
        builder
            .Root.FanOut(b =>
                b.Add(new WorkflowFailingStepArgs("skip-join", "b1")).Add(new WorkflowStepArgs("skip-join", "b2"))
            )
            .Join(
                new WorkflowJoinArgs("skip-join", "join"),
                JoinPolicy.AllCompleted,
                new JobOptions { OnNodeDeath = NodeDeathPolicy.Skip }
            );

        var wfId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);
        var root = (await host.Persistence.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
        await _CompleteRowAsync(host.Persistence, root, JobStatus.Succeeded, ct);
        await host.Persistence.ApplyParentTerminalRunConditionsAsync(root.Id, ct);

        var rootWithChildren = (await host.Persistence.GetTimeJobByIdAsync(wfId, ct))!;
        var joinRow = rootWithChildren.Children.Single(x => x.JoinPolicy is not null);
        var branches = rootWithChildren.Children.Where(x => x.JoinId == joinRow.Id).ToArray();

        var b1 = (await host.Persistence.AcquireImmediateTimeJobsAsync([branches[0].Id], ct)).Single();
        var b2 = (await host.Persistence.AcquireImmediateTimeJobsAsync([branches[1].Id], ct)).Single();
        await _CompleteRowAsync(host.Persistence, b1, JobStatus.Failed, ct);
        await _CompleteRowAsync(host.Persistence, b2, JobStatus.Succeeded, ct);
        await host.Persistence.ReleaseCompletedJoinAsync(wfId, ct);

        var claimedJoin = (await host.Persistence.AcquireImmediateTimeJobsAsync([joinRow.Id], ct)).Single();
        await _ExpireLeaseAsync(claimedJoin.Id, ct);
        (await host.Persistence.ReclaimStalledTimeJobsAsync(ct)).Skipped.Should().Be(1);

        await host.Persistence.ReleaseWorkflowCompletionAsync(wfId, ct);
        var claimedCompletion = await JobsScenarioClaims.ClaimDueAsync(
            host.Persistence,
            x => x.WorkflowId == wfId && JobContract.IsWorkflowCompletionFunction(x.Function),
            ct
        );
        var result = await host.Persistence.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(claimedCompletion.Id, claimedCompletion.Lease.Generation),
            wfId,
            ct
        );
        result.InstanceTransitioned.Should().BeTrue();
        result.FinalStatus.Should().Be(JobWorkflowStatus.Failed);
    }

    [Fact]
    public virtual async Task completion_handler_crashing_past_retry_budget_still_completes_workflow()
    {
        var ct = AbortToken;
        // Start with background services stopped so we can simulate multiple handler crashes (RetryCount = 10 > Retries = 0)
        // on the completion row before starting a live host that must bypass the exhaustion gate and finish the workflow.
        Guid wfId;
        await using (var setupHost = await _StartStoppedHostAsync("wf-crash-setup", ct))
        {
            wfId = await setupHost.Scheduler.EnqueueAsync(
                JobWorkflow.Start(new WorkflowStepArgs("crash-budget", "r")).Build(),
                ct
            );
            var root = (await setupHost.Persistence.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
            await _CompleteRowAsync(setupHost.Persistence, root, JobStatus.Succeeded, ct);

            // Simulate multiple handler crashes/reclaims having incremented RetryCount well past Retries = 0.
            await fixture.ExecuteSqlAsync(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"RetryCount\" = 10, \"Retries\" = 0, "
                    + $"\"ScheduledAt\" = {fixture.UtcNowOffsetSqlExpression(-5)} "
                    + $"WHERE \"WorkflowId\" = @wfId AND \"Function\" = @fn;",
                ct,
                ("@wfId", wfId),
                ("@fn", JobContract.WorkflowCompletionFunction)
            );
        }

        await using var liveHost = await fixture.StartHostAsync(
            "wf-crash-live",
            resetDatabase: false,
            createSchema: false,
            configureJobs: jobs =>
            {
                jobs.AddModule<WorkflowInstanceTestModule>();
                jobs.ConfigureScheduler(s => s.FallbackIntervalChecker = TimeSpan.FromMilliseconds(200));
            },
            runBackgroundServices: true,
            cancellationToken: ct
        );

        var finished = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
            liveHost.Scheduler,
            wfId,
            _WaitBudget,
            ct
        );
        finished.Status.Should().Be(JobWorkflowStatus.Succeeded);
    }

    [Fact]
    public virtual async Task last_member_ending_via_reclaim_member_cancel_and_shutdown_completes_workflow()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("wf-last-member", ct);

        // 1. Reclaim (MarkFailed) ends the last member -> workflow ends Failed
        var wfReclaim = await host.Scheduler.EnqueueAsync(
            JobWorkflow
                .Start(
                    new WorkflowStepArgs("end-reclaim", "r"),
                    new JobOptions { OnNodeDeath = NodeDeathPolicy.MarkFailed }
                )
                .Build(),
            ct
        );
        var r1 = (await host.Persistence.AcquireImmediateTimeJobsAsync([wfReclaim], ct)).Single();
        await _ExpireLeaseAsync(r1.Id, ct);
        (await host.Persistence.ReclaimStalledTimeJobsAsync(ct)).MarkedFailed.Should().Be(1);
        (await _DriveCompletionAsync(host.Persistence, wfReclaim, ct)).Should().Be(JobWorkflowStatus.Failed);

        // 2. Member CancelAsync ends the last member -> workflow ends Cancelled
        var wfMemberCancel = await host.Scheduler.EnqueueAsync(
            JobWorkflow
                .Start(
                    new WorkflowStepArgs("end-member-cancel", "r"),
                    new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero)
                )
                .Build(),
            ct
        );
        (await host.Scheduler.CancelAsync(wfMemberCancel, ct)).Should().BeTrue();
        (await _DriveCompletionAsync(host.Persistence, wfMemberCancel, ct)).Should().Be(JobWorkflowStatus.Cancelled);

        // 3. Graceful shutdown settle (MarkFailed) ends the last member -> workflow ends Failed
        var wfShutdown = await host.Scheduler.EnqueueAsync(
            JobWorkflow
                .Start(
                    new WorkflowStepArgs("end-shutdown", "r"),
                    new JobOptions { OnNodeDeath = NodeDeathPolicy.MarkFailed }
                )
                .Build(),
            ct
        );
        var r3 = (await host.Persistence.AcquireImmediateTimeJobsAsync([wfShutdown], ct)).Single();
        (
            await host.Persistence.SettleInterruptedTimeJobAsync(
                JobsLeaseTables.TimeJob(r3.Id, r3.Lease.Generation),
                "shutdown",
                retryAfter: null,
                ct
            )
        )
            .Should()
            .Be(JobStatus.Failed);
        (await _DriveCompletionAsync(host.Persistence, wfShutdown, ct)).Should().Be(JobWorkflowStatus.Failed);
    }

    [Fact]
    public virtual async Task last_member_stranded_untimed_child_settled_by_reclaim_completes_workflow()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("wf-stranded-child", ct);

        // 1. Mismatched untimed child stranded Idle after parent Succeeded -> reclaim skips it -> workflow ends Succeeded.
        var mismatchedBuilder = JobWorkflow.Start(new WorkflowStepArgs("stranded-skip", "root"));
        mismatchedBuilder.Root.Catch(new WorkflowStepArgs("stranded-skip", "catch"));
        var wfSkip = await host.Scheduler.EnqueueAsync(mismatchedBuilder.Build(), ct);

        var claimed1 = await JobsScenarioClaims.ClaimDueAsync(host.Persistence, x => x.Id == wfSkip, ct);
        var strandedCatch = claimed1.Children.Single();
        await _CompleteRowAsync(host.Persistence, claimed1, JobStatus.InProgress, ct);
        await _CompleteRowAsync(host.Persistence, claimed1, JobStatus.Succeeded, ct);

        // Expire the untimed child's lease without running the executor's skip write (owner remains alive).
        await _ExpireLeaseAsync(strandedCatch.Id, ct);
        (await host.Persistence.GetEarliestTimeJobsAsync(ct))
            .Jobs.Should()
            .NotContain(x => x.WorkflowId == wfSkip && JobContract.IsWorkflowCompletionFunction(x.Function));

        await host.Persistence.ReclaimStalledTimeJobsAsync(ct);
        await host.Persistence.ApplyParentTerminalRunConditionsAsync(parentId: null, ct);

        (await host.Persistence.GetTimeJobByIdAsync(strandedCatch.Id, ct))!.Status.Should().Be(JobStatus.Skipped);
        (await _DriveCompletionAsync(host.Persistence, wfSkip, ct)).Should().Be(JobWorkflowStatus.Succeeded);

        // 2. Matching untimed child stranded Idle after parent Succeeded -> reclaim promotes it -> runs -> workflow ends Succeeded.
        var matchingBuilder = JobWorkflow.Start(new WorkflowStepArgs("stranded-run", "root"));
        matchingBuilder.Root.Then(new WorkflowStepArgs("stranded-run", "next"));
        var wfRun = await host.Scheduler.EnqueueAsync(matchingBuilder.Build(), ct);

        var claimed2 = await JobsScenarioClaims.ClaimDueAsync(host.Persistence, x => x.Id == wfRun, ct);
        var strandedNext = claimed2.Children.Single();
        await _CompleteRowAsync(host.Persistence, claimed2, JobStatus.InProgress, ct);
        await _CompleteRowAsync(host.Persistence, claimed2, JobStatus.Succeeded, ct);

        await _ExpireLeaseAsync(strandedNext.Id, ct);
        await host.Persistence.ReclaimStalledTimeJobsAsync(ct);
        await host.Persistence.ApplyParentTerminalRunConditionsAsync(parentId: null, ct);

        var nextClaimed = (await host.Persistence.AcquireImmediateTimeJobsAsync([strandedNext.Id], ct)).Single();
        await _CompleteRowAsync(host.Persistence, nextClaimed, JobStatus.Succeeded, ct);
        (await _DriveCompletionAsync(host.Persistence, wfRun, ct)).Should().Be(JobWorkflowStatus.Succeeded);
    }

    [Fact]
    public virtual async Task reclaim_and_dead_node_settle_cancelled_workflow_members_across_every_policy()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("wf-reclaim-cancel", ct);

        var stalledWorkflows = new List<Guid>();
        foreach (var policy in new[] { NodeDeathPolicy.Retry, NodeDeathPolicy.MarkFailed, NodeDeathPolicy.Skip })
        {
            var wfId = await host.Scheduler.EnqueueAsync(
                JobWorkflow
                    .Start(new WorkflowStepArgs($"stalled-{policy}", "r"), new JobOptions { OnNodeDeath = policy })
                    .Build(),
                ct
            );
            var claimed = (await host.Persistence.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
            (await host.Scheduler.CancelWorkflowAsync(wfId, ct)).Should().BeTrue();
            await _ExpireLeaseAsync(claimed.Id, ct);
            stalledWorkflows.Add(wfId);
        }

        var stalled = await host.Persistence.ReclaimStalledTimeJobsAsync(ct);
        stalled.Cancelled.Should().Be(3);
        stalled.Released.Should().Be(0);
        stalled.MarkedFailed.Should().Be(0);
        stalled.Skipped.Should().Be(0);

        foreach (var wfId in stalledWorkflows)
        {
            (await host.Persistence.GetTimeJobByIdAsync(wfId, ct))!.Status.Should().Be(JobStatus.Cancelled);
        }

        // Dead-node reclaim across Queued + InProgress
        var deadWf = await host.Scheduler.EnqueueAsync(
            JobWorkflow
                .Start(
                    new WorkflowStepArgs("dead-node", "r"),
                    new JobOptions { OnNodeDeath = NodeDeathPolicy.MarkFailed }
                )
                .Build(),
            ct
        );
        var deadClaimed = (await host.Persistence.AcquireImmediateTimeJobsAsync([deadWf], ct)).Single();
        (await host.Scheduler.CancelWorkflowAsync(deadWf, ct)).Should().BeTrue();
        await _ExpireLeaseAsync(deadClaimed.Id, ct);

        var deadCounts = await host.Persistence.ReleaseDeadNodeTimeJobResourcesAsync(deadClaimed.Lease.Holder!, ct);
        deadCounts.Cancelled.Should().Be(1);
        (await host.Persistence.GetTimeJobByIdAsync(deadWf, ct))!.Status.Should().Be(JobStatus.Cancelled);
    }

    protected async Task VerifyCancelWorkflowRetriesOnDatabaseDeadlockAndSucceedsAsync()
    {
        var ct = AbortToken;
        await using var host = await _StartStoppedHostAsync("wf-deadlock", ct);

        var builder = JobWorkflow.Start(
            new WorkflowStepArgs("deadlock", "root"),
            new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero)
        );
        var wfId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);

        // Deterministic AB/BA deadlock:
        // Txn A (blocker): locks the TimeJobs member row FIRST, then after CancelWorkflowAsync has locked the
        // WorkflowInstances row, tries to update the WorkflowInstances row.
        // Txn B (CancelWorkflowAsync): locks the WorkflowInstances row FIRST, signals blocker, then tries to lock the
        // TimeJobs member row -> database detects a real 40P01 (PostgreSQL) or 1205 (SQL Server) deadlock!
        var provider = (RelationalJobPersistenceProvider)host.Persistence;
        var memberLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var instanceLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelAttempts = 0;

        provider.OnCancelWorkflowBeforeMemberLock = async attempt =>
        {
            Interlocked.Increment(ref cancelAttempts);
            if (attempt == 0)
            {
                instanceLocked.TrySetResult();
                await memberLocked.Task.WaitAsync(_WaitBudget, ct);
            }
        };

        try
        {
            var blockerTask = Task.Run(
                async () =>
                {
                    await using var conn = fixture.CreateConnection();
                    await conn.OpenAsync(ct);

                    if (fixture.NamingStyle != Headless.Hosting.StorageNamingStyle.SnakeCase)
                    {
                        // Give the blocker higher deadlock priority on SQL Server so CancelWorkflowAsync is
                        // deterministically chosen as the 1205 deadlock victim and exercises its retry loop.
                        await using var priority = conn.CreateCommand();
                        priority.CommandText = "SET DEADLOCK_PRIORITY HIGH;";
                        await priority.ExecuteNonQueryAsync(ct);
                    }

                    await using var tx = await conn.BeginTransactionAsync(ct);

                    try
                    {
                        await using (var lockMember = conn.CreateCommand())
                        {
                            lockMember.Transaction = tx;
#pragma warning disable CA2100 // Test SQL built from fixture-qualified table names with parameterized ids.
                            lockMember.CommandText = fixture.Sql(
                                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Description\" = 'blocker' WHERE \"Id\" = @id;"
                            );
#pragma warning restore CA2100
                            var p = lockMember.CreateParameter();
                            p.ParameterName = "id";
                            p.Value = wfId;
                            lockMember.Parameters.Add(p);
                            await lockMember.ExecuteNonQueryAsync(ct);
                        }

                        memberLocked.TrySetResult();
                        await instanceLocked.Task.WaitAsync(_WaitBudget, ct);

                        // Acquire the instance lock in reverse order to trigger a real deadlock.
                        await using (var lockInstance = conn.CreateCommand())
                        {
                            lockInstance.Transaction = tx;
                            var instanceTable = fixture.QualifyTable(
                                Headless.Hosting.HeadlessStorageDefaults.Schema,
                                fixture.NamingStyle == Headless.Hosting.StorageNamingStyle.SnakeCase
                                    ? "workflow_instances"
                                    : "WorkflowInstances"
                            );
                            var nameColumn =
                                fixture.NamingStyle == Headless.Hosting.StorageNamingStyle.SnakeCase
                                    ? "\"name\""
                                    : "\"Name\"";
                            var idColumn =
                                fixture.NamingStyle == Headless.Hosting.StorageNamingStyle.SnakeCase
                                    ? "\"id\""
                                    : "\"Id\"";
#pragma warning disable CA2100 // Test SQL built from fixture-qualified table names with parameterized ids.
                            lockInstance.CommandText =
                                $"UPDATE {instanceTable} SET {nameColumn} = {nameColumn} WHERE {idColumn} = @id;";
#pragma warning restore CA2100
                            var p = lockInstance.CreateParameter();
                            p.ParameterName = "id";
                            p.Value = wfId;
                            lockInstance.Parameters.Add(p);
                            await lockInstance.ExecuteNonQueryAsync(ct);
                        }

                        await tx.CommitAsync(ct);
                    }
                    catch (System.Data.Common.DbException ex) when (ex.Message.Length > 0)
                    {
                        // Either the blocker or CancelWorkflowAsync is chosen as the deadlock victim; if the blocker is
                        // the victim, CancelWorkflowAsync succeeds on attempt 1, and if CancelWorkflowAsync is the
                        // victim, its deadlock retry succeeds once the blocker releases its lock.
                    }
                },
                ct
            );

            await memberLocked.Task.WaitAsync(_WaitBudget, ct);
            var cancelled = await host.Scheduler.CancelWorkflowAsync(wfId, ct);
            await blockerTask;

            cancelled.Should().BeTrue("CancelWorkflowAsync must succeed even when racing a reverse-order locker");
            if (fixture.NamingStyle != Headless.Hosting.StorageNamingStyle.SnakeCase)
            {
                cancelAttempts.Should().BeGreaterThanOrEqualTo(2, "SQL Server DEADLOCK_PRIORITY HIGH forces a retry");
            }
            var run = await host.Scheduler.GetWorkflowAsync(wfId, ct);
            run!.CancelRequested.Should().BeTrue();
            (await host.Persistence.GetTimeJobByIdAsync(wfId, ct))!.Status.Should().Be(JobStatus.Cancelled);
        }
        finally
        {
            provider.OnCancelWorkflowBeforeMemberLock = null;
            memberLocked.TrySetResult();
            instanceLocked.TrySetResult();
        }
    }

    [Fact]
    public virtual async Task coordinated_unit_of_work_commits_and_rolls_back_workflow_atomically()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync(
            "wf-uow",
            createProbeTable: true,
            cancellationToken: ct
        );

        // 1. Rollback leaves zero time jobs, zero workflow instances, and zero probe rows.
        var rollbackWf = JobWorkflow
            .Named("uow-rollback")
            .Start(new CoordinatedFacadeRequest(Guid.NewGuid(), "uow-rb"))
            .Build();
        var rolledBackId = Guid.Empty;
        var sentinel = new InvalidOperationException("rollback");

        var rollbackAct = () =>
            fixture.RunCoordinatedTransactionAsync(
                host.Services,
                async (_, unitOfWork, connection, transaction, innerCt) =>
                {
                    await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, innerCt);
                    rolledBackId = await unitOfWork.Jobs.EnqueueAsync(rollbackWf, innerCt);
                    throw sentinel;
                },
                ct
            );

        (await rollbackAct.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(sentinel);
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(0);
        (await fixture.CountProbeRowsAsync(ct)).Should().Be(0);
        (await host.Scheduler.GetWorkflowAsync(rolledBackId, ct)).Should().BeNull();

        // 2. Commit persists probe row, workflow instance, step rows, and completion row together.
        var commitWf = JobWorkflow
            .Named("uow-commit")
            .Start(
                new CoordinatedFacadeRequest(Guid.NewGuid(), "uow-ok"),
                new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero)
            )
            .Build();
        var committedId = Guid.Empty;

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, connection, transaction, innerCt) =>
            {
                await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, innerCt);
                committedId = await unitOfWork.Jobs.EnqueueAsync(commitWf, innerCt);
            },
            ct
        );

        (await fixture.CountProbeRowsAsync(ct)).Should().Be(1);
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(2, "1 step row + 1 hidden completion row");
        var wfRun = await host.Scheduler.GetWorkflowAsync(committedId, ct);
        wfRun.Should().NotBeNull();
        wfRun!.Name.Should().Be("uow-commit");
        wfRun.Status.Should().Be(JobWorkflowStatus.Running);
    }

    protected async Task VerifyConcurrentDeleteDoesNotRemoveUncommittedCoordinatedWorkflowEnqueueAsync()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync(
            "wf-uow-del",
            createProbeTable: false,
            cancellationToken: ct
        );

        var farFuture = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var ordinaryId = await host.Scheduler.ScheduleAsync(
            new CoordinatedFacadeRequest(Guid.NewGuid(), "ordinary-target"),
            farFuture,
            ct
        );

        var wf = JobWorkflow
            .Named("uow-delete-race")
            .Start(new CoordinatedFacadeRequest(Guid.NewGuid(), "uow-race"), farFuture)
            .Build();

        var enqueued = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var enqueueTask = fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, _, _, innerCt) =>
            {
                var id = await unitOfWork.Jobs.EnqueueAsync(wf, innerCt);
                enqueued.TrySetResult(id);
                await allowCommit.Task.WaitAsync(_WaitBudget, innerCt);
            },
            ct
        );

        var wfId = await enqueued.Task.WaitAsync(_WaitBudget, ct);

        if (SupportsNonBlockingSnapshotReads)
        {
            // Under snapshot reads (PostgreSQL and SQL Server RCSI), delete's initial membership lookup sees only the
            // committed ordinary row. Commit the workflow enqueue right before ExecuteDeleteAsync runs so the test
            // proves the newly committed workflow root is never deleted without locking its instance first.
            var provider = (RelationalJobPersistenceProvider)host.Persistence;
            provider.OnTreeDeleteBeforeFirstDelete = async () =>
            {
                allowCommit.TrySetResult();
                await enqueueTask.ConfigureAwait(false);
            };
            try
            {
                var removed = await host.Persistence.RemoveTimeJobsAsync([ordinaryId, wfId], ct);
                removed.Should().Be(1, "only the already-visible ordinary job may be deleted");
            }
            finally
            {
                provider.OnTreeDeleteBeforeFirstDelete = null;
                allowCommit.TrySetResult();
            }
        }
        else
        {
            // Under SQL Server default Read Committed locking, delete's membership lookup waits on the uncommitted
            // insert lock until commit, then locks the instance and refuses deletion of the Running workflow.
            var deleteTask = Task.Run(() => host.Persistence.RemoveTimeJobsAsync([wfId], ct), ct);
            allowCommit.TrySetResult();
            await enqueueTask;

            var act = () => deleteTask;
            await act.Should().ThrowAsync<InvalidOperationException>();
            (await host.Persistence.RemoveTimeJobsAsync([ordinaryId], ct)).Should().Be(1);
        }

        (await fixture.CountTimeJobsAsync(ct)).Should().Be(2, "root and hidden completion row must survive");
        var run = await host.Scheduler.GetWorkflowAsync(wfId, ct);
        run.Should().NotBeNull();
        run!.Status.Should().Be(JobWorkflowStatus.Running);
        run.Name.Should().Be("uow-delete-race");
    }

    [Fact]
    public virtual async Task fully_filtered_run_only_host_still_completes_workflows()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "wf-runonly",
            configureJobs: jobs =>
            {
                jobs.AddModule<WorkflowInstanceTestModule>();
                jobs.RunOnly(WorkflowInstanceTestModule.UnrelatedFunction);
                jobs.ConfigureScheduler(s => s.FallbackIntervalChecker = TimeSpan.FromMilliseconds(200));
            },
            runBackgroundServices: true,
            cancellationToken: ct
        );

        var wfId = await host.Scheduler.EnqueueAsync(
            JobWorkflow.Start(new WorkflowStepArgs("runonly", "r")).Build(),
            ct
        );
        (await host.Scheduler.CancelWorkflowAsync(wfId, ct)).Should().BeTrue();

        var finished = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
            host.Scheduler,
            wfId,
            _WaitBudget,
            ct
        );
        finished.Status.Should().Be(JobWorkflowStatus.Cancelled);
    }

    [Fact]
    public virtual async Task tenant_access_rules_apply_to_get_and_cancel_workflow()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "wf-tenant",
            configureServices: services =>
            {
                services.Configure<JobsTenancyOptions>(options =>
                {
                    options.PropagateTenant = true;
                    options.RejectCrossTenantEnqueue = true;
                });
            },
            configureJobs: jobs => jobs.AddModule<WorkflowInstanceTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        await JobsWorkflowInstanceScenarios.TenantAccessRulesApplyToGetAndCancelWorkflowAsync(host.Services, ct);
    }

    private Task<StartedJobsHost> _StartLiveHostAsync(string nodeId, CancellationToken ct) =>
        fixture.StartHostAsync(
            nodeId,
            configureJobs: jobs =>
            {
                jobs.AddModule<WorkflowInstanceTestModule>();
                jobs.ConfigureScheduler(scheduler =>
                {
                    scheduler.CancellationObservationInterval = TimeSpan.FromMilliseconds(50);
                    scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(250);
                });
            },
            runBackgroundServices: true,
            cancellationToken: ct
        );

    private Task<StartedJobsHost> _StartStoppedHostAsync(string nodeId, CancellationToken ct) =>
        fixture.StartHostAsync(
            nodeId,
            configureJobs: jobs => jobs.AddModule<WorkflowInstanceTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

    private static async Task _CompleteRowAsync(
        IJobPersistenceProvider store,
        TimeJobEntity row,
        JobStatus status,
        CancellationToken ct
    )
    {
        var state = new JobExecutionState
        {
            JobId = row.Id,
            FunctionName = row.Function,
            ClaimOwner = row.Lease.Holder!,
            ClaimGeneration = row.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, status);
        (await store.UpdateTimeJobAsync(state, ct)).Should().Be(1);
    }

    private static async Task<JobWorkflowStatus> _DriveCompletionAsync(
        IJobPersistenceProvider store,
        Guid wfId,
        CancellationToken ct
    )
    {
        await store.ReleaseWorkflowCompletionAsync(wfId, ct);
        var claimed = await JobsScenarioClaims.ClaimDueAsync(
            store,
            x => x.WorkflowId == wfId && JobContract.IsWorkflowCompletionFunction(x.Function),
            ct
        );
        var result = await store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(claimed.Id, claimed.Lease.Generation),
            wfId,
            ct
        );
        result.InstanceTransitioned.Should().BeTrue();
        return result.FinalStatus!.Value;
    }

    private Task _ExpireLeaseAsync(Guid jobId, CancellationToken ct) =>
        fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"LeaseExpiresAt\" = {fixture.UtcNowOffsetSqlExpression(-60)} WHERE \"Id\" = @id;",
            ct,
            ("@id", jobId)
        );
}

/// <summary>
/// Adds the facts that need a database server: a second writer while a transaction is open, a clock of its own, command
/// events, or keyed jobs.
/// </summary>
public abstract class JobsServerWorkflowInstanceConformanceTests<TFixture>(TFixture fixture)
    : JobsWorkflowInstanceConformanceTests<TFixture>(fixture)
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual Task cancel_workflow_retries_on_database_deadlock_and_succeeds() =>
        VerifyCancelWorkflowRetriesOnDatabaseDeadlockAndSucceedsAsync();

    [Fact]
    public virtual Task concurrent_delete_does_not_remove_uncommitted_coordinated_workflow_enqueue() =>
        VerifyConcurrentDeleteDoesNotRemoveUncommittedCoordinatedWorkflowEnqueueAsync();
}
