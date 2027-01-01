// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics.Metrics;
using System.Reflection;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Tests.Helpers;

namespace Tests.EveryInstance;

/// <summary>
/// Covers every-instance Bus delivery on a host running the in-memory transport: one client per process, a delivery
/// path that never touches storage, commit-and-log on a consumer failure, the capability gate for declared and runtime
/// consumers, and the subscription-established hook.
/// </summary>
public sealed class EveryInstanceDeliveryTests : TestBase
{
    [Fact]
    public async Task should_open_one_every_instance_client_per_process_when_consumer_thread_count_is_greater_than_one()
    {
        // given
        var factory = new RecordingFactory();
        await using var provider = _BuildHost(
            factory,
            configure: services =>
                services.ConfigureMessaging(m =>
                {
                    m.AddModule<PriceCacheModule>();
                    m.Message(StockChanged.Topic, MessageLanes.Bus);
                }),
            configureMessaging: setup =>
            {
                setup.Options.ConsumerThreadCount = 3;
                setup.AddConsumer<StockProjection>();
            }
        );

        // when
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        var instanceId = provider.GetRequiredService<MessagingInstanceId>().Value;
        var everyInstance = factory.Requests.Where(x => x.Kind is ConsumerSubscriptionKind.EveryInstance).ToList();
        everyInstance.Should().NotBeEmpty();
        everyInstance.Should().AllSatisfy(x => x.SubscriptionName.Should().Be(PriceCache.Identity));
        everyInstance.Should().AllSatisfy(x => x.InstanceId.Should().Be(instanceId));
        factory
            .SubscribedClients(PriceCache.Identity)
            .Should()
            .Be(1, "an every-instance subscription belongs to one process");
        factory
            .SubscribedClients(
                provider
                    .GetRequiredService<ConsumerRegistry>()
                    .GetAll()
                    .Single(x => x.ConsumerType == typeof(StockProjection))
                    .SubscriptionName
            )
            .Should()
            .Be(3, "competing subscriptions keep one client per consumer thread");
    }

    [Fact]
    public async Task should_deliver_every_instance_message_without_touching_received_storage()
    {
        // given
        var factory = new RecordingFactory();
        var storage = new StorageCallLog();
        await using var provider = _BuildHost(factory, configure: services =>
        {
            services.ConfigureMessaging(m => m.AddModule<PriceCacheModule>());
            _Decorate<IDataStorage>(services, inner => StorageRecorder.Wrap(inner, storage));
        });
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var probe = provider.GetRequiredService<EveryInstanceProbe>();

        // when
        await provider
            .GetRequiredService<IBus>()
            .PublishAsync(PriceChanged.Topic, new PriceChanged("sku-1"), cancellationToken: AbortToken);
        await Eventually.UntilAsync(
            () => probe.Consumed.Count == 1,
            TimeSpan.FromSeconds(10),
            cancellationToken: AbortToken
        );

        // then
        probe.Consumed.Should().Equal("sku-1");
        storage.ReceivedWrites.Should().BeEmpty("an every-instance delivery keeps no inbox or received row");
        await Eventually.UntilAsync(
            () => factory.Commits(PriceCache.Identity) == 1,
            TimeSpan.FromSeconds(10),
            cancellationToken: AbortToken
        );
        factory.Rejects(PriceCache.Identity).Should().Be(0);
    }

    [Theory]
    [InlineData(PriceCache.FailingSku)]
    [InlineData(PriceCache.RefusedSku)]
    public async Task should_commit_and_count_a_failed_every_instance_delivery_without_retry(string failingSku)
    {
        // given
        var factory = new RecordingFactory();
        var storage = new StorageCallLog();
        var outcomes = new ConcurrentBag<string>();
        using var listener = _ListenToEveryInstanceOutcomes(PriceCache.Identity, outcomes);
        await using var provider = _BuildHost(factory, configure: services =>
        {
            services.ConfigureMessaging(m => m.AddModule<PriceCacheModule>());
            _Decorate<IDataStorage>(services, inner => StorageRecorder.Wrap(inner, storage));
        });
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var probe = provider.GetRequiredService<EveryInstanceProbe>();
        var bus = provider.GetRequiredService<IBus>();

        // when
        await bus.PublishAsync(PriceChanged.Topic, new PriceChanged(failingSku), cancellationToken: AbortToken);
        await bus.PublishAsync(PriceChanged.Topic, new PriceChanged("sku-2"), cancellationToken: AbortToken);
        await Eventually.UntilAsync(
            () => probe.Consumed.Contains("sku-2", StringComparer.Ordinal) && factory.Commits(PriceCache.Identity) == 2,
            TimeSpan.FromSeconds(10),
            cancellationToken: AbortToken
        );

        // then
        probe.Consumed.Should().Equal(failingSku, "sku-2");
        factory
            .Rejects(PriceCache.Identity)
            .Should()
            .Be(0, "a failed every-instance delivery is committed, not requeued");
        storage.ReceivedWrites.Should().BeEmpty("a failed every-instance delivery keeps no retry row");
        outcomes.Should().BeEquivalentTo(["failed", "succeeded"]);
    }

    [Fact]
    public async Task should_commit_and_count_a_fault_outside_the_consumer_without_rejecting()
    {
        // given
        var factory = new RecordingFactory();
        var outcomes = new ConcurrentBag<string>();
        using var listener = _ListenToEveryInstanceOutcomes(PriceCache.Identity, outcomes);
        await using var provider = _BuildHost(factory, configure: services =>
            services.ConfigureMessaging(m => m.AddModule<PriceCacheModule>())
        );
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var probe = provider.GetRequiredService<EveryInstanceProbe>();

        // A read-only header bag makes the core's own header stamp throw before the consumer runs: a fault outside
        // the consumer, which a transport that requeues on reject would otherwise redeliver forever.
        var message = new TransportMessage(
            new ReadOnlyDictionary<string, string?>(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = "fault-1",
                    [Headers.MessageName] = probe.Established[0].MessageNames[0],
                }
            ),
            ReadOnlyMemory<byte>.Empty
        );

