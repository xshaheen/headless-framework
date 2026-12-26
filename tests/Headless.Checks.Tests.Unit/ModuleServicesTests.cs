// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class ModuleServicesTests
{
    [Theory]
    [InlineData("as itself")]
    [InlineData("as a service")]
    [InlineData("as an object")]
    [InlineData("by a factory that names it")]
    public void should_leave_a_class_that_the_host_registered(string how)
    {
        // given
        var hand = how switch
        {
            "as itself" => ServiceDescriptor.Transient<Pricing, Pricing>(),
            "as a service" => ServiceDescriptor.Singleton<IPricing, Pricing>(),
            "as an object" => ServiceDescriptor.Singleton<IPricing>(new Pricing()),
            _ => ServiceDescriptor.Scoped<Pricing>(static _ => new Pricing()),
        };
        IServiceCollection services = new ServiceCollection();
        services.Add(hand);

        // when
        ModuleServices.AddMissing(services, ServiceDescriptor.Scoped<Pricing, Pricing>());

        // then
        services.Should().Equal([hand], how);
    }

    [Fact]
    public void should_add_each_missing_class_once()
    {
        IServiceCollection services = new ServiceCollection();

        ModuleServices.AddMissing(
            services,
            ServiceDescriptor.Scoped<Pricing, Pricing>(),
            ServiceDescriptor.Scoped<Rates, Rates>(),
            ServiceDescriptor.Scoped<Pricing, Pricing>()
        );

        services.Select(x => x.ServiceType).Should().Equal(typeof(Pricing), typeof(Rates));
    }

    [Fact]
    public void should_add_a_class_that_the_host_registered_only_under_a_key()
    {
        // given - a constructor that asks for the class without a key would not get this one
        IServiceCollection services = new ServiceCollection();
        services.AddKeyedSingleton<Pricing>("a");

        // when
        ModuleServices.AddMissing(services, ServiceDescriptor.Scoped<Pricing, Pricing>());

        // then
        services.Should().ContainSingle(x => !x.IsKeyedService && x.ServiceType == typeof(Pricing));
    }

    [Fact]
    public void should_keep_a_disposable_singleton_of_the_host_alive_after_a_scope()
    {
        // given - the host registered the class first, and other services after it
        var services = new ServiceCollection();
        services.AddSingleton<OpenPricing>();
        services.AddSingleton<Rates>();
        services.AddKeyedScoped<OpenPricing>("a");

        // when
        ModuleServices.AddRole<IPricing, OpenPricing>(services, ServiceLifetime.Scoped);

        // then
        using var provider = services.BuildServiceProvider(validateScopes: true);
        OpenPricing pricing;

        using (var scope = provider.CreateScope())
        {
            pricing = (OpenPricing)scope.ServiceProvider.GetRequiredService<IPricing>();
        }

        pricing.IsDisposed.Should().BeFalse();
        provider.GetRequiredService<IPricing>().Should().BeSameAs(pricing);
    }

    [Theory]
    [InlineData(ServiceLifetime.Singleton)]
    [InlineData(ServiceLifetime.Scoped)]
    public void should_hand_out_one_object_as_the_class_and_as_its_role(ServiceLifetime lifetime)
    {
        // given
        var services = new ServiceCollection();

        // when
        ModuleServices.AddRole<IPricing, Pricing>(services, lifetime);
        ModuleServices.AddRole<IPricing, Pricing>(services, lifetime);

        // then
        using var provider = _Build(services);
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var pricing = first.ServiceProvider.GetServices<IPricing>().Should().ContainSingle().Which;
        pricing.Should().BeSameAs(first.ServiceProvider.GetRequiredService<Pricing>());
        ReferenceEquals(pricing, second.ServiceProvider.GetRequiredService<IPricing>())
            .Should()
            .Be(lifetime is ServiceLifetime.Singleton);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_follow_the_lifetime_that_the_host_gives_the_class(bool isAfter)
    {
        // given
        var services = new ServiceCollection();

        // when
        if (!isAfter)
        {
            services.AddScoped<Pricing>();
        }

        ModuleServices.AddRole<IPricing, Pricing>(services, ServiceLifetime.Singleton);

        if (isAfter)
        {
            services.AddScoped<Pricing>();
        }

        // then - the checks of the container find no scoped object in a singleton
        using var provider = _Build(services);
        using var scope = provider.CreateScope();
        scope
            .ServiceProvider.GetRequiredService<IPricing>()
            .Should()
            .BeSameAs(scope.ServiceProvider.GetRequiredService<Pricing>());
    }

    [Fact]
    public void should_add_the_role_beside_a_class_that_the_host_registered_another_way()
    {
        // given - a factory for the interface may make any class
        var services = new ServiceCollection();
        services.AddSingleton<IPricing>(static _ => new Pricing());

        // when
        ModuleServices.AddRole<IPricing, Pricing>(services, ServiceLifetime.Singleton);

        // then
        services.Count(x => x.ServiceType == typeof(IPricing)).Should().Be(2);
    }

    [Theory]
    [InlineData(ServiceLifetime.Singleton)]
    [InlineData(ServiceLifetime.Scoped)]
    public void should_dispose_an_object_no_earlier_than_its_lifetime_ends(ServiceLifetime lifetime)
    {
        // given
        var services = new ServiceCollection();
        ModuleServices.AddRole<IPricing, OpenPricing>(services, lifetime);
        var provider = _Build(services);
        OpenPricing pricing;

        // when
        using (var scope = provider.CreateScope())
        {
            pricing = (OpenPricing)scope.ServiceProvider.GetRequiredService<IPricing>();
        }

        // then
        pricing.IsDisposed.Should().Be(lifetime is ServiceLifetime.Scoped);
        provider.Dispose();
        pricing.IsDisposed.Should().BeTrue();
    }

    private static ServiceProvider _Build(IServiceCollection services) =>
        services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

    private interface IPricing;

    private sealed class Pricing : IPricing;

    private sealed class OpenPricing : IPricing, IDisposable
    {
        public bool IsDisposed { get; private set; }

        public void Dispose() => IsDisposed = true;
    }

    private sealed class Rates;
}
