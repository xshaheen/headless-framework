// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Api.Resources;

/// <summary>
/// Compile-time constants for general cross-cutting <c>errors[].code</c> values emitted in
/// framework <c>ProblemDetails</c> responses. All codes follow the framework-standard
/// <c>g:snake_case</c> shape (the <c>g:</c> prefix marks the shared "general" descriptor space).
/// Clients should branch on these constants rather than inspect the human-readable description,
/// which is localized.
/// </summary>
[PublicAPI]
public static class GeneralErrorCodes
{
    /// <summary>Caller is authenticated but not permitted to perform the operation. Maps to 403.</summary>
    public const string Forbidden = ApiResultErrorCodes.Forbidden;

    /// <summary>
    /// The endpoint was configured with a request type that does not match the argument supplied to
    /// the validation filter. Maps to 400.
    /// </summary>
    public const string InvalidRequestType = "g:invalid_request_type";

    /// <summary>
    /// A route, query, header, or form value could not be converted to its parameter's type, such as an unknown enum
    /// name or text where a number belongs. The error's <c>parameter</c> names it. Maps to 400.
    /// </summary>
    public const string InvalidParameterValue = "g:invalid_parameter_value";

    /// <summary>An optimistic-concurrency conflict prevented the operation from completing. Maps to 409.</summary>
    public const string ConcurrencyFailure = "g:concurrency_failure";

    /// <summary>
    /// The write would duplicate a value that a database unique constraint or index requires to be unique. Maps to
    /// 409.
    /// </summary>
    public const string UniqueViolation = "g:unique_violation";

    /// <summary>A required <c>If-Match</c> precondition was omitted. Maps to 428.</summary>
    public const string IfMatchRequired = "g:if_match_required";

    /// <summary>The supplied <c>If-Match</c> precondition was invalid. Maps to 400.</summary>
    public const string IfMatchInvalid = "g:if_match_invalid";

    /// <summary>
    /// The supplied <c>If-None-Match</c> precondition was not the single value <c>*</c>, or came beside <c>If-Match</c>,
    /// on an endpoint that accepts create-only writes. Maps to 400.
    /// </summary>
    public const string IfNoneMatchInvalid = "g:if_none_match_invalid";

    /// <summary>
    /// An endpoint that accepts only same-origin requests received one from another origin, a sibling subdomain
    /// included, or a write that does not say where it came from. Maps to 403.
    /// </summary>
    public const string CrossOriginRequestRefused = "g:cross_origin_request_refused";

    /// <summary>The request was already processed or is a duplicate of an in-flight request. Maps to 409.</summary>
    public const string DuplicatedRequest = "g:duplicated_request";

    /// <summary>
    /// Another operation still held a lock on the resource when the wait for it ran out, so the operation did not
    /// run. Retrying once that operation finishes can succeed. Maps to 503.
    /// </summary>
    public const string ResourceBusy = "g:resource_busy";

    /// <summary>An unclassified server-side error occurred. Maps to 500.</summary>
    public const string UnknownError = "g:unknown_error";

    /// <summary>A deprecated endpoint was called. Maps to 400.</summary>
    public const string ObsoleteApi = "g:obsolete_api";

    /// <summary>The caller is unauthenticated or otherwise not authorized. Maps to 401/403.</summary>
    public const string NotAuthorized = "g:not_authorized";

    /// <summary>The caller exceeded an HTTP rate limit. Maps to 429.</summary>
    public const string RateLimitExceeded = "g:rate_limit_exceeded";

    /// <summary>The requested feature is temporarily unavailable. Maps to 409.</summary>
    public const string FeatureCurrentlyNotAvailable = "g:feature_currently_not_available";

    /// <summary>The referenced user does not exist. Maps to 404/409.</summary>
    public const string UserNotFound = "g:user_not_found";

    /// <summary>The supplied reCAPTCHA token is missing or failed verification. Maps to 409.</summary>
    public const string InvalidRecaptcha = "g:invalid_recaptcha";

    /// <summary>The operation required an ambient tenant context and none was set. Maps to 403.</summary>
    public const string TenantRequired = "g:tenant_required";

    /// <summary>A tenant-owned write targeted a tenant other than the current tenant context. Maps to 409.</summary>
    public const string CrossTenantWrite = "g:cross_tenant_write";

    /// <summary>An operation named a tenant other than the current tenant context. Maps to 403.</summary>
    public const string TenantMismatch = "g:tenant_mismatch";
}
