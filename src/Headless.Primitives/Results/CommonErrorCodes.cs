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
        _Entry(
            CommonErrorCodes.InvalidRequest,
            nameof(CommonErrorCodes.InvalidRequest),
            ResourceCatalogErrorKind.InvalidRequest
        ),
        _Entry(
            CommonErrorCodes.Unauthenticated,
            nameof(CommonErrorCodes.Unauthenticated),
            ResourceCatalogErrorKind.Unauthenticated
        ),
        _Entry(CommonErrorCodes.Forbidden, nameof(CommonErrorCodes.Forbidden), ResourceCatalogErrorKind.Forbidden),
        _Entry(CommonErrorCodes.NotFound, nameof(CommonErrorCodes.NotFound), ResourceCatalogErrorKind.NotFound),
        _Entry(CommonErrorCodes.Conflict, nameof(CommonErrorCodes.Conflict), ResourceCatalogErrorKind.Conflict),
        _Entry(
            CommonErrorCodes.PreconditionFailed,
            nameof(CommonErrorCodes.PreconditionFailed),
            ResourceCatalogErrorKind.PreconditionFailed
        ),
        _Entry(
            CommonErrorCodes.ValidationFailed,
            nameof(CommonErrorCodes.ValidationFailed),
            ResourceCatalogErrorKind.Validation
        ),
        _Entry(
            CommonErrorCodes.RateLimited,
            nameof(CommonErrorCodes.RateLimited),
            ResourceCatalogErrorKind.RateLimited
        ),
        _Entry(
            CommonErrorCodes.Unavailable,
            nameof(CommonErrorCodes.Unavailable),
            ResourceCatalogErrorKind.Unavailable
        ),
    ];

    // The framework sends these codes without params, so the catalog declares none instead of leaving them unknown.
    private static ResourceCatalogEntry _Entry(string code, string name, ResourceCatalogErrorKind kind)
    {
        return new(code, ResourceCatalogKind.Error, _Package, _TypeName, name, _Group, Params: [], ErrorKind: kind);
    }
}
