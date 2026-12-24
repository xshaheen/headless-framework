// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Tests.Workflows;

/// <summary>
/// Unit tests for portable SQLite EF query translation of forward workflow retry (<c>RetryWorkflowAsync</c>,
/// <c>GetWorkflowAsync</c> retry eligibility, <c>AuthoredExecutionTime</c>, <c>ResetLeaseForWorkflowRetry</c>, and
/// <c>clearFinalStamps</c>) plus <see cref="TimeJobEditGuard"/> protection of <c>AuthoredExecutionTime</c>.
/// </summary>
public sealed class JobWorkflowRetryTests : TestBase
{
    [Fact]
    public void edit_guard_rejects_caller_supplied_authored_execution_time()
    {
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "orders.charge",
            AuthoredExecutionTime = new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc),
        };

        TimeJobEditGuard.HasCallerSuppliedWorkflowMetadata(job).Should().BeTrue();
    }

    [Fact]
    public async Task sqlite_portable_provider_translates_retry_eligibility_reset_and_recompletion()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        // wall-clock: aligns FakeTimeProvider with SQLite's built-in 'now' clock for portable claim translation.
        var clock = new FakeTimeProvider(TimeProvider.System.GetUtcNow());

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton(Substitute.For<INodeMembership>())
            .AddHeadlessJobs(jobs =>
            {
                jobs.UseEntityFramework(ef =>
                    ef.UsePortableClaims(SqliteDialect.Instance)
                        .UseJobsDbContext<JobsDbContext>(options =>
                            options.UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
                        )
                );
                jobs.AddModule<CompensationTestModule>();
                jobs.DisableBackgroundServices();
                jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
            })
            .AddSingleton<IJobsOwnerIdentity>(new _FixedOwnerIdentity("sqlite-retry-node"))
            .BuildServiceProvider();

        await using (
            var db = await services
                .GetRequiredService<IDbContextFactory<JobsDbContext>>()
                .CreateDbContextAsync(AbortToken)
        )
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
        }

        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var dbFactory = services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        var correlation = Guid.NewGuid().ToString("N");
        var futureAuthored = clock.GetUtcNow().AddHours(3);

        var builder = JobWorkflow
            .Named("sqlite-retry-wf")
            .Deadline(TimeSpan.FromHours(12))
            .Start(new CompStepArgs(correlation, "s1", "ok"), new JobOptions { Retries = 0 });
        builder
            .Root.Named("s1")
            .Then(new CompStepArgs(correlation, "s2", "fail"), new JobOptions { Retries = 0 })
            .Named("s2")
            .Then(new CompStepArgs(correlation, "s3", "ok"), futureAuthored, new JobOptions { Retries = 0 })
            .Named("s3");

        var wfId = await scheduler.EnqueueAsync(builder.Build(), AbortToken);

        // Claim and finish s1 (Succeeded), s2 (Failed), s3 (Skipped by RunConditionMismatchReason), then complete workflow.
        List<TimeJobEntity> steps;
        await using (var db = await dbFactory.CreateDbContextAsync(AbortToken))
        {
            steps = await db.Set<TimeJobEntity>()
                .AsNoTracking()
                .Where(x => x.WorkflowId == wfId)
                .ToListAsync(AbortToken);
        }

        var s1Id = steps.Single(static s => string.Equals(s.StepName, "s1", StringComparison.Ordinal)).Id;
        var s2Id = steps.Single(static s => string.Equals(s.StepName, "s2", StringComparison.Ordinal)).Id;
        var s3Id = steps.Single(static s => string.Equals(s.StepName, "s3", StringComparison.Ordinal)).Id;
        var completionId = steps.Single(static s => JobContract.IsWorkflowCompletionFunction(s.Function)).Id;

        var s1Claim = (await store.AcquireImmediateTimeJobsAsync([s1Id], AbortToken)).Single();
        var s2Claim = s1Claim.Children.Single(x => x.Id == s2Id);

        var s1Update = new JobExecutionState
        {
            JobId = s1Claim.Id,
            FunctionName = s1Claim.Function,
            ClaimOwner = s1Claim.Lease.Holder!,
            ClaimGeneration = s1Claim.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, JobStatus.Succeeded);
        (await store.UpdateTimeJobAsync(s1Update, AbortToken)).Should().Be(1);

        var s2Update = new JobExecutionState
        {
            JobId = s2Claim.Id,
            FunctionName = s2Claim.Function,
            ClaimOwner = s2Claim.Lease.Holder!,
            ClaimGeneration = s2Claim.Lease.Generation,
            Type = JobType.TimeJob,
        }
            .SetProperty(x => x.Status, JobStatus.Failed)
            .SetProperty(x => x.ExceptionDetails, "boom")
            .SetProperty(x => x.FailureFingerprint, "app:Boom");
        (await store.UpdateTimeJobAsync(s2Update, AbortToken)).Should().Be(1);

        // Skip s3 with run-condition mismatch as the executor does when s2 fails.
        await using (var db = await dbFactory.CreateDbContextAsync(AbortToken))
        {
            await db.Set<TimeJobEntity>()
                .Where(x => x.Id == s3Id)
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(x => x.Status, JobStatus.Skipped)
                            .SetProperty(x => x.SkippedReason, ChainRunConditionRules.RunConditionMismatchReason)
                            .SetProperty(x => x.ExecutedAt, clock.GetUtcNow()),
                    AbortToken
                );
        }

        await store.ReleaseWorkflowCompletionAsync(wfId, AbortToken);
        var compClaim = (await store.AcquireImmediateTimeJobsAsync([completionId], AbortToken)).Single();
        var completed = await store.CompleteWorkflowAsync(
            JobsLeaseTables.TimeJob(compClaim.Id, compClaim.Lease.Generation),
            wfId,
            AbortToken
        );
        completed.FinalStatus.Should().Be(JobWorkflowStatus.Failed);

        var failedRun = await scheduler.GetWorkflowAsync(wfId, AbortToken);
        failedRun.Should().NotBeNull();
        failedRun!.Status.Should().Be(JobWorkflowStatus.Failed);
        failedRun.EndReason.Should().Be(JobWorkflowEndReason.Failure);
        failedRun.PurgeAfter.Should().NotBeNull();
        failedRun.AvailableActions.HasFlag(JobWorkflowActions.Retry).Should().BeTrue();

        // SQLite CURRENT_TIMESTAMP has 1-second resolution; backdate root ChangedAt deterministically so the
        // assertion proves RetryWorkflowAsync explicitly restamps an unselected root without sleeping for a second tick.
        var backdatedChangedAt = clock.GetUtcNow().UtcDateTime.AddMinutes(-5);
        await using (var db = await dbFactory.CreateDbContextAsync(AbortToken))
        {
            await db.Set<TimeJobEntity>()
                .Where(x => x.Id == s1Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ChangedAt, backdatedChangedAt), AbortToken);
        }

        var s2BeforeRetry = (await store.GetTimeJobByIdAsync(s2Id, AbortToken))!;
        var originalDeadline = failedRun.DeadlineAt;

        clock.Advance(TimeSpan.FromMinutes(1));
        var retryNow = clock.GetUtcNow();

        // Execute forward retry on SQLite.
        (
            await scheduler.RetryWorkflowAsync(
                wfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = failedRun.Revision,
                    Actor = "sqlite-ops",
                    Reason = "retry after fix",
                },
                AbortToken
            )
        )
            .Should()
            .BeTrue();

        var retried = await scheduler.GetWorkflowAsync(wfId, AbortToken);
        retried!.Status.Should().Be(JobWorkflowStatus.Running);
        retried.Revision.Should().Be(failedRun.Revision + 1);
        retried.EndReason.Should().BeNull();
        retried.CompletedAt.Should().BeNull();
        retried.PurgeAfter.Should().BeNull();
        retried.DeadlineAt.Should().Be(originalDeadline);
        retried.AvailableActions.HasFlag(JobWorkflowActions.Retry).Should().BeFalse();

        // Unselected root kept Succeeded, and its ChangedAt advanced past the backdated marker.
        var rootAfterRetry = (await store.GetTimeJobByIdAsync(s1Id, AbortToken))!;
        rootAfterRetry.Status.Should().Be(JobStatus.Succeeded);
        rootAfterRetry.ChangedAt.Should().BeAfter(backdatedChangedAt);

        // Frontier s2 was reset with lease holder cleared and generation preserved.
        var s2AfterRetry = (await store.GetTimeJobByIdAsync(s2Id, AbortToken))!;
        s2AfterRetry.Status.Should().Be(JobStatus.Idle);
        s2AfterRetry.ExecutionTime.Should().Be(retryNow.UtcDateTime);
        s2AfterRetry.EligibleAt.Should().Be(retryNow);
        s2AfterRetry.ExceptionMessage.Should().BeNull();
        s2AfterRetry.FailureFingerprint.Should().BeNull();
        s2AfterRetry.Lease.State.Should().Be(RowLeaseState.Revoked);
        s2AfterRetry.Lease.Holder.Should().BeNull();
        s2AfterRetry.Lease.ExpiresAt.Should().BeNull();
        s2AfterRetry.Lease.Generation.Should().Be(s2BeforeRetry.Lease.Generation);

        // Non-frontier future-authored s3 kept its future AuthoredExecutionTime.
        var s3AfterRetry = (await store.GetTimeJobByIdAsync(s3Id, AbortToken))!;
        s3AfterRetry.Status.Should().Be(JobStatus.Idle);
        s3AfterRetry.ExecutionTime.Should().Be(futureAuthored.UtcDateTime);
        s3AfterRetry.AuthoredExecutionTime.Should().Be(futureAuthored.UtcDateTime);
        s3AfterRetry.EligibleAt.Should().BeNull();
        s3AfterRetry.SkippedReason.Should().BeNull();

        // WorkflowRetried event recorded.
        var events = await scheduler.GetWorkflowEventsAsync(wfId, afterRevision: null, limit: 20, AbortToken);
        events!
            .Should()
            .Contain(e =>
                e.Kind == JobWorkflowEventKind.WorkflowRetried
                && string.Equals(e.Actor, "sqlite-ops", StringComparison.Ordinal)
                && string.Equals(e.Reason, "retry after fix", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task sqlite_deadline_expiring_during_lock_wait_refuses_retry_without_mutation()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        // wall-clock: aligns FakeTimeProvider with SQLite's built-in 'now' clock for portable claim translation.
        var clock = new FakeTimeProvider(TimeProvider.System.GetUtcNow());

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton(Substitute.For<INodeMembership>())
            .AddHeadlessJobs(jobs =>
            {
                jobs.UseEntityFramework(ef =>
                    ef.UsePortableClaims(SqliteDialect.Instance)
                        .UseJobsDbContext<JobsDbContext>(options =>
                            options.UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
                        )
                );
                jobs.AddModule<CompensationTestModule>();
                jobs.DisableBackgroundServices();
                jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
            })
            .AddSingleton<IJobsOwnerIdentity>(new _FixedOwnerIdentity("sqlite-deadline-node"))
            .BuildServiceProvider();

        var dbFactory = services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync(AbortToken))
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
        }

        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var provider = (Headless.Jobs.Infrastructure.JobsEfCorePersistenceProvider<
            JobsDbContext,
            TimeJobEntity,
            CronJobEntity
        >)store;
        var scheduler = services.GetRequiredService<IJobScheduler>();

        var wfId = await JobsWorkflowRetryScenarios.SeedFailedWorkflowForRetryTestAsync(
            store,
            async (id, reason, ct) =>
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                await db.Set<JobWorkflowInstanceEntity>()
                    .Where(x => x.Id == id)
                    .ExecuteUpdateAsync(
                        s =>
                            s.SetProperty(x => x.EndReason, reason)
                                .SetProperty(x => x.DeadlineAt, clock.GetUtcNow().AddMinutes(2)),
                        ct
                    );
            },
            includeWaitAndDescriptor: false,
            waitOccurrence: null,
            AbortToken
        );

        var before = (await scheduler.GetWorkflowAsync(wfId, AbortToken))!;
        var eventsBefore = (await scheduler.GetWorkflowEventsAsync(wfId, null, 20, AbortToken))!;

        // Simulate the deadline passing while waiting on member/detail locks (after Level 1 pre-lock check succeeded).
        provider.OnRetryWorkflowBeforeMemberLock = _ =>
        {
            clock.Advance(TimeSpan.FromMinutes(5));
            return Task.CompletedTask;
        };

        try
        {
            var accepted = await scheduler.RetryWorkflowAsync(
                wfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = before.Revision,
                    Actor = "ops",
                    Reason = "deadline elapsed during lock wait",
                },
                AbortToken
            );
            accepted.Should().BeFalse("a deadline passing during lock waits must refuse retry cleanly");
        }
        finally
        {
            provider.OnRetryWorkflowBeforeMemberLock = null;
        }

        var after = (await scheduler.GetWorkflowAsync(wfId, AbortToken))!;
        after.Status.Should().Be(JobWorkflowStatus.Failed);
        after.Revision.Should().Be(before.Revision);
        (await store.GetTimeJobByIdAsync(wfId, AbortToken))!.Status.Should().Be(JobStatus.Failed);
        (await scheduler.GetWorkflowEventsAsync(wfId, null, 20, AbortToken))!.Should().HaveCount(eventsBefore.Count);
    }

    [Fact]
    public async Task sqlite_stale_reconcile_mismatch_sweep_cannot_skip_child_after_workflow_retry()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        // wall-clock: aligns FakeTimeProvider with SQLite's built-in 'now' clock for portable claim translation.
        var clock = new FakeTimeProvider(TimeProvider.System.GetUtcNow());

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton(Substitute.For<INodeMembership>())
            .AddHeadlessJobs(jobs =>
            {
                jobs.UseEntityFramework(ef =>
                    ef.UsePortableClaims(SqliteDialect.Instance)
                        .UseJobsDbContext<JobsDbContext>(options =>
                            options.UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
                        )
                );
                jobs.AddModule<WorkflowRetryTestModule>();
                jobs.DisableBackgroundServices();
                jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
            })
            .AddSingleton<IJobsOwnerIdentity>(new _FixedOwnerIdentity("sqlite-sweep-node"))
            .BuildServiceProvider();

        var dbFactory = services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync(AbortToken))
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
        }

        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var provider = (Headless.Jobs.Infrastructure.JobsEfCorePersistenceProvider<
            JobsDbContext,
            TimeJobEntity,
            CronJobEntity
        >)store;
        var now = clock.GetUtcNow();
        var wfId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var compId = Guid.NewGuid();

        // Seed parent Failed and timed OnSuccess child still Idle (the exact state when a sweep's SELECT runs).
        await store.AddWorkflowAsync(
            new JobWorkflowInstanceEntity
            {
                Id = wfId,
                Name = "sqlite-stale-sweep",
                RootFunction = WorkflowRetryTestModule.StepFunction,
                Status = JobWorkflowStatus.Running,
                Revision = 1,
                CreatedAt = now,
                ChangedAt = now.UtcDateTime,
            },
            new TimeJobEntity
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
                Children =
                [
                    new TimeJobEntity
                    {
                        Id = childId,
                        ParentId = wfId,
                        WorkflowId = wfId,
                        Function = WorkflowRetryTestModule.StepFunction,
                        RunCondition = RunCondition.OnSuccess,
                        ExecutionTime = now.UtcDateTime.AddHours(1),
                        AuthoredExecutionTime = now.UtcDateTime.AddHours(1),
                        Status = JobStatus.Idle,
                        CreatedAt = now,
                        UpdatedAt = now,
                    },
                ],
            },
            new TimeJobEntity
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
            },
            [],
            null,
            null,
            AbortToken
        );

        // Single-connection in-memory SQLite cannot nest BeginTransaction inside SkipStrandedTimedChildrenAsync's
        // transaction, so move the parent back to Idle right before the guarded UPDATE runs (PostgreSQL and SQL Server
        // conformance tests run the full concurrent RetryWorkflowAsync transaction on a second connection).
        provider.OnBeforeReconcileMismatchSkipAsync = async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(AbortToken);
            await db.Set<TimeJobEntity>()
                .Where(x => x.Id == wfId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, JobStatus.Idle), AbortToken);
        };

        try
        {
            var skipped = await store.SkipStrandedTimedChildrenAsync(AbortToken);
            skipped.Should().Be(0, "a stalled mismatch sweep must not skip a child whose parent was retried to Idle");
        }
        finally
        {
            provider.OnBeforeReconcileMismatchSkipAsync = null;
        }

        (await store.GetTimeJobByIdAsync(wfId, AbortToken))!.Status.Should().Be(JobStatus.Idle);
        (await store.GetTimeJobByIdAsync(childId, AbortToken))!.Status.Should().Be(JobStatus.Idle);
    }

    private sealed class _FixedOwnerIdentity(string owner) : IJobsOwnerIdentity
    {
        public string DisplayOwner => owner;

        public bool TryGetStampOwner([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? stampOwner)
        {
            stampOwner = owner;
            return true;
        }

        public CancellationToken MembershipLostToken => CancellationToken.None;

        public CancellationToken GetMembershipLostToken(string? claimOwner) => MembershipLostToken;

        public ValueTask<bool> WaitForMembershipAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(false);
    }
}
