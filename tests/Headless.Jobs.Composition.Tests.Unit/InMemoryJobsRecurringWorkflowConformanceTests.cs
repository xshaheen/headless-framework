// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>Runs the recurring workflow scenarios on the in-memory store.</summary>
public sealed class InMemoryJobsRecurringWorkflowConformanceTests : TestBase
{
    [Fact]
    public async Task recurring_workflow_scheduled_firing()
    {
        using var host = await _StartHostAsync(jobs =>
        {
            jobs.AddModule<RecurringWorkflowTestModule>();
            jobs.ConfigureScheduler(static scheduler =>
                scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100)
            );
        });

        await JobsRecurringWorkflowScenarios.ScheduledFiringScenarioAsync(host.Services, AbortToken);
        await host.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task recurring_workflow_store_writes()
    {
        using var host = await _StartHostAsync(static jobs =>
        {
            jobs.AddModule<RecurringWorkflowTestModule>();
            jobs.DisableBackgroundServices();
        });

        await JobsRecurringWorkflowScenarios.StoreWritesScenarioAsync(host.Services, AbortToken);
        await host.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task recurring_workflow_schedule_control()
    {
        using var host = await _StartHostAsync(static jobs =>
        {
            jobs.AddModule<RecurringWorkflowTestModule>();
            jobs.DisableBackgroundServices();
        });

        await JobsRecurringWorkflowScenarios.ScheduleControlScenarioAsync(host.Services, AbortToken);
        await host.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task recurring_workflow_overlap_states()
    {
        using var host = await _StartHostAsync(jobs =>
        {
            jobs.AddModule<RecurringWorkflowTestModule>();
            jobs.ConfigureScheduler(static scheduler =>
                scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100)
            );
        });

        await JobsRecurringWorkflowScenarios.OverlapStatesScenarioAsync(host.Services, AbortToken);
        await host.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task recurring_workflow_concurrent_starts()
    {
        using var host = await _StartHostAsync(static jobs =>
        {
            jobs.AddModule<RecurringWorkflowTestModule>();
            jobs.DisableBackgroundServices();
        });

        await JobsRecurringWorkflowScenarios.ConcurrentStartsScenarioAsync(host.Services, AbortToken);
        await host.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task recurring_workflow_retired_while_running()
    {
        using var first = await _StartHostAsync(static jobs =>
        {
            JobsRecurringWorkflowScenarios.Seed(jobs, version: 1);
            jobs.DisableBackgroundServices();
        });
        var seeded = await JobsRecurringWorkflowScenarios.SeedAsync(first.Services, AbortToken);
        var store = first.Services.GetRequiredService<IJobPersistenceProvider>();

        await JobsRecurringWorkflowScenarios.StartUnfinishedRunAsync(first.Services, seeded, AbortToken);

        using var second = await _StartHostAsync(
            static jobs =>
            {
                jobs.AddModule<RecurringWorkflowTestModule>();
                jobs.DisableBackgroundServices();
            },
            store
        );

        await JobsRecurringWorkflowScenarios.AssertRetiredAsync(second.Services, seeded, AbortToken);
        await second.StopAsync(CancellationToken.None);
        await first.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task recurring_workflow_seed_and_drift()
    {
        using var first = await _StartHostAsync(static jobs =>
        {
            JobsRecurringWorkflowScenarios.Seed(jobs, version: 1);
            jobs.DisableBackgroundServices();
        });
        var seeded = await JobsRecurringWorkflowScenarios.SeedAsync(first.Services, AbortToken);
        var store = first.Services.GetRequiredService<IJobPersistenceProvider>();

        using var second = await _StartHostAsync(
            static jobs =>
            {
                JobsRecurringWorkflowScenarios.Seed(jobs, version: 2);
                jobs.DisableBackgroundServices();
            },
            store
        );
        var drifted = await JobsRecurringWorkflowScenarios.SeedAsync(second.Services, AbortToken);

        drifted.Id.Should().Be(seeded.Id);
        drifted.WorkflowTemplateHash.Should().NotBe(seeded.WorkflowTemplateHash);
        drifted.ScheduleRevision.Should().BeGreaterThan(seeded.ScheduleRevision);
        await second.StopAsync(CancellationToken.None);
        await first.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task recurring_workflow_failed_start()
    {
        // wall-clock: the scenario stamps its rows from the real clock, so the fake one starts there.
        var time = new FakeTimeProvider(TimeProvider.System.GetUtcNow());
        using var host = new HostBuilder()
            .UseEnvironment(EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(time);
                services.AddHeadlessJobs(static jobs =>
                {
                    jobs.AddModule<RecurringWorkflowTestModule>();
                    jobs.DisableBackgroundServices();
                });
            })
            .Build();
        await host.StartAsync(AbortToken);

        await JobsRecurringWorkflowScenarios.FailedStartScenarioAsync(host.Services, time.SetUtcNow, AbortToken);
        await host.StopAsync(CancellationToken.None);
    }

    private async Task<IHost> _StartHostAsync(
        Action<JobsOptionsBuilder> configure,
        IJobPersistenceProvider? store = null
    )
    {
        var host = new HostBuilder()
            .UseEnvironment(EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(configure);

                if (store is not null)
                {
                    services.AddSingleton(store);
                }
            })
            .Build();

        await host.StartAsync(AbortToken);

        return host;
    }
}
