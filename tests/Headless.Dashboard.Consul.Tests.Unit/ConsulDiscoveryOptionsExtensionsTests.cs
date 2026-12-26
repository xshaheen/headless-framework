// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Headless.Dashboard.Consul;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class ConsulDiscoveryOptionsExtensionsTests : TestBase
{
    [Fact]
    public void should_register_consul_discovery_with_defaults()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();

        // when
        services.AddHeadlessDashboard(dashboard => dashboard.WithHostAuthentication().UseConsulDiscovery());

        // then
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<INodeDiscoveryProvider>().Should().BeOfType<ConsulNodeDiscoveryProvider>();
    }

    [Fact]
    public void should_register_current_node_identity_with_configured_node_name()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDashboard(dashboard =>
            dashboard.WithHostAuthentication().UseConsulDiscovery(options => options.NodeName = "node-a")
        );

        // when
        using var provider = services.BuildServiceProvider();

        // then - forwarding reads this to recognize the current node and never call it as a peer
        provider.GetRequiredService<CurrentNodeIdentity>().Name.Should().Be("node-a");
    }

    [Fact]
    public void should_bind_consul_discovery_options_from_configuration()
    {
        // given
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["NodeName"] = "node-b", ["Scheme"] = "https" })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();

        // when
        services.AddHeadlessDashboard(dashboard => dashboard.WithHostAuthentication().UseConsulDiscovery(config));

        // then
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<ConsulDiscoveryOptions>();
        options.NodeName.Should().Be("node-b");
        options.Scheme.Should().Be("https");
    }

    [Fact]
    public async Task should_stop_the_start_when_a_discovery_key_is_misspelled()
    {
        // given
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([KeyValuePair.Create("Discovery:Schem", (string?)"https")])
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDashboard(dashboard =>
            dashboard.WithHostAuthentication().UseConsulDiscovery(configuration.GetSection("Discovery"))
        );
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<OptionsValidationException>()).WithMessage("Discovery has no option \"Schem\"*");
    }
}
