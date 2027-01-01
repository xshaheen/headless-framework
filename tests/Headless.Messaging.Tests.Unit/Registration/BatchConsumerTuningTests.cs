// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Text.Json;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests.Registration;

/// <summary>
/// Covers the batch limits and batch middleware a host tunes onto a batch consumer, from <c>Tune</c> and from
/// <c>Headless:Messaging:Consumers:{identity}:Batch</c> configuration, and every batch setting startup refuses. The hosts
/// that build the consumer registry register a store that fails when resolved, so each check is shown to read no store.
/// </summary>
public sealed class BatchConsumerTuningTests : TestBase
{
    private const string _Projection = BatchConsumers.QueueIdentity;
    private const string _Feed = BatchConsumers.BusIdentity;

    [Fact]
    public void should_reject_a_batch_size_below_one()
    {
        var act = () => _Tune(consumer => consumer.Batch(0, TimeSpan.FromSeconds(1)));

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("maxSize");
    }

    [Fact]
    public void should_reject_a_batch_size_above_the_limit()
    {
        var act = () =>
            _Tune(consumer => consumer.Batch(ConsumerTuningBuilder.MaxBatchSize + 1, TimeSpan.FromSeconds(1)));

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("maxSize");
    }

    [Fact]
    public void should_reject_a_batch_wait_that_is_not_positive()
    {
        var act = () => _Tune(consumer => consumer.Batch(10, TimeSpan.Zero));

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("maxWait");
    }

    [Fact]
    public void should_reject_an_intake_of_zero()
    {
        var act = () => _Tune(consumer => consumer.Intake(0));

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("maxMessages");
    }

    [Theory]
    [InlineData(null, null, 3)]
    [InlineData(50, null, 50)]
    [InlineData(1, null, 1)]
    [InlineData(50, "20", 20)]
    public void should_open_the_subscription_as_wide_as_the_intake_and_leave_the_batches_in_flight_alone(
        int? tuned,
        string? configured,
        byte expected
    )
    {
        // given: three batches in flight
        using var provider = _BuildProvider(
            setup =>
                setup
                    .AddModule<QueueBatchModule>()
                    .Tune(_Projection, consumer =>
                    {
                        consumer.Concurrency(3);
                        if (tuned is { } intake)
                        {
                            consumer.Intake((byte)intake);
                        }
                    }),
            settings: configured is null
                ? []
                : [($"Headless:Messaging:Consumers:{_Projection}:Batch:Intake", configured)]
        );

        // when
        var topology = provider.GetRequiredService<MethodMatcherCache>();
        var (subscription, candidates) = topology
            .GetCandidatesBySubscription()
            .Single(entry =>
                entry.Value.Any(static x => string.Equals(x.ConsumerIdentity, _Projection, StringComparison.Ordinal))
            );

        // then
        topology.GetSubscriptionConcurrentLimit(subscription).Should().Be(expected);
        candidates.Should().OnlyContain(static x => x.Concurrency == 3);
    }

