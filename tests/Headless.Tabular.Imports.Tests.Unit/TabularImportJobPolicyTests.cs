// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Messaging;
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
        (await store.GetTimeJobByIdAsync(confirm, AbortToken))!.Retries.Should().Be(5);
        (await store.GetTimeJobByIdAsync(sweep, AbortToken))!.Retries.Should().Be(0);
        await host.StopAsync(AbortToken);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void should_record_only_what_its_confirm_choices_need_of_the_module(bool jobsConfirm, bool outboxConfirm)
    {
        // given what each call records for the package's module
        var jobs = _Registrations(
            new ServiceCollection().ConfigureJobs(static jobs =>
                jobs.AddModule<Headless.Tabular.TabularImportsModule>()
            )
        );
        var recorded = new ServiceCollection();
        GeneratedConsumers.Record<Headless.Tabular.TabularImportsModule>(recorded);
        var consumers = _Registrations(recorded);
        string[] needed = [.. jobsConfirm ? jobs : [], .. outboxConfirm ? consumers : []];
        // The record of the jobs also brings the shared options services, which every setup adds.
        var everythingElse = _Registrations(new ServiceCollection().AddModule<Headless.Tabular.TabularImportsModule>())
            .Except(needed)
            .Where(static registration => registration.Contains("Headless", StringComparison.Ordinal))
            .ToArray();

        // when a choice is made twice, as two modules of an application may do
        var services = new ServiceCollection();
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();

            if (jobsConfirm)
            {
                tabular.UseJobsConfirm().UseJobsConfirm();
            }

            if (outboxConfirm)
            {
                tabular.UseOutboxConfirm().UseOutboxConfirm();
            }
        });

        // then
        everythingElse.Should().NotBeEmpty("adding the whole module leaves a mark of its own");
        var registrations = _Registrations(services);
        needed.Should().BeSubsetOf(registrations);
        registrations.Should().NotIntersectWith(everythingElse);
    }

    /// <summary>What a setup registers, without how often.</summary>
    private static string[] _Registrations(IServiceCollection services) =>
        [
            .. services
                .Select(static descriptor =>
                    $"{descriptor.ServiceType}: {descriptor.ImplementationType ?? descriptor.ImplementationInstance?.GetType()}"
                )
                .Distinct(StringComparer.Ordinal),
        ];
}
