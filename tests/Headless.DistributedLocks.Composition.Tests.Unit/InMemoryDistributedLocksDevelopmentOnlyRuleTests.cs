// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Tests;

public sealed class InMemoryDistributedLocksDevelopmentOnlyRuleTests : TestBase
{
    [Fact]
    public async Task should_fail_staging_startup_validation_naming_the_in_memory_locks_when_a_staging_host_registers_them()
    {
        // given
        var services = _CreateServices(Microsoft.Extensions.Hosting.Environments.Staging);
        services.AddHeadlessDistributedLocks(static setup => setup.UseInMemory());
        await using var provider = services.BuildServiceProvider();

        // when
        var failures = await _RunStartupValidatorsAsync(provider);

        // then
        var failure = failures.OfType<DevelopmentOnlyRuleException>().Should().ContainSingle().Which;
        failure.RuleIds.Should().Equal("DistributedLocks.InMemory");
        failure.Message.Should().Contain("Use a distributed lock provider instead.");
    }

    [Fact]
    public async Task should_pass_startup_validation_in_development_when_the_in_memory_locks_are_registered()
    {
        // given
        var services = _CreateServices(Microsoft.Extensions.Hosting.Environments.Development);
        services.AddHeadlessDistributedLocks(static setup => setup.UseInMemory());
        await using var provider = services.BuildServiceProvider();

        // when
        var failures = await _RunStartupValidatorsAsync(provider);

        // then
        failures.OfType<DevelopmentOnlyRuleException>().Should().BeEmpty();
    }

    private static ServiceCollection _CreateServices(string environmentName)
    {
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(environmentName);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(environment);

        return services;
    }

    // Collects every validator's failure, because the development-only check is one validator among the ones this feature registers.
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