    [Fact]
    public void should_fail_startup_when_tune_gives_an_intake_to_a_single_message_consumer()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup.AddModule<BillingModule>().Tune(TestConsumers.InvoiceProjection, consumer => consumer.Intake(50))
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*gives consumer '{TestConsumers.InvoiceProjection}' batch settings*");
    }

    [Fact]
    public void should_give_an_untuned_batch_consumer_the_default_limits()
    {
        // given
        using var provider = _BuildProvider(setup => setup.AddModule<QueueBatchModule>());

        // when
        var projection = _Consumer(provider, _Projection);

        // then
        projection.BatchMaxSize.Should().Be(100);
        projection.BatchMaxWait.Should().Be(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void should_apply_the_tuned_batch_limits()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup
                .AddModule<QueueBatchModule>()
                .Tune(_Projection, consumer => consumer.Batch(250, TimeSpan.FromSeconds(5)))
        );

        // when
        var projection = _Consumer(provider, _Projection);

        // then
        projection.BatchMaxSize.Should().Be(250);
        projection.BatchMaxWait.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void should_apply_configured_batch_limits_over_the_tuned_ones()
    {
        // given
        using var provider = _BuildProvider(
            setup =>
                setup
                    .AddModule<QueueBatchModule>()
                    .Tune(_Projection, consumer => consumer.Batch(100, TimeSpan.FromSeconds(2))),
            settings: [($"Headless:Messaging:Consumers:{_Projection}:Batch:MaxSize", "250")]
        );

        // when
        var projection = _Consumer(provider, _Projection);

        // then: the size comes from configuration and the wait it left unset keeps the tuned value
        projection.BatchMaxSize.Should().Be(250);
        projection.BatchMaxWait.Should().Be(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void should_apply_a_configured_batch_wait()
    {
        // given
        using var provider = _BuildProvider(
            setup => setup.AddModule<QueueBatchModule>(),
            settings: [($"Headless:Messaging:Consumers:{_Projection}:Batch:MaxWait", "00:00:03")]
        );

        // when
        var projection = _Consumer(provider, _Projection);

        // then
        projection.BatchMaxSize.Should().Be(100);
        projection.BatchMaxWait.Should().Be(TimeSpan.FromSeconds(3));
    }

    [Theory]
    [InlineData("Batch:MaxSize", "0", "*Batch:MaxSize' must be an integer from 1 to 1000*")]
    [InlineData("Batch:MaxSize", "1001", "*Batch:MaxSize' must be an integer from 1 to 1000*")]
    [InlineData("Batch:MaxWait", "00:00:00", "*Batch:MaxWait' must be a positive duration*")]
    [InlineData("Batch:MaxWait", "soon", "*Batch:MaxWait' must be a positive duration*")]
    [InlineData("Batch:Intake", "0", "*Batch:Intake' must be an integer from 1 to 255*")]
    [InlineData("Batch:Intake", "256", "*Batch:Intake' must be an integer from 1 to 255*")]
    [InlineData("Batch:Size", "10", "*Batch:Size' is not a batch setting*")]
    public void should_fail_startup_on_an_invalid_configured_batch_setting(string key, string value, string expected)
    {
        // given
        using var provider = _BuildProvider(
            setup => setup.AddModule<QueueBatchModule>(),
            settings: [($"Headless:Messaging:Consumers:{_Projection}:{key}", value)]
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage(expected);
    }

    [Fact]
    public void should_fail_startup_when_the_batch_wait_reaches_the_initial_dispatch_grace()
    {
        // given: the default grace is 30 seconds
        using var provider = _BuildProvider(setup =>
            setup
                .AddModule<QueueBatchModule>()
                .Tune(_Projection, consumer => consumer.Batch(10, TimeSpan.FromSeconds(30)))
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*Batch consumer '{_Projection}' waits up to 00:00:30*InitialDispatchGrace (00:00:30)*");
    }

    [Fact]
    public void should_start_when_the_batch_wait_is_shorter_than_the_initial_dispatch_grace()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup
                .AddModule<QueueBatchModule>()
                .Tune(_Projection, consumer => consumer.Batch(10, TimeSpan.FromSeconds(29)))
        );

        // when
        var projection = _Consumer(provider, _Projection);

        // then
        projection.BatchMaxWait.Should().Be(TimeSpan.FromSeconds(29));
    }

    [Fact]
    public void should_judge_the_batch_wait_against_the_host_grace()
    {
        // given: a shorter grace makes the default one-second wait too long
        using var provider = _BuildProvider(setup =>
        {
            setup.Options.RetryPolicy.InitialDispatchGrace = TimeSpan.FromSeconds(1);
            setup.AddModule<QueueBatchModule>();
        });

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage($"*Batch consumer '{_Projection}' waits up to*");
    }

    [Fact]
    public void should_fail_startup_when_a_batch_consumer_is_sequential()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup.AddModule<QueueBatchModule>().Tune(_Projection, consumer => consumer.Sequential())
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*Batch consumer '{_Projection}' is also sequential*");
    }

    [Fact]
    public void should_fail_startup_when_a_batch_consumer_is_every_instance()
    {
        // given
        using var provider = _BuildProvider(setup => setup.AddModule<EveryInstanceBatchModule>());

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*Batch consumer '{EveryInstanceBatchModule.Identity}' is an every-instance consumer*");
    }

    [Fact]
    public void should_fail_startup_when_a_batch_consumer_also_responds_to_requests()
    {
        // given
        using var provider = _BuildProvider(setup => setup.AddModule<BatchResponderModule>());

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                $"*Consumer '{BatchResponderModule.Identity}' handles messages in batches and also responds to requests*"
            );
    }

    [Fact]
    public void should_fail_startup_when_one_identity_mixes_single_message_and_batch_consumption()
    {
        // given
        using var provider = _BuildProvider(setup => setup.AddModule<MixedIdentityModule>());

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                $"*Consumer '{MixedIdentityModule.Identity}' implements both IConsume<TMessage> and IConsumeBatch*"
            );
    }

    [Fact]
    public void should_start_an_identity_with_several_batch_contracts()
    {
        // given
        using var provider = _BuildProvider(setup => setup.AddModule<TwoBatchContractsModule>());

        // when
        var consumers = provider
            .GetRequiredService<ConsumerRegistry>()
            .GetAll()
            .Where(x => string.Equals(x.ConsumerIdentity, TwoBatchContractsModule.Identity, StringComparison.Ordinal));

        // then
        consumers.Should().HaveCount(2).And.OnlyContain(x => x.IsBatch);
    }

    [Fact]
    public void should_fail_startup_when_a_batch_consumer_has_no_failure_policy_retries()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup.AddModule<QueueBatchModule>().Tune(_Projection, consumer => consumer.FailurePolicy(_ => { }))
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*Batch consumer '{_Projection}' runs under a failure policy with no delayed retries*");
    }

    [Fact]
    public void should_fail_startup_when_a_batch_consumer_has_only_immediate_retries()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup
                .AddModule<QueueBatchModule>()
                .Tune(_Projection, consumer => consumer.FailurePolicy(policy => policy.Immediate(2)))
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*Batch consumer '{_Projection}' runs under a failure policy with no delayed retries*");
    }

    [Fact]
    public void should_start_when_configuration_gives_the_batch_consumer_a_delayed_retry()
    {
        // given
        const string policy = $"Headless:Messaging:Consumers:{_Projection}:FailurePolicy";
        using var provider = _BuildProvider(
            setup =>
                setup
                    .AddModule<QueueBatchModule>()
                    .Tune(_Projection, consumer => consumer.FailurePolicy(builder => builder.Immediate(2))),
            settings:
            [
                ($"{policy}:DelayedRetries", "1"),
                ($"{policy}:DelayedInitialDelay", "00:00:10"),
                ($"{policy}:DelayedMaxDelay", "00:01:00"),
            ]
        );

        // when
        var projection = _Consumer(provider, _Projection);

        // then
        projection.FailurePolicy!.ImmediateRetries.Should().Be(2);
        projection.FailurePolicy.DelayedRetries.Should().Be(1);
    }

    [Fact]
    public void should_fail_startup_when_a_batch_consumer_is_tuned_with_consume_middleware()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup
                .AddModule<QueueBatchModule>()
                .Tune(_Projection, consumer =>
                    consumer.Batch(10, TimeSpan.FromSeconds(1)).UseMiddleware<AuditMiddleware>()
                )
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                $"*Batch consumer '{_Projection}' is tuned with consume middleware*{nameof(AuditMiddleware)}*"
            );
    }

    [Fact]
    public void should_attach_tuned_batch_middleware_to_the_batch_consumer()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup
                .AddModule<QueueBatchModule>()
                .Tune(_Projection, consumer =>
                    consumer
                        .Batch(10, TimeSpan.FromSeconds(1))
                        .UseBatchMiddleware<BatchAuditMiddleware>()
                        .UseBatchMiddleware<BatchAuditMiddleware>()
                )
        );

        // when
        var projection = _Consumer(provider, _Projection);
        using var scope = provider.CreateScope();

        // then
        projection.BatchMiddleware.Should().Equal(typeof(BatchAuditMiddleware));
        projection.Middleware.Should().BeEmpty();
        scope.ServiceProvider.GetService<BatchAuditMiddleware>().Should().NotBeNull();
    }

    [Fact]
    public void should_fail_startup_when_tune_gives_batch_settings_to_a_single_message_consumer()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup
                .AddModule<BillingModule>()
                .Tune(TestConsumers.InvoiceProjection, consumer => consumer.UseBatchMiddleware<BatchAuditMiddleware>())
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                $"*Tune gives consumer '{TestConsumers.InvoiceProjection}' batch settings, but it handles one message at a time*"
            );
    }

    [Fact]
    public void should_fail_startup_when_configuration_gives_batch_limits_to_a_single_message_consumer()
    {
        // given
        using var provider = _BuildProvider(
            setup => setup.AddModule<BillingModule>(),
            settings: [($"Headless:Messaging:Consumers:{TestConsumers.InvoiceProjection}:Batch:MaxSize", "10")]
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*gives consumer '{TestConsumers.InvoiceProjection}' batch settings*");
    }

    [Fact]
    public void should_fail_startup_when_per_message_middleware_targets_a_message_only_batch_consumers_handle()
    {
        // given
        using var provider = _BuildProvider(
            setup => setup.AddModule<BusBatchModule>(),
            messaging: builder =>
                builder.AddConsumeMiddlewareFor<OrderPlacedMiddleware, BatchOrderPlaced>(MessageLane.Bus)
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                $"*Consume middleware *{nameof(OrderPlacedMiddleware)} is registered for *{nameof(BatchOrderPlaced)} "
                    + "on lane Bus, where every consumer of that message handles it in batches*"
            );
    }

    [Fact]
    public void should_start_when_per_message_middleware_targets_a_message_a_single_message_consumer_also_handles()
    {
        // given
        using var provider = _BuildProvider(
            setup => setup.AddModule<BusBatchModule>().AddModule<BusSingleAuditorModule>(),
            messaging: builder =>
                builder.AddConsumeMiddlewareFor<OrderPlacedMiddleware, BatchOrderPlaced>(MessageLane.Bus)
        );

        // when
        var consumers = provider.GetRequiredService<ConsumerRegistry>().GetAll();

        // then
        consumers.Should().Contain(x => x.IsBatch).And.Contain(x => !x.IsBatch);
    }

    [Fact]
    public void should_start_a_batch_consumer_beside_lane_wide_consume_middleware()
    {
        // given
        using var provider = _BuildProvider(
            setup => setup.AddModule<QueueBatchModule>(),
            messaging: builder => builder.AddQueueConsumeMiddleware<AuditMiddleware>()
        );

        // when
        var projection = _Consumer(provider, _Projection);

        // then
        projection.IsBatch.Should().BeTrue();
    }

    [Fact]
    public void should_start_a_batch_consumer_on_a_host_that_propagates_tenants()
    {
        // given: tenant propagation registers consume middleware on both lanes
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.PropagateTenant()));
        _AddFailingStore(builder.Services);
        builder.Services.AddHeadlessMessaging(setup => setup.AddModule<QueueBatchModule>().AddModule<BusBatchModule>());
        using var provider = builder.Services.BuildServiceProvider();

        // when
        var consumers = provider.GetRequiredService<ConsumerRegistry>().GetAll();

        // then
        consumers.Should().HaveCount(2).And.OnlyContain(x => x.IsBatch);
    }

    [Fact]
    public void should_report_every_batch_violation_of_the_host_in_one_failure()
    {
        // given: a too-long wait on one consumer, sequencing on another, and a per-message middleware on a third
        using var provider = _BuildProvider(setup =>
            setup
                .AddModule<QueueBatchModule>()
                .AddModule<BusBatchModule>()
                .AddModule<TwoBatchContractsModule>()
                .Tune(_Projection, consumer => consumer.Batch(10, TimeSpan.FromMinutes(1)))
                .Tune(_Feed, consumer => consumer.Sequential())
                .Tune(TwoBatchContractsModule.Identity, consumer => consumer.UseMiddleware<AuditMiddleware>())
        );

        // when
        var act = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        var failure = act.Should().Throw<InvalidOperationException>().Which;
        failure.Message.Should().StartWith("Messaging tuning is invalid:");
        failure.Message.Should().Contain($"Batch consumer '{_Projection}' waits up to 00:01:00");
        failure.Message.Should().Contain($"Batch consumer '{_Feed}' is also sequential");
        failure
            .Message.Should()
            .Contain($"Batch consumer '{TwoBatchContractsModule.Identity}' is tuned with consume middleware");
    }

    [Fact]
    public void should_write_the_batch_settings_into_the_host_manifest()
    {
        // given: writing the manifest reads the outboxes, so this host registers no store at all
        using var provider = _BuildProvider(
            setup =>
                setup
                    .AddModule<QueueBatchModule>()
                    .AddModule<BillingModule>()
                    .Tune(_Projection, consumer =>
                        consumer
                            .Batch(250, TimeSpan.FromMilliseconds(1500))
                            .Intake(50)
                            .UseBatchMiddleware<BatchAuditMiddleware>()
                    ),
            failingStore: false
        );

        // when
        var section = _Describe(provider);

        // then
        var projection = _ManifestConsumer(section, _Projection);
        var batch = projection.GetProperty("batch");
        batch.GetProperty("maxSize").GetInt32().Should().Be(250);
        batch.GetProperty("maxWaitSeconds").GetDouble().Should().Be(1.5);
        batch.GetProperty("intake").GetInt32().Should().Be(50);
        projection
            .GetProperty("batchMiddleware")
            .EnumerateArray()
            .Select(x => x.GetString())
            .Should()
            .Equal(typeof(BatchAuditMiddleware).FullName);

        var invoices = _ManifestConsumer(section, TestConsumers.InvoiceProjection);
        invoices.TryGetProperty("batch", out _).Should().BeFalse();
        invoices.TryGetProperty("batchMiddleware", out _).Should().BeFalse();
    }

    private static void _Tune(Action<ConsumerTuningBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddHeadlessMessaging(setup => setup.Tune(_Projection, configure));
    }

    private static ConsumerMetadata _Consumer(IServiceProvider provider, string identity) =>
        provider
            .GetRequiredService<ConsumerRegistry>()
            .GetAll()
            .Should()
            .ContainSingle(x => string.Equals(x.ConsumerIdentity, identity, StringComparison.Ordinal))
            .Subject;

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

    private static JsonElement _ManifestConsumer(JsonElement section, string identity) =>
        section
            .GetProperty("consumers")
            .EnumerateArray()
            .Should()
            .ContainSingle(x => x.GetProperty("identity").GetString() == identity)
            .Subject;

    // Every check here must be decided from the registrations alone; a store resolved while building the registry
    // fails the test.
    private static void _AddFailingStore(IServiceCollection services) =>
        services.AddSingleton<IDataStorage>(_ =>
            throw new InvalidOperationException("Consumer registration must not resolve a store.")
        );

    private static ServiceProvider _BuildProvider(
        Action<MessagingSetupBuilder> configure,
        Action<MessagingBuilder>? messaging = null,
        (string Key, string Value)[]? settings = null,
        bool failingStore = true
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<HostControlProbe>();
        services.AddSingleton<IConfiguration>(
            new ConfigurationBuilder()
                .AddInMemoryCollection((settings ?? []).Select(x => new KeyValuePair<string, string?>(x.Key, x.Value)))
                .Build()
        );
        if (failingStore)
        {
            _AddFailingStore(services);
        }

        var builder = services.AddHeadlessMessaging(configure);
        messaging?.Invoke(builder);

        return services.BuildServiceProvider();
    }
}

