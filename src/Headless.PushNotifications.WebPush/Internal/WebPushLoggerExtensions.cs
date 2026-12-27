// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;

namespace Headless.PushNotifications.WebPush.Internal;

// Never log endpoints, hosts, paths, subscription JSON, p256dh, auth, or VAPID keys: a push endpoint is a
// capability URL and the keys are secrets.
internal static partial class WebPushLoggerExtensions
{
    [LoggerMessage(
        EventId = 1,
        EventName = "WebPushSubscriptionUnregistered",
        Level = LogLevel.Information,
        Message = "WebPush: Push subscription is no longer registered (HTTP {StatusCode})."
    )]
    internal static partial void LogSubscriptionUnregistered(this ILogger logger, int statusCode);

    [LoggerMessage(
        EventId = 2,
        EventName = "WebPushNotificationRejected",
        Level = LogLevel.Warning,
        Message = "WebPush: Push service rejected notification with HTTP {StatusCode}."
    )]
    internal static partial void LogNotificationRejected(this ILogger logger, int statusCode);

    [LoggerMessage(
        EventId = 3,
        EventName = "WebPushSendFailed",
        Level = LogLevel.Error,
        Message = "WebPush: Failed to send notification ({ErrorKind})."
    )]
    internal static partial void LogSendFailed(this ILogger logger, string errorKind);

    [LoggerMessage(
        EventId = 4,
        EventName = "WebPushEndpointBlocked",
        Level = LogLevel.Warning,
        Message = "WebPush: Refused to send notification to a non-public endpoint."
    )]
    internal static partial void LogEndpointBlocked(this ILogger logger);
}
