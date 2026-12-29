// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class AddModuleTests
{
    [Fact]
    public void should_register_what_the_module_declares()
    {
        var services = new ServiceCollection();

        var returned = services.AddModule<ShopModule>();

        returned.Should().BeSameAs(services);
        services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(ShopService));
    }

    [Fact]
    public void should_register_a_module_once_per_service_collection()
    {
        // given
        var first = new ServiceCollection();
        var second = new ServiceCollection();

        // when
        first.AddModule<ShopModule>().AddModule<BillingModule>().AddModule<ShopModule>();
        second.AddModule<ShopModule>();

        // then
        first
            .Where(descriptor => descriptor.ServiceType == typeof(ShopService))
            .Should()
            .ContainSingle("the module registers with Add, so a second run would show");
        first.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(BillingService));
        second.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(ShopService));
    }

    [Fact]
    public void should_register_once_when_a_module_is_added_again_while_it_registers()
    {
        // given a setup method of the project that adds its own module, called by that module
        var services = new ServiceCollection();

        // when
        services.AddModule<LoopModule>();

        // then
        services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(LoopService));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_register_nothing_of_a_module_that_a_condition_leaves_out(bool isEnabled)
    {
        var services = new ServiceCollection();

        if (isEnabled)
        {
            services.AddModule<ShopModule>();
        }

        services.AddModule<BillingModule>();

        services.Any(descriptor => descriptor.ServiceType == typeof(ShopService)).Should().Be(isEnabled);
        services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(BillingService));
    }

    [Fact]
    public void should_reject_a_null_service_collection()
    {
        var act = () => ((IServiceCollection)null!).AddModule<ShopModule>();

        act.Should().Throw<ArgumentNullException>().WithParameterName("services");
    }

    private sealed class ShopService;

    private sealed class BillingService;

    private sealed class LoopService;

    private sealed class ShopModule : IModule
    {
        static void IModule.Register(IServiceCollection services) => services.AddSingleton<ShopService>();
    }

    private sealed class BillingModule : IModule
    {
        static void IModule.Register(IServiceCollection services) => services.AddSingleton<BillingService>();
    }

    private sealed class LoopModule : IModule
    {
        static void IModule.Register(IServiceCollection services) =>
            services.AddModule<LoopModule>().AddSingleton<LoopService>();
    }
}
