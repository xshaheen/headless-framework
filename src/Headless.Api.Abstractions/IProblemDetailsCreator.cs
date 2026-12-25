// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Microsoft.AspNetCore.Mvc;

namespace Headless.Api;

/// <summary>
/// Builds normalized <see cref="ProblemDetails"/> for the framework's standard error responses
/// (RFC 7807). Each factory stamps a stable <c>Title</c>/<c>Type</c> from
/// <see cref="HeadlessProblemDetailsConstants"/> and runs the result through <see cref="Normalize"/>,
/// so callers get a consistent wire shape regardless of where the error originated (exception
/// handlers, middleware, endpoint code).
/// </summary>
/// <remarks>
/// <para>
/// Every single-error factory takes its type-specific arguments first, then an optional
/// <c>detail</c> that overrides the default <c>Detail</c> text, then an optional
/// <see cref="ErrorDescriptor"/> written to <c>Extensions["error"]</c> as a machine-readable
/// discriminator. When <c>detail</c> is <see langword="null"/> and an <see cref="ErrorDescriptor"/>
/// is supplied, <c>Detail</c> carries that descriptor's localized <see cref="ErrorDescriptor.Description"/>;
/// when both are omitted, <c>Detail</c> falls back to the status's localized default message.
/// <see cref="Conflict"/> and <see cref="UnprocessableEntity"/> carry a collection of descriptors
/// instead and keep their summary <c>Detail</c>.
/// </para>
/// <para>
/// Default details are resolved per call under
/// <see cref="System.Globalization.CultureInfo.CurrentUICulture"/> (English and Arabic ship with the
/// framework; an application without request localization gets English). A caller-supplied
/// <c>detail</c> is written exactly as given. <c>Type</c>, <c>Status</c>, <c>Title</c>, and error
/// codes never vary by culture: clients branch on those, never on <c>Detail</c>.
/// </para>
/// </remarks>
public interface IProblemDetailsCreator
{
    /// <summary>
    /// Builds a normalized 404 <see cref="ProblemDetails"/> for unmatched routes (typically emitted
    /// by <c>StatusCodesRewriterMiddleware</c> when ASP.NET Core's routing produces a bare 404).
    /// The current request path is embedded in <c>Detail</c>.
    /// </summary>
    /// <param name="detail">
    /// Optional detail message. Defaults to the framework's endpoint-not-found message, which names the request path when <see langword="null"/>.
    /// </param>
    /// <param name="error">
    /// Optional <see cref="ErrorDescriptor"/> stamped into <c>Extensions["error"]</c>.
    /// </param>
    ProblemDetails EndpointNotFound(string? detail = null, ErrorDescriptor? error = null);

    /// <summary>
    /// Builds a normalized 404 <see cref="ProblemDetails"/> for entity-not-found responses
    /// (typically mapped from <see cref="Headless.Primitives.NotFoundException"/>).
    /// </summary>
    /// <param name="detail">
    /// Optional detail message. Defaults to the framework's generic entity-not-found message when
    /// <see langword="null"/>. Never put the entity name or key here: they belong in server logs,
    /// not the HTTP response.
    /// </param>
    /// <param name="error">
    /// Optional <see cref="ErrorDescriptor"/> stamped into <c>Extensions["error"]</c>. Omit to
    /// emit a 404 carrying no machine-readable discriminator.
    /// </param>
    /// <returns>
    /// A <see cref="ProblemDetails"/> already passed through <see cref="Normalize"/>. The default
    /// detail deliberately surfaces no entity name or key.
    /// </returns>
    ProblemDetails EntityNotFound(string? detail = null, ErrorDescriptor? error = null);

    /// <summary>
    /// Builds a normalized 400 <see cref="ProblemDetails"/>. Callers attach a stable
    /// <see cref="ErrorDescriptor"/> to discriminate specific malformed-request cases.
    /// </summary>
    /// <param name="detail">
    /// Optional detail message. Defaults to the framework's generic malformed-syntax message
    /// when <see langword="null"/>.
    /// </param>
    /// <param name="error">
    /// Optional <see cref="ErrorDescriptor"/> written to <c>Extensions["error"]</c>. Clients branch
    /// on this to handle specific 400 cases without relying on detail text.
    /// </param>
    ProblemDetails BadRequest(string? detail = null, ErrorDescriptor? error = null);

