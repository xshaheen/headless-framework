// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Capabilities;
using Tests.Guarantees;
using Tests.RequestReply;

namespace Tests;

[Collection("Kafka")]
public sealed class ProviderConformanceEvidenceTests(KafkaFixture fixture) : TestBase
{
    [Fact]
    public void should_run_every_guarantee_this_provider_inherits() =>
        GuaranteeBindings.GetLeafErrors(typeof(ProviderConformanceEvidenceTests).Assembly).Should().BeEmpty();

    [Fact]
    public Task should_prove_routing_affinity_mapping_or_header() =>
        TransportRoutingAffinityConformance.AssertAsync(new KafkaProviderConformanceDriver(fixture), AbortToken);

    [Fact]
    public Task should_run_one_key_at_a_time_on_a_sequential_consumer() =>
        TransportKeySequencingConformance.AssertAsync(new KafkaProviderConformanceDriver(fixture), AbortToken);

    [Fact]
    public Task should_close_a_batch_on_its_maximum_size_or_its_maximum_wait() =>
        TransportBatchConsumeConformance.AssertAsync(new KafkaProviderConformanceDriver(fixture), AbortToken);

    [Fact]
    public Task should_reject_requests_and_responders_at_startup_on_a_transport_without_request_reply() =>
        TransportRequestReplyConformance.AssertRejectedAtStartupAsync(
            new KafkaProviderConformanceDriver(fixture),
            AbortToken
        );

