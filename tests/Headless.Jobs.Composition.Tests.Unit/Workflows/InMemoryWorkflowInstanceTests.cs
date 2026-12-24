// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Workflows;

/// <summary>Runs the workflow instance conformance suite on the in-memory store, through real hosts.</summary>
public sealed class InMemoryWorkflowInstanceTests : TestBase
{
    private static readonly DateTimeOffset _Start = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public Task named_workflow_succeeds_and_completion_row_is_invisible() =>
        _RunLiveAsync(JobsWorkflowInstanceScenarios.NamedWorkflowSucceedsAndCompletionRowIsInvisibleAsync);

    [Fact]
    public Task catch_and_transitive_catch_recovery_end_workflow_succeeded() =>
        _RunLiveAsync(JobsWorkflowInstanceScenarios.CatchAndTransitiveCatchRecoveryEndWorkflowSucceededAsync);

    [Fact]
    public Task fan_out_join_outcomes_end_workflow_correctly() =>
        _RunLiveAsync(JobsWorkflowInstanceScenarios.FanOutJoinOutcomesEndWorkflowCorrectlyAsync);

    [Fact]
    public Task cancel_workflow_stops_running_step_and_cancels_idle_descendants() =>
        _RunLiveAsync(JobsWorkflowInstanceScenarios.CancelWorkflowStopsRunningStepAndCancelsIdleDescendantsAsync);

    [Fact]
    public Task cancel_workflow_against_stubborn_handler_still_ends_workflow_cancelled() =>
        _RunLiveAsync(
            JobsWorkflowInstanceScenarios.CancelWorkflowAgainstStubbornHandlerStillEndsWorkflowCancelledAsync
        );

    [Fact]
    public Task frozen_workflow_refuses_edits_attaches_requeue_force_delete_and_running_delete() =>
        _RunLiveAsync(
            JobsWorkflowInstanceScenarios.FrozenWorkflowRefusesEditsAttachesRequeueForceDeleteAndRunningDeleteAsync
        );

    [Fact]
    public Task cancel_before_future_root_without_release_completes_promptly() =>
        _RunLiveAsync(JobsWorkflowInstanceScenarios.CancelBeforeFutureRootWithoutReleaseCompletesPromptlyAsync);

    [Fact]
    public Task cancel_after_all_members_finished_returns_false_and_preserves_real_outcome() =>
        _RunStoppedAsync(
            JobsWorkflowInstanceScenarios.CancelAfterAllMembersFinishedReturnsFalseAndPreservesRealOutcomeAsync
        );

    [Fact]
    public Task cancel_settlement_covers_every_release_path_for_workflow_members() =>
        _RunStoppedAsync(JobsWorkflowInstanceScenarios.CancelSettlementCoversEveryReleasePathForWorkflowMembersAsync);

