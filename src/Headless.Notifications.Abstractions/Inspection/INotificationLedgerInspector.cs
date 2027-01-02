// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Fencing;

namespace Headless.Notifications;

/// <summary>
/// Read-only inspection surface over the notification send ledger for operator views, admin endpoints, and tests.
/// </summary>
public interface INotificationLedgerInspector
{
    /// <summary>Reads a single send-ledger row by its <paramref name="id"/>, or <see langword="null"/> if absent.</summary>
    ValueTask<NotificationSendRecord?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a single send-ledger row by its natural unique key, or <see langword="null"/> if absent.
    /// Pass <see langword="null"/> for <paramref name="tenantId"/> to query the host scope.
    /// </summary>
    ValueTask<NotificationSendRecord?> GetByKeyAsync(
        string? tenantId,
        string eventId,
        string channel,
        string recipientKind,
        string recipientId,
        CancellationToken cancellationToken = default
    );

    /// <summary>Lists matching send-ledger rows in <c>(CreatedAt DESC, Id DESC)</c> order with keyset paging.</summary>
    ValueTask<NotificationLedgerPage> ListAsync(
        NotificationLedgerQuery query,
        NotificationLedgerPosition? after = null,
        int pageSize = 50,
        CancellationToken cancellationToken = default
    );

