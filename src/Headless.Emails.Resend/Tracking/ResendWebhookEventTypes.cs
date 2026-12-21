// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Emails.Resend.Tracking;

/// <summary>
/// The string values Resend uses for the <see cref="ResendWebhookEvent.EventType"/> (<c>type</c>) field
/// when publishing email lifecycle webhooks.
/// </summary>
[PublicAPI]
public static class ResendWebhookEventTypes
{
    /// <summary>The API request succeeded and Resend will attempt delivery to the recipient mail server.</summary>
    public const string EmailSent = "email.sent";

    /// <summary>Resend delivered the email to the recipient mail server.</summary>
    public const string EmailDelivered = "email.delivered";

    /// <summary>Temporary delivery delay (for example full inbox or transient recipient server issue).</summary>
    public const string EmailDeliveryDelayed = "email.delivery_delayed";

    /// <summary>The recipient marked the delivered email as spam.</summary>
    public const string EmailComplained = "email.complained";

    /// <summary>The recipient mail server permanently rejected the email.</summary>
    public const string EmailBounced = "email.bounced";

    /// <summary>The recipient opened the email.</summary>
    public const string EmailOpened = "email.opened";

    /// <summary>The recipient clicked a tracked link in the email.</summary>
    public const string EmailClicked = "email.clicked";

    /// <summary>The email failed to send (for example invalid recipient, domain issue, or quota limit).</summary>
    public const string EmailFailed = "email.failed";

    /// <summary>The email was scheduled for future delivery.</summary>
    public const string EmailScheduled = "email.scheduled";

    /// <summary>Sending was suppressed because the recipient is on a suppression list.</summary>
    public const string EmailSuppressed = "email.suppressed";

    /// <summary>An inbound email was received by Resend.</summary>
    public const string EmailReceived = "email.received";
}
