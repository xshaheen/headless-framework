// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Emails.Aws.Tracking;

namespace Headless.Notifications.Ses;

/// <summary>Turns a verified Amazon SES event, posted by Amazon SNS, into a delivery status for one send.</summary>
internal sealed class SesNotificationWebhookVerifier(SesWebhookVerifier verifier) : INotificationWebhookVerifier
{
    public string Provider => SetupNotificationsSes.ProviderName;

    public string Channel => NotificationChannels.Email;

    public async ValueTask<NotificationWebhookVerificationResult> VerifyAndParseAsync(
        NotificationCallbackRequest request,
        CancellationToken cancellationToken
    )
    {
        var body = Encoding.UTF8.GetString(request.RawBody.Span);
        var verification = await verifier.VerifyAsync(body, cancellationToken).ConfigureAwait(false);

        if (verification.Status is SesWebhookStatus.CertificateUnavailable)
        {
            return NotificationWebhookVerificationResult.Unavailable("The SNS signing certificate is unavailable.");
        }

        if (verification.Message is not { } message)
        {
            return verification.RefusalReason is SesWebhookRefusalReason.MalformedMessage
                ? NotificationWebhookVerificationResult.MalformedPayload("The body is not an SNS message.")
                : NotificationWebhookVerificationResult.InvalidSignature(
                    $"The SNS message was refused: {verification.RefusalReason}."
                );
        }

        if (message.Type is SesWebhookMessageType.SubscriptionConfirmation)
        {
            return await verifier.ConfirmSubscriptionAsync(message, cancellationToken).ConfigureAwait(false)
                ? NotificationWebhookVerificationResult.Verified()
                : NotificationWebhookVerificationResult.Unavailable("SNS did not confirm the subscription.");
        }

        // An event without the tag belongs to an email sent outside notifications. SNS does not retry a 404, but
        // accepting the event keeps it out of the topic's failed deliveries.
        return
            message.Notification is { } notification
            && _FindToken(notification) is { } token
            && _Read(notification) is var (status, failureCode, occurredAt)
            ? NotificationWebhookVerificationResult.Verified(
                new NotificationCallbackEvent
                {
                    CallbackToken = token,
                    ProviderMessageId = notification.Mail.MessageId,
                    DeliveryStatus = status,
                    FailureCode = failureCode,
                    OccurredAt = occurredAt == default ? message.PublishedAt : occurredAt,
                    // SES calls a bounce it cannot classify Undetermined, which is no reason to drop an address.
                    IsPermanent =
                        status == NotificationDeliveryStatus.Bounced
                            ? notification.Bounce?.BounceType is BounceTypes.Permanent
                            : null,
                }
            )
            : NotificationWebhookVerificationResult.Verified();
    }

    private static string? _FindToken(EmailTrackingNotification notification)
    {
        return
            notification.Mail?.Tags is { } tags
            && tags.TryGetValue(NotificationEmailTags.CallbackToken, out var values)
            && values is [{ Length: > 0 } token, ..]
            ? token
            : null;
    }

    private static (NotificationDeliveryStatus Status, string? FailureCode, DateTimeOffset OccurredAt)? _Read(
        EmailTrackingNotification notification
    )
    {
        return notification.EventType switch
        {
            EmailEventTypes.Send => (NotificationDeliveryStatus.Sent, null, default),
            EmailEventTypes.Delivery => (
                NotificationDeliveryStatus.Delivered,
                null,
                notification.Delivery?.Timestamp ?? default
            ),
            EmailEventTypes.Open => (NotificationDeliveryStatus.Opened, null, notification.Open?.Timestamp ?? default),
            EmailEventTypes.Click => (
                NotificationDeliveryStatus.Clicked,
                null,
                notification.Click?.Timestamp ?? default
            ),
            EmailEventTypes.Reject => (NotificationDeliveryStatus.Failed, "Reject", default),
            EmailEventTypes.RenderingFailure => (NotificationDeliveryStatus.Failed, "RenderingFailure", default),

            // An out-of-office reply means the email arrived.
            EmailEventTypes.Bounce when notification.Bounce?.BounceSubType is BounceSubTypes.AutoReply => null,
            EmailEventTypes.Bounce => (
                NotificationDeliveryStatus.Bounced,
                _ReadBounceCode(notification.Bounce?.BounceType, notification.Bounce?.BounceSubType),
                notification.Bounce?.Timestamp ?? default
            ),

            // The recipient moved the email out of the spam folder.
            EmailEventTypes.Complaint
                when notification.Complaint?.ComplaintFeedbackType is ComplaintFeedbackTypes.NotSpam => null,
            EmailEventTypes.Complaint => (
                NotificationDeliveryStatus.Complained,
                notification.Complaint?.ComplaintSubType ?? notification.Complaint?.ComplaintFeedbackType,
                notification.Complaint?.Timestamp ?? default
            ),

            // DeliveryDelay: SES still tries, and a later event has the result.
            _ => null,
        };
    }

    private static string? _ReadBounceCode(string? type, string? subType)
    {
        if (string.IsNullOrEmpty(subType))
        {
            return type;
        }

        return string.IsNullOrEmpty(type) ? subType : $"{type}.{subType}";
    }
}