        // when
        await factory.LatestClient(PriceCache.Identity).DeliverAsync(message, RecordingClient.OutOfBandSender);

        // then
        factory.Rejects(PriceCache.Identity).Should().Be(0, "a requeue would redeliver the same fault forever");
        factory.Commits(PriceCache.Identity).Should().Be(1);
        probe.Consumed.Should().BeEmpty();
        outcomes.Should().BeEquivalentTo(["dropped"]);
    }

    [Fact]
    public async Task should_commit_without_consuming_when_every_instance_delivery_deadline_passed()
    {
        // given
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var factory = new RecordingFactory();
        var outcomes = new ConcurrentBag<string>();
        using var listener = _ListenToEveryInstanceOutcomes(PriceCache.Identity, outcomes);
        await using var provider = _BuildHost(factory, configure: services =>
            services.ConfigureMessaging(m => m.AddModule<PriceCacheModule>()).AddSingleton<TimeProvider>(clock)
        );
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var probe = provider.GetRequiredService<EveryInstanceProbe>();
        var message = _PriceMessage(
            "expired-1",
            probe.Established[0].MessageNames[0],
            "sku-1",
            clock.GetUtcNow().AddSeconds(-1)
        );

        // when
        await factory.LatestClient(PriceCache.Identity).DeliverAsync(message, RecordingClient.OutOfBandSender);

        // then — committed and dropped before any middleware or consumer
        factory.Commits(PriceCache.Identity).Should().Be(1);
        factory.Rejects(PriceCache.Identity).Should().Be(0);
        probe.Consumed.Should().BeEmpty();
        outcomes.Should().BeEquivalentTo(["dropped"]);
    }

    [Fact]
    public async Task should_drop_an_every_instance_delivery_whose_deadline_passes_while_it_waits_for_a_rate_limit()
    {
        // given — one permit per 250ms window, spent by the first delivery; the second passes receive under the fake
        // app clock, blocks on the rate limiter, and expires once the clock advances before the window renews
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var factory = new RecordingFactory();
        var outcomes = new ConcurrentBag<string>();
        using var logs = new RecordingLoggerProvider();
        using var listener = _ListenToEveryInstanceOutcomes(PriceCache.Identity, outcomes);
        await using var provider = _BuildHost(factory, configure: services =>
            services
                .ConfigureMessaging(m =>
                {
                    m.AddModule<PriceCacheModule>();
                    m.Tune(PriceCache.Identity, c =>
                        c.RateLimit(ConsumerRateLimit.FixedWindow(1, TimeSpan.FromMilliseconds(250)))
                    );
                })
                .AddSingleton<TimeProvider>(clock)
                .AddSingleton<ILoggerProvider>(logs)
        );
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var probe = provider.GetRequiredService<EveryInstanceProbe>();
        var client = factory.LatestClient(PriceCache.Identity);
        var messageName = probe.Established[0].MessageNames[0];

        // when
        await client.DeliverAsync(
            _PriceMessage("live-1", messageName, "sku-1", deliverBy: null),
            RecordingClient.OutOfBandSender
        );
        var throttled = client.DeliverAsync(
            _PriceMessage("throttled-1", messageName, "sku-2", clock.GetUtcNow().AddSeconds(1)),
            RecordingClient.OutOfBandSender
        );
        clock.Advance(TimeSpan.FromSeconds(2));
        await throttled;

        // then — accepted on receive, dropped after the wait, never consumed
        probe.Consumed.Should().Equal("sku-1");
        factory.Commits(PriceCache.Identity).Should().Be(2);
        outcomes.Should().BeEquivalentTo(["succeeded", "dropped"]);
        logs.Entries.Should().Contain(x => x.EventId.Id == 4132).And.NotContain(x => x.EventId.Id == 4126);
    }

    [Fact]
    public async Task should_reject_without_fault_telemetry_when_every_instance_receive_middleware_cancels_swapped_token()
    {
        // given — receive middleware swaps the delivery token for a request-local token and cancels it while the host
        // is still running
        var factory = new RecordingFactory();
        var outcomes = new ConcurrentBag<string>();
        using var logs = new RecordingLoggerProvider();
        using var listener = _ListenToEveryInstanceOutcomes(PriceCache.Identity, outcomes);
        using var swappedCts = new CancellationTokenSource();
        var middlewareState = new DeliverByMiddlewareState
        {
            Action = _ => swappedCts.Cancel(),
            NextToken = swappedCts.Token,
        };

        await using var provider = _BuildHost(factory, configure: services =>
        {
            services
                .ConfigureMessaging(m => m.AddModule<PriceCacheModule>())
                .AddSingleton<ILoggerProvider>(logs)
                .AddSingleton(middlewareState);
            new MessagingBuilder(services).AddReceiveMiddleware<DeliverByOverrideMiddleware>();
        });
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var probe = provider.GetRequiredService<EveryInstanceProbe>();
        var client = factory.LatestClient(PriceCache.Identity);
        var messageName = probe.Established[0].MessageNames[0];

        // when
        await client.DeliverAsync(
            _PriceMessage("cancelled-1", messageName, "sku-1", deliverBy: null),
            RecordingClient.OutOfBandSender
        );

        // then — treated as a cancelled delivery, rejected back without fault telemetry or dropped outcome
        factory.Rejects(PriceCache.Identity).Should().Be(1);
        factory.Commits(PriceCache.Identity).Should().Be(0);
        probe.Consumed.Should().BeEmpty();
        outcomes.Should().BeEmpty();
        logs.Entries.Should()
            .NotContain(x => string.Equals(x.EventId.Name, "EveryInstanceDeliveryFaulted", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_evaluate_post_rate_limit_expiry_from_post_middleware_headers(bool middlewareAddsDeadline)
    {
        // given — one permit per 250ms window, spent by the first delivery; receive middleware either adds a
        // DeliverBy header that expires during the rate-limit wait, or removes an expiring wire DeliverBy header
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var factory = new RecordingFactory();
        var outcomes = new ConcurrentBag<string>();
        using var listener = _ListenToEveryInstanceOutcomes(PriceCache.Identity, outcomes);
        var deadlineOverride = new DeliverByMiddlewareState
        {
            Action = middlewareAddsDeadline
                ? ctx =>
                {
                    if (string.Equals(ctx.MessageId, "throttled-1", StringComparison.Ordinal))
                    {
                        ctx.SetHeader(Headers.DeliverBy, clock.GetUtcNow().AddSeconds(1).ToString("O"));
                    }
                }
                : ctx =>
                {
                    if (string.Equals(ctx.MessageId, "throttled-1", StringComparison.Ordinal))
                    {
                        ctx.RemoveHeader(Headers.DeliverBy);
                    }
                },
        };

        await using var provider = _BuildHost(factory, configure: services =>
        {
            services
                .ConfigureMessaging(m =>
                {
                    m.AddModule<PriceCacheModule>();
                    m.Tune(PriceCache.Identity, c =>
                        c.RateLimit(ConsumerRateLimit.FixedWindow(1, TimeSpan.FromMilliseconds(250)))
                    );
                })
                .AddSingleton<TimeProvider>(clock)
                .AddSingleton(deadlineOverride);
            new MessagingBuilder(services).AddReceiveMiddleware<DeliverByOverrideMiddleware>();
        });
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var probe = provider.GetRequiredService<EveryInstanceProbe>();
        var client = factory.LatestClient(PriceCache.Identity);
        var messageName = probe.Established[0].MessageNames[0];

        // when
        await client.DeliverAsync(
            _PriceMessage("live-1", messageName, "sku-1", deliverBy: null),
            RecordingClient.OutOfBandSender
        );
        var wireDeliverBy = middlewareAddsDeadline ? (DateTimeOffset?)null : clock.GetUtcNow().AddSeconds(1);
        var throttled = client.DeliverAsync(
            _PriceMessage("throttled-1", messageName, "sku-2", wireDeliverBy),
            RecordingClient.OutOfBandSender
        );
        clock.Advance(TimeSpan.FromSeconds(2));
        await throttled;

        // then
        factory.Commits(PriceCache.Identity).Should().Be(2);
        if (middlewareAddsDeadline)
        {
            probe.Consumed.Should().Equal("sku-1");
            outcomes.Should().BeEquivalentTo(["succeeded", "dropped"]);
        }
        else
        {
            probe.Consumed.Should().Equal("sku-1", "sku-2");
            outcomes.Should().BeEquivalentTo(["succeeded", "succeeded"]);
        }
    }

    [Fact]
    public async Task should_finish_startup_when_a_subscription_hook_never_returns()
    {
        // given
        var backoffClock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var factory = new RecordingFactory();
        await using var provider = _BuildHost(
            factory,
            configure: services =>
                services
                    .ConfigureMessaging(m => m.AddModule<StalledPriceCacheModule>())
                    .AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, backoffClock),
            configureMessaging: setup => setup.Options.SubscriptionEstablishedTimeout = TimeSpan.FromMilliseconds(200)
        );
        var probe = provider.GetRequiredService<EveryInstanceProbe>();

        // when
        var bootstrap = provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        await Eventually.UntilAsync(
            () => probe.Established.Count == 1,
            TimeSpan.FromSeconds(10),
            cancellationToken: AbortToken
        );
        backoffClock.Advance(TimeSpan.FromMilliseconds(200));

        // then
        await bootstrap.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        probe.Established.Should().ContainSingle();
    }

    [Fact]
    public async Task should_not_deadlock_when_a_subscription_hook_attaches_a_runtime_subscription()
    {
        // given
        var factory = new RecordingFactory();
        await using var provider = _BuildHost(factory, configure: services =>
            services.ConfigureMessaging(m => m.AddModule<AttachingPriceCacheModule>())
        );
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var probe = provider.GetRequiredService<EveryInstanceProbe>();
        var registry = provider.GetRequiredService<IRuntimeConsumerRegistry>();

        // when: the core rebuilds its clients, as after a broker failure, and the rebuilt subscription's hook attaches
        // a runtime subscription while the rebuild still holds the restart gate
        await provider
            .GetRequiredService<IConsumerRegister>()
            .ReStartAsync(force: true, AbortToken)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then: the attachment starts its own client, and the subscription whose hook made it is not rebuilt again
        await Eventually.UntilAsync(
            () =>
                registry.GetDescriptors() is [var attached]
                && factory.SubscribedClients(attached.SubscriptionName) == 1,
            TimeSpan.FromSeconds(10),
            cancellationToken: AbortToken
        );
        probe.Established.Select(x => x.Generation).Should().Equal(1, 2);
    }

    [Fact]
    public async Task should_not_deadlock_when_a_topology_change_rebuilds_a_group_whose_hook_attaches_a_subscription()
    {
        // given
        var factory = new RecordingFactory();
        await using var provider = _BuildHost(factory, configure: services =>
            services.ConfigureMessaging(m => m.AddModule<AttachingPriceCacheModule>())
        );
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var probe = provider.GetRequiredService<EveryInstanceProbe>();
        var registry = provider.GetRequiredService<IRuntimeConsumerRegistry>();

        // when: a runtime subscription joins the hooked consumer's subscription, which rebuilds that group while the
        // subscriber still holds its mutation lock, and the rebuilt group's hook attaches another subscription
        await using var handle = await provider
            .GetRequiredService<IRuntimeSubscriber>()
            .SubscribeAsync<StockChanged>(
                StockChanged.Topic,
                (_, _, _) => ValueTask.FromResult(Result.Success),
                new RuntimeSubscriptionOptions
                {
                    HandlerId = "tests.joining-stock",
                    Identity = AttachingPriceCache.Identity,
                    EveryInstance = true,
                },
                AbortToken
            )
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then: the hook's own subscription attaches once the first one releases the lock
        await Eventually.UntilAsync(
            () =>
                registry.GetDescriptors().Count == 2
                && registry
                    .GetDescriptors()
                    .Any(x =>
                        string.Equals(x.HandlerId, "tests.hook-attached", StringComparison.Ordinal)
                        && factory.SubscribedClients(x.SubscriptionName) == 1
                    ),
            TimeSpan.FromSeconds(10),
            cancellationToken: AbortToken
        );
        probe.Established.Select(x => x.Generation).Should().Equal(1, 2);
    }

    [Fact]
    public async Task should_keep_the_generated_subscription_hook_when_a_hand_written_module_declares_the_consumer_first()
    {
        // given: the hand-written declaration carries no hook and registers before the generated-style one
        var factory = new RecordingFactory();
        await using var provider = _BuildHost(factory, configure: services =>
            services.ConfigureMessaging(m => m.AddModule<HooklessPriceCacheModule>().AddModule<PriceCacheModule>())
        );

        // when
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        provider.GetRequiredService<EveryInstanceProbe>().Established.Should().ContainSingle();
    }

    [Fact]
    public async Task should_not_reestablish_an_unrelated_every_instance_consumer_when_a_runtime_subscription_attaches()
    {
        // given
        var factory = new RecordingFactory();
        await using var provider = _BuildHost(factory, configure: services =>
            services.ConfigureMessaging(m => m.AddModule<PriceCacheModule>())
        );
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var probe = provider.GetRequiredService<EveryInstanceProbe>();
        var priceCacheClients = factory.Requests.Count(x =>
            string.Equals(x.SubscriptionName, PriceCache.Identity, StringComparison.Ordinal)
        );

        // when
        await using var handle = await provider
            .GetRequiredService<IRuntimeSubscriber>()
            .SubscribeAsync<PriceChanged>(
                PriceChanged.Topic,
                (_, _, _) => ValueTask.FromResult(Result.Success),
                new RuntimeSubscriptionOptions { HandlerId = "tests.runtime-price", EveryInstance = true },
                AbortToken
            );

        // then: only the attached subscription got a client; the price cache kept its clients, so its hook (and a
        // local cache it would flush) never ran again
        factory.SubscribedClients(handle.Identity).Should().Be(1);
        factory
            .Requests.Count(x => string.Equals(x.SubscriptionName, PriceCache.Identity, StringComparison.Ordinal))
            .Should()
            .Be(priceCacheClients);
        factory.ShutDownClients(PriceCache.Identity).Should().Be(0);
        probe.Established.Should().ContainSingle().Which.Generation.Should().Be(1);
    }

    [Fact]
    public async Task should_undo_a_runtime_subscription_and_keep_unrelated_groups_when_its_group_fails_to_start()
    {
        // given
        var factory = new RecordingFactory();
        await using var provider = _BuildHost(factory, configure: services =>
            services.ConfigureMessaging(m => m.AddModule<PriceCacheModule>())
        );
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var probe = provider.GetRequiredService<EveryInstanceProbe>();
        const string failing = "tests.failing-runtime";
        factory.FailCreation(failing);

        // when
        var subscribe = async () =>
            await provider
                .GetRequiredService<IRuntimeSubscriber>()
                .SubscribeAsync<PriceChanged>(
                    PriceChanged.Topic,
                    (_, _, _) => ValueTask.FromResult(Result.Success),
                    new RuntimeSubscriptionOptions
                    {
                        HandlerId = failing,
                        Identity = failing,
                        EveryInstance = true,
                    },
                    AbortToken
                );

        // then: the caller sees the failure and nothing of the subscription stays, so the host is as healthy as
        // before, and the group that was not part of the change keeps its clients
        await subscribe.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*'{failing}'*");
        provider.GetRequiredService<IRuntimeConsumerRegistry>().GetDescriptors().Should().BeEmpty();
        provider.GetRequiredService<IConsumerRegister>().IsHealthy().Should().BeTrue();
        factory.ShutDownClients(PriceCache.Identity).Should().Be(0);
        probe.Established.Should().ContainSingle();
    }

    [Fact]
    public async Task should_stop_only_the_clients_of_a_detached_runtime_subscription()
    {
        // given
        var factory = new RecordingFactory();
        await using var provider = _BuildHost(factory, configure: services =>
            services.ConfigureMessaging(m => m.AddModule<PriceCacheModule>())
        );
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var probe = provider.GetRequiredService<EveryInstanceProbe>();
        var handle = await provider
            .GetRequiredService<IRuntimeSubscriber>()
            .SubscribeAsync<PriceChanged>(
                PriceChanged.Topic,
                (_, _, _) => ValueTask.FromResult(Result.Success),
                new RuntimeSubscriptionOptions { HandlerId = "tests.runtime-price", EveryInstance = true },
                AbortToken
            );

        // when
        await handle.DisposeAsync();

        // then
        factory.ShutDownClients(handle.Identity).Should().Be(1);
        factory.ShutDownClients(PriceCache.Identity).Should().Be(0);
        probe.Established.Should().ContainSingle();
    }

    [Fact]
    public async Task should_reject_every_instance_consumer_at_startup_before_any_client_on_a_transport_without_support()
    {
        // given
        var factory = new RecordingFactory();
        await using var provider = _BuildHost(factory, configure: services =>
        {
            services.ConfigureMessaging(m => m.AddModule<PriceCacheModule>());
            _DeclareTransportWithoutEveryInstance(services);
        });

        // when
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<MessagingConfigurationException>()).WithMessage(
            $"*'{PriceCache.Identity}'*'{_UnsupportingProvider}'*"
        );
        factory.Requests.Should().BeEmpty("the gate runs before any consumer client, and so any broker object, exists");
    }

    [Fact]
    public async Task should_reject_an_every_instance_runtime_subscription_on_a_transport_without_support()
    {
        // given
        var factory = new RecordingFactory();
        await using var provider = _BuildHost(factory, configure: _DeclareTransportWithoutEveryInstance);
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var subscriber = provider.GetRequiredService<IRuntimeSubscriber>();

        // when
        var act = async () =>
            await subscriber.SubscribeAsync<PriceChanged>(
                PriceChanged.Topic,
                (_, _, _) => ValueTask.FromResult(Result.Success),
                new RuntimeSubscriptionOptions { HandlerId = "tests.runtime-price", EveryInstance = true },
                AbortToken
            );

        // then
        (await act.Should().ThrowAsync<MessagingConfigurationException>()).WithMessage($"*'{_UnsupportingProvider}'*");
        factory.Requests.Should().BeEmpty();
        provider.GetRequiredService<IRuntimeConsumerRegistry>().GetDescriptors().Should().BeEmpty();
    }

    [Fact]
    public async Task should_name_an_every_instance_runtime_subscription_after_its_explicit_identity()
    {
        // given
        var factory = new RecordingFactory();
        await using var provider = _BuildHost(factory);
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // when
        await using var handle = await provider
            .GetRequiredService<IRuntimeSubscriber>()
            .SubscribeAsync<PriceChanged>(
                PriceChanged.Topic,
                (_, _, _) => ValueTask.FromResult(Result.Success),
                new RuntimeSubscriptionOptions
                {
                    HandlerId = "tests.runtime-price",
                    Identity = "tests.shared-price",
                    EveryInstance = true,
                },
                AbortToken
            );

        // then: the identity names the subscription, and each process still derives its own broker object from it.
        handle.Identity.Should().Be("tests.shared-price");
        factory
            .Requests.Where(x => x.Kind is ConsumerSubscriptionKind.EveryInstance)
            .Select(x => x.SubscriptionName)
            .Distinct(StringComparer.Ordinal)
            .Should()
            .Equal("tests.shared-price");
    }

    [Fact]
    public async Task should_deliver_an_every_instance_runtime_subscription_through_its_own_client_without_storage()
    {
        // given
        var factory = new RecordingFactory();
        var storage = new StorageCallLog();
        await using var provider = _BuildHost(factory, configure: services =>
            _Decorate<IDataStorage>(services, inner => StorageRecorder.Wrap(inner, storage))
        );
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var received = new ConcurrentQueue<string>();

        // when
        await using var handle = await provider
            .GetRequiredService<IRuntimeSubscriber>()
            .SubscribeAsync<PriceChanged>(
                PriceChanged.Topic,
                (context, _, _) =>
                {
                    received.Enqueue(context.Message.Sku);
                    return ValueTask.FromResult(Result.Success);
                },
                new RuntimeSubscriptionOptions { HandlerId = "tests.runtime-price", EveryInstance = true },
                AbortToken
            );
        await provider
            .GetRequiredService<IBus>()
            .PublishAsync(PriceChanged.Topic, new PriceChanged("sku-9"), cancellationToken: AbortToken);
        await Eventually.UntilAsync(() => received.Count == 1, TimeSpan.FromSeconds(10), cancellationToken: AbortToken);

        // then
        received.Should().Equal("sku-9");
        factory
            .Requests.Where(x => x.Kind is ConsumerSubscriptionKind.EveryInstance)
            .Should()
            .OnlyContain(x => x.SubscriptionName == handle.Identity);
        storage.ReceivedWrites.Should().BeEmpty();
    }

    [Fact]
    public async Task should_call_the_subscription_hook_on_start_on_rebuild_and_on_a_client_reported_reconnect()
    {
        // given
        var factory = new RecordingFactory();
        await using var provider = _BuildHost(factory, configure: services =>
            services.ConfigureMessaging(m => m.AddModule<PriceCacheModule>())
        );
        var probe = provider.GetRequiredService<EveryInstanceProbe>();

        // when: the host starts
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        probe.Established.Should().ContainSingle();
        probe
            .Established.Should()
            .HaveElementAt(
                0,
                new SubscriptionEstablishedContext(PriceCache.Identity, probe.Established[0].MessageNames, false, 1)
            );
        probe.Established[0].MessageNames.Should().ContainSingle().Which.Should().EndWith(nameof(PriceChanged));

        // when: the core rebuilds its clients, as after a broker failure
        await provider.GetRequiredService<IConsumerRegister>().ReStartAsync(force: true, AbortToken);

        // then
        await Eventually.UntilAsync(
            () => probe.Established.Count == 2,
            TimeSpan.FromSeconds(10),
            cancellationToken: AbortToken
        );
        probe.Established[1].IsReconnect.Should().BeTrue();
        probe.Established[1].Generation.Should().Be(2);

        // when: the live client reports that it recovered its subscription on its own
        await factory.LatestClient(PriceCache.Identity).RaiseReestablishedAsync(AbortToken);

        // then
        probe.Established.Should().HaveCount(3);
        probe.Established[2].IsReconnect.Should().BeTrue();
        probe.Established[2].Generation.Should().Be(3);
    }

    [Fact]
    public async Task should_not_call_the_subscription_hook_of_a_competing_consumer()
    {
        // given
        var factory = new RecordingFactory();
        await using var provider = _BuildHost(factory, configure: services =>
            services.ConfigureMessaging(m => m.AddModule<CompetingPriceCacheModule>())
        );

        // when
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        provider.GetRequiredService<EveryInstanceProbe>().Established.Should().BeEmpty();
        factory.Requests.Should().OnlyContain(x => x.Kind == ConsumerSubscriptionKind.Competing);
    }

    [Fact]
    public async Task should_not_require_an_inbox_guarantee_for_a_host_whose_only_consumers_are_every_instance()
    {
        // given
        var factory = new RecordingFactory();
        await using var provider = _BuildHost(
            factory,
            configure: services => services.ConfigureMessaging(m => m.AddModule<PriceCacheModule>()),
            configureMessaging: setup => setup.Options.MinimumInboxGuarantee = InboxGuarantee.Transactional
        );

        // when
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        await act.Should().NotThrowAsync("every-instance consumers keep no inbox state");
    }

    private const string _UnsupportingProvider = "NoEveryInstance";

    private ServiceProvider _BuildHost(
        RecordingFactory factory,
        Action<IServiceCollection>? configure = null,
        Action<MessagingSetupBuilder>? configureMessaging = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(LoggerProvider));
        services.AddSingleton<EveryInstanceProbe>();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            configureMessaging?.Invoke(setup);
        });
        configure?.Invoke(services);
        _Decorate<IConsumerClientFactory>(services, factory.Wrap);

        return services.BuildServiceProvider();
    }

    private static TransportMessage _PriceMessage(
        string messageId,
        string messageName,
        string sku,
        DateTimeOffset? deliverBy
    )
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = messageId,
            [Headers.MessageName] = messageName,
        };
        if (deliverBy is { } deadline)
        {
            headers[Headers.DeliverBy] = deadline.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }

        return new TransportMessage(headers, System.Text.Encoding.UTF8.GetBytes($"{{\"Sku\":\"{sku}\"}}"));
    }

    private static void _DeclareTransportWithoutEveryInstance(IServiceCollection services)
    {
        var declared = services
            .Where(x =>
                x.ImplementationInstance is MessagingProviderCapabilities { Role: MessagingProviderRole.Transport }
            )
            .ToList();
        foreach (var descriptor in declared)
        {
            services.Remove(descriptor);
        }

        services.AddMessagingProviderCapabilities(
            MessagingProviderCapabilities.Transport(
                _UnsupportingProvider,
                [MessageLane.Bus, MessageLane.Queue],
                supportsIndependentLaneTopology: true
            )
        );
    }

    private static void _Decorate<TService>(IServiceCollection services, Func<TService, TService> wrap)
        where TService : class
    {
        var inner = services.Last(x => x.ServiceType == typeof(TService));
        services.Remove(inner);
        services.AddSingleton(sp =>
            wrap(
                (TService)(
                    inner.ImplementationInstance
                    ?? inner.ImplementationFactory?.Invoke(sp)
                    ?? ActivatorUtilities.CreateInstance(sp, inner.ImplementationType!)
                )
            )
        );
    }

    private static MeterListener _ListenToEveryInstanceOutcomes(string consumerIdentity, ConcurrentBag<string> outcomes)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (
                    string.Equals(instrument.Meter.Name, MessagingDiagnostics.SourceName, StringComparison.Ordinal)
                    && string.Equals(
                        instrument.Name,
                        MessagingMetrics.EveryInstanceDeliveriesName,
                        StringComparison.Ordinal
                    )
                )
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>(
            (_, _, tags, _) =>
            {
                string? identity = null;
                string? outcome = null;
                foreach (var tag in tags)
                {
                    if (string.Equals(tag.Key, MessagingMetrics.TagConsumerGroupName, StringComparison.Ordinal))
                    {
                        identity = tag.Value as string;
                    }
                    else if (string.Equals(tag.Key, MessagingMetrics.TagEveryInstanceOutcome, StringComparison.Ordinal))
                    {
                        outcome = tag.Value as string;
                    }
                }

                if (string.Equals(identity, consumerIdentity, StringComparison.Ordinal) && outcome is not null)
                {
                    outcomes.Add(outcome);
                }
            }
        );
        listener.Start();
        return listener;
    }

    /// <summary>Records every consumer client request and wraps each client so a test can count settlements.</summary>
    private sealed class RecordingFactory
    {
        private readonly ConcurrentQueue<ConsumerClientRequest> _requests = new();
        private readonly ConcurrentQueue<RecordingClient> _clients = new();
        private volatile string? _failingSubscription;

        /// <summary>Makes every later client of <paramref name="subscriptionName"/> fail to be created.</summary>
        public void FailCreation(string subscriptionName) => _failingSubscription = subscriptionName;

        public IReadOnlyList<ConsumerClientRequest> Requests => [.. _requests];

        public IConsumerClientFactory Wrap(IConsumerClientFactory inner) => new Recorder(this, inner);

        public int SubscribedClients(string subscriptionName) =>
            _clients.Count(x =>
                x.Subscribed && string.Equals(x.Request.SubscriptionName, subscriptionName, StringComparison.Ordinal)
            );

        /// <summary>The subscribed clients of a subscription that the core has since shut down.</summary>
        public int ShutDownClients(string subscriptionName) => _For(subscriptionName).Count(x => x.ShutDown);

        public int Commits(string subscriptionName) => _For(subscriptionName).Sum(x => x.CommitCount);

        public int Rejects(string subscriptionName) => _For(subscriptionName).Sum(x => x.RejectCount);

        public RecordingClient LatestClient(string subscriptionName) => _For(subscriptionName).Last(x => x.Subscribed);

        private IEnumerable<RecordingClient> _For(string subscriptionName) =>
            _clients.Where(x => string.Equals(x.Request.SubscriptionName, subscriptionName, StringComparison.Ordinal));

        private sealed class Recorder(RecordingFactory owner, IConsumerClientFactory inner) : IConsumerClientFactory
        {
            public async Task<IConsumerClient> CreateAsync(
                ConsumerClientRequest request,
                CancellationToken cancellationToken = default
            )
            {
                owner._requests.Enqueue(request);
                if (string.Equals(request.SubscriptionName, owner._failingSubscription, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Client creation for '{request.SubscriptionName}' failed.");
                }

                var client = new RecordingClient(request, await inner.CreateAsync(request, cancellationToken));
                owner._clients.Enqueue(client);
                return client;
            }
        }
    }

    /// <summary>Forwards to the transport's client and counts what the core asked of it.</summary>
    private sealed class RecordingClient(ConsumerClientRequest request, IConsumerClient inner) : IConsumerClient
    {
        /// <summary>Marks a delivery the test injects, which the transport underneath never saw.</summary>
        public static readonly object OutOfBandSender = new();

        private int _commits;
        private int _rejects;
        private Func<CancellationToken, Task>? _onReestablished;
        private Func<TransportMessage, object?, Task>? _onMessage;

        public ConsumerClientRequest Request { get; } = request;

        public bool Subscribed { get; private set; }

        public bool ShutDown { get; private set; }

        public int CommitCount => Volatile.Read(ref _commits);

        public int RejectCount => Volatile.Read(ref _rejects);

        public BrokerAddress BrokerAddress => inner.BrokerAddress;

        public Func<TransportMessage, object?, Task>? OnMessageCallback => inner.OnMessageCallback;

        public Action<LogMessageEventArgs>? OnLogCallback => inner.OnLogCallback;

        public Task DeliverAsync(TransportMessage message, object? sender) =>
            (_onMessage ?? throw new InvalidOperationException("No message callback is attached."))(message, sender);

        public Task RaiseReestablishedAsync(CancellationToken cancellationToken) =>
            (_onReestablished ?? throw new InvalidOperationException("No re-established callback is attached."))(
                cancellationToken
            );

        public ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            ShutDown = true;
            return inner.ShutdownAsync(timeout, cancellationToken);
        }

        public ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        ) => inner.FetchMessageNamesAsync(messageNames, cancellationToken);

        public ValueTask SubscribeAsync(IEnumerable<string> messageNames, CancellationToken cancellationToken = default)
        {
            Subscribed = true;
            return inner.SubscribeAsync(messageNames, cancellationToken);
        }

        public ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            inner.ListeningAsync(timeout, cancellationToken);

        public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default) =>
            inner.WaitUntilReadyAsync(cancellationToken);

        public ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _commits);
            return sender == OutOfBandSender ? ValueTask.CompletedTask : inner.CommitAsync(sender, cancellationToken);
        }

        public ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _rejects);
            return sender == OutOfBandSender ? ValueTask.CompletedTask : inner.RejectAsync(sender, cancellationToken);
        }

        public ValueTask PauseAsync(CancellationToken cancellationToken = default) =>
            inner.PauseAsync(cancellationToken);

        public ValueTask ResumeAsync(CancellationToken cancellationToken = default) =>
            inner.ResumeAsync(cancellationToken);

        public void AttachCallbacks(
            Func<TransportMessage, object?, Task>? onMessage,
            Action<LogMessageEventArgs>? onLog
        )
        {
            _onMessage = onMessage;
            inner.AttachCallbacks(onMessage, onLog);
        }

        public void AttachReestablishedCallback(Func<CancellationToken, Task>? onReestablished) =>
            _onReestablished = onReestablished;

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    /// <summary>The storage calls a received delivery writes through, recorded by name.</summary>
    internal sealed class StorageCallLog
    {
        private static readonly FrozenSet<string> _ReceivedWriteNames = new[]
        {
            nameof(IDataStorage.StoreReceivedMessageAsync),
            nameof(IDataStorage.StoreReceivedExceptionMessageAsync),
            nameof(IDataStorage.AdmitReceivedMessageAsync),
        }.ToFrozenSet(StringComparer.Ordinal);

        private readonly ConcurrentQueue<string> _calls = new();

        public IReadOnlyList<string> ReceivedWrites => [.. _calls.Where(_ReceivedWriteNames.Contains)];

        public void Record(string name) => _calls.Enqueue(name);
    }

    private sealed class DeliverByMiddlewareState
    {
        public required Action<ReceiveContext> Action { get; init; }

        /// <summary>Passed on instead of the delivery's own token.</summary>
        public CancellationToken? NextToken { get; init; }
    }

    private sealed class DeliverByOverrideMiddleware(DeliverByMiddlewareState state) : IReceiveMiddleware
    {
        public ValueTask InvokeAsync(ReceiveContext context, ReceiveNext next, CancellationToken cancellationToken)
        {
            state.Action(context);
            return next(state.NextToken ?? cancellationToken);
        }
    }

    public class StorageRecorder : DispatchProxy
    {
        private IDataStorage _inner = null!;
        private StorageCallLog _log = null!;

        internal static IDataStorage Wrap(IDataStorage inner, StorageCallLog log)
        {
            var proxy = Create<IDataStorage, StorageRecorder>();
            var recorder = (StorageRecorder)(object)proxy;
            recorder._inner = inner;
            recorder._log = log;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            _log.Record(targetMethod!.Name);
            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.InnerException);
                throw;
            }
        }
    }
}

