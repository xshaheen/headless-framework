// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Text.Json;
using Headless.DistributedLocks;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Registration;

/// <summary>
/// Covers the <c>messaging</c> section of the host manifest: one entry per consumer identity and lane, read from the
/// host's frozen registry with the tuning and <c>ConsumeOnly</c> filter the host runs with.
/// </summary>
public sealed class MessagingHostManifestTests : TestBase
{
    private const string _Orders = "orders";
    private const string _OrderPlaced = "orders.order-placed";
    private const string _OrderCancelled = "orders.order-cancelled";
    private const string _QuoteDesk = "sales.quote-desk";

    [Fact]
    public void should_print_concurrency_bound_from_configuration_without_tune()
    {
        // Tuning applied from configuration shows up in the manifest exactly as the host runs it.
        using var provider = _BuildProvider(
            setup => setup.AddModule<DescribedOrdersModule>(),
            ($"Headless:Messaging:Consumers:{_Orders}:Concurrency", "8")
        );

        var orders = _Consumer(_Describe(provider), _Orders, "bus");

        orders.GetProperty("concurrency").GetInt32().Should().Be(8);
    }

    [Fact]
    public void should_print_run_state_from_consume_only_and_always_run_every_instance_consumers()
    {
        // An every-instance consumer runs on every host, so ConsumeOnly neither stops it nor is reported for it.
        using var provider = _BuildProvider(setup =>
            setup
                .AddModule<DescribedOrdersModule>()
                .AddModule<BillingModule>()
                .AddModule<BillingPriceCacheModule>()
                .ConsumeOnly(_Orders)
        );

        var section = _Describe(provider);

        var invoices = _Consumer(section, TestConsumers.InvoiceProjection, "bus");
        invoices.GetProperty("delivery").GetString().Should().Be("competing");
        invoices.GetProperty("runState").GetString().Should().Be("registered-not-run-here");
        invoices.GetProperty("consumeOnly").GetString().Should().Be("not-listed");

        var priceCache = _Consumer(section, TestConsumers.PriceCache, "bus");
        priceCache.GetProperty("delivery").GetString().Should().Be("every-instance");
        priceCache.GetProperty("runState").GetString().Should().Be("runs-here");
        priceCache.TryGetProperty("consumeOnly", out _).Should().BeFalse();
        priceCache.TryGetProperty("failurePolicy", out _).Should().BeFalse();
        priceCache.TryGetProperty("inboxRetentionSeconds", out _).Should().BeFalse();

        var orders = _Consumer(section, _Orders, "bus");
        orders.GetProperty("runState").GetString().Should().Be("runs-here");
        orders.GetProperty("consumeOnly").GetString().Should().Be("listed");
    }

    [Fact]
    public void should_omit_the_consume_only_state_when_the_host_has_no_filter()
    {
        using var provider = _BuildProvider(setup => setup.AddModule<BillingModule>());

        var invoices = _Consumer(_Describe(provider), TestConsumers.InvoiceProjection, "bus");

        invoices.GetProperty("runState").GetString().Should().Be("runs-here");
        invoices.TryGetProperty("consumeOnly", out _).Should().BeFalse();
    }

