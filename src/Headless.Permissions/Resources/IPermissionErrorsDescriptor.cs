// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Permissions.Resources;

/// <summary>
/// Produces localized <see cref="ErrorDescriptor"/> instances for permission-related conflict errors.
/// Replace the default implementation via DI to customize error codes or messages.
/// </summary>
public interface IPermissionErrorsDescriptor
{
    ErrorDescriptor SomePermissionsAreNotDefined(IReadOnlyCollection<string> permissionNames);

    ErrorDescriptor SomePermissionsAreDisabled(IReadOnlyCollection<string> permissionNames);

    ErrorDescriptor ProviderNotDefinedForSomePermissions(
        IReadOnlyCollection<string> permissionNames,
        string providerName
    );

    ErrorDescriptor PermissionIsNotDefined(string permissionName);

    ErrorDescriptor PermissionDisabled(string permissionName);

    ErrorDescriptor PermissionsProviderNotFound(string providerName);

    ErrorDescriptor PermissionProviderNotDefined(string permissionName, string providerName);

    /// <summary>
    /// Returns the error for a versioned write whose grants changed after the caller read their version.
    /// </summary>
    /// <param name="providerName">The grant provider name the write targeted.</param>
    /// <returns>An error with the code <c>g:permission_version_mismatch</c>.</returns>
    /// <remarks>A default member, so an existing implementation keeps compiling and returns the built-in message.</remarks>
    ErrorDescriptor VersionMismatch(string providerName) =>
        DefaultPermissionErrorsDescriptor.CreateVersionMismatch(providerName);
}

internal sealed class DefaultPermissionErrorsDescriptor : IPermissionErrorsDescriptor
{
    public ErrorDescriptor SomePermissionsAreNotDefined(IReadOnlyCollection<string> permissionNames) =>
        PermissionErrors.PermissionSomeNotDefined().WithParam("permissionNames", permissionNames);

    public ErrorDescriptor SomePermissionsAreDisabled(IReadOnlyCollection<string> permissionNames) =>
        PermissionErrors.PermissionSomeDisabled().WithParam("permissionNames", permissionNames);

    public ErrorDescriptor ProviderNotDefinedForSomePermissions(
        IReadOnlyCollection<string> permissionNames,
        string providerName
    )
    {
        // providerName is formatted into the description but not captured by the catalog, so the params keep the
        // permissionNames-then-providerName order callers already read.
        return PermissionErrors
            .PermissionProviderNotAllowedForSome(providerName, formatCulture: CultureInfo.InvariantCulture)
            .WithParam("permissionNames", permissionNames)
            .WithParam("providerName", providerName);
    }

    public ErrorDescriptor PermissionIsNotDefined(string permissionName) =>
        PermissionErrors.PermissionNotDefined(permissionName, formatCulture: CultureInfo.InvariantCulture);

    public ErrorDescriptor PermissionDisabled(string permissionName) =>
        PermissionErrors.PermissionDisabled(permissionName, formatCulture: CultureInfo.InvariantCulture);

    public ErrorDescriptor PermissionsProviderNotFound(string providerName) =>
        PermissionErrors.PermissionProviderNotFound(providerName, formatCulture: CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public ErrorDescriptor VersionMismatch(string providerName) => CreateVersionMismatch(providerName);

    internal static ErrorDescriptor CreateVersionMismatch(string providerName) =>
        PermissionErrors.PermissionVersionMismatch().WithParam("providerName", providerName);

    public ErrorDescriptor PermissionProviderNotDefined(string permissionName, string providerName) =>
        PermissionErrors.PermissionProviderNotAllowed(
            permissionName,
            providerName,
            formatCulture: CultureInfo.InvariantCulture
        );
}
