// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Transactions;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Internal;

/// <summary>
/// Runtime enforcement of per-host lane restrictions across publish verbs, delivery modes, middleware rewrites,
/// batched outbox writes, keyed transports, and historical outbox relay.
/// </summary>
public sealed class MessageLaneRestrictionEnforcementTests : TestBase
{
    private const string _Prefix = "acme";
    private const string _QueueOnlyName = "workers.run";
    private const string _BusOnlyName = "events.announced";
    private const string _UnrestrictedName = "orders.placed";

    [Theory]
    [InlineData(DeliveryMode.Direct, false, false)]
    [InlineData(DeliveryMode.Durable, false, false)]
    [InlineData(DeliveryMode.Durable, true, false)]
    [InlineData(DeliveryMode.Durable, false, true)]
    public async Task should_reject_wrong_lane_publish_by_declared_type_across_delivery_modes_before_middleware_or_side_effects(
        DeliveryMode mode,
        bool delayed,
        bool scheduled
    )
    {
        // given — QueueOnlyWorker is restricted to Queue; middleware tracks if it ever runs
        var middleware = new RecordingMiddleware();
        await using var busTransport = new RecordingTransport(MessageLane.Bus);
        await using var host = _BuildHost(busTransport, middleware: middleware, configureBuilder: builder =>
            builder.AddBusPublishMiddleware<RecordingMiddleware>()
        );
        var bus = host.GetRequiredService<IBus>();
        var now = host.GetRequiredService<TimeProvider>().GetUtcNow();

        // when
        var act = () =>
            bus.PublishAsync(
                SignalTopic.FromRuntimeName<QueueOnlyWorker>(_QueueOnlyName),
                new QueueOnlyWorker("w1"),
                new PublishOptions
                {
                    DeliveryMode = mode,
                    Delay = delayed ? TimeSpan.FromMinutes(2) : null,
                    ScheduledAt = scheduled ? now.AddMinutes(5) : null,
                },
                AbortToken
            );

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(QueueOnlyWorker)}*Bus*Queue*");
        middleware.Invocations.Should().Be(0, "initial violation must fail before middleware runs");
        busTransport.Sent.Should().BeEmpty();
        (await _PublishedRowsAsync(host)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(MessageLane.Bus, "unrelated.alias", true)]
    [InlineData(MessageLane.Bus, _QueueOnlyName, false)]
    [InlineData(MessageLane.Bus, "WORKERS.RUN", false)]
    [InlineData(MessageLane.Queue, "unrelated.alias", true)]
    [InlineData(MessageLane.Queue, _BusOnlyName, false)]
    [InlineData(MessageLane.Queue, "EVENTS.ANNOUNCED", false)]
    public async Task should_reject_wrong_lane_send_with_explicit_name_in_both_directions_and_case_variants(
        MessageLane lane,
        string explicitName,
        bool useRestrictedType
    )
    {
        // given
        var middleware = new RecordingMiddleware();
        await using var host = _BuildHost(middleware: middleware, configureBuilder: builder =>
        {
            builder.AddBusPublishMiddleware<RecordingMiddleware>();
            builder.AddQueuePublishMiddleware<RecordingMiddleware>();
        });

        // when
        Func<Task<PublishReceipt>> act = lane switch
        {
            MessageLane.Bus when useRestrictedType => () =>
                host.GetRequiredService<IBus>()
                    .PublishAsync(
                        SignalTopic.FromRuntimeName<QueueOnlyWorker>(explicitName),
                        new QueueOnlyWorker("w1"),
                        AbortToken
                    ),
            MessageLane.Bus => () =>
                host.GetRequiredService<IBus>()
                    .PublishAsync(
                        SignalTopic.FromRuntimeName<UnrestrictedOrder>(explicitName),
                        new UnrestrictedOrder("o1"),
                        AbortToken
                    ),
            MessageLane.Queue when useRestrictedType => () =>
                host.GetRequiredService<IQueue>()
                    .EnqueueAsync(
                        SignalTopic.FromRuntimeName<BusOnlyAnnouncement>(explicitName),
                        new BusOnlyAnnouncement("a1"),
                        AbortToken
                    ),
            _ => () =>
                host.GetRequiredService<IQueue>()
                    .EnqueueAsync(
                        SignalTopic.FromRuntimeName<UnrestrictedOrder>(explicitName),
                        new UnrestrictedOrder("o1"),
                        AbortToken
                    ),
        };

        // then
        await act.Should().ThrowAsync<InvalidOperationException>();
        middleware.Invocations.Should().Be(0);
        (await _PublishedRowsAsync(host)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_enforce_the_host_policy_when_the_public_consumer_registry_is_replaced()
    {
        await using var host = _BuildHost(configureServices: services =>
            services.Replace(ServiceDescriptor.Singleton(Substitute.For<IConsumerRegistry>()))
        );
        var bus = host.GetRequiredService<IBus>();
        var publish = () =>
            bus.PublishAsync(
                SignalTopic.FromRuntimeName<QueueOnlyWorker>("other.name"),
                new QueueOnlyWorker("w1"),
                new PublishOptions { DeliveryMode = DeliveryMode.Durable },
                AbortToken
            );

        await publish.Should().ThrowAsync<InvalidOperationException>().WithMessage("*QueueOnlyWorker*Bus*Queue*");
        (await _PublishedRowsAsync(host)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_keep_reserved_names_when_the_public_consumer_registry_is_replaced()
    {
        await using var host = _BuildHost(configureServices: services =>
            services.Replace(ServiceDescriptor.Singleton(Substitute.For<IConsumerRegistry>()))
        );
        var registry = host.GetRequiredService<IRuntimeConsumerRegistry>();
        var subscribe = () =>
            registry.Register(
                SignalTopic.FromRuntimeName<UnrestrictedOrder>(_QueueOnlyName),
                (_, _, _) => ValueTask.FromResult(Result.Success),
                new RuntimeSubscriptionOptions { HandlerId = "runtime.alias" }
            );

        subscribe.Should().Throw<InvalidOperationException>().WithMessage("*acme.workers.run*Bus*Queue*");
        registry.GetDescriptors().Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_forbidden_keyed_and_enlisted_sends_before_storage_or_transport()
    {
        // given
        await using var host = _BuildHost(addNamedPartnerTransport: true);
        var partnerBus = host.GetRequiredKeyedService<IBus>("partner");
        var partnerQueue = host.GetRequiredKeyedService<IQueue>("partner");
        await host.GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                async (unit, _) =>
                {
                    // when
#pragma warning disable HF2001 // The test sends through the injected publishers on purpose, to prove that they apply the restriction too.
                    var keyedBus = () =>
                        partnerBus.PublishAsync(
                            SignalTopic.FromRuntimeName<QueueOnlyWorker>(_QueueOnlyName),
                            new QueueOnlyWorker("w1"),
                            AbortToken
                        );
                    var keyedQueue = () =>
                        partnerQueue.EnqueueAsync(
                            SignalTopic.FromRuntimeName<BusOnlyAnnouncement>(_BusOnlyName),
                            new BusOnlyAnnouncement("a1"),
                            AbortToken
                        );
#pragma warning restore HF2001
                    var enlistedBus = () =>
                        unit.Outbox.PublishAsync(
                            CommittedTopic.FromRuntimeName<QueueOnlyWorker>(_QueueOnlyName),
                            new QueueOnlyWorker("w1"),
                            new OutboxOptions { TransportName = "partner" },
                            AbortToken
                        );
                    var enlistedQueue = () =>
                        unit.Outbox.EnqueueAsync(
                            CommittedTopic.FromRuntimeName<BusOnlyAnnouncement>(_BusOnlyName),
                            new BusOnlyAnnouncement("a1"),
                            AbortToken
                        );

                    // then
                    await keyedBus
                        .Should()
                        .ThrowAsync<InvalidOperationException>()
                        .WithMessage($"*{nameof(QueueOnlyWorker)}*Bus*");
                    await keyedQueue
                        .Should()
                        .ThrowAsync<InvalidOperationException>()
                        .WithMessage($"*{nameof(BusOnlyAnnouncement)}*Queue*");
                    await enlistedBus
                        .Should()
                        .ThrowAsync<InvalidOperationException>()
                        .WithMessage($"*{nameof(QueueOnlyWorker)}*Bus*");
                    await enlistedQueue
                        .Should()
                        .ThrowAsync<InvalidOperationException>()
                        .WithMessage($"*{nameof(BusOnlyAnnouncement)}*Queue*");
                },
                AbortToken
            );
        (await _PublishedRowsAsync(host)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_forbidden_batched_publish_before_flushing_held_rows()
    {
        // given — a batch holds one valid row
        await using var host = _BuildHost(committed: true);
        await host.GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                async (unit, _) =>
                {
                    var publisher = host.GetRequiredService<MessagePublisher>();
                    await using var batch = new OutboxStoreBatch(publisher, unit);

                    // Hold one valid Bus-only publish.
                    await batch.PublishAsync(new BusOnlyAnnouncement("held-1"), options: null, AbortToken);
                    (await _PublishedRowsAsync(host)).Should().BeEmpty("the held row is still in the batch");

                    // when — attempt a forbidden publish of QueueOnlyWorker on Bus
                    var act = () => batch.PublishAsync(new QueueOnlyWorker("w1"), options: null, AbortToken);

                    // then — it fails BEFORE the batch flushes
                    await act.Should()
                        .ThrowAsync<InvalidOperationException>()
                        .WithMessage($"*{nameof(QueueOnlyWorker)}*Bus*");
                    // Rolling back proves the held row was never prematurely flushed to storage before the rejection.
                    await unit.RollbackAsync();
                },
                AbortToken
            );
        (await _PublishedRowsAsync(host)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("partner")]
    public async Task should_relay_historical_outbox_envelope_on_stored_lane_name_headers_and_transport_after_restriction(
        string? transportName
    )
    {
        // given — QueueOnlyWorker is now restricted to Queue on this host (new Bus sends are forbidden), yet a
        // pre-existing Bus outbox row for its derived destination still sits in storage while the broker resource exists
        await using var defaultBusTransport = new RecordingTransport(MessageLane.Bus);
        await using var partnerBusTransport = new RecordingTransport(MessageLane.Bus);
        await using var host = _BuildHost(
            defaultBusTransport,
            partnerBusTransport,
            addNamedPartnerTransport: transportName is not null
        );

        // Confirm new Bus publishes of QueueOnlyWorker are rejected on this host.
        var newSend = () =>
            host.GetRequiredService<IBus>()
                .PublishAsync(
                    SignalTopic.FromRuntimeName<QueueOnlyWorker>(_QueueOnlyName),
                    new QueueOnlyWorker("new"),
                    AbortToken
                );
        await newSend.Should().ThrowAsync<InvalidOperationException>();

        var storage = host.GetRequiredService<IDataStorage>();
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString("D"),
            [Headers.MessageName] = $"{_Prefix}.{_QueueOnlyName}",
            [Headers.ContractVersion] = "2",
            [Headers.Intent] = MessageLaneCompatibility.ToWireValue(MessageLane.Bus),
            ["x-legacy-trace"] = "trace-42",
        };
        var stored = await storage.StoreMessageAsync(
            $"{_Prefix}.{_QueueOnlyName}",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = new Message(headers, new QueueOnlyWorker("historical")),
                Content = string.Empty,
                Lane = MessageLane.Bus,
                TransportName = transportName,
            },
            transaction: null,
            cancellationToken: AbortToken
        );

        // when — the outbox relay dispatches the stored row
        var sender = host.GetRequiredService<IMessageSender>();
        var result = await sender.SendAsync(stored);

        // then — bypasses the new-send guard and delivers the exact stored lane, logical name, headers, and transport
        result.Succeeded.Should().BeTrue();
        var targetTransport = transportName is null ? defaultBusTransport : partnerBusTransport;
        var otherTransport = transportName is null ? partnerBusTransport : defaultBusTransport;

        otherTransport.Sent.Should().BeEmpty();
        var sent = targetTransport.Sent.Should().ContainSingle().Subject;
        sent.Headers[Headers.MessageName].Should().Be($"{_Prefix}.{_QueueOnlyName}");
        sent.Headers[Headers.Intent].Should().Be(MessageLaneCompatibility.ToWireValue(MessageLane.Bus));
        sent.Headers[Headers.ContractVersion].Should().Be("2");
        sent.Headers["x-legacy-trace"].Should().Be("trace-42");
    }

    [Fact]
    public async Task should_enforce_inline_single_lane_contracts_identically_across_sends_middleware_and_historical_relay()
    {
        // given — inline MessageLanes.Queue / MessageLanes.Bus with no RestrictTo<T>
        var middleware = new RecordingMiddleware();
        await using var defaultBusTransport = new RecordingTransport(MessageLane.Bus);
        await using var host = _BuildHost(
            defaultBusTransport,
            middleware: middleware,
            useInlineSingleLanes: true,
            configureBuilder: builder =>
            {
                builder.AddBusPublishMiddleware<RecordingMiddleware>();
                builder.AddQueuePublishMiddleware<RecordingMiddleware>();
            }
        );
        var bus = host.GetRequiredService<IBus>();
        var queue = host.GetRequiredService<IQueue>();

        // when / then — Bus send of inline Queue contract and Queue send of inline Bus contract fail before middleware
        var busSend = () =>
            bus.PublishAsync(
                SignalTopic.FromRuntimeName<QueueOnlyWorker>(_QueueOnlyName),
                new QueueOnlyWorker("w1"),
                AbortToken
            );
        var queueSend = () =>
            queue.EnqueueAsync(
                SignalTopic.FromRuntimeName<BusOnlyAnnouncement>(_BusOnlyName),
                new BusOnlyAnnouncement("a1"),
                AbortToken
            );
        var busAlias = () =>
            bus.PublishAsync(
                SignalTopic.FromRuntimeName<UnrestrictedOrder>("WORKERS.RUN"),
                new UnrestrictedOrder("o1"),
                AbortToken
            );

        await busSend
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(QueueOnlyWorker)}*Bus*Queue*");
        await queueSend
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(BusOnlyAnnouncement)}*Queue*Bus*");
        await busAlias
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{_Prefix}.{_QueueOnlyName}*Bus*");
        middleware.Invocations.Should().Be(0);
        defaultBusTransport.Sent.Should().BeEmpty();
        (await _PublishedRowsAsync(host)).Should().BeEmpty();

        // and historical outbox relay still delivers a stored Bus row for the now-Queue-only contract
        var storage = host.GetRequiredService<IDataStorage>();
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString("D"),
            [Headers.MessageName] = $"{_Prefix}.{_QueueOnlyName}",
            [Headers.ContractVersion] = "2",
            [Headers.Intent] = MessageLaneCompatibility.ToWireValue(MessageLane.Bus),
        };
        var stored = await storage.StoreMessageAsync(
            $"{_Prefix}.{_QueueOnlyName}",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = new Message(headers, new QueueOnlyWorker("historical")),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            transaction: null,
            cancellationToken: AbortToken
        );

        var relayResult = await host.GetRequiredService<IMessageSender>().SendAsync(stored);
        relayResult.Succeeded.Should().BeTrue();
        defaultBusTransport.Sent.Should().ContainSingle();
    }

    private static Topic<T> _Topic<T>(string name, bool committed)
        where T : class => committed ? CommittedTopic.FromRuntimeName<T>(name) : SignalTopic.FromRuntimeName<T>(name);

    private static ServiceProvider _BuildHost(
        RecordingTransport? defaultBusTransport = null,
        RecordingTransport? partnerBusTransport = null,
        RecordingMiddleware? middleware = null,
        bool addNamedPartnerTransport = false,
        bool useInlineSingleLanes = false,
        bool committed = false,
        Action<MessagingOptions>? configureOptions = null,
        Action<MessagingBuilder>? configureBuilder = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(
            new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero))
        );

