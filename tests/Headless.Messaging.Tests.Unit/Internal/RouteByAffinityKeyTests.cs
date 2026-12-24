// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests.Internal;

public sealed class RouteByAffinityKeyTests : TestBase
{
    private const string _OrderUpdatedName = "orders.updated";

    [Fact]
    public async Task should_stamp_routing_affinity_key_from_route_by_selector_on_bus_and_queue_and_let_explicit_option_win()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        services.ConfigureMessaging(messaging =>
            messaging
                .Message<OrderUpdated>(_OrderUpdatedName, MessageLanes.Both)
                .RouteBy(static m => $"order:{m.OrderId}")
        );

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var factory = provider.GetRequiredService<IMessagePublishRequestFactory>();

        var busPrepared = factory.Create(new OrderUpdated("42"), new PublishOptions());
        busPrepared.Message.Headers[Headers.RoutingAffinityKey].Should().Be("order:42");

        var queuePrepared = factory.Create(new OrderUpdated("42"), new QueueOptions(), lane: MessageLane.Queue);
        queuePrepared.Message.Headers[Headers.RoutingAffinityKey].Should().Be("order:42");

        var outboxPrepared = factory.Create(new OrderUpdated("42"), new OutboxOptions(), lane: MessageLane.Bus);
        outboxPrepared.Message.Headers[Headers.RoutingAffinityKey].Should().Be("order:42");

        // Explicit per-call RoutingAffinityKey takes precedence over RouteBy.
        var overridePrepared = factory.Create(
            new OrderUpdated("42"),
            new PublishOptions { RoutingAffinityKey = "override:99" }
        );
        overridePrepared.Message.Headers[Headers.RoutingAffinityKey].Should().Be("override:99");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task should_omit_routing_affinity_header_when_route_by_selector_returns_null_or_whitespace(string? key)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        services.ConfigureMessaging(messaging =>
            messaging.Message<OrderUpdated>(_OrderUpdatedName, MessageLanes.Both).RouteBy(_ => key)
        );

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var factory = provider.GetRequiredService<IMessagePublishRequestFactory>();
        var prepared = factory.Create(new OrderUpdated("42"), new PublishOptions());

        prepared.Message.Headers.Should().NotContainKey(Headers.RoutingAffinityKey);
    }

    [Fact]
    public async Task should_wrap_route_by_selector_exception_with_message_type()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        services.ConfigureMessaging(messaging =>
            messaging
                .Message<OrderUpdated>(_OrderUpdatedName, MessageLanes.Both)
                .RouteBy(static _ => throw new InvalidOperationException("boom"))
        );

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var factory = provider.GetRequiredService<IMessagePublishRequestFactory>();
        var act = () => factory.Create(new OrderUpdated("42"), new PublishOptions());

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*RouteBy selector failed*OrderUpdated*")
            .WithInnerException<InvalidOperationException>()
            .WithMessage("boom");
    }

    [Fact]
    public async Task should_validate_routing_affinity_key_derived_from_route_by()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        services.ConfigureMessaging(messaging =>
            messaging
                .Message<OrderUpdated>(_OrderUpdatedName, MessageLanes.Both)
                .RouteBy(static m => $"order:\n{m.OrderId}")
        );

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var factory = provider.GetRequiredService<IMessagePublishRequestFactory>();
        var act = () => factory.Create(new OrderUpdated("42"), new PublishOptions());

        act.Should().Throw<InvalidOperationException>().WithMessage("*control characters*");
    }

    [Fact]
    public async Task should_merge_identical_route_by_declarations_and_reject_conflicting_ones()
    {
        // Identical shared declaration merges cleanly.
        var matching = new ServiceCollection();
        matching.AddLogging();
        matching.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        matching.ConfigureMessaging(_DeclareOrderUpdated);
        matching.ConfigureMessaging(_DeclareOrderUpdated);

        await using (var provider = matching.BuildServiceProvider())
        {
            await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
            var registry = provider.GetRequiredService<IMessageMetadataRegistry>();
            registry
                .TryGet(new MessageRouteKey(typeof(OrderUpdated), _OrderUpdatedName, MessageLane.Bus), out var meta)
                .Should()
                .BeTrue();
            meta!.RoutingAffinityKeySelector.Should().NotBeNull();
        }

        // Conflicting RouteBy declarations fail bootstrap.
        var conflicting = new ServiceCollection();
        conflicting.AddLogging();
        conflicting.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        conflicting.ConfigureMessaging(messaging =>
            messaging.Message<OrderUpdated>(_OrderUpdatedName, MessageLanes.Both).RouteBy(static m => $"a:{m.OrderId}")
        );
        conflicting.ConfigureMessaging(messaging =>
            messaging.Message<OrderUpdated>(_OrderUpdatedName, MessageLanes.Both).RouteBy(static m => $"b:{m.OrderId}")
        );

        await using var conflictingProvider = conflicting.BuildServiceProvider();
        var act = () => conflictingProvider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*route set*");
    }

    [Fact]
    public void should_reject_null_selector_and_late_route_by_configuration()
    {
        var services = new ServiceCollection();
        IMessageContractBuilder<OrderUpdated>? captured = null;

        services.ConfigureMessaging(messaging =>
        {
            captured = messaging.Message<OrderUpdated>(_OrderUpdatedName, MessageLanes.Both);
            var nullAct = () => captured.RouteBy(null!);
            nullAct.Should().Throw<ArgumentNullException>().WithParameterName("selector");
        });

        var lateAct = () => captured!.RouteBy(static m => m.OrderId);
        lateAct.Should().Throw<InvalidOperationException>().WithMessage("*ConfigureMessaging*");
    }

    [Fact]
    public void should_merge_routing_affinity_key_selector_with_last_override_in_metadata_registry()
    {
        Func<object, string?> first = static _ => "first";
        Func<object, string?> second = static _ => "second";

        var registry = new MessageMetadataRegistry([
            new MessageRegistration(
                typeof(OrderUpdated),
                MessageLane.Bus,
                _OrderUpdatedName,
                CorrelationSelector: null,
                new Dictionary<Type, object>(),
                [],
                RoutingAffinityKeySelector: first
            ),
            new MessageRegistration(
                typeof(OrderUpdated),
                MessageLane.Bus,
                _OrderUpdatedName,
                CorrelationSelector: null,
                new Dictionary<Type, object>(),
                [],
                RoutingAffinityKeySelector: null
            ),
            new MessageRegistration(
                typeof(OrderUpdated),
                MessageLane.Bus,
                _OrderUpdatedName,
                CorrelationSelector: null,
                new Dictionary<Type, object>(),
                [],
                RoutingAffinityKeySelector: second
            ),
        ]);

        registry
            .TryGet(new MessageRouteKey(typeof(OrderUpdated), _OrderUpdatedName, MessageLane.Bus), out var metadata)
            .Should()
            .BeTrue();
        metadata!.RoutingAffinityKeySelector.Should().BeSameAs(second);
    }

    private static void _DeclareOrderUpdated(MessagingContributionBuilder messaging)
    {
        messaging.Message<OrderUpdated>(_OrderUpdatedName, MessageLanes.Both).RouteBy(static m => $"order:{m.OrderId}");
    }

    public sealed record OrderUpdated(string OrderId);
}
