// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Coordination;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>
/// Runs the retention scenarios on the portable EF store over SQLite, which stores finish times as text and compares
/// them as text. SQLite does not support keyed jobs, so that scenario is left to the other stores.
/// </summary>
public sealed class JobsSqliteRetentionTests : TestBase
{
    [Fact]
    public Task a_finished_job_is_deleted_past_the_window_of_its_own_status() =>
        _RunAsync(JobsRetentionScenarios.DeletesEachStatusPastItsOwnWindowAsync);

    [Fact]
    public Task a_status_without_a_window_is_kept() =>
        _RunAsync(JobsRetentionScenarios.KeepsAStatusWithoutAWindowAsync);

    [Fact]
    public Task a_purge_is_bounded_and_deletes_the_oldest_jobs_first() =>
        _RunAsync(JobsRetentionScenarios.DeletesInBoundedBatchesAsync);

    [Fact]
    public Task a_chain_is_deleted_whole_or_not_at_all() =>
        _RunAsync(JobsRetentionScenarios.DeletesAChainWholeOrNotAtAllAsync);

    [Fact]
    public Task a_chain_that_must_stay_does_not_block_the_jobs_behind_it() =>
        _RunAsync(JobsRetentionScenarios.ReachesExpiredJobsBehindChainsItMustKeepAsync);

    [Fact]
    public Task a_purge_caps_blocked_chain_scanning_per_pass() =>
        _RunAsync(JobsRetentionScenarios.BoundsBlockedChainScanningPerPassAsync);

    [Fact]
    public Task a_finished_chain_purge_stops_when_the_pass_time_budget_elapses()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var onDelete = new OnTimeJobDelete(() => clock.Advance(TimeSpan.FromSeconds(6)));