        if (middleware is not null)
        {
            services.AddSingleton(middleware);
        }

        services.ConfigureMessaging(messaging =>
        {
            if (useInlineSingleLanes)
            {
                messaging.Message(_Topic<QueueOnlyWorker>(_QueueOnlyName, committed), MessageLanes.Queue, "2");
                messaging.Message(_Topic<BusOnlyAnnouncement>(_BusOnlyName, committed), MessageLanes.Bus, "1");
            }
            else
            {
                messaging.Message(_Topic<QueueOnlyWorker>(_QueueOnlyName, committed), MessageLanes.Both, "2");
                messaging.RestrictTo<QueueOnlyWorker>(MessageLane.Queue);

                messaging.Message(_Topic<BusOnlyAnnouncement>(_BusOnlyName, committed), MessageLanes.Both, "1");
                messaging.RestrictTo<BusOnlyAnnouncement>(MessageLane.Bus);
            }

            messaging.Message(_Topic<UnrestrictedOrder>(_UnrestrictedName, committed), MessageLanes.Both, "1");
        });

        var builder = services.AddHeadlessMessaging(setup =>
        {
            setup.Options.MessageNamePrefix = _Prefix;
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            if (addNamedPartnerTransport)
            {
                setup.AddTransport("partner").UseInMemory();
            }

            configureOptions?.Invoke(setup.Options);
        });

