// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Configuration;

public sealed class MessagingBuilderBatchMiddlewareTests : TestBase
{
    [Fact]
    public void should_register_lane_wide_batch_middleware_as_a_scoped_untyped_service()
    {
        // given
        var services = new ServiceCollection();
        var builder = new MessagingBuilder(services);

        // when
        builder.AddBusConsumeBatchMiddleware<LaneBatchMiddleware>();
        builder.AddQueueConsumeBatchMiddleware<LaneBatchMiddleware>();

        // then
        var service = services.Single(x => x.ImplementationType == typeof(LaneBatchMiddleware));
        service.ServiceType.Should().Be<IConsumeBatchMiddleware<ConsumeBatchContext>>();
        service.Lifetime.Should().Be(ServiceLifetime.Scoped);
        _GetRegistry(services)
            .Descriptors.Where(x => x.MiddlewareType == typeof(LaneBatchMiddleware))
            .Select(x => (x.Lane, x.Direction, x.Scope))
            .Should()
            .BeEquivalentTo([
                (MessageLane.Bus, MiddlewareDirection.ConsumeBatch, MiddlewareScope.Bus),
                (MessageLane.Queue, MiddlewareDirection.ConsumeBatch, MiddlewareScope.Bus),
            ]);
    }

    [Fact]
    public void should_register_message_scoped_batch_middleware_under_its_typed_context()
    {
        // given
        var services = new ServiceCollection();
        var builder = new MessagingBuilder(services);

        // when
        builder.AddConsumeBatchMiddlewareFor<OrderBatchMiddleware, OrderPlaced>(MessageLane.Queue);

        // then
        var service = services.Single(x => x.ImplementationType == typeof(OrderBatchMiddleware));
        service.ServiceType.Should().Be<IConsumeBatchMiddleware<ConsumeBatchContext<OrderPlaced>>>();
        var descriptor = _GetRegistry(services)
            .Descriptors.Single(x => x.MiddlewareType == typeof(OrderBatchMiddleware));
        descriptor.Direction.Should().Be(MiddlewareDirection.ConsumeBatch);
        descriptor.Scope.Should().Be(MiddlewareScope.Message);
        descriptor.MessageType.Should().Be<OrderPlaced>();
        descriptor.Lane.Should().Be(MessageLane.Queue);
    }

    [Fact]
    public void should_run_lane_wide_batch_middleware_before_message_scoped_ones_each_in_priority_order()
    {
        // given
        var services = new ServiceCollection();
        var builder = new MessagingBuilder(services);
        builder.AddConsumeBatchMiddlewareFor<OrderBatchMiddleware, OrderPlaced>(MessageLane.Bus).WithPriority(-100);
        builder.AddBusConsumeBatchMiddleware<LaneBatchMiddleware>().WithPriority(10);
        builder.AddBusConsumeBatchMiddleware<SecondLaneBatchMiddleware>().WithPriority(-10);
        builder.AddConsumeBatchMiddlewareFor<OtherOrderBatchMiddleware, OtherOrderPlaced>(MessageLane.Bus);
        builder.AddQueueConsumeBatchMiddleware<QueueOnlyBatchMiddleware>();

        // when
        var found = _GetRegistry(services)
            .TryGetConsumeBatchDescriptors(typeof(OrderPlaced), MessageLane.Bus, out var descriptors);

        // then
        found.Should().BeTrue();
        descriptors
            .Select(x => x.MiddlewareType)
            .Should()
            .Equal(typeof(SecondLaneBatchMiddleware), typeof(LaneBatchMiddleware), typeof(OrderBatchMiddleware));
    }

    [Fact]
    public void should_keep_batch_middleware_out_of_the_per_message_consume_lookup()
    {
        // given
        var services = new ServiceCollection();
        var builder = new MessagingBuilder(services);
        builder.AddBusConsumeBatchMiddleware<LaneBatchMiddleware>();
        builder.AddConsumeBatchMiddlewareFor<OrderBatchMiddleware, OrderPlaced>(MessageLane.Bus);
        var registry = _GetRegistry(services);

        // when
        var foundConsume = registry.TryGetConsumeDescriptors(typeof(OrderPlaced), MessageLane.Bus, out var consume);

        // then
        foundConsume.Should().BeFalse();
        consume.Should().BeEmpty();
    }

    [Fact]
    public void should_report_no_batch_middleware_when_none_applies_to_the_lane()
    {
        // given
        var services = new ServiceCollection();
        var builder = new MessagingBuilder(services);
        builder.AddBusConsumeMiddleware<PerMessageMiddleware>();
        builder.AddQueueConsumeBatchMiddleware<QueueOnlyBatchMiddleware>();

        // when
        var found = _GetRegistry(services)
            .TryGetConsumeBatchDescriptors(typeof(OrderPlaced), MessageLane.Bus, out var descriptors);

        // then
        found.Should().BeFalse();
        descriptors.Should().BeEmpty();
    }

    private static IMiddlewareDescriptorRegistry _GetRegistry(IServiceCollection services)
    {
        return (IMiddlewareDescriptorRegistry)
            services.Single(x => x.ServiceType == typeof(IMiddlewareDescriptorRegistry)).ImplementationInstance!;
    }

    private sealed record OrderPlaced(string OrderId);

    private sealed record OtherOrderPlaced(string OrderId);

    private sealed class LaneBatchMiddleware : IConsumeBatchMiddleware<ConsumeBatchContext>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeBatchContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        ) => next(cancellationToken);
    }

    private sealed class SecondLaneBatchMiddleware : IConsumeBatchMiddleware<ConsumeBatchContext>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeBatchContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        ) => next(cancellationToken);
    }

    private sealed class QueueOnlyBatchMiddleware : IConsumeBatchMiddleware<ConsumeBatchContext>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeBatchContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        ) => next(cancellationToken);
    }

    private sealed class OrderBatchMiddleware : IConsumeBatchMiddleware<ConsumeBatchContext<OrderPlaced>>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeBatchContext<OrderPlaced> context,
            ConsumeNext next,
            CancellationToken cancellationToken
        ) => next(cancellationToken);
    }

    private sealed class OtherOrderBatchMiddleware : IConsumeBatchMiddleware<ConsumeBatchContext<OtherOrderPlaced>>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeBatchContext<OtherOrderPlaced> context,
            ConsumeNext next,
            CancellationToken cancellationToken
        ) => next(cancellationToken);
    }

    private sealed class PerMessageMiddleware : IConsumeMiddleware<ConsumeContext>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        ) => next(cancellationToken);
    }
}
