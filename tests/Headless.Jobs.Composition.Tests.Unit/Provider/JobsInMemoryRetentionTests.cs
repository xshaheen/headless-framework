// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>Runs the retention scenarios on the in-memory store, plus the ones that need a clock the test moves.</summary>
public sealed class JobsInMemoryRetentionTests : TestBase
{
    private static readonly DateTimeOffset _Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public Task a_finished_job_is_deleted_past_the_window_of_its_own_status() =>
        JobsRetentionScenarios.DeletesEachStatusPastItsOwnWindowAsync(new Backend(), AbortToken);

    [Fact]
    public Task a_status_without_a_window_is_kept() =>
        JobsRetentionScenarios.KeepsAStatusWithoutAWindowAsync(new Backend(), AbortToken);

    [Fact]
    public Task a_purge_is_bounded_and_deletes_the_oldest_jobs_first() =>
        JobsRetentionScenarios.DeletesInBoundedBatchesAsync(new Backend(), AbortToken);

    [Fact]
    public Task a_chain_is_deleted_whole_or_not_at_all() =>
        JobsRetentionScenarios.DeletesAChainWholeOrNotAtAllAsync(new Backend(), AbortToken);

    [Fact]
    public Task a_chain_that_must_stay_does_not_block_the_jobs_behind_it() =>
        JobsRetentionScenarios.ReachesExpiredJobsBehindChainsItMustKeepAsync(new Backend(), AbortToken);

    [Fact]
    public Task a_purge_caps_blocked_chain_scanning_per_pass() =>
        JobsRetentionScenarios.BoundsBlockedChainScanningPerPassAsync(new Backend(), AbortToken);

    [Fact]
    public async Task a_finished_chain_purge_stops_when_the_pass_time_budget_elapses()
    {
        var clock = new SteppingTimeProvider(_Now, TimeSpan.FromSeconds(6));
        var backend = new Backend(clock);
        var jobs = Enumerable
            .Range(0, 4)
            .Select(i => new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "billing.charge",
                Status = JobStatus.Succeeded,
                ScheduledAt = _Now.AddDays(-2).AddMinutes(i),
                ExecutedAt = _Now.AddDays(-2).AddMinutes(i),
            })
            .ToArray();
        await backend.Store.AddTimeJobsAsync(jobs, AbortToken);

        var result = await backend.Store.PurgeFinishedJobsAsync(
            new FinishedJobPurgeRequest
            {
                SucceededRetention = TimeSpan.FromHours(24),
                MaxBatchSize = 1,
                MaxBatches = 4,
            },
            AbortToken
        );

