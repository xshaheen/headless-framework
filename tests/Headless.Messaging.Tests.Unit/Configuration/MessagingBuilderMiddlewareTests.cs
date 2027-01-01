// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Configuration;

public sealed class MessagingBuilderMiddlewareTests : TestBase
{
    private static DeliveryDecision _DirectDecision =>
        DeliveryDecisionResolver.Resolve(
            MessageLane.Bus,
            DeliveryMode.Direct,
            requireCoordination: false,
            delay: null,
            DeliveryCoordination.None,
            DateTimeOffset.UnixEpoch
        );

    [Fact]
    public void should_register_bus_consume_middleware_with_scoped_lifetime()
    {
        // given
        var services = new ServiceCollection();
        var builder = new MessagingBuilder(services);

        // when
        builder.AddBusConsumeMiddleware<NoopBusConsumeMiddleware>();

        // then
        var descriptor = services.Single(x => x.ImplementationType == typeof(NoopBusConsumeMiddleware));
        descriptor.ServiceType.Should().Be<IConsumeMiddleware<ConsumeContext>>();
        descriptor.Lifetime.Should().Be(ServiceLifetime.Scoped);
    }

    [Fact]
    public void should_not_duplicate_same_bus_consume_middleware_descriptor()
    {
        // given
        var services = new ServiceCollection();
        var builder = new MessagingBuilder(services);

        // when
        builder.AddBusConsumeMiddleware<NoopBusConsumeMiddleware>();
        builder.AddBusConsumeMiddleware<NoopBusConsumeMiddleware>();

        // then
        var registry = _GetRegistry(services);
        registry.Descriptors.Should().ContainSingle(x => x.MiddlewareType == typeof(NoopBusConsumeMiddleware));
        services.Count(x => x.ImplementationType == typeof(NoopBusConsumeMiddleware)).Should().Be(1);
    }

    [Fact]
    public void should_record_priority_from_fluent_handle()
    {
        // given
        var services = new ServiceCollection();
        var builder = new MessagingBuilder(services);

        // when
        builder.AddBusPublishMiddleware<NoopBusPublishMiddleware>().WithPriority(-500);

        // then
        var descriptor = _GetRegistry(services)
            .Descriptors.Single(x => x.MiddlewareType == typeof(NoopBusPublishMiddleware));
        descriptor.Priority.Should().Be(-500);
    }

    [Fact]
    public void should_register_queue_consume_middleware_with_scoped_lifetime_on_the_queue_lane()
    {
        // given
        var services = new ServiceCollection();
        var builder = new MessagingBuilder(services);

        // when
        builder.AddQueueConsumeMiddleware<NoopBusConsumeMiddleware>().WithPriority(-250);

        // then
        var service = services.Single(x => x.ImplementationType == typeof(NoopBusConsumeMiddleware));
        service.ServiceType.Should().Be<IConsumeMiddleware<ConsumeContext>>();
        service.Lifetime.Should().Be(ServiceLifetime.Scoped);
        var descriptor = _GetRegistry(services)
            .Descriptors.Single(x => x.MiddlewareType == typeof(NoopBusConsumeMiddleware));
        descriptor.Lane.Should().Be(MessageLane.Queue);
        descriptor.Direction.Should().Be(MiddlewareDirection.Consume);
        descriptor.Scope.Should().Be(MiddlewareScope.Bus);
        descriptor.Priority.Should().Be(-250);
    }

    [Fact]
    public void should_register_queue_publish_middleware_with_scoped_lifetime_on_the_queue_lane()
    {
        // given
        var services = new ServiceCollection();
        var builder = new MessagingBuilder(services);

        // when
        builder.AddQueuePublishMiddleware<NoopBusPublishMiddleware>();

        // then
        var service = services.Single(x => x.ImplementationType == typeof(NoopBusPublishMiddleware));
        service.ServiceType.Should().Be<IPublishMiddleware<PublishContext>>();
        service.Lifetime.Should().Be(ServiceLifetime.Scoped);
        var descriptor = _GetRegistry(services)
            .Descriptors.Single(x => x.MiddlewareType == typeof(NoopBusPublishMiddleware));
        descriptor.Lane.Should().Be(MessageLane.Queue);
        descriptor.Direction.Should().Be(MiddlewareDirection.Publish);
        descriptor.Priority.Should().Be(0);
    }

    [Fact]
    public void should_keep_one_service_registration_for_middleware_registered_on_both_lanes()
    {
        // given
        var services = new ServiceCollection();
        var builder = new MessagingBuilder(services);

        // when
        builder.AddBusConsumeMiddleware<NoopBusConsumeMiddleware>();
        builder.AddQueueConsumeMiddleware<NoopBusConsumeMiddleware>();
        builder.AddQueueConsumeMiddleware<NoopBusConsumeMiddleware>();

        // then
        services.Count(x => x.ImplementationType == typeof(NoopBusConsumeMiddleware)).Should().Be(1);
        _GetRegistry(services)
            .Descriptors.Where(x => x.MiddlewareType == typeof(NoopBusConsumeMiddleware))
            .Select(x => x.Lane)
            .Should()
            .BeEquivalentTo([MessageLane.Bus, MessageLane.Queue]);
    }

