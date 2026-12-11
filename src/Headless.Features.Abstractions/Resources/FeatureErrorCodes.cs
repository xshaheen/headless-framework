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
}