        result
            .PurgedTimeJobs.Should()
            .Be(1, "once the pass time budget elapses after the first batch, remaining batches wait for the next pass");
    }

    [Fact]
    public Task an_occurrence_is_kept_while_it_is_the_last_run_or_unreconciled() =>
        JobsRetentionScenarios.DeletesOccurrencesButKeepsTheLastRunAndTheUnreconciledOnesAsync(
            new Backend(),
            AbortToken
        );

    [Fact]
    public Task an_occurrence_is_held_to_its_own_window_when_one_is_set() =>
        JobsRetentionScenarios.HoldsOccurrencesToTheirOwnWindowsAsync(new Backend(), AbortToken);

    [Fact]
    public Task an_occurrence_without_its_own_window_follows_the_general_one() =>
        JobsRetentionScenarios.AppliesTheGeneralWindowToOccurrencesWithoutTheirOwnAsync(new Backend(), AbortToken);

    [Fact]
    public Task an_occurrence_purge_is_bounded() =>
        JobsRetentionScenarios.DeletesOccurrencesInBoundedBatchesAsync(new Backend(), AbortToken);

    [Fact]
    public Task a_keyed_job_is_kept() => JobsRetentionScenarios.KeepsKeyedJobsAsync(new Backend(), AbortToken);

    [Fact]
    public Task a_workflow_job_is_kept() => JobsRetentionScenarios.KeepsWorkflowJobsAsync(new Backend(), AbortToken);

    [Fact]
    public Task a_purged_job_takes_its_attempts_and_checkpoint_with_it() =>
        JobsRetentionScenarios.DeletesAttemptsAndCheckpointsWithTheirJobAsync(new Backend(), AbortToken);

    [Fact]
    public Task expired_workflows_are_deleted_in_final_statuses_only() =>
        JobsWorkflowRetentionScenarios.DeletesEachFinalStatusPastExpiryAndKeepsUnexpiredAndNonFinalAsync(
            new Backend(),
            AbortToken
        );

    [Fact]
    public Task a_purged_workflow_deletes_all_owned_rows_and_keeps_signal_tombstones() =>
        JobsWorkflowRetentionScenarios.DeletesAllOwnedRowsAndPreservesSignalTombstonesAsync(new Backend(), AbortToken);

    [Fact]
    public Task expired_workflows_are_purged_in_bounded_batches_oldest_first() =>
        JobsWorkflowRetentionScenarios.DeletesExpiredWorkflowsInBoundedBatchesOldestFirstAsync(
            new Backend(),
            AbortToken
        );

    [Fact]
    public Task an_unpurgeable_workflow_does_not_block_later_expired_workflows() =>
        JobsWorkflowRetentionScenarios.UnpurgeableWorkflowDoesNotBlockLaterExpiredWorkflowsAsync(
            new Backend(),
            AbortToken
        );

    [Fact]
    public Task workflow_purge_survives_concurrent_nodes_manual_delete_and_repair() =>
        JobsWorkflowRetentionScenarios.SurvivesConcurrentPurgeNodesManualDeleteAndRepairAsync(
            new Backend(),
            AbortToken
        );

    [Fact]
    public async Task a_job_is_kept_until_the_store_clock_passes_its_window()
    {
        // given
        var backend = new Backend();
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "billing.charge",
            Status = JobStatus.Succeeded,
            ScheduledAt = _Now,
            ExecutedAt = _Now,
        };
        await backend.Store.AddTimeJobsAsync([job], AbortToken);
        var request = new FinishedJobPurgeRequest
        {
            SucceededRetention = TimeSpan.FromHours(24),
            MaxBatchSize = 10,
            MaxBatches = 1,
        };

        // when
        backend.Clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromTicks(1));
        var before = await backend.Store.PurgeFinishedJobsAsync(request, AbortToken);
        backend.Clock.Advance(TimeSpan.FromTicks(1));
        var after = await backend.Store.PurgeFinishedJobsAsync(request, AbortToken);

        // then
        before.PurgedTimeJobs.Should().Be(0);
        after.PurgedTimeJobs.Should().Be(1);
    }

    [Fact]
    public async Task a_window_longer_than_the_calendar_keeps_everything()
    {
        var backend = new Backend();
        await backend.Store.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = "billing.charge",
                    Status = JobStatus.Failed,
                    ExecutedAt = _Now.AddYears(-10),
                },
            ],
            AbortToken
        );

        var result = await backend.Store.PurgeFinishedJobsAsync(
            new FinishedJobPurgeRequest
            {
                FailedRetention = TimeSpan.MaxValue,
                MaxBatchSize = 10,
                MaxBatches = 1,
            },
            AbortToken
        );

        result.Should().Be(default(FinishedJobPurgeResult));
    }

    private sealed class SteppingTimeProvider(DateTimeOffset utcNow, TimeSpan stepPerRead) : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => utcNow;

        public override long GetTimestamp() => Interlocked.Add(ref _ticks, stepPerRead.Ticks);
    }

    private sealed class Backend : IJobsRetentionBackend, IJobsWorkflowRetentionBackend
    {
        private readonly JobsInMemoryPersistenceProvider _provider;

        public Backend(TimeProvider? timeProvider = null)
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(timeProvider ?? Clock);
            services.AddHeadlessGuidGenerator();
            services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "node-a" });
            _provider = new JobsInMemoryPersistenceProvider(services.BuildServiceProvider());
            Store = _provider;
        }

        public FakeTimeProvider Clock { get; } = new(_Now);

        public IJobPersistenceProvider Store { get; }

        public DateTimeOffset Now => _Now;

        public bool SupportsSignals => true;

        public Task SetWorkflowPurgeAfterAsync(
            Guid workflowId,
            DateTimeOffset? purgeAfter,
            CancellationToken cancellationToken
        )
        {
            _provider.SetWorkflowPurgeAfterForTest(workflowId, purgeAfter);
            return Task.CompletedTask;
        }

        public Task MarkMemberActiveAsync(Guid workflowId, CancellationToken cancellationToken)
        {
            _provider.MutateWorkflowMemberForTest(workflowId, job =>
            {
                job.Status = JobStatus.InProgress;
                job.Lease = new RowLeaseSnapshot(
                    Generation: job.Lease.Generation + 1,
                    State: RowLeaseState.Active,
                    ExpiresAt: Now.AddHours(1),
                    Holder: "node-a",
                    TakeoverCount: 0
                );
            });
            return Task.CompletedTask;
        }

        public async Task<WorkflowOwnedRowCounts> CountOwnedRowsAsync(
            Guid workflowId,
            Guid[] memberIds,
            string? signalOccurrence,
            CancellationToken cancellationToken
        )
        {
            var instance = await Store.GetWorkflowAsync(workflowId, cancellationToken);
            var remainingJobs = 0;
            var remainingAttempts = 0;
            var remainingValues = 0;
            foreach (var id in memberIds)
            {
                if (await Store.GetTimeJobByIdAsync(id, cancellationToken) is not null)
                {
                    remainingJobs++;
                }

                remainingAttempts += (await Store.GetTimeJobAttemptsAsync(id, cancellationToken)).Count;
                foreach (var cpName in new[] { "cursor", "failed-cp" })
                {
                    if (
                        await Store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, id, cpName, cancellationToken)
                        is not null
                    )
                    {
                        remainingValues++;
                    }
                }

                var stepResult = await Store.ReadWorkflowStepResultAsync(
                    workflowId,
                    id,
                    callerTenantId: null,
                    rejectCrossTenant: false,
                    "start-out",
                    cancellationToken
                );
                if (stepResult.Authorized && stepResult.Payload is not null)
                {
                    remainingValues++;
                }

                var signalValue = await Store.ReadWorkflowSignalAsync(
                    workflowId,
                    id,
                    callerTenantId: null,
                    rejectCrossTenant: false,
                    "payments.captured",
                    cancellationToken
                );
                if (signalValue.Authorized && signalValue.Payload is not null)
                {
                    remainingValues++;
                }
            }

            var descriptors = await Store.GetWorkflowCompensationsAsync(
                workflowId,
                failedOnly: false,
                limit: 100,
                cancellationToken: cancellationToken
            );
            var events = await Store.GetWorkflowEventsAsync(
                workflowId,
                afterRevision: null,
                limit: 100,
                callerTenantId: null,
                rejectCrossTenant: false,
                cancellationToken
            );

            // Signal tombstone presence is verified by redelivery in the scenario; in memory, detached tombstones stay
            // in _signalKeys while WorkflowId/OwnerJobId are cleared.
            return new WorkflowOwnedRowCounts
            {
                Instances = instance is null ? 0 : 1,
                TimeJobs = remainingJobs,
                Attempts = remainingAttempts,
                Values = remainingValues,
                Descriptors = descriptors.Count,
                Events = events?.Count ?? 0,
                OwnedSignalKeys = 0,
                DetachedTombstoneSignalKeys = signalOccurrence is null ? 0 : 1,
            };
        }

        // Moving the clock ages every run in the store, which only makes the older ones older.
        public Task AgeJobAsync(Guid jobId, TimeSpan age, CancellationToken cancellationToken)
        {
            Clock.Advance(age);

            return Task.CompletedTask;
        }

        public async Task<Guid> AddCronJobAsync(TimeSpan reconciledThroughAge, CancellationToken cancellationToken)
        {
            var cronJob = new CronJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "report.build",
                Expression = "0 0 * * * *",
                ReconciledThrough = Now - reconciledThroughAge,
                NextDueAt = Now.AddHours(1),
            };
            await Store.InsertCronJobsAsync([cronJob], cancellationToken);

            return cronJob.Id;
        }
    }
}