public sealed record BatchOrderShipped(string OrderId)
{
    public static readonly SignalTopic<BatchOrderShipped> Topic = new("BatchOrderShipped");
}

public sealed record BatchQuoteRequest(string Sku)
{
    public static readonly SignalTopic<BatchQuoteRequest> Topic = new("BatchQuoteRequest");
}

public sealed record BatchQuote(decimal Price);

/// <summary>A batch consumer of two messages under one identity.</summary>
public sealed class ShipmentBatchLedger : IConsumeBatch<BatchOrderPlaced>, IConsumeBatch<BatchOrderShipped>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeBatchContext<BatchOrderPlaced> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult(Result.Success);

    public ValueTask<Result> ConsumeAsync(
        ConsumeBatchContext<BatchOrderShipped> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult(Result.Success);
}

/// <summary>Handles one message in batches and another one at a time, which one identity cannot do.</summary>
public sealed class MixedOrderLedger : IConsumeBatch<BatchOrderPlaced>, IConsume<BatchOrderShipped>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeBatchContext<BatchOrderPlaced> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult(Result.Success);

    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<BatchOrderShipped> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult(Result.Success);
}

/// <summary>Answers quote requests and handles orders in batches under one identity.</summary>
public sealed class QuoteBatchDesk : IConsumeBatch<BatchOrderPlaced>, IRespond<BatchQuoteRequest, BatchQuote>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeBatchContext<BatchOrderPlaced> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult(Result.Success);

    public ValueTask<Result<BatchQuote>> RespondAsync(
        ConsumeContext<BatchQuoteRequest> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult<Result<BatchQuote>>(new BatchQuote(1));
}

