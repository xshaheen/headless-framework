// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Dashboard;
using Headless.Dashboard.Coordination;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Tests;

public sealed class SetupCoordinationDiscoveryTests
{
    [Fact]
    public void should_register_discovery_and_publish_endpoint_via_action_overload()
    {
        var services = new ServiceCollection();
        var membership = Substitute.For<INodeMembership>();
        membership.Identity.Returns(new NodeIdentity(new NodeId("node-1"), new NodeIncarnation(1)));
        services.AddSingleton(membership);

        services.AddHeadlessDashboard(dashboard =>
        {
            dashboard.WithNoAuth();
            dashboard.UseCoordinationDiscovery(options =>
            {
                options.AdvertisedAddress = "https://node-1.internal:5001/";
            });
        });

        using var provider = services.BuildServiceProvider();
        var coordinationOptions = provider.GetRequiredService<IOptions<CoordinationOptions>>().Value;
        var discovery = provider.GetRequiredService<INodeDiscoveryProvider>();
        var currentNode = provider.GetRequiredService<CurrentNodeIdentity>();

        coordinationOptions.Endpoints.Should().ContainKey(CoordinationDiscoveryOptions.DefaultEndpointKey);
        coordinationOptions
            .Endpoints[CoordinationDiscoveryOptions.DefaultEndpointKey]
            .Should()
            .Be("https://node-1.internal:5001");
        discovery.Should().BeOfType<CoordinationNodeDiscoveryProvider>();
        currentNode.Name.Should().Be("node-1");
    }

    [Fact]
    public void should_resolve_current_node_identity_after_membership_registers_and_retain_it_across_rejoin()
    {
        var services = new ServiceCollection();
        NodeIdentity? identity = null;
        var membership = Substitute.For<INodeMembership>();
        membership.Identity.Returns(_ => identity);
        services.AddSingleton(membership);

        services.AddHeadlessDashboard(dashboard =>
        {
            dashboard.WithNoAuth();
            dashboard.UseCoordinationDiscovery(options =>
            {
                options.AdvertisedAddress = "https://node-1.internal:5001/";
            });
        });

        using var provider = services.BuildServiceProvider();
        var currentNode = provider.GetRequiredService<CurrentNodeIdentity>();

        // Before membership registers, the name is not yet known.
        currentNode.Name.Should().BeNull();

        // Once registered, the live node id is returned.
        identity = new NodeIdentity(new NodeId("node-1"), new NodeIncarnation(1));
        currentNode.Name.Should().Be("node-1");

        // While a lost membership rejoins, the last seen node id is retained.
        identity = null;
        currentNode.Name.Should().Be("node-1");
    }

    [Fact]
    public void should_register_discovery_via_service_provider_overload()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<INodeMembership>());

        services.AddHeadlessDashboard(dashboard =>
        {
            dashboard.WithNoAuth();
            dashboard.UseCoordinationDiscovery(
                (options, _) =>
                {
                    options.AdvertisedAddress = "https://node-2.internal:5002";
                    options.EndpointKey = "custom.key";
                }
            );
        });

        using var provider = services.BuildServiceProvider();
        var coordinationOptions = provider.GetRequiredService<IOptions<CoordinationOptions>>().Value;

        coordinationOptions.Endpoints.Should().ContainKey("custom.key");
        coordinationOptions.Endpoints["custom.key"].Should().Be("https://node-2.internal:5002");
    }

    [Fact]
    public void should_register_discovery_via_configuration_overload()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["AdvertisedAddress"] = "https://node-3.internal:5003",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<INodeMembership>());

        services.AddHeadlessDashboard(dashboard =>
        {
            dashboard.WithNoAuth();
            dashboard.UseCoordinationDiscovery(config);
        });

        using var provider = services.BuildServiceProvider();
        var coordinationOptions = provider.GetRequiredService<IOptions<CoordinationOptions>>().Value;

        coordinationOptions
            .Endpoints[CoordinationDiscoveryOptions.DefaultEndpointKey]
            .Should()
            .Be("https://node-3.internal:5003");
    }

    [Fact]
    public void should_reject_null_arguments()
    {
        var services = new ServiceCollection();

        services.AddHeadlessDashboard(dashboard =>
        {
            dashboard.WithNoAuth();
            var actAction = () => dashboard.UseCoordinationDiscovery((Action<CoordinationDiscoveryOptions>)null!);
            var actProvider = () =>
                dashboard.UseCoordinationDiscovery((Action<CoordinationDiscoveryOptions, IServiceProvider>)null!);
            var actConfig = () => dashboard.UseCoordinationDiscovery((IConfiguration)null!);

            actAction.Should().Throw<ArgumentNullException>();
            actProvider.Should().Throw<ArgumentNullException>();
            actConfig.Should().Throw<ArgumentNullException>();
        });
    }
}
