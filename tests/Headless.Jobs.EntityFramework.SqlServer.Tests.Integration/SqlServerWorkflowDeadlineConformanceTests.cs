// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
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

    [Fact]
    public async Task sqlserver_deadline_peek_does_not_block_behind_uncommitted_enqueue_transaction()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "sql-dl-readpast",
            configureJobs: static jobs => jobs.AddModule<CompensationTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var uowFactory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();

        var committedDeadline = new DateTimeOffset(2030, 6, 15, 12, 30, 0, TimeSpan.Zero);
        var committedWf = JobWorkflow
            .Named("sql-dl-committed")
            .Deadline(committedDeadline)
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), new JobOptions { Retries = 0 });
        await scheduler.EnqueueAsync(committedWf.Build(), ct);

        // Hold an uncommitted transaction inserting an EARLIER deadline so WorkflowInstances + TimeJobs carry X-locks.
        var uncommittedWf = JobWorkflow
            .Named("sql-dl-uncommitted")
            .Deadline(committedDeadline.AddMinutes(-5))
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), new JobOptions { Retries = 0 });

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await uowFactory.RunAsync(
            db,
            async (unit, _) =>
            {
                await unit.Jobs.EnqueueAsync(uncommittedWf.Build(), ct);

                // Peek must skip the uncommitted row via READPAST on WorkflowInstances and return the committed deadline fast.
                using var peekTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                peekTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var peek = await store.GetNextWorkflowDeadlineAsync(peekTimeout.Token);
                peek.NextWakeAt.Should().Be(committedDeadline);

                await unit.RollbackAsync();
            },
            ct
        );
    }
}