public sealed record PriceChanged(string Sku)
{
    public static readonly SignalTopic<PriceChanged> Topic = new("PriceChanged");
}

public sealed record StockChanged(string Sku)
{
    public static readonly SignalTopic<StockChanged> Topic = new("tests.stock-changed");
}

/// <summary>Records what the every-instance test consumers saw, per host.</summary>
public sealed class EveryInstanceProbe
{
    private readonly Lock _lock = new();
    private readonly List<string> _consumed = [];
    private readonly List<SubscriptionEstablishedContext> _established = [];

    public IReadOnlyList<string> Consumed
    {
        get
        {
            lock (_lock)
            {
                return [.. _consumed];
            }
        }
    }

    public IReadOnlyList<SubscriptionEstablishedContext> Established
    {
        get
        {
            lock (_lock)
            {
                return [.. _established];
            }
        }
    }

    public void Consume(string sku)
    {
        lock (_lock)
        {
            _consumed.Add(sku);
        }
    }

    public void Establish(SubscriptionEstablishedContext context)
    {
        lock (_lock)
        {
            _established.Add(context);
        }
    }
}

public sealed class PriceCache(EveryInstanceProbe probe) : IConsume<PriceChanged>, IOnSubscriptionEstablished
{
    public const string Identity = "tests.price-cache";
    public const string FailingSku = "sku-fails";
    public const string RefusedSku = "sku-refused";

