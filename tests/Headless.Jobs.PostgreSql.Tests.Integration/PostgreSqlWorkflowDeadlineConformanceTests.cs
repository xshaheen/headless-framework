// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>Runs the workflow deadline conformance suite against PostgreSQL plus a filtered-index plan check.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlWorkflowDeadlineConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerWorkflowDeadlineConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    [Fact]
    public async Task postgres_deadline_scan_uses_filtered_deadline_index()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "pg-dl-plan",
            configureJobs: static jobs => jobs.AddModule<CompensationTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        for (var i = 0; i < 40; i++)
        {
            var wf = JobWorkflow
                .Named($"pg-plan-{i}")
                .Deadline(TimeSpan.FromMinutes(10 + i))
                .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), new JobOptions { Retries = 0 });
            await scheduler.EnqueueAsync(wf.Build(), ct);
        }

        await using var conn = new NpgsqlConnection(Fixture.ConnectionString);
        await conn.OpenAsync(ct);

        await using (var analyze = new NpgsqlCommand("ANALYZE headless.workflow_instances;", conn))
        {
            await analyze.ExecuteNonQueryAsync(ct);
        }

        await using var cmd = new NpgsqlCommand(
            """
            SET LOCAL enable_seqscan = off;
            EXPLAIN (FORMAT TEXT)
            SELECT id, deadline_at
            FROM headless.workflow_instances
            WHERE status = 'Running'
              AND end_reason IS NULL
              AND deadline_at IS NOT NULL
              AND deadline_at <= clock_timestamp()
            ORDER BY deadline_at, id
            LIMIT 10;
            """,
            conn
        );

        var planLines = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            planLines.Add(reader.GetString(0));
        }

        string.Join('\n', planLines).Should().Contain("ix_workflow_instances_deadline_at_id");
    }
}
