// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Shop.Orders;

#region domain-event
public sealed record OrderCreated(Guid OrderId);

public sealed class OrderHistoryEntry : IMultiTenant
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public string? TenantId { get; private set; }

    public required Guid OrderId { get; init; }

    public required string Text { get; init; }
}

public sealed class RecordOrderHistory(ShopDbContext db) : IDomainEventHandler<OrderCreated>
{
    public ValueTask HandleAsync(EventContext<OrderCreated> context, CancellationToken cancellationToken = default)
    {
        // The save that raised the event writes this row too, in the same transaction.
        db.OrderHistory.Add(new OrderHistoryEntry { OrderId = context.Payload.OrderId, Text = "Placed" });
        return ValueTask.CompletedTask;
    }
}

#endregion
