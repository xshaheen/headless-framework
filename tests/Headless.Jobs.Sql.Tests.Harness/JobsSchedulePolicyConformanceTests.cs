// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;

namespace Tests;

/// <summary>Runs the schedule policy scenarios on a relational job store.</summary>
public abstract class JobsSchedulePolicyConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public async Task policy_lifecycle()
    {
        await using var host = await _StartHostAsync("policy-lifecycle");

        await JobsSchedulePolicyScenarios.PolicyLifecycleScenarioAsync(host.Services, AbortToken);
    }

    [Fact]
    public async Task time_job_admission()
    {
        await using var host = await _StartHostAsync("policy-admission");

        await JobsSchedulePolicyScenarios.TimeJobAdmissionScenarioAsync(host.Services, AbortToken);
    }

    [Fact]
    public async Task workflow_admission()
    {
        await using var host = await _StartHostAsync("policy-workflow");

        await JobsSchedulePolicyScenarios.WorkflowAdmissionScenarioAsync(host.Services, AbortToken);
    }

    [Fact]
    public virtual async Task cron_projection()
    {
        await using var host = await _StartHostAsync("policy-cron");

        await JobsSchedulePolicyScenarios.CronProjectionScenarioAsync(host.Services, AbortToken);
    }

    private Task<StartedJobsHost> _StartHostAsync(string nodeId) =>
        fixture.StartHostAsync(
            nodeId,
            configureJobs: JobsSchedulePolicyScenarios.Configure,
            runBackgroundServices: true,
            cancellationToken: AbortToken
        );
}
