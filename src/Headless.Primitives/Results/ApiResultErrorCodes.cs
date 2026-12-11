// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>Stable general error codes emitted by the built-in <see cref="ApiResultError"/> types.</summary>
/// <remarks>
/// Each failure status has its own default code, so a client can tell an unauthorized, a forbidden, and a conflict
/// error apart by <c>code</c> alone: <see cref="Unauthorized"/> (401), <see cref="Forbidden"/> (403), and
/// <see cref="Conflict"/> (409).
/// </remarks>
[PublicAPI]
public static class ApiResultErrorCodes
{
    /// <summary>
    /// An unclassified expected error in the framework's general descriptor namespace. No framework path emits it: an
    /// unauthorized, forbidden, or conflict error created from a message alone uses <see cref="Unauthorized"/>,
    /// <see cref="Forbidden"/>, or <see cref="Conflict"/>. It reaches a response only when application code passes it
    /// explicitly to one of those errors.
    /// </summary>
    [ErrorCodeStatus(401, 403, 409)]
    public const string Default = "g:error";

    /// <summary>
    /// The request lacks valid authentication credentials: the default code of an unauthorized (401) error created
    /// from a message alone.
    /// </summary>
    [ErrorCodeStatus(401)]
    public const string Unauthorized = "g:unauthorized";

    /// <summary>
    /// Caller is authenticated but is not permitted to perform the operation: the default code of a forbidden (403)
    /// error created from a message alone.
    /// </summary>
    [ErrorCodeStatus(403)]
    public const string Forbidden = "g:forbidden";

    /// <summary>
    /// The operation conflicts with the current state of the resource or a business rule: the default code of a
    /// conflict (409) error created from a message alone.
    /// </summary>
    [ErrorCodeStatus(409)]
    public const string Conflict = "g:conflict";

    /// <summary>A field value failed validation without a more specific descriptor code.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string ValidationFailed = "g:validation_failed";
}
