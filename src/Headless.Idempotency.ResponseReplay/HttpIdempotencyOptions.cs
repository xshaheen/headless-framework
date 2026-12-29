// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Context;
using Headless.Hosting;
using Headless.Http;
using Microsoft.AspNetCore.Http;

namespace Headless.Idempotency;

/// <summary>
/// Configures the behavior of the idempotency middleware: key derivation, retention, in-flight
/// concurrency strategy and lease, body-fingerprinting limits, response header allowlisting, and
/// store-error handling. All options can be set globally via <c>AddHeadlessHttpIdempotency()</c> and
/// overridden per endpoint via <c>WithIdempotency()</c>.
/// </summary>
[ConfigurationSchema(
    SectionPath,
    ExclusionPaths = [
        nameof(ShouldCacheResponse),
        nameof(ShouldApply),
        nameof(KeyDeriver),
        nameof(RequestFingerprint),
        nameof(TransformReplayedResponse),
    ]
)]
public sealed class HttpIdempotencyOptions
{
    /// <summary>
    /// The canonical configuration section path for HTTP idempotency response-replay options
    /// (<c>Headless:Idempotency:ResponseReplay</c>).
    /// </summary>
    public const string SectionPath = "Headless:Idempotency:ResponseReplay";

    /// <summary>
    /// How long a completed response replays, and how long a released key's record is kept, in the durable store.
    /// Defaults to 24 hours.
    /// </summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Request header that carries the idempotency key. Defaults to <c>Idempotency-Key</c>
    /// (per IETF <c>draft-ietf-httpapi-idempotency-key-header</c>). This value is read at the
    /// start of the middleware pipeline, before endpoint metadata is resolved, so
    /// per-endpoint overrides via <see cref="HttpIdempotencyMetadata.Configure"/> are ignored
    /// for this property.
    /// </summary>
    public string HeaderName { get; set; } = HttpHeaderNames.IdempotencyKey;

    /// <summary>
    /// Whether a request without an idempotency key is refused with <c>400</c>
    /// (<see cref="HttpIdempotencyErrors.Codes.IdempotencyKeyRequired" />) instead of running without idempotency. Defaults to
    /// <see langword="false" />.
    /// </summary>
    /// <remarks>
    /// Turn it on per endpoint (<c>RequireIdempotencyKey()</c>, or <c>WithIdempotency(o =&gt; o.KeyRequired = true)</c>)
    /// for operations a duplicate must never repeat, such as payments and transfers. It applies only to requests the
    /// middleware would handle: a method outside <see cref="Methods" />, or a request <see cref="ShouldApply" />
    /// declines, still passes through.
    /// </remarks>
    public bool KeyRequired { get; set; }

    /// <summary>HTTP methods for which idempotency is enforced. GET is never valid.</summary>
    /// <remarks>
    /// Exposed as <see cref="ISet{T}"/> so per-endpoint <see cref="HttpIdempotencyMetadata.Configure"/>
    /// delegates may add or remove individual entries without replacing the whole set. The
    /// middleware clones the set per request before invoking the delegate, so consumer mutation
    /// is safe and does not leak to other requests.
    /// </remarks>
    public ISet<string> Methods { get; set; } =
        new HashSet<string>(["POST", "PUT", "PATCH", "DELETE"], StringComparer.OrdinalIgnoreCase);

    /// <summary>How concurrent in-flight requests with the same key are handled.</summary>
    public InFlightStrategy InFlightStrategy { get; set; } = InFlightStrategy.Reject;

