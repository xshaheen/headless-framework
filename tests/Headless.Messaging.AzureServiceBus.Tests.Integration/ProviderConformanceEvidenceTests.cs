// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Tests.Capabilities;
using Tests.Guarantees;
using Tests.RequestReply;
using static Tests.Capabilities.TransportConformanceScenario;
using static Tests.Capabilities.TransportConformanceTestBindings;
using Consumer = Tests.AzureServiceBusConsumerClientHarnessTests;
using EmulatorConsumer = Tests.AzureServiceBusEmulatorConsumerClientHarnessTests;
using EmulatorNetworkFaults = Tests.AzureServiceBusEmulatorNetworkFaultTests;
using EmulatorRawPayload = Tests.AzureServiceBusEmulatorRawPayloadTests;
using EmulatorTransport = Tests.AzureServiceBusEmulatorTransportTests;
using LiveTransport = Tests.AzureServiceBusTransportTests;
using RawPayload = Tests.AzureServiceBusRawPayloadTests;
using StartupRejection = Tests.AzureServiceBusStartupRejectionTests;

namespace Tests;

[Collection("AzureServiceBus")]
public sealed class ProviderConformanceEvidenceTests(AzureServiceBusFixture fixture) : TestBase
{
    [Fact]
    public void should_run_every_guarantee_this_provider_inherits() =>
        GuaranteeBindings.GetLeafErrors(typeof(ProviderConformanceEvidenceTests).Assembly).Should().BeEmpty();

    [Fact]
    public Task should_prove_routing_affinity_mapping_or_header() =>
        TransportRoutingAffinityConformance.AssertAsync(
            new AzureServiceBusProviderConformanceDriver(fixture),
            AbortToken
        );

    [Fact]
    public Task should_reject_requests_and_responders_at_startup_on_a_transport_without_request_reply() =>
        TransportRequestReplyConformance.AssertRejectedAtStartupAsync(
            new AzureServiceBusProviderConformanceDriver(fixture),
            AbortToken
        );

    [Fact]
    public void should_back_every_supported_manifest_scenario_with_a_test()
    {
        TransportConformanceTestBinding[] bindings =
        [
            .. For<ProviderConformanceEvidenceTests>(
                (RoutingAffinityMappingOrHeader, nameof(should_prove_routing_affinity_mapping_or_header)),
                (
                    RequestReplyStartupRejection,
                    nameof(should_reject_requests_and_responders_at_startup_on_a_transport_without_request_reply)
                )
            ),
            .. ForConsumer<Consumer>(
                QueueRoundTrip,
                HeaderRoundTrip,
                CommitSettlement,
                RejectRedelivery,
                BoundedGracefulShutdown,
                HeaderBuilderFailureRedelivery
            ),
            .. For<Consumer>(
                (
                    BusConsumerIdentityFanOut,
                    nameof(Consumer.should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete)
                ),
                (
                    BusReplicaCompetition,
                    nameof(Consumer.should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete)
                ),
                (QueueOwnership, nameof(Consumer.should_deliver_one_owned_queue_copy_across_replicas)),
                (SameNameLaneIsolation, nameof(Consumer.should_isolate_same_logical_name_between_bus_and_queue))
            ),
            .. For<LiveTransport>(
                (BusRoundTrip, nameof(LiveTransport.should_fan_out_bus_delivery_to_distinct_subscriptions))
            ),
            .. ForBrokerFaults<AzureServiceBusBrokerFaultTests>(ConsumerPauseRecovery),
            .. For<RawPayload>(
                (
                    RawPayloadConsumption,
                    nameof(
                        RawPayload.should_run_the_handler_once_when_azure_redelivers_a_headerless_message_it_already_handled
                    )
                )
            ),
            .. For<StartupRejection>(
                (
                    StartupRejectionBeforeSideEffects,
                    nameof(
                        StartupRejection.should_reject_a_route_requiring_routing_affinity_at_startup_before_any_side_effect
                    )
                )
            ),
        ];

        GetValidationErrors(TransportConformanceManifest.Providers["Azure Service Bus"], bindings).Should().BeEmpty();
    }

    [Fact]
    public void should_back_every_supported_emulator_manifest_scenario_with_a_test()
    {
        var profile = TransportConformanceManifest.Providers[AzureServiceBusEmulatorFixture.ProviderName];
        TransportConformanceTestBinding[] bindings =
        [
            .. ForConsumer<EmulatorConsumer>(
                QueueRoundTrip,
                HeaderRoundTrip,
                EmptyBodyDispatch,
                CommitSettlement,
                RejectRedelivery,
                StaleSettlement,
                HandlerFailureRedelivery,
                BoundedGracefulShutdown,
                HeaderBuilderFailureRedelivery,
                DeadLetterSingleCopy,
                StandardHeaderRoundTrip,
                HandlerConcurrencyCap,
                PerKeyOrdering,
                BodySizeLimit,
                MessageExpiry
            ),
            .. For<EmulatorConsumer>(
                (
                    MalformedEnvelopeTerminalSettlement,
                    nameof(EmulatorConsumer.should_dead_letter_missing_required_headers_across_consumer_restart)
                ),
                (BoundedGracefulShutdown, nameof(EmulatorConsumer.should_bound_shutdown_while_handler_is_active))
            ),
            .. For<EmulatorTransport>(
                (BusRoundTrip, nameof(EmulatorTransport.should_fan_out_bus_delivery_to_the_configured_subscriptions)),
                (KeySequencing, nameof(EmulatorTransport.should_run_one_key_at_a_time_on_a_sequential_consumer)),
                (BatchConsume, nameof(EmulatorTransport.should_close_a_batch_on_its_maximum_size_or_its_maximum_wait))
            ),
            .. ForBrokerFaults<AzureServiceBusEmulatorBrokerFaultTests>(
                ConsumerPauseRecovery,
                BrokerInterruptionRecovery,
                ReadFaultEndsListening
            ),
            .. ForNetworkFaults<EmulatorNetworkFaults>(
                (
                    ConnectionDropRecovery,
                    nameof(EmulatorNetworkFaults.should_stop_consuming_while_the_proxy_is_cut_and_resume_once_after)
                )
            ),
            .. For<EmulatorRawPayload>(
                (
                    RawPayloadConsumption,
                    nameof(
                        EmulatorRawPayload.should_run_the_handler_once_when_azure_redelivers_a_headerless_message_it_already_handled
                    )
                )
            ),
            .. For<StartupRejection>(
                (
                    StartupRejectionBeforeSideEffects,
                    nameof(
                        StartupRejection.should_reject_a_route_requiring_routing_affinity_at_startup_before_any_side_effect
                    )
                ),
                (
                    RequestReplyStartupRejection,
                    nameof(
                        StartupRejection.should_reject_requests_and_responders_at_startup_on_a_transport_without_request_reply
                    )
                )
            ),
        ];

        GetValidationErrors(profile, bindings).Should().BeEmpty();
    }
}
