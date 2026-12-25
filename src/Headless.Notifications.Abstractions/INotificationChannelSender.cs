// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Notifications;

/// <summary>Executes delivery for one channel (Email, SMS, Push, or a custom application channel).</summary>
[PublicAPI]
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
[PublicAPI]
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
[PublicAPI]
public sealed record NotificationChannelSendResult
{
    private NotificationChannelSendResult() { }

    /// <summary>Gets the classified attempt outcome.</summary>
    public required NotificationChannelSendOutcome Outcome { get; init; }

    /// <summary>Gets the provider-assigned message identifier on <see cref="NotificationChannelSendOutcome.Sent"/>, when available.</summary>
    public string? ProviderMessageId { get; init; }

    /// <summary>Gets the classified failure kind tag when the attempt did not succeed.</summary>
    public string? FailureKind { get; init; }

    /// <summary>Gets the failure summary when the attempt did not succeed.</summary>
    public string? FailureError { get; init; }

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
    public static NotificationChannelSendResult Retry(string failureKind, string failureError)
    {
        Argument.IsNotNullOrWhiteSpace(failureKind);
        Argument.IsNotNullOrWhiteSpace(failureError);

        return new NotificationChannelSendResult
        {
            Outcome = NotificationChannelSendOutcome.Retrying,
            FailureKind = failureKind,
            FailureError = failureError,
        };
    }

    /// <summary>Creates a permanent failure result.</summary>
    public static NotificationChannelSendResult Fail(
        string failureKind,
        string failureError,
        bool isUnregisteredToken = false
    )
    {
        Argument.IsNotNullOrWhiteSpace(failureKind);
        Argument.IsNotNullOrWhiteSpace(failureError);

        return new NotificationChannelSendResult
        {
            Outcome = NotificationChannelSendOutcome.Failed,
            FailureKind = failureKind,
            FailureError = failureError,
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
    public static NotificationChannelSendResult Unknown(string failureKind, string failureError)
    {
        Argument.IsNotNullOrWhiteSpace(failureKind);
        Argument.IsNotNullOrWhiteSpace(failureError);

        return new NotificationChannelSendResult
        {
            Outcome = NotificationChannelSendOutcome.Unknown,
            FailureKind = failureKind,
            FailureError = failureError,
        };
    }
}
