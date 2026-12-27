// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Reflection;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

public sealed class JobsInMemoryPersistenceEdgeCaseTests : TestBase
{
    private const string _Owner = "node-a@1";
    private static readonly DateTimeOffset _Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task get_earliest_time_jobs_handles_job_scheduled_in_final_second_of_max_value()
    {
        var store = _Create(new FakeTimeProvider(_Now));
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "edge.max",
            Status = JobStatus.Idle,
            ScheduledAt = DateTimeOffset.MaxValue,
        };
        await store.AddTimeJobsAsync([job], AbortToken);

        var earliest = await store.GetEarliestTimeJobsAsync(AbortToken);

        earliest.Jobs.Should().ContainSingle(x => x.Id == job.Id);
    }

    [Theory]
    [InlineData(JobStatus.Failed)]
    [InlineData(JobStatus.Idle)]
    public async Task update_time_jobs_with_unified_context_honors_require_not_cancel_requested(JobStatus targetStatus)
    {
        var store = _Create(new FakeTimeProvider(_Now));
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "edge.cancel",
            Status = JobStatus.InProgress,
            ScheduledAt = _Now,
            CancelRequested = true,
            CancelRequestedAt = _Now,
            Lease = TestLeases.Held(_Owner, _Now.AddMinutes(5)),
        };
        await store.AddTimeJobsAsync([job], AbortToken);

        var context = new JobExecutionState
        {
            JobId = job.Id,
            FunctionName = job.Function,
            Status = targetStatus,
            ClaimOwner = _Owner,
            ClaimGeneration = 1,
            RequireNotCancelRequested = true,
        };
        context.SetProperty(x => x.Status, targetStatus);

        var updated = await store.UpdateTimeJobsWithUnifiedContextAsync(
            [JobsLeaseTables.TimeJob(job.Id, 1)],
            context,
            AbortToken
        );

        updated.Should().BeEmpty("RequireNotCancelRequested must reject unified updates to cancel-requested jobs");
        (await store.GetTimeJobByIdAsync(job.Id, AbortToken))!.Status.Should().Be(JobStatus.InProgress);
    }

    [Fact]
    public async Task update_time_jobs_rejects_invalid_new_child_attach_atomically_without_mutating_parent_or_checkpoints()
    {
        var store = _Create(new FakeTimeProvider(_Now));
        var joinId = Guid.NewGuid();
        var branch = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "fanout.branch",
            Description = "original",
            Status = JobStatus.InProgress,
            ScheduledAt = _Now.AddMinutes(5),
            Lease = TestLeases.Held(_Owner, _Now.AddMinutes(10)),
            JoinId = joinId,
        };
        var join = new TimeJobEntity
        {
            Id = joinId,
            Function = "fanout.join",
            Status = JobStatus.Idle,
            ScheduledAt = _Now.AddMinutes(10),
            JoinPolicy = JoinPolicy.AllSucceeded,
        };
        await store.AddTimeJobsAsync([branch, join], AbortToken);
        (
            await store.SaveJobCheckpointAsync(
                JobValueOwnerKind.TimeJob,
                branch.Id,
                claimGeneration: 1,
                name: "step",
                version: "1",
                payload: [1, 2, 3],
                maxKeysPerRow: 10,
                AbortToken
            )
        )
            .Should()
            .BeTrue();
        (await store.ReleaseInProgressTimeJobAsync(JobsLeaseTables.TimeJob(branch.Id, 1), AbortToken))
            .Should()
            .Be(JobStatus.Idle);

        // Attach a new child (with ParentId == null) onto an editable fan-out branch: must fail before mutating branch.
        var editedBranch = new TimeJobEntity
        {
            Id = branch.Id,
            Function = "fanout.branch.changed",
            Description = "mutated",
            Status = JobStatus.Idle,
            ScheduledAt = _Now.AddMinutes(5),
            JoinId = joinId,
            Children =
            [
                new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = "fanout.illegal-child",
                    Status = JobStatus.Idle,
                },
            ],
        };

        var act = () => store.UpdateTimeJobsAsync([editedBranch], AbortToken);
        await act.Should().ThrowAsync<InvalidOperationException>();

        var storedBranch = (await store.GetTimeJobByIdAsync(branch.Id, AbortToken))!;
        storedBranch.Description.Should().Be("original", "a rejected edit must leave the parent untouched");
        var checkpoint = await store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, branch.Id, "step", AbortToken);
        checkpoint.Should().NotBeNull("a rejected edit must not delete the parent's checkpoints");

        // Also reject a new child carrying JoinId/JoinPolicy attached under an ordinary editable stored parent.
        var ordinaryParent = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "ordinary.parent",
            Description = "before",
            Status = JobStatus.Idle,
            ScheduledAt = _Now.AddMinutes(5),
        };
        await store.AddTimeJobsAsync([ordinaryParent], AbortToken);
        var editedOrdinary = new TimeJobEntity
        {
            Id = ordinaryParent.Id,
            Function = ordinaryParent.Function,
            Description = "after",
            Status = JobStatus.Idle,
            ScheduledAt = _Now.AddMinutes(5),
            Children =
            [
                new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = "ordinary.bad-join-child",
                    Status = JobStatus.Idle,
                    JoinPolicy = JoinPolicy.AllSucceeded,
                },
            ],
        };

        var attachJoin = () => store.UpdateTimeJobsAsync([editedOrdinary], AbortToken);
        await attachJoin.Should().ThrowAsync<InvalidOperationException>();
        (await store.GetTimeJobByIdAsync(ordinaryParent.Id, AbortToken))!.Description.Should().Be("before");
    }

    [Fact]
    public async Task settle_and_reschedule_clamp_extreme_retry_delay_to_max_value()
    {
        var store = _Create(new FakeTimeProvider(_Now));
        var job1 = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "retry.overflow.1",
            Status = JobStatus.InProgress,
            ScheduledAt = _Now,
            Lease = TestLeases.Held(_Owner, _Now.AddMinutes(5)),
            OnNodeDeath = NodeDeathPolicy.Retry,
        };
        var job2 = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "retry.overflow.2",
            Status = JobStatus.InProgress,
            ScheduledAt = _Now,
            Lease = TestLeases.Held(_Owner, _Now.AddMinutes(5)),
            OnNodeDeath = NodeDeathPolicy.Retry,
        };
        await store.AddTimeJobsAsync([job1, job2], AbortToken);

        var status1 = await store.RescheduleTimeJobRetryAsync(
            JobsLeaseTables.TimeJob(job1.Id, 1),
            retryCount: 1,
            retryAfter: TimeSpan.MaxValue,
            AbortToken
        );
        var status2 = await store.SettleInterruptedTimeJobAsync(
            JobsLeaseTables.TimeJob(job2.Id, 1),
            reason: "host shutdown",
            retryAfter: TimeSpan.MaxValue,
            AbortToken
        );

        status1.Should().Be(JobStatus.Idle);
        status2.Should().Be(JobStatus.Idle);
        (await store.GetTimeJobByIdAsync(job1.Id, AbortToken))!.ScheduledAt.Should().Be(DateTimeOffset.MaxValue);
        (await store.GetTimeJobByIdAsync(job2.Id, AbortToken))!.ScheduledAt.Should().Be(DateTimeOffset.MaxValue);
    }

    [Fact]
    public async Task reclaim_and_dead_node_clamp_undo_retry_scheduled_at_near_max_value()
    {
        var nearMax = DateTimeOffset.MaxValue.AddSeconds(-5);
        var store = _Create(new FakeTimeProvider(nearMax));

        var stalledUndo = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "undo.stalled",
            Status = JobStatus.InProgress,
            Retries = 2,
            RetryDelays = [TimeSpan.FromHours(1)],
            ScheduledAt = nearMax.AddMinutes(-10),
            AttemptStartedAt = nearMax.AddMinutes(-10),
            CompensationForStepId = Guid.NewGuid(),
            CompensationAttemptTimeoutTicks = TimeSpan.FromMinutes(1).Ticks,
            Lease = TestLeases.Held(_Owner, nearMax.AddMinutes(-1)),
        };
        var deadNodeUndo = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "undo.dead",
            Status = JobStatus.InProgress,
            Retries = 2,
            RetryDelays = [TimeSpan.FromHours(1)],
            ScheduledAt = nearMax.AddMinutes(-10),
            AttemptStartedAt = nearMax.AddMinutes(-10),
            CompensationForStepId = Guid.NewGuid(),
            CompensationAttemptTimeoutTicks = TimeSpan.FromMinutes(1).Ticks,
            Lease = TestLeases.Held("dead-node@1", nearMax.AddMinutes(-1)),
        };
        var rows =
            (ConcurrentDictionary<Guid, TimeJobEntity>)
                typeof(JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>)
                    .GetField("_timeJobs", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
                    .GetValue(store)!;
        rows[stalledUndo.Id] = stalledUndo;
        rows[deadNodeUndo.Id] = deadNodeUndo;

        var deadCounts = await store.ReleaseDeadNodeTimeJobResourcesAsync("dead-node@1", AbortToken);
        deadCounts.Released.Should().Be(1);
        (await store.GetTimeJobByIdAsync(deadNodeUndo.Id, AbortToken))!
            .ScheduledAt.Should()
            .Be(DateTimeOffset.MaxValue);

        var stalledCounts = await store.ReclaimStalledTimeJobsAsync(AbortToken);
        stalledCounts.Released.Should().Be(1);
        (await store.GetTimeJobByIdAsync(stalledUndo.Id, AbortToken))!.ScheduledAt.Should().Be(DateTimeOffset.MaxValue);
    }

    [Fact]
    public async Task defer_stale_fingerprint_definition_clamps_backoff_without_overflow_for_large_maximum_delay()
    {
        var store = _Create(new FakeTimeProvider(_Now));
        var definition = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.fingerprint",
            Expression = "0 * * * * *",
            ScheduleRevision = 1,
            ReconciledThrough = _Now,
            EvaluationFingerprint = "fp-1",
            FingerprintFailureCount = 25,
        };
        await store.InsertCronJobsAsync([definition], AbortToken);

        var deferred = await store.DeferStaleFingerprintDefinitionAsync(
            new CronFingerprintDeferRequest
            {
                CronJobId = definition.Id,
                ExpectedScheduleRevision = 1,
                ObservedReconciledThrough = _Now,
                ObservedEvaluationFingerprint = "fp-1",
                InitialDelay = TimeSpan.FromDays(10),
                MaximumDelay = TimeSpan.MaxValue,
            },
            AbortToken
        );

        deferred.Should().BeTrue();
        var stored = (await store.GetCronJobByIdAsync(definition.Id, AbortToken))!;
        stored.FingerprintFailureCount.Should().Be(26);
        stored.FingerprintRetryAfter.Should().NotBeNull();
        stored.FingerprintRetryAfter!.Value.Should().BeAfter(_Now);
    }

    [Fact]
    public async Task paginated_queries_return_empty_page_without_overflow_when_offset_exceeds_int_max()
    {
        var store = _Create(new FakeTimeProvider(_Now));
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "page.time",
            Status = JobStatus.Idle,
            ScheduledAt = _Now,
        };
        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "page.cron",
            Expression = "0 * * * * *",
            CreatedAt = _Now,
        };
        var occurrence = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            CronJob = cron,
            Function = cron.Function,
            ScheduledAt = _Now,
            Status = JobStatus.Idle,
            CreatedAt = _Now,
        };
        await store.AddTimeJobsAsync([job], AbortToken);
        await store.InsertCronJobsAsync([cron], AbortToken);
        await store.InsertCronJobOccurrencesAsync([occurrence], AbortToken);

        // (3_000_000 - 1) * 1000 overflows signed 32-bit int to a negative number.
        const int overflowPage = 3_000_000;
        const int pageSize = 1_000;

        var timePage = await store.GetTimeJobsPaginatedAsync(null, overflowPage, pageSize, AbortToken);
        var cronPage = await store.GetCronJobsPaginatedAsync(null, overflowPage, pageSize, AbortToken);
        var occurrencePage = await store.GetAllCronJobOccurrencesPaginatedAsync(
            null,
            overflowPage,
            pageSize,
            AbortToken
        );

        timePage.TotalCount.Should().Be(1);
        timePage.Items.Should().BeEmpty("an overflowing page offset must not wrap to a negative Skip");
        cronPage.TotalCount.Should().Be(1);
        cronPage.Items.Should().BeEmpty();
        occurrencePage.TotalCount.Should().Be(1);
        occurrencePage.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task parent_gate_does_not_bypass_unarmed_workflow_wait_while_parent_is_not_terminal()
    {
        var store = _Create(new FakeTimeProvider(_Now));
        var workflowId = Guid.NewGuid();
        var parent = new TimeJobEntity
        {
            Id = workflowId,
            WorkflowId = workflowId,
            Function = "wf.parent",
            Status = JobStatus.Idle,
            ScheduledAt = _Now.AddHours(1),
            CreatedAt = _Now,
            UpdatedAt = _Now,
        };
        var wait = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            ParentId = parent.Id,
            WorkflowId = workflowId,
            Function = JobContract.WorkflowWaitFunction,
            Status = JobStatus.Idle,
            RunCondition = RunCondition.OnSuccess,
            ScheduledAt = null,
            SignalName = "approval",
            SignalVersion = "1",
            SignalOccurrence = "occ-1",
            WaitTimeoutTicks = TimeSpan.FromMinutes(10).Ticks,
            CreatedAt = _Now,
            UpdatedAt = _Now,
        };
        parent.Children.Add(wait);
        var completion = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            WorkflowId = workflowId,
            Function = JobContract.WorkflowCompletionFunction,
            Status = JobStatus.Idle,
            ScheduledAt = _Now.AddHours(2),
            CreatedAt = _Now,
            UpdatedAt = _Now,
        };
        var instance = new JobWorkflowInstanceEntity
        {
            Id = workflowId,
            RootFunction = parent.Function,
            Status = JobWorkflowStatus.Running,
            CreatedAt = _Now,
        };
        await store.AddWorkflowAsync(
            instance,
            parent,
            completion,
            [],
            deadlineDuration: null,
            seeder: null,
            AbortToken
        );

        var parentGate = typeof(JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>).GetMethod(
            "_ParentGateAllowsClaim",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly
        )!;
        var allowed = (bool)parentGate.Invoke(store, [wait])!;

        allowed
            .Should()
            .BeFalse("an unarmed workflow wait must stay gated until its parent reaches a matching terminal state");
    }

    private static JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> _Create(TimeProvider clock)
    {
        var services = new ServiceCollection();
        services.AddSingleton(clock);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = _Owner, LeaseDuration = TimeSpan.FromMinutes(5) });

        return new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(services.BuildServiceProvider());
    }
}
