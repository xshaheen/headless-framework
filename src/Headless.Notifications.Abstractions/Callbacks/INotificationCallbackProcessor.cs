// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Notifications;

/// <summary>
/// HTTP-agnostic pipeline that verifies provider signatures, correlates callbacks to send-ledger rows, binds provider
/// message ids idempotently, and moves delivery status strictly forward.
/// </summary>
/// <remarks>
/// When a request carries no <see cref="NotificationCallbackRequest.CallbackToken"/>, the default implementation takes
/// the token from <see cref="NotificationCallbackRequest.QueryParameters"/>, under the name that
/// <c>NotificationsOptions.CallbackTokenQueryParameter</c> sets, before it calls the verifier. The HTTP endpoints never
/// read the token from the query string, so an implementation that replaces the default must do this lookup itself.
/// </remarks>
public interface INotificationCallbackProcessor
{
    /// <summary>Verifies and applies <paramref name="request"/> against the send ledger.</summary>
    /// <param name="request">The incoming provider callback request.</param>
    /// <param name="cancellationToken">Token used to cancel processing.</param>
    /// <returns>The processing result.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    ValueTask<NotificationCallbackResult> ProcessAsync(
        NotificationCallbackRequest request,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// Provider-specific delivery-status webhook verifier and parser. Implementations verify the provider's cryptographic
/// signature before parsing events.
/// </summary>
/// <remarks>
/// Only correlation identifiers explicitly returned on each <see cref="NotificationCallbackEvent"/> are trusted by
/// <see cref="INotificationCallbackProcessor"/>; unsigned query tokens or tenant headers from
/// <see cref="NotificationCallbackRequest"/> are never copied automatically onto events. Verifiers whose signature
/// covers the full request URL (such as Twilio) should explicitly copy
/// <see cref="NotificationCallbackRequest.CallbackToken"/> (and any authenticated tenant) onto each verified event.
/// </remarks>
public interface INotificationWebhookVerifier
{
    /// <summary>Gets the provider identifier handled by this verifier (for example <c>twilio</c> or <c>ses</c>).</summary>
    string Provider { get; }

    /// <summary>Gets the channel identifier handled by this verifier (for example <see cref="NotificationChannels.Sms"/>).</summary>
    string Channel { get; }

    /// <summary>Verifies the incoming webhook signature and parses delivery-status events.</summary>
    /// <param name="request">The incoming callback request with raw body, headers, query, and form fields.</param>
    /// <param name="cancellationToken">Token used to cancel verification.</param>
    /// <returns>The verification and parse result.</returns>
    ValueTask<NotificationWebhookVerificationResult> VerifyAndParseAsync(
        NotificationCallbackRequest request,
        CancellationToken cancellationToken
    );
}

/// <summary>An HTTP-agnostic incoming delivery-status callback request handed to a provider verifier.</summary>
public sealed record NotificationCallbackRequest
{
    /// <summary>Gets the provider identifier (for example <c>twilio</c>, <c>ses</c>, or <c>sendgrid</c>).</summary>
    public required string Provider { get; init; }

    /// <summary>Gets the channel identifier (for example <see cref="NotificationChannels.Sms"/>).</summary>
    public required string Channel { get; init; }

    /// <summary>Gets the exact raw request body bytes, preserved verbatim for signature verification.</summary>
    public ReadOnlyMemory<byte> RawBody { get; init; }

    /// <summary>Gets the request <c>Content-Type</c> header value, when present.</summary>
    public string? ContentType { get; init; }

    /// <summary>Gets the raw query string (including leading <c>?</c> when present) for URL-based signature checks.</summary>
    public string? RawQueryString { get; init; }

    /// <summary>Gets the request path, when available.</summary>
    public string? RequestPath { get; init; }

    /// <summary>Gets the incoming request headers.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets parsed query parameters, when available.</summary>
    public IReadOnlyDictionary<string, string>? QueryParameters { get; init; }

    /// <summary>Gets parsed URL-encoded or multipart form parameters, when available.</summary>
    public IReadOnlyDictionary<string, string>? FormParameters { get; init; }

