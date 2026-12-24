// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Emails.Aws.Tracking;

/// <summary>
/// An authentic message of a configured topic. Only <see cref="SesWebhookVerifier"/> creates one, so holding an
/// instance means the signature was valid.
/// </summary>
[PublicAPI]
public sealed class SesWebhookMessage
{
    internal SesWebhookMessage() { }

    /// <summary>Gets the kind of message.</summary>
    public required SesWebhookMessageType Type { get; init; }

    /// <summary>
    /// Gets the Amazon SNS message id. SNS delivers at least once and keeps the id across retries, so use it to skip
    /// a message you already handled.
    /// </summary>
    public required string MessageId { get; init; }

    /// <summary>Gets the ARN of the topic that sent the message, one of <see cref="SesWebhookOptions.TopicArns"/>.</summary>
    public required string TopicArn { get; init; }

    /// <summary>Gets when the message was published. A retried delivery keeps the original time.</summary>
    public required DateTimeOffset PublishedAt { get; init; }

    /// <summary>
    /// Gets the signed text of a <see cref="SesWebhookMessageType.Notification"/>, or <see langword="null"/> for the
    /// other types. An SES event's text contains recipient addresses, so do not log it.
    /// </summary>
    public string? Body { get; init; }

    /// <summary>
    /// Gets the SES event, or <see langword="null"/> when <see cref="Body"/> is not an SES event record: another
    /// type of message, the test message SES publishes when the topic is added as an event destination, or an
    /// identity feedback notification, which has <c>notificationType</c> instead of <c>eventType</c>. Answer 2xx to
    /// such a message, because delivering it again cannot change it.
    /// </summary>
    public EmailTrackingNotification? Notification { get; init; }

    // Whoever holds this URL can confirm the subscription, so it stays out of the public surface.
    internal Uri? SubscribeUrl { get; init; }
}
