// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Jobs.Internal;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Provider-neutral relational conformance suite for forward workflow retry (<see cref="IJobScheduler.RetryWorkflowAsync"/>).
/// Runs on PostgreSQL, SQL Server (RC), and SQL Server (RCSI).
/// </summary>
public abstract class JobsWorkflowRetryConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    protected TFixture Fixture => fixture;

    [Fact]
    public virtual async Task retry_topology_scenarios()
    {
        await using var host = await _StartLiveHostAsync("retry-topo", AbortToken);
        await JobsWorkflowRetryScenarios.TopologyScenariosAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task retry_timing_and_wait_scenarios()
    {
        await using var host = await _StartLiveHostAsync("retry-time", AbortToken);
        await JobsWorkflowRetryScenarios.TimingAndWaitScenariosAsync(
            host.Services,
            (stepId, executionTimeUtc, ct) => _SetStepExecutionTimeAsync(host.Services, stepId, executionTimeUtc, ct),
            AbortToken
        );
    }

    [Fact]
    public virtual async Task retry_post_retry_lifecycle_scenarios()
    {
        await using var host = await _StartLiveHostAsync("retry-post", AbortToken);
        await JobsWorkflowRetryScenarios.PostRetryLifecycleScenariosAsync(
            host.Services,
            (wfId, deadlineAt, ct) => _SetWorkflowDeadlineAtAsync(host.Services, wfId, deadlineAt, ct),
            AbortToken
        );
    }

    [Fact]
    public virtual async Task retry_refusal_scenarios()
    {
        await using var host = await _StartStoppedHostAsync("retry-refuse", AbortToken);
        await JobsWorkflowRetryScenarios.RefusalScenariosAsync(
            host.Services,
            (wfId, deadlineAt, ct) => _SetWorkflowDeadlineAtAsync(host.Services, wfId, deadlineAt, ct),
            (wfId, endReason, ct) => _SetWorkflowEndReasonAsync(host.Services, wfId, endReason, ct),
            AbortToken
        );
    }

    [Fact]
    public virtual async Task retry_concurrency_and_atomicity_scenarios()
    {
        await using var host = await _StartStoppedHostAsync("retry-conc", AbortToken);
        var provider =
            (JobsEfCorePersistenceProvider<JobsDbContext, TimeJobEntity, CronJobEntity>)
                host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        await JobsWorkflowRetryScenarios.ConcurrencyAndAtomicityScenariosAsync(
            host.Services,
            (wfId, purgeAfter, ct) => _SetWorkflowPurgeAfterAsync(host.Services, wfId, purgeAfter, ct),
            (wfId, endReason, ct) => _SetWorkflowEndReasonAsync(host.Services, wfId, endReason, ct),
            hook => provider.OnRetryWorkflowBeforeCommit = hook,
            AbortToken
        );
    }

    protected static async Task _SetWorkflowDeadlineAtAsync(
        IServiceProvider services,
        Guid workflowId,
        DateTimeOffset deadlineAt,
        CancellationToken ct
    )
    {
        var dbFactory = services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var updated = await db.Set<JobWorkflowInstanceEntity>()
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DeadlineAt, deadlineAt), ct);
        updated.Should().Be(1);
        services.GetService<IJobsHostScheduler>()?.RestartIfNeeded(deadlineAt.UtcDateTime);
    }

    protected static async Task _SetWorkflowPurgeAfterAsync(
        IServiceProvider services,
        Guid workflowId,
        DateTimeOffset purgeAfter,
        CancellationToken ct
    )
    {
        var dbFactory = services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var updated = await db.Set<JobWorkflowInstanceEntity>()
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.PurgeAfter, purgeAfter), ct);
        updated.Should().Be(1);
    }

    protected static async Task _SetWorkflowEndReasonAsync(
        IServiceProvider services,
        Guid workflowId,
        JobWorkflowEndReason? endReason,
        CancellationToken ct
    )
    {
        var dbFactory = services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var updated = await db.Set<JobWorkflowInstanceEntity>()
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.EndReason, endReason), ct);
        updated.Should().Be(1);
    }

    protected static async Task _SetStepExecutionTimeAsync(
        IServiceProvider services,
        Guid stepId,
        DateTime executionTimeUtc,
        CancellationToken ct
    )
    {
        var dbFactory = services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var utc = DateTime.SpecifyKind(executionTimeUtc, DateTimeKind.Utc);
        var step = await db.Set<TimeJobEntity>()
            .AsNoTracking()
            .Where(x => x.Id == stepId)
            .Select(x => new { x.WaitArmedAt, x.WaitTimeoutTicks })
            .SingleAsync(ct);

        int updated;
        if (step.WaitArmedAt is not null && step.WaitTimeoutTicks is { } timeoutTicks)
        {
            var shiftedArmedAt = new DateTimeOffset(utc, TimeSpan.Zero) - TimeSpan.FromTicks(timeoutTicks);
            updated = await db.Set<TimeJobEntity>()
                .Where(x => x.Id == stepId)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(x => x.ExecutionTime, utc).SetProperty(x => x.WaitArmedAt, shiftedArmedAt),
                    ct
                );
        }
        else
        {
            updated = await db.Set<TimeJobEntity>()
                .Where(x => x.Id == stepId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExecutionTime, utc), ct);
        }

        updated.Should().Be(1);
        services.GetService<IJobsHostScheduler>()?.RestartIfNeeded(utc);
    }

    private Task<StartedJobsHost> _StartLiveHostAsync(string nodePrefix, CancellationToken ct) =>
        fixture.StartHostAsync(
            nodePrefix,
            resetDatabase: true,
            createSchema: true,
            configureServices: static services => services.AddJobStateObserver(),
            configureJobs: static jobs =>
            {
                jobs.AddModule<WorkflowRetryTestModule>();
                jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
                jobs.SetWorkflowCancellationGrace(TimeSpan.FromSeconds(5));
                jobs.ConfigureScheduler(scheduler =>
                {
                    scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100);
                    scheduler.MaxConcurrency = Math.Max(Environment.ProcessorCount, 8);
                });
            },
            runBackgroundServices: true,
            cancellationToken: ct
        );

    private Task<StartedJobsHost> _StartStoppedHostAsync(string nodePrefix, CancellationToken ct) =>
        fixture.StartHostAsync(
            nodePrefix,
            resetDatabase: true,
            createSchema: true,
            configureJobs: static jobs =>
            {
                jobs.AddModule<WorkflowRetryTestModule>();
                jobs.SetWorkflowRetention(TimeSpan.FromDays(7));
                jobs.SetWorkflowCancellationGrace(TimeSpan.FromSeconds(30));
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );
}
