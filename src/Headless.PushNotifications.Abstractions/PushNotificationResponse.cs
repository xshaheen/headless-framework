// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.PushNotifications;

/// <summary>
/// Describes the delivery outcome for a single provider-issued client identifier.
/// </summary>
/// <remarks>
/// Exactly one of three states applies, distinguished by <see cref="Status"/>: a successful send carries
/// a non-null <see cref="MessageId"/>; a failed send carries a non-null <see cref="FailureError"/>; an
/// unregistered identifier carries neither and signals that the identifier should be removed from your store.
/// Note that for an unregistered identifier both <see cref="IsSucceeded"/> and <see cref="IsFailed"/> return
/// <see langword="false"/>.
/// </remarks>
[MustUse("check Status or IsSucceeded()")]
public sealed record PushNotificationResponse
{
    private PushNotificationResponse() { }

    /// <summary>Gets the provider-issued client identifier for this response.</summary>
    public string ClientIdentifier { get; private init; } = null!;

    /// <summary>
    /// Gets the provider-assigned identifier for an accepted message.
    /// This property is populated when <see cref="Status"/> is <see cref="PushNotificationResponseStatus.Success"/>.
    /// </summary>
    public string? MessageId { get; private init; }

    /// <summary>
    /// Gets the description of why delivery failed.
    /// This property is populated when <see cref="Status"/> is <see cref="PushNotificationResponseStatus.Failure"/>.
    /// </summary>
    public string? FailureError { get; private init; }

    /// <summary>Gets the delivery outcome status.</summary>
    public PushNotificationResponseStatus Status { get; private init; }

    /// <summary>
    /// Gets the classification of the failure for retry and routing decisions.
    /// <see cref="PushFailureKind.None"/> on success and <see cref="PushFailureKind.InvalidToken"/> when
    /// <see cref="Status"/> is <see cref="PushNotificationResponseStatus.Unregistered"/>.
    /// </summary>
    public PushFailureKind FailureKind { get; private init; }

    /// <summary>
    /// Gets the provider's own error code for a failed or unregistered send (for example <c>BadDeviceToken</c> or <c>QUOTA_EXCEEDED</c>), or
    /// <see langword="null"/> when the provider reported none. It is an identifier that can be stored and grouped by:
    /// unlike <see cref="FailureError"/>, it never carries a token or other free text.
    /// </summary>
    public string? FailureCode { get; private init; }

    /// <summary>
    /// Gets how long to wait before the next attempt, or <see langword="null"/> when it is not known. Only a failed send
    /// carries it. It is the wait the push service asked for, or the one its documentation recommends when the response
    /// names none, as for an APNs server error.
    /// </summary>
    public TimeSpan? RetryAfter { get; private init; }

    /// <summary>
    /// Returns <see langword="true"/> when the provider accepted the notification, in which case
    /// <see cref="MessageId"/> is non-null.
    /// </summary>
    /// <returns><see langword="true"/> when delivery succeeded; otherwise, <see langword="false"/>.</returns>
    [MemberNotNullWhen(true, nameof(MessageId))]
    public bool IsSucceeded()
    {
        return Status is PushNotificationResponseStatus.Success;
    }

    /// <summary>
    /// Returns <see langword="true"/> only for an explicit delivery failure, in which case
    /// <see cref="FailureError"/> is non-null. Returns <see langword="false"/> for an unregistered identifier;
    /// inspect <see cref="Status"/> to distinguish that case.
    /// </summary>
    /// <returns><see langword="true"/> when delivery failed; otherwise, <see langword="false"/>.</returns>
    [MemberNotNullWhen(true, nameof(FailureError))]
    public bool IsFailed()
    {
        return Status is PushNotificationResponseStatus.Failure;
    }

    /// <summary>
    /// Returns <see langword="true"/> when the client identifier is no longer registered with the provider and
    /// should be removed from the caller's identifier store. Exactly one of <see cref="IsSucceeded"/>,
    /// <see cref="IsFailed"/>, and <see cref="IsUnregistered"/> returns <see langword="true"/> for any response.
    /// </summary>
    /// <returns><see langword="true"/> when the identifier is unregistered; otherwise, <see langword="false"/>.</returns>
    public bool IsUnregistered()
    {
        return Status is PushNotificationResponseStatus.Unregistered;
    }

    /// <summary>Creates a response indicating delivery acceptance.</summary>
    /// <param name="clientIdentifier">The provider-issued client identifier.</param>
    /// <param name="messageId">The provider-assigned message identifier.</param>
    /// <returns>A successful response instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="clientIdentifier"/> or <paramref name="messageId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="clientIdentifier"/> or <paramref name="messageId"/> is empty or white space.</exception>
    public static PushNotificationResponse Succeeded(string clientIdentifier, string messageId)
    {
        return new PushNotificationResponse
        {
            Status = PushNotificationResponseStatus.Success,
            ClientIdentifier = Argument.IsNotNullOrWhiteSpace(clientIdentifier),
            MessageId = Argument.IsNotNullOrWhiteSpace(messageId),
        };
    }

    /// <summary>
    /// Creates a successful response without validating arguments. Intended only for the no-op development
    /// provider, which must never throw on inputs that a real provider would reject.
    /// </summary>
    /// <param name="clientIdentifier">The client identifier.</param>
    /// <param name="messageId">The message identifier.</param>
    /// <returns>A successful response instance.</returns>
    internal static PushNotificationResponse SucceededUnchecked(string clientIdentifier, string messageId)
    {
        return new PushNotificationResponse
        {
            Status = PushNotificationResponseStatus.Success,
            ClientIdentifier = clientIdentifier,
            MessageId = messageId,
        };
    }

