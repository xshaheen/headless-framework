// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization;
using Headless.Fencing;

#pragma warning disable MA0048 // A topic file: its types are peers with no main type, so the file is named for the topic.

namespace Headless.Notifications;

/// <summary>A possibly capped send count returned by the counts endpoint.</summary>
internal sealed record NotificationCountView(int Count, bool Capped)
{
    public static NotificationCountView From(NotificationLedgerCount count) => new(count.Count, count.Capped);
}

/// <summary>Per-status send-ledger counts matching a query.</summary>
internal sealed record NotificationCountsView(
    NotificationCountView Pending,
    NotificationCountView Sent,
    NotificationCountView Retrying,
    NotificationCountView Failed,
    NotificationCountView Unknown,
    NotificationCountView Denied,
    NotificationCountView Cancelled,
    NotificationCountView Total
)
{
    public static NotificationCountsView From(NotificationLedgerCounts counts) =>
        new(
            NotificationCountView.From(counts.Pending),
            NotificationCountView.From(counts.Sent),
            NotificationCountView.From(counts.Retrying),
            NotificationCountView.From(counts.Failed),
            NotificationCountView.From(counts.Unknown),
            NotificationCountView.From(counts.Denied),
            NotificationCountView.From(counts.Cancelled),
            NotificationCountView.From(counts.Total)
        );
}

/// <summary>
/// One send-ledger row projected for the dashboard. Never exposes <see cref="NotificationSendRecord.CallbackToken"/>,
/// which is a bearer-like callback correlation secret; only reports <paramref name="HasCallbackToken"/>.
/// </summary>
internal sealed record NotificationSendView(
    string Id,
    string TenantId,
    bool IsHost,
    string EventId,
    string NotificationType,
    string TemplateCode,
    string Channel,
    string RecipientKind,
    string RecipientId,
    string? Locale,
    string? SenderName,
    bool IsCritical,
    NotificationSendStatus SendStatus,
    NotificationDeliveryStatus DeliveryStatus,
    string? DenialReason,
    string? ProviderMessageId,
    bool HasCallbackToken,
    string? FailureKind,
    string? FailureError,
    string? FailureCode,
    string? DeliveryFailureCode,
    string? ReferenceKind,
    string? ReferenceId,
    int AttemptCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset DueAt,
    DateTimeOffset? SentAt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset? LastCallbackAt,
    DateTimeOffset? ExpiresAt,
    long LeaseGeneration,
    RowLeaseState LeaseState,
    DateTimeOffset? LeaseExpiresAt,
    string? LeaseHolder,
    int LeaseTakeoverCount
)
{
    public static NotificationSendView From(NotificationSendRecord record) =>
        new(
            record.Id.ToString("D"),
            record.TenantId,
            record.TenantId.Length == 0,
            record.EventId,
            record.NotificationType,
            record.TemplateCode,
            record.Channel,
            record.RecipientKind,
            record.RecipientId,
            record.Locale,
            record.SenderName,
            record.IsCritical,
            record.SendStatus,
            record.DeliveryStatus,
            record.DenialReason,
            record.ProviderMessageId,
            HasCallbackToken: !string.IsNullOrEmpty(record.CallbackToken),
            record.FailureKind,
            record.FailureError,
            record.FailureCode,
            record.DeliveryFailureCode,
            record.Reference?.Kind,
            record.Reference?.Id,
            record.AttemptCount,
            record.CreatedAt,
            record.UpdatedAt,
            record.DueAt,
            record.SentAt,
            record.DeliveredAt,
            record.LastCallbackAt,
            record.ExpiresAt,
            record.LeaseGeneration,
            record.LeaseState,
            record.LeaseExpiresAt,
            record.LeaseHolder,
            record.LeaseTakeoverCount
        );
}

/// <summary>One keyset page of send-ledger records.</summary>
/// <param name="NextCursor">The cursor of the next page, or <see langword="null"/> on the last page.</param>
internal sealed record NotificationSendList(IReadOnlyList<NotificationSendView> Items, string? NextCursor);

/// <summary>The serializer for every Notifications module response, generated so no response reflects at run time.</summary>
/// <remarks>Nulls are written so the view distinguishes an absent optional field from a missing JSON property.</remarks>
[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never
)]
[JsonSerializable(typeof(NotificationCountsView))]
[JsonSerializable(typeof(NotificationSendView))]
[JsonSerializable(typeof(NotificationSendList))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class NotificationsDashboardJsonContext : JsonSerializerContext;
