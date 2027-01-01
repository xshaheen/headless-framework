// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Notifications;

/// <summary>Executes delivery for one channel (Email, SMS, Push, or a custom application channel).</summary>
public interface INotificationChannelSender
{
    /// <summary>Gets the channel identifier handled by this sender (for example <see cref="NotificationChannels.Email"/>).</summary>
    string Channel { get; }

    /// <summary>Sends the rendered notification through the underlying provider and classifies the outcome.</summary>
    /// <param name="context">The send context.</param>
    /// <param name="rendered">The rendered payload produced by <see cref="INotificationRenderer"/>.</param>
    /// <param name="cancellationToken">Token used to cancel the provider call.</param>
    /// <returns>The classified attempt outcome.</returns>
    ValueTask<NotificationChannelSendResult> SendAsync(
        NotificationRenderContext context,
        RenderedNotification rendered,
        CancellationToken cancellationToken
    );
}

/// <summary>The classified outcome of one provider send attempt.</summary>
#pragma warning disable CA1008 // Every send attempt produces one of these outcomes; zero is intentionally invalid so default(T) cannot pass as Sent.
public enum NotificationChannelSendOutcome
#pragma warning restore CA1008
{
    /// <summary>The provider accepted the notification.</summary>
    Sent = 1,

    /// <summary>
    /// A pre-send or explicitly retryable failure occurred and the provider did not accept the message. Safe to retry.
    /// </summary>
    Retrying = 2,

    /// <summary>A permanent failure occurred (invalid recipient, auth, config, rejected payload). Never retry.</summary>
    Failed = 3,

    /// <summary>
    /// An ambiguous failure occurred after the request may have left the process (timeout, mid-flight cancellation,
    /// unknown transport fault). Never retry automatically.
    /// </summary>
    Unknown = 4,

    /// <summary>
    /// The send was stopped before the provider call because the policy, the recipient, or the destination no longer
    /// allows it. Terminal, and recorded as <see cref="NotificationSendStatus.Denied"/>.
    /// </summary>
    Denied = 5,
}

/// <summary>The classified result returned by an <see cref="INotificationChannelSender"/>.</summary>
public sealed record NotificationChannelSendResult
{
    private NotificationChannelSendResult() { }

    /// <summary>Gets the classified attempt outcome.</summary>
    public required NotificationChannelSendOutcome Outcome { get; init; }

    /// <summary>Gets the provider-assigned message identifier on <see cref="NotificationChannelSendOutcome.Sent"/>, when available.</summary>
    public string? ProviderMessageId { get; init; }

    /// <summary>
    /// Gets the classified failure kind when the attempt did not succeed. It is stored in the ledger and tags the
    /// attempt metric, so pick it from a small fixed set of names and never put an address here. The metric records a
    /// value that is not a name (letters, digits, and <c>_ . -</c>, starting with a letter) as <c>other</c>.
    /// </summary>
    public string? FailureKind { get; init; }

    /// <summary>
    /// Gets the provider's error code when it reported one. It is stored when it has at most 128 characters and holds
    /// only ASCII letters, digits, and <c>_ . : -</c>; any other value is dropped. Never put an address here.
    /// </summary>
    public string? FailureCode { get; init; }

    /// <summary>
    /// Gets the failure summary when the attempt did not succeed. It is stored in the ledger as it is, so it must not
    /// hold an address, a phone number, or text copied from a provider. Put provider text in
    /// <see cref="ProviderErrorText"/> instead.
    /// </summary>
    public string? FailureError { get; init; }

    /// <summary>
    /// Gets the provider's own error text, which can repeat the address or phone number it rejected. It is discarded
    /// before the ledger and <see cref="INotificationSendObserver"/> see the result, unless
    /// <c>NotificationsOptions.StoreProviderErrorText</c> is set, which stores it as the <see cref="FailureError"/>.
    /// </summary>
    public string? ProviderErrorText { get; init; }

    /// <summary>
    /// Gets how long the provider asked to wait before the next attempt, or <see langword="null"/> when it did not say.
    /// Read only on <see cref="NotificationChannelSendOutcome.Retrying"/>: the next attempt starts no earlier, up to the
    /// longest delay of the delivery's failure policy, half of <c>NotificationsOptions.AbandonmentTimeout</c>, and half of
    /// the time left before the send expires.
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>Gets why the send was stopped on <see cref="NotificationChannelSendOutcome.Denied"/>.</summary>
    public string? DenialReason { get; init; }

    /// <summary>
    /// Gets a value indicating whether the target push token or subscription was reported unregistered by the provider.
    /// </summary>
    public bool IsUnregisteredToken { get; init; }

    /// <summary>Creates a successful send result.</summary>
    public static NotificationChannelSendResult Sent(string? providerMessageId = null)
    {
        return new NotificationChannelSendResult
        {
            Outcome = NotificationChannelSendOutcome.Sent,
            ProviderMessageId = string.IsNullOrWhiteSpace(providerMessageId) ? null : providerMessageId,
        };
    }

    /// <summary>Creates a retryable send result (safe to re-attempt).</summary>
    public static NotificationChannelSendResult Retry(
        string failureKind,
        string failureError,
        string? failureCode = null,
        string? providerErrorText = null
    )
    {
        Argument.IsNotNullOrWhiteSpace(failureKind);
        Argument.IsNotNullOrWhiteSpace(failureError);

        return new NotificationChannelSendResult
        {
            Outcome = NotificationChannelSendOutcome.Retrying,
            FailureKind = failureKind,
            FailureError = failureError,
            FailureCode = failureCode,
            ProviderErrorText = providerErrorText,
        };
    }

    /// <summary>Creates a permanent failure result.</summary>
    public static NotificationChannelSendResult Fail(
        string failureKind,
        string failureError,
        bool isUnregisteredToken = false,
        string? failureCode = null,
        string? providerErrorText = null
    )
    {
        Argument.IsNotNullOrWhiteSpace(failureKind);
        Argument.IsNotNullOrWhiteSpace(failureError);

        return new NotificationChannelSendResult
        {
            Outcome = NotificationChannelSendOutcome.Failed,
            FailureKind = failureKind,
            FailureError = failureError,
            FailureCode = failureCode,
            ProviderErrorText = providerErrorText,
            IsUnregisteredToken = isUnregisteredToken,
        };
    }

    /// <summary>Creates a result that stops the send without calling the provider, recording <paramref name="reason"/>.</summary>
    public static NotificationChannelSendResult Deny(string reason)
    {
        Argument.IsNotNullOrWhiteSpace(reason);

        return new NotificationChannelSendResult
        {
            Outcome = NotificationChannelSendOutcome.Denied,
            DenialReason = reason,
        };
    }

    /// <summary>Creates an ambiguous unknown-outcome result that must never be auto-retried.</summary>
    public static NotificationChannelSendResult Unknown(
        string failureKind,
        string failureError,
        string? failureCode = null,
        string? providerErrorText = null
    )
    {
        Argument.IsNotNullOrWhiteSpace(failureKind);
        Argument.IsNotNullOrWhiteSpace(failureError);

        return new NotificationChannelSendResult
        {
            Outcome = NotificationChannelSendOutcome.Unknown,
            FailureKind = failureKind,
            FailureError = failureError,
            FailureCode = failureCode,
            ProviderErrorText = providerErrorText,
        };
    }
}
