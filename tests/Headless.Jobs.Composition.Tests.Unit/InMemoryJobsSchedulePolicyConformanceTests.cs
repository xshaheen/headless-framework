// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>Runs the schedule policy scenarios on the in-memory store.</summary>
public sealed class InMemoryJobsSchedulePolicyConformanceTests : TestBase
{
    [Fact]
    public Task policy_lifecycle() => _RunAsync(JobsSchedulePolicyScenarios.PolicyLifecycleScenarioAsync);

    [Fact]
    public Task time_job_admission() => _RunAsync(JobsSchedulePolicyScenarios.TimeJobAdmissionScenarioAsync);

    [Fact]
    public Task idempotent_replay() => _RunAsync(JobsSchedulePolicyScenarios.IdempotentReplayScenarioAsync);

    [Fact]
    public Task workflow_admission() => _RunAsync(JobsSchedulePolicyScenarios.WorkflowAdmissionScenarioAsync);

    [Fact]
    public Task cron_projection() => _RunAsync(JobsSchedulePolicyScenarios.CronProjectionScenarioAsync);

    private async Task _RunAsync(Func<IServiceProvider, CancellationToken, Task> scenario)
    {
        using var host = new HostBuilder()
            .UseEnvironment(EnvironmentNames.Test)
            .ConfigureServices(services => services.AddHeadlessJobs(JobsSchedulePolicyScenarios.Configure))
            .Build();

        await host.StartAsync(AbortToken);
        try
        {
            await scenario(host.Services, AbortToken);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }
}
