// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Capabilities;
using Tests.Guarantees;
using Tests.RequestReply;
using static Tests.Capabilities.TransportConformanceScenario;
using static Tests.Capabilities.TransportConformanceTestBindings;
using Consumer = Tests.KafkaConsumerClientConformanceTests;
using NetworkFaults = Tests.KafkaNetworkFaultTests;
using RawPayload = Tests.KafkaRawPayloadTests;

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
        TransportConformanceTestBinding[] bindings =
        [
            .. For<ProviderConformanceEvidenceTests>(
                (
                    StartupRejectionBeforeSideEffects,
                    nameof(should_reject_bus_route_before_storage_or_broker_side_effects)
                ),
                (RoutingAffinityMappingOrHeader, nameof(should_prove_routing_affinity_mapping_or_header)),
                (KeySequencing, nameof(should_run_one_key_at_a_time_on_a_sequential_consumer)),
                (BatchConsume, nameof(should_close_a_batch_on_its_maximum_size_or_its_maximum_wait)),
                (
                    RequestReplyStartupRejection,
                    nameof(should_reject_requests_and_responders_at_startup_on_a_transport_without_request_reply)
                )
            ),
            .. ForConsumer<Consumer>(
                QueueRoundTrip,
                HeaderRoundTrip,
                EmptyBodyDispatch,
                CommitSettlement,
                RejectRedelivery,
                StaleSettlement,
                HandlerFailureRedelivery,
                BoundedGracefulShutdown,
                HeaderBuilderFailureRedelivery,
                StandardHeaderRoundTrip,
                HandlerConcurrencyCap,
                PerKeyOrdering,
                BodySizeLimit
            ),
            .. For<Consumer>(
                (QueueOwnership, nameof(Consumer.should_deliver_one_owned_queue_copy_across_replicas)),
                (
                    MalformedEnvelopeTerminalSettlement,
                    nameof(Consumer.should_terminally_commit_missing_required_headers_across_consumer_restart)
                )
            ),
            .. ForNetworkFaults<NetworkFaults>(
                (
                    ConnectionDropRecovery,
                    nameof(NetworkFaults.should_stop_consuming_while_the_proxy_is_cut_and_resume_once_after)
                )
            ),
            .. ForBrokerFaults<KafkaBrokerFaultTests>(
                ConsumerPauseRecovery,
                BrokerInterruptionRecovery,
                ReadFaultEndsListening
            ),
            .. For<RawPayload>(
                (
                    RawPayloadConsumption,
                    nameof(RawPayload.should_consume_a_native_record_once_across_a_redelivery_when_its_contract_is_raw)
                )
            ),
        ];

        GetValidationErrors(TransportConformanceManifest.Providers["Kafka"], bindings).Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_bus_route_before_storage_or_broker_side_effects()
    {
        var storageResolveCalls = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(options => options.UseKafka("localhost:9092"));
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(KafkaBusContract.Topic, MessageLanes.Both);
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
            return Substitute.For<IStorageTableNames>();
        });

        await using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await act.Should()
            .ThrowAsync<MessagingConfigurationException>()
            .WithMessage("*Kafka*does not support Bus*Supported lanes: Queue*");
        storageResolveCalls.Should().Be(0);
    }

    private sealed record KafkaBusContract
    {
        public static readonly SignalTopic<KafkaBusContract> Topic = new("orders.changed");
    }

    // A Bus consumer is what puts a message on the Bus lane, which Kafka does not have.
    private sealed class KafkaBusConsumer : IConsume<KafkaBusContract>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<KafkaBusContract> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    private sealed class KafkaBusConsumerModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(KafkaBusContract.Topic);

            catalog.AddBusConsumer<KafkaBusConsumer, KafkaBusContract>(
                "tests.kafka.bus-consumer",
                everyInstance: false,
                static (_, _, _) => ValueTask.FromResult(Result.Success)
            );
        }
    }
}