    [Fact]
    public void should_record_typed_consume_middleware_message_type()
    {
        // given
        var services = new ServiceCollection();
        var builder = new MessagingBuilder(services);

        // when
        builder.AddConsumeMiddlewareFor<TypedConsumeMiddleware, OrderPlaced>(MessageLane.Bus);

        // then
        var descriptor = _GetRegistry(services)
            .Descriptors.Single(x => x.MiddlewareType == typeof(TypedConsumeMiddleware));
        descriptor.Scope.Should().Be(MiddlewareScope.Message);
        descriptor.Direction.Should().Be(MiddlewareDirection.Consume);
        descriptor.MessageType.Should().Be<OrderPlaced>();
    }

    [Fact]
    public void should_record_typed_publish_middleware_message_type()
    {
        // given
        var services = new ServiceCollection();
        var builder = new MessagingBuilder(services);

        // when
        builder.AddPublishMiddlewareFor<TypedPublishMiddleware, OrderPlaced>(MessageLane.Bus);

        // then
        var descriptor = _GetRegistry(services)
            .Descriptors.Single(x => x.MiddlewareType == typeof(TypedPublishMiddleware));
        descriptor.Scope.Should().Be(MiddlewareScope.Message);
        descriptor.Direction.Should().Be(MiddlewareDirection.Publish);
        descriptor.MessageType.Should().Be<OrderPlaced>();
    }

    [Fact]
    public void should_default_middleware_priority_to_zero()
    {
        // given
        var services = new ServiceCollection();
        var builder = new MessagingBuilder(services);

        // when
        builder.AddBusPublishMiddleware<NoopBusPublishMiddleware>();

        // then
        _GetRegistry(services)
            .Descriptors.Single(x => x.MiddlewareType == typeof(NoopBusPublishMiddleware))
            .Priority.Should()
            .Be(0);
    }

    [Fact]
    public async Task should_dispatch_bus_middleware_by_priority_then_registration_order()
    {
        // given
        var recorder = new MiddlewareOrderRecorder();
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        var builder = new MessagingBuilder(services);
        builder.AddBusPublishMiddleware<PriorityZeroPublishMiddlewareA>();
        builder.AddBusPublishMiddleware<PriorityMinusPublishMiddleware>().WithPriority(-100);
        builder.AddBusPublishMiddleware<PriorityZeroPublishMiddlewareB>();
        var provider = services.BuildServiceProvider();
        var pipeline = new PublishMiddlewarePipeline(
            provider,
            provider.GetRequiredService<IMiddlewareDescriptorRegistry>()
        );

        // when
        await pipeline.ExecuteAsync(
            "orders.placed",
            new OrderPlaced("order-1"),
            MessageLane.Bus,
            options: null,
            _DirectDecision,
            innerPublish: (_, _) =>
            {
                recorder.Record("inner");
                return Task.CompletedTask;
            },
            cancellationToken: AbortToken
        );

        // then
        recorder
            .Calls.Should()
            .Equal("minus.before", "A.before", "B.before", "inner", "B.after", "A.after", "minus.after");
    }

    [Fact]
    public async Task should_use_same_registry_for_middleware_chained_after_add_headless_messaging()
    {
        // given
        var recorder = new MiddlewareOrderRecorder();
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services
            .AddHeadlessMessaging(_ => { })
            .AddBusPublishMiddleware<PriorityZeroPublishMiddlewareA>()
            .WithPriority(100)
            .AddBusPublishMiddleware<PriorityMinusPublishMiddleware>()
            .WithPriority(-100);
        var provider = services.BuildServiceProvider();
        var pipeline = provider.GetRequiredService<IPublishMiddlewarePipeline>();

        // when
        await pipeline.ExecuteAsync(
            "orders.placed",
            new OrderPlaced("order-1"),
            MessageLane.Bus,
            options: null,
            _DirectDecision,
            innerPublish: (_, _) =>
            {
                recorder.Record("inner");
                return Task.CompletedTask;
            },
            cancellationToken: AbortToken
        );

        // then
        recorder.Calls.Should().Equal("minus.before", "A.before", "inner", "A.after", "minus.after");
    }

