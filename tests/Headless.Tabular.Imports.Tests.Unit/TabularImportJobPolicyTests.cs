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
    public void should_record_the_jobs_of_its_module_and_nothing_else_the_module_holds()
    {
        // given what each call records for the package's module
        var jobs = _ServiceTypes(
            new ServiceCollection().ConfigureJobs(static jobs => jobs.AddModule<Headless.Tabular.Imports.AppModule>())
        );
        var everythingElse = _ServiceTypes(new ServiceCollection().AddModule<Headless.Tabular.Imports.AppModule>())
            .Except(jobs)
            .ToArray();

        // when
        var services = new ServiceCollection();
        services.AddHeadlessTabularImports(tabular => tabular.UseInMemory().UseJobsConfirm().UseJobsConfirm());

        // then
        everythingElse.Should().NotBeEmpty("adding the whole module leaves a mark of its own");
        _ServiceTypes(services).Should().Contain(jobs).And.NotIntersectWith(everythingElse);
    }

    [Fact]
    public void should_record_no_jobs_when_the_host_does_not_confirm_through_jobs()
    {
        // given
        var jobs = _ServiceTypes(
            new ServiceCollection().ConfigureJobs(static jobs => jobs.AddModule<Headless.Tabular.Imports.AppModule>())
        );

        // when
        var services = new ServiceCollection();
        services.AddHeadlessTabularImports(tabular => tabular.UseInMemory());

        // then
        services.Select(static descriptor => descriptor.ServiceType).Should().NotContain(jobs.Where(_IsOfJobs));
    }

    /// <summary>What a setup registers, without how often.</summary>
    private static Type[] _ServiceTypes(IServiceCollection services) =>
        [.. services.Select(static descriptor => descriptor.ServiceType).Distinct()];

    // The record of the start check also brings the shared options services, which every setup adds.
    private static bool _IsOfJobs(Type type) => type.ToString().Contains("Headless.Jobs", StringComparison.Ordinal);
}
