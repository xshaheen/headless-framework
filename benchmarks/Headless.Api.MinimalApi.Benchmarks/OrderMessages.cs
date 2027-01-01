// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Mediator;
using Headless.Primitives;

namespace Headless.Api.MinimalApi.Benchmarks;

internal sealed record GetOrder(Guid Id, int? Page, string? Search) : IRequest<Result<OrderView>>;

internal sealed record CreateOrder(string Customer, int Quantity) : IRequest<Result<OrderView>>;

internal sealed record OrderView(Guid Id, string Customer, int Quantity);

/// <summary>Answers every message with one shared value, so only the HTTP pipeline allocates.</summary>
internal sealed class StubSender : ISender
{
    private static Result<OrderView> _order = new OrderView(
        new Guid(0x0197f0a4, 0x7b9a, 0x7c39, 0x8f, 0x0e, 0x3a, 0x6d, 0x5f, 0x1c, 0x2b, 0x4e),
        "Contoso",
        3
    );

    public ValueTask<TResponse> Send<TResponse>(
        IRequest<TResponse> request,
        CancellationToken cancellationToken = default
    )
        where TResponse : IResultFactory<TResponse>
    {
        // Both requests answer this type, and reading it by reference avoids a box that would count as the pipeline's.
        return ValueTask.FromResult(Unsafe.As<Result<OrderView>, TResponse>(ref _order));
    }
}

/// <summary>Names the response type of a request for the endpoint methods.</summary>
internal sealed class UncalledHandler<TRequest> : IRequestHandler<TRequest, Result<OrderView>>
    where TRequest : IRequest<Result<OrderView>>
{
    public ValueTask<Result<OrderView>> HandleAsync(TRequest request, CancellationToken cancellationToken)
    {
        throw new InvalidOperationException("The stub sender answers every request.");
    }
}
