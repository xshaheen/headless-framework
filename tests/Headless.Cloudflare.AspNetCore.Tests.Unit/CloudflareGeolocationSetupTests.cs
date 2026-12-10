// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Cloudflare;
using Headless.IpGeolocation;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class CloudflareGeolocationSetupTests : TestBase
{
    [Fact]
    public void should_register_a_scoped_current_ip_location_that_enriches_with_the_geolocator_by_default()
    {
        var services = new ServiceCollection();
        services.AddHeadlessCloudflare(cloudflare => cloudflare.UseCloudflareProxy().UseCloudflareGeolocation());

        services
            .Should()
            .ContainSingle(descriptor => descriptor.ServiceType == typeof(ICurrentIpLocation))
            .Which.Should()
            .Match<ServiceDescriptor>(descriptor =>
                descriptor.Lifetime == ServiceLifetime.Scoped
                && descriptor.ImplementationType == typeof(CloudflareCurrentIpLocation)
            );

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<ICurrentIpLocation>().Current.Should().BeNull();
        provider.GetService<IHttpContextAccessor>().Should().NotBeNull();
        provider
            .GetRequiredService<IOptions<CloudflareGeolocationOptions>>()
            .Value.FallbackMode.Should()
            .Be(CloudflareGeolocationFallbackMode.EnrichWithGeolocator);
    }

    [Fact]
    public void should_bind_options_from_configuration_and_from_either_delegate()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["FallbackMode"] = "CloudflareOnly" })
            .Build();

        using var bound = _Build(cloudflare => cloudflare.UseCloudflareGeolocation(configuration));
        using var direct = _Build(cloudflare =>
            cloudflare.UseCloudflareGeolocation(options =>
                options.FallbackMode = CloudflareGeolocationFallbackMode.FallbackWhenUnavailable
            )
        );
        using var withServices = _Build(cloudflare =>
            cloudflare.UseCloudflareGeolocation(
                (options, services) =>
                    options.FallbackMode = services is null
                        ? CloudflareGeolocationFallbackMode.EnrichWithGeolocator
                        : CloudflareGeolocationFallbackMode.CloudflareOnly
            )
        );

        _Mode(bound).Should().Be(CloudflareGeolocationFallbackMode.CloudflareOnly);
        _Mode(direct).Should().Be(CloudflareGeolocationFallbackMode.FallbackWhenUnavailable);
        _Mode(withServices).Should().Be(CloudflareGeolocationFallbackMode.CloudflareOnly);
    }

    [Fact]
    public void should_allow_registering_geolocation_before_the_proxy()
    {
        var services = new ServiceCollection();
        services.AddHeadlessCloudflare(cloudflare => cloudflare.UseCloudflareGeolocation().UseCloudflareProxy());

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<ICurrentIpLocation>().Should().BeOfType<CloudflareCurrentIpLocation>();
    }

    [Fact]
    public void should_require_the_cloudflare_proxy_registration()
    {
        var register = () =>
            new ServiceCollection().AddHeadlessCloudflare(cloudflare => cloudflare.UseCloudflareGeolocation());

        register.Should().Throw<InvalidOperationException>().WithMessage("*UseCloudflareProxy*");
    }

    [Fact]
    public void should_refuse_a_second_geolocation_registration()
    {
        var register = () =>
            new ServiceCollection().AddHeadlessCloudflare(cloudflare =>
                cloudflare.UseCloudflareGeolocation().UseCloudflareGeolocation()
            );

        register.Should().Throw<InvalidOperationException>().WithMessage("*already registered*");
    }

    [Fact]
    public void should_reject_an_undefined_fallback_mode_when_the_options_are_read()
    {
        using var provider = _Build(cloudflare =>
            cloudflare.UseCloudflareGeolocation(options => options.FallbackMode = (CloudflareGeolocationFallbackMode)42)
        );

        var read = () => _Mode(provider);

        read.Should().Throw<OptionsValidationException>().WithMessage("*Fallback Mode*");
    }

    [Fact]
    public void should_reject_null_arguments()
    {
        var configuration = () =>
            new ServiceCollection().AddHeadlessCloudflare(cloudflare =>
                cloudflare.UseCloudflareGeolocation((IConfiguration)null!)
            );
        var setupAction = () =>
            new ServiceCollection().AddHeadlessCloudflare(cloudflare =>
                cloudflare.UseCloudflareGeolocation((Action<CloudflareGeolocationOptions>)null!)
            );
        var setupWithServices = () =>
            new ServiceCollection().AddHeadlessCloudflare(cloudflare =>
                cloudflare.UseCloudflareGeolocation((Action<CloudflareGeolocationOptions, IServiceProvider>)null!)
            );

        configuration.Should().Throw<ArgumentNullException>();
        setupAction.Should().Throw<ArgumentNullException>();
        setupWithServices.Should().Throw<ArgumentNullException>();
    }

    private static CloudflareGeolocationFallbackMode _Mode(ServiceProvider provider) =>
        provider.GetRequiredService<IOptions<CloudflareGeolocationOptions>>().Value.FallbackMode;

    private static ServiceProvider _Build(Action<HeadlessCloudflareSetupBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddHeadlessCloudflare(cloudflare =>
        {
            cloudflare.UseCloudflareProxy();
            configure(cloudflare);
        });

        return services.BuildServiceProvider();
    }
}
