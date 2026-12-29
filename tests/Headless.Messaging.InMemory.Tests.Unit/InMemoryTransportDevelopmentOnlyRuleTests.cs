// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Messaging;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Tests;

public sealed class InMemoryTransportDevelopmentOnlyRuleTests : TestBase
{
    [Fact]
    public async Task should_fail_staging_startup_validation_naming_the_in_memory_transport_once_when_a_staging_host_registers_it()
    {
        // given
        var services = _CreateServices(Microsoft.Extensions.Hosting.Environments.Staging);
        services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.AddTransport("partner").UseInMemory();
        });
        await using var provider = services.BuildServiceProvider();

        // when
        var failures = await _RunStartupValidatorsAsync(provider);

        // then
        var failure = failures.OfType<DevelopmentOnlyRuleException>().Should().ContainSingle().Which;
        failure.RuleIds.Should().BeEquivalentTo("Messaging.InMemoryTransport", "Messaging.InMemoryStorage");
        failure.Message.Should().Contain("Use a real broker instead.");
    }

    [Fact]
    public async Task should_pass_startup_validation_in_development_when_the_in_memory_transport_is_registered()
    {
        // given
        var services = _CreateServices(Microsoft.Extensions.Hosting.Environments.Development);
        services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
        });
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