    /// <summary>
    /// Builds a normalized 429 <see cref="ProblemDetails"/> for rate-limited responses.
    /// </summary>
    /// <param name="retryAfterSeconds">
    /// Seconds the client should wait before retrying. Written to <c>Extensions["retryAfter"]</c>.
    /// Callers are responsible for setting the matching <c>Retry-After</c> response header.
    /// </param>
    /// <param name="detail">
    /// Optional detail message. Defaults to the framework's generic rate-limit message when <see langword="null"/>.
    /// </param>
    /// <param name="error">
    /// Optional <see cref="ErrorDescriptor"/> stamped into <c>Extensions["error"]</c>.
    /// </param>
    /// <param name="limit">
    /// Optional maximum number of permits allowed per window. Written to <c>Extensions["limit"]</c> when supplied;
    /// must be positive.
    /// </param>
    /// <param name="windowSeconds">
    /// Optional length of the rate-limit window in whole seconds. Written to <c>Extensions["windowSeconds"]</c> when
    /// supplied; must be positive.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="limit"/> or <paramref name="windowSeconds"/> is supplied and not positive.
    /// </exception>
    ProblemDetails TooManyRequests(
        int retryAfterSeconds,
        string? detail = null,
        ErrorDescriptor? error = null,
        int? limit = null,
        int? windowSeconds = null
    );

    /// <summary>
    /// Builds a normalized 503 <see cref="ProblemDetails"/> for a dependency the request cannot
    /// proceed without.
    /// </summary>
    /// <param name="retryAfterSeconds">
    /// Optional seconds the client should wait before retrying, written to
    /// <c>Extensions["retryAfter"]</c> when supplied. Callers are responsible for setting the
    /// matching <c>Retry-After</c> response header. Pass <see langword="null"/> when the outage has
    /// no known duration.
    /// </param>
    /// <param name="detail">
    /// Optional detail message. Defaults to the framework's generic service-unavailable message when <see langword="null"/>.
    /// </param>
    /// <param name="error">
    /// Optional <see cref="ErrorDescriptor"/> stamped into <c>Extensions["error"]</c>. Describe the
    /// failed capability, never the provider or its connection details.
    /// </param>
    /// <remarks>
    /// This is the response for a control that fails closed: a limiter whose counter store is
    /// unreachable, or a guard that cannot reach the state it guards. Returning it says the request
    /// was not processed, which is the opposite of the 200 a fail-open control would return.
    /// </remarks>
    ProblemDetails ServiceUnavailable(
        int? retryAfterSeconds = null,
        string? detail = null,
        ErrorDescriptor? error = null
    );

    /// <summary>
    /// Builds a normalized 422 <see cref="ProblemDetails"/> for validation failures (typically
    /// mapped from <c>FluentValidation.ValidationException</c>).
    /// </summary>
    /// <param name="errors">
    /// Field-keyed map of validation errors written to <c>Extensions["errors"]</c>. Keys are member
    /// paths (e.g., <c>"email"</c>, <c>"address.city"</c>) and values are the descriptors that
    /// failed for that field.
    /// </param>
    ProblemDetails UnprocessableEntity(IReadOnlyDictionary<string, IReadOnlyList<ErrorDescriptor>> errors);

    /// <summary>
    /// Builds a normalized 409 <see cref="ProblemDetails"/> for conflicts (typically mapped from
    /// <see cref="Headless.Primitives.ConflictException"/>, EF concurrency failures, or duplicate
    /// idempotency keys).
    /// </summary>
    /// <param name="errors">
    /// One or more <see cref="ErrorDescriptor"/>s written to <c>Extensions["errors"]</c>. Clients
    /// branch on the descriptor codes to distinguish concurrency failures from domain conflicts.
    /// </param>
    ProblemDetails Conflict(params IReadOnlyCollection<ErrorDescriptor> errors);

    /// <summary>
    /// Builds a normalized 403 <see cref="ProblemDetails"/> for authorization failures (typically
    /// emitted by <c>StatusCodesRewriterMiddleware</c> when ASP.NET Core's authorization pipeline
    /// produces a bare 403).
    /// </summary>
    /// <param name="detail">
    /// Optional detail message. Defaults to the framework's generic forbidden message when
    /// <see langword="null"/>.
    /// </param>
    /// <param name="error">
    /// Optional <see cref="ErrorDescriptor"/> written to <c>Extensions["error"]</c>. Use this for a
    /// single stable discriminator such as a tenant-context failure. Omit to emit a 403 carrying no
    /// machine-readable discriminator (the default for opaque permission denials).
    /// </param>
    ProblemDetails Forbidden(string? detail = null, ErrorDescriptor? error = null);

