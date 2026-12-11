// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Settings.Resources;

/// <summary>
/// Compile-time constants for the <c>g:</c> <c>errors[].code</c> values the Settings module writes to its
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
}
