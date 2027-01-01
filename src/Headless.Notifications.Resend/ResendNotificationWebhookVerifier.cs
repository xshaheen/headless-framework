// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Emails.Resend.Tracking;
using Microsoft.Extensions.Options;

namespace Headless.Notifications.Resend;

/// <summary>Turns a verified Resend webhook event into a delivery status for one send.</summary>
internal sealed class ResendNotificationWebhookVerifier(
    IOptionsMonitor<ResendCallbackOptions> options,
    TimeProvider timeProvider
) : INotificationWebhookVerifier
{
    // Resend sends through Amazon SES and keeps its bounce types and subtypes.
    private const string _AutoReply = "AutoReply";
    private const string _PermanentBounce = "Permanent";

    public string Provider => SetupNotificationsResend.ProviderName;

    public string Channel => NotificationChannels.Email;

    public ValueTask<NotificationWebhookVerificationResult> VerifyAndParseAsync(
        NotificationCallbackRequest request,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(_VerifyAndParse(request));
    }

    private NotificationWebhookVerificationResult _VerifyAndParse(NotificationCallbackRequest request)
    {
        var body = Encoding.UTF8.GetString(request.RawBody.Span);
        var id = request.Headers.GetValueOrDefault(ResendWebhookVerifier.SvixIdHeader);
        var timestamp = request.Headers.GetValueOrDefault(ResendWebhookVerifier.SvixTimestampHeader);
        var signature = request.Headers.GetValueOrDefault(ResendWebhookVerifier.SvixSignatureHeader);
        var secret = options.CurrentValue.SigningSecret;

        if (
            !ResendWebhookVerifier.TryVerifyAndDeserialize(
                body,
                id,
                timestamp,
                signature,
                secret,
                out var webhookEvent,
                timeProvider: timeProvider
            )
        )
        {
            return ResendWebhookVerifier.Verify(body, id, timestamp, signature, secret, timeProvider: timeProvider)
                ? NotificationWebhookVerificationResult.MalformedPayload("The body is not a Resend event.")
                : NotificationWebhookVerificationResult.InvalidSignature(
                    "The Resend signature is missing, wrong, or too old."
                );
        }

        // An event without the tag belongs to an email sent outside notifications. It is accepted, because Resend
        // disables an endpoint that keeps failing.
        return
            webhookEvent.Data.Tags is { } tags
            && tags.TryGetValue(NotificationEmailTags.CallbackToken, out var token)
            && !string.IsNullOrEmpty(token)
            && _Read(webhookEvent) is var (status, failureCode)
            ? NotificationWebhookVerificationResult.Verified(
                new NotificationCallbackEvent
                {
                    CallbackToken = token,
                    ProviderMessageId = webhookEvent.Data.EmailId,
                    DeliveryStatus = status,
                    FailureCode = failureCode,
                    OccurredAt = webhookEvent.CreatedAt == default ? null : webhookEvent.CreatedAt,
                    IsPermanent =
                        status == NotificationDeliveryStatus.Bounced
                            ? webhookEvent.Data.Bounce?.Type is _PermanentBounce
                            : null,
                }
            )
            : NotificationWebhookVerificationResult.Verified();
    }

    private static (NotificationDeliveryStatus Status, string? FailureCode)? _Read(ResendWebhookEvent webhookEvent)
    {
        var data = webhookEvent.Data;

        return webhookEvent.EventType switch
        {
            ResendWebhookEventTypes.EmailScheduled => (NotificationDeliveryStatus.Queued, null),
            ResendWebhookEventTypes.EmailSent => (NotificationDeliveryStatus.Sent, null),
            ResendWebhookEventTypes.EmailDelivered => (NotificationDeliveryStatus.Delivered, null),
            ResendWebhookEventTypes.EmailOpened => (NotificationDeliveryStatus.Opened, null),
            ResendWebhookEventTypes.EmailClicked => (NotificationDeliveryStatus.Clicked, null),
            ResendWebhookEventTypes.EmailFailed => (NotificationDeliveryStatus.Failed, data.Failed?.Reason),
            ResendWebhookEventTypes.EmailSuppressed => (NotificationDeliveryStatus.Failed, data.Suppressed?.Type),

            // An out-of-office reply means the email arrived.
            ResendWebhookEventTypes.EmailBounced when data.Bounce?.SubType is _AutoReply => null,
            ResendWebhookEventTypes.EmailBounced => (
                NotificationDeliveryStatus.Bounced,
                _ReadBounceCode(data.Bounce?.Type, data.Bounce?.SubType)
            ),
            ResendWebhookEventTypes.EmailComplained => (NotificationDeliveryStatus.Complained, null),

            // email.delivery_delayed: Resend still tries, and a later event has the result.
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
