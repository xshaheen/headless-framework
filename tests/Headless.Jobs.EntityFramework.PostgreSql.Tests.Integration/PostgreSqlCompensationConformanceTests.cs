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
                    id, workflow_id, function, contract_version, status, execution_time, eligible_at,
                    elapsed_time, retries, retry_count, lease_state, lease_generation, on_node_death,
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

        // Verify EXPLAIN uses ix_time_jobs_dispatch_grace with an Index Cond on eligible_at.
        await using var conn = new NpgsqlConnection(Fixture.ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            EXPLAIN (ANALYZE, FORMAT TEXT)
            SELECT id
            FROM headless.time_jobs
            WHERE workflow_id IS NOT NULL
              AND eligible_at IS NOT NULL
              AND status IN ('Idle', 'Queued')
              AND signal_name IS NULL
              AND function <> 'headless.jobs.workflow.complete'
              AND eligible_at <= (statement_timestamp() - interval '10 minutes')
            ORDER BY eligible_at, id
            LIMIT 50
            FOR UPDATE SKIP LOCKED
            """,
            conn
        );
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

        // Race 3 concurrent sibling registrations against a workflow cap of 2.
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