    [Fact]
    public async Task should_keep_bus_middleware_when_typed_publish_descriptor_does_not_match_message()
    {
        // given
        var recorder = new MiddlewareOrderRecorder();
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        var builder = new MessagingBuilder(services);
        builder.AddBusPublishMiddleware<PriorityZeroPublishMiddlewareA>();
        builder.AddPublishMiddlewareFor<TypedPublishMiddleware, OrderPlaced>(MessageLane.Bus);
        var provider = services.BuildServiceProvider();
        var pipeline = new PublishMiddlewarePipeline(
            provider,
            provider.GetRequiredService<IMiddlewareDescriptorRegistry>()
        );

        // when
        await pipeline.ExecuteAsync(
            "orders.placed",
            new OtherOrderPlaced("order-2"),
            MessageLane.Bus,
            options: null,
            _DirectDecision,
            innerPublish: (_, _) =>
            {
                recorder.Record("inner");
                return Task.CompletedTask;
            },
            cancellationToken: AbortToken
        );

        // then
        recorder.Calls.Should().Equal("A.before", "inner", "A.after");
    }

    [Theory]
    [InlineData(nameof(MessagingBuilder.AddBusPublishMiddleware), typeof(TypedPublishMiddleware))]
    [InlineData(nameof(MessagingBuilder.AddQueuePublishMiddleware), typeof(TypedPublishMiddleware))]
    [InlineData(nameof(MessagingBuilder.AddBusConsumeMiddleware), typeof(TypedConsumeMiddleware))]
    [InlineData(nameof(MessagingBuilder.AddQueueConsumeMiddleware), typeof(TypedConsumeMiddleware))]
    public void should_constrain_lane_wide_middleware_methods_to_untyped_context(
        string methodName,
        Type typedMiddlewareType
    )
    {
        // given
        var method = typeof(MessagingBuilder).GetMethod(
            methodName,
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
        );
        method.Should().NotBeNull();

        // when
        var act = () => method!.MakeGenericMethod(typedMiddlewareType);

        // then
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_not_expose_legacy_filter_surface()
    {
        // given
        var assembly = typeof(IPublishMiddleware<>).Assembly;
        var typeNames = assembly.DefinedTypes.Select(static type => type.FullName);
        var builderMethods = typeof(MessagingBuilder)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(static method => method.Name);

        // then
        typeNames.Should().NotContain("Headless.Messaging.IPublishFilter`1");
        typeNames.Should().NotContain("Headless.Messaging.IConsumeFilter`1");
        builderMethods.Should().NotContain("AddPublishFilter");
        builderMethods.Should().NotContain("AddSubscribeFilter");
    }

    private static IMiddlewareDescriptorRegistry _GetRegistry(IServiceCollection services)
    {
        return (IMiddlewareDescriptorRegistry)
            services.Single(x => x.ServiceType == typeof(IMiddlewareDescriptorRegistry)).ImplementationInstance!;
    }

    private sealed record OrderPlaced(string OrderId);

    private sealed record OtherOrderPlaced(string OrderId);

    private sealed class NoopBusConsumeMiddleware : IConsumeMiddleware<ConsumeContext>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        )
        {
            return next(cancellationToken);
        }
    }

    private sealed class NoopBusPublishMiddleware : IPublishMiddleware<PublishContext>
    {
        public ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken)
        {
            return next(cancellationToken);
        }
    }

    private sealed class TypedConsumeMiddleware : IConsumeMiddleware<ConsumeContext<OrderPlaced>>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeContext<OrderPlaced> context,
            ConsumeNext next,
            CancellationToken cancellationToken
        )
        {
            return next(cancellationToken);
        }
    }

    private sealed class TypedPublishMiddleware : IPublishMiddleware<PublishContext<OrderPlaced>>
    {
        public ValueTask InvokeAsync(
            PublishContext<OrderPlaced> context,
            PublishNext next,
            CancellationToken cancellationToken
        )
        {
            return next(cancellationToken);
        }
    }

    private sealed class MiddlewareOrderRecorder
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _calls = new();

        public IReadOnlyList<string> Calls => _calls.ToArray();

        public void Record(string call)
        {
            _calls.Enqueue(call);
        }
    }

    private sealed class PriorityZeroPublishMiddlewareA(MiddlewareOrderRecorder recorder)
        : IPublishMiddleware<PublishContext>
    {
        public async ValueTask InvokeAsync(
            PublishContext context,
            PublishNext next,
            CancellationToken cancellationToken
        )
        {
            recorder.Record("A.before");
            await next(cancellationToken);
            recorder.Record("A.after");
        }
    }

    private sealed class PriorityZeroPublishMiddlewareB(MiddlewareOrderRecorder recorder)
        : IPublishMiddleware<PublishContext>
    {
        public async ValueTask InvokeAsync(
            PublishContext context,
            PublishNext next,
            CancellationToken cancellationToken
        )
        {
            recorder.Record("B.before");
            await next(cancellationToken);
            recorder.Record("B.after");
        }
    }

    private sealed class PriorityMinusPublishMiddleware(MiddlewareOrderRecorder recorder)
        : IPublishMiddleware<PublishContext>
    {
        public async ValueTask InvokeAsync(
            PublishContext context,
            PublishNext next,
            CancellationToken cancellationToken
        )
        {
            recorder.Record("minus.before");
            await next(cancellationToken);
            recorder.Record("minus.after");
        }
    }
}
