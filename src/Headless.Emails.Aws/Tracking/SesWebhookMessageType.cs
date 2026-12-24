// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Emails.Aws.Tracking;

/// <summary>The kinds of message Amazon SNS posts to an HTTPS endpoint.</summary>
[PublicAPI]
public enum SesWebhookMessageType
{
    /// <summary>A message published to the topic. Amazon SES events arrive as this type.</summary>
    Notification = 0,

    /// <summary>
    /// The endpoint was subscribed and receives nothing else until
    /// <see cref="SesWebhookVerifier.ConfirmSubscriptionAsync"/> confirms it.
    /// </summary>
    SubscriptionConfirmation = 1,

    /// <summary>The endpoint was unsubscribed from the topic.</summary>
    UnsubscribeConfirmation = 2,
}
