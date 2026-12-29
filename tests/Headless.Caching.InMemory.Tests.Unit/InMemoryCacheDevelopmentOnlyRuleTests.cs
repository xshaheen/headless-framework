// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

public sealed class InMemoryCacheDevelopmentOnlyRuleTests : TestBase
{
    [Fact]
    public async Task should_start_a_production_host_that_registers_the_in_memory_cache()
    {
        // given an in-memory cache is a valid choice in a deployed host, so it declares no development-only rule
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings
            {
                EnvironmentName = Microsoft.Extensions.Hosting.Environments.Production,
            }
        );
        builder.Services.AddHeadlessCaching(static setup => setup.UseInMemory());
        using var host = builder.Build();

        // when
        var act = async () =>
        {
            await host.StartAsync(AbortToken);
            await host.StopAsync(AbortToken);
        };

        // then
        await act.Should().NotThrowAsync();
    }
}
