// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Caching;
using Headless.Features;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Setup;

public sealed class FeaturesEnumNamingTests : TestBase
{
    [Fact]
    public async Task should_store_typed_values_with_the_host_enum_naming()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessCaching(setup => setup.UseInMemory());
        services.AddSingleton(Substitute.For<IFeatureValueStore>());
        services.AddSingleton(Substitute.For<IFeatureDefinitionManager>());
        services.AddHeadlessFeatures(setup => setup.UseEntityFramework<OptionsTestDbContext>());
        services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.MemberName);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        // when
        var manager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();

        // then
        StorageJson.For(manager).Should().BeSameAs(provider.GetRequiredService<EnumNaming>().StorageJsonOptions);
    }

    [Fact]
    public async Task should_read_a_typed_value_with_the_options_of_the_manager()
    {
        // given
        var tier = Feature.FromRuntimeName<PlanTier>("tier");
        var manager = Substitute.For<IFeatureManager, IStorageJsonOptionsSource>();
        ((IStorageJsonOptionsSource)manager).StorageJsonOptions.Returns(
            new EnumNaming(JsonNamingPolicy.SnakeCaseLower).StorageJsonOptions
        );
        manager.GetValueAsync(tier, null, null, true, AbortToken).Returns(new FeatureValue("tier", "\"top_tier\""));

        // when
        var read = await manager.GetAsync(tier, AbortToken);

        // then
        read.Should().Be(PlanTier.TopTier);
    }

    private enum PlanTier
    {
        BaseTier = 0,
        TopTier = 1,
    }

    private sealed class OptionsTestDbContext(DbContextOptions<OptionsTestDbContext> options) : DbContext(options);
}
