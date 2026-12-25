// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Headless.Dashboard.K8s;
using Headless.Testing.Tests;
using k8s;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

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
        // given
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?> { ["Scheme"] = "https", ["ShowOnlyExplicitVisibleNodes"] = "false" }
            )
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        // The binder reads the nested client configuration, which would otherwise resolve the machine's kubeconfig.
        services.Configure<K8sDiscoveryOptions>(options =>
            options.K8sClientConfig = new KubernetesClientConfiguration { Host = "http://127.0.0.1:1" }
        );

        // when
        services.AddHeadlessDashboard(dashboard => dashboard.WithHostAuthentication().UseK8sDiscovery(config));

        // then
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<K8sDiscoveryOptions>();
        options.Scheme.Should().Be("https");
        options.ShowOnlyExplicitVisibleNodes.Should().BeFalse();
    }

    [Fact]
    public async Task should_stop_startup_when_the_default_section_holds_the_client_configuration()
    {
        // The call without arguments reads the other options only, so the host would ignore the value.
        var validate = () => _ValidateAsync((dashboard, _) => dashboard.UseK8sDiscovery());

        (await validate.Should().ThrowAsync<OptionsValidationException>())
            .Which.Failures.Should()
            .Equal("Headless:Dashboard:K8s has no option \"K8sClientConfig\" (from in-memory configuration).");
    }

    [Fact]
    public async Task should_start_when_the_section_that_holds_the_client_configuration_is_passed()
    {
        var validate = () => _ValidateAsync((dashboard, section) => dashboard.UseK8sDiscovery(section));

        await validate.Should().NotThrowAsync();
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

    private static async Task _ValidateAsync(Action<HeadlessDashboardSetupBuilder, IConfigurationSection> use)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Dashboard:K8s:Scheme"] = "https",
                    ["Headless:Dashboard:K8s:K8sClientConfig:Host"] = "https://cluster.example.com",
                }
            )
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessDashboard(dashboard =>
        {
            dashboard.WithHostAuthentication();
            use(dashboard, configuration.GetSection(K8sDiscoveryOptions.SectionPath));
        });
        await using var provider = services.BuildServiceProvider();

        await provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);
    }
}