/// <summary>A single-message consumer of the message <see cref="OrderBatchProjection"/> handles in batches.</summary>
public sealed class BatchOrderAuditor : IConsume<BatchOrderPlaced>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<BatchOrderPlaced> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult(Result.Success);
}

/// <summary>Batch middleware a test attaches to one consumer through <c>Tune</c>.</summary>
public sealed class BatchAuditMiddleware : IConsumeBatchMiddleware<ConsumeBatchContext>
{
    public ValueTask<Result> InvokeAsync(
        ConsumeBatchContext context,
        ConsumeNext next,
        CancellationToken cancellationToken
    ) => next(cancellationToken);
}

/// <summary>Per-message consume middleware registered for <see cref="BatchOrderPlaced"/>.</summary>
public sealed class OrderPlacedMiddleware : IConsumeMiddleware<ConsumeContext<BatchOrderPlaced>>
{
    public ValueTask<Result> InvokeAsync(
        ConsumeContext<BatchOrderPlaced> context,
        ConsumeNext next,
        CancellationToken cancellationToken
    ) => next(cancellationToken);
}

public sealed class EveryInstanceBatchModule : IMessagingModule
{
    public const string Identity = "orders.batch-mirror";

    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(BatchOrderPlaced.Topic);

        catalog.AddBusBatchConsumer<OrderBatchProjection, BatchOrderPlaced>(
            Identity,
            everyInstance: true,
            BatchConsumers.Dispatch
        );
    }
}

