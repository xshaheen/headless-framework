// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Configuration;

public sealed class MiddlewareRegistryPublishTests : TestBase
{
    [Fact]
    public void should_report_no_publish_descriptors_for_a_message_a_typed_middleware_does_not_target()
    {
        // given
        var services = new ServiceCollection();
        new MessagingBuilder(services).AddPublishMiddlewareFor<OrderPlacedPublishMiddleware, OrderPlaced>(
            MessageLane.Bus
        );
        var registry = _GetRegistry(services);

        // when
        var found = registry.TryGetPublishDescriptors(typeof(InvoiceIssued), MessageLane.Bus, out var descriptors);

        // then
        found.Should().BeFalse();
        descriptors.Should().BeEmpty();
    }

    [Fact]
    public void should_report_the_typed_publish_descriptor_for_the_message_it_targets()
    {
        // given
        var services = new ServiceCollection();
        new MessagingBuilder(services).AddPublishMiddlewareFor<OrderPlacedPublishMiddleware, OrderPlaced>(
            MessageLane.Bus
        );
        var registry = _GetRegistry(services);

        // when
        var found = registry.TryGetPublishDescriptors(typeof(OrderPlaced), MessageLane.Bus, out var descriptors);

        // then
        found.Should().BeTrue();
        descriptors.Should().ContainSingle().Which.MiddlewareType.Should().Be<OrderPlacedPublishMiddleware>();
    }

    [Fact]
    public void should_report_no_publish_descriptors_on_a_lane_the_middleware_was_not_registered_for()
    {
        // given
        var services = new ServiceCollection();
        new MessagingBuilder(services).AddBusPublishMiddleware<GlobalPublishMiddleware>();
        var registry = _GetRegistry(services);

        // when
        var busFound = registry.TryGetPublishDescriptors(typeof(InvoiceIssued), MessageLane.Bus, out var bus);
        var queueFound = registry.TryGetPublishDescriptors(typeof(InvoiceIssued), MessageLane.Queue, out var queue);

        // then
        busFound.Should().BeTrue();
        bus.Should().ContainSingle().Which.MiddlewareType.Should().Be<GlobalPublishMiddleware>();
        queueFound.Should().BeFalse();
        queue.Should().BeEmpty();
    }

    private static IMiddlewareDescriptorRegistry _GetRegistry(IServiceCollection services)
    {
        return (IMiddlewareDescriptorRegistry)
            services.Single(x => x.ServiceType == typeof(IMiddlewareDescriptorRegistry)).ImplementationInstance!;
    }

    private sealed record OrderPlaced(string OrderId);

    private sealed record InvoiceIssued(string InvoiceId);

    private sealed class OrderPlacedPublishMiddleware : IPublishMiddleware<PublishContext<OrderPlaced>>
    {
        public ValueTask InvokeAsync(
            PublishContext<OrderPlaced> context,
            PublishNext next,
            CancellationToken cancellationToken
        ) => next(cancellationToken);
    }

    private sealed class GlobalPublishMiddleware : IPublishMiddleware<PublishContext>
    {
        public ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken) =>
            next(cancellationToken);
    }
}
