// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Runs the workflow deadline conformance suite against SQL Server (READ COMMITTED) plus sub-millisecond precision checks.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerWorkflowDeadlineConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsWorkflowDeadlineConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    [Fact]
    public async Task sqlserver_preserves_submillisecond_workflow_deadline_precision()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "sql-dl-precision",
            configureJobs: static jobs => jobs.AddModule<CompensationTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        // Explicit sub-millisecond instant (123,456.7 microseconds -> 1,234,567 ticks = 123.4567 ms).
        var preciseDeadline = new DateTimeOffset(2030, 6, 15, 12, 30, 45, TimeSpan.Zero).AddTicks(1_234_567);

        var wf = JobWorkflow
            .Named("sql-dl-subms")
            .Deadline(preciseDeadline)
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), new JobOptions { Retries = 0 });

        var wfId = await scheduler.EnqueueAsync(wf.Build(), ct);
        var run = await scheduler.GetWorkflowAsync(wfId, ct);

        run.Should().NotBeNull();
        run!.DeadlineAt.Should().Be(preciseDeadline);
    }
}