    [Fact]
    public void should_back_every_supported_manifest_scenario_with_a_test()
    {
        var profile = TransportConformanceManifest.Providers["Kafka"];
        TransportConformanceTestBinding[] bindings =
        [
            new(
                TransportConformanceScenario.ConnectionDropRecovery,
                typeof(KafkaNetworkFaultTests),
                nameof(KafkaNetworkFaultTests.should_stop_consuming_while_the_proxy_is_cut_and_resume_once_after)
            ),
            new(
                TransportConformanceScenario.ConnectionDropRecovery,
                typeof(KafkaNetworkFaultTests),
                nameof(KafkaNetworkFaultTests.should_resume_delivery_once_after_the_connection_is_dropped)
            ),
            new(
                TransportConformanceScenario.PublishDuringOutage,
                typeof(KafkaNetworkFaultTests),
                nameof(KafkaNetworkFaultTests.should_keep_consuming_after_publishes_during_an_outage)
            ),
            new(
                TransportConformanceScenario.RawPayloadConsumption,
                typeof(KafkaRawPayloadTests),
                nameof(
                    KafkaRawPayloadTests.should_consume_a_native_record_once_across_a_redelivery_when_its_contract_is_raw
                )
            ),
            new(
                TransportConformanceScenario.RoutingAffinityMappingOrHeader,
                typeof(ProviderConformanceEvidenceTests),
                nameof(should_prove_routing_affinity_mapping_or_header)
            ),
            new(
                TransportConformanceScenario.KeySequencing,
                typeof(ProviderConformanceEvidenceTests),
                nameof(should_run_one_key_at_a_time_on_a_sequential_consumer)
            ),
            new(
                TransportConformanceScenario.BatchConsume,
                typeof(ProviderConformanceEvidenceTests),
                nameof(should_close_a_batch_on_its_maximum_size_or_its_maximum_wait)
            ),
            _Bind(
                TransportConformanceScenario.QueueRoundTrip,
                nameof(KafkaConsumerClientConformanceTests.should_round_trip_queue_message_body_and_headers)
            ),
            _Bind(
                TransportConformanceScenario.HeaderRoundTrip,
                nameof(KafkaConsumerClientConformanceTests.should_round_trip_queue_message_body_and_headers)
            ),
            _Bind(
                TransportConformanceScenario.EmptyBodyDispatch,
                nameof(KafkaConsumerClientConformanceTests.should_dispatch_empty_message_body)
            ),
            _Bind(
                TransportConformanceScenario.CommitSettlement,
                nameof(KafkaConsumerClientConformanceTests.should_commit_real_delivery_and_prevent_redelivery)
            ),
            _Bind(
                TransportConformanceScenario.RejectRedelivery,
                nameof(KafkaConsumerClientConformanceTests.should_reject_real_delivery_and_observe_redelivery)
            ),
            new(
                TransportConformanceScenario.ConsumerPauseRecovery,
                typeof(KafkaBrokerFaultTests),
                nameof(KafkaBrokerFaultTests.should_resume_delivery_once_after_consumer_pause)
            ),
            new(
                TransportConformanceScenario.BrokerInterruptionRecovery,
                typeof(KafkaBrokerFaultTests),
                nameof(KafkaBrokerFaultTests.should_resume_delivery_once_after_broker_restart)
            ),
            new(
                TransportConformanceScenario.ReadFaultEndsListening,
                typeof(KafkaBrokerFaultTests),
                nameof(KafkaBrokerFaultTests.should_end_listening_on_a_read_fault_and_resume_on_a_rebuilt_subscription)
            ),
            _Bind(
                TransportConformanceScenario.StaleSettlement,
                nameof(
                    KafkaConsumerClientConformanceTests.should_not_settle_another_delivery_when_a_settled_value_is_used_again
                )
            ),
            _Bind(
                TransportConformanceScenario.HandlerFailureRedelivery,
                nameof(
                    KafkaConsumerClientConformanceTests.should_keep_the_delivery_and_the_listener_when_the_callback_throws
                )
            ),
            _Bind(
                TransportConformanceScenario.BoundedGracefulShutdown,
                nameof(KafkaConsumerClientConformanceTests.should_shutdown_idle_consumer_within_bound)
            ),
            _Bind(
                TransportConformanceScenario.QueueOwnership,
                nameof(KafkaConsumerClientConformanceTests.should_deliver_one_owned_queue_copy_across_replicas)
            ),
            new(
                TransportConformanceScenario.StartupRejectionBeforeSideEffects,
                typeof(ProviderConformanceEvidenceTests),
                nameof(should_reject_bus_route_before_storage_or_broker_side_effects)
            ),
            new(
                TransportConformanceScenario.RequestReplyStartupRejection,
                typeof(ProviderConformanceEvidenceTests),
                nameof(should_reject_requests_and_responders_at_startup_on_a_transport_without_request_reply)
            ),
            _Bind(
                TransportConformanceScenario.MalformedEnvelopeTerminalSettlement,
                nameof(
                    KafkaConsumerClientConformanceTests.should_terminally_commit_missing_required_headers_across_consumer_restart
                )
            ),
            _Bind(
                TransportConformanceScenario.StandardHeaderRoundTrip,
                nameof(KafkaConsumerClientConformanceTests.should_round_trip_every_standard_header_unchanged)
            ),
            _Bind(
                TransportConformanceScenario.HandlerConcurrencyCap,
                nameof(
                    KafkaConsumerClientConformanceTests.should_never_hand_over_more_deliveries_at_once_than_the_requested_concurrency
                )
            ),
            _Bind(
                TransportConformanceScenario.PerKeyOrdering,
                nameof(KafkaConsumerClientConformanceTests.should_deliver_the_messages_of_one_key_in_publish_order)
            ),
            _Bind(
                TransportConformanceScenario.BodySizeLimit,
                nameof(
                    KafkaConsumerClientConformanceTests.should_round_trip_a_body_at_the_size_limit_and_refuse_one_byte_more
                )
            ),
        ];

        TransportConformanceTestBindings.GetValidationErrors(profile, bindings).Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_bus_route_before_storage_or_broker_side_effects()
    {
        var storageResolveCalls = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(options =>
        {
            options.UseKafka("localhost:9092");
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message<KafkaBusContract>("orders.changed");
            messaging.AddModule<KafkaBusConsumerModule>();
        });
        services.AddMessagingProviderCapabilities(
            MessagingProviderCapabilities.Storage(
                "TestStorage",
                [MessageLane.Bus, MessageLane.Queue],
                supportsDelayedScheduling: true,
                inboxGuarantee: InboxGuarantee.Transactional
            )
        );
        services.AddSingleton<IStorageTableNames>(_ =>
        {
            storageResolveCalls++;
            return new FixedStorageTableNames();
        });

        await using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await act.Should()
            .ThrowAsync<MessagingConfigurationException>()
            .WithMessage("*Kafka*does not support Bus*Supported lanes: Queue*");
        storageResolveCalls.Should().Be(0);
    }

    private static TransportConformanceTestBinding _Bind(TransportConformanceScenario scenario, string method) =>
        new(scenario, typeof(KafkaConsumerClientConformanceTests), method);

    private sealed record KafkaBusContract;

    // A Bus consumer is what puts a message on the Bus lane, which Kafka does not have.
    private sealed class KafkaBusConsumer : IConsume<KafkaBusContract>
    {
        public ValueTask ConsumeAsync(ConsumeContext<KafkaBusContract> context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private sealed class KafkaBusConsumerModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog) =>
            catalog.AddBusConsumer<KafkaBusConsumer, KafkaBusContract>(
                "tests.kafka.bus-consumer",
                everyInstance: false,
                static (_, _, _) => ValueTask.CompletedTask
            );
    }

    private sealed class FixedStorageTableNames : IStorageTableNames
    {
        public string GetPublishedTableName() => "published";

        public string GetReceivedTableName() => "received";
    }
}
