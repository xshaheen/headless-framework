// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms.Twilio;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Notifications.Twilio;

/// <summary>Turns a verified Twilio status callback into a delivery status for one send.</summary>
internal sealed class TwilioNotificationWebhookVerifier(
    IServiceProvider services,
    IEnumerable<TwilioCallbackSender> senders
) : INotificationWebhookVerifier
{
    public string Provider => SetupNotificationsTwilio.ProviderName;

    public string Channel => NotificationChannels.Sms;

    public ValueTask<NotificationWebhookVerificationResult> VerifyAndParseAsync(
        NotificationCallbackRequest request,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(_VerifyAndParse(request));
    }

    public static ITwilioWebhookValidator? FindValidator(IServiceProvider services, string? senderName)
    {
        return senderName is null
            ? services.GetService<ITwilioWebhookValidator>()
            : services.GetKeyedService<ITwilioWebhookValidator>(senderName);
    }

    private NotificationWebhookVerificationResult _VerifyAndParse(NotificationCallbackRequest request)
    {
        var form = request.FormParameters ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var signature = request.Headers.GetValueOrDefault(TwilioWebhookValidator.SignatureHeaderName);

        // Each sender can have its own account and callback URL, and the request does not say which one signed it.
        if (
            !senders.Any(sender =>
                FindValidator(services, sender.Name)?.Validate(request.RawQueryString, form, signature) == true
            )
        )
        {
            return NotificationWebhookVerificationResult.InvalidSignature("The Twilio signature is missing or wrong.");
        }

        if (form.GetValueOrDefault("MessageSid") is not { Length: > 0 } messageSid)
        {
            return NotificationWebhookVerificationResult.MalformedPayload("The callback has no MessageSid.");
        }

        if (_ReadStatus(form) is not { } status)
        {
            return NotificationWebhookVerificationResult.Verified();
        }

        return NotificationWebhookVerificationResult.Verified(
            new NotificationCallbackEvent
            {
                CallbackToken = _FindSignedToken(request),
                ProviderMessageId = messageSid,
                DeliveryStatus = status,
                FailureCode = status is NotificationDeliveryStatus.Failed ? form.GetValueOrDefault("ErrorCode") : null,
            }
        );
    }

    // The signature covers the configured URL and the query, not the path of this request. A token from a route value
    // is unsigned, so a replayed callback could name any send with it.
    private static string? _FindSignedToken(NotificationCallbackRequest request)
    {
        return
            request.CallbackToken is { Length: > 0 } token
            && request.QueryParameters?.Values.Contains(token, StringComparer.Ordinal) == true
            ? token
            : null;
    }

    private static NotificationDeliveryStatus? _ReadStatus(IReadOnlyDictionary<string, string> form)
    {
        // WhatsApp and RCS report a read message in EventType.
        if (string.Equals(form.GetValueOrDefault("EventType"), "READ", StringComparison.OrdinalIgnoreCase))
        {
            return NotificationDeliveryStatus.Opened;
        }

        return form.GetValueOrDefault("MessageStatus") switch
        {
            "accepted" or "scheduled" or "queued" or "sending" => NotificationDeliveryStatus.Queued,
            "sent" => NotificationDeliveryStatus.Sent,
            "delivered" => NotificationDeliveryStatus.Delivered,
            "read" => NotificationDeliveryStatus.Opened,
            "undelivered" or "failed" or "canceled" => NotificationDeliveryStatus.Failed,
            _ => null,
        };
    }
}
