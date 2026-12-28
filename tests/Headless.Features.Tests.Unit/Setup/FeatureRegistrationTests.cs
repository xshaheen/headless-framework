// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Caching;
using Headless.Context;
using Headless.Features;
using Headless.Features.Resources;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Setup;

public sealed class FeatureRegistrationTests : TestBase
{
    [Fact]
    public void should_keep_the_apps_error_descriptor_when_it_is_registered_first()
    {
        // given
        var descriptor = Substitute.For<IFeatureErrorsDescriptor>();
        var services = new ServiceCollection();
        services.AddSingleton(descriptor);

        // when
        services.AddHeadlessFeatures(setup => setup.UseEntityFramework<RegistrationTestDbContext>());
        using var provider = services.BuildServiceProvider();

        // then
        provider.GetRequiredService<IFeatureErrorsDescriptor>().Should().BeSameAs(descriptor);
    }

    [Fact]
    public async Task should_read_features_in_a_host_that_registers_no_principal_accessor()
    {
        // given a worker: no ServiceDefaults, so nothing supplies the current principal, only the tenant's edition
        var feature = new FeatureDefinition("Reports", isVisibleToClients: true);
        var definitions = Substitute.For<IFeatureDefinitionManager>();
        definitions.FindAsync("Reports", AbortToken).Returns(feature);
        definitions.GetFeaturesAsync(AbortToken).Returns([feature]);
        var editions = Substitute.For<ITenantEditionResolver>();
        editions.GetEditionIdAsync("tenant-1", AbortToken).Returns("pro");
        var store = Substitute.For<IFeatureValueStore>();
        store.GetOrDefaultAsync(default!, default!, default, AbortToken).ReturnsForAnyArgs((string?)null);
        store
            .GetOrDefaultAsync("Reports", FeatureValueProviderNames.Edition, "pro", AbortToken)
            .Returns("from-edition");
        store.GetAllAsync(Arg.Any<HashSet<string>>(), Arg.Any<string>(), Arg.Any<string?>(), AbortToken).Returns([]);
        store
            .GetAllAsync(Arg.Any<HashSet<string>>(), FeatureValueProviderNames.Edition, "pro", AbortToken)
            .Returns([new FeatureValue("Reports", "from-edition")]);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(definitions);
        services.AddSingleton(editions);
        services.AddSingleton(store);
        services.AddSingleton(Substitute.For<ICache>());
        services.AddHeadlessFeatures(setup => setup.UseEntityFramework<RegistrationTestDbContext>());
        await using var provider = services.BuildServiceProvider();

        // when
        var value = await provider
            .GetRequiredService<IFeatureManager>()
            .GetValueAsync(
                Feature.FromRuntimeName<string?>("Reports"),
                FeatureValueProviderNames.Tenant,
                "tenant-1",
                cancellationToken: AbortToken
            );
        var visible = await provider
            .GetRequiredService<IClientVisibleFeaturesReader>()
            .GetAsync(new PrincipalContext(new ClaimsPrincipal(), "tenant-1"), AbortToken);

        // then
        value.Value.Should().Be("from-edition");
        visible.Should().Contain("Reports", "from-edition");
    }

    [Theory]
    [InlineData(typeof(DuplicateFeatureProvider), "*Duplicate feature name: Reports.Export*")]
    [InlineData(typeof(DuplicateGroupProvider), "*existing feature group with name: Reports*")]
    [InlineData(typeof(ValidProvider), null)]
    public async Task should_validate_the_static_catalog_at_startup(Type definitionProvider, string? failure)
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton(typeof(IFeatureDefinitionProvider), definitionProvider);
        services.AddHeadlessFeatures(setup => setup.UseEntityFramework<RegistrationTestDbContext>());
        await using var provider = services.BuildServiceProvider();
        var validators = provider
            .GetServices<IHeadlessStartupValidator>()
            .Where(static v => v.GetType().Assembly == typeof(FeatureManagementProvidersOptions).Assembly);

        // when
        var act = async () =>
        {
            foreach (var validator in validators)
            {
                await validator.ValidateAsync(AbortToken);
            }
        };

        // then
        if (failure is null)
        {
            await act.Should().NotThrowAsync();
        }
        else
        {
            await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage(failure);
        }
    }

#pragma warning disable HA019 // Each test creates or registers the provider it needs, so the module must leave them out.
    private sealed class ValidProvider : IFeatureDefinitionProvider
    {
        public void Define(IFeatureDefinitionContext context) =>
            context.AddGroup("Reports").AddChild(Feature.FromRuntimeName<string?>("Reports.Export"), null);
    }

    private sealed class DuplicateFeatureProvider : IFeatureDefinitionProvider
    {
        public void Define(IFeatureDefinitionContext context)
        {
            context.AddGroup("Reports").AddChild(Feature.FromRuntimeName<string?>("Reports.Export"), null);
            context.AddGroup("Billing").AddChild(Feature.FromRuntimeName<string?>("Reports.Export"), null);
        }
    }

    private sealed class DuplicateGroupProvider : IFeatureDefinitionProvider
    {
        public void Define(IFeatureDefinitionContext context)
        {
            context.AddGroup("Reports");
            context.AddGroup("Reports");
        }
    }
#pragma warning restore HA019

    private sealed class RegistrationTestDbContext(DbContextOptions<RegistrationTestDbContext> options)
        : DbContext(options);
}
