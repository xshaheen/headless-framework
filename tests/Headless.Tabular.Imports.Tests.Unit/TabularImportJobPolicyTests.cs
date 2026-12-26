// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Tabular;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>The import jobs state their own failure policies, so a consumer's host starts without naming them.</summary>
public sealed class TabularImportJobPolicyTests : TestBase
{
    [Fact]
    public async Task should_start_a_host_that_sets_no_default_failure_policy()
    {
        // given
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddHeadlessJobs(jobs => jobs.DisableBackgroundServices());
                services.AddHeadlessTabularImports(tabular => tabular.UseInMemory().UseJobsConfirm());
            })
            .Build();

        // when
        await host.StartAsync(AbortToken);

        // then
        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var confirm = await scheduler.EnqueueAsync(new TabularImportConfirmArgs("tenant-1", "import-1"), AbortToken);
        var sweep = await scheduler.EnqueueAsync<TabularImportSweepJob>(AbortToken);
        (await store.GetTimeJobByIdAsync(confirm, AbortToken))!.Retries.Should().Be(0);
        (await store.GetTimeJobByIdAsync(sweep, AbortToken))!.Retries.Should().Be(0);
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_register_its_jobs_once_when_the_host_also_adds_the_package_module()
    {
        // given
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.AddModule<Headless.Tabular.Imports.AppModule>();
                services.AddHeadlessTabularImports(tabular => tabular.UseInMemory().UseJobsConfirm().UseJobsConfirm());
                services.AddHeadlessJobs(jobs => jobs.DisableBackgroundServices());
            })
            .Build();

        // when
        await host.StartAsync(AbortToken);

        // then a second registration of an identity would have failed the start
        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var sweep = await scheduler.EnqueueAsync<TabularImportSweepJob>(AbortToken);
        (await store.GetTimeJobByIdAsync(sweep, AbortToken)).Should().NotBeNull();
        await host.StopAsync(AbortToken);
    }
}
