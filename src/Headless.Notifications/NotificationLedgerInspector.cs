// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Notifications;

/// <summary>Default <see cref="INotificationLedgerInspector"/> delegating to the configured ledger store.</summary>
internal sealed class NotificationLedgerInspector(INotificationLedgerStore store) : INotificationLedgerInspector
{
    public ValueTask<NotificationSendRecord?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        Argument.IsNotEmpty(id);

        return store.GetByIdAsync(id, cancellationToken);
    }

    public ValueTask<NotificationSendRecord?> GetByKeyAsync(
        string? tenantId,
        string eventId,
        string channel,
        string recipientKind,
        string recipientId,
        CancellationToken cancellationToken = default
    )
    {
        var normalizedTenant = tenantId is null ? string.Empty : tenantId;

        if (!string.IsNullOrEmpty(normalizedTenant))
        {
            NotificationRequestResolver.ValidateKey(
                normalizedTenant,
                NotificationFieldLimits.TenantIdMaxLength,
                nameof(tenantId)
            );
        }

        NotificationRequestResolver.ValidateKey(eventId, NotificationFieldLimits.EventIdMaxLength, nameof(eventId));
        NotificationRequestResolver.ValidateKey(channel, NotificationFieldLimits.ChannelMaxLength, nameof(channel));
        NotificationRequestResolver.ValidateKey(
            recipientKind,
            NotificationFieldLimits.RecipientKindMaxLength,
            nameof(recipientKind)
        );
        NotificationRequestResolver.ValidateKey(
            recipientId,
            NotificationFieldLimits.RecipientIdMaxLength,
            nameof(recipientId)
        );

        var key = new NotificationLedgerKey
        {
            TenantId = normalizedTenant,
            EventId = eventId,
            Channel = channel,
            RecipientKind = recipientKind,
            RecipientId = recipientId,
        };

        return store.GetByKeyAsync(key, cancellationToken);
    }

    public ValueTask<NotificationLedgerPage> ListAsync(
        NotificationLedgerQuery query,
        NotificationLedgerPosition? after = null,
        int pageSize = 50,
        CancellationToken cancellationToken = default
    )
    {
        NotificationRequestResolver.ValidateLedgerQuery(query, pageSize);

        return store.ListAsync(query, after, pageSize, cancellationToken);
    }

    public ValueTask<NotificationLedgerCounts> CountAsync(
        NotificationLedgerQuery query,
        CancellationToken cancellationToken = default
    )
    {
        NotificationRequestResolver.ValidateQueryFields(query);

        return store.CountAsync(query, cancellationToken);
    }
}
