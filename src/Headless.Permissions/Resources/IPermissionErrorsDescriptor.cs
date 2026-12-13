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

public sealed class DefaultPermissionErrorsDescriptor : IPermissionErrorsDescriptor
{
    public ErrorDescriptor SomePermissionsAreNotDefined(IReadOnlyCollection<string> permissionNames)
    {
        var error = new ErrorDescriptor(
            PermissionErrorCodes.SomeNotDefined,
            PermissionMessagesText.SomeUndefined()
        ).WithParam("permissionNames", permissionNames);

        return error;
    }

    public ErrorDescriptor SomePermissionsAreDisabled(IReadOnlyCollection<string> permissionNames)
    {
        var error = new ErrorDescriptor(
            PermissionErrorCodes.SomeDisabled,
            PermissionMessagesText.SomeDisabled()
        ).WithParam("permissionNames", permissionNames);

        return error;
    }

    public ErrorDescriptor ProviderNotDefinedForSomePermissions(
        IReadOnlyCollection<string> permissionNames,
        string providerName
    )
    {
        var description = PermissionMessagesText.ProviderNotDefinedForSome(
            providerName,
            formatCulture: CultureInfo.InvariantCulture
        );

        var error = new ErrorDescriptor(PermissionErrorCodes.ProviderNotAllowedForSome, description)
            .WithParam("permissionNames", permissionNames)
            .WithParam("providerName", providerName);

        return error;
    }

    public ErrorDescriptor PermissionIsNotDefined(string permissionName)
    {
        var description = PermissionMessagesText.Undefined(permissionName, formatCulture: CultureInfo.InvariantCulture);

        var error = new ErrorDescriptor(PermissionErrorCodes.NotDefined, description).WithParam(
            "permissionName",
            permissionName
        );

        return error;
    }

    public ErrorDescriptor PermissionDisabled(string permissionName)
    {
        var description = PermissionMessagesText.Disabled(permissionName, formatCulture: CultureInfo.InvariantCulture);

        var error = new ErrorDescriptor(PermissionErrorCodes.Disabled, description).WithParam(
            "permissionName",
            permissionName
        );

        return error;
    }

    public ErrorDescriptor PermissionsProviderNotFound(string providerName)
    {
        var description = PermissionMessagesText.ProviderNotFound(
            providerName,
            formatCulture: CultureInfo.InvariantCulture
        );

        var error = new ErrorDescriptor(PermissionErrorCodes.ProviderNotFound, description).WithParam(
            "providerName",
            providerName
        );

        return error;
    }

    /// <inheritdoc/>
    public ErrorDescriptor VersionMismatch(string providerName) => CreateVersionMismatch(providerName);

    internal static ErrorDescriptor CreateVersionMismatch(string providerName)
    {
        return new ErrorDescriptor(
            PermissionErrorCodes.VersionMismatch,
            PermissionMessagesText.VersionMismatch()
        ).WithParam("providerName", providerName);
    }

    public ErrorDescriptor PermissionProviderNotDefined(string permissionName, string providerName)
    {
        var description = PermissionMessagesText.ProviderNotDefined(
            permissionName,
            providerName,
            formatCulture: CultureInfo.InvariantCulture
        );

        var error = new ErrorDescriptor(PermissionErrorCodes.ProviderNotAllowed, description)
            .WithParam("permissionName", permissionName)
            .WithParam("providerName", providerName);

        return error;
    }
}
