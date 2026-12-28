// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Settings;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Definitions;

public sealed class StaticSettingDefinitionStoreTests : TestBase
{
    [Fact]
    public async Task should_get_all_static_definitions()
    {
        // given
        var sut = _CreateStore(new TestSettingDefinitionProvider());

        // when
        var result = await sut.GetAllAsync(AbortToken);

        // then
        result.Should().HaveCount(2);
        result.Should().Contain(d => d.Name == "Setting1");
        result.Should().Contain(d => d.Name == "Setting2");
    }

    [Fact]
    public async Task should_get_definition_by_name()
    {
        // given
        var sut = _CreateStore(new TestSettingDefinitionProvider());

        // when
        var result = await sut.GetOrDefaultAsync("Setting1", AbortToken);

        // then
        result.Should().NotBeNull();
        result!.Name.Should().Be("Setting1");
        result.DefaultValue.Should().Be("default1");
    }

    [Fact]
    public async Task should_return_null_when_not_found()
    {
        // given
        var sut = _CreateStore(new TestSettingDefinitionProvider());

        // when
        var result = await sut.GetOrDefaultAsync("NonExistent", AbortToken);

        // then
        result.Should().BeNull();
    }

    [Fact]
    public async Task should_collect_from_all_providers()
    {
        // given
        var sut = _CreateStore(new TestSettingDefinitionProvider(), new AnotherSettingDefinitionProvider());

        // when
        var result = await sut.GetAllAsync(AbortToken);

        // then
        result.Should().HaveCount(3);
        result.Should().Contain(d => d.Name == "Setting1");
        result.Should().Contain(d => d.Name == "Setting2");
        result.Should().Contain(d => d.Name == "AnotherSetting");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_a_provider_once_when_it_is_registered_twice(bool handFirst)
    {
        // given
        IServiceCollection services = new ServiceCollection();
        var hand = ServiceDescriptor.Singleton<ISettingDefinitionProvider, CountingProvider>();

        if (handFirst)
        {
            services.Add(hand);
        }

        // The generated module makes this call for every provider of its project.
        services.AddSettingDefinitionProvider<CountingProvider>();
        services.AddSettingDefinitionProvider<CountingProvider>();

        if (!handFirst)
        {
            services.Add(hand);
        }

        var sut = _CreateStore(services);
        CountingProvider.Runs.Value = [];

        // when
        await sut.GetAllAsync(AbortToken);

        // then
        CountingProvider.Runs.Value.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_every_object_that_the_host_made_in_place_of_the_one_of_the_module(bool handFirst)
    {
        // given
        CountingProvider[] made = [new(), new()];
        var services = new ServiceCollection();

        if (!handFirst)
        {
            services.AddSettingDefinitionProvider<CountingProvider>();
        }

        services.AddSingleton<ISettingDefinitionProvider>(_ => made[0]);
        services.AddSingleton<ISettingDefinitionProvider>(made[1]);

        if (handFirst)
        {
            services.AddSettingDefinitionProvider<CountingProvider>();
        }

        var sut = _CreateStore(services);
        CountingProvider.Runs.Value = [];

        // when
        await sut.GetAllAsync(AbortToken);

        // then
        CountingProvider.Runs.Value.Should().Equal(made);
    }

    [Fact]
    public async Task should_run_a_provider_that_the_host_registered_as_scoped()
    {
        // given - the container refuses a scoped object outside a scope
        var services = new ServiceCollection();
        services.AddScoped<CountingProvider>();
        services.AddSettingDefinitionProvider<CountingProvider>();
        services.AddScoped<ISettingDefinitionProvider, CountingProvider>();
        var sut = _CreateStore(services);
        CountingProvider.Runs.Value = [];

        // when
        await sut.GetAllAsync(AbortToken);

        // then
        CountingProvider.Runs.Value.Should().ContainSingle();
    }

    [Fact]
    public async Task should_run_the_object_of_the_host_when_it_registered_the_provider_itself()
    {
        // given
        var services = new ServiceCollection();
        var hand = new CountingProvider();
        services.AddSingleton(hand);
        services.AddSettingDefinitionProvider<CountingProvider>();
        var sut = _CreateStore(services);
        CountingProvider.Runs.Value = [];

        // when
        await sut.GetAllAsync(AbortToken);

        // then
        CountingProvider.Runs.Value.Should().ContainSingle().Which.Should().BeSameAs(hand);
    }

    private static StaticSettingDefinitionStore _CreateStore(params ISettingDefinitionProvider[] providers)
    {
        var services = new ServiceCollection();

        foreach (var provider in providers)
        {
            services.AddSingleton(provider);
        }

        return _CreateStore(services);
    }

    private static StaticSettingDefinitionStore _CreateStore(IServiceCollection services) =>
        new(services.BuildServiceProvider(validateScopes: true));

    private sealed class CountingProvider : ISettingDefinitionProvider
    {
        public static AsyncLocal<List<CountingProvider>?> Runs { get; } = new();

        public void Define(ISettingDefinitionContext context) => Runs.Value!.Add(this);
    }

#pragma warning disable HA019 // Each test creates or registers the provider it needs, so the module must leave them out.
    private sealed class TestSettingDefinitionProvider : ISettingDefinitionProvider
    {
        public void Define(ISettingDefinitionContext context)
        {
            context.Add(Setting.FromRuntimeName<string?>("Setting1"), "default1");
            context.Add(Setting.FromRuntimeName<string?>("Setting2"), "default2");
        }
    }

    private sealed class AnotherSettingDefinitionProvider : ISettingDefinitionProvider
    {
        public void Define(ISettingDefinitionContext context)
        {
            context.Add(Setting.FromRuntimeName<string?>("AnotherSetting"), "another-default");
        }
    }
#pragma warning restore HA019
}
