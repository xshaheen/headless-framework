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

    /// <summary>The operation conflicts with the current state of the resource or a business rule: the default code of a
    /// conflict (409) error created from a message alone.
    /// </summary>
    [ErrorCodeStatus(409)]
    public const string Conflict = "g:conflict";

    /// <summary>
    /// A precondition the request sent evaluated to false, such as a stale <c>If-Match</c> tag or
    /// <c>If-None-Match: *</c> on an existing resource. Maps to 412.
    /// </summary>
    [ErrorCodeStatus(412)]
    public const string PreconditionFailed = "g:precondition_failed";

    /// <summary>A field value failed validation without a more specific descriptor code.</summary>
    [ErrorCodeStatus(422, IsFieldError = true)]
    public const string ValidationFailed = "g:validation_failed";

    /// <summary>The caller exceeded an HTTP rate or attempt limit. Maps to 429.</summary>
    [ErrorCodeStatus(429)]
    public const string RateLimitExceeded = "g:rate_limit_exceeded";

    /// <summary>A dependency the request needs is temporarily unavailable. Maps to 503.</summary>
    [ErrorCodeStatus(503)]
    public const string ServiceUnavailable = "g:service_unavailable";
}
