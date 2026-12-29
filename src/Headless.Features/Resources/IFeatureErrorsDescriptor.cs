// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Features.Resources;

/// <summary>Builds localized <see cref="ConflictError"/> instances for feature-management domain errors.</summary>
public interface IFeatureErrorsDescriptor
{
    /// <summary>Returns the error indicating that the feature named <paramref name="featureName"/> is not defined.</summary>
    /// <param name="featureName">The name of the undefined feature.</param>
    /// <returns>The error, which answers HTTP 409.</returns>
    ConflictError FeatureIsNotDefined(string featureName);

    /// <summary>Returns the error indicating that no value provider named <paramref name="providerName"/> is registered.</summary>
    /// <param name="providerName">The name of the missing provider.</param>
    /// <returns>The error, which answers HTTP 409.</returns>
    ConflictError ProviderNotFound(string providerName);

    /// <summary>Returns the error indicating that the provider identified by <paramref name="providerKey"/> is read-only and cannot be modified.</summary>
    /// <param name="providerKey">The key identifying the read-only provider.</param>
    /// <returns>The error, which answers HTTP 409.</returns>
    ConflictError ProviderIsReadonly(string providerKey);

    /// <summary>
    /// Returns the error indicating that a write named a provider that the feature's
    /// <c>Providers</c> list does not include.
    /// </summary>
    /// <param name="featureName">The name of the feature.</param>
    /// <param name="providerName">The name of the provider the feature does not allow.</param>
    /// <returns>The error, which answers HTTP 409.</returns>
    /// <remarks>A default member, so an existing implementation keeps compiling and returns the built-in message.</remarks>
    ConflictError ProviderNotAllowed(string featureName, string providerName) =>
        DefaultFeatureErrorsDescriptor.CreateProviderNotAllowed(featureName, providerName);

    /// <summary>
    /// Returns the error for a versioned write whose features changed after the caller read their version.
    /// </summary>
    /// <param name="providerName">The provider name of the scope the write targeted.</param>
    /// <returns>An error with the code <c>g:feature_version_mismatch</c>.</returns>
    /// <remarks>A default member, so an existing implementation keeps compiling and returns the built-in message.</remarks>
    ConflictError VersionMismatch(string providerName) =>
        DefaultFeatureErrorsDescriptor.CreateVersionMismatch(providerName);
}

/// <summary>Default implementation of <see cref="IFeatureErrorsDescriptor"/> that produces invariant-culture error messages.</summary>
internal sealed class DefaultFeatureErrorsDescriptor : IFeatureErrorsDescriptor
{
    /// <inheritdoc/>
    public ConflictError FeatureIsNotDefined(string featureName) =>
        FeatureErrors.FeatureNotDefined(featureName, formatCulture: CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public ConflictError ProviderNotFound(string providerName) =>
        FeatureErrors.FeatureProviderNotFound(providerName, formatCulture: CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public ConflictError ProviderIsReadonly(string providerKey) =>
        FeatureErrors.FeatureProviderReadonly(providerKey, formatCulture: CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public ConflictError ProviderNotAllowed(string featureName, string providerName) =>
        CreateProviderNotAllowed(featureName, providerName);

    /// <inheritdoc/>
    public ConflictError VersionMismatch(string providerName) => CreateVersionMismatch(providerName);

    internal static ConflictError CreateVersionMismatch(string providerName) =>
        FeatureErrors.FeatureVersionMismatch().WithParam("providerName", providerName);

    internal static ConflictError CreateProviderNotAllowed(string featureName, string providerName) =>
        FeatureErrors.FeatureProviderNotAllowed(featureName, providerName, formatCulture: CultureInfo.InvariantCulture);
}
