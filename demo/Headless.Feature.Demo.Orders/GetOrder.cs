// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Shop.Orders;

#region query
public sealed record GetOrder(Guid Id) : IRequest<Result<OrderView>>;

public sealed record OrderView(Guid Id, string Reference, string ProductId, int Quantity, bool IsConfirmed)
{
    public static OrderView From(Order order) =>
        new(order.Id, order.Reference, order.ProductId, order.Quantity, order.IsConfirmed);
}

public sealed class GetOrderHandler(ShopDbContext db, ICache cache, ICurrentTenant tenant)
    : IRequestHandler<GetOrder, Result<OrderView>>
{
    public async ValueTask<Result<OrderView>> HandleAsync(GetOrder request, CancellationToken cancellationToken)
    {
        var cached = await cache.GetOrAddAsync(
            OrderCache.View,
            (tenant.Id, request.Id),
            async ct =>
            {
                var order = await db.Orders.AsNoTracking().FirstOrDefaultAsync(x => x.Id == request.Id, ct);
                return order is null ? null : OrderView.From(order);
            },
            // A read that loads the order while a writer removes the key can store the old view again, so the
            // expiry is the longest time that view can stay wrong.
            TimeSpan.FromMinutes(1),
            cancellationToken
        );

        // The tenant filter hid another tenant's order, so it answers exactly like a missing one.
        return cached.Value is { } view ? view : OrderErrors.NotFound();
    }
}

#endregion
