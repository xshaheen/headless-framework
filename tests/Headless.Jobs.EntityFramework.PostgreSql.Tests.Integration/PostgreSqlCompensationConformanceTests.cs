// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>Runs the saga compensation conformance suite against PostgreSQL plus PostgreSQL-specific index and isolation checks.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlCompensationConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsCompensationConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    [Fact]
    public async Task postgres_dispatch_grace_sweep_uses_filtered_index_with_statement_timestamp()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "pg-comp-plan",
            configureJobs: static jobs =>
            {
                jobs.AddModule<CompensationTestModule>();
                jobs.SetWorkflowDispatchGrace(TimeSpan.FromMinutes(10));
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );

        await using (
            var db = await host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(ct)
        )
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO headless.time_jobs (
                    id, workflow_id, function, contract_version, status, scheduled_at, eligible_at,
                    elapsed_milliseconds, retries, retry_count, lease_state, lease_generation, on_node_death,
                    cancel_requested, has_direct_wait_child, has_static_compensation,
                    created_at, updated_at, changed_at
                )
                SELECT
                    gen_random_uuid(),
                    gen_random_uuid(),
                    'tests.future.step',
                    'v1',
                    'Idle',
                    (clock_timestamp() + interval '30 days' + (g || ' seconds')::interval) AT TIME ZONE 'UTC',
                    clock_timestamp() + interval '30 days' + (g || ' seconds')::interval,
                    0, 0, 0, 0, 0, 'Fail',
                    FALSE, FALSE, FALSE,
                    clock_timestamp(), clock_timestamp(), clock_timestamp() AT TIME ZONE 'UTC'
                FROM generate_series(1, 200) AS g;
                ANALYZE headless.time_jobs;
                """,
                ct
            );
        }

        // Sweep expires nothing when all rows have future EligibleAt.
        (await host.Persistence.SweepExpiredWorkflowDispatchGraceAsync(TimeSpan.FromMinutes(10), 50, ct))
            .FailedCount.Should()
            .Be(0);

        // Verify EXPLAIN on the exact production dispatch-grace candidate SQL uses ix_time_jobs_dispatch_grace with an Index Cond.
        string productionSelectSql;
        await using (
            var db = await host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(ct)
        )
        {
            productionSelectSql = Headless.Jobs.Infrastructure.JobsEfCorePersistenceProvider<
                JobsDbContext,
                TimeJobEntity,
                CronJobEntity
            >.BuildDispatchGraceCandidateSelectSql(db, maxBatchSize: 50);
        }

        await using var conn = new NpgsqlConnection(Fixture.ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand($"EXPLAIN (ANALYZE, FORMAT TEXT)\n{productionSelectSql}", conn);
        // wall-clock: matches rows seeded relative to PostgreSQL clock_timestamp().
        cmd.Parameters.AddWithValue("cutoff", DateTimeOffset.UtcNow.AddMinutes(-10));
        var lines = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            lines.Add(reader.GetString(0));
        }

        var plan = string.Join('\n', lines);
        plan.Should().Contain("ix_time_jobs_dispatch_grace");
        plan.Should().Contain("Index Cond:");
    }

    [Fact]
    public async Task postgres_repeatable_read_concurrent_dynamic_registrations_cannot_exceed_workflow_limit()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "pg-comp-rr",
            configureJobs: static jobs =>
            {
                jobs.AddModule<CompensationTestModule>();
                jobs.ConfigureScheduler(scheduler => scheduler.MaxCompensationsPerWorkflow = 2);
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var store = host.Persistence;
        var correlation = Guid.NewGuid().ToString("N");

        var builder = JobWorkflow
            .Named("pg-rr-cap")
            .Start(new CompStepArgs(correlation, "root", "ok"), new JobOptions { Retries = 0 });
        builder
            .Root.FanOut(branches =>
            {
                branches.Add(new CompStepArgs(correlation, "b1", "ok"), new JobOptions { Retries = 0 });
                branches.Add(new CompStepArgs(correlation, "b2", "ok"), new JobOptions { Retries = 0 });
                branches.Add(new CompStepArgs(correlation, "b3", "ok"), new JobOptions { Retries = 0 });
            })
            .Join(new CompStepArgs(correlation, "join", "ok"), JoinPolicy.AllSucceeded, new JobOptions { Retries = 0 });

        var wfId = await scheduler.EnqueueAsync(builder.Build(), ct);
        var root = (await store.AcquireImmediateTimeJobsAsync([wfId], ct)).Single();
        var rootDone = new JobExecutionState
        {
            JobId = root.Id,
            FunctionName = root.Function,
            ClaimOwner = root.Lease.Holder!,
            ClaimGeneration = root.Lease.Generation,
            Type = JobType.TimeJob,
        }.SetProperty(x => x.Status, JobStatus.Succeeded);
        (await store.UpdateTimeJobAsync(rootDone, ct)).Should().Be(1);

        var steps = await JobsSignalScenarios.LoadWorkflowStepsAsync(store, wfId, ct);
        var branchIds = steps.Where(s => s.ParentId == wfId).Select(s => s.Id).ToArray();
        var claimedBranches = await store.AcquireImmediateTimeJobsAsync(branchIds, ct);

        // Coordinate two overlapping PostgreSQL REPEATABLE READ transactions to prove the WorkflowInstances.ChangedAt
        // write triggers 40001 serialization conflict rather than letting stale snapshots exceed the workflow cap.
        await using var connA = new NpgsqlConnection(Fixture.ConnectionString);
        await using var connB = new NpgsqlConnection(Fixture.ConnectionString);
        await connA.OpenAsync(ct);
        await connB.OpenAsync(ct);
        await using var txA = await connA.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await using var txB = await connB.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);

        // Both REPEATABLE READ snapshots establish their transaction snapshot before either updates WorkflowInstances.
        await using (
            var snapA = new NpgsqlCommand(
                "SELECT count(*) FROM headless.job_compensation_descriptors WHERE workflow_id = @wf",
                connA,
                txA
            )
        )
        {
            snapA.Parameters.AddWithValue("wf", wfId);
            (await snapA.ExecuteScalarAsync(ct)).Should().Be(0L);
        }
        await using (
            var snapB = new NpgsqlCommand(
                "SELECT count(*) FROM headless.job_compensation_descriptors WHERE workflow_id = @wf",
                connB,
                txB
            )
        )
        {
            snapB.Parameters.AddWithValue("wf", wfId);
            (await snapB.ExecuteScalarAsync(ct)).Should().Be(0L);
        }

        // Tx A touches workflow_instances.changed_at and commits (matching RegisterWorkflowCompensationAsync).
        await using (
            var touchA = new NpgsqlCommand(
                "UPDATE headless.workflow_instances SET changed_at = (clock_timestamp() AT TIME ZONE 'UTC') WHERE id = @wf",
                connA,
                txA
            )
        )
        {
            touchA.Parameters.AddWithValue("wf", wfId);
            (await touchA.ExecuteNonQueryAsync(ct)).Should().Be(1);
        }
        await txA.CommitAsync(ct);

        // Tx B touching workflow_instances.changed_at under its older REPEATABLE READ snapshot MUST fail with 40001.
        await using (
            var touchB = new NpgsqlCommand(
                "UPDATE headless.workflow_instances SET changed_at = (clock_timestamp() AT TIME ZONE 'UTC') WHERE id = @wf",
                connB,
                txB
            )
        )
        {
            touchB.Parameters.AddWithValue("wf", wfId);
            var act = () => touchB.ExecuteNonQueryAsync(ct);
            var ex = await act.Should().ThrowAsync<PostgresException>();
            ex.Which.SqlState.Should().Be(PostgresErrorCodes.SerializationFailure);
        }
        await txB.RollbackAsync(ct);

        // Race 3 concurrent sibling registrations through the store against a workflow cap of 2.
        var results = await Task.WhenAll(
            claimedBranches.Select(
                (branch, idx) =>
                    store.RegisterWorkflowCompensationAsync(
                        JobsCompensationScenarios.MakeRegistrationRequest(
                            wfId,
                            branch,
                            new CompUndoArgs(correlation, $"u-{idx}"),
                            $"rr-op-{idx}",
                            maxPerWorkflow: 2
                        ),
                        ct
                    )
            )
        );

        results.Count(r => r.Outcome == JobCompensationRegistrationOutcome.Registered).Should().Be(2);
        results.Count(r => r.Outcome == JobCompensationRegistrationOutcome.LimitExceeded).Should().Be(1);

        var stored = await store.GetWorkflowCompensationsAsync(wfId, false, 10, cancellationToken: ct);
        stored.Should().HaveCount(2);
    }
}
