// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;

namespace Headless.Notifications;

/// <summary>The object kind the Notifications module shows, and how a send record reads as the shell's object.</summary>
internal static class NotificationsObjects
{
    /// <summary>One send-ledger row, identified by its GUID in hyphenated <c>D</c> format.</summary>
    public const string SendKind = "notification-send";

    public static ObjectRef Ref(Guid id) =>
        new()
        {
            Module = NotificationsDashboardOptions.ModuleId,
            Kind = SendKind,
            Id = id.ToString("D"),
        };

    /// <summary>The send as the shell's object search lists it: type, channel, recipient, and current send status.</summary>
    public static DashboardObject From(NotificationSendRecord record) =>
        new()
        {
            Target = Ref(record.Id),
            Title = $"{record.NotificationType} · {record.Channel} · {record.RecipientKind}:{record.RecipientId}",
            Status = record.SendStatus.ToString(),
        };
}
