// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Features;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Definitions;

public sealed class StaticFeatureDefinitionStoreTests : TestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_a_provider_once_when_it_is_registered_twice(bool handFirst)
    {
        // given
        IServiceCollection services = new ServiceCollection();
        var hand = ServiceDescriptor.Singleton<IFeatureDefinitionProvider, CountingProvider>();

        if (handFirst)
        {
            services.Add(hand);
        }

        // The generated module makes this call for every provider of its project.
        services.AddFeatureDefinitionProvider<CountingProvider>();
        services.AddFeatureDefinitionProvider<CountingProvider>();

        if (!handFirst)
        {
            services.Add(hand);
        }

        var sut = _CreateStore(services);
        CountingProvider.Runs.Value = [];

        // when
        await sut.GetFeaturesAsync(AbortToken);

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
            services.AddFeatureDefinitionProvider<CountingProvider>();
        }

        services.AddSingleton<IFeatureDefinitionProvider>(_ => made[0]);
        services.AddSingleton<IFeatureDefinitionProvider>(made[1]);

        if (handFirst)
        {
            services.AddFeatureDefinitionProvider<CountingProvider>();
        }

        var sut = _CreateStore(services);
        CountingProvider.Runs.Value = [];

        // when
        await sut.GetFeaturesAsync(AbortToken);

        // then
        CountingProvider.Runs.Value.Should().Equal(made);
    }

    [Fact]
    public async Task should_run_a_provider_that_the_host_registered_as_scoped()
    {
        // given - the container refuses a scoped object outside a scope
        var services = new ServiceCollection();
        services.AddScoped<CountingProvider>();
        services.AddFeatureDefinitionProvider<CountingProvider>();
        services.AddScoped<IFeatureDefinitionProvider, CountingProvider>();
        var sut = _CreateStore(services);
        CountingProvider.Runs.Value = [];

        // when
        await sut.GetFeaturesAsync(AbortToken);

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
        services.AddFeatureDefinitionProvider<CountingProvider>();
        var sut = _CreateStore(services);
        CountingProvider.Runs.Value = [];

        // when
        await sut.GetFeaturesAsync(AbortToken);

        // then
        CountingProvider.Runs.Value.Should().ContainSingle().Which.Should().BeSameAs(hand);
    }

    private static StaticFeatureDefinitionStore _CreateStore(IServiceCollection services) =>
        new(services.BuildServiceProvider(validateScopes: true));

    private sealed class CountingProvider : IFeatureDefinitionProvider
    {
        public static AsyncLocal<List<CountingProvider>?> Runs { get; } = new();

        public void Define(IFeatureDefinitionContext context) => Runs.Value!.Add(this);
    }
}
