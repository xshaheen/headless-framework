// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Idempotency;

/// <summary>
/// Stable machine-readable error codes emitted by the idempotency middleware in
/// <see cref="Headless.Primitives.ErrorDescriptor"/>.<c>Code</c>. Clients should branch on
/// these constants rather than inspect the human-readable description, which is localized.
/// </summary>
[PublicAPI]
public static class HttpIdempotencyErrorCodes
{
    /// <summary>Same idempotency key reused with a different request body. Maps to 409 or 422 (configurable).</summary>
    [ErrorCodeStatus(409, 422)]
    public const string KeyReused = "g:idempotency_key_reused";

    /// <summary>An identical request with this idempotency key is still being processed. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string InFlight = "g:idempotency_in_flight";

    /// <summary>Timed out waiting for an in-flight request with this idempotency key to complete. Maps to 409.</summary>
    [ErrorCodeStatus(409)]
    public const string InFlightTimeout = "g:idempotency_in_flight_timeout";

    /// <summary>Request body exceeds the configured limit for idempotency processing. Maps to 413.</summary>
    [ErrorCodeStatus(413)]
    public const string BodyTooLarge = "g:idempotency_body_too_large";

    /// <summary>
    /// The request with this key already ran and succeeded, but its response exceeded the capture cap, so it cannot be
    /// replayed. Maps to 409; the handler does not run again.
    /// </summary>
    [ErrorCodeStatus(409)]
    public const string ResponseTooLarge = "g:idempotency_response_too_large";

    /// <summary>
    /// Idempotency-Key header value is malformed (length over 255, contains control characters,
    /// or multi-valued). Maps to 400.
    /// </summary>
    [ErrorCodeStatus(400)]
    public const string KeyMalformed = "g:idempotency_key_malformed";

    /// <summary>
    /// The endpoint requires an idempotency key (<see cref="HttpIdempotencyOptions.KeyRequired" />) and the request carried
    /// none. Maps to 400.
    /// </summary>
    [ErrorCodeStatus(400)]
    public const string KeyRequired = "g:idempotency_key_required";
}
