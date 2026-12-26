// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

[assembly: ResourceCatalog(typeof(CommonErrorCodesCatalog))]

namespace Headless.Primitives;

/// <summary>Stable general error codes emitted by the built-in <see cref="Error"/> types.</summary>
/// <remarks>
/// Each failure status has its own default code, so a client can tell an unauthenticated, a forbidden, and a conflict
/// error apart by <c>code</c> alone: <see cref="Unauthenticated"/> (401), <see cref="Forbidden"/> (403), and
/// <see cref="Conflict"/> (409). A problem response of a status listed here carries that code when the failure names no
/// other.
/// </remarks>
[PublicAPI]
public static class CommonErrorCodes
{
    /// <summary>
    /// The request itself could not be read, such as a missing or malformed body: the default code of an invalid request
    /// (400) error.
    /// </summary>
    public const string InvalidRequest = "g:invalid_request";

    /// <summary>
    /// The request lacks valid authentication credentials: the default code of an unauthenticated (401) error created
    /// from a message alone.
    /// </summary>
    public const string Unauthenticated = "g:unauthenticated";

    /// <summary>
    /// Caller is authenticated but is not permitted to perform the operation: the default code of a forbidden (403)
    /// error created from a message alone.
    /// </summary>
    public const string Forbidden = "g:forbidden";

    /// <summary>What the request asked for does not exist: the code of a 404 response whose error names no other.</summary>
    public const string NotFound = "g:not_found";

    /// <summary>The operation conflicts with the current state of the resource or a business rule: the default code of a
    /// conflict (409) error created from a message alone.
    /// </summary>
    public const string Conflict = "g:conflict";

    /// <summary>
    /// A precondition the request sent evaluated to false, such as a stale <c>If-Match</c> tag or
    /// <c>If-None-Match: *</c> on an existing resource. Maps to 412.
    /// </summary>
    public const string PreconditionFailed = "g:precondition_failed";

    /// <summary>A field value failed validation without a more specific code.</summary>
    public const string ValidationFailed = "g:validation_failed";

    /// <summary>The caller exceeded an HTTP rate or attempt limit. Maps to 429.</summary>
    public const string RateLimited = "g:rate_limited";

    /// <summary>A dependency the request needs is temporarily unavailable. Maps to 503.</summary>
    public const string Unavailable = "g:unavailable";
}

internal sealed class CommonErrorCodesCatalog : IResourceCatalog
{
    private const string _Package = "Headless.Primitives";
    private const string _TypeName = "Headless.Primitives.CommonErrorCodes";
    private const string _Group = nameof(CommonErrorCodes);

    public IReadOnlyList<ResourceCatalogEntry> Entries { get; } =
    [
        new(
            CommonErrorCodes.InvalidRequest,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(CommonErrorCodes.InvalidRequest),
            _Group
        ),
        new(
            CommonErrorCodes.Unauthenticated,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(CommonErrorCodes.Unauthenticated),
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
            CommonErrorCodes.NotFound,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(CommonErrorCodes.NotFound),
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
            CommonErrorCodes.RateLimited,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(CommonErrorCodes.RateLimited),
            _Group
        ),
        new(
            CommonErrorCodes.Unavailable,
            ResourceCatalogKind.Error,
            _Package,
            _TypeName,
            nameof(CommonErrorCodes.Unavailable),
            _Group
        ),
    ];
}
