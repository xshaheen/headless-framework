// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.Hosting;
using Headless.Mediator;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>A send must cost nothing but what the handler and the behaviors themselves allocate.</summary>
public sealed class SendAllocationTests : TestBase
{
    private const int _SendsPerRound = 1_000;
    private const int _MaxWarmUpRounds = 5_000;

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(1, true)]
    public async Task should_allocate_nothing_per_send(int behaviors, bool measured)
    {
        // given
        var services = new ServiceCollection();
        services.AddModule<TestAssemblyModule>();

        for (var i = 0; i < behaviors; i++)
        {
            services.AddSingleton<IRequestBehavior, PassThroughBehavior>();
        }

        await using var provider = services.BuildServiceProvider();
        using var listener = measured ? _Listen(provider.GetRequiredService<IMeterFactory>()) : null;
        await using var scope = provider.CreateAsyncScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        var reference = new GetCached();
        var number = new GetNumber();
        var nothing = new DoNothing();

        // when - the container compiles its resolvers on another thread, so the first rounds allocate and the loop ends
        // when they are ready. Every send finishes at once, so the whole round stays on this thread.
        var allocated = long.MaxValue;
        var sum = 0;

        for (var round = 0; round < _MaxWarmUpRounds && allocated > 0; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();

            for (var i = 0; i < _SendsPerRound; i++)
            {
                sum += (await sender.Send(reference, CancellationToken.None)).GetValueOrThrow().Length;
                sum += (await sender.Send(number, CancellationToken.None)).GetValueOrThrow();
                (await sender.Send(nothing, CancellationToken.None)).ThrowIfFailed();
            }

            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        // then - one byte per send would make every round non-zero
        allocated.Should().Be(0);
        sum.Should().BePositive();
    }

    // The recorder of the test package copies every tag, so it would hide what the send itself allocates.
    private static MeterListener _Listen(IMeterFactory factory)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, self) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, factory))
                {
                    self.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<double>(static (_, _, _, _) => { });
        listener.Start();

        return listener;
    }

    internal sealed record GetCached : IRequest<Result<string>>;

    internal sealed record GetNumber : IRequest<Result<int>>;

    internal sealed record DoNothing : IRequest;

    internal sealed class CachedHandler
        : IRequestHandler<GetCached, Result<string>>,
            IRequestHandler<GetNumber, Result<int>>,
            IRequestHandler<DoNothing>
    {
        public ValueTask<Result<string>> HandleAsync(GetCached request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<Result<string>>("cached");

        public ValueTask<Result<int>> HandleAsync(GetNumber request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<Result<int>>(1);

        public ValueTask<Result> HandleAsync(DoNothing request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    private sealed class PassThroughBehavior : IRequestBehavior
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request,
            RequestNext<TRequest, TResponse> next,
            CancellationToken cancellationToken
        )
            where TRequest : IBaseRequest
            where TResponse : IResultFactory<TResponse> => next.Invoke(request, cancellationToken);
    }
}
