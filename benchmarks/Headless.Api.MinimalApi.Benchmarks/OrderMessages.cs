// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Mediator;

namespace Headless.Api.MinimalApi.Benchmarks;

internal sealed record GetOrder(Guid Id, int? Page, string? Search) : IRequest<OrderView>;

internal sealed record CreateOrder(string Customer, int Quantity) : IRequest<OrderView>;

internal sealed record OrderView(Guid Id, string Customer, int Quantity);

/// <summary>Answers every message with one shared value, so only the HTTP pipeline allocates.</summary>
internal sealed class StubSender : ISender
{
    private static readonly OrderView _Order = new(
        new Guid(0x0197f0a4, 0x7b9a, 0x7c39, 0x8f, 0x0e, 0x3a, 0x6d, 0x5f, 0x1c, 0x2b, 0x4e),
        "Contoso",
        3
    );

    public ValueTask<TResponse> Send<TResponse>(
        IRequest<TResponse> request,
        CancellationToken cancellationToken = default
    )
    {
        return ValueTask.FromResult((TResponse)(object)_Order);
    }

    public ValueTask Send(IRequest request, CancellationToken cancellationToken = default)
    {
        return ValueTask.CompletedTask;
    }
}
