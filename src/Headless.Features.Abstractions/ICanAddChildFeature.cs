// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Features;

/// <summary>Implemented by types that can own child <see cref="FeatureDefinition"/> entries (groups and features).</summary>
public interface ICanAddChildFeature
{
    /// <summary>Creates and registers a child feature definition.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="feature">The key, which gives the definition its name.</param>
    /// <param name="defaultValue">
    /// The value a read returns when no provider holds one. Only a nullable <typeparamref name="T"/> can have none.
    /// </param>
    /// <param name="options">The optional metadata.</param>
    /// <returns>The newly created child <see cref="FeatureDefinition"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="feature"/> is <see langword="null"/>.</exception>
    FeatureDefinition AddChild<T>(Feature<T> feature, T defaultValue, FeatureDefinitionCreateOptions? options = null);
}
