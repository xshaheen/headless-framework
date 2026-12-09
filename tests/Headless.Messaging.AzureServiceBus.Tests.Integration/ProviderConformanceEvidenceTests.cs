// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Tests.Capabilities;
using Tests.Guarantees;
using Tests.RequestReply;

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
        var profile = TransportConformanceManifest.Providers["Azure Service Bus"];
        TransportConformanceTestBinding[] bindings =
        [
            new(
                TransportConformanceScenario.RawPayloadConsumption,
                typeof(AzureServiceBusRawPayloadTests),
                nameof(
                    AzureServiceBusRawPayloadTests.should_run_the_handler_once_when_azure_redelivers_a_headerless_message_it_already_handled
                )
            ),
            new(
                TransportConformanceScenario.RoutingAffinityMappingOrHeader,
                typeof(ProviderConformanceEvidenceTests),
                nameof(should_prove_routing_affinity_mapping_or_header)
            ),
            _Bind(
                TransportConformanceScenario.QueueRoundTrip,
                nameof(AzureServiceBusConsumerClientHarnessTests.should_round_trip_queue_message_body_and_headers)
            ),
            new(
                TransportConformanceScenario.BusRoundTrip,
                typeof(AzureServiceBusTransportTests),
                nameof(AzureServiceBusTransportTests.should_fan_out_bus_delivery_to_distinct_subscriptions)
            ),
            _Bind(
                TransportConformanceScenario.HeaderRoundTrip,
                nameof(AzureServiceBusConsumerClientHarnessTests.should_round_trip_queue_message_body_and_headers)
            ),
            _Bind(
                TransportConformanceScenario.CommitSettlement,
                nameof(AzureServiceBusConsumerClientHarnessTests.should_commit_real_delivery_and_prevent_redelivery)
            ),
            _Bind(
                TransportConformanceScenario.RejectRedelivery,
                nameof(AzureServiceBusConsumerClientHarnessTests.should_reject_real_delivery_and_observe_redelivery)
            ),
            new(
                TransportConformanceScenario.ConsumerPauseRecovery,
                typeof(AzureServiceBusBrokerFaultTests),
                nameof(AzureServiceBusBrokerFaultTests.should_resume_delivery_once_after_consumer_pause)
            ),
            _Bind(
                TransportConformanceScenario.BoundedGracefulShutdown,
                nameof(AzureServiceBusConsumerClientHarnessTests.should_shutdown_idle_consumer_within_bound)
            ),
            _Bind(
                TransportConformanceScenario.BusConsumerIdentityFanOut,
                nameof(
                    AzureServiceBusConsumerClientHarnessTests.should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete
                )
            ),
            _Bind(
                TransportConformanceScenario.BusReplicaCompetition,
                nameof(
                    AzureServiceBusConsumerClientHarnessTests.should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete
                )
            ),
            _Bind(
                TransportConformanceScenario.QueueOwnership,
                nameof(AzureServiceBusConsumerClientHarnessTests.should_deliver_one_owned_queue_copy_across_replicas)
            ),
            _Bind(
                TransportConformanceScenario.SameNameLaneIsolation,
                nameof(AzureServiceBusConsumerClientHarnessTests.should_isolate_same_logical_name_between_bus_and_queue)
            ),
            new(
                TransportConformanceScenario.StartupRejectionBeforeSideEffects,
                typeof(AzureServiceBusStartupRejectionTests),
                nameof(
                    AzureServiceBusStartupRejectionTests.should_reject_a_route_requiring_routing_affinity_at_startup_before_any_side_effect
                )
            ),
            new(
                TransportConformanceScenario.RequestReplyStartupRejection,
                typeof(ProviderConformanceEvidenceTests),
                nameof(should_reject_requests_and_responders_at_startup_on_a_transport_without_request_reply)
            ),
            _Bind(
                TransportConformanceScenario.HeaderBuilderFailureRedelivery,
                nameof(
                    AzureServiceBusConsumerClientHarnessTests.should_redeliver_then_give_up_when_the_header_builder_fails_transiently
                )
            ),
        ];

        TransportConformanceTestBindings.GetValidationErrors(profile, bindings).Should().BeEmpty();
    }

    [Fact]
    public void should_back_every_supported_emulator_manifest_scenario_with_a_test()
    {
        var profile = TransportConformanceManifest.Providers[AzureServiceBusEmulatorFixture.ProviderName];
        TransportConformanceTestBinding[] bindings =
        [
            _BindEmulator(
                TransportConformanceScenario.QueueRoundTrip,
                nameof(
                    AzureServiceBusEmulatorConsumerClientHarnessTests.should_round_trip_queue_message_body_and_headers
                )
            ),
            _BindEmulator(
                TransportConformanceScenario.HeaderRoundTrip,
                nameof(
                    AzureServiceBusEmulatorConsumerClientHarnessTests.should_round_trip_queue_message_body_and_headers
                )
            ),
            new(
                TransportConformanceScenario.BusRoundTrip,
                typeof(AzureServiceBusEmulatorTransportTests),
                nameof(
                    AzureServiceBusEmulatorTransportTests.should_fan_out_bus_delivery_to_the_configured_subscriptions
                )
            ),
            _BindEmulator(
                TransportConformanceScenario.CommitSettlement,
                nameof(
                    AzureServiceBusEmulatorConsumerClientHarnessTests.should_commit_real_delivery_and_prevent_redelivery
                )
            ),
            _BindEmulator(
                TransportConformanceScenario.RejectRedelivery,
                nameof(
                    AzureServiceBusEmulatorConsumerClientHarnessTests.should_reject_real_delivery_and_observe_redelivery
                )
            ),
            _BindEmulator(
                TransportConformanceScenario.StaleSettlement,
                nameof(
                    AzureServiceBusEmulatorConsumerClientHarnessTests.should_not_settle_another_delivery_when_a_settled_value_is_used_again
                )
            ),
            _BindEmulator(
                TransportConformanceScenario.HandlerFailureRedelivery,
                nameof(
                    AzureServiceBusEmulatorConsumerClientHarnessTests.should_keep_the_delivery_and_the_listener_when_the_callback_throws
                )
            ),
            new(
                TransportConformanceScenario.KeySequencing,
                typeof(AzureServiceBusEmulatorTransportTests),
                nameof(AzureServiceBusEmulatorTransportTests.should_run_one_key_at_a_time_on_a_sequential_consumer)
            ),
            new(
                TransportConformanceScenario.BatchConsume,
                typeof(AzureServiceBusEmulatorTransportTests),
                nameof(
                    AzureServiceBusEmulatorTransportTests.should_close_a_batch_on_its_maximum_size_or_its_maximum_wait
                )
            ),
            new(
                TransportConformanceScenario.ConsumerPauseRecovery,
                typeof(AzureServiceBusEmulatorBrokerFaultTests),
                nameof(AzureServiceBusEmulatorBrokerFaultTests.should_resume_delivery_once_after_consumer_pause)
            ),
            new(
                TransportConformanceScenario.BrokerInterruptionRecovery,
                typeof(AzureServiceBusEmulatorBrokerFaultTests),
                nameof(AzureServiceBusEmulatorBrokerFaultTests.should_resume_delivery_once_after_broker_restart)
            ),
            new(
                TransportConformanceScenario.ConnectionDropRecovery,
                typeof(AzureServiceBusEmulatorNetworkFaultTests),
                nameof(
                    AzureServiceBusEmulatorNetworkFaultTests.should_stop_consuming_while_the_proxy_is_cut_and_resume_once_after
                )
            ),
            new(
                TransportConformanceScenario.ConnectionDropRecovery,
                typeof(AzureServiceBusEmulatorNetworkFaultTests),
                nameof(
                    AzureServiceBusEmulatorNetworkFaultTests.should_resume_delivery_once_after_the_connection_is_dropped
                )
            ),
            new(
                TransportConformanceScenario.PublishDuringOutage,
                typeof(AzureServiceBusEmulatorNetworkFaultTests),
                nameof(AzureServiceBusEmulatorNetworkFaultTests.should_keep_consuming_after_publishes_during_an_outage)
            ),
            _BindEmulator(
                TransportConformanceScenario.HeaderBuilderFailureRedelivery,
                nameof(
                    AzureServiceBusEmulatorConsumerClientHarnessTests.should_redeliver_then_give_up_when_the_header_builder_fails_transiently
                )
            ),
            _BindEmulator(
                TransportConformanceScenario.EmptyBodyDispatch,
                nameof(AzureServiceBusEmulatorConsumerClientHarnessTests.should_dispatch_empty_message_body)
            ),
            _BindEmulator(
                TransportConformanceScenario.StandardHeaderRoundTrip,
                nameof(
                    AzureServiceBusEmulatorConsumerClientHarnessTests.should_round_trip_every_standard_header_unchanged
                )
            ),
            _BindEmulator(
                TransportConformanceScenario.HandlerConcurrencyCap,
                nameof(
                    AzureServiceBusEmulatorConsumerClientHarnessTests.should_never_hand_over_more_deliveries_at_once_than_the_requested_concurrency
                )
            ),
            _BindEmulator(
                TransportConformanceScenario.DeadLetterSingleCopy,
                nameof(
                    AzureServiceBusEmulatorConsumerClientHarnessTests.should_keep_one_dead_letter_copy_and_settle_the_original_once
                )
            ),
            _BindEmulator(
                TransportConformanceScenario.MessageExpiry,
                nameof(
                    AzureServiceBusEmulatorConsumerClientHarnessTests.should_not_deliver_a_message_that_expired_before_it_was_consumed
                )
            ),
            _BindEmulator(
                TransportConformanceScenario.BodySizeLimit,
                nameof(
                    AzureServiceBusEmulatorConsumerClientHarnessTests.should_round_trip_a_body_at_the_size_limit_and_refuse_one_byte_more
                )
            ),
            _BindEmulator(
                TransportConformanceScenario.PerKeyOrdering,
                nameof(
                    AzureServiceBusEmulatorConsumerClientHarnessTests.should_deliver_the_messages_of_one_key_in_publish_order
                )
            ),
            _BindEmulator(
                TransportConformanceScenario.MalformedEnvelopeTerminalSettlement,
                nameof(
                    AzureServiceBusEmulatorConsumerClientHarnessTests.should_dead_letter_missing_required_headers_across_consumer_restart
                )
            ),
            new(
                TransportConformanceScenario.RawPayloadConsumption,
                typeof(AzureServiceBusEmulatorRawPayloadTests),
                nameof(
                    AzureServiceBusEmulatorRawPayloadTests.should_run_the_handler_once_when_azure_redelivers_a_headerless_message_it_already_handled
                )
            ),
            _BindEmulator(
                TransportConformanceScenario.BoundedGracefulShutdown,
                nameof(AzureServiceBusEmulatorConsumerClientHarnessTests.should_shutdown_idle_consumer_within_bound)
            ),
            _BindEmulator(
                TransportConformanceScenario.BoundedGracefulShutdown,
                nameof(AzureServiceBusEmulatorConsumerClientHarnessTests.should_bound_shutdown_while_handler_is_active)
            ),
            new(
                TransportConformanceScenario.StartupRejectionBeforeSideEffects,
                typeof(AzureServiceBusStartupRejectionTests),
                nameof(
                    AzureServiceBusStartupRejectionTests.should_reject_a_route_requiring_routing_affinity_at_startup_before_any_side_effect
                )
            ),
            new(
                TransportConformanceScenario.RequestReplyStartupRejection,
                typeof(AzureServiceBusStartupRejectionTests),
                nameof(
                    AzureServiceBusStartupRejectionTests.should_reject_requests_and_responders_at_startup_on_a_transport_without_request_reply
                )
            ),
        ];

        TransportConformanceTestBindings.GetValidationErrors(profile, bindings).Should().BeEmpty();
    }

    private static TransportConformanceTestBinding _BindEmulator(
        TransportConformanceScenario scenario,
        string method
    ) => new(scenario, typeof(AzureServiceBusEmulatorConsumerClientHarnessTests), method);

    private static TransportConformanceTestBinding _Bind(TransportConformanceScenario scenario, string method) =>
        new(scenario, typeof(AzureServiceBusConsumerClientHarnessTests), method);
}
