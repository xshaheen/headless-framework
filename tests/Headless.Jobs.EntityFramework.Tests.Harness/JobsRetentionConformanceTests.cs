// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Runs the retention scenarios on a relational store.</summary>
public abstract class JobsRetentionConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    protected TFixture Fixture => fixture;

    [Fact]
    public virtual Task a_finished_job_is_deleted_past_the_window_of_its_own_status() =>
        _RunAsync(JobsRetentionScenarios.DeletesEachStatusPastItsOwnWindowAsync);

    [Fact]
    public virtual Task a_status_without_a_window_is_kept() =>
        _RunAsync(JobsRetentionScenarios.KeepsAStatusWithoutAWindowAsync);

    [Fact]
    public virtual Task a_purge_is_bounded_and_deletes_the_oldest_jobs_first() =>
        _RunAsync(JobsRetentionScenarios.DeletesInBoundedBatchesAsync);

    [Fact]
    public virtual Task a_chain_is_deleted_whole_or_not_at_all() =>
        _RunAsync(JobsRetentionScenarios.DeletesAChainWholeOrNotAtAllAsync);

    [Fact]
    public virtual Task a_chain_that_must_stay_does_not_block_the_jobs_behind_it() =>
        _RunAsync(JobsRetentionScenarios.ReachesExpiredJobsBehindChainsItMustKeepAsync);

    [Fact]
    public virtual Task an_occurrence_is_kept_while_it_is_the_last_run_or_unreconciled() =>
        _RunAsync(JobsRetentionScenarios.DeletesOccurrencesButKeepsTheLastRunAndTheUnreconciledOnesAsync);

    [Fact]
    public virtual Task an_occurrence_is_held_to_its_own_window_when_one_is_set() =>
        _RunAsync(JobsRetentionScenarios.HoldsOccurrencesToTheirOwnWindowsAsync);

    [Fact]
    public virtual Task an_occurrence_without_its_own_window_follows_the_general_one() =>
        _RunAsync(JobsRetentionScenarios.AppliesTheGeneralWindowToOccurrencesWithoutTheirOwnAsync);

    [Fact]
    public virtual Task an_occurrence_purge_is_bounded() =>
        _RunAsync(JobsRetentionScenarios.DeletesOccurrencesInBoundedBatchesAsync);

    [Fact]
    public virtual Task a_keyed_job_is_kept() => _RunAsync(JobsRetentionScenarios.KeepsKeyedJobsAsync);

    [Fact]
    public virtual Task a_workflow_job_is_kept() => _RunAsync(JobsRetentionScenarios.KeepsWorkflowJobsAsync);

    [Fact]
    public virtual Task a_purged_job_takes_its_attempts_and_checkpoint_with_it() =>
        _RunAsync(JobsRetentionScenarios.DeletesAttemptsAndCheckpointsWithTheirJobAsync);

    [Fact]
    public virtual Task expired_workflows_are_deleted_in_final_statuses_only() =>
        _RunWorkflowAsync(
            JobsWorkflowRetentionScenarios.DeletesEachFinalStatusPastExpiryAndKeepsUnexpiredAndNonFinalAsync
        );

    [Fact]
    public virtual Task a_purged_workflow_deletes_all_owned_rows_and_keeps_signal_tombstones() =>
        _RunWorkflowAsync(JobsWorkflowRetentionScenarios.DeletesAllOwnedRowsAndPreservesSignalTombstonesAsync);

    [Fact]
    public virtual Task expired_workflows_are_purged_in_bounded_batches_oldest_first() =>
        _RunWorkflowAsync(JobsWorkflowRetentionScenarios.DeletesExpiredWorkflowsInBoundedBatchesOldestFirstAsync);

    [Fact]
    public virtual Task an_unpurgeable_workflow_does_not_block_later_expired_workflows() =>
        _RunWorkflowAsync(JobsWorkflowRetentionScenarios.UnpurgeableWorkflowDoesNotBlockLaterExpiredWorkflowsAsync);

    [Fact]
    public virtual Task workflow_purge_survives_concurrent_nodes_manual_delete_and_repair() =>
        _RunWorkflowAsync(JobsWorkflowRetentionScenarios.SurvivesConcurrentPurgeNodesManualDeleteAndRepairAsync);

    [Fact]
    public virtual async Task a_workflow_that_fails_to_delete_does_not_block_later_expired_workflows()
    {
        var faultInterceptor = new FailFirstWorkflowInstanceDelete();
        await using var host = await fixture.StartHostAsync(
            "wf-retention-fault",
            start: false,
            interceptor: faultInterceptor,
            cancellationToken: AbortToken
        );
        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        // wall-clock: the database server's clock decides what expired, and seeded ages are hours away from every window.
        var now = DateTimeOffset.UtcNow;
        var wf1Id = Guid.NewGuid();
        var wf2Id = Guid.NewGuid();

        await using (var db = await dbFactory.CreateDbContextAsync(AbortToken))
        {
            db.Set<JobWorkflowInstanceEntity>()
                .AddRange(
                    new JobWorkflowInstanceEntity
                    {
                        Id = wf1Id,
                        Name = "wf-fault-1",
                        RootFunction = "orders.start",
                        Status = JobWorkflowStatus.Succeeded,
                        RetentionSeconds = 3600,
                        CreatedAt = now.AddHours(-3),
                        CompletedAt = now.AddHours(-3),
                        PurgeAfter = now.AddHours(-2),
                        ChangedAt = now.UtcDateTime,
                    },
                    new JobWorkflowInstanceEntity
                    {
                        Id = wf2Id,
                        Name = "wf-fault-2",
                        RootFunction = "orders.start",
                        Status = JobWorkflowStatus.Succeeded,
                        RetentionSeconds = 3600,
                        CreatedAt = now.AddHours(-2),
                        CompletedAt = now.AddHours(-2),
                        PurgeAfter = now.AddHours(-1),
                        ChangedAt = now.UtcDateTime,
                    }
                );
            await db.SaveChangesAsync(AbortToken);
        }

        faultInterceptor.FailWorkflowId = wf1Id;

        var result = await host.Persistence.PurgeExpiredWorkflowsAsync(maxBatchSize: 1, AbortToken);

        faultInterceptor.Faulted.Should().BeTrue("the first expired workflow must have thrown a non-transient fault");
        result.PurgedCount.Should().Be(1);
        result.PurgedWorkflowIds.Should().Equal(wf2Id);
        (await host.Persistence.GetWorkflowAsync(wf1Id, AbortToken)).Should().NotBeNull();
        (await host.Persistence.GetWorkflowAsync(wf2Id, AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task a_workflow_purge_leaves_no_connection_open_on_a_pooled_context()
    {
        // given
        await using var host = await fixture.StartHostAsync(
            "wf-retention-connection",
            start: false,
            cancellationToken: AbortToken
        );
        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();

        // when
        await host.Persistence.PurgeExpiredWorkflowsAsync(maxBatchSize: 1, AbortToken);

        // then: the host runs no background work, so leasing this many at once reaches every context the purge returned.
        var leased = new List<JobsDbContext>();

        try
        {
            for (var i = 0; i < 8; i++)
            {
                var db = await dbFactory.CreateDbContextAsync(AbortToken);
                leased.Add(db);
                await db.Set<JobWorkflowInstanceEntity>().AnyAsync(AbortToken);
            }

            leased
                .Select(db => db.Database.GetDbConnection().State)
                .Should()
                .AllBeEquivalentTo(ConnectionState.Closed, "a query must give its connection back when it ends");
        }
        finally
        {
            foreach (var db in leased)
            {
                await db.DisposeAsync();
            }
        }
    }

    /// <summary>Throws a non-transient error when deleting the targeted workflow instance row.</summary>
    private sealed class FailFirstWorkflowInstanceDelete : DbCommandInterceptor
    {
        public Guid? FailWorkflowId { get; set; }

        public bool Faulted { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                FailWorkflowId is { } target
                && SqlStatementKind.Is(command.CommandText, "DELETE")
                && (
                    command.CommandText.Contains("workflow_instances", StringComparison.OrdinalIgnoreCase)
                    || command.CommandText.Contains("WorkflowInstances", StringComparison.OrdinalIgnoreCase)
                )
                && command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, target))
            )
            {
                Faulted = true;
                throw new InvalidOperationException("Simulated non-transient FK constraint violation.");
            }

            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public virtual async Task a_job_requeued_while_the_purge_runs_is_kept()
    {
        await using var host = await fixture.StartHostAsync("retention", start: false, cancellationToken: AbortToken);
        var job = await _AddExpiredJobAsync(host, JobStatus.Failed);
        var store = _Store(host);
        store.OnTreeDeleteBeforeFirstDelete = async () =>
            (await store.RequeueTimeJobAsync(job.Id, traceParent: null, AbortToken))
                .Should()
                .Be(JobRequeueOutcome.Requeued);

        var result = await store.PurgeFinishedJobsAsync(_Request, AbortToken);

        result.PurgedTimeJobs.Should().Be(0);
        (await store.GetTimeJobByIdAsync(job.Id, AbortToken))!.Status.Should().Be(JobStatus.Idle);
    }

    [Fact]
    public virtual async Task a_chain_that_gains_a_child_while_the_purge_runs_is_kept()
    {
        await using var host = await fixture.StartHostAsync("retention", start: false, cancellationToken: AbortToken);
        var parent = await _AddExpiredJobAsync(host, JobStatus.Succeeded);
        var child = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "billing.charge",
            Status = JobStatus.Idle,
            ParentId = parent.Id,
            RunCondition = RunCondition.OnSuccess,
            CreatedAt = parent.CreatedAt,
            UpdatedAt = parent.UpdatedAt,
        };
        var store = _Store(host);
        var attempts = 0;
        store.OnTreeDeleteBeforeFirstDelete = async () =>
        {
            if (++attempts > 1)
            {
                return;
            }

            await using var db = await host
                .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
                .CreateDbContextAsync(AbortToken);
            db.Set<TimeJobEntity>().Add(child);
            await db.SaveChangesAsync(AbortToken);
        };

        // The parent foreign key fails the first delete; the retry finds the new child and leaves the chain alone.
        var result = await store.PurgeFinishedJobsAsync(_Request, AbortToken);

        attempts.Should().Be(1);
        result.PurgedTimeJobs.Should().Be(0);
        (await fixture.CountTimeJobsAsync(AbortToken)).Should().Be(2);
    }

    [Fact]
    public virtual async Task an_occurrence_requeued_while_the_purge_runs_is_kept()
    {
        var beforeDelete = new BeforeOccurrenceDelete();
        await using var host = await fixture.StartHostAsync(
            "retention",
            start: false,
            interceptor: beforeDelete,
            cancellationToken: AbortToken
        );
        var backend = new Backend(
            fixture,
            host.Persistence,
            host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
        );
        var cronJobId = await backend.AddCronJobAsync(TimeSpan.FromMinutes(1), AbortToken);
        CronJobOccurrenceEntity<CronJobEntity>[] occurrences =
        [
            _Occurrence(cronJobId, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            _Occurrence(cronJobId, new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero)),
        ];
        await host.Persistence.InsertCronJobOccurrencesAsync(occurrences, AbortToken);
        beforeDelete.Action = async () =>
            (await host.Persistence.RequeueCronJobOccurrenceAsync(occurrences[0].Id, traceParent: null, AbortToken))
                .Should()
                .Be(JobRequeueOutcome.Requeued);

        var result = await host.Persistence.PurgeFinishedJobsAsync(_Request, AbortToken);

        beforeDelete.Action.Should().BeNull("the requeue must have run between the read and the delete");
        result.PurgedCronJobOccurrences.Should().Be(0);
        (await host.Persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronJobId, AbortToken))
            .Should()
            .HaveCount(2);
    }

    private static CronJobOccurrenceEntity<CronJobEntity> _Occurrence(Guid cronJobId, DateTimeOffset dueAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            CronJobId = cronJobId,
            Function = "report.build",
            Status = JobStatus.Failed,
            ExecutionTime = dueAt.UtcDateTime,
            ExecutedAt = dueAt,
            CreatedAt = dueAt,
            UpdatedAt = dueAt,
        };

    /// <summary>Runs an action once, right before the first statement that deletes occurrences.</summary>
    private sealed class BeforeOccurrenceDelete : DbCommandInterceptor
    {
        public Func<Task>? Action { get; set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                Action is { } action
                && SqlStatementKind.Is(command.CommandText, "DELETE")
                && command.CommandText.Contains("occurrences", StringComparison.OrdinalIgnoreCase)
            )
            {
                Action = null;
                await action();
            }

            return result;
        }
    }

    private static readonly FinishedJobPurgeRequest _Request = new()
    {
        SucceededRetention = TimeSpan.FromHours(24),
        FailedRetention = TimeSpan.FromHours(24),
        MaxBatchSize = 10,
        MaxBatches = 1,
    };

    private static JobsEfCorePersistenceProvider<JobsDbContext, TimeJobEntity, CronJobEntity> _Store(
        StartedJobsHost host
    ) => (JobsEfCorePersistenceProvider<JobsDbContext, TimeJobEntity, CronJobEntity>)host.Persistence;

    private static async Task<TimeJobEntity> _AddExpiredJobAsync(StartedJobsHost host, JobStatus status)
    {
        var finishedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "billing.charge",
            Status = status,
            ExecutionTime = finishedAt.UtcDateTime,
            ExecutedAt = finishedAt,
            CreatedAt = finishedAt,
            UpdatedAt = finishedAt,
        };
        await host.Persistence.AddTimeJobsAsync([job], AbortToken);

        return job;
    }

    private async Task _RunAsync(Func<IJobsRetentionBackend, CancellationToken, Task> scenario)
    {
        // Joined to the cluster, so a scenario can claim a job; the host runs no background loop that would claim one.
        await using var host = await fixture.StartHostAsync(
            "retention",
            waitForStampOwner: true,
            cancellationToken: AbortToken
        );

        await scenario(
            new Backend(
                fixture,
                host.Persistence,
                host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
            ),
            AbortToken
        );
    }

    private async Task _RunWorkflowAsync(Func<IJobsWorkflowRetentionBackend, CancellationToken, Task> scenario)
    {
        await using var host = await fixture.StartHostAsync(
            "wf-retention",
            waitForStampOwner: true,
            cancellationToken: AbortToken
        );

        await scenario(
            new Backend(
                fixture,
                host.Persistence,
                host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
            ),
            AbortToken
        );
    }

    private sealed class Backend(
        TFixture fixture,
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        IDbContextFactory<JobsDbContext> dbContextFactory
    ) : IJobsRetentionBackend, IJobsWorkflowRetentionBackend
    {
        public IJobPersistenceProvider<TimeJobEntity, CronJobEntity> Store => store;

        // wall-clock: the database server's clock decides what expired, and seeded ages are hours away from every window.
        public DateTimeOffset Now { get; } = DateTimeOffset.UtcNow;

        public bool SupportsSignals => true;

        public async Task SetWorkflowPurgeAfterAsync(
            Guid workflowId,
            DateTimeOffset? purgeAfter,
            CancellationToken cancellationToken
        )
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            await db.Set<JobWorkflowInstanceEntity>()
                .Where(x => x.Id == workflowId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.PurgeAfter, purgeAfter), cancellationToken);
        }

        public async Task MarkMemberActiveAsync(Guid workflowId, CancellationToken cancellationToken)
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var member = await db.Set<TimeJobEntity>()
                .Where(x => x.WorkflowId == workflowId && x.Function != JobContract.WorkflowCompletionFunction)
                .OrderBy(x => x.Id)
                .FirstAsync(cancellationToken);
            var expiresAt = Now.AddHours(1);
            await db.Set<TimeJobEntity>()
                .Where(x => x.Id == member.Id)
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(x => x.Status, JobStatus.InProgress)
                            .SetProperty(x => x.Lease.State, RowLeaseState.Active)
                            .SetProperty(x => x.Lease.ExpiresAt, expiresAt)
                            .SetProperty(x => x.Lease.Holder, "node-a"),
                    cancellationToken
                );
        }

        public async Task<WorkflowOwnedRowCounts> CountOwnedRowsAsync(
            Guid workflowId,
            Guid[] memberIds,
            string? signalOccurrence,
            CancellationToken cancellationToken
        )
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var instances = await db.Set<JobWorkflowInstanceEntity>()
                .CountAsync(x => x.Id == workflowId, cancellationToken);
            var timeJobs = await db.Set<TimeJobEntity>()
                .CountAsync(
                    x => x.WorkflowId == workflowId || ((IEnumerable<Guid>)memberIds).Contains(x.Id),
                    cancellationToken
                );
            var attempts = await db.Set<TimeJobAttemptEntity>()
                .CountAsync(x => ((IEnumerable<Guid>)memberIds).Contains(x.RunId), cancellationToken);
            var values = await db.Set<JobValueEntity>()
                .CountAsync(
                    x => x.OwnerKind == JobValueOwnerKind.TimeJob && ((IEnumerable<Guid>)memberIds).Contains(x.OwnerId),
                    cancellationToken
                );
            var descriptors = await db.Set<JobCompensationDescriptorEntity>()
                .CountAsync(x => x.WorkflowId == workflowId, cancellationToken);
            var events = await db.Set<JobWorkflowEventEntity>()
                .CountAsync(x => x.WorkflowId == workflowId, cancellationToken);
            var ownedSignalKeys = await db.Set<JobSignalKeyEntity>()
                .CountAsync(x => x.WorkflowId == workflowId, cancellationToken);
            var tombstones = signalOccurrence is null
                ? 0
                : await db.Set<JobSignalKeyEntity>()
                    .CountAsync(
                        x =>
                            x.Occurrence == signalOccurrence
                            && x.WorkflowId == null
                            && x.OwnerJobId == null
                            && x.TombstoneExpiresAt != null,
                        cancellationToken
                    );

            return new WorkflowOwnedRowCounts
            {
                Instances = instances,
                TimeJobs = timeJobs,
                Attempts = attempts,
                Values = values,
                Descriptors = descriptors,
                Events = events,
                OwnedSignalKeys = ownedSignalKeys,
                DetachedTombstoneSignalKeys = tombstones,
            };
        }

        public async Task AgeJobAsync(Guid jobId, TimeSpan age, CancellationToken cancellationToken)
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var job = await db.Set<TimeJobEntity>().SingleAsync(x => x.Id == jobId, cancellationToken);
            job.ExecutedAt -= age;
            await db.SaveChangesAsync(cancellationToken);
        }

        public async Task<Guid> AddCronJobAsync(TimeSpan reconciledThroughAge, CancellationToken cancellationToken)
        {
            var id = Guid.NewGuid();
            await fixture.SeedCronJobAsync(
                id,
                "report.build",
                "0 0 * * * *",
                NodeDeathPolicy.Retry,
                cancellationToken,
                reconciledThroughOffsetSeconds: -(int)reconciledThroughAge.TotalSeconds,
                nextDueOffsetSeconds: 3600
            );

            return id;
        }
    }
}
