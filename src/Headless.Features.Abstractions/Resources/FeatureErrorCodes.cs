// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Features.Resources;

/// <summary>
/// Compile-time constants for the <c>errors[].code</c> values the Features module writes to its
/// <c>ProblemDetails</c> responses. Branch on these constants, never on the description, which is localized.
/// </summary>
[PublicAPI]
public static class FeatureErrorCodes
{
    /// <summary>The feature the operation needs is disabled or unavailable for the caller. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string CurrentlyNotAvailable = "g:feature_currently_not_available";

    /// <summary>
    /// A versioned write found the provider's feature values changed after the caller read their version. Read them
    /// again and retry. Maps to 409.
    /// </summary>
    [ErrorCodeStatus(409)]
    public const string VersionMismatch = "g:feature_version_mismatch";

    /// <summary>The requested feature name is not registered in any feature definition provider. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string NotDefined = "g:feature_not_defined";

    /// <summary>No feature value provider with the requested name is registered. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string ProviderNotFound = "g:feature_provider_not_found";

    /// <summary>The targeted feature value provider is read-only and cannot be modified. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string ProviderReadOnly = "g:feature_provider_readonly";

    /// <summary>The feature's definition does not allow writes through the targeted provider. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string ProviderNotAllowed = "g:feature_provider_not_allowed";
}
