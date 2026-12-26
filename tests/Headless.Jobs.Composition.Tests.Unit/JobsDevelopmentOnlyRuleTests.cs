// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.DistributedLocks;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

public sealed class JobsDevelopmentOnlyRuleTests : TestBase
{
    [Fact]
    public async Task should_fail_staging_startup_validation_when_jobs_keep_the_in_memory_store()
    {
        // given
        var services = _CreateServices(Microsoft.Extensions.Hosting.Environments.Staging);
        services.AddHeadlessJobs<TimeJobEntity, CronJobEntity>();
        await using var provider = services.BuildServiceProvider();

        // when
        var failures = await _RunStartupValidatorsAsync(provider);

        // then
        failures
            .OfType<DevelopmentOnlyRuleException>()
            .Should()
            .ContainSingle()
            .Which.RuleIds.Should()
            .Equal("Jobs.InMemoryPersistence");
    }

    [Fact]
    public async Task should_pass_staging_startup_validation_when_jobs_use_the_entity_framework_store()
    {
        // given
        var services = _CreateServices(Microsoft.Extensions.Hosting.Environments.Staging);
        // The durable store requires a membership provider that is not the null fallback; nothing here starts it.
        services.AddSingleton(Substitute.For<INodeMembership>());
        services.AddHeadlessJobs(static jobs =>
            jobs.UseEntityFramework(static ef =>
                ef.UsePortableClaims(SqliteDialect.Instance)
                    .UseJobsDbContext<GuardJobsDbContext>(static db => db.UseSqlite("Data Source=:memory:"))
            )
        );
        await using var provider = services.BuildServiceProvider();

        // when
        var failures = await _RunStartupValidatorsAsync(provider);

        // then
        failures.OfType<DevelopmentOnlyRuleException>().Should().BeEmpty();
    }

    [Fact]
    public async Task should_pass_staging_startup_validation_when_a_later_registration_replaces_the_in_memory_store()
    {
        // given
        var services = _CreateServices(Microsoft.Extensions.Hosting.Environments.Staging);
        services.AddHeadlessJobs<TimeJobEntity, CronJobEntity>();
        services.AddSingleton(_ => Substitute.For<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>());
        await using var provider = services.BuildServiceProvider();

        // when
        var failures = await _RunStartupValidatorsAsync(provider);

        // then
        failures.OfType<DevelopmentOnlyRuleException>().Should().BeEmpty();
    }

    [Fact]
    public async Task should_list_the_jobs_rule_beside_another_provider_rule_in_one_failure()
    {
        // given
        var services = _CreateServices(Microsoft.Extensions.Hosting.Environments.Staging);
        services.AddHeadlessDistributedLocks(static setup => setup.UseInMemory());
        services.AddHeadlessJobs<TimeJobEntity, CronJobEntity>();
        await using var provider = services.BuildServiceProvider();

        // when
        var failures = await _RunStartupValidatorsAsync(provider);

        // then
        failures
            .OfType<DevelopmentOnlyRuleException>()
            .Should()
            .ContainSingle()
            .Which.RuleIds.Should()
            .BeEquivalentTo("DistributedLocks.InMemory", "Jobs.InMemoryPersistence");
    }

    [Fact]
    public async Task should_pass_staging_startup_validation_when_every_triggered_rule_is_allowed()
    {
        // given
        var services = _CreateServices(Microsoft.Extensions.Hosting.Environments.Staging);
        services.AddHeadlessDistributedLocks(static setup => setup.UseInMemory());
        services.AddHeadlessJobs<TimeJobEntity, CronJobEntity>();
        services.ConfigureDevelopmentOnlyRules(static options =>
        {
            options.AllowOutsideDevelopment(DevelopmentOnlyRules.DistributedLocksInMemory);
            options.AllowOutsideDevelopment(DevelopmentOnlyRules.JobsInMemoryPersistence);
        });
        await using var provider = services.BuildServiceProvider();

        // when
        var failures = await _RunStartupValidatorsAsync(provider);

        // then
        failures.OfType<DevelopmentOnlyRuleException>().Should().BeEmpty();
    }

    [Fact]
    public async Task should_pass_startup_validation_in_development_when_jobs_keep_the_in_memory_store()
    {
        // given
        var services = _CreateServices(Microsoft.Extensions.Hosting.Environments.Development);
        services.AddHeadlessJobs<TimeJobEntity, CronJobEntity>();
        await using var provider = services.BuildServiceProvider();

        // when
        var failures = await _RunStartupValidatorsAsync(provider);

        // then
        failures.OfType<DevelopmentOnlyRuleException>().Should().BeEmpty();
    }

    private sealed class GuardJobsDbContext(DbContextOptions<GuardJobsDbContext> options)
        : JobsDbContext<TimeJobEntity, CronJobEntity>(options);

    private static ServiceCollection _CreateServices(string environmentName)
    {
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(environmentName);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(environment);

        return services;
    }

    // Collects every validator's failure, because the development-only check is one validator among the ones Jobs registers.
    private static async Task<IReadOnlyList<Exception>> _RunStartupValidatorsAsync(IServiceProvider provider)
    {
        List<Exception> failures = [];

        foreach (var validator in provider.GetServices<IHeadlessStartupValidator>())
        {
            try
            {
                await validator.ValidateAsync(AbortToken);
            }
            catch (Exception e)
            {
                failures.Add(e);
            }
        }

        return failures;
    }
}
