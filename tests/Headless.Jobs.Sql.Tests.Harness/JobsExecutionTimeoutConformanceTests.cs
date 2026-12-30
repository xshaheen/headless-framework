// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Provider-neutral relational conformance suite for per-job execution timeouts.
/// Runs on PostgreSQL, SQL Server (RC), and SQL Server (RCSI).
/// </summary>
public abstract class JobsExecutionTimeoutConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    protected TFixture Fixture => fixture;

    [Fact]
    public virtual async Task execution_timeout_conformance_scenarios()
    {
        await using var host = await fixture.StartHostAsync(
            "to-conf",
            resetDatabase: true,
            createSchema: true,
            configureJobs: jobs =>
            {
                jobs.AddModule<ExecutionTimeoutTestModule>();

                // A store that cannot enforce a cluster limit refuses to start with one declared.
                if (!fixture.SupportsClusterConcurrency)
                {
                    jobs.Tune(ExecutionTimeoutTestModule.ClusteredFunction, static job => job.ClusterConcurrency(0));
                }

                jobs.Tune(ExecutionTimeoutTestModule.FailFastFunction, static job =>
                    job.FailurePolicy(static p => p.FailOn<JobTimeoutException>())
                );
                jobs.SetWorkflowCancellationGrace(TimeSpan.FromSeconds(1));
                jobs.ConfigureScheduler(static scheduler =>
                {
                    scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100);
                    scheduler.LeaseDuration = TimeSpan.FromSeconds(6);
                    scheduler.MaxConcurrency = Math.Max(Environment.ProcessorCount, 8);
                });
            },
            runBackgroundServices: true,
            cancellationToken: AbortToken
        );

        await JobsExecutionTimeoutScenarios.ExecutionTimeoutConformanceScenariosAsync(
            host.Services,
            (wfId, deadlineAt, ct) => _SetWorkflowDeadlineAtAsync(host.Services, wfId, deadlineAt, ct),
            AbortToken
        );
    }

    private static async Task _SetWorkflowDeadlineAtAsync(
        IServiceProvider services,
        Guid workflowId,
        DateTimeOffset deadlineAt,
        CancellationToken ct
    )
    {
        var dbFactory = services.GetRequiredService<JobsTestDbFactory>();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var updated = await db.Set<JobWorkflowInstanceEntity>()
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DeadlineAt, deadlineAt), ct);
        updated.Should().Be(1);
    }
}
