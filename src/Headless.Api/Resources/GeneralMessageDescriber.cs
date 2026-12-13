// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Api.Resources;

/// <summary>
/// Factory methods that create <see cref="ErrorDescriptor"/> instances for general cross-cutting
/// error responses. Codes follow the <c>g:snake_case</c> shape.
/// </summary>
/// <remarks>
/// Every call returns a new descriptor whose description resolves under
/// <see cref="System.Globalization.CultureInfo.CurrentUICulture"/>. Call the factory per response;
/// a descriptor cached in a static keeps the culture of its first caller.
/// </remarks>
[PublicAPI]
public static class GeneralMessageDescriber
{
    /// <summary>Returns a descriptor for an optimistic-concurrency conflict (<c>g:concurrency_failure</c>).</summary>
    public static ErrorDescriptor ConcurrencyFailure()
    {
        return new(code: GeneralErrorCodes.ConcurrencyFailure, description: Messages.g_concurrency_failure);
    }

    /// <summary>Returns a descriptor for a database unique-constraint violation (<c>g:unique_violation</c>).</summary>
    public static ErrorDescriptor UniqueViolation()
    {
        return new(code: GeneralErrorCodes.UniqueViolation, description: Messages.g_unique_violation);
    }

    /// <summary>
    /// Returns a descriptor for a resource another operation still held locked when the wait ran out
    /// (<c>g:resource_busy</c>).
    /// </summary>
    public static ErrorDescriptor ResourceBusy() => new(GeneralErrorCodes.ResourceBusy, Messages.g_resource_busy);

    /// <summary>Returns a descriptor for a missing required <c>If-Match</c> header.</summary>
    public static ErrorDescriptor IfMatchRequired() =>
        new(GeneralErrorCodes.IfMatchRequired, Messages.g_if_match_required);

    /// <summary>Returns a descriptor for an invalid <c>If-Match</c> header.</summary>
    public static ErrorDescriptor IfMatchInvalid() =>
        new(GeneralErrorCodes.IfMatchInvalid, Messages.g_if_match_invalid);

    /// <summary>Returns a descriptor for an <c>If-None-Match</c> header a create-only write cannot accept.</summary>
    public static ErrorDescriptor IfNoneMatchInvalid() =>
        new(GeneralErrorCodes.IfNoneMatchInvalid, Messages.g_if_none_match_invalid);

    /// <summary>Returns a descriptor for a precondition the request sent that evaluated to false (<c>g:precondition_failed</c>).</summary>
    public static ErrorDescriptor PreconditionFailed() =>
        new(GeneralErrorCodes.PreconditionFailed, Messages.g_precondition_failed);

    /// <summary>
    /// Returns a descriptor for an unclassified failure (<c>g:unknown_error</c>), which the Identity error describer
    /// reports for an error it does not recognize.
    /// </summary>
    public static ErrorDescriptor UnknownError()
    {
        return new(code: GeneralErrorCodes.UnknownError, description: Messages.g_unknown_error);
    }

    /// <summary>Returns a descriptor for an unauthenticated caller (<c>g:unauthorized</c>).</summary>
    public static ErrorDescriptor Unauthorized()
    {
        return new(code: GeneralErrorCodes.Unauthorized, description: Messages.g_unauthorized);
    }

    /// <summary>Returns a descriptor for a request rejected by an HTTP rate limiter (<c>g:rate_limit_exceeded</c>).</summary>
    public static ErrorDescriptor RateLimitExceeded()
    {
        return new ErrorDescriptor(
            code: GeneralErrorCodes.RateLimitExceeded,
            description: Messages.g_rate_limit_exceeded
        );
    }

    /// <summary>
    /// Returns a descriptor for a request value that could not be converted to its parameter's type
    /// (<c>g:invalid_parameter_value</c>), naming the parameter in its <c>parameter</c> value.
    /// </summary>
    /// <param name="parameter">The name the value was bound under, such as <c>accountType</c>.</param>
    public static ErrorDescriptor InvalidParameterValue(string parameter)
    {
        return new(
            code: GeneralErrorCodes.InvalidParameterValue,
#pragma warning disable CA1863 // False positive: the format is a localized resource read per call, so a cached CompositeFormat would freeze one language.
            description: string.Format(CultureInfo.CurrentCulture, Messages.g_invalid_parameter_value, parameter),
#pragma warning restore CA1863
            ("parameter", parameter)
        );
    }

    /// <summary>
    /// Returns a descriptor for an endpoint whose validation filter received no argument of its
    /// configured request type (<c>g:invalid_request_type</c>).
    /// </summary>
    public static ErrorDescriptor InvalidRequestType()
    {
        return new(code: GeneralErrorCodes.InvalidRequestType, description: Messages.g_invalid_request_type);
    }
}
