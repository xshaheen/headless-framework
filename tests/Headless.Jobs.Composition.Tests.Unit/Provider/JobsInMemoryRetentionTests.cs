// Copyright (c) Mahmoud Shaheen. All rights reserved.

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
    public async Task a_job_is_kept_until_the_store_clock_passes_its_window()
    {
        // given
        var backend = new Backend();
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "billing.charge",
            Status = JobStatus.Succeeded,
            ExecutionTime = _Now.UtcDateTime,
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

    private sealed class Backend : IJobsRetentionBackend
    {
        public Backend()
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddHeadlessGuidGenerator();
            services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "node-a" });
            Store = new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(services.BuildServiceProvider());
        }

        public FakeTimeProvider Clock { get; } = new(_Now);

        public IJobPersistenceProvider<TimeJobEntity, CronJobEntity> Store { get; }

        public DateTimeOffset Now => _Now;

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
                ReconciledThroughUtc = (Now - reconciledThroughAge).UtcDateTime,
                NextDueUtc = Now.UtcDateTime.AddHours(1),
            };
            await Store.InsertCronJobsAsync([cronJob], cancellationToken);

            return cronJob.Id;
        }
    }
}
