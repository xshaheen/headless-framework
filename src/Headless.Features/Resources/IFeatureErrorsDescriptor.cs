// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Features.Resources;

/// <summary>Builds localized <see cref="ErrorDescriptor"/> instances for feature-management domain errors.</summary>
public interface IFeatureErrorsDescriptor
{
    /// <summary>Returns an error descriptor indicating that the feature named <paramref name="featureName"/> is not defined.</summary>
    /// <param name="featureName">The name of the undefined feature.</param>
    /// <returns>An <see cref="ErrorDescriptor"/> describing the error.</returns>
    ErrorDescriptor FeatureIsNotDefined(string featureName);

    /// <summary>Returns an error descriptor indicating that no value provider named <paramref name="providerName"/> is registered.</summary>
    /// <param name="providerName">The name of the missing provider.</param>
    /// <returns>An <see cref="ErrorDescriptor"/> describing the error.</returns>
    ErrorDescriptor ProviderNotFound(string providerName);

    /// <summary>Returns an error descriptor indicating that the provider identified by <paramref name="providerKey"/> is read-only and cannot be modified.</summary>
    /// <param name="providerKey">The key identifying the read-only provider.</param>
    /// <returns>An <see cref="ErrorDescriptor"/> describing the error.</returns>
    ErrorDescriptor ProviderIsReadonly(string providerKey);

    /// <summary>
    /// Returns an error descriptor indicating that a write named a provider that the feature's
    /// <c>Providers</c> list does not include.
    /// </summary>
    /// <param name="featureName">The name of the feature.</param>
    /// <param name="providerName">The name of the provider the feature does not allow.</param>
    /// <returns>An <see cref="ErrorDescriptor"/> describing the error.</returns>
    /// <remarks>A default member, so an existing implementation keeps compiling and returns the built-in message.</remarks>
    ErrorDescriptor ProviderNotAllowed(string featureName, string providerName) =>
        DefaultFeatureErrorsDescriptor.CreateProviderNotAllowed(featureName, providerName);

    /// <summary>
    /// Returns the error for a versioned write whose features changed after the caller read their version.
    /// </summary>
    /// <param name="providerName">The provider name of the scope the write targeted.</param>
    /// <returns>An error with the code <c>g:feature_version_mismatch</c>.</returns>
    /// <remarks>A default member, so an existing implementation keeps compiling and returns the built-in message.</remarks>
    ErrorDescriptor VersionMismatch(string providerName) =>
        DefaultFeatureErrorsDescriptor.CreateVersionMismatch(providerName);
}

/// <summary>Default implementation of <see cref="IFeatureErrorsDescriptor"/> that produces invariant-culture error messages.</summary>
public sealed class DefaultFeatureErrorsDescriptor : IFeatureErrorsDescriptor
{
    /// <inheritdoc/>
    public ErrorDescriptor FeatureIsNotDefined(string featureName)
    {
        var description = FeatureErrorMessagesText.NotDefined(featureName, formatCulture: CultureInfo.InvariantCulture);
        var error = new ErrorDescriptor(FeatureErrorCodes.NotDefined, description).WithParam(
            "featureName",
            featureName
        );

        return error;
    }

    /// <inheritdoc/>
    public ErrorDescriptor ProviderNotFound(string providerName)
    {
        var description = FeatureErrorMessagesText.ProviderNotFound(
            providerName,
            formatCulture: CultureInfo.InvariantCulture
        );

        var error = new ErrorDescriptor(FeatureErrorCodes.ProviderNotFound, description).WithParam(
            "providerName",
            providerName
        );

        return error;
    }

    /// <inheritdoc/>
    public ErrorDescriptor ProviderIsReadonly(string providerKey)
    {
        var description = FeatureErrorMessagesText.ProviderReadonly(
            providerKey,
            formatCulture: CultureInfo.InvariantCulture
        );

        var error = new ErrorDescriptor(FeatureErrorCodes.ProviderReadOnly, description).WithParam(
            "providerKey",
            providerKey
        );

        return error;
    }

    /// <inheritdoc/>
    public ErrorDescriptor ProviderNotAllowed(string featureName, string providerName) =>
        CreateProviderNotAllowed(featureName, providerName);

    /// <inheritdoc/>
    public ErrorDescriptor VersionMismatch(string providerName) => CreateVersionMismatch(providerName);

    internal static ErrorDescriptor CreateVersionMismatch(string providerName)
    {
        return new ErrorDescriptor(
            FeatureErrorCodes.VersionMismatch,
            FeatureErrorMessagesText.VersionMismatch()
        ).WithParam("providerName", providerName);
    }

    internal static ErrorDescriptor CreateProviderNotAllowed(string featureName, string providerName)
    {
        var description = FeatureErrorMessagesText.ProviderNotAllowed(
            featureName,
            providerName,
            formatCulture: CultureInfo.InvariantCulture
        );

        return new ErrorDescriptor(FeatureErrorCodes.ProviderNotAllowed, description)
            .WithParam("featureName", featureName)
            .WithParam("providerName", providerName);
    }
}
