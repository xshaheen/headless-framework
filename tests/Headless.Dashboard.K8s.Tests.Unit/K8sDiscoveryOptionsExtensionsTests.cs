// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Headless.Dashboard.K8s;
using Headless.Testing.Tests;
using k8s;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class K8sDiscoveryOptionsExtensionsTests : TestBase
{
    [Fact]
    public void should_register_k8s_discovery_with_defaults()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();

        // when
        services.AddHeadlessDashboard(dashboard => dashboard.WithHostAuthentication().UseK8sDiscovery());

        // then
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<INodeDiscoveryProvider>().Should().BeOfType<K8sNodeDiscoveryProvider>();
    }

    [Fact]
    public void should_register_k8s_discovery_with_options()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();

        // when
        services.AddHeadlessDashboard(dashboard =>
            dashboard
                .WithHostAuthentication()
                .UseK8sDiscovery(opt =>
                {
                    opt.Scheme = "https";
                    opt.ShowOnlyExplicitVisibleNodes = false;
                })
        );

        // then
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<K8sDiscoveryOptions>();
        options.Scheme.Should().Be("https");
        options.ShowOnlyExplicitVisibleNodes.Should().BeFalse();
        provider.GetRequiredService<INodeDiscoveryProvider>().Should().BeOfType<K8sNodeDiscoveryProvider>();
    }

    [Fact]
    public void should_bind_k8s_discovery_options_from_configuration()
    {
        // given: do NOT pre-assign K8sClientConfig; binding must not trigger ambient kubeconfig loading
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?> { ["Scheme"] = "https", ["ShowOnlyExplicitVisibleNodes"] = "false" }
            )
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();

        // when: explicit K8sClientConfig is configured AFTER UseK8sDiscovery(config)
        services.AddHeadlessDashboard(dashboard => dashboard.WithHostAuthentication().UseK8sDiscovery(config));
        var explicitConfig = new KubernetesClientConfiguration { Host = "http://127.0.0.1:1" };
        services.Configure<K8sDiscoveryOptions>(options => options.K8sClientConfig = explicitConfig);

        // then
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<K8sDiscoveryOptions>();
        options.Scheme.Should().Be("https");
        options.ShowOnlyExplicitVisibleNodes.Should().BeFalse();
        options.K8sClientConfig.Should().BeSameAs(explicitConfig);
    }

    [Fact]
    public void should_throw_when_use_k8s_discovery_options_action_is_null()
    {
        // given
        var services = new ServiceCollection();

        // when
        var act = () =>
            services.AddHeadlessDashboard(dashboard =>
                dashboard.WithHostAuthentication().UseK8sDiscovery((Action<K8sDiscoveryOptions>)null!)
            );

        // then
        act.Should().Throw<ArgumentNullException>();
    }
}
