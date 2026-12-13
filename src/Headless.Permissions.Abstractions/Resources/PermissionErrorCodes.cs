// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Permissions.Resources;

/// <summary>
/// Compile-time constants for the <c>errors[].code</c> values the Permissions module writes to its
/// <c>ProblemDetails</c> responses. Branch on these constants, never on the description, which is localized.
/// </summary>
[PublicAPI]
public static class PermissionErrorCodes
{
    /// <summary>
    /// A versioned write found the provider's grants changed after the caller read their version. Read them again and
    /// retry. Maps to 409.
    /// </summary>
    [ErrorCodeStatus(409)]
    public const string VersionMismatch = "g:permission_version_mismatch";

    /// <summary>The requested permission name is not registered in any permission definition provider. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string NotDefined = "g:permission_not_defined";

    /// <summary>One or more permission names in a batch operation are not defined. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string SomeNotDefined = "g:permission_some_not_defined";

    /// <summary>The requested permission is currently disabled. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string Disabled = "g:permission_disabled";

    /// <summary>One or more permissions in a batch operation are disabled. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string SomeDisabled = "g:permission_some_disabled";

    /// <summary>No permission grant provider with the requested name is registered. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string ProviderNotFound = "g:permission_provider_not_found";

    /// <summary>The permission's definition does not allow grants through the targeted provider. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string ProviderNotAllowed = "g:permission_provider_not_allowed";

    /// <summary>One or more permissions in a batch operation do not allow grants through the targeted provider. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string ProviderNotAllowedForSome = "g:permission_provider_not_allowed_for_some";
}