    public ValueTask<Result> ConsumeAsync(ConsumeContext<PriceChanged> context, CancellationToken cancellationToken)
    {
        probe.Consume(context.Message.Sku);

        return context.Message.Sku switch
        {
            FailingSku => throw new InvalidOperationException("The price cache could not apply the change."),
            RefusedSku => ValueTask.FromResult<Result>(Error.Conflict("price:stale", "The price is stale.")),
            _ => ValueTask.FromResult(Result.Success),
        };
    }

    public ValueTask OnSubscriptionEstablishedAsync(
        SubscriptionEstablishedContext context,
        CancellationToken cancellationToken
    )
    {
        probe.Establish(context);
        return ValueTask.CompletedTask;
    }
}

[BusConsumer("tests.stock")]
public sealed class StockProjection : IConsume<StockChanged>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<StockChanged> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

public sealed class PriceCacheModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(PriceChanged.Topic);

        catalog.AddBusConsumer<PriceCache, PriceChanged>(
            PriceCache.Identity,
            everyInstance: true,
            Tests.Registration.TestConsumers.Dispatch<PriceCache, PriceChanged>(),
            Tests.Registration.TestConsumers.SubscriptionHook<PriceCache>()
        );
    }
}

/// <summary>Declares <see cref="PriceCache"/> the way a hand-written module would, without its subscription hook.</summary>
public sealed class HooklessPriceCacheModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(PriceChanged.Topic);

        catalog.AddBusConsumer<PriceCache, PriceChanged>(
            PriceCache.Identity,
            everyInstance: true,
            Tests.Registration.TestConsumers.Dispatch<PriceCache, PriceChanged>()
        );
    }
}

