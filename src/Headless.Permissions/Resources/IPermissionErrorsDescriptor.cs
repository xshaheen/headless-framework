// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Permissions.Resources;

/// <summary>
/// Produces localized <see cref="ConflictError"/> instances for permission-related conflict errors.
/// Replace the default implementation via DI to customize error codes or messages.
/// </summary>
public interface IPermissionErrorsDescriptor
{
    ConflictError SomePermissionsAreNotDefined(IReadOnlyCollection<string> permissionNames);

    ConflictError SomePermissionsAreDisabled(IReadOnlyCollection<string> permissionNames);

    ConflictError ProviderNotDefinedForSomePermissions(
        IReadOnlyCollection<string> permissionNames,
        string providerName
    );

    ConflictError PermissionIsNotDefined(string permissionName);

    ConflictError PermissionDisabled(string permissionName);

    ConflictError PermissionsProviderNotFound(string providerName);

    ConflictError PermissionProviderNotDefined(string permissionName, string providerName);

    /// <summary>
    /// Returns the error for a versioned write whose grants changed after the caller read their version.
    /// </summary>
    /// <param name="providerName">The grant provider name the write targeted.</param>
    /// <returns>An error with the code <c>g:permission_version_mismatch</c>.</returns>
    /// <remarks>A default member, so an existing implementation keeps compiling and returns the built-in message.</remarks>
    ConflictError VersionMismatch(string providerName) =>
        DefaultPermissionErrorsDescriptor.CreateVersionMismatch(providerName);
}

internal sealed class DefaultPermissionErrorsDescriptor : IPermissionErrorsDescriptor
{
    public ConflictError SomePermissionsAreNotDefined(IReadOnlyCollection<string> permissionNames) =>
        PermissionErrors.PermissionSomeNotDefined().WithParam("permissionNames", permissionNames);

    public ConflictError SomePermissionsAreDisabled(IReadOnlyCollection<string> permissionNames) =>
        PermissionErrors.PermissionSomeDisabled().WithParam("permissionNames", permissionNames);

    public ConflictError ProviderNotDefinedForSomePermissions(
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

    public ConflictError PermissionIsNotDefined(string permissionName) =>
        PermissionErrors.PermissionNotDefined(permissionName, formatCulture: CultureInfo.InvariantCulture);

    public ConflictError PermissionDisabled(string permissionName) =>
        PermissionErrors.PermissionDisabled(permissionName, formatCulture: CultureInfo.InvariantCulture);

    public ConflictError PermissionsProviderNotFound(string providerName) =>
        PermissionErrors.PermissionProviderNotFound(providerName, formatCulture: CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public ConflictError VersionMismatch(string providerName) => CreateVersionMismatch(providerName);

    internal static ConflictError CreateVersionMismatch(string providerName) =>
        PermissionErrors.PermissionVersionMismatch().WithParam("providerName", providerName);

    public ConflictError PermissionProviderNotDefined(string permissionName, string providerName) =>
        PermissionErrors.PermissionProviderNotAllowed(
            permissionName,
            providerName,
            formatCulture: CultureInfo.InvariantCulture
        );
}