    [Fact]
    public void should_list_every_message_of_one_identity_with_its_contract_version_under_one_entry()
    {
        using var provider = _BuildProvider(
            setup => setup.AddModule<DescribedOrdersModule>(),
            configureServices: services =>
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(DescribedOrderPlaced.Topic, MessageLanes.Bus, "2");
                    messaging.Message(DescribedOrderCancelled.Topic, MessageLanes.Bus, "1");
                })
        );

        var orders = _Consumer(_Describe(provider), _Orders, "bus");

        orders
            .GetProperty("messages")
            .EnumerateArray()
            .Select(x => (x.GetProperty("name").GetString(), x.GetProperty("contractVersion").GetString()))
            .Should()
            .Equal((_OrderCancelled, "1"), (_OrderPlaced, "2"));
    }

    [Fact]
    public void should_name_the_consumer_type_and_handler_method_of_each_message()
    {
        using var provider = _BuildProvider(setup => setup.AddModule<DescribedOrdersModule>());

        var section = _Describe(provider);

        _Consumer(section, _Orders, "bus")
            .GetProperty("messages")
            .EnumerateArray()
            .Select(x => (x.GetProperty("consumerType").GetString(), x.GetProperty("handlerMethod").GetString()))
            .Should()
            .Equal(
                (typeof(DescribedOrdersProjection).FullName, "HandleAsync"),
                (typeof(DescribedOrdersProjection).FullName, "HandleAsync")
            );
        var shipping = _Consumer(section, _Orders, "queue").GetProperty("messages")[0];
        shipping.GetProperty("consumerType").GetString().Should().Be(typeof(DescribedShipOrderHandler).FullName);
        shipping.GetProperty("handlerMethod").GetString().Should().Be("HandleAsync");
        shipping.TryGetProperty("responseType", out _).Should().BeFalse("only a responder answers");
    }

    [Fact]
    public void should_name_the_response_type_of_a_responder()
    {
        using var provider = _BuildProvider(setup => setup.AddModule<QuoteDeskModule>());

        var quote = _Consumer(_Describe(provider), _QuoteDesk, "queue").GetProperty("messages")[0];

        quote.GetProperty("consumerType").GetString().Should().Be(typeof(DescribedQuoteDesk).FullName);
        quote.GetProperty("handlerMethod").GetString().Should().Be("HandleAsync");
        quote.GetProperty("responseType").GetString().Should().Be(typeof(DescribedQuote).FullName);
    }

    [Fact]
    public void should_print_one_identity_on_the_bus_and_queue_lanes_as_two_entries_in_ordinal_order()
    {
        using var provider = _BuildProvider(setup =>
            setup.AddModule<DescribedOrdersModule>().AddModule<BillingModule>()
        );

        var entries = _Describe(provider)
            .GetProperty("consumers")
            .EnumerateArray()
            .Select(x => (x.GetProperty("identity").GetString(), x.GetProperty("lane").GetString()))
            .ToList();

        entries.Should().Equal((TestConsumers.InvoiceProjection, "bus"), (_Orders, "bus"), (_Orders, "queue"));
    }

    [Fact]
    public void should_print_the_failure_policy_inbox_retention_circuit_breaker_and_middleware_the_host_runs_with()
    {
        using var provider = _BuildProvider(
            setup =>
                setup
                    .AddModule<DescribedOrdersModule>()
                    .Tune(_Orders, consumer =>
                        consumer
                            .FailurePolicy(policy =>
                                policy.Immediate(2).Delayed(3, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(1))
                            )
                            .InboxRetention(TimeSpan.FromDays(7))
                            .CircuitBreaker(breaker => breaker.FailureThreshold = 4)
                            .UseMiddleware<AuditMiddleware>()
                    ),
            ($"Headless:Messaging:Consumers:{_Orders}:FailurePolicy:ImmediateRetries", "5")
        );

        var orders = _Consumer(_Describe(provider), _Orders, "bus");

        var failurePolicy = orders.GetProperty("failurePolicy");
        failurePolicy.GetProperty("immediateRetries").GetInt32().Should().Be(5);
        failurePolicy.GetProperty("delayedRetries").GetInt32().Should().Be(3);
        failurePolicy.GetProperty("delayedInitialDelaySeconds").GetDouble().Should().Be(5);
        failurePolicy.GetProperty("delayedMaxDelaySeconds").GetDouble().Should().Be(60);
        orders.GetProperty("inboxRetentionSeconds").GetInt64().Should().Be(7 * 24 * 60 * 60);
        var circuitBreaker = orders.GetProperty("circuitBreaker");
        circuitBreaker.GetProperty("enabled").GetBoolean().Should().BeTrue();
        circuitBreaker.GetProperty("failureThreshold").GetInt32().Should().Be(4);
        circuitBreaker.TryGetProperty("openDurationSeconds", out _).Should().BeFalse();
        orders
            .GetProperty("middleware")
            .EnumerateArray()
            .Select(x => x.GetString())
            .Should()
            .Equal(typeof(AuditMiddleware).FullName);
        orders.TryGetProperty("rateLimit", out _).Should().BeFalse();
    }

    [Fact]
    public void should_omit_overrides_a_consumer_was_not_given()
    {
        using var provider = _BuildProvider(setup => setup.AddModule<BillingModule>());

        var invoices = _Consumer(_Describe(provider), TestConsumers.InvoiceProjection, "bus");

        invoices.TryGetProperty("circuitBreaker", out _).Should().BeFalse();
        invoices.TryGetProperty("rateLimit", out _).Should().BeFalse();
        invoices.TryGetProperty("sequential", out _).Should().BeFalse();
        invoices.TryGetProperty("middleware", out _).Should().BeFalse();
        invoices.GetProperty("concurrency").GetInt32().Should().Be(1);
        invoices.GetProperty("inboxRetentionSeconds").GetInt64().Should().Be(30 * 24 * 60 * 60);
        invoices
            .GetProperty("failurePolicy")
            .GetProperty("immediateRetries")
            .ValueKind.Should()
            .Be(JsonValueKind.Number);
    }

    [Fact]
    public void should_print_the_effective_rate_limit()
    {
        using var provider = _BuildProvider(
            setup => setup.AddModule<BillingModule>(),
            ($"Headless:Messaging:Consumers:{TestConsumers.InvoiceProjection}:RateLimit:TokenBucket:TokenLimit", "20"),
            (
                $"Headless:Messaging:Consumers:{TestConsumers.InvoiceProjection}:RateLimit:TokenBucket:TokensPerPeriod",
                "5"
            ),
            (
                $"Headless:Messaging:Consumers:{TestConsumers.InvoiceProjection}:RateLimit:TokenBucket:ReplenishmentPeriod",
                "00:00:02"
            )
        );

        var rateLimit = _Consumer(_Describe(provider), TestConsumers.InvoiceProjection, "bus").GetProperty("rateLimit");

        rateLimit.GetProperty("algorithm").GetString().Should().Be("token-bucket");
        rateLimit.GetProperty("tokenLimit").GetInt32().Should().Be(20);
        rateLimit.GetProperty("tokensPerPeriod").GetInt32().Should().Be(5);
        rateLimit.GetProperty("replenishmentPeriodSeconds").GetDouble().Should().Be(2);
    }

    [Fact]
    public void should_print_a_fixed_window_rate_limit_set_by_tune()
    {
        using var provider = _BuildProvider(setup =>
            setup
                .AddModule<BillingModule>()
                .Tune(TestConsumers.InvoiceProjection, consumer =>
                    consumer.RateLimit(ConsumerRateLimit.FixedWindow(100, TimeSpan.FromSeconds(10)))
                )
        );

        var rateLimit = _Consumer(_Describe(provider), TestConsumers.InvoiceProjection, "bus").GetProperty("rateLimit");

        rateLimit.GetProperty("algorithm").GetString().Should().Be("fixed-window");
        rateLimit.GetProperty("permitLimit").GetInt32().Should().Be(100);
        rateLimit.GetProperty("windowSeconds").GetDouble().Should().Be(10);
        rateLimit.TryGetProperty("tokenLimit", out _).Should().BeFalse();
    }

    [Fact]
    public void should_print_that_a_consumer_is_sequential()
    {
        using var provider = _BuildProvider(setup =>
            setup
                .AddModule<BillingModule>()
                .Tune(TestConsumers.InvoiceProjection, consumer => consumer.Concurrency(4).Sequential())
        );

        var invoices = _Consumer(_Describe(provider), TestConsumers.InvoiceProjection, "bus");

        invoices.GetProperty("sequential").GetBoolean().Should().BeTrue();
        invoices.GetProperty("concurrency").GetInt32().Should().Be(4);
        invoices.TryGetProperty("keyFailure", out _).Should().BeFalse("a key is released unless the consumer parks");
    }

    [Fact]
    public void should_print_that_a_sequential_consumer_parks_a_failed_key()
    {
        using var provider = _BuildProvider(setup =>
            setup
                .AddModule<BillingModule>()
                .Tune(TestConsumers.InvoiceProjection, consumer =>
                    consumer.Sequential(onTerminalFailure: KeyFailure.Park)
                )
        );

        var invoices = _Consumer(_Describe(provider), TestConsumers.InvoiceProjection, "bus");

        invoices.GetProperty("keyFailure").GetString().Should().Be("park");
    }

    [Theory]
    [InlineData(false, "none")]
    [InlineData(true, "lock")]
    public void should_print_how_one_host_at_a_time_takes_in_a_sequential_consumer(bool lockConfigured, string expected)
    {
        using var provider = _BuildProvider(
            setup =>
                setup
                    .AddModule<BillingModule>()
                    .Tune(TestConsumers.InvoiceProjection, consumer => consumer.Sequential()),
            services =>
            {
                if (lockConfigured)
                {
                    services.AddKeyedSingleton(MessagingKeys.LockProvider, Substitute.For<IDistributedLock>());
                }
            }
        );

        var described = _Describe(provider);

        _Consumer(described, TestConsumers.InvoiceProjection, "bus")
            .GetProperty("activeHost")
            .GetString()
            .Should()
            .Be(expected);
    }

    [Fact]
    public void should_not_print_an_active_host_for_a_consumer_that_is_not_sequential()
    {
        using var provider = _BuildProvider(setup => setup.AddModule<BillingModule>());

        var invoices = _Consumer(_Describe(provider), TestConsumers.InvoiceProjection, "bus");

        invoices.TryGetProperty("activeHost", out _).Should().BeFalse();
    }

    [Fact]
    public void should_never_print_provider_specific_consumer_configuration()
    {
        using var provider = _BuildProvider(setup =>
            setup
                .AddModule<BillingModule>()
                .Tune(TestConsumers.InvoiceProjection, consumer =>
                    ((IConsumerProviderConfigBuilder)consumer).SetConsumerProviderConfig(
                        new SecretProviderConfig("amqp://user:hunter2@broker")
                    )
                )
        );

        var section = _Describe(provider);

        section.GetRawText().Should().NotContain("hunter2").And.NotContain("broker").And.NotContain("SecretProvider");
    }

    [Fact]
    public async Task should_describe_the_publish_side_with_contract_lanes_transports_and_outboxes()
    {
        // The in-memory transports dispose asynchronously only, and describing resolves them.
        await using var provider = _BuildProvider(
            setup => setup.UseInMemory(),
            configureServices: services =>
                services.ConfigureMessaging(messaging =>
                    messaging
                        .Message(DescribedOrderPlaced.Topic, MessageLanes.Both, "2")
                        .OnBus(bus => bus.WithDeliveryMode(DeliveryMode.Direct))
                )
        );

        var section = _Describe(provider);

        var message = section.GetProperty("messages").EnumerateArray().Should().ContainSingle().Subject;
        message.GetProperty("name").GetString().Should().Be(_OrderPlaced);
        message.GetProperty("contractVersion").GetString().Should().Be("2");
        message.GetProperty("capture").GetString().Should().Be("signal");
        var bus = message
            .GetProperty("lanes")
            .EnumerateArray()
            .Should()
            .ContainSingle(x => x.GetProperty("lane").GetString() == "bus")
            .Subject;
        bus.GetProperty("deliveryMode").GetString().Should().Be("direct");

        section.GetProperty("transports").GetProperty("bus").GetString().Should().NotBeNullOrEmpty();
        section.GetProperty("outboxes").GetArrayLength().Should().Be(0, "a host without storage has no outbox");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_describe_exact_active_lanes_for_queue_only_bus_only_and_unrestricted_contracts(
        bool useInlineSingleLanes
    )
    {
        // given — Queue-only, Bus-only publisher (zero consumers), and Both contracts
        await using var provider = _BuildProvider(
            setup => setup.UseInMemory(),
            configureServices: services =>
                services.ConfigureMessaging(messaging =>
                {
                    if (useInlineSingleLanes)
                    {
                        messaging.Message(DescribedShipOrder.Topic, MessageLanes.Queue, "1");
                        messaging.Message(DescribedOrderCancelled.Topic, MessageLanes.Bus, "2");
                    }
                    else
                    {
                        messaging.Message(DescribedShipOrder.Topic, MessageLanes.Both, "1");
                        messaging.RestrictTo<DescribedShipOrder>(MessageLane.Queue);

                        messaging.Message(DescribedOrderCancelled.Topic, MessageLanes.Both, "2");
                        messaging.RestrictTo<DescribedOrderCancelled>(MessageLane.Bus);
                    }

                    messaging.Message(DescribedOrderPlaced.Topic, MessageLanes.Both, "3");
                })
        );

        // when
        var messages = _Describe(provider)
            .GetProperty("messages")
            .EnumerateArray()
            .ToDictionary(
                static x => x.GetProperty("name").GetString()!,
                static x =>
                    x.GetProperty("lanes")
                        .EnumerateArray()
                        .Select(static l => l.GetProperty("lane").GetString()!)
                        .ToArray(),
                StringComparer.Ordinal
            );

        // then
        messages["workers.ship"].Should().Equal("queue");
        messages[_OrderCancelled].Should().Equal("bus");
        messages[_OrderPlaced].Should().Equal("bus", "queue");
    }

    private static JsonElement _Describe(IServiceProvider provider)
    {
        var section = provider
            .GetServices<IHostManifestSection>()
            .Should()
            .ContainSingle(x => x.Name == "messaging")
            .Subject;

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            section.Write(writer);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static JsonElement _Consumer(JsonElement section, string identity, string lane) =>
        section
            .GetProperty("consumers")
            .EnumerateArray()
            .Should()
            .ContainSingle(x =>
                x.GetProperty("identity").GetString() == identity && x.GetProperty("lane").GetString() == lane
            )
            .Subject;

    private static ServiceProvider _BuildProvider(
        Action<MessagingSetupBuilder> configure,
        params (string Key, string Value)[] settings
    ) => _BuildProvider(configure, configureServices: null, settings);

    private static ServiceProvider _BuildProvider(
        Action<MessagingSetupBuilder> configure,
        Action<IServiceCollection>? configureServices,
        params (string Key, string Value)[] settings
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<HostControlProbe>();
        services.AddSingleton<IConfiguration>(
            new ConfigurationBuilder()
                .AddInMemoryCollection(settings.Select(x => new KeyValuePair<string, string?>(x.Key, x.Value)))
                .Build()
        );
        configureServices?.Invoke(services);
        services.AddHeadlessMessaging(configure);

        return services.BuildServiceProvider();
    }

    private sealed record SecretProviderConfig(string Address);

    public sealed record DescribedOrderPlaced(string OrderId)
    {
        public static readonly SignalTopic<DescribedOrderPlaced> Topic = new("orders.order-placed");
    }

    public sealed record DescribedOrderCancelled(string OrderId)
    {
        public static readonly SignalTopic<DescribedOrderCancelled> Topic = new(_OrderCancelled);
    }

    public sealed record DescribedShipOrder(string OrderId)
    {
        public static readonly SignalTopic<DescribedShipOrder> Topic = new("workers.ship");
    }

    public sealed class DescribedOrdersProjection : IConsume<DescribedOrderPlaced>, IConsume<DescribedOrderCancelled>
    {
        public ValueTask<Result> HandleAsync(
            ConsumeContext<DescribedOrderPlaced> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);

        public ValueTask<Result> HandleAsync(
            ConsumeContext<DescribedOrderCancelled> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    public sealed class DescribedShipOrderHandler : IConsume<DescribedShipOrder>
    {
        public ValueTask<Result> HandleAsync(
            ConsumeContext<DescribedShipOrder> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    /// <summary>One identity that consumes two Bus messages and also owns a Queue message.</summary>
    public sealed class DescribedOrdersModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(DescribedOrderPlaced.Topic);
            catalog.AddTopic(DescribedShipOrder.Topic);

            catalog.AddBusConsumer<DescribedOrdersProjection, DescribedOrderPlaced>(
                _Orders,
                everyInstance: false,
                TestConsumers.Dispatch<DescribedOrdersProjection, DescribedOrderPlaced>()
            );
            catalog.AddTopic(DescribedOrderCancelled.Topic);
            catalog.AddBusConsumer<DescribedOrdersProjection, DescribedOrderCancelled>(
                _Orders,
                everyInstance: false,
                TestConsumers.Dispatch<DescribedOrdersProjection, DescribedOrderCancelled>()
            );
            catalog.AddQueueConsumer<DescribedShipOrderHandler, DescribedShipOrder>(
                _Orders,
                TestConsumers.Dispatch<DescribedShipOrderHandler, DescribedShipOrder>()
            );
        }
    }

    public sealed record DescribedQuoteRequest(string Sku)
    {
        public static readonly SignalTopic<DescribedQuoteRequest> Topic = new("DescribedQuoteRequest");
    }

    public sealed record DescribedQuote(decimal Price);

    public sealed class DescribedQuoteDesk : IRespond<DescribedQuoteRequest, DescribedQuote>
    {
        public ValueTask<Result<DescribedQuote>> HandleAsync(
            ConsumeContext<DescribedQuoteRequest> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<Result<DescribedQuote>>(new DescribedQuote(1m));
    }

    /// <summary>One Queue responder, which answers with a <see cref="DescribedQuote"/>.</summary>
    public sealed class QuoteDeskModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(DescribedQuoteRequest.Topic);

            catalog.AddQueueResponder<DescribedQuoteDesk, DescribedQuoteRequest, DescribedQuote>(
                _QuoteDesk,
                static (_, _, _) => ValueTask.FromResult(Result.Success)
            );
        }
    }
}