public sealed class CompetingPriceCacheModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(PriceChanged.Topic);

        catalog.AddBusConsumer<PriceCache, PriceChanged>(
            PriceCache.Identity,
            everyInstance: false,
            Tests.Registration.TestConsumers.Dispatch<PriceCache, PriceChanged>()
        );
    }
}

public sealed class StalledPriceCache(EveryInstanceProbe probe) : IConsume<PriceChanged>, IOnSubscriptionEstablished
{
    public const string Identity = "tests.stalled-price-cache";

    public ValueTask<Result> ConsumeAsync(ConsumeContext<PriceChanged> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);

    // Ignores its token on purpose: the bound has to hold for a hook that never cooperates.
    public async ValueTask OnSubscriptionEstablishedAsync(
        SubscriptionEstablishedContext context,
        CancellationToken cancellationToken
    )
    {
        probe.Establish(context);
        await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
    }
}

public sealed class StalledPriceCacheModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(PriceChanged.Topic);

        catalog.AddBusConsumer<StalledPriceCache, PriceChanged>(
            StalledPriceCache.Identity,
            everyInstance: true,
            Tests.Registration.TestConsumers.Dispatch<StalledPriceCache, PriceChanged>(),
            Tests.Registration.TestConsumers.SubscriptionHook<StalledPriceCache>()
        );
    }
}

