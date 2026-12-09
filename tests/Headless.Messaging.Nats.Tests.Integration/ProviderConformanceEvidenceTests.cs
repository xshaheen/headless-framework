// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Tests.Capabilities;
using Tests.Guarantees;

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
        var profile = TransportConformanceManifest.Providers["NATS"];
        TransportConformanceTestBinding[] bindings =
        [
            new(
                TransportConformanceScenario.StartupRejectionBeforeSideEffects,
                typeof(ProviderConformanceEvidenceTests),
                nameof(should_reject_a_route_requiring_routing_affinity_at_startup_before_any_side_effect)
            ),
            new(
                TransportConformanceScenario.ConnectionDropRecovery,
                typeof(NatsNetworkFaultTests),
                nameof(NatsNetworkFaultTests.should_resume_delivery_once_after_the_connection_is_dropped)
            ),
            new(
                TransportConformanceScenario.PublishDuringOutage,
                typeof(NatsNetworkFaultTests),
                nameof(NatsNetworkFaultTests.should_keep_consuming_after_publishes_during_an_outage)
            ),
            new(
                TransportConformanceScenario.RawPayloadConsumption,
                typeof(NatsRawPayloadTests),
                nameof(
                    NatsRawPayloadTests.should_consume_a_headerless_message_once_across_a_redelivery_of_the_stored_message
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
                nameof(NatsConsumerClientTests.should_round_trip_queue_message_body_and_headers)
            ),
            _Bind(
                TransportConformanceScenario.BusRoundTrip,
                nameof(NatsConsumerClientTests.should_fan_out_bus_message_to_distinct_real_subscriptions)
            ),
            _Bind(
                TransportConformanceScenario.HeaderRoundTrip,
                nameof(NatsConsumerClientTests.should_round_trip_queue_message_body_and_headers)
            ),
            _Bind(
                TransportConformanceScenario.EmptyBodyDispatch,
                nameof(NatsConsumerClientTests.should_dispatch_empty_message_body)
            ),
            _Bind(
                TransportConformanceScenario.CommitSettlement,
                nameof(NatsConsumerClientTests.should_commit_real_delivery_and_prevent_redelivery)
            ),
            _Bind(
                TransportConformanceScenario.RejectRedelivery,
                nameof(NatsConsumerClientTests.should_reject_real_delivery_and_observe_redelivery)
            ),
            new(
                TransportConformanceScenario.ConsumerPauseRecovery,
                typeof(NatsBrokerFaultTests),
                nameof(NatsBrokerFaultTests.should_resume_delivery_once_after_consumer_pause)
            ),
            new(
                TransportConformanceScenario.BrokerInterruptionRecovery,
                typeof(NatsBrokerFaultTests),
                nameof(NatsBrokerFaultTests.should_resume_delivery_once_after_broker_restart)
            ),
            new(
                TransportConformanceScenario.ReadFaultEndsListening,
                typeof(NatsBrokerFaultTests),
                nameof(NatsBrokerFaultTests.should_end_listening_on_a_read_fault_and_resume_on_a_rebuilt_subscription)
            ),
            _Bind(
                TransportConformanceScenario.StaleSettlement,
                nameof(NatsConsumerClientTests.should_not_settle_another_delivery_when_a_settled_value_is_used_again)
            ),
            _Bind(
                TransportConformanceScenario.HandlerFailureRedelivery,
                nameof(NatsConsumerClientTests.should_keep_the_delivery_and_the_listener_when_the_callback_throws)
            ),
            _Bind(
                TransportConformanceScenario.BoundedGracefulShutdown,
                nameof(NatsConsumerClientTests.should_shutdown_idle_consumer_within_bound)
            ),
            _Bind(
                TransportConformanceScenario.BusConsumerIdentityFanOut,
                nameof(NatsConsumerClientTests.should_fan_out_one_bus_copy_per_consumer_identity_while_replicas_compete)
            ),
            _Bind(
                TransportConformanceScenario.BusReplicaCompetition,
                nameof(NatsConsumerClientTests.should_fan_out_one_bus_copy_per_consumer_identity_while_replicas_compete)
            ),
            _Bind(
                TransportConformanceScenario.QueueOwnership,
                nameof(NatsConsumerClientTests.should_deliver_one_owned_queue_copy_across_replicas)
            ),
            _Bind(
                TransportConformanceScenario.SameNameLaneIsolation,
                nameof(NatsConsumerClientTests.should_isolate_same_logical_name_across_bus_and_queue)
            ),
            _Bind(
                TransportConformanceScenario.MalformedEnvelopeTerminalSettlement,
                nameof(NatsConsumerClientTests.should_terminally_acknowledge_malformed_envelope_across_consumer_restart)
            ),
            _BindRequestReply(
                TransportConformanceScenario.RequestReplyRoundTrip,
                nameof(NatsRequestReplyConformanceTests.should_return_the_typed_response_of_a_request)
            ),
            _BindRequestReply(
                TransportConformanceScenario.RequestReplyCallerIsolation,
                nameof(NatsRequestReplyConformanceTests.should_give_each_caller_only_its_own_replies)
            ),
            _BindRequestReply(
                TransportConformanceScenario.RequestReplyCallerIsolation,
                nameof(NatsRequestReplyConformanceTests.should_never_deliver_a_reply_to_a_restarted_caller)
            ),
            _BindRequestReply(
                TransportConformanceScenario.RequestReplyForeignAddressRefusal,
                nameof(NatsRequestReplyConformanceTests.should_never_write_a_reply_to_a_foreign_reply_address)
            ),
            _BindRequestReply(
                TransportConformanceScenario.RequestReplyCallerCleanup,
                nameof(NatsRequestReplyConformanceTests.should_leave_no_reply_objects_after_the_caller_stops)
            ),
            _Bind(
                TransportConformanceScenario.HeaderBuilderFailureRedelivery,
                nameof(NatsConsumerClientTests.should_redeliver_then_give_up_when_the_header_builder_fails_transiently)
            ),
            _Bind(
                TransportConformanceScenario.StandardHeaderRoundTrip,
                nameof(NatsConsumerClientTests.should_round_trip_every_standard_header_unchanged)
            ),
            _Bind(
                TransportConformanceScenario.HandlerConcurrencyCap,
                nameof(
                    NatsConsumerClientTests.should_never_hand_over_more_deliveries_at_once_than_the_requested_concurrency
                )
            ),
            _Bind(
                TransportConformanceScenario.BodySizeLimit,
                nameof(NatsConsumerClientTests.should_round_trip_a_body_at_the_size_limit_and_refuse_one_byte_more)
            ),
            _Bind(
                TransportConformanceScenario.MessageExpiry,
                nameof(NatsConsumerClientTests.should_not_deliver_a_message_that_expired_before_it_was_consumed)
            ),
        ];

        TransportConformanceTestBindings.GetValidationErrors(profile, bindings).Should().BeEmpty();
    }

    private static TransportConformanceTestBinding _Bind(TransportConformanceScenario scenario, string method) =>
        new(scenario, typeof(NatsConsumerClientTests), method);

    private static TransportConformanceTestBinding _BindRequestReply(
        TransportConformanceScenario scenario,
        string method
    ) => new(scenario, typeof(NatsRequestReplyConformanceTests), method);
}
