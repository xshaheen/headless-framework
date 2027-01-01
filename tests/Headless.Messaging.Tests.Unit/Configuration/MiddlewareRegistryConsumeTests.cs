// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Configuration;

public sealed class MiddlewareRegistryConsumeTests : TestBase
{
    [Fact]
    public void should_report_no_consume_descriptors_for_a_message_a_typed_middleware_does_not_target()
    {
        // given
        var services = new ServiceCollection();
        new MessagingBuilder(services).AddConsumeMiddlewareFor<OrderPlacedConsumeMiddleware, OrderPlaced>(
            MessageLane.Bus
        );
        var registry = _GetRegistry(services);

        // when
        var found = registry.TryGetConsumeDescriptors(typeof(InvoiceIssued), MessageLane.Bus, out var descriptors);

        // then
        found.Should().BeFalse();
        descriptors.Should().BeEmpty();
    }

    [Fact]
    public void should_report_the_typed_consume_descriptor_for_the_message_it_targets()
    {
        // given
        var services = new ServiceCollection();
        new MessagingBuilder(services).AddConsumeMiddlewareFor<OrderPlacedConsumeMiddleware, OrderPlaced>(
            MessageLane.Bus
        );
        var registry = _GetRegistry(services);

        // when
        var found = registry.TryGetConsumeDescriptors(typeof(OrderPlaced), MessageLane.Bus, out var descriptors);

        // then
        found.Should().BeTrue();
        descriptors.Should().ContainSingle().Which.MiddlewareType.Should().Be<OrderPlacedConsumeMiddleware>();
    }

    [Fact]
    public void should_report_no_consume_descriptors_on_a_lane_the_middleware_was_not_registered_for()
    {
        // given
        var services = new ServiceCollection();
        new MessagingBuilder(services).AddBusConsumeMiddleware<GlobalConsumeMiddleware>();
        var registry = _GetRegistry(services);

        // when
        var busFound = registry.TryGetConsumeDescriptors(typeof(InvoiceIssued), MessageLane.Bus, out var bus);
        var queueFound = registry.TryGetConsumeDescriptors(typeof(InvoiceIssued), MessageLane.Queue, out var queue);

        // then
        busFound.Should().BeTrue();
        bus.Should().ContainSingle().Which.MiddlewareType.Should().Be<GlobalConsumeMiddleware>();
        queueFound.Should().BeFalse();
        queue.Should().BeEmpty();
    }

    [Fact]
    public void should_report_no_consume_descriptors_for_an_untargeted_message_once_frozen()
    {
        // given
        var services = new ServiceCollection();
        new MessagingBuilder(services).AddConsumeMiddlewareFor<OrderPlacedConsumeMiddleware, OrderPlaced>(
            MessageLane.Bus
        );
        var registry = _GetRegistry(services);
        registry.Freeze();

        // when
        var found = registry.TryGetConsumeDescriptors(typeof(InvoiceIssued), MessageLane.Bus, out var descriptors);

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

    private sealed record InvoiceIssued(string InvoiceId);

    private sealed class OrderPlacedConsumeMiddleware : IConsumeMiddleware<ConsumeContext<OrderPlaced>>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeContext<OrderPlaced> context,
            ConsumeNext next,
            CancellationToken cancellationToken
        ) => next(cancellationToken);
    }

    private sealed class GlobalConsumeMiddleware : IConsumeMiddleware<ConsumeContext>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        ) => next(cancellationToken);
    }
}