    /// <summary>Creates a response indicating delivery failure.</summary>
    /// <param name="clientIdentifier">The provider-issued client identifier.</param>
    /// <param name="failureError">The failure description.</param>
    /// <param name="failureKind">The failure classification. Defaults to <see cref="PushFailureKind.Unknown"/>.</param>
    /// <param name="failureCode">
    /// The provider's machine-readable error code, read from a typed field and never parsed from text, when it has one.
    /// </param>
    /// <param name="retryAfter">How long to wait before the next attempt, when it is known.</param>
    /// <returns>A failed response instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="clientIdentifier"/> or <paramref name="failureError"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="clientIdentifier"/> or <paramref name="failureError"/> is empty or white space.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="retryAfter"/> is negative.</exception>
    public static PushNotificationResponse Failed(
        string clientIdentifier,
        string failureError,
        PushFailureKind failureKind = PushFailureKind.Unknown,
        string? failureCode = null,
        TimeSpan? retryAfter = null
    )
    {
        if (retryAfter < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retryAfter), retryAfter, "RetryAfter must not be negative.");
        }

        return new PushNotificationResponse
        {
            Status = PushNotificationResponseStatus.Failure,
            ClientIdentifier = Argument.IsNotNullOrWhiteSpace(clientIdentifier),
            FailureError = Argument.IsNotNullOrWhiteSpace(failureError),
            FailureKind = failureKind,
            FailureCode = failureCode,
            RetryAfter = retryAfter,
            MessageId = null,
        };
    }

    /// <summary>
    /// Creates a response indicating that the client identifier is no longer registered with the provider.
    /// Callers should delete such identifiers from their store.
    /// </summary>
    /// <param name="clientIdentifier">The unregistered client identifier.</param>
    /// <param name="failureCode">
    /// The provider's machine-readable error code, read from a typed field and never parsed from text, when it has one.
    /// </param>
    /// <returns>An unregistered response instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="clientIdentifier"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="clientIdentifier"/> is empty or white space.</exception>
    public static PushNotificationResponse Unregistered(string clientIdentifier, string? failureCode = null)
    {
        return new PushNotificationResponse
        {
            Status = PushNotificationResponseStatus.Unregistered,
            ClientIdentifier = Argument.IsNotNullOrWhiteSpace(clientIdentifier),
            FailureKind = PushFailureKind.InvalidToken,
            FailureCode = failureCode,
            MessageId = null,
        };
    }
}

/// <summary>Classifies why a push notification send failed, to inform retry and routing decisions.</summary>
/// <remarks>
/// New members may be added in minor versions as providers surface finer-grained failure signals. Consumers that
/// <see langword="switch"/> on this enum must always handle <see cref="Unknown"/> or the <see langword="default"/>
/// case, so a newly added member degrades to treating the failure as unknown rather than falling through unhandled.
/// </remarks>
public enum PushFailureKind
{
    /// <summary>The send succeeded without error.</summary>
    None = 0,

    /// <summary>
    /// The failure cause is unknown or unclassified. This includes timeouts and transport faults after the request
    /// may have left the process: the push may have been delivered, so a blind retry can deliver it twice.
    /// </summary>
    Unknown = 1,

    /// <summary>
    /// A pre-send transport fault (connection refused, DNS, TLS, open circuit, rate-limiter rejection) or an explicit
    /// temporary provider error (HTTP 5xx, FCM <c>INTERNAL</c>/<c>UNAVAILABLE</c>). Safe to retry.
    /// </summary>
    Transient = 2,

    /// <summary>The provider rejected the request due to rate limiting or throttling (HTTP 429, quota exceeded).</summary>
    RateLimited = 3,

    /// <summary>
    /// The device token or push subscription is invalid, expired, or unregistered. Do not retry; remove or correct the
    /// client identifier.
    /// </summary>
    InvalidToken = 4,

    /// <summary>Authentication or authorization with the provider failed (invalid key, certificate, or credentials).</summary>
    AuthFailure = 5,

    /// <summary>
    /// The provider rejected the sender or project configuration (topic mismatch, wrong environment, missing API
    /// permission). Permanent until configuration is fixed.
    /// </summary>
    Configuration = 6,

    /// <summary>The provider permanently rejected the message payload or headers (malformed request, payload too large).</summary>
    InvalidPayload = 7,
}

/// <summary>Specifies the delivery outcome status of a push notification.</summary>
/// <remarks>
/// Prefer the <see cref="PushNotificationResponse.IsSucceeded"/>, <see cref="PushNotificationResponse.IsFailed"/>,
/// and <see cref="PushNotificationResponse.IsUnregistered"/> helpers over switching on this enum directly.
/// <see cref="Unregistered"/> occupies the zero slot deliberately: it is the neutral "neither success nor
/// failure" outcome and the safest default. New members may be added in a future version, so consumers that
/// <see langword="switch"/> on this enum should include a <see langword="default"/> case.
/// </remarks>
public enum PushNotificationResponseStatus
{
    /// <summary>
    /// The client identifier is no longer valid, for example because the app was uninstalled or the identifier
    /// expired. The caller should remove it from their store. This is neither a success nor a failure.
    /// </summary>
    Unregistered = 0,

    /// <summary>The provider accepted the notification for delivery.</summary>
    Success = 1,

    /// <summary>The provider rejected the notification for a reason other than an unregistered identifier.</summary>
    Failure = 2,
}