        return _RunAsync(
            async (backend, cancellationToken) =>
            {
                var jobs = Enumerable
                    .Range(0, 4)
                    .Select(i => new TimeJobEntity
                    {
                        Id = Guid.NewGuid(),
                        Function = "billing.charge",
                        Status = JobStatus.Succeeded,
                        ScheduledAt = backend.Now.AddDays(-2).AddMinutes(i),
                        ExecutedAt = backend.Now.AddDays(-2).AddMinutes(i),
                    })
                    .ToArray();
                await backend.Store.AddTimeJobsAsync(jobs, cancellationToken);

                var result = await backend.Store.PurgeFinishedJobsAsync(
                    new FinishedJobPurgeRequest
                    {
                        SucceededRetention = TimeSpan.FromHours(24),
                        MaxBatchSize = 1,
                        MaxBatches = 4,
                    },
                    cancellationToken
                );

                result
                    .PurgedTimeJobs.Should()
                    .Be(1, "once the pass time budget elapses after the first batch, remaining batches wait");
            },
            interceptor: onDelete,
            timeProvider: clock
        );
    }

    [Fact]
    public Task an_occurrence_is_kept_while_it_is_the_last_run_or_unreconciled() =>
        _RunAsync(JobsRetentionScenarios.DeletesOccurrencesButKeepsTheLastRunAndTheUnreconciledOnesAsync);

    [Fact]
    public Task an_occurrence_is_held_to_its_own_window_when_one_is_set() =>
        _RunAsync(JobsRetentionScenarios.HoldsOccurrencesToTheirOwnWindowsAsync);

    [Fact]
    public Task an_occurrence_without_its_own_window_follows_the_general_one() =>
        _RunAsync(JobsRetentionScenarios.AppliesTheGeneralWindowToOccurrencesWithoutTheirOwnAsync);

    [Fact]
    public Task an_occurrence_purge_is_bounded() =>
        _RunAsync(JobsRetentionScenarios.DeletesOccurrencesInBoundedBatchesAsync);

    [Fact]
    public Task a_workflow_job_is_kept() => _RunAsync(JobsRetentionScenarios.KeepsWorkflowJobsAsync);

    [Fact]
    public Task a_purged_job_takes_its_attempts_and_checkpoint_with_it() =>
        _RunAsync(JobsRetentionScenarios.DeletesAttemptsAndCheckpointsWithTheirJobAsync);

    [Fact]
    public Task expired_workflows_are_deleted_in_final_statuses_only() =>
        _RunWorkflowAsync(
            JobsWorkflowRetentionScenarios.DeletesEachFinalStatusPastExpiryAndKeepsUnexpiredAndNonFinalAsync
        );

    [Fact]
    public Task a_purged_workflow_deletes_all_owned_rows_and_keeps_signal_tombstones() =>
        _RunWorkflowAsync(JobsWorkflowRetentionScenarios.DeletesAllOwnedRowsAndPreservesSignalTombstonesAsync);

    [Fact]
    public Task expired_workflows_are_purged_in_bounded_batches_oldest_first() =>
        _RunWorkflowAsync(JobsWorkflowRetentionScenarios.DeletesExpiredWorkflowsInBoundedBatchesOldestFirstAsync);

    [Fact]
    public Task an_unpurgeable_workflow_does_not_block_later_expired_workflows() =>
        _RunWorkflowAsync(JobsWorkflowRetentionScenarios.UnpurgeableWorkflowDoesNotBlockLaterExpiredWorkflowsAsync);

    [Fact]
    public Task a_workflow_purge_batch_stops_when_the_pass_time_budget_elapses()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var onDelete = new OnWorkflowInstanceDelete(() => clock.Advance(TimeSpan.FromSeconds(6)));

        return _RunWorkflowAsync(
            async (backend, cancellationToken) =>
            {
                var ids = await _SeedExpiredWorkflowsAsync(backend, count: 3, cancellationToken);

                var result = await backend.Store.PurgeExpiredWorkflowsAsync(maxBatchSize: 10, cancellationToken);

                result.PurgedCount.Should().Be(1);
                result.PurgedWorkflowIds.Should().Equal(ids[0]);
                (await backend.Store.GetWorkflowAsync(ids[0], cancellationToken)).Should().BeNull();
                (await backend.Store.GetWorkflowAsync(ids[1], cancellationToken)).Should().NotBeNull();
                (await backend.Store.GetWorkflowAsync(ids[2], cancellationToken)).Should().NotBeNull();
            },
            interceptor: onDelete,
            timeProvider: clock
        );
    }

    [Fact]
    public Task a_workflow_purge_batch_aborts_immediately_on_timeout()
    {
        var attempts = 0;
        var onDelete = new OnWorkflowInstanceDelete(() =>
        {
            attempts++;
            throw new TimeoutException("Simulated command timeout.");
        });

        return _RunWorkflowAsync(
            async (backend, cancellationToken) =>
            {
                var ids = await _SeedExpiredWorkflowsAsync(backend, count: 3, cancellationToken);

                var act = () => backend.Store.PurgeExpiredWorkflowsAsync(maxBatchSize: 10, cancellationToken);

                await act.Should().ThrowAsync<TimeoutException>();
                attempts.Should().Be(1, "a timeout must abort the pass instead of retrying every remaining candidate");
                (await backend.Store.GetWorkflowAsync(ids[0], cancellationToken)).Should().NotBeNull();
                (await backend.Store.GetWorkflowAsync(ids[1], cancellationToken)).Should().NotBeNull();
            },
            interceptor: onDelete
        );
    }

    [Fact]
    public Task a_job_that_ran_again_after_the_purge_read_it_is_kept()
    {
        var beforeTransaction = new BeforeTransaction();

        return _RunAsync(
            async (backend, cancellationToken) =>
            {
                var job = new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = "billing.charge",
                    Status = JobStatus.Failed,
                    ExecutedAt = backend.Now.AddDays(-2),
                };
                await backend.Store.AddTimeJobsAsync([job], cancellationToken);
                // Same status, new finish time: what a requeue followed by another failed run leaves behind.
                beforeTransaction.Action = () => backend.AgeJobAsync(job.Id, TimeSpan.FromDays(-2), cancellationToken);

                var result = await backend.Store.PurgeFinishedJobsAsync(
                    new FinishedJobPurgeRequest
                    {
                        FailedRetention = TimeSpan.FromDays(1),
                        MaxBatchSize = 10,
                        MaxBatches = 1,
                    },
                    cancellationToken
                );

                beforeTransaction.Action.Should().BeNull("the second run must finish between the read and the delete");
                result.PurgedTimeJobs.Should().Be(0);
                (await backend.Store.GetTimeJobByIdAsync(job.Id, cancellationToken)).Should().NotBeNull();
            },
            beforeTransaction
        );
    }

    private static void _Configure(DbContextOptionsBuilder db, SqliteConnection connection, IInterceptor? interceptor)
    {
        db.UseSqlite(connection);

        if (interceptor is not null)
        {
            db.AddInterceptors(interceptor);
        }
    }

    /// <summary>Runs an action once, right before the next transaction starts.</summary>
    private sealed class BeforeTransaction : DbTransactionInterceptor
    {
        public Func<Task>? Action { get; set; }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default
        )
        {
            if (Action is { } action)
            {
                Action = null;
                await action();
            }

            return result;
        }
    }

    private static async Task _RunAsync(
        Func<IJobsRetentionBackend, CancellationToken, Task> scenario,
        IInterceptor? interceptor = null,
        TimeProvider? timeProvider = null
    )
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<INodeMembership>());
        services.AddHeadlessJobs(jobs =>
            jobs.UseEntityFramework(ef =>
                ef.UsePortableClaims(SqliteDialect.Instance)
                    .UseJobsDbContext<JobsDbContext>(db => _Configure(db, connection, interceptor))
            )
        );
        if (timeProvider is not null)
        {
            services.AddSingleton(timeProvider);
        }

        // Replaces the coordination-backed identity, so claims do not need a joined cluster.
        services.AddSingleton<IJobsOwnerIdentity, TestOwnerIdentity>();
        await using var provider = services.BuildServiceProvider();
        await using (
            var db = await provider
                .GetRequiredService<IDbContextFactory<JobsDbContext>>()
                .CreateDbContextAsync(AbortToken)
        )
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
        }

        await scenario(
            new Backend(
                provider.GetRequiredService<IJobPersistenceProvider>(),
                provider.GetRequiredService<IDbContextFactory<JobsDbContext>>(),
                timeProvider
            ),
            AbortToken
        );
    }

    private sealed class OnTimeJobDelete(Action callback) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                command.CommandText.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("TimeJobs", StringComparison.OrdinalIgnoreCase)
            )
            {
                callback();
            }

            return ValueTask.FromResult(result);
        }
    }

    private static async Task<Guid[]> _SeedExpiredWorkflowsAsync(
        IJobsWorkflowRetentionBackend backend,
        int count,
        CancellationToken cancellationToken
    )
    {
        var ids = new Guid[count];
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid();
            ids[i] = id;
            var root = new TimeJobEntity
            {
                Id = id,
                WorkflowId = id,
                Function = "orders.start",
                Status = JobStatus.Succeeded,
                ExecutedAt = backend.Now.AddHours(-3),
                CreatedAt = backend.Now.AddHours(-3),
                UpdatedAt = backend.Now.AddHours(-3),
            };
            var completion = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                WorkflowId = id,
                Function = JobContract.WorkflowCompletionFunction,
                Status = JobStatus.Succeeded,
                ExecutedAt = backend.Now.AddHours(-3),
                CreatedAt = backend.Now.AddHours(-3),
                UpdatedAt = backend.Now.AddHours(-3),
            };
            await backend.Store.AddWorkflowAsync(
                new JobWorkflowInstanceEntity
                {
                    Id = id,
                    Name = $"wf-budget-{i}",
                    RootFunction = "orders.start",
                    Status = JobWorkflowStatus.Succeeded,
                    RetentionSeconds = 3600,
                    CreatedAt = backend.Now.AddHours(-3),
                    CompletedAt = backend.Now.AddHours(-3),
                    PurgeAfter = backend.Now.AddMinutes(-(count - i) * 10),
                    ChangedAt = backend.Now,
                },
                root,
                completion,
                [],
                deadlineDuration: null,
                seeder: null,
                cancellationToken
            );
        }

        return ids;
    }

    private sealed class OnWorkflowInstanceDelete(Action callback) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                command.CommandText.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
                && (
                    command.CommandText.Contains("WorkflowInstances", StringComparison.OrdinalIgnoreCase)
                    || command.CommandText.Contains("workflow_instances", StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                callback();
            }

            return ValueTask.FromResult(result);
        }
    }

    private static async Task _RunWorkflowAsync(
        Func<IJobsWorkflowRetentionBackend, CancellationToken, Task> scenario,
        IInterceptor? interceptor = null,
        TimeProvider? timeProvider = null
    )
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(AbortToken);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<INodeMembership>());
        services.AddHeadlessJobs(jobs =>
            jobs.UseEntityFramework(ef =>
                ef.UsePortableClaims(SqliteDialect.Instance)
                    .UseJobsDbContext<JobsDbContext>(db => _Configure(db, connection, interceptor))
            )
        );
        if (timeProvider is not null)
        {
            services.AddSingleton(timeProvider);
        }

        services.AddSingleton<IJobsOwnerIdentity, TestOwnerIdentity>();
        await using var provider = services.BuildServiceProvider();
        await using (
            var db = await provider
                .GetRequiredService<IDbContextFactory<JobsDbContext>>()
                .CreateDbContextAsync(AbortToken)
        )
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
        }

        await scenario(
            new Backend(
                provider.GetRequiredService<IJobPersistenceProvider>(),
                provider.GetRequiredService<IDbContextFactory<JobsDbContext>>(),
                timeProvider
            ),
            AbortToken
        );
    }

    private sealed class TestOwnerIdentity : IJobsOwnerIdentity
    {
        public string DisplayOwner => "node-a";

        public CancellationToken MembershipLostToken => CancellationToken.None;

        public CancellationToken GetMembershipLostToken(string? claimOwner) => MembershipLostToken;

        public ValueTask<bool> WaitForMembershipAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(false);

        public bool TryGetStampOwner([NotNullWhen(true)] out string? owner)
        {
            owner = DisplayOwner;

            return true;
        }
    }

    private sealed class Backend(
        IJobPersistenceProvider store,
        IDbContextFactory<JobsDbContext> dbContextFactory,
        TimeProvider? timeProvider = null
    ) : IJobsRetentionBackend, IJobsWorkflowRetentionBackend
    {
        public IJobPersistenceProvider Store => store;

        // wall-clock: SQLite's own clock decides what expired when no fake clock is supplied, and seeded ages are hours away from every window.
        public DateTimeOffset Now { get; } = timeProvider?.GetUtcNow() ?? DateTimeOffset.UtcNow;

        public bool SupportsSignals => false;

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
            var cronJob = new CronJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "report.build",
                Expression = "0 0 * * * *",
                ReconciledThrough = Now - reconciledThroughAge,
                NextDueAt = Now.AddHours(1),
            };
            await store.InsertCronJobsAsync([cronJob], cancellationToken);

            return cronJob.Id;
        }
    }
}
