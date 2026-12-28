// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Shop.Orders;

#region entity
public sealed class Order : AggregateRoot<Guid>, IMultiTenant, IHasConcurrencyStamp
{
    public const int KeyMaxLength = 40;

    // EF Core creates every order it reads through this constructor, so it must not raise an event.
    private Order() { }

    public string? TenantId { get; private set; } // the save writes the current tenant

    public string? ConcurrencyStamp { get; } // the save writes it, and refuses to overwrite a newer row

    public required string Reference { get; init; }

    public required string ProductId { get; init; }

    public required int Quantity { get; init; }

    public bool IsConfirmed { get; private set; }

    public static Order Place(string reference, string productId, int quantity)
    {
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            Reference = reference,
            ProductId = productId,
            Quantity = quantity,
        };
        order.AddDomainEvent(new OrderCreated(order.Id));

        return order;
    }

    public void Confirm() => IsConfirmed = true;
}

#endregion