    /// <summary>
    /// Gets the callback token the request carried, or <see langword="null"/>. The HTTP endpoints set it from an
    /// explicit or route token, and the default <see cref="INotificationCallbackProcessor"/> fills a blank one from
    /// <see cref="QueryParameters"/> before it calls the verifier. It is untrusted until the verifier decides that the
    /// provider's signature covers it.
    /// </summary>
    public string? CallbackToken { get; init; }

    /// <summary>Gets an optional tenant scope used when correlating by provider message id.</summary>
    public string? TenantId { get; init; }
}

/// <summary>One parsed delivery-status event extracted from a verified provider webhook.</summary>
public sealed record NotificationCallbackEvent
{
    /// <summary>Gets the callback-URL token identifying the send, when available.</summary>
    public string? CallbackToken { get; init; }

    /// <summary>Gets the provider-assigned message identifier, when available.</summary>
    public string? ProviderMessageId { get; init; }

    /// <summary>Gets an optional tenant scope for correlating by <see cref="ProviderMessageId"/>.</summary>
    public string? TenantId { get; init; }

    /// <summary>Gets the delivery status reported by the provider.</summary>
    public required NotificationDeliveryStatus DeliveryStatus { get; init; }

    /// <summary>Gets the provider event timestamp, when reported.</summary>
    public DateTimeOffset? OccurredAt { get; init; }

    /// <summary>
    /// Gets the provider's error or bounce code for <see cref="DeliveryStatus"/>, stored as
    /// <see cref="NotificationSendRecord.DeliveryFailureCode"/>. Use a code such as <c>30003</c> or
    /// <c>Permanent.General</c>, never a diagnostic sentence or an address: a value longer than 128 characters, or with
    /// anything but ASCII letters, digits, and <c>_ . : -</c>, is dropped while the status still applies.
    /// </summary>
    public string? FailureCode { get; init; }

    /// <summary>
    /// Gets whether a <see cref="NotificationDeliveryStatus.Bounced"/> event is permanent. Set it to
    /// <see langword="false"/> for a bounce that can succeed later, such as a full mailbox:
    /// <see cref="INotificationDeliveryFailureHandler"/> is then not called. <see langword="null"/> counts as permanent.
    /// Other statuses ignore it.
    /// </summary>
    public bool? IsPermanent { get; init; }
}

/// <summary>Verification status returned by an <see cref="INotificationWebhookVerifier"/>.</summary>
#pragma warning disable CA1008 // Every verification produces one of these statuses; zero is intentionally invalid so default(T) cannot pass as Verified.
public enum NotificationWebhookVerificationStatus
#pragma warning restore CA1008
{
    /// <summary>The provider signature was verified and the payload parsed cleanly.</summary>
    Verified = 1,

    /// <summary>The provider signature was missing or invalid.</summary>
    InvalidSignature = 2,

    /// <summary>The signature passed (or was checked), but the payload was malformed or lacked correlation keys.</summary>
    MalformedPayload = 3,

    /// <summary>
    /// The request could not be checked or completed right now, for example because a signing certificate was
    /// unreachable. The HTTP endpoints answer 503, so the provider sends the callback again.
    /// </summary>
    Unavailable = 4,
}

/// <summary>Outcome of verifying and parsing one incoming provider webhook request.</summary>
public sealed record NotificationWebhookVerificationResult
{
    private NotificationWebhookVerificationResult() { }

    /// <summary>Gets the verification status.</summary>
    public required NotificationWebhookVerificationStatus Status { get; init; }

    /// <summary>Gets a value indicating whether verification and parsing succeeded.</summary>
    public bool IsValid => Status == NotificationWebhookVerificationStatus.Verified;

    /// <summary>Gets the failure reason when <see cref="IsValid"/> is <see langword="false"/>.</summary>
    public string? FailureReason { get; init; }

    /// <summary>Gets the verified delivery-status events extracted from the webhook payload.</summary>
    public IReadOnlyList<NotificationCallbackEvent> Events { get; init; } = [];

    /// <summary>Creates a verified result carrying one or more parsed callback events.</summary>
    public static NotificationWebhookVerificationResult Verified(params NotificationCallbackEvent[] events)
    {
        Argument.IsNotNull(events);

        return Verified((IReadOnlyList<NotificationCallbackEvent>)events);
    }

