// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Shop.Orders;

#region job
public sealed record ConfirmOrderArgs(Guid OrderId);

public sealed class OrderJobFailurePolicy : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) =>
        policy.Delayed(retries: 5, initialDelay: TimeSpan.FromSeconds(30), maxDelay: TimeSpan.FromMinutes(15));
}

[Job("orders.confirm", FailurePolicy = typeof(OrderJobFailurePolicy))]
public sealed class ConfirmOrder(ShopDbContext db, ICache cache) : IJob<ConfirmOrderArgs>
{
    // A job can run more than once, so a second run must leave the same result as the first.
    public async ValueTask<Result> ExecuteAsync(
        JobContext<ConfirmOrderArgs> context,
        CancellationToken cancellationToken
    )
    {
        var order = await db.Orders.FirstAsync(x => x.Id == context.Request.OrderId, cancellationToken);
        order.Confirm();
        await db.SaveChangesAsync(cancellationToken);
        await cache.RemoveAsync(OrderCache.View, (order.TenantId, order.Id), cancellationToken);

        return Result.Success;
    }
}

#endregion
