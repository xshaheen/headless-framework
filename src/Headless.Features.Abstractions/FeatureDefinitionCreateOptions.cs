// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Features;

/// <summary>Specifies the optional metadata of a feature definition.</summary>
[PublicAPI]
public sealed class FeatureDefinitionCreateOptions
{
    /// <summary>Gets the optional display name. When omitted, the feature's name is used.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Gets the optional feature description.</summary>
    public string? Description { get; init; }

    /// <summary>Gets whether clients may see the feature and its value. The default is <see langword="true"/>.</summary>
    public bool IsVisibleToClients { get; init; } = true;

    /// <summary>Gets whether the host may use the feature. The default is <see langword="true"/>.</summary>
    public bool IsAvailableToHost { get; init; } = true;
}