    /// <summary>
    /// How long a request waits for the running attempt when <see cref="InFlightStrategy"/> is
    /// <see cref="InFlightStrategy.WaitAndReplay"/>, before it gives up with 409
    /// <c>g:idempotency_in_flight_timeout</c>. Defaults to 30 seconds. Capped at 1 minute by validation: each waiting
    /// request holds its connection and polls the store for this long, so high concurrency with a long wait
    /// multiplies both.
    /// </summary>
    public TimeSpan InFlightLockTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the admitted attempt owns its key unless renewed. The middleware renews the lease every third of this
    /// duration while the handler runs, so it only bounds how long a crashed attempt blocks its key before the next
    /// request takes it over. Defaults to 1 minute; must be between 1 second and 1 hour.
    /// </summary>
    public TimeSpan InFlightLease { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Maximum body size in bytes eligible for fingerprinting. Defaults to 1 MiB. Capped at 64 MiB.</summary>
    public int MaxBodySizeForHashing { get; set; } = 1 * 1024 * 1024;

    /// <summary>
    /// Number of request-body bytes retained in memory before buffering spills to a temporary
    /// file. Defaults to 1 MiB + 1 byte. This controls memory use only; <see cref="MaxBodySizeForHashing"/>
    /// remains the independent fingerprinting limit.
    /// </summary>
    public int RequestBodyBufferThreshold { get; set; } = (1 * 1024 * 1024) + 1;

    /// <summary>How requests whose body exceeds <see cref="MaxBodySizeForHashing"/> are handled.</summary>
    public OversizeBehavior OversizeBehavior { get; set; } = OversizeBehavior.Reject;

    /// <summary>
    /// How the middleware reacts when the durable idempotency store throws before the handler runs or while a request
    /// waits on another attempt. Defaults to <see cref="OnStoreErrorBehavior.Throw"/>: a store that fails open
    /// silently drops the guarantee it exists for. A completion or release failure after the response started is
    /// always logged, never thrown.
    /// </summary>
    public OnStoreErrorBehavior OnStoreError { get; set; } = OnStoreErrorBehavior.Throw;

    /// <summary>
    /// Whether the default key derivation requires an authenticated user identity. Defaults to
    /// <see langword="true"/>. When <see langword="true"/> and no <see cref="KeyDeriver"/> is set,
    /// requests without a resolved <c>ICurrentUser.UserId</c> are passed through without
    /// idempotency, so two anonymous callers cannot cross-replay each other's responses on a
    /// shared idempotency key.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Set to <see langword="false"/> for endpoints that legitimately accept anonymous traffic
    /// (webhook receivers, OAuth callbacks). The key scope falls back to the length-prefixed
    /// <c>idem:v2:0::...</c> format (empty user segment), and the store keys every anonymous record under
    /// the host scope (no tenant), whatever tenant pre-auth resolution routed the request to: a
    /// caller-controlled host or header must not choose a tenant's namespace.
    /// </para>
    /// <para>
    /// All anonymous callers therefore share one namespace across tenants. Two anonymous callers
    /// sending the same key to the same method, path, and query replay each other's responses,
    /// even when they were routed to different tenants, and any caller can pre-seed a key an
    /// anonymous sender will later use. Configure <see cref="KeyDeriver"/> with a verified
    /// per-caller discriminator (for example the account a webhook signature was verified for)
    /// when callers are not mutually trusted.
    /// </para>
    /// </remarks>
    public bool RequireUserIdentity { get; set; } = true;

    /// <summary>
    /// HTTP status code returned when the same idempotency key is reused with a different
    /// request body. Must be 409 (Conflict) or 422 (Unprocessable Entity). Defaults to 422.
    /// Use 409 when clients should treat the mismatch as a general conflict; use 422 (default)
    /// when clients should treat it as a semantic validation error on the
    /// <c>idempotency_key</c> field (matches the Stripe and OpenAPI convention).
    /// </summary>
    public int MismatchStatusCode { get; set; } = StatusCodes.Status422UnprocessableEntity;

    /// <summary>
    /// Response headers copied into the stored response at capture time (and replayed verbatim).
    /// Headers not in this set are dropped at capture; <c>Set-Cookie</c> and <c>traceparent</c> are excluded by design.
    /// </summary>
    /// <remarks>
    /// Exposed as <see cref="ISet{T}"/> so per-endpoint overrides can extend or trim the allowlist
    /// in place. The middleware clones the set per request before delegate invocation.
    /// </remarks>
    public ISet<string> ReplayHeaderAllowlist { get; set; } =
        new HashSet<string>(
            [
                "Content-Type",
                "Content-Language",
                "Content-Encoding",
                "Content-Disposition",
                "Location",
                "Link",
                "ETag",
                "Last-Modified",
                "Cache-Control",
                "Vary",
            ],
            StringComparer.OrdinalIgnoreCase
        );

    /// <summary>
    /// Determines whether a completed response is stored for replay. A rejected response releases the key, so an
    /// immediate retry runs the handler again.
    /// When <see langword="null"/>, the built-in predicate is used (2xx and selected 4xx; never 5xx, 1xx, 3xx, or transient 4xx,
    /// and never a response whose endpoint set <c>Cache-Control: no-store</c> or <c>Cache-Control: private</c>, or one that
    /// sets a cookie).
    /// A custom predicate replaces the built-in one whole, these exclusions included.
    /// The predicate runs after the handler returns. A 2xx response that had not started is started first, so the predicate
    /// sees the headers that <c>Response.OnStarting</c> callbacks added and cannot change them.
    /// </summary>
    public Func<HttpContext, bool>? ShouldCacheResponse { get; set; }

    /// <summary>
    /// Determines whether idempotency processing applies to the current request.
    /// When <see langword="null"/>, all requests matching <see cref="Methods"/> that carry the header are processed.
    /// To opt a single endpoint out, use <see cref="DisableResponseReplayAttribute"/> or <c>DisableResponseReplay()</c>.
    /// </summary>
    public Func<HttpContext, bool>? ShouldApply { get; set; }

    /// <summary>
    /// Derives the key scope from the <see cref="HttpContext"/> and the raw idempotency key header value.
    /// When <see langword="null"/>, the default length-prefixed
    /// <c>idem:v2:{userLen}:{user}:{methodLen}:{method}:{pathLen}:{path}:{queryLen}:{?query}:{keyLen}:{key}</c>
    /// derivation is used (query string is a separate segment so endpoints that branch on query parameters
    /// don't cross-replay and colons or query characters in segments never collide). Returning an empty string
    /// skips idempotency for the request.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The durable store keys every record by the authenticated principal's tenant claim (the claim type
    /// <c>HttpTenantResolutionOptions.ClaimType</c> configures), or by the host scope for a principal without one and for
    /// anonymous requests, so the scope does not need to carry the tenant. The ambient tenant is never used: pre-auth
    /// resolution sets it from the host or a header the caller controls. A custom deriver changes only the scope; the
    /// store tenant follows the same rule. An authenticated principal without a tenant claim shares the host scope
    /// with every tenant's claim-less users, so its records stay apart only while user ids are unique across tenants.
    /// </para>
    /// <para>
    /// The store key is the SHA-256 hex of the scope, which keeps long paths and header values within the store's key
    /// limit. A custom deriver runs before and instead of the <see cref="RequireUserIdentity"/> check, so it can admit
    /// anonymous requests with a scope that carries its own verified discriminator.
    /// </para>
    /// </remarks>
    public Func<HttpContext, string, string>? KeyDeriver { get; set; }

    /// <summary>
    /// Computes the request fingerprint (hash) from the buffered body.
    /// When <see langword="null"/>, SHA-256 of the buffered body is used. The durable store records the SHA-256 of
    /// whichever bytes this produces, so a delegate may return a digest of any length.
    /// The delegate receives a buffered, zero-positioned request stream.
    /// </summary>
    public Func<HttpContext, ValueTask<byte[]>>? RequestFingerprint { get; set; }

    /// <summary>
    /// Changes a stored response on its way to a retry, for example to rename a JSON field an older version of the
    /// endpoint stored. When <see langword="null"/>, the stored response replays exactly as captured.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Runs on every replay, <see cref="IHttpIdempotencyLookup.TryReplayAsync"/> included, before anything is written to
    /// the response, and never for a response the handler just produced. The stored record keeps its original bytes. Every
    /// stored response reaches it, also the <c>409</c> stored for a response too large to replay and one written by a
    /// scrub, so check the status code and content type before parsing the body.
    /// </para>
    /// <para>
    /// <see cref="ReplayHeaderAllowlist"/> filters the returned headers, and <c>Content-Length</c> is computed from the
    /// returned body. A header that describes the body, such as <c>ETag</c>, is the delegate's to update.
    /// </para>
    /// <para>
    /// An exception the delegate throws propagates to the application's exception handling with the response untouched,
    /// whatever <see cref="OnStoreError"/> says. The key stays completed, so a retry calls the delegate again and never
    /// runs the handler a second time. Returning <see langword="null"/> or a status code outside 100-599 throws
    /// <see cref="InvalidOperationException"/> the same way.
    /// </para>
    /// </remarks>
    public Func<
        HttpIdempotencyReplayedResponse,
        CancellationToken,
        ValueTask<HttpIdempotencyReplayedResponse>
    >? TransformReplayedResponse { get; set; }

    /// <summary>
    /// Returns the options an endpoint runs with: these options when it attached no overrides, otherwise a
    /// <see cref="Clone"/> with every <see cref="HttpIdempotencyMetadata"/> and
    /// <see cref="RequireIdempotencyKeyAttribute"/> applied in the order the endpoint declared them, so
    /// <c>RequireIdempotencyKey()</c>, <c>[RequireIdempotencyKey]</c>, and <c>WithIdempotency(...)</c> compose instead
    /// of the last one silently replacing the other.
    /// </summary>
    internal HttpIdempotencyOptions WithEndpointMetadata(IReadOnlyList<object> metadata)
    {
        HttpIdempotencyOptions? cloned = null;

        for (var i = 0; i < metadata.Count; i++)
        {
            switch (metadata[i])
            {
                case HttpIdempotencyMetadata attached:
                    cloned ??= Clone();
                    attached.Configure(cloned);
                    break;
                case RequireIdempotencyKeyAttribute:
                    cloned ??= Clone();
                    cloned.KeyRequired = true;
                    break;
            }
        }

        return cloned ?? this;
    }

    /// <summary>
    /// Returns a deep copy of this options instance with fresh mutable collections,
    /// so per-endpoint delegates can mutate <see cref="Methods"/> and
    /// <see cref="ReplayHeaderAllowlist"/> without affecting the application-level options.
    /// </summary>
    internal HttpIdempotencyOptions Clone()
    {
        return new()
        {
            Retention = Retention,
            HeaderName = HeaderName,
            KeyRequired = KeyRequired,
            Methods = new HashSet<string>(Methods, StringComparer.OrdinalIgnoreCase),
            InFlightStrategy = InFlightStrategy,
            InFlightLockTimeout = InFlightLockTimeout,
            InFlightLease = InFlightLease,
            MaxBodySizeForHashing = MaxBodySizeForHashing,
            RequestBodyBufferThreshold = RequestBodyBufferThreshold,
            OversizeBehavior = OversizeBehavior,
            OnStoreError = OnStoreError,
            RequireUserIdentity = RequireUserIdentity,
            MismatchStatusCode = MismatchStatusCode,
            ReplayHeaderAllowlist = new HashSet<string>(ReplayHeaderAllowlist, StringComparer.OrdinalIgnoreCase),
            ShouldCacheResponse = ShouldCacheResponse,
            ShouldApply = ShouldApply,
            KeyDeriver = KeyDeriver,
            RequestFingerprint = RequestFingerprint,
            TransformReplayedResponse = TransformReplayedResponse,
        };
    }
}

internal sealed class HttpIdempotencyOptionsValidator : AbstractValidator<HttpIdempotencyOptions>
{
    private const int _MaxBodySizeForHashingCap = 64 * 1024 * 1024; // 64 MiB
    private const int _MaxRequestBodyBufferThreshold = _MaxBodySizeForHashingCap + 1;