public sealed class TwoBatchContractsModule : IMessagingModule
{
    public const string Identity = "orders.shipment-batch-ledger";

    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(BatchOrderPlaced.Topic);
        catalog.AddTopic(BatchOrderShipped.Topic);

        catalog.AddBusBatchConsumer<ShipmentBatchLedger, BatchOrderPlaced>(
            Identity,
            everyInstance: false,
            BatchConsumers.Dispatch
        );
        catalog.AddBusBatchConsumer<ShipmentBatchLedger, BatchOrderShipped>(
            Identity,
            everyInstance: false,
            BatchConsumers.Dispatch
        );
    }
}

public sealed class MixedIdentityModule : IMessagingModule
{
    public const string Identity = "orders.mixed-ledger";

    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(BatchOrderPlaced.Topic);
        catalog.AddTopic(BatchOrderShipped.Topic);

        catalog.AddBusBatchConsumer<MixedOrderLedger, BatchOrderPlaced>(
            Identity,
            everyInstance: false,
            BatchConsumers.Dispatch
        );
        catalog.AddBusConsumer<MixedOrderLedger, BatchOrderShipped>(
            Identity,
            everyInstance: false,
            TestConsumers.Dispatch<MixedOrderLedger, BatchOrderShipped>()
        );
    }
}

public sealed class BatchResponderModule : IMessagingModule
{
    public const string Identity = "sales.quote-batch-desk";

    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(BatchOrderPlaced.Topic);
        catalog.AddTopic(BatchQuoteRequest.Topic);

        catalog.AddQueueBatchConsumer<QuoteBatchDesk, BatchOrderPlaced>(Identity, BatchConsumers.Dispatch);
        catalog.AddQueueResponder<QuoteBatchDesk, BatchQuoteRequest, BatchQuote>(Identity, static (_, _, _) =>
            ValueTask.FromResult(Result.Success)
        );
    }
}

public sealed class BusSingleAuditorModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(BatchOrderPlaced.Topic);

        catalog.AddBusConsumer<BatchOrderAuditor, BatchOrderPlaced>(
            "orders.batch-auditor",
            everyInstance: false,
            TestConsumers.Dispatch<BatchOrderAuditor, BatchOrderPlaced>()
        );
    }
}
