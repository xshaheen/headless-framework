// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Shop.Orders;

#region consumer
public sealed record OrderPlaced(Guid OrderId, string ProductId, int Quantity);

public sealed class ProductSales : Entity<Guid>, IMultiTenant, IHasConcurrencyStamp
{
    public string? TenantId { get; private set; }

    public string? ConcurrencyStamp { get; }

    public required string ProductId { get; init; }

    public int Quantity { get; set; }
}

[BusConsumer("orders.count-sales")]
public sealed class CountSales(ShopDbContext db) : IConsume<OrderPlaced>
{
    public async ValueTask<Result> ConsumeAsync(
        ConsumeContext<OrderPlaced> context,
        CancellationToken cancellationToken
    )
    {
        var message = context.Message;
        var sales = await db.ProductSales.FirstOrDefaultAsync(x => x.ProductId == message.ProductId, cancellationToken);

        if (sales is null)
        {
            sales = new ProductSales { Id = Guid.CreateVersion7(), ProductId = message.ProductId };
            db.ProductSales.Add(sales);
        }

        // When another message changed or added the row since the read, the save throws, and the retry reads it again.
        sales.Quantity += message.Quantity;
        await db.SaveChangesAsync(cancellationToken);

        return Result.Success;
    }
}

#endregion