    private static readonly HashSet<string> _ValidMethods =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "POST",
        "PUT",
        "PATCH",
        "DELETE",
        "HEAD",
        "OPTIONS",
        "CONNECT",
        "TRACE",
    ];

    public HttpIdempotencyOptionsValidator()
    {
        RuleFor(x => x.Retention)
            .GreaterThanOrEqualTo(TimeSpan.FromMicroseconds(1))
            .LessThanOrEqualTo(RetentionBatchOptions.MaxRetentionWindow);
        RuleFor(x => x.MaxBodySizeForHashing)
            .GreaterThan(0)
            .LessThanOrEqualTo(_MaxBodySizeForHashingCap)
            .WithMessage($"MaxBodySizeForHashing must be <= {_MaxBodySizeForHashingCap} bytes (64 MiB).");
        RuleFor(x => x.RequestBodyBufferThreshold)
            .GreaterThan(0)
            .LessThanOrEqualTo(_MaxRequestBodyBufferThreshold)
            .WithMessage(
                $"RequestBodyBufferThreshold must be <= {_MaxRequestBodyBufferThreshold} bytes (64 MiB + 1 byte)."
            );
        RuleFor(x => x.InFlightLockTimeout).GreaterThan(TimeSpan.Zero);
        // The lower bound matches the default idempotency lease minimum and keeps the renewal interval (a third of the
        // lease) from hammering the store; the upper bound caps how long a crashed attempt can block its key.
        RuleFor(x => x.InFlightLease)
            .GreaterThanOrEqualTo(TimeSpan.FromSeconds(1))
            .LessThanOrEqualTo(TimeSpan.FromHours(1))
            .WithMessage("InFlightLease must be between 1 second and 1 hour.");
        RuleFor(x => x.HeaderName).NotEmpty();
        RuleFor(x => x.Methods).NotEmpty();
        RuleForEach(x => x.Methods)
            .Must(m => !HttpMethods.IsGet(m))
            .WithMessage("GET is not a valid idempotency method.")
            .Must(m => _ValidMethods.Contains(m))
            .WithMessage("'{PropertyValue}' is not a recognized HTTP method.");
        RuleFor(x => x.ReplayHeaderAllowlist).NotNull();
        RuleFor(x => x.MismatchStatusCode)
            .Must(c => c is StatusCodes.Status409Conflict or StatusCodes.Status422UnprocessableEntity)
            .WithMessage("MismatchStatusCode must be 409 or 422.");
        RuleFor(x => x.OnStoreError).IsInEnum();
        When(
            x => x.InFlightStrategy == InFlightStrategy.WaitAndReplay,
            () =>
            {
                // Cap at 1 minute: each waiting request holds its connection and polls the store for up to this
                // duration. Operators with legitimate long-handler workloads should prefer Reject + client-side
                // backoff (the pattern used by Stripe, AWS, Square, PayPal).
                RuleFor(x => x.InFlightLockTimeout).LessThanOrEqualTo(TimeSpan.FromMinutes(1));
            }
        );
    }
}
