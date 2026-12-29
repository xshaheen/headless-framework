// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Shop.Orders;

#region endpoints
public sealed class OrderEndpoints : IEndpointGroup
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var orders = endpoints.MapGroup("/orders").WithTags("Orders");

        orders
            .MapPostRequest<PlaceOrder, OrderView>("/", order => $"/orders/{order.Id}")
            .RequirePermission(OrderPermissions.Place)
            .ProducesErrorCode(StatusCodes.Status409Conflict, OrderErrors.Codes.DuplicateReference);

        orders
            .MapGetRequest<GetOrder, OrderView>("/{id:guid}")
            .RequirePermission(OrderPermissions.View)
            .ProducesErrorCode(StatusCodes.Status404NotFound, OrderErrors.Codes.NotFound);
    }
}

#endregion
