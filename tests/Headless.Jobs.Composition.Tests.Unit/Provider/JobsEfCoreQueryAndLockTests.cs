// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

public sealed class JobsEfCoreQueryAndLockTests : TestBase
{
    [Fact]
    public async Task should_peek_time_job_scheduled_in_final_second_of_max_value()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var maxInstant = new DateTimeOffset(9999, 12, 31, 23, 59, 59, 999, 999, TimeSpan.Zero);
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "ef.edge.max",
            Status = JobStatus.Idle,
            ScheduledAt = maxInstant,
        };
        await harness.Store.AddTimeJobsAsync([job], AbortToken);

        var earliest = await harness.Store.GetEarliestTimeJobsAsync(AbortToken);

        earliest.Jobs.Should().ContainSingle(x => x.Id == job.Id);
    }

    [Fact]
    public async Task should_peek_due_cron_occurrence_when_node_clock_leads_database_clock()
    {
        var skewedNodeClock = new FakeTimeProvider();
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken, timeProvider: skewedNodeClock);
        // wall-clock: SQLite's datetime('now') evaluates the database clock; capture after harness startup for margin.
        var dbNow = DateTimeOffset.UtcNow;
        skewedNodeClock.SetUtcNow(dbNow.AddSeconds(60));

        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.skewed",
            Expression = "0 * * * * *",
            ReconciledThrough = dbNow.AddMinutes(-1),
            NextDueAt = dbNow.AddMinutes(5),
        };
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            Function = cron.Function,
            ScheduledAt = dbNow.AddSeconds(5),
            Status = JobStatus.Idle,
        };
        await harness.Store.InsertCronJobsAsync([cron], AbortToken);
        await harness.Store.InsertCronJobOccurrencesAsync([occurrence], AbortToken);

        var peek = await harness.Store.GetEarliestAvailableCronOccurrenceAsync([], AbortToken);

        peek.Should().NotBeNull("a node whose clock leads the database must still peek due occurrences");
        peek.Id.Should().Be(occurrence.Id);
    }

    [Fact]
    public async Task should_skip_saturated_cluster_concurrency_cron_occurrence_during_peek()
    {
        // wall-clock: SQLite lease liveness checks strftime against the host UTC clock.
        var now = DateTimeOffset.UtcNow;
        var clusterConcurrency = JobsClusterConcurrency.Create(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                ["cron.limited"] = new()
                {
                    CronExpression = "0 * * * * *",
                    Priority = JobPriority.Normal,
                    Delegate = static (_, _, _) => Task.CompletedTask,
                    MaxConcurrency = 0,
                    ClusterMaxConcurrency = 1,
                },
            }
        );
        await using var harness = await _SqliteStoreHarness.CreateAsync(
            AbortToken,
            timeProvider: new FakeTimeProvider(now),
            clusterConcurrency: clusterConcurrency
        );

        var limitedCron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.limited",
            Expression = "0 * * * * *",
            ReconciledThrough = now.AddMinutes(-1),
            NextDueAt = now.AddMinutes(5),
        };
        var unlimitedCron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.unlimited",
            Expression = "0 * * * * *",
            ReconciledThrough = now.AddMinutes(-1),
            NextDueAt = now.AddMinutes(5),
        };
        await harness.Store.InsertCronJobsAsync([limitedCron, unlimitedCron], AbortToken);

        var runningLimited = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = limitedCron.Id,
            Function = limitedCron.Function,
            ScheduledAt = now.AddSeconds(-30),
            Status = JobStatus.InProgress,
        };
        var dueLimited = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = limitedCron.Id,
            Function = limitedCron.Function,
            ScheduledAt = now.AddSeconds(5),
            Status = JobStatus.Idle,
        };
        var dueUnlimited = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = unlimitedCron.Id,
            Function = unlimitedCron.Function,
            ScheduledAt = now.AddSeconds(10),
            Status = JobStatus.Idle,
        };
        await harness.Store.InsertCronJobOccurrencesAsync([runningLimited, dueLimited, dueUnlimited], AbortToken);
        await harness.SetActiveLeaseAsync(
            "CronJobOccurrences",
            runningLimited.Id,
            "node-a",
            now.AddMinutes(5),
            AbortToken
        );

        var peek = await harness.Store.GetEarliestAvailableCronOccurrenceAsync([], AbortToken);

        peek.Should().NotBeNull();
        peek.Id.Should().Be(dueUnlimited.Id, "saturated limited functions must not head-of-line block the cron peek");
    }

    [Fact]
    public async Task should_reclaim_expired_queued_cancelled_workflow_member_without_fabricating_attempt()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var workflowId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        await using (var seedDb = harness.CreateContext())
        {
            seedDb
                .Set<TimeJobEntity>()
                .Add(
                    new TimeJobEntity
                    {
                        Id = jobId,
                        Function = "wf.queued-cancel",
                        WorkflowId = workflowId,
                        Status = JobStatus.Queued,
                        CancelRequested = true,
                        CancelRequestedAt = FixedInstants.LongPast,
                        ScheduledAt = FixedInstants.LongPast,
                    }
                );
            await seedDb.SaveChangesAsync(AbortToken);
        }

        await harness.SetActiveLeaseAsync("TimeJobs", jobId, "dead-node", FixedInstants.LongPast, AbortToken);

        var counts = await harness.Store.ReclaimStalledTimeJobsAsync(AbortToken);

        counts.Cancelled.Should().Be(1);
        var updated = await harness.Store.GetTimeJobByIdAsync(jobId, AbortToken);
        updated!.Status.Should().Be(JobStatus.Cancelled);

        await using var db = harness.CreateContext();
        var attempts = await db.Set<TimeJobAttemptEntity>().Where(a => a.RunId == jobId).ToListAsync(AbortToken);
        attempts.Should().BeEmpty("a Queued row never started and must not get a fabricated attempt record");
    }

    [Fact]
    public async Task should_not_settle_unmoved_queued_member_on_partial_reclaim()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var joinId = Guid.NewGuid();
        var memberA = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "fanout.a",
            JoinId = joinId,
            Status = JobStatus.Queued,
            CancelRequested = true,
            CancelRequestedAt = FixedInstants.LongPast,
            ScheduledAt = FixedInstants.LongPast,
        };
        var memberB = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "fanout.b",
            JoinId = joinId,
            Status = JobStatus.Queued,
            CancelRequested = true,
            CancelRequestedAt = FixedInstants.LongPast,
            ScheduledAt = FixedInstants.LongPast,
        };
        var childOfB = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "fanout.b.child",
            ParentId = memberB.Id,
            RunCondition = RunCondition.OnSuccess,
            Status = JobStatus.Idle,
        };
        await harness.Store.AddTimeJobsAsync([memberA, memberB, childOfB], AbortToken);
        await harness.SetActiveLeaseAsync("TimeJobs", memberA.Id, "dead-node", FixedInstants.LongPast, AbortToken);
        await harness.SetActiveLeaseAsync("TimeJobs", memberB.Id, "dead-node", FixedInstants.LongPast, AbortToken);

        // Renew memberB's lease right before the reclaim UPDATE executes (simulating a concurrent re-claim between
        // candidate selection and ExecuteUpdateAsync) so only memberA moves (partial batch update).
        var intercepted = 0;
        harness.OnNonQueryExecutingAsync = async (command, ct) =>
        {
            if (
                command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("TimeJobs", StringComparison.OrdinalIgnoreCase)
                && Interlocked.CompareExchange(ref intercepted, 1, 0) == 0
            )
            {
                await using var renew = command.Connection!.CreateCommand();
                renew.Transaction = command.Transaction;
                renew.CommandText =
                    "UPDATE TimeJobs SET LeaseExpiresAt = @until, LeaseHolder = 'live-node' WHERE Id = @id";
                var untilParam = renew.CreateParameter();
                untilParam.ParameterName = "@until";
                // wall-clock: SQLite lease comparison evaluates strftime against the host UTC clock.
                untilParam.Value = DateTimeOffset.UtcNow.AddMinutes(10);
                renew.Parameters.Add(untilParam);
                var idParam = renew.CreateParameter();
                idParam.ParameterName = "@id";
                idParam.Value = memberB.Id;
                renew.Parameters.Add(idParam);
                await renew.ExecuteNonQueryAsync(ct);
            }
        };

        var counts = await harness.Store.ReclaimStalledTimeJobsAsync(AbortToken);

        counts.Cancelled.Should().Be(1);
        (await harness.Store.GetTimeJobByIdAsync(memberA.Id, AbortToken))!.Status.Should().Be(JobStatus.Cancelled);
        (await harness.Store.GetTimeJobByIdAsync(memberB.Id, AbortToken))!.Status.Should().Be(JobStatus.Queued);
        var childAfter = (await harness.Store.GetTimeJobByIdAsync(childOfB.Id, AbortToken))!;
        childAfter
            .Status.Should()
            .Be(JobStatus.Idle, "an unmoved Queued row must not have its untimed children settled");
        childAfter
            .ScheduledAt.Should()
            .BeNull("an unmoved Queued row must not have its untimed children stamped with a due time");
    }

    [Fact]
    public async Task should_clear_cancel_requested_at_when_requeuing_cancelled_time_job()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "requeue.cancel-stamp",
            Status = JobStatus.Idle,
            ScheduledAt = FixedInstants.FarFuture,
        };
        await harness.Store.AddTimeJobsAsync([job], AbortToken);
        (await harness.Store.RequestTimeJobCancellationAsync(job.Id, AbortToken)).Should().BeTrue();
        var cancelled = await harness.Store.GetTimeJobByIdAsync(job.Id, AbortToken);
        cancelled!.CancelRequested.Should().BeTrue();
        cancelled.CancelRequestedAt.Should().NotBeNull();

        (await harness.Store.RequeueTimeJobAsync(job.Id, traceParent: null, AbortToken))
            .Should()
            .Be(JobRequeueOutcome.Requeued);

        var requeued = await harness.Store.GetTimeJobByIdAsync(job.Id, AbortToken);
        requeued!.Status.Should().Be(JobStatus.Idle);
        requeued.CancelRequested.Should().BeFalse();
        requeued.CancelRequestedAt.Should().BeNull("requeuing a cancelled time job must clear CancelRequestedAt");
    }

    [Fact]
    public async Task should_clamp_fingerprint_deferral_without_overflow_for_large_maximum_delay()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.fingerprint-overflow",
            Expression = "0 * * * * *",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
            EvaluationFingerprint = "fp-1",
            FingerprintFailureCount = 31,
        };
        await harness.Store.InsertCronJobsAsync([cron], AbortToken);

        var deferred = await harness.Store.DeferStaleFingerprintDefinitionAsync(
            new CronFingerprintDeferRequest
            {
                CronJobId = cron.Id,
                ExpectedScheduleRevision = cron.ScheduleRevision,
                ObservedReconciledThrough = cron.ReconciledThrough,
                ObservedEvaluationFingerprint = cron.EvaluationFingerprint,
                InitialDelay = TimeSpan.FromMinutes(15),
                MaximumDelay = TimeSpan.MaxValue,
            },
            AbortToken
        );

        deferred.Should().BeTrue();
        var updated = await harness.Store.GetCronJobByIdAsync(cron.Id, AbortToken);
        updated!.FingerprintFailureCount.Should().Be(32);
        updated.FingerprintRetryAfter.Should().NotBeNull();
        updated.FingerprintRetryAfter!.Value.Should().BeAfter(FixedInstants.FarFuture);
    }

    [Fact]
    public async Task should_return_empty_page_without_overflow_when_page_offset_exceeds_int_max()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "paging.overflow",
            ScheduledAt = FixedInstants.FarFuture,
        };
        await harness.Store.AddTimeJobsAsync([job], AbortToken);

        var directPage = await harness.Store.GetTimeJobsPaginatedAsync(
            predicate: null,
            pageNumber: int.MaxValue,
            pageSize: 2,
            AbortToken
        );

        directPage.TotalCount.Should().Be(1);
        directPage.Items.Should().BeEmpty("an overflowing page offset must not wrap to a negative Skip");

        await using var db = harness.CreateContext();
        var projectedPage = await db.Set<TimeJobEntity>()
            .AsNoTracking()
            .OrderBy(x => x.Id)
            .ToPaginatedListAsync(pageNumber: 2_147_484, pageSize: 1000, q => q.Select(x => x.Id), AbortToken);

        projectedPage.TotalCount.Should().Be(1);
        projectedPage.Items.Should().BeEmpty("the projected pagination overload must guard against int overflow too");
    }

    [Fact]
    public async Task should_not_match_unarmed_workflow_wait_while_parent_is_not_terminal()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var activeWorkflowId = Guid.NewGuid();
        var activeParent = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "wf.active-parent",
            WorkflowId = activeWorkflowId,
            Status = JobStatus.InProgress,
            ScheduledAt = FixedInstants.LongPast,
        };
        var unarmedWait = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = JobContract.WorkflowWaitFunction,
            WorkflowId = activeWorkflowId,
            ParentId = activeParent.Id,
            RunCondition = RunCondition.OnSuccess,
            Status = JobStatus.Idle,
            ScheduledAt = null,
            SignalName = "order.paid",
            SignalVersion = "1",
            SignalOccurrence = "1",
        };
        var finishedWorkflowId = Guid.NewGuid();
        var finishedParent = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "wf.done-parent",
            WorkflowId = finishedWorkflowId,
            Status = JobStatus.Succeeded,
            ScheduledAt = FixedInstants.LongPast,
            ExecutedAt = FixedInstants.LongPast,
        };
        var timedChild = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "wf.done-child",
            WorkflowId = finishedWorkflowId,
            ParentId = finishedParent.Id,
            RunCondition = RunCondition.OnSuccess,
            Status = JobStatus.Idle,
            ScheduledAt = FixedInstants.FarFuture,
        };
        await using (var seedDb = harness.CreateContext())
        {
            seedDb.Set<TimeJobEntity>().AddRange(activeParent, unarmedWait, finishedParent, timedChild);
            await seedDb.SaveChangesAsync(AbortToken);
        }

        await harness.SetActiveLeaseAsync("TimeJobs", activeParent.Id, "node-a", FixedInstants.FarFuture, AbortToken);

        await using (var db = harness.CreateContext())
        {
            var jobs = db.Set<TimeJobEntity>().AsNoTracking();
            var matched = await jobs.Where(x => x.Id == unarmedWait.Id)
                .WhereClaimableUnderParentTerminalGate(jobs)
                .Select(x => x.Id)
                .ToListAsync(AbortToken);

            matched.Should().BeEmpty("an unarmed workflow wait must be gated by its parent's terminal state");
        }

        // Also confirm all-parents reconciliation does not touch JobSignalKeys for unrelated active workflows.
        var signalKeyReads = 0;
        harness.OnReaderExecutingAsync = (command, _) =>
        {
            if (command.CommandText.Contains("JobSignalKeys", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref signalKeyReads);
            }

            return Task.CompletedTask;
        };

        await harness.Store.ApplyParentTerminalRunConditionsAsync(parentId: null, AbortToken);

        signalKeyReads
            .Should()
            .Be(0, "all-parents reconciliation must not lock or query signal keys for unrelated active workflow waits");
    }

    [Fact]
    public async Task should_propagate_non_unique_db_update_exception_during_cas_cron_claim()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.cas-error",
            Expression = "0 * * * * *",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };
        await harness.Store.InsertCronJobsAsync([cron], AbortToken);

        // Throw a non-unique SQLite I/O error (code 10) on the occurrence INSERT so EF wraps it in DbUpdateException.
        var threw = 0;
        harness.OnReaderExecutingAsync = (command, _) =>
        {
            if (
                command.CommandText.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("CronJobOccurrences", StringComparison.OrdinalIgnoreCase)
                && Interlocked.CompareExchange(ref threw, 1, 0) == 0
            )
            {
                throw new SqliteException("simulated I/O failure", 10);
            }

            return Task.CompletedTask;
        };
        harness.OnNonQueryExecutingAsync = (command, _) =>
        {
            if (
                command.CommandText.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("CronJobOccurrences", StringComparison.OrdinalIgnoreCase)
                && Interlocked.CompareExchange(ref threw, 1, 0) == 0
            )
            {
                throw new SqliteException("simulated I/O failure", 10);
            }

            return Task.CompletedTask;
        };

        var dispatch = new JobManagerDispatchContext(cron.Id)
        {
            FunctionName = cron.Function,
            Expression = cron.Expression,
            ScheduleRevision = cron.ScheduleRevision,
        };

        var act = async () =>
            await harness
                .Store.QueueCronJobOccurrencesAsync((FixedInstants.LongPast, [dispatch]), AbortToken)
                .ToListAsync(AbortToken);

        await act.Should()
            .ThrowAsync<DbUpdateException>("non-unique database failures must not be swallowed as lost claims");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_recover_unique_violation_with_savepoint_regardless_of_auto_savepoints(
        bool disableAutoSavepoints
    )
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(
            AbortToken,
            disableAutoSavepoints: disableAutoSavepoints
        );
        var cronA = new CronJobEntity
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Function = "cron.savepoint-a",
            Expression = "0 * * * * *",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };
        var cronB = new CronJobEntity
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000002"),
            Function = "cron.savepoint-b",
            Expression = "0 * * * * *",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };
        await harness.Store.InsertCronJobsAsync([cronA, cronB], AbortToken);

        // Simulate a concurrent insert winning cronA's (CronJobId, ScheduledAt) unique index right before cronA's
        // SaveChanges INSERT executes, while AutoSavepointsEnabled is false.
        var savepointEvents = new List<string>();
        harness.OnSavepointEvent = savepointEvents.Add;
        var raced = 0;
        harness.OnReaderExecutingAsync = async (command, ct) =>
        {
            if (
                command.CommandText.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("CronJobOccurrences", StringComparison.OrdinalIgnoreCase)
                && Interlocked.CompareExchange(ref raced, 1, 0) == 0
            )
            {
                await using var peer = command.Connection!.CreateCommand();
                peer.Transaction = command.Transaction;
                peer.CommandText =
                    "INSERT INTO CronJobOccurrences (Id, CronJobId, Function, ContractVersion, Status, Disposition, ScheduledAt, CreatedAt, UpdatedAt, ChangedAt, RetryCount, ElapsedMilliseconds, OnNodeDeath, LeaseGeneration, LeaseState, LeaseTakeoverCount) "
                    + "VALUES (@id, @cronId, 'cron.savepoint-a', '1', 'Idle', 'Accounted', @scheduledAt, @scheduledAt, @scheduledAt, @scheduledAt, 0, 0, 'Retry', 0, 0, 0)";
                var pId = peer.CreateParameter();
                pId.ParameterName = "@id";
                pId.Value = Guid.NewGuid();
                peer.Parameters.Add(pId);
                var pCron = peer.CreateParameter();
                pCron.ParameterName = "@cronId";
                pCron.Value = cronA.Id;
                peer.Parameters.Add(pCron);
                var pAt = peer.CreateParameter();
                pAt.ParameterName = "@scheduledAt";
                pAt.Value = FixedInstants.LongPast.UtcDateTime;
                peer.Parameters.Add(pAt);
                await peer.ExecuteNonQueryAsync(ct);
            }
        };

        var dispatchA = new JobManagerDispatchContext(cronA.Id)
        {
            FunctionName = cronA.Function,
            Expression = cronA.Expression,
            ScheduleRevision = cronA.ScheduleRevision,
        };
        var dispatchB = new JobManagerDispatchContext(cronB.Id)
        {
            FunctionName = cronB.Function,
            Expression = cronB.Expression,
            ScheduleRevision = cronB.ScheduleRevision,
        };

        var claimed = await harness
            .Store.QueueCronJobOccurrencesAsync((FixedInstants.LongPast, [dispatchA, dispatchB]), AbortToken)
            .ToListAsync(AbortToken);

        raced.Should().Be(1);
        claimed
            .Should()
            .ContainSingle("cronB must still succeed after cronA's unique violation rolls back to savepoint");
        claimed[0].CronJobId.Should().Be(cronB.Id);
        savepointEvents.Should().Contain("create");
        savepointEvents.Should().Contain("rollback");
        savepointEvents.Should().Contain("release");
    }

    [Fact]
    public async Task should_propagate_live_occurrence_unique_conflict_and_handle_min_value_negative_offset_window()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.conflict.check",
            Expression = "0 0 * * * *",
            Description = "owner",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };
        (await harness.Store.InsertCronJobsAsync([cron], AbortToken)).Should().Be(1);

        // InsertCronJobOccurrencesAsync must NOT swallow a (CronJobId, ScheduledAt) live-occurrence unique conflict
        // when the duplicate has a distinct primary-key Id.
        var occ1 = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            Function = cron.Function,
            ScheduledAt = FixedInstants.LongPast,
            Status = JobStatus.Idle,
        };
        (await harness.Store.InsertCronJobOccurrencesAsync([occ1], AbortToken)).Should().Be(1);

        var differentIdSameInstant = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            Function = cron.Function,
            ScheduledAt = FixedInstants.LongPast,
            Status = JobStatus.Idle,
        };
        var act = () => harness.Store.InsertCronJobOccurrencesAsync([differentIdSameInstant], AbortToken);
        await act.Should()
            .ThrowAsync<DbUpdateException>(
                "a distinct-Id occurrence colliding on (CronJobId, ScheduledAt) must still throw"
            );

        // Negative-offset `to` near DateTimeOffset.MinValue must not underflow when subtracting lateAfter.
        var toWithNegativeOffset = new DateTimeOffset(1, 1, 2, 0, 0, 0, TimeSpan.FromHours(-5));
        var figures = await harness.Store.CountJobRunWindowAsync(
            JobRunKind.TimeJob,
            DateTimeOffset.MinValue,
            toWithNegativeOffset,
            TimeSpan.FromHours(26),
            AbortToken
        );
        figures.Late.Should().Be(0);
    }

    [Fact]
    public async Task should_skip_concurrently_deleted_occurrence_after_cas_cron_claim_grant()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var cronA = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.deleted-a",
            Expression = "0 * * * * *",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };
        var cronB = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.kept-b",
            Expression = "0 * * * * *",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };
        await harness.Store.InsertCronJobsAsync([cronA, cronB], AbortToken);

        // Delete cronA's occurrence right before the post-grant UpdatedAt reload query executes.
        var deleted = 0;
        harness.OnReaderExecutingAsync = async (command, ct) =>
        {
            if (
                command.CommandText.Contains("UpdatedAt", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("CronJobOccurrences", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("IN (", StringComparison.OrdinalIgnoreCase)
                && Interlocked.CompareExchange(ref deleted, 1, 0) == 0
            )
            {
                await harness.ExecuteSqlAsync("DELETE FROM CronJobOccurrences WHERE CronJobId = {0}", [cronA.Id], ct);
            }
        };

        var dispatchA = new JobManagerDispatchContext(cronA.Id)
        {
            FunctionName = cronA.Function,
            Expression = cronA.Expression,
            ScheduleRevision = cronA.ScheduleRevision,
        };
        var dispatchB = new JobManagerDispatchContext(cronB.Id)
        {
            FunctionName = cronB.Function,
            Expression = cronB.Expression,
            ScheduleRevision = cronB.ScheduleRevision,
        };

        var claimed = await harness
            .Store.QueueCronJobOccurrencesAsync((FixedInstants.LongPast, [dispatchA, dispatchB]), AbortToken)
            .ToListAsync(AbortToken);

        deleted.Should().Be(1);
        claimed.Should().ContainSingle("the surviving occurrence must still be yielded after a sibling was deleted");
        claimed[0].CronJobId.Should().Be(cronB.Id);
    }

    [Fact]
    public async Task should_skip_concurrently_deleted_row_after_cas_fallback_claim_grant()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "fallback.deleted-time",
            ScheduledAt = FixedInstants.LongPast,
            Status = JobStatus.Idle,
        };
        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "fallback.deleted-cron",
            Expression = "0 * * * * *",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            Function = cron.Function,
            ScheduledAt = FixedInstants.LongPast,
            Status = JobStatus.Idle,
        };
        await harness.Store.AddTimeJobsAsync([job], AbortToken);
        await harness.Store.InsertCronJobsAsync([cron], AbortToken);
        await harness.Store.InsertCronJobOccurrencesAsync([occurrence], AbortToken);

        // Delete the row right before the post-grant single-row UpdatedAt reload executes.
        var deletedJob = 0;
        var deletedOcc = 0;
        harness.OnReaderExecutingAsync = async (command, ct) =>
        {
            if (
                command.CommandText.Contains("SELECT \"t\".\"UpdatedAt\"", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("FROM \"TimeJobs\"", StringComparison.OrdinalIgnoreCase)
                && Interlocked.CompareExchange(ref deletedJob, 1, 0) == 0
            )
            {
                await harness.ExecuteSqlAsync("DELETE FROM TimeJobs WHERE Id = {0}", [job.Id], ct);
            }
            else if (
                command.CommandText.Contains("SELECT \"c\".\"UpdatedAt\"", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("FROM \"CronJobOccurrences\"", StringComparison.OrdinalIgnoreCase)
                && Interlocked.CompareExchange(ref deletedOcc, 1, 0) == 0
            )
            {
                await harness.ExecuteSqlAsync("DELETE FROM CronJobOccurrences WHERE Id = {0}", [occurrence.Id], ct);
            }
        };

        var claimedJobs = await harness.Store.QueueTimedOutTimeJobsAsync(AbortToken).ToListAsync(AbortToken);
        var claimedOccs = await harness.Store.QueueTimedOutCronJobOccurrencesAsync(AbortToken).ToListAsync(AbortToken);

        deletedJob.Should().Be(1);
        deletedOcc.Should().Be(1);
        claimedJobs.Should().BeEmpty("a row deleted before post-grant reload must be skipped cleanly");
        claimedOccs.Should().BeEmpty("an occurrence deleted before post-grant reload must be skipped cleanly");
    }

    [Fact]
    public async Task should_use_time_provider_consistently_for_sqlite_incompatible_backoff_write_and_claims()
    {
        // Skew FakeTimeProvider 2 hours behind the OS wall clock so any mix with SQLite's julianday('now') diverges.
        // wall-clock: intentional skew relative to SQLite's OS wall clock.
        var skewedClock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddHours(-2));
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken, timeProvider: skewedClock);

        var workflowId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        await using (var seedDb = harness.CreateContext())
        {
            seedDb
                .Set<TimeJobEntity>()
                .Add(
                    new TimeJobEntity
                    {
                        Id = jobId,
                        Function = "wf.backoff-skew",
                        WorkflowId = workflowId,
                        Status = JobStatus.InProgress,
                        ScheduledAt = FixedInstants.LongPast,
                    }
                );
            await seedDb.SaveChangesAsync(AbortToken);
        }

        // wall-clock: lease liveness uses SQLite's clock, so grant a future lease on the OS clock.
        var leaseExpiry = DateTimeOffset.UtcNow.AddMinutes(10);
        await harness.SetActiveLeaseAsync("TimeJobs", jobId, "node-a", leaseExpiry, AbortToken);

        var backedOff = await harness.Store.BackoffIncompatibleWorkflowMemberAsync(
            JobsLeaseTables.TimeJob(jobId, 1),
            TimeSpan.FromMinutes(10),
            AbortToken
        );
        backedOff.Should().BeTrue();

        var afterBackoff = (await harness.Store.GetTimeJobByIdAsync(jobId, AbortToken))!;
        afterBackoff.IncompatibleBackoffUntil.Should().Be(skewedClock.GetUtcNow().AddMinutes(10));

        // Still inside backoff on TimeProvider -> must not be claimed.
        var earlyClaim = await harness.Store.QueueTimeJobsAsync([afterBackoff], AbortToken).ToListAsync(AbortToken);
        earlyClaim.Should().BeEmpty("backoff has not yet elapsed on TimeProvider");

        // Advance TimeProvider past the 10-minute backoff (still >1.5h behind OS wall clock) -> claim must succeed!
        skewedClock.Advance(TimeSpan.FromMinutes(11));
        var claimed = await harness.Store.QueueTimeJobsAsync([afterBackoff], AbortToken).ToListAsync(AbortToken);
        claimed.Should().ContainSingle("both EF filter and inline grant SQL must read TimeProvider on SQLite");
    }

    [Fact]
    public async Task should_not_overflow_count_job_run_window_near_date_time_max_value()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var from = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddHours(24);
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "window.max-due",
            Status = JobStatus.Succeeded,
            ScheduledAt = new DateTimeOffset(9999, 12, 31, 23, 59, 0, TimeSpan.Zero),
            ExecutedAt = from.AddHours(1),
        };
        await harness.Store.AddTimeJobsAsync([job], AbortToken);
        await using (var db = harness.CreateContext())
        {
            db.Set<TimeJobAttemptEntity>()
                .Add(
                    new TimeJobAttemptEntity
                    {
                        RunId = job.Id,
                        Number = 1,
                        OwnerId = "node-a",
                        StartedAt = from.AddHours(1),
                        EndedAt = from.AddHours(1),
                        Outcome = JobAttemptOutcome.Succeeded,
                    }
                );
            await db.SaveChangesAsync(AbortToken);
        }

        var figures = await harness.Store.CountJobRunWindowAsync(
            JobRunKind.TimeJob,
            from,
            to,
            TimeSpan.FromMinutes(10),
            AbortToken
        );
        figures.Succeeded.Should().Be(1);
        figures.Late.Should().Be(0);

        var maxLate = await harness.Store.CountJobRunWindowAsync(
            JobRunKind.TimeJob,
            from,
            to,
            TimeSpan.MaxValue,
            AbortToken
        );
        maxLate.Succeeded.Should().Be(1);
        maxLate.Late.Should().Be(0);
    }

    [Fact]
    public async Task should_reject_invalid_bucket_boundaries_in_count_job_run_bucket_rows()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var t0 = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddHours(1);

        var empty = () =>
            harness.Store.CountJobRunBucketRowsAsync(JobRunKind.TimeJob, new JobRunQuery(), [], AbortToken);
        var single = () =>
            harness.Store.CountJobRunBucketRowsAsync(JobRunKind.TimeJob, new JobRunQuery(), [t0], AbortToken);
        var equal = () =>
            harness.Store.CountJobRunBucketRowsAsync(JobRunKind.TimeJob, new JobRunQuery(), [t0, t0], AbortToken);
        var descending = () =>
            harness.Store.CountJobRunBucketRowsAsync(JobRunKind.TimeJob, new JobRunQuery(), [t1, t0], AbortToken);

        await empty.Should().ThrowAsync<ArgumentException>().WithParameterName("boundaries");
        await single.Should().ThrowAsync<ArgumentException>().WithParameterName("boundaries");
        await equal.Should().ThrowAsync<ArgumentException>().WithParameterName("boundaries");
        await descending.Should().ThrowAsync<ArgumentException>().WithParameterName("boundaries");
    }

    [Fact]
    public async Task should_return_zero_when_dashboard_count_limit_is_not_positive()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "count.limit",
            Status = JobStatus.Failed,
            ScheduledAt = FixedInstants.LongPast,
        };
        await harness.Store.AddTimeJobsAsync([job], AbortToken);
        var scope = new JobOperationScope
        {
            Kind = JobOperationKind.Delete,
            Query = new JobRunQuery(),
            HighWaterMark = FixedInstants.FarFuture,
            ConfirmedAt = FixedInstants.FarFuture,
        };

        (await harness.Store.CountJobRunRowsAsync(JobRunKind.TimeJob, new JobRunQuery(), limit: 0, AbortToken))
            .Should()
            .Be(0);
        (await harness.Store.CountJobRunRowsAsync(JobRunKind.TimeJob, new JobRunQuery(), limit: -1, AbortToken))
            .Should()
            .Be(0);
        (await harness.Store.CountJobOperationTargetsAsync(JobRunKind.TimeJob, scope, limit: 0, AbortToken))
            .Should()
            .Be(0);
        (await harness.Store.CountJobOperationTargetsAsync(JobRunKind.TimeJob, scope, limit: -1, AbortToken))
            .Should()
            .Be(0);
    }

    [Fact]
    public async Task should_reset_disposition_to_accounted_when_requeuing_skipped_cron_occurrence()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.requeue-disposition",
            Expression = "0 * * * * *",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            Function = cron.Function,
            ScheduledAt = FixedInstants.LongPast,
            Status = JobStatus.Skipped,
            SkippedReason = "Cron definition updated",
            Disposition = CronOccurrenceDisposition.ReplacementOwed,
        };
        await harness.Store.InsertCronJobsAsync([cron], AbortToken);
        await harness.Store.InsertCronJobOccurrencesAsync([occurrence], AbortToken);

        (await harness.Store.RequeueCronJobOccurrenceAsync(occurrence.Id, traceParent: null, AbortToken))
            .Should()
            .Be(JobRequeueOutcome.Requeued);

        await using var db = harness.CreateContext();
        var reloaded = await db.Set<CronJobOccurrenceEntity>().SingleAsync(x => x.Id == occurrence.Id, AbortToken);
        reloaded.Status.Should().Be(JobStatus.Idle);
        reloaded.SkippedReason.Should().BeNull();
        reloaded
            .Disposition.Should()
            .Be(
                CronOccurrenceDisposition.Accounted,
                "requeuing a skipped occurrence must reset Disposition to Accounted"
            );
    }

    [Fact]
    public async Task should_skip_duplicate_ids_on_cron_and_occurrence_inserts_and_unknown_ids_on_cron_updates()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var existingCron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.existing",
            Expression = "0 0 * * * *",
            Description = "original",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };
        (await harness.Store.InsertCronJobsAsync([existingCron], AbortToken)).Should().Be(1);

        var newCronId = Guid.NewGuid();
        var duplicateCron = new CronJobEntity
        {
            Id = existingCron.Id,
            Function = "cron.existing",
            Expression = "0 */5 * * * *",
            Description = "duplicate-ignored",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };
        var newCronFirst = new CronJobEntity
        {
            Id = newCronId,
            Function = "cron.new",
            Expression = "0 */10 * * * *",
            Description = "first-wins",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };
        var newCronIntraBatchDuplicate = new CronJobEntity
        {
            Id = newCronId,
            Function = "cron.new",
            Expression = "0 */15 * * * *",
            Description = "second-skipped",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };

        var insertedCrons = await harness.Store.InsertCronJobsAsync(
            [duplicateCron, newCronFirst, newCronIntraBatchDuplicate],
            AbortToken
        );
        insertedCrons.Should().Be(1, "existing and intra-batch duplicate cron ids must be skipped");
        (await harness.Store.GetCronJobByIdAsync(existingCron.Id, AbortToken))!.Description.Should().Be("original");
        (await harness.Store.GetCronJobByIdAsync(newCronId, AbortToken))!.Description.Should().Be("first-wins");

        var unknownCron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.unknown",
            Expression = "0 0 * * * *",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };
        var updatedExisting = (await harness.Store.GetCronJobByIdAsync(existingCron.Id, AbortToken))!;
        updatedExisting.Description = "updated";

        var updatedCrons = await harness.Store.UpdateCronJobsAsync([unknownCron, updatedExisting], AbortToken);
        updatedCrons.Should().Be(1, "unknown cron ids must be skipped without aborting the batch");
        (await harness.Store.GetCronJobByIdAsync(existingCron.Id, AbortToken))!.Description.Should().Be("updated");

        var existingOcc = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = existingCron.Id,
            Function = existingCron.Function,
            ScheduledAt = FixedInstants.LongPast,
            Status = JobStatus.Idle,
        };
        (await harness.Store.InsertCronJobOccurrencesAsync([existingOcc], AbortToken)).Should().Be(1);

        var newOccId = Guid.NewGuid();
        var dupOcc = new CronJobOccurrenceEntity
        {
            Id = existingOcc.Id,
            CronJobId = existingCron.Id,
            Function = existingCron.Function,
            ScheduledAt = FixedInstants.LongPast.AddMinutes(5),
            Status = JobStatus.Idle,
        };
        var newOccFirst = new CronJobOccurrenceEntity
        {
            Id = newOccId,
            CronJobId = existingCron.Id,
            Function = existingCron.Function,
            ScheduledAt = FixedInstants.LongPast.AddMinutes(10),
            Status = JobStatus.Idle,
        };
        var newOccDup = new CronJobOccurrenceEntity
        {
            Id = newOccId,
            CronJobId = existingCron.Id,
            Function = existingCron.Function,
            ScheduledAt = FixedInstants.LongPast.AddMinutes(20),
            Status = JobStatus.Idle,
        };

        var insertedOccs = await harness.Store.InsertCronJobOccurrencesAsync(
            [dupOcc, newOccFirst, newOccDup],
            AbortToken
        );
        insertedOccs.Should().Be(1, "existing and intra-batch duplicate occurrence ids must be skipped");
    }

    [Fact]
    public async Task should_normalize_non_zero_time_of_day_bounds_in_daily_status_counts()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        var day1Start = new DateTimeOffset(2026, 7, 1, 0, 5, 0, TimeSpan.Zero);
        var day2End = new DateTimeOffset(2026, 7, 2, 23, 55, 0, TimeSpan.Zero);

        var job1 = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "daily.bounds",
            ScheduledAt = day1Start,
            Status = JobStatus.Succeeded,
        };
        var job2 = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "daily.bounds",
            ScheduledAt = day2End,
            Status = JobStatus.Failed,
        };
        await harness.Store.AddTimeJobsAsync([job1, job2], AbortToken);

        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "daily.cron",
            Expression = "0 0 * * * *",
            ReconciledThrough = FixedInstants.LongPast,
            NextDueAt = FixedInstants.FarFuture,
        };
        await harness.Store.InsertCronJobsAsync([cron], AbortToken);
        var occ1 = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            Function = cron.Function,
            ScheduledAt = day1Start,
            Status = JobStatus.Succeeded,
        };
        var occ2 = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            Function = cron.Function,
            ScheduledAt = day2End,
            Status = JobStatus.Failed,
        };
        await harness.Store.InsertCronJobOccurrencesAsync([occ1, occ2], AbortToken);

        // Non-zero time-of-day bounds on both startDate (15:30) and endDate (04:15) must still count full UTC days.
        var startWithTime = new DateTime(2026, 7, 1, 15, 30, 0, DateTimeKind.Utc);
        var endWithTime = new DateTime(2026, 7, 2, 4, 15, 0, DateTimeKind.Utc);
        var expectedDay1 = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);
        var expectedDay2 = new DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc);

        var timeCounts = await harness.Store.GetTimeJobDailyStatusCountsAsync(startWithTime, endWithTime, AbortToken);
        var cronAllCounts = await harness.Store.GetCronOccurrenceDailyStatusCountsAsync(
            startWithTime,
            endWithTime,
            AbortToken
        );
        var cronDefCounts = await harness.Store.GetCronOccurrenceDailyStatusCountsAsync(
            cron.Id,
            startWithTime,
            endWithTime,
            AbortToken
        );

        timeCounts
            .Should()
            .BeEquivalentTo([(expectedDay1, JobStatus.Succeeded, 1), (expectedDay2, JobStatus.Failed, 1)]);
        cronAllCounts
            .Should()
            .BeEquivalentTo([(expectedDay1, JobStatus.Succeeded, 1), (expectedDay2, JobStatus.Failed, 1)]);
        cronDefCounts
            .Should()
            .BeEquivalentTo([(expectedDay1, JobStatus.Succeeded, 1), (expectedDay2, JobStatus.Failed, 1)]);
    }

    [Fact]
    public async Task should_project_schedule_revision_timezone_and_pause_state_on_earliest_cron_occurrence_peek()
    {
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken);
        // wall-clock: SQLite's datetime('now') evaluates the database clock; keep due time within the 1s peek window.
        var dbNow = DateTimeOffset.UtcNow;
        var cron = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.edited.fence",
            Expression = "0 * * * * *",
            TimeZoneId = "UTC",
            IsPaused = false,
            ScheduleRevision = 3,
            ReconciledThrough = dbNow.AddMinutes(-1),
            NextDueAt = dbNow.AddMinutes(5),
        };
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CronJobId = cron.Id,
            Function = cron.Function,
            ScheduledAt = dbNow.AddSeconds(2),
            Status = JobStatus.Idle,
        };
        await harness.Store.InsertCronJobsAsync([cron], AbortToken);
        await harness.Store.InsertCronJobOccurrencesAsync([occurrence], AbortToken);

        var peek = await harness.Store.GetEarliestAvailableCronOccurrenceAsync([], AbortToken);

        peek.Should().NotBeNull();
        peek.CronJob.ScheduleRevision.Should().Be(3);
        peek.CronJob.TimeZoneId.Should().Be("UTC");
        peek.CronJob.IsPaused.Should().BeFalse();

        // Build the dispatch context exactly as InternalJobsManager does from the peeked occurrence, and verify claim fencing.
        var dispatch = new JobManagerDispatchContext(peek.CronJobId)
        {
            FunctionName = peek.CronJob.Function,
            Expression = peek.CronJob.Expression,
            TimeZoneId = peek.CronJob.TimeZoneId,
            IsPaused = peek.CronJob.IsPaused,
            ScheduleRevision = peek.CronJob.ScheduleRevision,
            Retries = peek.CronJob.Retries,
            RetryDelays = peek.CronJob.RetryDelays,
            OnNodeDeath = peek.CronJob.OnNodeDeath,
            NextCronOccurrence = new NextCronOccurrence(peek.Id, peek.CreatedAt) { RecoveredFrom = peek.RecoveredFrom },
        };

        var claimed = await harness
            .Store.QueueCronJobOccurrencesAsync((peek.ScheduledAt, [dispatch]), AbortToken)
            .ToListAsync(AbortToken);

        claimed.Should().ContainSingle().Which.Id.Should().Be(occurrence.Id);
    }

    [Fact]
    public async Task should_return_store_clock_when_stale_fingerprint_sweep_is_empty()
    {
        var now = new DateTimeOffset(2026, 6, 15, 10, 30, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        await using var harness = await _SqliteStoreHarness.CreateAsync(AbortToken, timeProvider: clock);

        var emptyTablePage = await harness.Store.GetStaleFingerprintDefinitionsAsync(
            new CronFingerprintSweepRequest { CurrentFingerprints = ["current"], Limit = 10 },
            AbortToken
        );

        emptyTablePage.Candidates.Should().BeEmpty();
        emptyTablePage.StoreNow.Should().Be(now);

        var upToDate = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "cron.current.fp",
            Expression = "0 * * * * *",
            EvaluationFingerprint = "current",
            ReconciledThrough = now.AddMinutes(-1),
            NextDueAt = now.AddMinutes(5),
        };
        await harness.Store.InsertCronJobsAsync([upToDate], AbortToken);

        var noStalePage = await harness.Store.GetStaleFingerprintDefinitionsAsync(
            new CronFingerprintSweepRequest { CurrentFingerprints = ["current"], Limit = 10 },
            AbortToken
        );

        noStalePage.Candidates.Should().BeEmpty();
        noStalePage.StoreNow.Should().Be(now);
    }

    private sealed class _SqliteStoreHarness : IAsyncDisposable
    {
        private readonly string _dbPath;
        private readonly ServiceProvider _services;
        private readonly DbContextOptions<JobsDbContext> _options;
        private readonly _CommandInterceptor _interceptor;
        private readonly _TransactionInterceptor _txInterceptor;

        private _SqliteStoreHarness(
            string dbPath,
            ServiceProvider services,
            DbContextOptions<JobsDbContext> options,
            _CommandInterceptor interceptor,
            _TransactionInterceptor txInterceptor,
            JobsEfCorePersistenceProvider<JobsDbContext> store
        )
        {
            _dbPath = dbPath;
            _services = services;
            _options = options;
            _interceptor = interceptor;
            _txInterceptor = txInterceptor;
            Store = store;
        }

        public JobsEfCorePersistenceProvider<JobsDbContext> Store { get; }

        public Func<DbCommand, CancellationToken, Task>? OnNonQueryExecutingAsync
        {
            set => _interceptor.OnNonQueryExecutingAsync = value;
        }

        public Func<DbCommand, CancellationToken, Task>? OnReaderExecutingAsync
        {
            set => _interceptor.OnReaderExecutingAsync = value;
        }

        public Action<string>? OnSavepointEvent
        {
            set => _txInterceptor.OnSavepointEvent = value;
        }

        public JobsDbContext CreateContext() => new(_options);

        public async Task ExecuteSqlAsync(string sql, object[] parameters, CancellationToken ct)
        {
            await using var ctx = new JobsDbContext(_options);
#pragma warning disable EF1002 // Test helper passes compile-time SQL templates.
            await ctx.Database.ExecuteSqlRawAsync(sql, parameters, ct);
#pragma warning restore EF1002
        }

        public async Task SetActiveLeaseAsync(
            string table,
            Guid id,
            string holder,
            DateTimeOffset expiresAt,
            CancellationToken ct
        )
        {
            await using var ctx = new JobsDbContext(_options);
#pragma warning disable EF1002 // Test helper passes compile-time table constants.
            await ctx.Database.ExecuteSqlRawAsync(
                $"UPDATE {table} SET LeaseGeneration = 1, LeaseState = 1, LeaseHolder = {{0}}, LeaseExpiresAt = {{1}} WHERE Id = {{2}}",
                [holder, expiresAt, id],
                ct
            );
#pragma warning restore EF1002
        }

        public static async Task<_SqliteStoreHarness> CreateAsync(
            CancellationToken ct,
            TimeProvider? timeProvider = null,
            JobsClusterConcurrency? clusterConcurrency = null,
            bool disableAutoSavepoints = false
        )
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"headless-jobs-ef-query-lock-{Guid.NewGuid():N}.db");
            var interceptor = new _CommandInterceptor();
            var txInterceptor = new _TransactionInterceptor();
            var services = new ServiceCollection()
                .AddEntityFrameworkSqlite()
                .AddSingleton(new JobsEfCoreOptionBuilder())
                .AddSingleton(new JobsStorageOptions())
                .AddSingleton(new JobsSqlDialect(SqliteDialect.Instance))
                .BuildServiceProvider();

            var options = new DbContextOptionsBuilder<JobsDbContext>()
                .UseSqlite($"Data Source={dbPath};Pooling=False")
                .UseApplicationServiceProvider(services)
                .AddInterceptors(interceptor, txInterceptor)
                .Options;

            await using (var schema = new JobsDbContext(options))
            {
                await schema.Database.EnsureCreatedAsync(ct);
            }

            var clock = timeProvider ?? new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
            var owner = Substitute.For<IJobsOwnerIdentity>();
            owner.DisplayOwner.Returns("node-a");
            owner
                .TryGetStampOwner(out Arg.Any<string?>())
                .Returns(call =>
                {
                    call[0] = "node-a";
                    return true;
                });
            var opts = new SchedulerOptionsBuilder();
            var guids = new SequentialGuidGenerator(SequentialGuidType.Version7);
            var factory = new _Factory(options, disableAutoSavepoints);
            var store = new JobsEfCorePersistenceProvider<JobsDbContext>(
                factory,
                options,
                clock,
                guids,
                owner,
                opts,
                cache: null,
                new EfCoreCasJobsClaimStrategy<JobsDbContext>(factory, clock, guids, owner, opts),
                NullLogger.Instance,
                clusterConcurrency: clusterConcurrency
            );

            return new _SqliteStoreHarness(dbPath, services, options, interceptor, txInterceptor, store);
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var path = _dbPath + suffix;
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }

        private sealed class _Factory(DbContextOptions<JobsDbContext> options, bool disableAutoSavepoints)
            : IDbContextFactory<JobsDbContext>
        {
            public JobsDbContext CreateDbContext()
            {
                var context = new JobsDbContext(options);
                if (disableAutoSavepoints)
                {
                    context.Database.AutoSavepointsEnabled = false;
                }

                return context;
            }
        }

        private sealed class _CommandInterceptor : DbCommandInterceptor
        {
            public Func<DbCommand, CancellationToken, Task>? OnNonQueryExecutingAsync { get; set; }

            public Func<DbCommand, CancellationToken, Task>? OnReaderExecutingAsync { get; set; }

            public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
                DbCommand command,
                CommandEventData eventData,
                InterceptionResult<int> result,
                CancellationToken cancellationToken = default
            )
            {
                if (OnNonQueryExecutingAsync is { } hook)
                {
                    await hook(command, cancellationToken);
                }

                return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
            }

            public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                DbCommand command,
                CommandEventData eventData,
                InterceptionResult<DbDataReader> result,
                CancellationToken cancellationToken = default
            )
            {
                if (OnReaderExecutingAsync is { } hook)
                {
                    await hook(command, cancellationToken);
                }

                return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
            }
        }

        private sealed class _TransactionInterceptor : DbTransactionInterceptor
        {
            public Action<string>? OnSavepointEvent { get; set; }

            public override ValueTask<InterceptionResult> CreatingSavepointAsync(
                DbTransaction transaction,
                TransactionEventData eventData,
                InterceptionResult result,
                CancellationToken cancellationToken = default
            )
            {
                OnSavepointEvent?.Invoke("create");
                return base.CreatingSavepointAsync(transaction, eventData, result, cancellationToken);
            }

            public override ValueTask<InterceptionResult> RollingBackToSavepointAsync(
                DbTransaction transaction,
                TransactionEventData eventData,
                InterceptionResult result,
                CancellationToken cancellationToken = default
            )
            {
                OnSavepointEvent?.Invoke("rollback");
                return base.RollingBackToSavepointAsync(transaction, eventData, result, cancellationToken);
            }

            public override ValueTask<InterceptionResult> ReleasingSavepointAsync(
                DbTransaction transaction,
                TransactionEventData eventData,
                InterceptionResult result,
                CancellationToken cancellationToken = default
            )
            {
                OnSavepointEvent?.Invoke("release");
                return base.ReleasingSavepointAsync(transaction, eventData, result, cancellationToken);
            }
        }
    }
}
