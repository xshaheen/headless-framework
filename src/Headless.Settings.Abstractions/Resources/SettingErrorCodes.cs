// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Settings.Resources;

/// <summary>
/// Compile-time constants for the <c>errors[].code</c> values the Settings module writes to its
/// <c>ProblemDetails</c> responses. Branch on these constants, never on the description, which is localized.
/// </summary>
[PublicAPI]
public static class SettingErrorCodes
{
    /// <summary>
    /// A versioned write found the provider's setting values changed after the caller read their version. Read them
    /// again and retry. Maps to 409.
    /// </summary>
    [ErrorCodeStatus(409)]
    public const string VersionMismatch = "g:setting_version_mismatch";

    /// <summary>The requested setting name is not registered in any setting definition provider. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string NotDefined = "g:setting_not_defined";

    /// <summary>No setting value provider with the requested name is registered. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string ProviderNotFound = "g:setting_provider_not_found";

    /// <summary>The targeted setting value provider is read-only and cannot be modified. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string ProviderReadOnly = "g:setting_provider_readonly";

    /// <summary>The setting's definition does not allow writes through the targeted provider. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string ProviderNotAllowed = "g:setting_provider_not_allowed";

    /// <summary>A user-scoped setting provider was invoked without an authenticated user in scope. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string UserNotAvailable = "g:setting_user_not_available";

    /// <summary>A tenant-scoped setting provider was invoked without an ambient tenant in scope. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string TenantNotAvailable = "g:setting_tenant_not_available";

    /// <summary>The stored encrypted setting value could not be decrypted. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string DecryptionFailed = "g:setting_decryption_failed";
}