    /// <summary>Counts matching send-ledger rows grouped by <see cref="NotificationSendStatus"/>.</summary>
    ValueTask<NotificationLedgerCounts> CountAsync(
        NotificationLedgerQuery query,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Read-only snapshot of one persisted send-ledger row.</summary>
public sealed record NotificationSendRecord
{
    /// <summary>Gets the unique identifier of the send-ledger row.</summary>
    public required Guid Id { get; init; }

    /// <summary>Gets the tenant identifier (empty string for host scope).</summary>
    public required string TenantId { get; init; }

    /// <summary>Gets the logical event identifier.</summary>
    public required string EventId { get; init; }

    /// <summary>Gets the notification type identifier.</summary>
    public required string NotificationType { get; init; }

    /// <summary>Gets the template code.</summary>
    public required string TemplateCode { get; init; }

    /// <summary>Gets the target channel identifier.</summary>
    public required string Channel { get; init; }

    /// <summary>Gets the recipient kind.</summary>
    public required string RecipientKind { get; init; }

    /// <summary>Gets the recipient identifier.</summary>
    public required string RecipientId { get; init; }

    /// <summary>Gets the resolved BCP-47 locale tag recorded for this send, when available.</summary>
    public string? Locale { get; init; }

    /// <summary>Gets the named sender chosen by the channel policy at dispatch, when any.</summary>
    public string? SenderName { get; init; }

    /// <summary>Gets a value indicating whether the notification was dispatched as critical.</summary>
    public required bool IsCritical { get; init; }

    /// <summary>Gets the current send lifecycle status.</summary>
    public required NotificationSendStatus SendStatus { get; init; }

    /// <summary>Gets the current monotonic delivery status.</summary>
    public required NotificationDeliveryStatus DeliveryStatus { get; init; }

    /// <summary>Gets why the send was denied when <see cref="SendStatus"/> is <see cref="NotificationSendStatus.Denied"/>.</summary>
    public string? DenialReason { get; init; }

    /// <summary>Gets the provider-assigned message identifier, when known.</summary>
    public string? ProviderMessageId { get; init; }

    /// <summary>Gets the opaque delivery-status callback token, when generated.</summary>
    public string? CallbackToken { get; init; }

    /// <summary>Gets the last recorded failure kind tag, when failed, retrying, or unknown.</summary>
    public string? FailureKind { get; init; }

    /// <summary>Gets the provider's error code for the last recorded failure, when it reported one.</summary>
    public string? FailureCode { get; init; }

    /// <summary>
    /// Gets the last recorded failure error summary, when failed, retrying, or unknown. It carries the provider's own
    /// text, which can repeat the address or phone number it rejected, only when
    /// <c>NotificationsOptions.StoreProviderErrorText</c> is set.
    /// </summary>
    public string? FailureError { get; init; }

    /// <summary>
    /// Gets the provider's error or bounce code for the current <see cref="DeliveryStatus"/>, or
    /// <see langword="null"/> when the callback that set the status carried none.
    /// </summary>
    public string? DeliveryFailureCode { get; init; }

    /// <summary>Gets the application record the send is about, when the request named one.</summary>
    public NotificationReference? Reference { get; init; }

    /// <summary>Gets how many send attempts have claimed this row.</summary>
    public required int AttemptCount { get; init; }

    /// <summary>Gets when the ledger row was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets when the ledger row was last updated.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Gets when the provider accepted the send, when <see cref="SendStatus"/> is <see cref="NotificationSendStatus.Sent"/>.</summary>
    public DateTimeOffset? SentAt { get; init; }

    /// <summary>Gets when delivery was confirmed by a callback, when known.</summary>
    public DateTimeOffset? DeliveredAt { get; init; }

    /// <summary>Gets when the most recent delivery-status callback was recorded.</summary>
    public DateTimeOffset? LastCallbackAt { get; init; }

    /// <summary>
    /// Gets when a waiting send may go out at the earliest: the later of its dispatch, the time the request asked for,
    /// and the time the channel policy postponed it to. A refused attempt moves it to the time of the refusal.
    /// </summary>
    public required DateTimeOffset DueAt { get; init; }

    /// <summary>Gets the optional send expiration instant.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Gets the row's current fenced lease generation.</summary>
    public required long LeaseGeneration { get; init; }

    /// <summary>Gets the row's current fenced lease state.</summary>
    public required RowLeaseState LeaseState { get; init; }

    /// <summary>Gets the row's current lease expiration instant, when claimed.</summary>
    public DateTimeOffset? LeaseExpiresAt { get; init; }

    /// <summary>Gets the holder tag of the most recent claim, when recorded.</summary>
    public string? LeaseHolder { get; init; }

    /// <summary>Gets how many times an expired lease on this row was abandoned or taken over.</summary>
    public required int LeaseTakeoverCount { get; init; }
}

/// <summary>Tenant filter for <see cref="INotificationLedgerInspector"/> queries.</summary>
public sealed record NotificationTenantFilter
{
    private NotificationTenantFilter(bool includeAll, string? tenantId)
    {
        IncludeAll = includeAll;
        TenantId = tenantId;
    }

    /// <summary>Matches sends across every tenant and the host scope.</summary>
    public static NotificationTenantFilter Any { get; } = new(includeAll: true, tenantId: null);

    /// <summary>Matches only host-scoped sends (no tenant).</summary>
    public static NotificationTenantFilter Host { get; } = new(includeAll: false, tenantId: string.Empty);

    /// <summary>Matches only sends owned by <paramref name="tenantId"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is <see langword="null"/> or white space.</exception>
    public static NotificationTenantFilter Of(string tenantId)
    {
        Argument.IsNotNullOrWhiteSpace(tenantId);

        return new NotificationTenantFilter(includeAll: false, tenantId: tenantId);
    }

    /// <summary>Gets a value indicating whether all tenants and the host scope are included.</summary>
    public bool IncludeAll { get; }

    /// <summary>Gets the target tenant identifier (empty string for host scope), or <see langword="null"/> when <see cref="IncludeAll"/> is <see langword="true"/>.</summary>
    public string? TenantId { get; }
}

/// <summary>Filter criteria for inspecting notification send-ledger rows.</summary>
public sealed record NotificationLedgerQuery
{
    /// <summary>Gets the tenant scope filter. Defaults to <see cref="NotificationTenantFilter.Any"/>.</summary>
    public NotificationTenantFilter Tenant { get; init; } = NotificationTenantFilter.Any;

    /// <summary>Gets an optional exact event identifier filter.</summary>
    public string? EventId { get; init; }

    /// <summary>Gets an optional exact notification type filter.</summary>
    public string? NotificationType { get; init; }

    /// <summary>Gets an optional exact channel filter.</summary>
    public string? Channel { get; init; }

    /// <summary>Gets an optional exact recipient kind filter.</summary>
    public string? RecipientKind { get; init; }

    /// <summary>Gets an optional exact recipient identifier filter.</summary>
    public string? RecipientId { get; init; }

    /// <summary>Gets an optional filter on the application record a send is about. Kind and identifier both match exactly.</summary>
    public NotificationReference? Reference { get; init; }

    /// <summary>Gets an optional inclusive lower bound on <see cref="NotificationSendRecord.CreatedAt"/>.</summary>
    public DateTimeOffset? CreatedFrom { get; init; }

    /// <summary>
    /// Gets an optional exclusive upper bound on <see cref="NotificationSendRecord.CreatedAt"/>. It must be later than
    /// <see cref="CreatedFrom"/> when both are set.
    /// </summary>
    public DateTimeOffset? CreatedBefore { get; init; }

    /// <summary>Gets an optional exact persisted locale filter (for example <c>ar-EG</c>).</summary>
    public string? Locale { get; init; }

    /// <summary>Gets an optional send status filter.</summary>
    public NotificationSendStatus? SendStatus { get; init; }

    /// <summary>Gets an optional delivery status filter.</summary>
    public NotificationDeliveryStatus? DeliveryStatus { get; init; }
}

/// <summary>Keyset cursor for paging <see cref="INotificationLedgerInspector.ListAsync"/> in <c>(CreatedAt DESC, Id DESC)</c> order.</summary>
public sealed record NotificationLedgerPosition
{
    /// <summary>Gets the creation instant of the last item on the previous page.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets the row identifier of the last item on the previous page.</summary>
    public required Guid Id { get; init; }
}

/// <summary>One page of send-ledger records.</summary>
public sealed record NotificationLedgerPage
{
    /// <summary>Maximum page size accepted by <see cref="INotificationLedgerInspector.ListAsync"/>.</summary>
    public const int MaxPageSize = 500;

    /// <summary>Gets the ledger records on this page, ordered newest first.</summary>
    public required IReadOnlyList<NotificationSendRecord> Items { get; init; }

    /// <summary>Gets the cursor for the next page, or <see langword="null"/> on the last page.</summary>
    public NotificationLedgerPosition? Next { get; init; }
}

/// <summary>A possibly capped count returned by <see cref="INotificationLedgerInspector.CountAsync"/>.</summary>
public readonly record struct NotificationLedgerCount(int Count, bool Capped)
{
    /// <summary>Default per-status counting cap.</summary>
    public const int DefaultCap = 10_000;
}

/// <summary>Per-status send-ledger counts matching a query.</summary>
public sealed record NotificationLedgerCounts
{
    /// <summary>Gets the count of <see cref="NotificationSendStatus.Pending"/> rows.</summary>
    public required NotificationLedgerCount Pending { get; init; }

    /// <summary>Gets the count of <see cref="NotificationSendStatus.Sent"/> rows.</summary>
    public required NotificationLedgerCount Sent { get; init; }

    /// <summary>Gets the count of <see cref="NotificationSendStatus.Retrying"/> rows.</summary>
    public required NotificationLedgerCount Retrying { get; init; }

    /// <summary>Gets the count of <see cref="NotificationSendStatus.Failed"/> rows.</summary>
    public required NotificationLedgerCount Failed { get; init; }

    /// <summary>Gets the count of <see cref="NotificationSendStatus.Unknown"/> rows.</summary>
    public required NotificationLedgerCount Unknown { get; init; }

    /// <summary>Gets the count of <see cref="NotificationSendStatus.Denied"/> rows.</summary>
    public required NotificationLedgerCount Denied { get; init; }

    /// <summary>Gets the count of <see cref="NotificationSendStatus.Cancelled"/> rows.</summary>
    public required NotificationLedgerCount Cancelled { get; init; }

    /// <summary>Gets the total across all statuses, capped when any component is capped.</summary>
    public NotificationLedgerCount Total =>
        new(
            Pending.Count + Sent.Count + Retrying.Count + Failed.Count + Unknown.Count + Denied.Count + Cancelled.Count,
            Pending.Capped
                || Sent.Capped
                || Retrying.Capped
                || Failed.Capped
                || Unknown.Capped
                || Denied.Capped
                || Cancelled.Capped
        );
}
