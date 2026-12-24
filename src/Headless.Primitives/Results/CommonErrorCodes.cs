// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

[assembly: ResourceCatalog(typeof(CommonErrorCodesCatalog))]

namespace Headless.Primitives;

/// <summary>Stable general error codes emitted by the built-in <see cref="Error"/> types.</summary>
/// <remarks>
/// Each failure status has its own default code, so a client can tell an unauthorized, a forbidden, and a conflict
/// error apart by <c>code</c> alone: <see cref="Unauthorized"/> (401), <see cref="Forbidden"/> (403), and
/// <see cref="Conflict"/> (409).
/// </remarks>
[PublicAPI]
public static class CommonErrorCodes
{
    /// <summary>
    /// The request lacks valid authentication credentials: the default code of an unauthorized (401) error created
    /// from a message alone.
    /// </summary>
    public const string Unauthorized = "g:unauthorized";

    /// <summary>
    /// Caller is authenticated but is not permitted to perform the operation: the default code of a forbidden (403)
    /// error created from a message alone.
    /// </summary>
    public const string Forbidden = "g:forbidden";

    /// <summary>The operation conflicts with the current state of the resource or a business rule: the default code of a
    /// conflict (409) error created from a message alone.
    /// </summary>
    public const string Conflict = "g:conflict";

    /// <summary>
    /// A precondition the request sent evaluated to false, such as a stale <c>If-Match</c> tag or
    /// <c>If-None-Match: *</c> on an existing resource. Maps to 412.
    /// </summary>
    public const string PreconditionFailed = "g:precondition_failed";

    /// <summary>A field value failed validation without a more specific descriptor code.</summary>
    public const string ValidationFailed = "g:validation_failed";

    /// <summary>The caller exceeded an HTTP rate or attempt limit. Maps to 429.</summary>
    public const string RateLimitExceeded = "g:rate_limit_exceeded";

    /// <summary>A dependency the request needs is temporarily unavailable. Maps to 503.</summary>
    public const string ServiceUnavailable = "g:service_unavailable";
}

internal sealed class CommonErrorCodesCatalog : IResourceCatalog
{
    private const string _Package = "Headless.Primitives";
    private const string _TypeName = "Headless.Primitives.CommonErrorCodes";
    private const string _Group = nameof(CommonErrorCodes);

    public IReadOnlyList<ResourceCatalogEntry> Entries { get; } =
    [
        new(
            CommonErrorCodes.Unauthorized,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(CommonErrorCodes.Unauthorized),
            _Group
        ),
        new(
            CommonErrorCodes.Forbidden,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(CommonErrorCodes.Forbidden),
            _Group
        ),
        new(
            CommonErrorCodes.Conflict,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(CommonErrorCodes.Conflict),
            _Group
        ),
        new(
            CommonErrorCodes.PreconditionFailed,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(CommonErrorCodes.PreconditionFailed),
            _Group
        ),
        new(
            CommonErrorCodes.ValidationFailed,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(CommonErrorCodes.ValidationFailed),
            _Group
        ),
        new(
            CommonErrorCodes.RateLimitExceeded,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(CommonErrorCodes.RateLimitExceeded),
            _Group
        ),
        new(
            CommonErrorCodes.ServiceUnavailable,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(CommonErrorCodes.ServiceUnavailable),
            _Group
        ),
    ];
}
