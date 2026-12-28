// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Sms;

namespace Headless.Notifications;

/// <summary>Built-in channel sender that delivers <see cref="NotificationChannels.Sms"/> notifications through <see cref="ISmsSender"/>.</summary>
internal sealed class SmsNotificationChannelSender(
    ISmsSender? defaultSender = null,
    ISmsSenderProvider? senderProvider = null
) : INotificationChannelSender
{
    public string Channel => NotificationChannels.Sms;

    public async ValueTask<NotificationChannelSendResult> SendAsync(
        NotificationRenderContext context,
        RenderedNotification rendered,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(context);
        Argument.IsNotNull(rendered);

        if (rendered.Sms is null)
        {
            return NotificationChannelSendResult.Fail(
                "MissingPayload",
                "Renderer returned no Sms payload for the sms channel."
            );
        }

        var senderName = rendered.SenderName ?? context.SenderName;
        var sender = !string.IsNullOrWhiteSpace(senderName)
            ? senderProvider?.GetSenderOrNull(senderName)
            : defaultSender;

        if (sender is null)
        {
            var label = string.IsNullOrWhiteSpace(senderName) ? "default" : $"named '{senderName}'";

            return NotificationChannelSendResult.Fail(
                "SenderNotConfigured",
                $"No {label} ISmsSender is registered for the sms channel."
            );
        }

        if (rendered.Sms.Destination is null)
        {
            return NotificationChannelSendResult.Fail("InvalidPayload", "SMS request destination must not be null.");
        }

        if (string.IsNullOrEmpty(rendered.Sms.Text))
        {
            return NotificationChannelSendResult.Fail("InvalidPayload", "SMS request text must not be null or empty.");
        }

        // Stamp the callback token onto MessageId when unset so SMS providers such as Twilio automatically append it
        // to their configured StatusCallbackUrl query parameter.
        var smsRequest =
            string.IsNullOrWhiteSpace(rendered.Sms.MessageId) && !string.IsNullOrWhiteSpace(context.CallbackToken)
                ? new SendSingleSmsRequest
                {
                    MessageId = context.CallbackToken,
                    Destination = rendered.Sms.Destination,
                    Text = rendered.Sms.Text,
                    Properties = rendered.Sms.Properties,
                }
                : rendered.Sms;

        var response = await sender.SendAsync(smsRequest, cancellationToken).ConfigureAwait(false);

        return NotificationFailureClassifier.ClassifySms(response);
    }
}