        configureBuilder?.Invoke(builder);

        if (defaultBusTransport is not null)
        {
            services.Replace(ServiceDescriptor.Singleton<IBusTransport>(defaultBusTransport));
        }

        if (addNamedPartnerTransport && partnerBusTransport is not null)
        {
            for (var i = services.Count - 1; i >= 0; i--)
            {
                if (
                    services[i].IsKeyedService
                    && Equals(services[i].ServiceKey, "partner")
                    && services[i].ServiceType == typeof(IBusTransport)
                )
                {
                    services.RemoveAt(i);
                }
            }

            services.AddKeyedSingleton<IBusTransport>("partner", partnerBusTransport);
        }

        configureServices?.Invoke(services);

        return services.BuildServiceProvider();
    }

    private static async Task<IReadOnlyList<MessageView>> _PublishedRowsAsync(IServiceProvider host)
    {
        var page = await host.GetRequiredService<IDataStorage>()
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Publish,
                    CurrentPage = 0,
                    PageSize = 20,
                },
                AbortToken
            );

        return page.Items;
    }

    private sealed record QueueOnlyWorker(string Id);

    private sealed record BusOnlyAnnouncement(string Id);

    private sealed record UnrestrictedOrder(string Id);

    private sealed class RecordingMiddleware : IPublishMiddleware<PublishContext>
    {
        public int Invocations { get; private set; }

        public ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken)
        {
            Invocations++;
            return next(cancellationToken);
        }
    }

    private sealed class RecordingTransport(MessageLane lane) : IBusTransport, IQueueTransport
    {
        public List<TransportMessage> Sent { get; } = [];

        public BrokerAddress BrokerAddress { get; } = new("Recording", $"recording-{lane}");

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
        {
            Sent.Add(message);
            return Task.FromResult(OperateResult.Success);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
