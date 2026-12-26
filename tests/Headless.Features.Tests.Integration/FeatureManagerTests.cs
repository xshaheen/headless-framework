using Headless;
using Headless.Features;
using Headless.Features.Resources;
using Headless.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tests.TestSetup;

namespace Tests;

public sealed class FeatureManagerTests(FeaturesTestFixture fixture) : FeaturesTestBase(fixture)
{
    private static readonly FeatureGroupDefinition[] _GroupDefinitions =
    [
        TestData.CreateGroupDefinition(4),
        TestData.CreateGroupDefinition(5),
        TestData.CreateGroupDefinition(7),
    ];

    // Not defined feature

    [Fact]
    public async Task should_error_when_get_not_defined_feature()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost();
        await using var scope = host.Services.CreateAsyncScope();
        var featureManager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();
        const string featureName = "NotDefined";
        const string editionId = "AnyEditionId";

        // when
        var act = () =>
            featureManager.GetValueAsync(
                Feature.FromRuntimeName<string?>(featureName),
                FeatureValueProviderNames.Edition,
                editionId
            );

        // then
        await act.Should()
            .ThrowAsync<ConflictException>()
            .WithMessage("g:feature_not_defined: The feature 'NotDefined' is undefined.");
    }

    [Fact]
    public async Task should_return_empty_when_get_all_not_defined_feature()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost();
        await using var scope = host.Services.CreateAsyncScope();
        var featureManager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();

        // when
        var features = await featureManager.GetAllForEditionAsync("AnyEditionId", cancellationToken: AbortToken);

        // then
        features.Should().BeEmpty();
    }

    // Default value feature

    [Fact]
    public async Task should_get_default_value()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddFeatureDefinitionProvider<FeaturesDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var featureManager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();
        var defaultFeatureValues = _GetDefaultFeatureValues();
        var oneOfFeatures = Random.Shared.GetRandomOfList(defaultFeatureValues);

        // when
        var features = await featureManager.GetAllAsync(
            FeatureValueProviderNames.DefaultValue,
            cancellationToken: AbortToken
        );
        var feature = await featureManager.GetValueAsync(
            Feature.FromRuntimeName<string?>(oneOfFeatures.Name),
            FeatureValueProviderNames.DefaultValue,
            cancellationToken: AbortToken
        );

        // then
        features.Should().HaveCount(16);
        features.Should().BeEquivalentTo(defaultFeatureValues);
        feature.Should().NotBeNull();
        feature.Should().BeEquivalentTo(oneOfFeatures);
        feature.Value.Should().Be(oneOfFeatures.Value);
        feature.Provider.Should().NotBeNull();
        feature.Provider.Name.Should().Be(DefaultValueFeatureValueProvider.ProviderName);
        feature.Provider.Key.Should().BeNull();
    }

    // Fallback

    [Fact]
    public async Task should_fallback_to_default_value_when_edition_not_has_any_value()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddFeatureDefinitionProvider<FeaturesDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var featureManager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();
        var defaultFeatureValues = _GetDefaultFeatureValues();
        var oneOfFeatures = Random.Shared.GetRandomOfList(defaultFeatureValues);
        const string editionId = "AnyEditionId";

        // when
        var features = await featureManager.GetAllForEditionAsync(editionId, cancellationToken: AbortToken);
        var feature = await featureManager.GetValueAsync(
            Feature.FromRuntimeName<string?>(oneOfFeatures.Name),
            FeatureValueProviderNames.Edition,
            editionId,
            cancellationToken: AbortToken
        );

        // then
        features.Should().HaveCount(16);
        features.Should().BeEquivalentTo(defaultFeatureValues);
        feature.Should().NotBeNull();
        feature.Should().BeEquivalentTo(oneOfFeatures);
        feature.Value.Should().Be(oneOfFeatures.Value);
        feature.Provider.Should().NotBeNull();
        feature.Provider.Name.Should().Be(DefaultValueFeatureValueProvider.ProviderName);
        feature.Provider.Key.Should().BeNull();
    }

    [Fact]
    public async Task should_not_fallback_when_edition_not_has_any_value_and_no_fallback()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddFeatureDefinitionProvider<FeaturesDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var featureManager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();
        var oneOfFeatures = _GroupDefinitions[0].Features[0];
        const string editionId = "AnyEditionId";

        // when
        var features = await featureManager.GetAllForEditionAsync(
            editionId,
            fallback: false,
            cancellationToken: AbortToken
        );
        var feature = await featureManager.GetValueAsync(
            Feature.FromRuntimeName<string?>(oneOfFeatures.Name),
            FeatureValueProviderNames.Edition,
            editionId,
            fallback: false,
            cancellationToken: AbortToken
        );

        // then
        features.Should().BeEmpty();
        feature.Should().NotBeNull();
        feature.Name.Should().Be(oneOfFeatures.Name);
        feature.Value.Should().BeNull();
        feature.Provider.Should().BeNull();
    }

    // Grant & Revoke feature value

    [Fact]
    public async Task should_be_able_to_grant_and_revoke_features()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddFeatureDefinitionProvider<Feature1FeaturesDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var featureManager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();
        const string featureName = "Feature1";
        const string editionId = "AnyEditionId";

        // pre conditions: not granted
        var feature = await featureManager.GetValueAsync(
            Feature.FromRuntimeName<string?>(featureName),
            FeatureValueProviderNames.Edition,
            editionId,
            cancellationToken: AbortToken
        );
        feature.Should().NotBeNull();
        feature.Value.Should().Be("false");
        feature.Name.Should().Be(featureName);
        feature.Provider.Should().NotBeNull();
        feature.Provider.Name.Should().Be(DefaultValueFeatureValueProvider.ProviderName);
        feature.Provider.Key.Should().BeNull();

        var features = await featureManager.GetAllForEditionAsync(editionId, cancellationToken: AbortToken);
        features.Should().ContainSingle();
        features[0].Should().BeEquivalentTo(feature);

        // when: grant
        await featureManager.GrantToEditionAndCommitAsync(
            Feature.FromRuntimeName<bool>(featureName),
            editionId,
            cancellationToken: AbortToken
        );

        // then: granted
        feature = await featureManager.GetValueAsync(
            Feature.FromRuntimeName<string?>(featureName),
            FeatureValueProviderNames.Edition,
            editionId,
            cancellationToken: AbortToken
        );
        feature.Should().NotBeNull();
        feature.Value.Should().Be("true");
        feature.Name.Should().Be(featureName);
        feature.Provider.Should().NotBeNull();
        feature.Provider.Name.Should().Be(EditionFeatureValueProvider.ProviderName);
        feature.Provider.Key.Should().Be(editionId);

        features = await featureManager.GetAllForEditionAsync(feature.Provider.Key, cancellationToken: AbortToken);
        features.Should().ContainSingle();
        features[0].Should().BeEquivalentTo(feature);

        // when: revoke
        await featureManager.RevokeFromEditionAndCommitAsync(
            Feature.FromRuntimeName<bool>(featureName),
            editionId,
            cancellationToken: AbortToken
        );

        // then: revoked
        feature = await featureManager.GetValueAsync(
            Feature.FromRuntimeName<string?>(featureName),
            FeatureValueProviderNames.Edition,
            editionId,
            cancellationToken: AbortToken
        );
        feature.Should().NotBeNull();
        feature.Value.Should().Be("false");
        feature.Name.Should().Be(featureName);
        feature.Provider.Should().NotBeNull();
        feature.Provider.Name.Should().Be(EditionFeatureValueProvider.ProviderName);
        feature.Provider.Key.Should().Be(editionId);
    }

    [Fact]
    public async Task should_store_and_clear_a_batch_of_edition_values_in_one_call()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddFeatureDefinitionProvider<TwoFeaturesDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var featureManager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();
        var valueRepository = scope.ServiceProvider.GetRequiredService<IFeatureValueRecordRepository>();
        const string editionId = "AnyEditionId";
        await featureManager.GrantToEditionAndCommitAsync(
            Feature.FromRuntimeName<bool>("Feature2"),
            editionId,
            cancellationToken: AbortToken
        );

        // when
        await featureManager.SetAndCommitAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Feature1"] = "true", ["Feature2"] = null },
            FeatureValueProviderNames.Edition,
            editionId,
            cancellationToken: AbortToken
        );

        // then
        (
            await featureManager.GetValueAsync(
                Feature.FromRuntimeName<string?>("Feature1"),
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken: AbortToken
            )
        )
            .Value.Should()
            .Be("true");
        var feature2 = await featureManager.GetValueAsync(
            Feature.FromRuntimeName<string?>("Feature2"),
            FeatureValueProviderNames.Edition,
            editionId,
            cancellationToken: AbortToken
        );
        feature2.Value.Should().Be("false");
        feature2.Provider!.Name.Should().Be(DefaultValueFeatureValueProvider.ProviderName);
        var stored = await valueRepository.GetListAsync(
            EditionFeatureValueProvider.ProviderName,
            editionId,
            AbortToken
        );
        stored.Should().ContainSingle().Which.Name.Should().Be("Feature1");
    }

    [Fact]
    public async Task should_invalidate_cached_feature_end_to_end_when_repository_updates_record()
    {
        // given
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddFeatureDefinitionProvider<Feature1FeaturesDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var featureManager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();
        var valueRepository = scope.ServiceProvider.GetRequiredService<IFeatureValueRecordRepository>();
        const string featureName = "Feature1";
        const string editionId = "AnyEditionId";
        const string updatedValue = "UpdatedByRepository";

        await featureManager.SetAndCommitAsync(
            Feature.FromRuntimeName<string>(featureName),
            "true",
            FeatureValueProviderNames.Edition,
            editionId,
            cancellationToken: AbortToken
        );

        (
            await featureManager.GetValueAsync(
                Feature.FromRuntimeName<string?>(featureName),
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken: AbortToken
            )
        )
            .Value.Should()
            .Be("true");

        var record = await valueRepository.FindAsync(
            featureName,
            EditionFeatureValueProvider.ProviderName,
            editionId,
            AbortToken
        );
        record.Should().NotBeNull();

        // when
        var updatedRecord = new FeatureValueRecord(
            record!.Id,
            record.Name,
            updatedValue,
            record.ProviderName,
            record.ProviderKey
        );
        await valueRepository.UpdateAsync(updatedRecord, AbortToken);

        // then
        (
            await featureManager.GetValueAsync(
                Feature.FromRuntimeName<string?>(featureName),
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken: AbortToken
            )
        )
            .Value.Should()
            .Be(updatedValue);
    }

    [Fact]
    public async Task should_get_dynamic_features()
    {
        // given: host1 with dynamic feature store enabled
        await Fixture.ResetAsync();
        using var host1 = _CreateDynamicEnabledHostBuilder<Host1FeaturesDefinitionProvider>().Build();
        await using var scope1 = host1.Services.CreateAsyncScope();
        var featureManager1 = scope1.ServiceProvider.GetRequiredService<IFeatureManager>();
        var dynamicStore1 = scope1.ServiceProvider.GetRequiredService<IDynamicFeatureDefinitionStore>();
        const string host1Feature = "Feature1";
        const string host1FeatureValue = "Value1";

        // given: host2 with dynamic feature store enabled
        using var host2 = _CreateDynamicEnabledHostBuilder<Host2FeaturesDefinitionProvider>().Build();
        await using var scope2 = host2.Services.CreateAsyncScope();
        var featureManager2 = scope2.ServiceProvider.GetRequiredService<IFeatureManager>();
        var dynamicStore2 = scope2.ServiceProvider.GetRequiredService<IDynamicFeatureDefinitionStore>();
        const string host2Feature = "Feature2";
        const string host2FeatureValue = "Value2";

        // given: host2 saved its local features to dynamic store
        await dynamicStore2.SaveAsync(AbortToken);

        // when: get dynamic features from host1
        var host1Features = await featureManager1.GetAllAsync(
            FeatureValueProviderNames.DefaultValue,
            cancellationToken: AbortToken
        );

        // then: dynamic features should be returned
        host1Features.Should().HaveCount(2);
        host1Features.Should().ContainSingle(x => x.Name == host1Feature && x.Value == host1FeatureValue);
        host1Features.Should().ContainSingle(x => x.Name == host2Feature && x.Value == host2FeatureValue);

        // given: host1 saved its local features to dynamic store
        await dynamicStore1.SaveAsync(AbortToken);

        // when: get dynamic features from host1
        var host2Features = await featureManager1.GetAllAsync(
            FeatureValueProviderNames.DefaultValue,
            cancellationToken: AbortToken
        );

        // then: dynamic features should be returned
        host2Features.Should().HaveCount(2);
        host2Features.Should().ContainSingle(x => x.Name == host1Feature && x.Value == host1FeatureValue);
        host2Features.Should().ContainSingle(x => x.Name == host2Feature && x.Value == host2FeatureValue);

        // given
        const string editionId = "AnyEditionId";

        // when: change dynamic feature value in host1
        await featureManager1.GrantToEditionAndCommitAsync(
            Feature.FromRuntimeName<bool>(host2Feature),
            editionId,
            cancellationToken: AbortToken
        );

        // then: dynamic feature value should be available in both hosts
        (
            await featureManager1.GetValueAsync(
                Feature.FromRuntimeName<string?>(host2Feature),
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken: AbortToken
            )
        )
            .Value.Should()
            .Be("true");
        (
            await featureManager2.GetValueAsync(
                Feature.FromRuntimeName<string?>(host2Feature),
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken: AbortToken
            )
        )
            .Value.Should()
            .Be("true");

        // when: change dynamic feature value in host2
        await featureManager2.RevokeFromEditionAndCommitAsync(
            Feature.FromRuntimeName<bool>(host2Feature),
            editionId,
            cancellationToken: AbortToken
        );

        // then: dynamic feature value should be changed
        (
            await featureManager1.GetValueAsync(
                Feature.FromRuntimeName<string?>(host2Feature),
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken: AbortToken
            )
        )
            .Value.Should()
            .Be("false");
        (
            await featureManager2.GetValueAsync(
                Feature.FromRuntimeName<string?>(host2Feature),
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken: AbortToken
            )
        )
            .Value.Should()
            .Be("false");
    }

    private HostApplicationBuilder _CreateDynamicEnabledHostBuilder<T>()
        where T : class, IFeatureDefinitionProvider
    {
        var builder = CreateHostBuilder();

        builder.Services.AddFeatureDefinitionProvider<T>();
        builder.Services.Configure<FeatureManagementOptions>(options => options.IsDynamicFeatureStoreEnabled = true);

        return builder;
    }

    private static List<FeatureValue> _GetDefaultFeatureValues()
    {
        var defaultProvider = new FeatureValueProvider(DefaultValueFeatureValueProvider.ProviderName, null);

        var defaultFeatureValues = _GroupDefinitions
            .SelectMany(x => x.Features)
            .Select(x => new FeatureValue(x.Name, x.DefaultValue, defaultProvider))
            .ToList();

        return defaultFeatureValues;
    }

    [UsedImplicitly]
    private sealed class Host1FeaturesDefinitionProvider : IFeatureDefinitionProvider
    {
        public void Define(IFeatureDefinitionContext context)
        {
            context.AddGroup("Group1").AddChild(Feature.FromRuntimeName<string?>("Feature1"), "Value1");
        }
    }

    [UsedImplicitly]
    private sealed class Host2FeaturesDefinitionProvider : IFeatureDefinitionProvider
    {
        public void Define(IFeatureDefinitionContext context)
        {
            context.AddGroup("Group2").AddChild(Feature.FromRuntimeName<string?>("Feature2"), "Value2");
        }
    }

    [Fact]
    public async Task should_read_a_versioned_group_and_refuse_a_save_from_a_stale_version()
    {
        // given two admins read the same edition group, which stores nothing yet
        await Fixture.ResetAsync();
        using var host = CreateHost(b => b.Services.AddFeatureDefinitionProvider<TwoFeaturesDefinitionProvider>());
        await using var scope = host.Services.CreateAsyncScope();
        var featureManager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();
        var errorsDescriptor = scope.ServiceProvider.GetRequiredService<IFeatureErrorsDescriptor>();
        const string editionId = "AnyEditionId";
        Feature[] features = [Feature.FromRuntimeName<bool>("Feature1"), Feature.FromRuntimeName<bool>("Feature2")];
        var read = await featureManager.GetVersionedAsync(
            features,
            EditionFeatureValueProvider.ProviderName,
            editionId,
            cancellationToken: AbortToken
        );

        // when the first saves, then the second saves from the same version
        await featureManager.SetVersionedAndCommitAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Feature1"] = "true", ["Feature2"] = null },
            EditionFeatureValueProvider.ProviderName,
            editionId,
            read.Version,
            cancellationToken: AbortToken
        );
        var act = () =>
            featureManager.SetVersionedAndCommitAsync(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Feature1"] = null, ["Feature2"] = "true" },
                EditionFeatureValueProvider.ProviderName,
                editionId,
                read.Version,
                cancellationToken: AbortToken
            );

        // then the read showed only what the edition stores (nothing yet), and only the first save landed
        read.Values.Should()
            .BeEquivalentTo([new FeatureValue("Feature1", Value: null), new FeatureValue("Feature2", Value: null)]);
        var exception = (await act.Should().ThrowExactlyAsync<VersionMismatchException>()).Which;
        exception
            .Error.Should()
            .Be(Error.Conflict(errorsDescriptor.VersionMismatch(EditionFeatureValueProvider.ProviderName)));
        var current = await featureManager.GetVersionedAsync(
            features,
            EditionFeatureValueProvider.ProviderName,
            editionId,
            cancellationToken: AbortToken
        );
        current
            .Values.Should()
            .BeEquivalentTo([
                new FeatureValue(
                    "Feature1",
                    "true",
                    new FeatureValueProvider(EditionFeatureValueProvider.ProviderName, editionId)
                ),
                new FeatureValue("Feature2", Value: null),
            ]);
        current.Version.Should().NotBe(read.Version);
    }

    [UsedImplicitly]
    private sealed class Feature1FeaturesDefinitionProvider : IFeatureDefinitionProvider
    {
        public void Define(IFeatureDefinitionContext context)
        {
            context.AddGroup("Group1").AddChild(Feature.FromRuntimeName<string?>("Feature1"), "false");
        }
    }

    [UsedImplicitly]
    private sealed class TwoFeaturesDefinitionProvider : IFeatureDefinitionProvider
    {
        public void Define(IFeatureDefinitionContext context)
        {
            var group = context.AddGroup("Group1");
            group.AddChild(Feature.FromRuntimeName<string?>("Feature1"), "false");
            group.AddChild(Feature.FromRuntimeName<string?>("Feature2"), "false");
        }
    }

    [UsedImplicitly]
    private sealed class FeaturesDefinitionProvider : IFeatureDefinitionProvider
    {
        public void Define(IFeatureDefinitionContext context)
        {
            foreach (var item in _GroupDefinitions)
            {
                context.AddGroup(item);
            }
        }
    }
}
