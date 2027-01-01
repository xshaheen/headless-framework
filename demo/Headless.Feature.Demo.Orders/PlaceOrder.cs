// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Shop.Orders;

#region command
public sealed record PlaceOrder(string Reference, string ProductId, int Quantity) : IRequest<Result<OrderView>>;

public sealed class PlaceOrderValidator : AbstractValidator<PlaceOrder>
{
    public PlaceOrderValidator()
    {
        RuleFor(x => x.Reference).NotEmpty().MaximumLength(Order.KeyMaxLength);
        RuleFor(x => x.ProductId).NotEmpty().MaximumLength(Order.KeyMaxLength);
        RuleFor(x => x.Quantity).GreaterThan(0);
    }
}

public sealed class PlaceOrderHandler(ShopDbContext db, IUnitOfWorkFactory unitOfWork, ISettingManager settings)
    : IRequestHandler<PlaceOrder, Result<OrderView>>
{
    public async ValueTask<Result<OrderView>> HandleAsync(PlaceOrder request, CancellationToken cancellationToken)
    {
        var limit = await settings.GetAsync(OrderSettings.MaxQuantity, cancellationToken);

        if (request.Quantity > limit)
        {
            return Error.Validation("quantity", OrderErrors.QuantityOverLimit(limit));
        }

        return await unitOfWork.RunAsync<Result<OrderView>>(
            db,
            async (unit, ct) =>
            {
                // Created inside the block, because the block can run again after a database fault.
                var order = Order.Place(request.Reference, request.ProductId, request.Quantity);
                db.Orders.Add(order);

                // The row, the message, and the job commit together. A failure below leaves none of them.
                await unit.Outbox.PublishAsync(
                    OrderTopics.Placed,
                    new OrderPlaced(order.Id, order.ProductId, order.Quantity),
                    ct
                );
                await unit.Jobs.EnqueueAsync(new ConfirmOrderArgs(order.Id), ct);

                // The unique index decides a duplicate, so two requests at the same moment cannot both pass.
                await db.SaveChangesOrConflictAsync(
                    violation =>
                        violation.Kind is ConstraintViolationKind.Unique ? OrderErrors.DuplicateReference() : null,
                    ct
                );

                return OrderView.From(order);
            },
            cancellationToken: cancellationToken
        );
    }
}

#endregion
