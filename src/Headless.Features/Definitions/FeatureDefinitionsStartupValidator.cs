// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;

namespace Headless.Features;

/// <summary>
/// Builds the static feature catalog during host startup (and <c>check</c>), so a duplicate feature or group name fails
/// the start instead of every feature check afterwards.
/// </summary>
internal sealed class FeatureDefinitionsStartupValidator(IStaticFeatureDefinitionStore staticStore)
    : IHeadlessStartupValidator
{
    public Task ValidateAsync(CancellationToken cancellationToken) => staticStore.GetFeaturesAsync(cancellationToken);
}
