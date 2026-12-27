// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Transactions;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using IsolationLevel = System.Data.IsolationLevel;

namespace Tests;

/// <summary>
/// Forces real SQL Server error 1205 deadlocks with two transactions and <c>SET DEADLOCK_PRIORITY HIGH</c> on the
/// competitor, proving lease renewals (including the waiting-descendant lease slide), operator writes, reclaim passes, the
/// releases of a join and a workflow completion, and EF store reads retry and preserve fencing.
/// </summary>
[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerDeadlockRetryTests(SqlServerJobsCoordinationFixture fixture) : TestBase
{
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task time_job_lease_renewal_retries_real_sql_server_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-time-renew", ct);
        var owner = host.OwnerTag;
        var id = Guid.NewGuid();
        // wall-clock: the real store judges lease expiry against SQL Server's SYSUTCDATETIME().
        var initialExpiry = DateTimeOffset.UtcNow.AddMinutes(1);
        await fixture.SeedTimeJobAsync(
            id,
            "deadlock-time-renew",
            (int)JobStatus.InProgress,
            owner,
            ct,
            lockedUntil: initialExpiry
        );

        // An index on LeaseExpiresAt ensures the single-row renewal UPDATE locks PK_TimeJobs first and then updates
        // this nonclustered index, giving the competitor an exact reverse-order lock cycle with no production seam.
        await fixture.ExecuteSqlAsync(
            $"CREATE INDEX [IX_Test_TimeJobs_LeaseExpiresAt] ON {fixture.QualifiedTimeJobsTable} ([LeaseExpiresAt]);",
            ct
        );

        var deadlocksBefore = await _ReadDeadlockCountAsync(ct);

        await using var competitor = (SqlConnection)fixture.CreateConnection();
        await competitor.OpenAsync(ct);
        var (competitorSpid, transaction) = await _BeginHighPriorityTransactionAsync(competitor, ct);
        await using var tx = transaction;

        // Hold an exclusive lock on the nonclustered index key only (covering query, does not touch PK_TimeJobs).
        await _ExecuteAsync(
            competitor,
            tx,
            $"SELECT [LeaseExpiresAt] FROM {fixture.QualifiedTimeJobsTable} WITH (XLOCK, HOLDLOCK, ROWLOCK, INDEX([IX_Test_TimeJobs_LeaseExpiresAt])) WHERE [LeaseExpiresAt] IS NOT NULL;",
            ct
        );

        var renewTask = host.Persistence.RenewTimeJobLeaseAsync(
            JobsLeaseTables.TimeJob(id, 1),
            owner,
            slideDescendants: false,
            ct
        );

        await _WaitUntilBlockedByAsync(competitorSpid, ct);

        // Request the clustered key that RenewTimeJobLeaseAsync already holds, triggering real error 1205 on it.
        await _ExecuteAsync(
            competitor,
            tx,
            $"SELECT [Description] FROM {fixture.QualifiedTimeJobsTable} WITH (HOLDLOCK, ROWLOCK) WHERE [Id] = @id;",
            ct,
            ("@id", id)
        );
        await tx.CommitAsync(ct);

        var result = await renewTask;
        var deadlocksAfter = await _ReadDeadlockCountAsync(ct);

        result.Should().Be(JobLeaseRenewalResult.Active);
        deadlocksAfter.Should().BeGreaterThan(deadlocksBefore, "SQL Server must resolve a real 1205 deadlock");

        var (_, lease, _, _) = await fixture.ReadTimeJobDetailAsync(id, ct);
        lease.ExpiresAt.Should().BeAfter(initialExpiry);
    }

    [Fact]
    public async Task time_job_completion_write_retries_real_sql_server_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-time-complete", ct);
        var owner = host.OwnerTag;
        var id = Guid.NewGuid();
        // wall-clock: the real store judges lease expiry against SQL Server's SYSUTCDATETIME().
        var initialExpiry = DateTimeOffset.UtcNow.AddMinutes(5);
        await fixture.SeedTimeJobAsync(
            id,
            "deadlock-time-complete",
            (int)JobStatus.InProgress,
            owner,
            ct,
            lockedUntil: initialExpiry
        );

        await using var competitor = (SqlConnection)fixture.CreateConnection();
        await competitor.OpenAsync(ct);
        var (competitorSpid, transaction) = await _BeginHighPriorityTransactionAsync(competitor, ct);
        await using var tx = transaction;

        // Hold an exclusive lock on the nonclustered status index key without touching PK_TimeJobs; the completion
        // write locks PK_TimeJobs first and then updates Status in IX_TimeJobs_Status_ScheduledAt.
        await _ExecuteAsync(
            competitor,
            tx,
            $"SELECT [Status] FROM {fixture.QualifiedTimeJobsTable} WITH (XLOCK, HOLDLOCK, ROWLOCK, INDEX([IX_TimeJobs_Status_ScheduledAt])) WHERE [Status] = 'InProgress';",
            ct
        );

        var completion = new JobExecutionState
        {
            JobId = id,
            FunctionName = "deadlock-time-complete",
            Type = JobType.TimeJob,
            ClaimOwner = owner,
            ClaimGeneration = 1,
        };
        completion.SetProperty(static x => x.Status, JobStatus.Succeeded);

        var updateTask = host.Persistence.UpdateTimeJobAsync(completion, ct);

        await _WaitUntilBlockedByAsync(competitorSpid, ct);

        // Request PK_TimeJobs (which UpdateTimeJobAsync holds), closing a real 1205 cycle where UpdateTimeJobAsync is
        // chosen as the deadlock victim and must retry cleanly.
        await _ExecuteAsync(
            competitor,
            tx,
            $"SELECT [Description] FROM {fixture.QualifiedTimeJobsTable} WITH (HOLDLOCK, ROWLOCK) WHERE [Id] = @id;",
            ct,
            ("@id", id)
        );
        await tx.CommitAsync(ct);

        var affected = await updateTask;
        affected.Should().Be(1);

        var (status, lease, _, _) = await fixture.ReadTimeJobDetailAsync(id, ct);
        status.Should().Be((int)JobStatus.Succeeded);
        lease.State.Should().Be(RowLeaseState.Settled);
    }

    [Fact]
    public async Task cron_occurrence_lease_renewal_retries_real_sql_server_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-cron-renew", ct);
        var owner = host.OwnerTag;
        var cronId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        // wall-clock: the real store judges lease expiry against SQL Server's SYSUTCDATETIME().
        var initialExpiry = DateTimeOffset.UtcNow.AddMinutes(1);
        await fixture.SeedCronJobAsync(cronId, "deadlock-cron-renew", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            cronId,
            (int)JobStatus.InProgress,
            owner,
            NodeDeathPolicy.Retry,
            initialExpiry,
            initialExpiry.AddHours(-1),
            ct
        );

        await fixture.ExecuteSqlAsync(
            $"CREATE INDEX [IX_Test_CronOcc_LeaseExpiresAt] ON {fixture.QualifiedCronJobOccurrencesTable} ([LeaseExpiresAt]);",
            ct
        );

        var deadlocksBefore = await _ReadDeadlockCountAsync(ct);

        await using var competitor = (SqlConnection)fixture.CreateConnection();
        await competitor.OpenAsync(ct);
        var (competitorSpid, transaction) = await _BeginHighPriorityTransactionAsync(competitor, ct);
        await using var tx = transaction;

        await _ExecuteAsync(
            competitor,
            tx,
            $"SELECT [LeaseExpiresAt] FROM {fixture.QualifiedCronJobOccurrencesTable} WITH (XLOCK, HOLDLOCK, ROWLOCK, INDEX([IX_Test_CronOcc_LeaseExpiresAt])) WHERE [LeaseExpiresAt] IS NOT NULL;",
            ct
        );

        var renewTask = host.Persistence.RenewCronJobOccurrenceLeaseAsync(
            JobsLeaseTables.CronOccurrence(occurrenceId, 1),
            owner,
            ct
        );

        await _WaitUntilBlockedByAsync(competitorSpid, ct);

        await _ExecuteAsync(
            competitor,
            tx,
            $"SELECT [ExceptionMessage] FROM {fixture.QualifiedCronJobOccurrencesTable} WITH (HOLDLOCK, ROWLOCK) WHERE [Id] = @id;",
            ct,
            ("@id", occurrenceId)
        );
        await tx.CommitAsync(ct);

        var result = await renewTask;
        var deadlocksAfter = await _ReadDeadlockCountAsync(ct);

        result.Should().Be(JobLeaseRenewalResult.Active);
        deadlocksAfter.Should().BeGreaterThan(deadlocksBefore, "SQL Server must resolve a real 1205 deadlock");

        var lease = await fixture.ReadCronOccurrenceClaimAsync(occurrenceId, ct);
        lease.ExpiresAt.Should().BeAfter(initialExpiry);
    }

    [Fact]
    public async Task time_job_requeue_retries_real_sql_server_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-time-requeue", ct);
        var id = await _SeedFailedTimeJobAsync(ct);

        var outcome = await _LoseDeadlockOverTimeJobAsync(
            id,
            JobStatus.Failed,
            () => host.Persistence.RequeueTimeJobAsync(id, traceParent: null, ct),
            ct
        );

        outcome.Should().Be(JobRequeueOutcome.Requeued);
        (await fixture.ReadTimeJobAsync(id, ct)).Status.Should().Be((int)JobStatus.Idle);
    }

    [Fact]
    public async Task time_job_requeue_inside_a_callers_transaction_surfaces_real_sql_server_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-ambient-requeue", ct);
        var id = await _SeedFailedTimeJobAsync(ct);

        var act = () =>
            _LoseDeadlockOverTimeJobAsync(
                id,
                JobStatus.Failed,
                async () =>
                {
                    // The competitor connects outside this scope, which only the requeue joins.
                    using var allowed = StrategyOwnedTransactions.AllowCallerTransaction();
                    using var scope = new TransactionScope(
                        TransactionScopeOption.Required,
                        new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
                        TransactionScopeAsyncFlowOption.Enabled
                    );
                    return await host.Persistence.RequeueTimeJobAsync(id, traceParent: null, ct);
                },
                ct
            );

        // EF wraps the fault; a second attempt on the ended transaction would report another error.
        var thrown = (await act.Should().ThrowAsync<Exception>()).Which;
        var fault = (thrown as SqlException ?? thrown.InnerException).Should().BeOfType<SqlException>().Which;
        fault.Number.Should().Be(1205);
        (await fixture.ReadTimeJobAsync(id, ct)).Status.Should().Be((int)JobStatus.Failed);
    }

    [Fact]
    public async Task keyed_cancel_retries_real_sql_server_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-keyed-cancel", ct);
        var key = new JobKey("deadlock-key");
        var scheduled = await host.Persistence.ScheduleKeyedTimeJobAsync(
            key,
            new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "deadlock-keyed-cancel",
                ScheduledAt = FixedInstants.FarFuture,
            },
            cancellationToken: ct
        );

        var cancelled = await _LoseDeadlockOverTimeJobAsync(
            scheduled.RunId!.Value,
            JobStatus.Idle,
            () =>
                host.Persistence.CancelKeyedTimeJobAsync(
                    new JobKeyScope("deadlock-keyed-cancel"),
                    key,
                    expectedGeneration: 1,
                    ct
                ),
            ct
        );

        cancelled.Disposition.Should().Be(JobScheduleDisposition.Cancelled);
    }

    [Fact]
    public async Task cron_occurrence_requeue_retries_real_sql_server_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-cron-requeue", ct);
        var (cronId, occurrenceId) = await _SeedCronOccurrenceAsync(JobStatus.Failed, ct);

        var outcome = await _LoseDeadlockOverCronJobAsync(
            cronId,
            () => host.Persistence.RequeueCronJobOccurrenceAsync(occurrenceId, traceParent: null, ct),
            ct
        );

        outcome.Should().Be(JobRequeueOutcome.Requeued);
        (await fixture.ReadCronOccurrenceAsync(occurrenceId, ct)).Status.Should().Be((int)JobStatus.Idle);
    }

    [Fact]
    public async Task finished_occurrence_purge_retries_real_sql_server_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-cron-purge", ct);
        var (cronId, expiredId) = await _SeedCronOccurrenceAsync(JobStatus.Succeeded, ct);

        // The purge keeps the last run of a definition, so the expired one needs a later run.
        await fixture.SeedCronOccurrenceAsync(
            Guid.NewGuid(),
            cronId,
            (int)JobStatus.Succeeded,
            ownerId: null,
            NodeDeathPolicy.Retry,
            lockedUntil: null,
            FixedInstants.LongPast.AddHours(1),
            ct
        );
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedCronJobOccurrencesTable} SET [ExecutedAt] = [ScheduledAt] WHERE [Id] = @id;",
            ct,
            ("@id", expiredId)
        );

        // The purge finds its rows without this index and removes their keys from it, so it blocks here only once it
        // holds the row itself.
        await fixture.ExecuteSqlAsync(
            $"CREATE INDEX [IX_Test_CronJobOccurrences_RetryCount] ON {fixture.QualifiedCronJobOccurrencesTable} ([RetryCount]);",
            ct
        );

        var purged = await _LoseDeadlockAsync(
            () =>
                host.Persistence.PurgeFinishedJobsAsync(
                    new FinishedJobPurgeRequest
                    {
                        SucceededRetention = TimeSpan.FromDays(1),
                        MaxBatchSize = 10,
                        MaxBatches = 1,
                    },
                    ct
                ),
            $"SELECT [RetryCount] FROM {fixture.QualifiedCronJobOccurrencesTable} WITH (XLOCK, HOLDLOCK, ROWLOCK, INDEX([IX_Test_CronJobOccurrences_RetryCount])) WHERE [RetryCount] = 0;",
            $"SELECT [Status] FROM {fixture.QualifiedCronJobOccurrencesTable} WITH (HOLDLOCK, ROWLOCK) WHERE [Id] = @id;",
            expiredId,
            ct
        );

        purged.PurgedCronJobOccurrences.Should().Be(1);
    }

    [Fact]
    public async Task cron_pause_retries_real_sql_server_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-cron-pause", ct);
        var (cronId, occurrenceId) = await _SeedCronOccurrenceAsync(JobStatus.Idle, ct);

        var paused = await _LoseDeadlockOverCronJobAsync(
            cronId,
            () => host.Persistence.PauseCronJobAsync(cronId, FixedInstants.LongPast, ct),
            ct
        );

        paused!.IsPaused.Should().BeTrue();
        paused.ScheduleRevision.Should().Be(1, "the attempt that lost the deadlock left nothing behind");
        (await fixture.ReadCronOccurrenceAsync(occurrenceId, ct)).Status.Should().Be((int)JobStatus.Skipped);
    }

    [Fact]
    public async Task stalled_time_job_reclaim_retries_real_sql_server_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-stalled", ct);
        var id = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(
            id,
            "deadlock-stalled",
            (int)JobStatus.InProgress,
            host.OwnerTag,
            ct,
            lockedUntil: FixedInstants.LongPast
        );

        // The pass reads its candidates without this index and maintains it when it moves the row, so it blocks here
        // only once it holds the row itself.
        await fixture.ExecuteSqlAsync(
            $"CREATE INDEX [IX_Test_TimeJobs_RetryCount] ON {fixture.QualifiedTimeJobsTable} ([RetryCount]);",
            ct
        );

        var counts = await _LoseDeadlockAsync(
            () => host.Persistence.ReclaimStalledTimeJobsAsync(ct),
            $"SELECT [RetryCount] FROM {fixture.QualifiedTimeJobsTable} WITH (XLOCK, HOLDLOCK, ROWLOCK, INDEX([IX_Test_TimeJobs_RetryCount])) WHERE [RetryCount] = 0;",
            $"SELECT [Description] FROM {fixture.QualifiedTimeJobsTable} WITH (HOLDLOCK, ROWLOCK) WHERE [Id] = @id;",
            id,
            ct
        );

        counts.Released.Should().Be(1);
        (await fixture.ReadTimeJobAsync(id, ct)).Status.Should().Be((int)JobStatus.Idle);
    }

    [Fact]
    public async Task join_release_retries_real_sql_server_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-join-release", ct);
        var (fanOutId, joinId) = (Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedTimeJobAsync(fanOutId, "deadlock-fan-out", (int)JobStatus.Succeeded, ownerId: null, ct);
        await fixture.SeedTimeJobAsync(
            joinId,
            "deadlock-join",
            (int)JobStatus.Idle,
            ownerId: null,
            ct,
            scheduledAt: FixedInstants.LongPast
        );
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET [ParentId] = @fanOutId, [RunCondition] = 'OnSuccess', [JoinPolicy] = 'AllSucceeded' WHERE [Id] = @id;",
            ct,
            ("@fanOutId", fanOutId),
            ("@id", joinId)
        );

        var dueAt = await _LoseDeadlockOverReleaseAsync(
            joinId,
            () => host.Persistence.ReleaseCompletedJoinAsync(fanOutId, ct),
            ct
        );

        dueAt.Should().BeAfter(FixedInstants.LongPast);
    }

    [Fact]
    public async Task workflow_completion_release_retries_real_sql_server_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-completion-release", ct);
        var (workflowId, completionId) = (Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedTimeJobAsync(
            completionId,
            JobContract.WorkflowCompletionFunction,
            (int)JobStatus.Idle,
            ownerId: null,
            ct,
            scheduledAt: FixedInstants.FarFuture
        );
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET [WorkflowId] = @workflowId WHERE [Id] = @id;",
            ct,
            ("@workflowId", workflowId),
            ("@id", completionId)
        );

        var dueAt = await _LoseDeadlockOverReleaseAsync(
            completionId,
            () => host.Persistence.ReleaseWorkflowCompletionAsync(workflowId, ct),
            ct
        );

        dueAt.Should().BeBefore(FixedInstants.FarFuture);
    }

    [Fact]
    public async Task child_lease_slide_retries_real_sql_server_deadlock_and_extends_parent_and_children()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-child-slide", ct);
        var owner = host.OwnerTag;
        var parentId = Guid.NewGuid();
        var childA = Guid.NewGuid();
        var childB = Guid.NewGuid();
        // wall-clock: the real store judges lease expiry against SQL Server's SYSUTCDATETIME().
        var initialExpiry = DateTimeOffset.UtcNow.AddMinutes(1);

        await fixture.SeedTimeJobAsync(
            parentId,
            "deadlock-parent",
            (int)JobStatus.InProgress,
            owner,
            ct,
            lockedUntil: initialExpiry
        );
        await _SeedWaitingChildAsync(childA, parentId, owner, initialExpiry, ct);
        await _SeedWaitingChildAsync(childB, parentId, owner, initialExpiry, ct);

        // Read the two children in SQL Server's own uniqueidentifier index order so the slide always locks the first
        // child before trying to lock the second child held by the competitor.
        var orderedChildren = await _ReadChildrenInSqlServerOrderAsync(parentId, ct);
        orderedChildren.Should().HaveCount(2);
        var firstChild = orderedChildren[0];
        var secondChild = orderedChildren[1];

        var deadlocksBefore = await _ReadDeadlockCountAsync(ct);

        await using var competitor = (SqlConnection)fixture.CreateConnection();
        await competitor.OpenAsync(ct);
        var (competitorSpid, transaction) = await _BeginHighPriorityTransactionAsync(competitor, ct);
        await using var tx = transaction;

        // Lock only the second child: the parent renewal succeeds cleanly, then SlideClaimedDescendantsAsync locks the
        // first child and blocks on the second child.
        await _ExecuteAsync(
            competitor,
            tx,
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET [Description] = 'competitor-hold' WHERE [Id] = @id;",
            ct,
            ("@id", secondChild)
        );

        var renewTask = host.Persistence.RenewTimeJobLeaseAsync(
            JobsLeaseTables.TimeJob(parentId, 1),
            owner,
            slideDescendants: true,
            ct
        );

        await _WaitUntilBlockedByAsync(competitorSpid, ct);

        // Request the first child that SlideClaimedDescendantsAsync holds, triggering real error 1205 on the slide.
        await _ExecuteAsync(
            competitor,
            tx,
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET [Description] = 'competitor-deadlock' WHERE [Id] = @id;",
            ct,
            ("@id", firstChild)
        );
        await tx.CommitAsync(ct);

        var result = await renewTask;
        var deadlocksAfter = await _ReadDeadlockCountAsync(ct);

        result.Should().Be(JobLeaseRenewalResult.Active);
        deadlocksAfter.Should().BeGreaterThan(deadlocksBefore, "SQL Server must resolve a real 1205 deadlock");

        var (_, parentLease, _, _) = await fixture.ReadTimeJobDetailAsync(parentId, ct);
        var (_, firstLease, _, _) = await fixture.ReadTimeJobDetailAsync(firstChild, ct);
        var (_, secondLease, _, _) = await fixture.ReadTimeJobDetailAsync(secondChild, ct);

        parentLease.ExpiresAt.Should().BeAfter(initialExpiry);
        firstLease.ExpiresAt.Should().Be(parentLease.ExpiresAt);
        secondLease.ExpiresAt.Should().Be(parentLease.ExpiresAt);
    }

    [Fact]
    public async Task time_job_lease_renewal_losing_lease_between_deadlock_attempts_reports_lost()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-lease-lost", ct);
        var owner = host.OwnerTag;
        var id = Guid.NewGuid();
        // wall-clock: the real store judges lease expiry against SQL Server's SYSUTCDATETIME().
        var initialExpiry = DateTimeOffset.UtcNow.AddMinutes(1);
        var reclaimedExpiry = initialExpiry.AddMinutes(10);

        await fixture.SeedTimeJobAsync(
            id,
            "deadlock-lease-lost",
            (int)JobStatus.InProgress,
            owner,
            ct,
            lockedUntil: initialExpiry
        );

        await fixture.ExecuteSqlAsync(
            $"CREATE INDEX [IX_Test_TimeJobs_LeaseExpiresAt] ON {fixture.QualifiedTimeJobsTable} ([LeaseExpiresAt]);",
            ct
        );

        var deadlocksBefore = await _ReadDeadlockCountAsync(ct);

        await using var competitor = (SqlConnection)fixture.CreateConnection();
        await competitor.OpenAsync(ct);
        var (competitorSpid, transaction) = await _BeginHighPriorityTransactionAsync(competitor, ct);
        await using var tx = transaction;

        await _ExecuteAsync(
            competitor,
            tx,
            $"SELECT [LeaseExpiresAt] FROM {fixture.QualifiedTimeJobsTable} WITH (XLOCK, HOLDLOCK, ROWLOCK, INDEX([IX_Test_TimeJobs_LeaseExpiresAt])) WHERE [LeaseExpiresAt] IS NOT NULL;",
            ct
        );

        var renewTask = host.Persistence.RenewTimeJobLeaseAsync(
            JobsLeaseTables.TimeJob(id, 1),
            owner,
            slideDescendants: false,
            ct
        );

        await _WaitUntilBlockedByAsync(competitorSpid, ct);

        // Reclaim the row in the winning transaction: requesting PK triggers error 1205 on the renewal, and once the
        // renewal rolls back, this update advances LeaseGeneration to 2 before the renewal's retry runs.
        await _ExecuteAsync(
            competitor,
            tx,
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET [LeaseGeneration] = 2, [LeaseHolder] = 'reclaimer@2', [LeaseExpiresAt] = @expiresAt WHERE [Id] = @id;",
            ct,
            ("@id", id),
            ("@expiresAt", reclaimedExpiry)
        );
        await tx.CommitAsync(ct);

        var result = await renewTask;
        var deadlocksAfter = await _ReadDeadlockCountAsync(ct);

        result.Should().Be(JobLeaseRenewalResult.Lost);
        deadlocksAfter.Should().BeGreaterThan(deadlocksBefore, "SQL Server must resolve a real 1205 deadlock");

        var (_, lease, _, _) = await fixture.ReadTimeJobDetailAsync(id, ct);
        lease.Generation.Should().Be(2);
        lease.Holder.Should().Be("reclaimer@2");
        lease.ExpiresAt.Should().Be(reclaimedExpiry);
    }

    [Fact]
    public async Task get_join_branches_retries_real_sql_server_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-join-branches", ct);
        var joinId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        await _SeedFillerTimeJobsAsync(250, ct);
        await fixture.SeedTimeJobAsync(branchId, "join-branch-a", (int)JobStatus.Succeeded, ownerId: null, ct);
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET [JoinId] = @joinId WHERE [Id] = @id;"
                + $" UPDATE STATISTICS {fixture.QualifiedTimeJobsTable} WITH FULLSCAN;",
            ct,
            ("@joinId", joinId),
            ("@id", branchId)
        );

        var deadlocksBefore = await _ReadDeadlockCountAsync(ct);

        await using var competitor = (SqlConnection)fixture.CreateConnection();
        await competitor.OpenAsync(ct);
        var (competitorSpid, transaction) = await _BeginHighPriorityTransactionAsync(competitor, ct);
        await using var tx = transaction;

        // Hold an exclusive lock on the clustered key without touching IX_TimeJobs_JoinId.
        await _ExecuteAsync(
            competitor,
            tx,
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET [Description] = 'lock-pk' WHERE [Id] = @id;",
            ct,
            ("@id", branchId)
        );

        // GetJoinBranchesAsync seeks IX_TimeJobs_JoinId (holding S on the index key) and blocks on the PK key lookup.
        var readTask = host.Persistence.GetJoinBranchesAsync(joinId, ct);

        await _WaitUntilBlockedByAsync(competitorSpid, ct);

        // Request an exclusive lock on IX_TimeJobs_JoinId, closing the cycle so GetJoinBranchesAsync gets 1205.
        await _ExecuteAsync(
            competitor,
            tx,
            $"SELECT [Id] FROM {fixture.QualifiedTimeJobsTable} WITH (XLOCK, HOLDLOCK, ROWLOCK, INDEX([IX_TimeJobs_JoinId])) WHERE [JoinId] IS NOT NULL AND [JoinId] = @joinId;",
            ct,
            ("@joinId", joinId)
        );
        await tx.CommitAsync(ct);

        var branches = await readTask;
        var deadlocksAfter = await _ReadDeadlockCountAsync(ct);

        deadlocksAfter.Should().BeGreaterThan(deadlocksBefore, "SQL Server must resolve a real 1205 deadlock");
        branches.Should().ContainSingle();
        branches[0].Id.Should().Be(branchId);
        branches[0].Function.Should().Be("join-branch-a");
        branches[0].Status.Should().Be(JobStatus.Succeeded);
    }

    [Fact]
    public async Task get_time_job_by_id_retries_real_sql_server_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("sql-deadlock-get-by-id", ct);
        var parentId = Guid.NewGuid();
        var childId = Guid.NewGuid();

        await _SeedFillerTimeJobsAsync(250, ct);
        await fixture.SeedTimeJobAsync(parentId, "parent-job", (int)JobStatus.InProgress, host.OwnerTag, ct);
        await fixture.SeedTimeJobAsync(childId, "child-job", (int)JobStatus.Idle, ownerId: null, ct);
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET [ParentId] = @parentId WHERE [Id] = @childId;"
                + $" UPDATE STATISTICS {fixture.QualifiedTimeJobsTable} WITH FULLSCAN;",
            ct,
            ("@parentId", parentId),
            ("@childId", childId)
        );

        var deadlocksBefore = await _ReadDeadlockCountAsync(ct);

        await using var competitor = (SqlConnection)fixture.CreateConnection();
        await competitor.OpenAsync(ct);
        var (competitorSpid, transaction) = await _BeginHighPriorityTransactionAsync(competitor, ct);
        await using var tx = transaction;

        // Hold X on the child's PK without touching IX_TimeJobs_ParentId.
        await _ExecuteAsync(
            competitor,
            tx,
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET [Description] = 'lock-child-pk' WHERE [Id] = @id;",
            ct,
            ("@id", childId)
        );

        // GetTimeJobByIdAsync joins Children through IX_TimeJobs_ParentId (holding S) and blocks on the child PK.
        var readTask = host.Persistence.GetTimeJobByIdAsync(parentId, ct);

        await _WaitUntilBlockedByAsync(competitorSpid, ct);

        await _ExecuteAsync(
            competitor,
            tx,
            $"SELECT [Id] FROM {fixture.QualifiedTimeJobsTable} WITH (XLOCK, HOLDLOCK, ROWLOCK, INDEX([IX_TimeJobs_ParentId])) WHERE [ParentId] = @parentId;",
            ct,
            ("@parentId", parentId)
        );
        await tx.CommitAsync(ct);

        var job = await readTask;
        var deadlocksAfter = await _ReadDeadlockCountAsync(ct);

        deadlocksAfter.Should().BeGreaterThan(deadlocksBefore, "SQL Server must resolve a real 1205 deadlock");
        job.Should().NotBeNull();
        job!.Id.Should().Be(parentId);
        job.Children.Should().ContainSingle().Which.Id.Should().Be(childId);
    }

    private async Task<Guid> _SeedFailedTimeJobAsync(CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(id, "deadlock-time-requeue", (int)JobStatus.Failed, ownerId: null, ct);
        return id;
    }

    private async Task<(Guid CronId, Guid OccurrenceId)> _SeedCronOccurrenceAsync(
        JobStatus status,
        CancellationToken ct
    )
    {
        var (cronId, occurrenceId) = (Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedCronJobAsync(cronId, "deadlock-cron", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            cronId,
            (int)status,
            ownerId: null,
            NodeDeathPolicy.Retry,
            lockedUntil: null,
            FixedInstants.LongPast,
            ct
        );
        return (cronId, occurrenceId);
    }

    // The competitor holds the row's status index key, which the write needs after it locked the row itself.
    private Task<TResult> _LoseDeadlockOverTimeJobAsync<TResult>(
        Guid id,
        JobStatus status,
        Func<Task<TResult>> write,
        CancellationToken ct
    ) =>
        _LoseDeadlockAsync(
            write,
            $"SELECT [Status] FROM {fixture.QualifiedTimeJobsTable} WITH (XLOCK, HOLDLOCK, ROWLOCK, INDEX([IX_TimeJobs_Status_ScheduledAt])) WHERE [Status] = '{status}';",
            $"SELECT [Description] FROM {fixture.QualifiedTimeJobsTable} WITH (HOLDLOCK, ROWLOCK) WHERE [Id] = @id;",
            id,
            ct
        );

    // The competitor holds the change marker's index key. A release never finds its row through that index but always
    // moves the key, so it blocks here only once it holds the row itself.
    private Task<DateTimeOffset?> _LoseDeadlockOverReleaseAsync(
        Guid id,
        Func<Task<DateTimeOffset?>> release,
        CancellationToken ct
    ) =>
        _LoseDeadlockAsync(
            release,
            $"SELECT [ChangedAt] FROM {fixture.QualifiedTimeJobsTable} WITH (XLOCK, HOLDLOCK, ROWLOCK, INDEX([IX_TimeJobs_ChangedAt_Id])) WHERE [ChangedAt] IS NOT NULL;",
            $"SELECT [Description] FROM {fixture.QualifiedTimeJobsTable} WITH (HOLDLOCK, ROWLOCK) WHERE [Id] = @id;",
            id,
            ct
        );

    // The competitor holds the definition's occurrence index keys, which the write needs after it locked the definition.
    private Task<TResult> _LoseDeadlockOverCronJobAsync<TResult>(
        Guid cronId,
        Func<Task<TResult>> write,
        CancellationToken ct
    ) =>
        _LoseDeadlockAsync(
            write,
            $"SELECT [Status] FROM {fixture.QualifiedCronJobOccurrencesTable} WITH (XLOCK, HOLDLOCK, ROWLOCK, INDEX([IX_CronJobOccurrences_CronJobId_ScheduledAt_Id])) WHERE [CronJobId] = @id;",
            $"SELECT [Description] FROM {fixture.QualifiedCronJobsTable} WITH (HOLDLOCK, ROWLOCK) WHERE [Id] = @id;",
            cronId,
            ct
        );

    // Runs the write between the competitor's two locks, so SQL Server ends exactly one of them, and the priority makes
    // that the write.
    private async Task<TResult> _LoseDeadlockAsync<TResult>(
        Func<Task<TResult>> write,
        string holdSql,
        string closeCycleSql,
        Guid id,
        CancellationToken ct
    )
    {
        var deadlocksBefore = await _ReadDeadlockCountAsync(ct);
        await using var competitor = (SqlConnection)fixture.CreateConnection();
        await competitor.OpenAsync(ct);
        var (competitorSpid, transaction) = await _BeginHighPriorityTransactionAsync(competitor, ct);
        await using var tx = transaction;
        await _ExecuteAsync(competitor, tx, holdSql, ct, ("@id", id));

        var writeTask = write();
        var blockedTask = _WaitUntilBlockedByAsync(competitorSpid, ct);
        if (await Task.WhenAny(writeTask, blockedTask) == writeTask)
        {
            // The write ended before it reached the competitor's lock: report its own fault, not the wait's timeout.
            await writeTask;
        }

        await blockedTask;
        await _ExecuteAsync(competitor, tx, closeCycleSql, ct, ("@id", id));
        await tx.CommitAsync(ct);

        (await _ReadDeadlockCountAsync(ct))
            .Should()
            .BeGreaterThan(deadlocksBefore, "SQL Server must resolve a real 1205 deadlock");
        return await writeTask;
    }

    private async Task _SeedWaitingChildAsync(
        Guid childId,
        Guid parentId,
        string owner,
        DateTimeOffset lockedUntil,
        CancellationToken ct
    )
    {
        await fixture.SeedTimeJobAsync(
            childId,
            "deadlock-child",
            (int)JobStatus.Idle,
            owner,
            ct,
            lockedUntil: lockedUntil
        );
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET [ParentId] = @parentId WHERE [Id] = @childId;",
            ct,
            ("@parentId", parentId),
            ("@childId", childId)
        );
    }

    private async Task _SeedFillerTimeJobsAsync(int count, CancellationToken ct)
    {
        var padding = new string('x', 800);
        await using var conn = (SqlConnection)fixture.CreateConnection();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        for (var i = 0; i < count; i++)
        {
            await _ExecuteAsync(
                conn,
                tx,
                $"INSERT INTO {fixture.QualifiedTimeJobsTable} "
                    + "([Id], [Function], [Description], [Status], [CreatedAt], [UpdatedAt], [ChangedAt], [Retries], [RetryCount], [ElapsedMilliseconds], [OnNodeDeath], [LeaseGeneration], [LeaseState], [LeaseTakeoverCount], [ContractVersion]) "
                    + "VALUES (@id, 'filler', @desc, 'Succeeded', SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 0, 0, 'Retry', 0, 0, 0, '1');",
                ct,
                ("@id", Guid.NewGuid()),
                ("@desc", padding)
            );
        }

        await tx.CommitAsync(ct);
    }

    private async Task<List<Guid>> _ReadChildrenInSqlServerOrderAsync(Guid parentId, CancellationToken ct)
    {
        var ids = new List<Guid>();
        await using var conn = (SqlConnection)fixture.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
#pragma warning disable CA2100 // Test SQL built from fixture-qualified table name with parameterized parentId.
        cmd.CommandText =
            $"SELECT [Id] FROM {fixture.QualifiedTimeJobsTable} WHERE [ParentId] = @parentId ORDER BY [Id];";
#pragma warning restore CA2100
        cmd.Parameters.AddWithValue("@parentId", parentId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    private async Task<(int Spid, SqlTransaction Transaction)> _BeginHighPriorityTransactionAsync(
        SqlConnection connection,
        CancellationToken ct
    )
    {
        await using (var priority = connection.CreateCommand())
        {
            priority.CommandText = "SET DEADLOCK_PRIORITY HIGH;";
            await priority.ExecuteNonQueryAsync(ct);
        }

        var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using var spidCmd = connection.CreateCommand();
        spidCmd.Transaction = tx;
        spidCmd.CommandText = "SELECT CAST(@@SPID AS int);";
        var spid = (int)(await spidCmd.ExecuteScalarAsync(ct))!;
        return (spid, tx);
    }

    private async Task _WaitUntilBlockedByAsync(int blockingSpid, CancellationToken ct)
    {
        await Eventually.UntilAsync(
            async token =>
            {
                await using var monitor = (SqlConnection)fixture.CreateConnection();
                await monitor.OpenAsync(token);
                await using var cmd = monitor.CreateCommand();
                cmd.CommandText =
                    "SELECT COUNT(*) FROM sys.dm_os_waiting_tasks WHERE blocking_session_id = @spid AND wait_type LIKE 'LCK_M_%';";
                cmd.Parameters.AddWithValue("@spid", blockingSpid);
                return Convert.ToInt32(await cmd.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) > 0;
            },
            _WaitBudget,
            TimeSpan.FromMilliseconds(20),
            cancellationToken: ct,
            conditionExpression: "the store call to block on the competitor transaction's lock"
        );
    }

    private async Task<long> _ReadDeadlockCountAsync(CancellationToken ct)
    {
        await using var conn = (SqlConnection)fixture.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT CAST(cntr_value AS bigint) FROM sys.dm_os_performance_counters "
            + "WHERE object_name LIKE '%:Locks%' AND counter_name = 'Number of Deadlocks/sec' AND instance_name = '_Total';";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task _ExecuteAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string sql,
        CancellationToken ct,
        params (string Name, object Value)[] parameters
    )
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
#pragma warning disable CA2100 // Test SQL built from fixture-qualified table names with parameterized values.
        cmd.CommandText = sql;
#pragma warning restore CA2100
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await cmd.ExecuteNonQueryAsync(ct);
    }
}