    /// <summary>Creates a verified result carrying the parsed callback events.</summary>
    public static NotificationWebhookVerificationResult Verified(IReadOnlyList<NotificationCallbackEvent> events)
    {
        Argument.IsNotNull(events);

        return new NotificationWebhookVerificationResult
        {
            Status = NotificationWebhookVerificationStatus.Verified,
            Events = events,
        };
    }

    /// <summary>Creates a signature-rejection result.</summary>
    public static NotificationWebhookVerificationResult InvalidSignature(string reason)
    {
        Argument.IsNotNullOrWhiteSpace(reason);

        return new NotificationWebhookVerificationResult
        {
            Status = NotificationWebhookVerificationStatus.InvalidSignature,
            FailureReason = reason,
        };
    }

    /// <summary>Creates a malformed-payload rejection result.</summary>
    public static NotificationWebhookVerificationResult MalformedPayload(string reason)
    {
        Argument.IsNotNullOrWhiteSpace(reason);

        return new NotificationWebhookVerificationResult
        {
            Status = NotificationWebhookVerificationStatus.MalformedPayload,
            FailureReason = reason,
        };
    }

    /// <summary>Creates a result that asks the provider to send the same callback again later.</summary>
    /// <param name="reason">Why the request could not be checked or completed now.</param>
    public static NotificationWebhookVerificationResult Unavailable(string reason)
    {
        Argument.IsNotNullOrWhiteSpace(reason);

        return new NotificationWebhookVerificationResult
        {
            Status = NotificationWebhookVerificationStatus.Unavailable,
            FailureReason = reason,
        };
    }
}

/// <summary>The outcome of processing a delivery-status callback or one event within it.</summary>
#pragma warning disable CA1008 // Every processed callback yields one of these outcomes; zero is intentionally invalid so default(T) cannot pass as Applied.
public enum NotificationCallbackOutcome
#pragma warning restore CA1008
{
    /// <summary>At least one send row advanced its monotonic delivery status.</summary>
    Applied = 1,

    /// <summary>The send row was already at or beyond the reported delivery status; accepted as an idempotent no-op.</summary>
    AlreadyAtOrBeyond = 2,

    /// <summary>No send-ledger row matched the callback token or provider message id.</summary>
    NotFound = 3,

    /// <summary>The provider webhook signature failed verification.</summary>
    InvalidSignature = 4,

    /// <summary>The webhook payload was malformed or lacked correlation identifiers.</summary>
    MalformedPayload = 5,

    /// <summary>No <see cref="INotificationWebhookVerifier"/> is registered for the requested provider and channel.</summary>
    UnknownProvider = 6,

    /// <summary>The verifier could not check or complete the request now; the provider should send it again.</summary>
    Unavailable = 7,
}

/// <summary>Result of applying one verified callback event to the send ledger.</summary>
public sealed record NotificationCallbackItemResult
{
    /// <summary>Gets the matched send-ledger row identifier, or <see langword="null"/> when not found.</summary>
    public Guid? SendId { get; init; }

    /// <summary>Gets the outcome of applying this event.</summary>
    public required NotificationCallbackOutcome Outcome { get; init; }

    /// <summary>Gets the delivery status stored before this callback, when matched.</summary>
    public NotificationDeliveryStatus? PreviousStatus { get; init; }

    /// <summary>Gets the delivery status stored after this callback, when matched.</summary>
    public NotificationDeliveryStatus? CurrentStatus { get; init; }

    /// <summary>Gets the natural key of the matched send, or <see langword="null"/> when not found.</summary>
    public NotificationLedgerKey? Key { get; init; }

    /// <summary>Gets the provider code stored for <see cref="CurrentStatus"/>, when it has one.</summary>
    public string? DeliveryFailureCode { get; init; }

    /// <summary>Gets the application record the send is about, when the request named one.</summary>
    public NotificationReference? Reference { get; init; }
}

/// <summary>Aggregate result of verifying and applying a delivery-status webhook request.</summary>
public sealed record NotificationCallbackResult
{
    /// <summary>Gets the overall outcome of processing the callback request.</summary>
    public required NotificationCallbackOutcome Outcome { get; init; }

    /// <summary>Gets the failure reason when verification or parsing failed.</summary>
    public string? FailureReason { get; init; }

    /// <summary>Gets per-event ledger update results for verified requests.</summary>
    public IReadOnlyList<NotificationCallbackItemResult> Items { get; init; } = [];
}
