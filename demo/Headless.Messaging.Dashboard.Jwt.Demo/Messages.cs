using Headless.Messaging;

namespace Demo;

public sealed record OrderCreated
{
    public static readonly SignalTopic<OrderCreated> Topic = new("OrderCreated");

    public required int OrderId { get; init; }
    public required string CustomerName { get; init; }
    public required decimal Amount { get; init; }
}

public sealed record PaymentProcessed
{
    public static readonly SignalTopic<PaymentProcessed> Topic = new("PaymentProcessed");

    public required string PaymentId { get; init; }
    public required int OrderId { get; init; }
    public required decimal Amount { get; init; }
    public required string Currency { get; init; }
}

public sealed record UserRegistered
{
    public static readonly SignalTopic<UserRegistered> Topic = new("UserRegistered");

    public required string UserId { get; init; }
    public required string Email { get; init; }
    public required string Plan { get; init; }
}

public sealed record InventoryUpdated
{
    public static readonly SignalTopic<InventoryUpdated> Topic = new("InventoryUpdated");

    public required string ProductId { get; init; }
    public required int Quantity { get; init; }
    public required string Warehouse { get; init; }
}
