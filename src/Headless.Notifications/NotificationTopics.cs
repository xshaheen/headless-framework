// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Headless.Notifications;

internal static class NotificationTopics
{
    public static readonly CommittedTopic<NotificationDispatchMessage> Dispatch = new(
        NotificationDispatchMessage.MessageName
    );

    public static readonly CommittedTopic<NotificationFailureMessage> DeliveryFailure = new(
        NotificationFailureMessage.MessageName
    );
}
