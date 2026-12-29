// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Globalization;
using AwesomeAssertions.Execution;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>Runs the workflow waits and typed external signals conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlSignalConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsSignalConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    [Fact]
    public async Task postgres_expiry_sweeps_bound_future_only_index_scans_with_statement_timestamp()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "pg-sweep-plan",
            configureJobs: static jobs =>
            {
                jobs.AddModule<SignalTestModule>();
                jobs.ConfigureScheduler(scheduler => scheduler.MaxUnmatchedSignalReplies = 500);
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var now = host.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var future = now.AddDays(30);
        await using (
            var db = await host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(ct)
        )
        {
            for (var i = 0; i < 200; i++)
            {
                db.Set<JobSignalKeyEntity>()
                    .Add(
                        new JobSignalKeyEntity
                        {
                            ScopeKey = "S",
                            SignalName = "pg.plan.unmatched",
                            Occurrence = $"u-{i:D4}",
                            State = JobSignalKeyState.Unmatched,
                            PayloadVersion = "v1",
                            PayloadDigest = new string('a', 64),
                            ReceivedAt = now,
                            EarlyReplyExpiresAt = future.AddSeconds(i),
                        }
                    );
                db.Set<JobSignalKeyEntity>()
                    .Add(
                        new JobSignalKeyEntity
                        {
                            ScopeKey = "S",
                            SignalName = "pg.plan.tombstone",
                            Occurrence = $"t-{i:D4}",
                            State = JobSignalKeyState.Closed,
                            ClosedAt = now,
                            WorkflowDeletedAt = now,
                            TombstoneExpiresAt = future.AddSeconds(i),
                        }
                    );
            }

            await db.SaveChangesAsync(ct);
            await db.Database.ExecuteSqlRawAsync("ANALYZE headless.job_signal_keys;", ct);
        }

        // Sweep deletes nothing on a future-only dataset.
        var swept = await host.Persistence.SweepExpiredSignalKeysAsync(50, ct);
        swept.ExpiredUnmatchedReplies.Should().BeEmpty();
        swept.DeletedTombstones.Should().Be(0);

        // Verify EXPLAIN plans bind statement_timestamp() as an Index Cond on both filtered indexes (0 rows inspected).
        await using var conn = new NpgsqlConnection(Fixture.ConnectionString);
        await conn.OpenAsync(ct);

        async Task<string> explainAsync(string sql)
        {
            await using var cmd = new NpgsqlCommand($"EXPLAIN (ANALYZE, FORMAT TEXT) {sql}", conn);
            var lines = new List<string>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                lines.Add(reader.GetString(0));
            }

            return string.Join('\n', lines);
        }

        var unmatchedPlan = await explainAsync(
            """
            WITH doomed AS MATERIALIZED (
                SELECT ctid
                FROM headless.job_signal_keys
                WHERE state = 'Unmatched'
                  AND owner_job_id IS NULL
                  AND early_reply_expires_at IS NOT NULL
                  AND early_reply_expires_at <= statement_timestamp()
                ORDER BY early_reply_expires_at
                LIMIT 50
                FOR UPDATE SKIP LOCKED
            )
            DELETE FROM headless.job_signal_keys AS target
            USING doomed
            WHERE target.ctid = doomed.ctid
            """
        );
        unmatchedPlan.Should().Contain("ix_job_signal_keys_early_reply_expires_at");
        unmatchedPlan.Should().Contain("Index Cond:");
        unmatchedPlan.Should().Contain("CTE Scan on doomed", "the limited search must run once");

        var tombstonePlan = await explainAsync(
            """
            WITH doomed AS MATERIALIZED (
                SELECT ctid
                FROM headless.job_signal_keys
                WHERE owner_job_id IS NULL
                  AND state IN ('Consumed', 'Closed')
                  AND tombstone_expires_at IS NOT NULL
                  AND tombstone_expires_at <= statement_timestamp()
                ORDER BY tombstone_expires_at
                LIMIT 50
                FOR UPDATE SKIP LOCKED
            )
            DELETE FROM headless.job_signal_keys AS target
            USING doomed
            WHERE target.ctid = doomed.ctid
            """
        );
        tombstonePlan.Should().Contain("ix_job_signal_keys_tombstone_expires_at");
        tombstonePlan.Should().Contain("Index Cond:");
        tombstonePlan.Should().Contain("CTE Scan on doomed", "the limited search must run once");
    }

    [Fact]
    public async Task postgres_expiry_sweeps_stay_within_the_batch_size_under_a_rescanning_plan()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "pg-sweep-batch",
            configureJobs: static jobs => jobs.AddModule<SignalTestModule>(),
            interceptor: new RescanningPlanInterceptor(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var expiredAt = host.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddHours(-1);
        await using var db = await host
            .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(ct);

        // One save per pair, so the rows lie on disk in expiry order. The rescanning plan deletes past the limit only
        // while the outer scan meets the rows in the order the subquery returns them.
        for (var i = 0; i < 3; i++)
        {
            db.Set<JobSignalKeyEntity>()
                .Add(
                    new JobSignalKeyEntity
                    {
                        ScopeKey = "S",
                        SignalName = "pg.batch.unmatched",
                        Occurrence = $"u-{i}",
                        State = JobSignalKeyState.Unmatched,
                        PayloadVersion = "v1",
                        PayloadDigest = new string('a', 64),
                        ReceivedAt = expiredAt,
                        EarlyReplyExpiresAt = expiredAt.AddSeconds(i),
                    }
                );
            db.Set<JobSignalKeyEntity>()
                .Add(
                    new JobSignalKeyEntity
                    {
                        ScopeKey = "S",
                        SignalName = "pg.batch.tombstone",
                        Occurrence = $"t-{i}",
                        State = JobSignalKeyState.Closed,
                        ClosedAt = expiredAt,
                        WorkflowDeletedAt = expiredAt,
                        TombstoneExpiresAt = expiredAt.AddSeconds(i),
                    }
                );

            await db.SaveChangesAsync(ct);
        }

        await db.Database.ExecuteSqlRawAsync("ANALYZE headless.job_signal_keys;", ct);

        // Guard against a vacuous pass: under these planner settings an IN subquery that locks its rows runs again for
        // every outer row and skips what the statement already deleted, so LIMIT 1 removes all three.
        await db
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var overDeleted = await db.Database.ExecuteSqlRawAsync(
                    """
                    DELETE FROM headless.job_signal_keys
                    WHERE ctid IN (
                        SELECT ctid
                        FROM headless.job_signal_keys
                        WHERE state = 'Unmatched'
                          AND owner_job_id IS NULL
                          AND early_reply_expires_at IS NOT NULL
                          AND early_reply_expires_at <= statement_timestamp()
                        ORDER BY early_reply_expires_at
                        LIMIT 1
                        FOR UPDATE SKIP LOCKED
                    );
                    """,
                    ct
                );
                overDeleted.Should().Be(3, "the sweep must be tested against the plan that reruns its subquery");
                await transaction.RollbackAsync(ct);
            });

        var swept = await host.Persistence.SweepExpiredSignalKeysAsync(maxBatchSize: 1, ct);

        using var scope = new AssertionScope();
        swept.ExpiredUnmatchedReplies.Should().ContainSingle();
        swept.DeletedTombstones.Should().Be(1);
        (await db.Set<JobSignalKeyEntity>().CountAsync(ct)).Should().Be(4);
    }

    [Fact]
    public async Task postgres_repeatable_read_fences_stale_snapshot_unmatched_quota()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "pg-rr-quota",
            configureJobs: static jobs =>
            {
                jobs.AddModule<SignalTestModule>();
                jobs.ConfigureScheduler(scheduler => scheduler.MaxUnmatchedSignalReplies = 1);
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var corr = Guid.NewGuid().ToString("N");
        var key = JobsSignalScenarios.PaymentKeyV1;
        var receipt = new PaymentReceipt("rr", 10m);

        // Open a caller-managed REPEATABLE READ unit of work and establish its snapshot BEFORE T2 commits occ1.
        await using var scope = host.Services.CreateAsyncScope();
        await using var db = await scope
            .ServiceProvider.GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(ct);
        var uowFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        await uowFactory.RunAsync(
            db,
            async (unit, _) =>
            {
                // First query fixes T1's REPEATABLE READ snapshot at 0 unmatched replies.
                (await db.Set<JobSignalKeyEntity>().CountAsync(ct)).Should().Be(0);

                // Competing transaction T2 commits an unmatched reply, filling the cap (1).
#pragma warning disable HF2002 // The rival signal commits on its own on purpose, to make the snapshot of the unit stale.
                (await host.Scheduler.SignalAsync(key, $"rr-1-{corr}", receipt, ct))
                    .Should()
                    .Be(JobSignalOutcome.Stored);
#pragma warning restore HF2002

                // T1 now tries to send a distinct occurrence under its stale REPEATABLE READ snapshot: the shared
                // quota-bucket write must fence it with a retriable 40001 serialization conflict instead of admitting a
                // 2nd unmatched reply.
                var staleSend = () => unit.Jobs.SignalAsync(key, $"rr-2-{corr}", receipt, ct);
                var ex = await staleSend.Should().ThrowAsync<Exception>();
                var pgEx = _FindPostgresException(ex.Which);
                pgEx.Should()
                    .NotBeNull("stale REPEATABLE READ snapshot must raise PostgreSQL 40001 serialization conflict");
                pgEx!.SqlState.Should().Be(PostgresErrorCodes.SerializationFailure);

                // The snapshot is stale and the transaction aborted: there is nothing to commit.
                await unit.RollbackAsync();
            },
            IsolationLevel.RepeatableRead,
            ct
        );

        // Confirm only 1 unmatched reply exists in the store.
        (await host.Persistence.GetUnmatchedSignalRepliesAsync(10, ct)).Should().ContainSingle();
    }

    [Fact]
    public async Task workflow_enqueue_handles_backward_clock_step_between_unmatched_attach_and_expired_delete()
    {
        var ct = AbortToken;
        var expiryInstant = new DateTimeOffset(2030, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var clockSchema = $"clock_step_{Guid.NewGuid():N}";
        await using (var setupConn = new NpgsqlConnection(Fixture.ConnectionString))
        {
            await setupConn.OpenAsync(ct);
            var afterLiteral = expiryInstant.AddSeconds(10).ToString("O", CultureInfo.InvariantCulture);
            var beforeLiteral = expiryInstant.AddSeconds(-10).ToString("O", CultureInfo.InvariantCulture);
            await using var setupCmd = new NpgsqlCommand(
                $"""
                CREATE SCHEMA "{clockSchema}";
                CREATE FUNCTION "{clockSchema}".clock_timestamp() RETURNS timestamptz
                LANGUAGE sql VOLATILE AS $clock$
                    SELECT CASE
                        WHEN pg_catalog.current_query() LIKE '%DELETE FROM%'
                            THEN TIMESTAMPTZ '{beforeLiteral}'
                        ELSE TIMESTAMPTZ '{afterLiteral}'
                    END
                $clock$;
                """,
                setupConn
            );
            await setupCmd.ExecuteNonQueryAsync(ct);
        }

        try
        {
            var interceptor = new SearchPathClockInterceptor(clockSchema);
            await using var host = await Fixture.StartHostAsync(
                "pg-clock-step-back",
                configureJobs: static jobs => jobs.AddModule<SignalTestModule>(),
                interceptor: interceptor,
                runBackgroundServices: false,
                cancellationToken: ct
            );

            var occurrence = $"clock-step-{Guid.NewGuid():N}";
            await using (
                var db = await host
                    .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
                    .CreateDbContextAsync(ct)
            )
            {
                db.Set<JobSignalKeyEntity>()
                    .Add(
                        new JobSignalKeyEntity
                        {
                            ScopeKey = "S",
                            SignalName = JobsSignalScenarios.PaymentKeyV1.Name,
                            Occurrence = occurrence,
                            State = JobSignalKeyState.Unmatched,
                            PayloadVersion = JobsSignalScenarios.PaymentKeyV1.Version,
                            PayloadDigest = new string('a', 64),
                            PendingPayload = [1, 2, 3],
                            ReceivedAt = expiryInstant.AddSeconds(-30),
                            EarlyReplyExpiresAt = expiryInstant,
                        }
                    );
                await db.SaveChangesAsync(ct);
            }

            // Enqueue a workflow targeting the same key: if attach and expired-delete read separate clocks and the
            // clock steps backward across expiryInstant between them, neither matches and inserting the Reserved key
            // fails with a unique violation.
            var builder = JobWorkflow.Named("clock-step-back").Start(new SignalStepArgs("cs", "start"));
            builder
                .Root.Named("start")
                .WaitFor(JobsSignalScenarios.PaymentKeyV1, occurrence, TimeSpan.FromMinutes(5))
                .Named("wait");

            var workflowId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);
            workflowId.Should().NotBe(Guid.Empty);

            await using (
                var db = await host
                    .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
                    .CreateDbContextAsync(ct)
            )
            {
                var reserved = await db.Set<JobSignalKeyEntity>()
                    .AsNoTracking()
                    .SingleAsync(
                        x => x.SignalName == JobsSignalScenarios.PaymentKeyV1.Name && x.Occurrence == occurrence,
                        ct
                    );
                reserved.State.Should().Be(JobSignalKeyState.Reserved);
                reserved.WorkflowId.Should().Be(workflowId);
                reserved.PayloadDigest.Should().BeNull("the expired unmatched reply should have been replaced");
            }
        }
        finally
        {
            await using var cleanupConn = new NpgsqlConnection(Fixture.ConnectionString);
            await cleanupConn.OpenAsync(ct);
            await using var cleanupCmd = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{clockSchema}\" CASCADE;",
                cleanupConn
            );
            await cleanupCmd.ExecuteNonQueryAsync(ct);
            NpgsqlConnection.ClearPool(cleanupConn);
        }
    }

    [Fact]
    public async Task complete_workflow_dead_branch_pruning_locks_completion_row_before_signal_keys()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "pg-wf-dead-lock",
            configureJobs: static jobs => jobs.AddModule<SignalTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var corr = Guid.NewGuid().ToString("N");
        var occurrence = $"pg-dead-branch-{corr}";
        var now = host.Services.GetRequiredService<TimeProvider>().GetUtcNow();

        var builder = JobWorkflow
            .Named("pg-dead-branch-lock-order")
            .Deadline(TimeSpan.FromMinutes(10))
            .Start(new SignalStepArgs(corr, "start"));
        builder
            .Root.Named("start")
            .Catch(new SignalStepArgs(corr, "catch-step"))
            .WaitFor(JobsSignalScenarios.PaymentKeyV1, occurrence, TimeSpan.FromMinutes(5))
            .Named("dead-wait");
        var workflowId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);

        var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(host.Persistence, workflowId, ct);
        var deadWaitId = steps.Single(s => string.Equals(s.StepName, "dead-wait", StringComparison.Ordinal)).Id;
        Guid completionId;

        await using (
            var db = await host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(ct)
        )
        {
            completionId = await db.Set<TimeJobEntity>()
                .AsNoTracking()
                .Where(x => x.WorkflowId == workflowId && x.Function == JobContract.WorkflowCompletionFunction)
                .Select(x => x.Id)
                .SingleAsync(ct);

            await db.Set<TimeJobEntity>()
                .Where(x => x.Id == workflowId)
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(x => x.Status, JobStatus.Succeeded)
                            .SetProperty(x => x.ExecutedAt, now.AddMinutes(-10)),
                    ct
                );
            await db.Set<TimeJobEntity>()
                .Where(x => x.Id == completionId)
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(x => x.Status, JobStatus.Queued)
                            .SetProperty(x => x.ScheduledAt, now.AddMinutes(-5))
                            .SetProperty(x => x.Lease.State, RowLeaseState.Active)
                            .SetProperty(x => x.Lease.Holder, "test-owner")
                            .SetProperty(x => x.Lease.Generation, 1L)
                            .SetProperty(x => x.Lease.ExpiresAt, now.AddMinutes(5)),
                    ct
                );
            await db.Set<JobWorkflowInstanceEntity>()
                .Where(x => x.Id == workflowId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.DeadlineAt, now.AddMinutes(-1)), ct);
        }

        var fenced = JobsLeaseTables.TimeJob(completionId, 1L);

        // Peer holds Level 3 (completion row) FOR UPDATE without touching Level 1.
        await using var peer = new NpgsqlConnection(Fixture.ConnectionString);
        await peer.OpenAsync(ct);
        await using var peerTx = await peer.BeginTransactionAsync(ct);
        var peerPid = await _LockTimeJobRowAsync(peer, peerTx, completionId, ct);

        var completeTask = host.Persistence.CompleteWorkflowAsync(fenced, workflowId, ct);
        await _WaitUntilBlockedByAsync(peerPid, ct);

        // CompleteWorkflowAsync must block on Level 3 BEFORE taking Level 4 locks on the pruned dead wait's signal key.
        await _AssertSignalKeyUnlockedNowaitAsync(peer, peerTx, deadWaitId, ct);

        await peerTx.RollbackAsync(ct);
        var result = await completeTask;

        result.Settled.Should().BeTrue();
        result.FinalStatus.Should().Be(JobWorkflowStatus.Succeeded);
        await using var verifyDb = await host
            .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(ct);
        var key = await verifyDb
            .Set<JobSignalKeyEntity>()
            .AsNoTracking()
            .SingleAsync(x => x.OwnerJobId == deadWaitId, ct);
        key.State.Should().Be(JobSignalKeyState.Closed);
    }

    [Fact]
    public async Task stalled_reclaim_updates_workflow_completion_row_before_locking_signal_keys()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "pg-reclaim-lock",
            configureJobs: static jobs => jobs.AddModule<SignalTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var now = host.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var corr = Guid.NewGuid().ToString("N");
        var occurrence = $"pg-reclaim-lock-{corr}";

        // Workflow A: stranded wait whose parent succeeded (triggers stranded-wait Level 4 lock).
        var strandedBuilder = JobWorkflow.Named("pg-reclaim-stranded").Start(new SignalStepArgs(corr, "start"));
        strandedBuilder
            .Root.Named("start")
            .WaitFor(JobsSignalScenarios.PaymentKeyV1, occurrence, TimeSpan.FromMinutes(10))
            .Named("wait");
        var strandedWfId = await host.Scheduler.EnqueueAsync(strandedBuilder.Build(), ct);
        var strandedSteps = await JobsSignalScenarios.LoadWorkflowStepsAsync(host.Persistence, strandedWfId, ct);
        var strandedWaitId = strandedSteps.Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal)).Id;

        // Workflow B: running step with expired lease and MarkFailed policy + future completion row (triggers Level 3).
        var endedBuilder = JobWorkflow.Named("pg-reclaim-ended").Start(new SignalStepArgs(corr, "start"));
        var endedWfId = await host.Scheduler.EnqueueAsync(endedBuilder.Build(), ct);
        Guid endedCompletionId;

        await using (
            var db = await host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(ct)
        )
        {
            await db.Set<TimeJobEntity>()
                .Where(x => x.Id == strandedWfId)
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(x => x.Status, JobStatus.Succeeded)
                            .SetProperty(x => x.ExecutedAt, now.AddMinutes(-2)),
                    ct
                );

            endedCompletionId = await db.Set<TimeJobEntity>()
                .AsNoTracking()
                .Where(x => x.WorkflowId == endedWfId && x.Function == JobContract.WorkflowCompletionFunction)
                .Select(x => x.Id)
                .SingleAsync(ct);

            await db.Set<TimeJobEntity>()
                .Where(x => x.Id == endedWfId)
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(x => x.Status, JobStatus.InProgress)
                            .SetProperty(x => x.OnNodeDeath, NodeDeathPolicy.MarkFailed)
                            .SetProperty(x => x.Lease.State, RowLeaseState.Active)
                            .SetProperty(x => x.Lease.Holder, "dead-node")
                            .SetProperty(x => x.Lease.Generation, 1L)
                            .SetProperty(x => x.Lease.ExpiresAt, now.AddMinutes(-10)),
                    ct
                );

            await db.Set<TimeJobEntity>()
                .Where(x => x.Id == endedCompletionId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ScheduledAt, now.AddHours(1)), ct);
        }

        // Peer holds Level 3 lock on Workflow B's completion row.
        await using var peer = new NpgsqlConnection(Fixture.ConnectionString);
        await peer.OpenAsync(ct);
        await using var peerTx = await peer.BeginTransactionAsync(ct);
        var peerPid = await _LockTimeJobRowAsync(peer, peerTx, endedCompletionId, ct);

        var reclaimTask = host.Persistence.ReclaimStalledTimeJobsAsync(ct);
        await _WaitUntilBlockedByAsync(peerPid, ct);

        // ReclaimStalledTimeJobsAsync must update Level 3 completion rows BEFORE locking Level 4 signal keys.
        await _AssertSignalKeyUnlockedNowaitAsync(peer, peerTx, strandedWaitId, ct);

        await peerTx.RollbackAsync(ct);
        var counts = await reclaimTask;
        counts.MarkedFailed.Should().Be(1);
        (await host.Persistence.GetTimeJobByIdAsync(strandedWaitId, ct))!.WaitArmedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task stalled_reclaim_locks_stranded_wait_member_before_workflow_completion_row()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "pg-reclaim-l2-before-l3",
            configureJobs: static jobs => jobs.AddModule<SignalTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var now = host.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var corr = Guid.NewGuid().ToString("N");
        var occurrence = $"pg-reclaim-l2-l3-{corr}";

        // One workflow with both an expired running step (triggers Level 3 completion bring-forward) and a stranded
        // unarmed wait whose parent already succeeded (triggers Level 2 lock on the wait row).
        var builder = JobWorkflow.Named("pg-reclaim-l2-l3").Start(new SignalStepArgs(corr, "root"));
        var root = builder.Root.Named("root");
        root.Then(new SignalStepArgs(corr, "lapsed")).Named("lapsed");
        root.Catch(new SignalStepArgs(corr, "branch"))
            .Named("branch")
            .WaitFor(JobsSignalScenarios.PaymentKeyV1, occurrence, TimeSpan.FromMinutes(10))
            .Named("wait");
        var workflowId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);

        var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(host.Persistence, workflowId, ct);
        var lapsedId = steps.Single(s => string.Equals(s.StepName, "lapsed", StringComparison.Ordinal)).Id;
        var branchId = steps.Single(s => string.Equals(s.StepName, "branch", StringComparison.Ordinal)).Id;
        var waitId = steps.Single(s => string.Equals(s.StepName, "wait", StringComparison.Ordinal)).Id;
        Guid completionId;

        await using (
            var db = await host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(ct)
        )
        {
            completionId = await db.Set<TimeJobEntity>()
                .AsNoTracking()
                .Where(x => x.WorkflowId == workflowId && x.Function == JobContract.WorkflowCompletionFunction)
                .Select(x => x.Id)
                .SingleAsync(ct);

            await db.Set<TimeJobEntity>()
                .Where(x => x.Id == workflowId || x.Id == branchId)
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(x => x.Status, JobStatus.Succeeded)
                            .SetProperty(x => x.ExecutedAt, now.AddMinutes(-2)),
                    ct
                );

            await db.Set<TimeJobEntity>()
                .Where(x => x.Id == lapsedId)
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(x => x.Status, JobStatus.InProgress)
                            .SetProperty(x => x.OnNodeDeath, NodeDeathPolicy.MarkFailed)
                            .SetProperty(x => x.Lease.State, RowLeaseState.Active)
                            .SetProperty(x => x.Lease.Holder, "dead-node")
                            .SetProperty(x => x.Lease.Generation, 1L)
                            .SetProperty(x => x.Lease.ExpiresAt, now.AddMinutes(-10)),
                    ct
                );

            await db.Set<TimeJobEntity>()
                .Where(x => x.Id == completionId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ScheduledAt, now.AddHours(1)), ct);
        }

        // Peer holds Level 2 lock on the stranded wait row.
        await using var peer = new NpgsqlConnection(Fixture.ConnectionString);
        await peer.OpenAsync(ct);
        await using var peerTx = await peer.BeginTransactionAsync(ct);
        var peerPid = await _LockTimeJobRowAsync(peer, peerTx, waitId, ct);

        var reclaimTask = host.Persistence.ReclaimStalledTimeJobsAsync(ct);
        await _WaitUntilBlockedByAsync(peerPid, ct);

        // ReclaimStalledTimeJobsAsync must lock Level 2 wait members BEFORE updating Level 3 completion rows.
        // If Level 3 was locked first, this NOWAIT probe fails with 55P03 (proving a Level 3 -> Level 2 inversion).
        await using var probe = new NpgsqlCommand(
            "SELECT id FROM headless.time_jobs WHERE id = @id FOR UPDATE NOWAIT;",
            peer,
            peerTx
        );
        probe.Parameters.AddWithValue("id", completionId);
        (await probe.ExecuteScalarAsync(ct)).Should().Be(completionId);

        await peerTx.RollbackAsync(ct);
        var counts = await reclaimTask;
        counts.MarkedFailed.Should().Be(1);
        (await host.Persistence.GetTimeJobByIdAsync(waitId, ct))!.WaitArmedAt.Should().NotBeNull();
    }

    private static async Task<int> _LockTimeJobRowAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid id,
        CancellationToken ct
    )
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT pg_backend_pid() FROM headless.time_jobs WHERE id = @id FOR UPDATE;",
            connection,
            transaction
        );
        cmd.Parameters.AddWithValue("id", id);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task _AssertSignalKeyUnlockedNowaitAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerJobId,
        CancellationToken ct
    )
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT state FROM headless.job_signal_keys WHERE owner_job_id = @ownerId FOR UPDATE NOWAIT;",
            connection,
            transaction
        );
        cmd.Parameters.AddWithValue("ownerId", ownerJobId);
        var state = await cmd.ExecuteScalarAsync(ct);
        state.Should().NotBeNull("the signal key must exist and must not be locked before Level 3");
    }

    private async Task _WaitUntilBlockedByAsync(int blockingPid, CancellationToken ct)
    {
        await Eventually.UntilAsync(
            async token =>
            {
                await using var monitor = new NpgsqlConnection(Fixture.ConnectionString);
                await monitor.OpenAsync(token);
                await using var cmd = new NpgsqlCommand(
                    "SELECT 1 FROM pg_stat_activity WHERE @pid = ANY(pg_blocking_pids(pid)) LIMIT 1;",
                    monitor
                );
                cmd.Parameters.AddWithValue("pid", blockingPid);
                return await cmd.ExecuteScalarAsync(token) is not null;
            },
            TimeSpan.FromSeconds(15),
            TimeSpan.FromMilliseconds(20),
            cancellationToken: ct,
            conditionExpression: "the Jobs transaction to wait for the peer's Level 3 lock"
        );
    }

    private static PostgresException? _FindPostgresException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pgEx)
            {
                return pgEx;
            }
        }

        return null;
    }

    /// <summary>
    /// Leaves the planner only a nested loop that rescans an IN subquery, on every connection EF opens. Table
    /// statistics pick this plan on their own only now and then.
    /// </summary>
    private sealed class RescanningPlanInterceptor : DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SET enable_hashagg = off;
                SET enable_hashjoin = off;
                SET enable_mergejoin = off;
                SET enable_material = off;
                SET enable_sort = off;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Places a test clock schema ahead of <c>pg_catalog</c> on each opened connection so unqualified
    /// <c>clock_timestamp()</c> resolves to the test function.
    /// </summary>
    private sealed class SearchPathClockInterceptor(string clockSchema) : DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SET search_path = \"{clockSchema}\", pg_catalog, public;";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