    [Fact]
    public async Task tenant_access_rules_apply_to_get_and_cancel_workflow()
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.Configure<JobsTenancyOptions>(options =>
                {
                    options.PropagateTenant = true;
                    options.RejectCrossTenantEnqueue = true;
                });
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<WorkflowInstanceTestModule>();
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            await JobsWorkflowInstanceScenarios.TenantAccessRulesApplyToGetAndCancelWorkflowAsync(
                host.Services,
                AbortToken
            );
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task reclaim_and_dead_node_settle_cancelled_workflow_members_across_every_policy()
    {
        var clock = new FakeTimeProvider(_Start);
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<WorkflowInstanceTestModule>();
                    jobs.ConfigureScheduler(s => s.LeaseDuration = TimeSpan.FromSeconds(10));
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

            // Test ReclaimStalledTimeJobsAsync on Retry, MarkFailed, and Skip policies with CancelRequested = true.
            var stalledWorkflows = new List<Guid>();
            foreach (var policy in new[] { NodeDeathPolicy.Retry, NodeDeathPolicy.MarkFailed, NodeDeathPolicy.Skip })
            {
                var wfId = await scheduler.EnqueueAsync(
                    JobWorkflow
                        .Start(new WorkflowStepArgs($"stalled-{policy}", "r"), new JobOptions { OnNodeDeath = policy })
                        .Build(),
                    AbortToken
                );
                var claimed = (await store.AcquireImmediateTimeJobsAsync([wfId], AbortToken)).Single();
                claimed.Status.Should().Be(JobStatus.InProgress);
                (await scheduler.CancelWorkflowAsync(wfId, AbortToken)).Should().BeTrue();
                stalledWorkflows.Add(wfId);
            }

            clock.Advance(TimeSpan.FromSeconds(30));
            var stalledCounts = await store.ReclaimStalledTimeJobsAsync(AbortToken);
            stalledCounts.Cancelled.Should().Be(3);
            stalledCounts.Released.Should().Be(0);
            stalledCounts.MarkedFailed.Should().Be(0);
            stalledCounts.Skipped.Should().Be(0);

            foreach (var wfId in stalledWorkflows)
            {
                (await store.GetTimeJobByIdAsync(wfId, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
            }

            // Test ReleaseDeadNodeTimeJobResourcesAsync on Queued + InProgress members with CancelRequested = true.
            var deadWf = await scheduler.EnqueueAsync(
                JobWorkflow
                    .Start(
                        new WorkflowStepArgs("dead-node", "r"),
                        new JobOptions { OnNodeDeath = NodeDeathPolicy.MarkFailed }
                    )
                    .Build(),
                AbortToken
            );
            var deadClaimed = (await store.AcquireImmediateTimeJobsAsync([deadWf], AbortToken)).Single();
            var owner = deadClaimed.Lease.Holder!;
            (await scheduler.CancelWorkflowAsync(deadWf, AbortToken)).Should().BeTrue();

            clock.Advance(TimeSpan.FromSeconds(30));
            var deadCounts = await store.ReleaseDeadNodeTimeJobResourcesAsync(owner, AbortToken);
            deadCounts.Cancelled.Should().Be(1);
            (await store.GetTimeJobByIdAsync(deadWf, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task fully_filtered_run_only_host_still_completes_workflows()
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<WorkflowInstanceTestModule>();
                    jobs.RunOnly(WorkflowInstanceTestModule.UnrelatedFunction);
                    jobs.ConfigureScheduler(s => s.FallbackIntervalChecker = TimeSpan.FromMilliseconds(200));
                })
            )
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

            var wfId = await scheduler.EnqueueAsync(
                JobWorkflow.Start(new WorkflowStepArgs("runonly", "r")).Build(),
                AbortToken
            );
            // Cancel the step so it finishes without needing the RunOnly host to run WorkflowStep.
            (await scheduler.CancelWorkflowAsync(wfId, AbortToken)).Should().BeTrue();

            var finished = await JobsWorkflowInstanceScenarios.WaitForWorkflowTerminalAsync(
                scheduler,
                wfId,
                TimeSpan.FromSeconds(15),
                AbortToken
            );
            finished.Status.Should().Be(JobWorkflowStatus.Cancelled);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task join_skipped_by_reclaim_after_branch_failed_ends_workflow_failed()
    {
        var clock = new FakeTimeProvider(_Start);
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<WorkflowInstanceTestModule>();
                    jobs.ConfigureScheduler(s => s.LeaseDuration = TimeSpan.FromSeconds(10));
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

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

            var wfId = await scheduler.EnqueueAsync(builder.Build(), AbortToken);

            // Finish root (Succeeded)
            var root = (await store.AcquireImmediateTimeJobsAsync([wfId], AbortToken)).Single();
            await _CompleteRowAsync(store, root, JobStatus.Succeeded, AbortToken);
            await store.ApplyParentTerminalRunConditionsAsync(root.Id, AbortToken);

            // Identify branches and join
            var rootWithChildren = (await store.GetTimeJobByIdAsync(wfId, AbortToken))!;
            var joinRow = rootWithChildren.Children.Single(x => x.JoinPolicy is not null);
            var branches = rootWithChildren.Children.Where(x => x.JoinId == joinRow.Id).ToArray();
            branches.Should().HaveCount(2);

            // Branch 1 fails, Branch 2 succeeds
            var b1 = (await store.AcquireImmediateTimeJobsAsync([branches[0].Id], AbortToken)).Single();
            var b2 = (await store.AcquireImmediateTimeJobsAsync([branches[1].Id], AbortToken)).Single();
            await _CompleteRowAsync(store, b1, JobStatus.Failed, AbortToken);
            await _CompleteRowAsync(store, b2, JobStatus.Succeeded, AbortToken);
            await store.ReleaseCompletedJoinAsync(wfId, AbortToken);

            // Join starts running, then its lease lapses -> reclaim settles it Skipped under NodeDeathPolicy.Skip
            var claimedJoin = (await store.AcquireImmediateTimeJobsAsync([joinRow.Id], AbortToken)).Single();
            claimedJoin.Status.Should().Be(JobStatus.InProgress);
            clock.Advance(TimeSpan.FromSeconds(30));
            (await store.ReclaimStalledTimeJobsAsync(AbortToken)).Skipped.Should().Be(1);
            (await store.GetTimeJobByIdAsync(joinRow.Id, AbortToken))!.Status.Should().Be(JobStatus.Skipped);

            // Now release + claim + run completion row -> skipped join speaks for nothing, failed branch => Failed!
            await store.ReleaseWorkflowCompletionAsync(wfId, AbortToken);
            var completionCandidate = (await store.GetEarliestTimeJobsAsync(AbortToken)).Jobs.Single(x =>
                x.WorkflowId == wfId && JobContract.IsWorkflowCompletionFunction(x.Function)
            );
            var claimedCompletion = (
                await store.QueueTimeJobsAsync([completionCandidate], AbortToken).ToArrayAsync(AbortToken)
            ).Single();
            var result = await store.CompleteWorkflowAsync(
                JobsLeaseTables.TimeJob(claimedCompletion.Id, claimedCompletion.Lease.Generation),
                wfId,
                AbortToken
            );
            result.InstanceTransitioned.Should().BeTrue();
            result.FinalStatus.Should().Be(JobWorkflowStatus.Failed);
            (await scheduler.GetWorkflowAsync(wfId, AbortToken))!.Status.Should().Be(JobWorkflowStatus.Failed);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task lost_release_is_recovered_by_overdue_fallback_claim()
    {
        var clock = new FakeTimeProvider(_Start);
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<WorkflowInstanceTestModule>();
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

            var wfId = await scheduler.EnqueueAsync(
                JobWorkflow.Start(new WorkflowStepArgs("lost-release", "r")).Build(),
                AbortToken
            );
            var root = (await store.AcquireImmediateTimeJobsAsync([wfId], AbortToken)).Single();
            await _CompleteRowAsync(store, root, JobStatus.Succeeded, AbortToken);

            // Simulate lost post-commit ReleaseWorkflowCompletionAsync: advance clock past overdue threshold (> 1s).
            clock.Advance(TimeSpan.FromSeconds(5));
            var overdue = await store.QueueTimedOutTimeJobsAsync(AbortToken).ToArrayAsync(AbortToken);
            var completion = overdue
                .Should()
                .ContainSingle(x => x.WorkflowId == wfId && JobContract.IsWorkflowCompletionFunction(x.Function))
                .Subject;

            var completed = await store.CompleteWorkflowAsync(
                JobsLeaseTables.TimeJob(completion.Id, completion.Lease.Generation),
                wfId,
                AbortToken
            );
            completed.InstanceTransitioned.Should().BeTrue();
            completed.FinalStatus.Should().Be(JobWorkflowStatus.Succeeded);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task last_member_stranded_untimed_child_settled_by_reclaim_completes_workflow()
    {
        var clock = new FakeTimeProvider(_Start);
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<WorkflowInstanceTestModule>();
                    jobs.ConfigureScheduler(s => s.LeaseDuration = TimeSpan.FromSeconds(10));
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();
            var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

            // 1. Mismatched untimed child stranded Idle after parent Succeeded -> reclaim skips it -> workflow ends Succeeded.
            var mismatchedBuilder = JobWorkflow.Start(new WorkflowStepArgs("stranded-skip", "root"));
            mismatchedBuilder.Root.Catch(new WorkflowStepArgs("stranded-skip", "catch"));
            var wfSkip = await scheduler.EnqueueAsync(mismatchedBuilder.Build(), AbortToken);

            var peek1 = (await store.GetEarliestTimeJobsAsync(AbortToken)).Jobs.Single(x => x.Id == wfSkip);
            var claimed1 = (await store.QueueTimeJobsAsync([peek1], AbortToken).ToArrayAsync(AbortToken)).Single();
            var strandedCatch = claimed1.Children.Single();
            await _CompleteRowAsync(store, claimed1, JobStatus.InProgress, AbortToken);
            await _CompleteRowAsync(store, claimed1, JobStatus.Succeeded, AbortToken);

            // Advance past lease duration while owner stays alive (no executor skip write ran).
            clock.Advance(TimeSpan.FromSeconds(15));
            (await store.GetEarliestTimeJobsAsync(AbortToken))
                .Jobs.Should()
                .NotContain(x => x.WorkflowId == wfSkip && JobContract.IsWorkflowCompletionFunction(x.Function));

            await store.ReclaimStalledTimeJobsAsync(AbortToken);
            await store.ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken);

            (await store.GetTimeJobByIdAsync(strandedCatch.Id, AbortToken))!.Status.Should().Be(JobStatus.Skipped);

            await store.ReleaseWorkflowCompletionAsync(wfSkip, AbortToken);
            var comp1Candidate = (await store.GetEarliestTimeJobsAsync(AbortToken)).Jobs.Single(x =>
                x.WorkflowId == wfSkip && JobContract.IsWorkflowCompletionFunction(x.Function)
            );
            var comp1 = (
                await store.QueueTimeJobsAsync([comp1Candidate], AbortToken).ToArrayAsync(AbortToken)
            ).Single();
            var res1 = await store.CompleteWorkflowAsync(
                JobsLeaseTables.TimeJob(comp1.Id, comp1.Lease.Generation),
                wfSkip,
                AbortToken
            );
            res1.InstanceTransitioned.Should().BeTrue();
            res1.FinalStatus.Should().Be(JobWorkflowStatus.Succeeded);

            // 2. Matching untimed child stranded Idle after parent Succeeded -> reclaim promotes it -> runs -> workflow ends Succeeded.
            var matchingBuilder = JobWorkflow.Start(new WorkflowStepArgs("stranded-run", "root"));
            matchingBuilder.Root.Then(new WorkflowStepArgs("stranded-run", "next"));
            var wfRun = await scheduler.EnqueueAsync(matchingBuilder.Build(), AbortToken);

            var peek2 = (await store.GetEarliestTimeJobsAsync(AbortToken)).Jobs.Single(x => x.Id == wfRun);
            var claimed2 = (await store.QueueTimeJobsAsync([peek2], AbortToken).ToArrayAsync(AbortToken)).Single();
            var strandedNext = claimed2.Children.Single();
            await _CompleteRowAsync(store, claimed2, JobStatus.InProgress, AbortToken);
            await _CompleteRowAsync(store, claimed2, JobStatus.Succeeded, AbortToken);

            clock.Advance(TimeSpan.FromSeconds(15));
            await store.ReclaimStalledTimeJobsAsync(AbortToken);
            await store.ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken);

            var nextClaimed = (await store.AcquireImmediateTimeJobsAsync([strandedNext.Id], AbortToken)).Single();
            await _CompleteRowAsync(store, nextClaimed, JobStatus.Succeeded, AbortToken);

            await store.ReleaseWorkflowCompletionAsync(wfRun, AbortToken);
            var comp2Candidate = (await store.GetEarliestTimeJobsAsync(AbortToken)).Jobs.Single(x =>
                x.WorkflowId == wfRun && JobContract.IsWorkflowCompletionFunction(x.Function)
            );
            var comp2 = (
                await store.QueueTimeJobsAsync([comp2Candidate], AbortToken).ToArrayAsync(AbortToken)
            ).Single();
            var res2 = await store.CompleteWorkflowAsync(
                JobsLeaseTables.TimeJob(comp2.Id, comp2.Lease.Generation),
                wfRun,
                AbortToken
            );
            res2.InstanceTransitioned.Should().BeTrue();
            res2.FinalStatus.Should().Be(JobWorkflowStatus.Succeeded);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private static async Task _CompleteRowAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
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

    private async Task _RunLiveAsync(Func<IServiceProvider, CancellationToken, Task> scenario)
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
                services.AddHeadlessJobs(jobs =>
                    jobs.AddModule<WorkflowInstanceTestModule>()
                        .ConfigureScheduler(scheduler =>
                        {
                            scheduler.CancellationObservationInterval = TimeSpan.FromMilliseconds(50);
                            scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(200);
                        })
                )
            )
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            await scenario(host.Services, AbortToken);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private async Task _RunStoppedAsync(Func<IServiceProvider, CancellationToken, Task> scenario)
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
                services.AddHeadlessJobs(jobs =>
                {
                    jobs.AddModule<WorkflowInstanceTestModule>();
                    jobs.DisableBackgroundServices();
                })
            )
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            await scenario(host.Services, AbortToken);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }
}
