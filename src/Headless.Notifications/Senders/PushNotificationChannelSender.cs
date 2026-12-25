// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.PushNotifications;

namespace Headless.Notifications;

/// <summary>Built-in channel sender that delivers <see cref="NotificationChannels.Push"/> notifications through <see cref="IPushNotificationService"/>.</summary>
internal sealed class PushNotificationChannelSender(
    IPushNotificationService? defaultService = null,
    IPushNotificationServiceProvider? serviceProvider = null
) : INotificationChannelSender
{
    public string Channel => NotificationChannels.Push;

    public async ValueTask<NotificationChannelSendResult> SendAsync(
        NotificationRenderContext context,
        RenderedNotification rendered,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(context);
        Argument.IsNotNull(rendered);

        if (rendered.Push is null)
        {
            return NotificationChannelSendResult.Fail(
                "MissingPayload",
                "Renderer returned no Push payload for the push channel."
            );
        }

        var clientIdentifier = rendered.PushClientIdentifier ?? context.Destination?.PushToken;

        if (string.IsNullOrWhiteSpace(clientIdentifier))
        {
            return NotificationChannelSendResult.Fail(
                "InvalidToken",
                "No push client identifier was provided by the recipient resolver or renderer."
            );
        }

        var senderName = rendered.SenderName ?? context.SenderName;
        var service = !string.IsNullOrWhiteSpace(senderName)
            ? serviceProvider?.GetServiceOrNull(senderName)
            : defaultService;

        if (service is null)
        {
            var label = string.IsNullOrWhiteSpace(senderName) ? "default" : $"named '{senderName}'";

            return NotificationChannelSendResult.Fail(
                "SenderNotConfigured",
                $"No {label} IPushNotificationService is registered for the push channel."
            );
        }

        var response = await service
            .SendToDeviceAsync(clientIdentifier, rendered.Push, cancellationToken)
            .ConfigureAwait(false);

        return NotificationFailureClassifier.ClassifyPush(response);
    }
}