/// <summary>Attaches a runtime subscription from the hook of the rebuild that another runtime subscription caused.</summary>
public sealed class AttachingPriceCache(IRuntimeSubscriber subscriber, EveryInstanceProbe probe)
    : IConsume<PriceChanged>,
        IOnSubscriptionEstablished
{
    public const string Identity = "tests.attaching-price-cache";

    public ValueTask<Result> ConsumeAsync(ConsumeContext<PriceChanged> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);

    public async ValueTask OnSubscriptionEstablishedAsync(
        SubscriptionEstablishedContext context,
        CancellationToken cancellationToken
    )
    {
        probe.Establish(context);
        if (context.Generation != 2)
        {
            return;
        }

        await subscriber.SubscribeAsync<PriceChanged>(
            PriceChanged.Topic,
            (_, _, _) => ValueTask.FromResult(Result.Success),
            new RuntimeSubscriptionOptions { HandlerId = "tests.hook-attached", EveryInstance = true },
            cancellationToken
        );
    }
}

public sealed class AttachingPriceCacheModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(PriceChanged.Topic);

        catalog.AddBusConsumer<AttachingPriceCache, PriceChanged>(
            AttachingPriceCache.Identity,
            everyInstance: true,
            Tests.Registration.TestConsumers.Dispatch<AttachingPriceCache, PriceChanged>(),
            Tests.Registration.TestConsumers.SubscriptionHook<AttachingPriceCache>()
        );
    }
}
