// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Tests.Workflows;

/// <summary>
/// Forward workflow retry on the SQLite store (<c>RetryWorkflowAsync</c>, <c>GetWorkflowAsync</c> retry eligibility,
/// <c>AuthoredScheduledAt</c>, and the lease reset) plus <see cref="TimeJobEditGuard"/> protection of
/// <c>AuthoredScheduledAt</c>.
/// </summary>
public sealed class JobWorkflowRetryTests : TestBase
{
    [Fact]
    public void edit_guard_rejects_caller_supplied_authored_scheduled_time()
    {
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "orders.charge",
            AuthoredScheduledAt = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero),
        };

        TimeJobEditGuard.HasCallerSuppliedWorkflowMetadata(job).Should().BeTrue();
    }

    [Fact]
    public async Task sqlite_retry_reports_eligibility_resets_the_failed_frontier_and_recompletes()
    {
        using var database = new SqliteJobsFile();

        // Whole seconds, because the store keeps microseconds and a tick-precision instant would not read back equal.
        // wall-clock: the SQLite store stamps claims and retries from its own 'now', which these instants are set around.
        var now = DateTimeOffset.FromUnixTimeSeconds(TimeProvider.System.GetUtcNow().ToUnixTimeSeconds());

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Substitute.For<INodeMembership>())
            .AddHeadlessJobs(jobs =>
            {
                jobs.UseSqlite(database.ConnectionString);
                jobs.AddModule<CompensationTestModule>();
                jobs.DisableBackgroundServices();
                jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
            })
            .AddSingleton<IJobsOwnerIdentity>(new _FixedOwnerIdentity("sqlite-retry-node"))
            .BuildServiceProvider();

        await SqliteJobsFile.ApplySchemaAsync(services, AbortToken);

        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();
        var dbFactory = new JobsTestDbFactory(services);
        var correlation = Guid.NewGuid().ToString("N");
        var futureAuthored = now.AddHours(3);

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
                            .SetProperty(x => x.ExecutedAt, now),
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

        // Backdate the root's ChangedAt so the assertion proves RetryWorkflowAsync restamps an unselected root without waiting.
        var backdatedChangedAt = now.AddMinutes(-5);
        await using (var db = await dbFactory.CreateDbContextAsync(AbortToken))
        {
            await db.Set<TimeJobEntity>()
                .Where(x => x.Id == s1Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ChangedAt, backdatedChangedAt), AbortToken);
        }

        var s2BeforeRetry = (await store.GetTimeJobByIdAsync(s2Id, AbortToken))!;
        var originalDeadline = failedRun.DeadlineAt;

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
        s2AfterRetry.ScheduledAt.Should().BeCloseTo(now, TimeSpan.FromMinutes(1));
        s2AfterRetry.EligibleAt.Should().Be(s2AfterRetry.ScheduledAt);
        s2AfterRetry.ExceptionMessage.Should().BeNull();
        s2AfterRetry.FailureFingerprint.Should().BeNull();
        s2AfterRetry.Lease.State.Should().Be(RowLeaseState.Revoked);
        s2AfterRetry.Lease.Holder.Should().BeNull();
        s2AfterRetry.Lease.ExpiresAt.Should().BeNull();
        s2AfterRetry.Lease.Generation.Should().Be(s2BeforeRetry.Lease.Generation);

        // Non-frontier future-authored s3 kept its future AuthoredScheduledAt.
        var s3AfterRetry = (await store.GetTimeJobByIdAsync(s3Id, AbortToken))!;
        s3AfterRetry.Status.Should().Be(JobStatus.Idle);
        s3AfterRetry.ScheduledAt.Should().Be(futureAuthored);
        s3AfterRetry.AuthoredScheduledAt.Should().Be(futureAuthored);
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
