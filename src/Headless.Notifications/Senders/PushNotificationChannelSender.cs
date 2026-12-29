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

        if (_ValidatePushPayload(rendered.Push) is { } validationError)
        {
            return NotificationChannelSendResult.Fail("InvalidPayload", validationError);
        }

        var response = await service
            .SendToDeviceAsync(clientIdentifier, rendered.Push, cancellationToken)
            .ConfigureAwait(false);

        return NotificationFailureClassifier.ClassifyPush(response);
    }

    private static readonly TimeSpan _MaxPushTimeToLive = TimeSpan.FromDays(28);

    private static string? _ValidatePushPayload(PushNotificationRequest request)
    {
        if (request.Badge is < 0)
        {
            return "Push notification badge must be zero or positive.";
        }

        if (request.TimeToLive is { } timeToLive && (timeToLive < TimeSpan.Zero || timeToLive > _MaxPushTimeToLive))
        {
            return "Push notification time-to-live must be between zero and 28 days.";
        }

        if (request.Priority is { } priority && !Enum.IsDefined(priority))
        {
            return "Push notification priority is not a defined value.";
        }

        if (request.Sound is not null && string.IsNullOrWhiteSpace(request.Sound))
        {
            return "Push notification sound must not be empty or white space when specified.";
        }

        if (request.CollapseKey is not null && string.IsNullOrWhiteSpace(request.CollapseKey))
        {
            return "Push notification collapse key must not be empty or white space when specified.";
        }

        var isDataOnly = request.Title is null && request.Body is null;

        if (!isDataOnly)
        {
            if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Body))
            {
                return "Push notification requires both a non-empty title and body.";
            }

            return null;
        }

        if (request.Data is not { Count: > 0 })
        {
            return "A push notification needs a title and a body, or data for a data-only message.";
        }

        if (request.Badge is not null || request.Sound is not null)
        {
            return "A data-only push notification cannot set a badge or a sound.";
        }

        return null;
    }
}
