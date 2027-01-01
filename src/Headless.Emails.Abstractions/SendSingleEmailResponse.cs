// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Emails;

/// <summary>Represents the outcome of an email delivery attempt.</summary>
/// <remarks>
/// Delivery problems are reported through this response rather than thrown: every provider-side rejection or
/// transport fault produces a failed response carrying a human-readable <see cref="FailureError"/>. A failed
/// response always carries a non-null <see cref="FailureError"/>. Implementations throw only for cancellation
/// and argument validation. A successful send may carry a provider-assigned <see cref="ProviderMessageId"/>
/// when the backend returns one, such as the SES message identifier, the Azure Communication Services
/// operation identifier, or the SMTP server's final response.
/// </remarks>
[MustUse("check Success or FailureError")]
public sealed class SendSingleEmailResponse
{
    private SendSingleEmailResponse() { }

    /// <summary>
    /// Gets a value indicating whether the provider accepted the message for delivery. When
    /// <see langword="false"/>, <see cref="FailureError"/> is guaranteed to be non-null.
    /// </summary>
    [MemberNotNullWhen(false, nameof(FailureError))]
    public bool Success { get; private init; }

    /// <summary>
    /// Gets the provider-assigned identifier for an accepted message when the backend returns one. May be
    /// <see langword="null"/> on success when the provider does not expose an identifier.
    /// </summary>
    public string? ProviderMessageId { get; private init; }

    /// <summary>
    /// Gets a human-readable description of why the send failed. Non-null whenever <see cref="Success"/>
    /// is <see langword="false"/>.
    /// </summary>
    public string? FailureError { get; private init; }

    /// <summary>
    /// Classifies why the send failed, to inform retry and provider-routing decisions. Always
    /// <see cref="EmailFailureKind.None"/> when <see cref="Success"/> is <see langword="true"/>.
    /// </summary>
    public EmailFailureKind FailureKind { get; private init; }

    /// <summary>
    /// Gets the provider's own error code for the failure (for example <c>MessageRejected</c> or <c>550</c>), or
    /// <see langword="null"/> when the provider reported none. It is an identifier that can be stored and grouped by:
    /// unlike <see cref="FailureError"/>, it never carries an address or other free text.
    /// </summary>
    public string? FailureCode { get; private init; }

    /// <summary>
    /// Gets the provider-advised delay before retrying a rate-limited or temporarily unavailable send
    /// (for example from an HTTP <c>Retry-After</c> header), when available. Always <see langword="null"/>
    /// when <see cref="Success"/> is <see langword="true"/> or the provider did not supply a delay.
    /// </summary>
    public TimeSpan? RetryAfter { get; private init; }

    /// <summary>Creates a response representing a successful delivery attempt.</summary>
    /// <param name="providerMessageId">The provider-assigned message identifier, when available.</param>
    /// <returns>A successful <see cref="SendSingleEmailResponse"/> instance.</returns>
    public static SendSingleEmailResponse Succeeded(string? providerMessageId = null)
    {
        return new() { Success = true, ProviderMessageId = providerMessageId };
    }

    /// <summary>Creates a response representing a failed delivery attempt.</summary>
    /// <param name="failureError">The human-readable failure reason.</param>
    /// <param name="failureKind">The failure classification. Defaults to <see cref="EmailFailureKind.Unknown"/>.</param>
    /// <param name="retryAfter">Optional provider-advised retry delay (must not be negative).</param>
    /// <param name="failureCode">
    /// The provider's machine-readable error code, read from a typed field and never parsed from text, when it has one.
    /// </param>
    /// <returns>A failed <see cref="SendSingleEmailResponse"/> instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="failureError"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="failureError"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="retryAfter"/> is negative.</exception>
    public static SendSingleEmailResponse Failed(
        string failureError,
        EmailFailureKind failureKind = EmailFailureKind.Unknown,
        TimeSpan? retryAfter = null,
        string? failureCode = null
    )
    {
        if (retryAfter < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retryAfter), retryAfter, "RetryAfter must not be negative.");
        }

        return new()
        {
            Success = false,
            FailureError = Argument.IsNotNullOrEmpty(failureError),
            FailureKind = failureKind,
            FailureCode = failureCode,
            RetryAfter = retryAfter,
        };
    }

    /// <summary>
    /// Creates a failed response from a caught exception, surfacing the exception's message and falling back
    /// to the exception type name when the message is empty, so the non-empty-message guarantee of
    /// <see cref="Failed(string, EmailFailureKind, TimeSpan?, string?)"/> always holds.
    /// </summary>
    /// <param name="exception">The caught exception.</param>
    /// <param name="failureKind">
    /// The failure classification derived from the provider's own contract or <c>EmailFailureKinds.FromException</c>.
    /// Defaults to <see cref="EmailFailureKind.Unknown"/>.
    /// </param>
    /// <param name="retryAfter">Optional provider-advised retry delay (must not be negative).</param>
    /// <param name="failureCode">
    /// The provider's machine-readable error code, read from a typed field and never parsed from text, when it has one.
    /// </param>
    /// <returns>A failed <see cref="SendSingleEmailResponse"/> instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="exception"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="retryAfter"/> is negative.</exception>
    public static SendSingleEmailResponse FromException(
        Exception exception,
        EmailFailureKind failureKind = EmailFailureKind.Unknown,
        TimeSpan? retryAfter = null,
        string? failureCode = null
    )
    {
        Argument.IsNotNull(exception);

        var message = string.IsNullOrWhiteSpace(exception.Message) ? exception.GetType().Name : exception.Message;

        return Failed(message, failureKind, retryAfter, failureCode);
    }
}

/// <summary>Classifies why an email send failed, to inform retry and provider-routing decisions.</summary>
/// <remarks>
/// New members may be added in minor versions as providers surface finer-grained failure signals. Consumers that
/// <see langword="switch"/> on this enum must always handle <see cref="Unknown"/> or the <see langword="default"/>
/// case, so a newly added member degrades to treating the failure as unknown rather than falling through unhandled.
/// </remarks>
public enum EmailFailureKind
{
    /// <summary>The send succeeded without error.</summary>
    None = 0,

    /// <summary>
    /// The failure cause is unknown or unclassified. This includes timeouts and resets after the request was sent: the
    /// message may have been delivered, so a blind retry can send it twice.
    /// </summary>
    Unknown = 1,

    /// <summary>
    /// A transport fault before the request reached the provider, or an explicit temporary refusal (such as an SMTP
    /// 4xx reply or HTTP 503). The message was not accepted, so a retry is safe and may succeed.
    /// </summary>
    Transient = 2,

    /// <summary>The provider rejected the request due to rate limiting or throttling.</summary>
    RateLimited = 3,

    /// <summary>A recipient address is invalid, unreachable, suppressed, or rejected by the provider.</summary>
    InvalidRecipient = 4,

    /// <summary>Authentication or authorization with the provider failed.</summary>
    AuthFailure = 5,

    /// <summary>The provider account or sending quota has been exceeded or suspended.</summary>
    QuotaExceeded = 6,

    /// <summary>The provider permanently rejected the message content, sender, or configuration.</summary>
    MessageRejected = 7,
}
