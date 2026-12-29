// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;

namespace Tests;

/// <summary>Provider-neutral relational conformance suite for recurring workflow definitions.</summary>
public abstract class JobsRecurringWorkflowConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual async Task recurring_workflow_scheduled_firing()
    {
        await using var host = await fixture.StartHostAsync(
            "recurring-workflow",
            configureJobs: static jobs =>
            {
                jobs.AddModule<RecurringWorkflowTestModule>();
                jobs.ConfigureScheduler(static scheduler =>
                    scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100)
                );
            },
            runBackgroundServices: true,
            cancellationToken: AbortToken
        );

        await JobsRecurringWorkflowScenarios.ScheduledFiringScenarioAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task recurring_workflow_store_writes()
    {
        await using var host = await fixture.StartHostAsync(
            "recurring-workflow-store",
            configureJobs: static jobs => jobs.AddModule<RecurringWorkflowTestModule>(),
            runBackgroundServices: false,
            cancellationToken: AbortToken
        );

        await JobsRecurringWorkflowScenarios.StoreWritesScenarioAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task recurring_workflow_seed_and_drift()
    {
        await using var first = await fixture.StartHostAsync(
            "recurring-workflow-seed-v1",
            configureJobs: static jobs => JobsRecurringWorkflowScenarios.Seed(jobs, version: 1),
            runBackgroundServices: false,
            cancellationToken: AbortToken
        );
        var seeded = await JobsRecurringWorkflowScenarios.SeedAsync(first.Services, AbortToken);

        await using var second = await fixture.StartHostAsync(
            "recurring-workflow-seed-v2",
            resetDatabase: false,
            createSchema: false,
            configureJobs: static jobs => JobsRecurringWorkflowScenarios.Seed(jobs, version: 2),
            runBackgroundServices: false,
            cancellationToken: AbortToken
        );
        var drifted = await JobsRecurringWorkflowScenarios.SeedAsync(second.Services, AbortToken);

        drifted.Id.Should().Be(seeded.Id);
        drifted.WorkflowTemplateHash.Should().NotBe(seeded.WorkflowTemplateHash);
        drifted.ScheduleRevision.Should().BeGreaterThan(seeded.ScheduleRevision);
    }
}
