// Copyright (c) Mahmoud Shaheen. All rights reserved.

// Context for the examples in docs/llms/mediator.md: the namespace of the Headless package the guide documents, the
// services and values an example calls, and placeholder application types the examples name but do not declare. An
// example that declares a type of the same name uses its own.

global using Headless.Mediator;
global using Headless.Primitives;

namespace DocsPrelude
{
    public abstract partial class Ambient
    {
        protected ISender sender = null!;
        protected global::Headless.MultiTenancy.ICurrentTenant currentTenant = null!;
        protected string productId = "";
    }

    public sealed record CreateOrder(string ProductId) : IRequest<Result<CreateOrderResponse>>;

    public sealed record CreateOrderResponse(Guid OrderId);

    public sealed class CreateOrderHandler : IRequestHandler<CreateOrder, Result<CreateOrderResponse>>
    {
        public ValueTask<Result<CreateOrderResponse>> HandleAsync(
            CreateOrder request,
            CancellationToken cancellationToken
        ) => default;
    }

    public sealed class CreateOrderValidator : global::FluentValidation.AbstractValidator<CreateOrder>;

    public sealed record CancelOrder(Guid OrderId) : IRequest;

    public sealed class CancelOrderHandler : IRequestHandler<CancelOrder>
    {
        public ValueTask<Result> HandleAsync(CancelOrder request, CancellationToken cancellationToken) => default;
    }
}
