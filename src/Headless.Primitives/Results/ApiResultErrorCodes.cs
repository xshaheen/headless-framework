// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>Stable general error codes emitted by the built-in <see cref="ApiResultError"/> types.</summary>
[PublicAPI]
public static class ApiResultErrorCodes
{
    /// <summary>
    /// An unclassified expected error in the framework's general descriptor namespace: the default code of an
    /// unauthorized (401), forbidden (403), or conflict (409) error created from a message alone.
    /// </summary>
    [ErrorCodeStatus(401, 403, 409)]
    public const string Default = "g:error";

    /// <summary>Caller is authenticated but is not permitted to perform the operation.</summary>
    [ErrorCodeStatus(403)]
    public const string Forbidden = "g:forbidden";

    /// <summary>A field value failed validation without a more specific descriptor code.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string ValidationFailed = "g:validation_failed";
}