    /// <summary>
    /// Builds a normalized 401 <see cref="ProblemDetails"/> for unauthenticated requests (typically
    /// emitted by <c>StatusCodesRewriterMiddleware</c> when the authentication pipeline produces a
    /// bare 401). Callers are responsible for any <c>WWW-Authenticate</c> response header.
    /// </summary>
    /// <param name="detail">
    /// Optional detail message. Defaults to the framework's generic unauthorized message when <see langword="null"/>.
    /// </param>
    /// <param name="error">
    /// Optional <see cref="ErrorDescriptor"/> stamped into <c>Extensions["error"]</c>.
    /// </param>
    ProblemDetails Unauthorized(string? detail = null, ErrorDescriptor? error = null);

    /// <summary>
    /// Builds a normalized 408 <see cref="ProblemDetails"/> for a client that did not send its request in time.
    /// A <see cref="System.TimeoutException"/> thrown while serving the request is a server fault and maps to 503.
    /// </summary>
    /// <param name="detail">
    /// Optional detail message. Defaults to the framework's generic request-timeout message when <see langword="null"/>.
    /// </param>
    /// <param name="error">
    /// Optional <see cref="ErrorDescriptor"/> stamped into <c>Extensions["error"]</c>.
    /// </param>
    ProblemDetails RequestTimeout(string? detail = null, ErrorDescriptor? error = null);

    /// <summary>
    /// Builds a normalized 412 <see cref="ProblemDetails"/> when a precondition the request sent
    /// evaluated to false (for example a stale <c>If-Match</c> tag or <c>If-None-Match: *</c> on an
    /// existing resource).
    /// </summary>
    /// <param name="detail">
    /// Optional detail message. Defaults to the localized <paramref name="error"/> description when
    /// supplied, otherwise the framework's generic precondition-failed message.
    /// </param>
    /// <param name="error">
    /// Optional <see cref="ErrorDescriptor"/> stamped into <c>Extensions["error"]</c>.
    /// </param>
    ProblemDetails PreconditionFailed(string? detail = null, ErrorDescriptor? error = null);

    /// <summary>
    /// Builds a normalized 428 <see cref="ProblemDetails"/> when the operation requires a conditional
    /// request header (such as <c>If-Match</c>) that the request omitted.
    /// </summary>
    /// <param name="detail">
    /// Optional detail message. Defaults to the localized <paramref name="error"/> description when
    /// supplied, otherwise the framework's generic precondition-required message.
    /// </param>
    /// <param name="error">
    /// Optional <see cref="ErrorDescriptor"/> stamped into <c>Extensions["error"]</c>.
    /// </param>
    ProblemDetails PreconditionRequired(string? detail = null, ErrorDescriptor? error = null);

    /// <summary>
    /// Builds a normalized 501 <see cref="ProblemDetails"/> for unimplemented-functionality
    /// responses (typically mapped from <see cref="System.NotImplementedException"/>).
    /// </summary>
    /// <param name="detail">
    /// Optional detail message. Defaults to the framework's generic not-implemented message when <see langword="null"/>.
    /// </param>
    /// <param name="error">
    /// Optional <see cref="ErrorDescriptor"/> stamped into <c>Extensions["error"]</c>.
    /// </param>
    ProblemDetails NotImplemented(string? detail = null, ErrorDescriptor? error = null);

    /// <summary>
    /// Backfills the framework's standard fields on an externally-produced <see cref="ProblemDetails"/>
    /// so empty-body responses written by upstream middleware (e.g., <c>RequestTimeoutsMiddleware</c>
    /// for 408, anything that just sets a 501 status) match the shape produced by the factories on
    /// this interface.
    /// </summary>
    /// <param name="problemDetails">
    /// The <see cref="ProblemDetails"/> instance to normalize in place; must not be
    /// <see langword="null"/>.
    /// </param>
    /// <remarks>
    /// Resolves <c>Title</c>/<c>Type</c> from <see cref="Microsoft.AspNetCore.Mvc.ApiBehaviorOptions.ClientErrorMapping"/>,
    /// then fills missing <c>Title</c>/<c>Type</c> for status codes the framework cares about
    /// (404, 408, 412, 413, 428, 500, 501) from <see cref="HeadlessProblemDetailsConstants"/> and a missing
    /// <c>Detail</c> from the localized defaults (or from a single <c>error</c> descriptor when present). Passes every
    /// <see cref="ErrorDescriptor"/> in the <c>error</c> and <c>errors</c> extensions through
    /// <see cref="IErrorDescriptionLocalizer"/>, replacing a descriptor with a localized copy rather than mutating it.
    /// Always stamps <c>traceId</c>, <c>buildNumber</c>, <c>commitNumber</c>, and <c>timestamp</c>
    /// extensions, plus <c>Instance</c> from the current request path. Idempotent: existing values
    /// are preserved.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="problemDetails"/> is <see langword="null"/>.
    /// </exception>
    void Normalize(ProblemDetails problemDetails);
}
