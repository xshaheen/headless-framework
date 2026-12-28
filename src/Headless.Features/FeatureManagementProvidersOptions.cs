// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Collections;

namespace Headless.Features;

/// <summary>
/// Registers the ordered value provider types and the deletion tombstone sets used by the feature management pipeline.
/// </summary>
/// <remarks>
/// Consumers do not typically interact with this class directly; use
/// <c>IServiceCollection.AddFeatureValueProvider&lt;T&gt;</c> instead.
/// The <see cref="DeletedFeatures"/> and <see cref="DeletedFeatureGroups"/> sets let the
/// <c>FeatureDefinitions</c> seeder purge dynamic records for features that have been removed from code.
/// </remarks>
public sealed class FeatureManagementProvidersOptions
{
    /// <summary>
    /// Ordered list of <see cref="IFeatureValueReadProvider"/> implementation types consulted when resolving a
    /// feature's effective value for a given subject, lowest priority first.
    /// </summary>
    /// <remarks>
    /// The list starts with the built-in chain (DefaultValue, Edition, Tenant), so a <c>Configure</c> callback sees
    /// it whether it was registered before or after <c>AddHeadlessFeatures</c>.
    /// </remarks>
    public TypeList<IFeatureValueReadProvider> ValueProviders { get; } = _CreateBuiltInChain();

    /// <summary>
    /// Names of features that have been removed from the application and should be deleted from the dynamic store
    /// on the next save.
    /// </summary>
    public HashSet<string> DeletedFeatures { get; } = [];

    /// <summary>
    /// Names of feature groups that have been removed from the application and should be deleted from the dynamic
    /// store (along with all their features) on the next save.
    /// </summary>
    public HashSet<string> DeletedFeatureGroups { get; } = [];

    /// <summary>Relative provider placements registered via <c>AddFeatureValueProviderBelow</c>.</summary>
    internal List<(Type Provider, Type Higher)> RelativePlacements { get; } = [];

    private static TypeList<IFeatureValueReadProvider> _CreateBuiltInChain()
    {
        var providers = new TypeList<IFeatureValueReadProvider>();
        providers.Add<DefaultValueFeatureValueProvider>();
        providers.Add<EditionFeatureValueProvider>();
        providers.Add<TenantFeatureValueProvider>();

        return providers;
    }
}
