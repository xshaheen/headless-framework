// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Features;

/// <summary>Contributes feature definitions to the feature system during startup.</summary>
/// <remarks>
/// Implement this interface to declare the features your project provides. The module generated for it registers the class.
/// The framework collects all registered providers and merges their definitions via <see cref="IFeatureDefinitionManager"/>.
/// </remarks>
public interface IFeatureDefinitionProvider
{
    /// <summary>Populates <paramref name="context"/> with feature groups and feature definitions for this provider.</summary>
    /// <param name="context">The mutable context used to add or modify feature groups and features.</param>
    void Define(IFeatureDefinitionContext context);
}
