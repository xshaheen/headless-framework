// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Emails;

namespace Headless.Notifications;

/// <summary>Built-in channel sender that delivers <see cref="NotificationChannels.Email"/> notifications through <see cref="IEmailSender"/>.</summary>
internal sealed class EmailNotificationChannelSender(
    IEmailSender? defaultSender = null,
    IEmailSenderProvider? senderProvider = null
) : INotificationChannelSender
{
    public string Channel => NotificationChannels.Email;

    public async ValueTask<NotificationChannelSendResult> SendAsync(
        NotificationRenderContext context,
        RenderedNotification rendered,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(context);
        Argument.IsNotNull(rendered);

        if (rendered.Email is null)
        {
            return NotificationChannelSendResult.Fail(
                "MissingPayload",
                "Renderer returned no Email payload for the email channel."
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
                $"No {label} IEmailSender is registered for the email channel."
            );
        }

        try
        {
            rendered.Email.Validate();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return NotificationChannelSendResult.Fail("InvalidPayload", ex.Message);
        }

        var response = await sender.SendAsync(rendered.Email, cancellationToken).ConfigureAwait(false);

        return NotificationFailureClassifier.ClassifyEmail(response);
    }
}
