// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Features;

/// <summary>
/// Builds the static feature catalog during host startup (and <c>check</c>), so a duplicate feature or group name fails
/// the start instead of every feature check afterwards.
/// It also fails the start when a module declares a feature key that no provider defines.
/// </summary>
/// <remarks>
/// With <see cref="FeatureManagementOptions.IsDynamicFeatureStoreEnabled"/> on, another application may define the
/// key, and the start does not read the database to find out. <see cref="FeatureDefinitionsWarmup"/> compares the
/// keys then, once it has loaded the stored definitions.
/// </remarks>
internal sealed class FeatureDefinitionsStartupValidator(
    IStaticFeatureDefinitionStore staticStore,
    IEnumerable<DeclaredKeys<Feature>> declaredKeys,
    IOptions<FeatureManagementOptions> optionsAccessor,
    IServiceScopeFactory scopes
) : IHeadlessStartupValidator
{
    public async Task ValidateAsync(CancellationToken cancellationToken)
    {
        var definitions = await staticStore.GetFeaturesAsync(cancellationToken).ConfigureAwait(false);

        if (optionsAccessor.Value.IsDynamicFeatureStoreEnabled)
        {
            return;
        }

        var problem = declaredKeys.DescribeUndefined<Feature, IFeatureDefinitionProvider>(
            definitions.Select(static definition => definition.Name),
            "feature",
            scopes
        );

        if (problem is not null)
        {
            throw new InvalidOperationException(problem);
        }
    }
}
