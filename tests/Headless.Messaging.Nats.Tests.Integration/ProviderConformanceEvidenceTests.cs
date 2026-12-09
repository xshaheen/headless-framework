// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Tests.Capabilities;
using Tests.Guarantees;
using static Tests.Capabilities.TransportConformanceScenario;
using static Tests.Capabilities.TransportConformanceTestBindings;
using Consumer = Tests.NatsConsumerClientTests;
using RawPayload = Tests.NatsRawPayloadTests;

namespace Tests;

[Collection("Nats")]
public sealed class ProviderConformanceEvidenceTests(NatsFixture fixture) : TestBase
{
    [Fact]
    public void should_run_every_guarantee_this_provider_inherits() =>
        GuaranteeBindings.GetLeafErrors(typeof(ProviderConformanceEvidenceTests).Assembly).Should().BeEmpty();

    [Fact]
    public Task should_prove_routing_affinity_mapping_or_header() =>
        TransportRoutingAffinityConformance.AssertAsync(new NatsProviderConformanceDriver(fixture), AbortToken);

    [Fact]
    public Task should_run_one_key_at_a_time_on_a_sequential_consumer() =>
        TransportKeySequencingConformance.AssertAsync(new NatsProviderConformanceDriver(fixture), AbortToken);

    [Fact]
    public Task should_close_a_batch_on_its_maximum_size_or_its_maximum_wait() =>
        TransportBatchConsumeConformance.AssertAsync(new NatsProviderConformanceDriver(fixture), AbortToken);

    [Fact]
    public Task should_reject_a_route_requiring_routing_affinity_at_startup_before_any_side_effect() =>
        TransportStartupRejectionConformance.AssertRoutingAffinityRejectedAsync(
            new NatsProviderConformanceDriver(fixture).ConfigureRequestReplyTransport,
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
                    nameof(should_reject_a_route_requiring_routing_affinity_at_startup_before_any_side_effect)
                ),
                (RoutingAffinityMappingOrHeader, nameof(should_prove_routing_affinity_mapping_or_header)),
                (KeySequencing, nameof(should_run_one_key_at_a_time_on_a_sequential_consumer)),
                (BatchConsume, nameof(should_close_a_batch_on_its_maximum_size_or_its_maximum_wait))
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
                BodySizeLimit,
                MessageExpiry
            ),
            .. For<Consumer>(
                (BusRoundTrip, nameof(Consumer.should_fan_out_bus_message_to_distinct_real_subscriptions)),
                (
                    BusConsumerIdentityFanOut,
                    nameof(Consumer.should_fan_out_one_bus_copy_per_consumer_identity_while_replicas_compete)
                ),
                (
                    BusReplicaCompetition,
                    nameof(Consumer.should_fan_out_one_bus_copy_per_consumer_identity_while_replicas_compete)
                ),
                (QueueOwnership, nameof(Consumer.should_deliver_one_owned_queue_copy_across_replicas)),
                (SameNameLaneIsolation, nameof(Consumer.should_isolate_same_logical_name_across_bus_and_queue)),
                (
                    MalformedEnvelopeTerminalSettlement,
                    nameof(Consumer.should_terminally_acknowledge_malformed_envelope_across_consumer_restart)
                )
            ),
            .. ForNetworkFaults<NatsNetworkFaultTests>(),
            .. ForBrokerFaults<NatsBrokerFaultTests>(
                ConsumerPauseRecovery,
                BrokerInterruptionRecovery,
                ReadFaultEndsListening
            ),
            .. For<RawPayload>(
                (
                    RawPayloadConsumption,
                    nameof(
                        RawPayload.should_consume_a_headerless_message_once_across_a_redelivery_of_the_stored_message
                    )
                )
            ),
            .. ForRequestReply<NatsRequestReplyConformanceTests>(),
        ];

        GetValidationErrors(TransportConformanceManifest.Providers["NATS"], bindings).Should().BeEmpty();
    }
}
