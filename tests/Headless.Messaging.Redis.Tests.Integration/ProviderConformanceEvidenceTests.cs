// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Tests.Capabilities;
using Tests.Guarantees;

namespace Tests;

[Collection<RedisMessagingFixture>]
public sealed class ProviderConformanceEvidenceTests(RedisMessagingFixture fixture) : TestBase
{
    [Fact]
    public void should_run_every_guarantee_this_provider_inherits() =>
        GuaranteeBindings.GetLeafErrors(typeof(ProviderConformanceEvidenceTests).Assembly).Should().BeEmpty();

    [Fact]
    public Task should_prove_routing_affinity_mapping_or_header() =>
        TransportRoutingAffinityConformance.AssertAsync(new RedisProviderConformanceDriver(fixture), AbortToken);

    [Fact]
    public Task should_run_one_key_at_a_time_on_a_sequential_consumer() =>
        TransportKeySequencingConformance.AssertAsync(new RedisProviderConformanceDriver(fixture), AbortToken);

    [Fact]
    public Task should_close_a_batch_on_its_maximum_size_or_its_maximum_wait() =>
        TransportBatchConsumeConformance.AssertAsync(new RedisProviderConformanceDriver(fixture), AbortToken);

    [Fact]
    public Task should_reject_a_route_requiring_routing_affinity_at_startup_before_any_side_effect() =>
        TransportStartupRejectionConformance.AssertRoutingAffinityRejectedAsync(
            new RedisProviderConformanceDriver(fixture).ConfigureRequestReplyTransport,
            AbortToken
        );

    [Fact]
    public void should_back_every_supported_manifest_scenario_with_a_test()
    {
        var profile = TransportConformanceManifest.Providers["Redis"];
        TransportConformanceTestBinding[] bindings =
        [
            new(
                TransportConformanceScenario.StartupRejectionBeforeSideEffects,
                typeof(ProviderConformanceEvidenceTests),
                nameof(should_reject_a_route_requiring_routing_affinity_at_startup_before_any_side_effect)
            ),
            new(
                TransportConformanceScenario.ConnectionDropRecovery,
                typeof(RedisNetworkFaultTests),
                nameof(RedisNetworkFaultTests.should_resume_delivery_once_after_the_connection_is_dropped)
            ),
            new(
                TransportConformanceScenario.PublishDuringOutage,
                typeof(RedisNetworkFaultTests),
                nameof(RedisNetworkFaultTests.should_keep_consuming_after_publishes_during_an_outage)
            ),
            new(
                TransportConformanceScenario.RawPayloadConsumption,
                typeof(RedisRawPayloadTests),
                nameof(RedisRawPayloadTests.should_consume_a_headerless_entry_once_and_poison_a_malformed_body)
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
                nameof(RedisConsumerConformanceTests.should_round_trip_queue_message_body_and_headers)
            ),
            _Bind(
                TransportConformanceScenario.BusRoundTrip,
                nameof(
                    RedisConsumerConformanceTests.should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete
                )
            ),
            _Bind(
                TransportConformanceScenario.HeaderRoundTrip,
                nameof(RedisConsumerConformanceTests.should_round_trip_queue_message_body_and_headers)
            ),
            _Bind(
                TransportConformanceScenario.EmptyBodyDispatch,
                nameof(RedisConsumerConformanceTests.should_dispatch_empty_message_body)
            ),
            _Bind(
                TransportConformanceScenario.CommitSettlement,
                nameof(RedisConsumerConformanceTests.should_commit_real_delivery_and_prevent_redelivery)
            ),
            _Bind(
                TransportConformanceScenario.RejectRedelivery,
                nameof(RedisConsumerConformanceTests.should_reject_real_delivery_and_observe_redelivery)
            ),
            new(
                TransportConformanceScenario.ConsumerPauseRecovery,
                typeof(RedisBrokerFaultTests),
                nameof(RedisBrokerFaultTests.should_resume_delivery_once_after_consumer_pause)
            ),
            new(
                TransportConformanceScenario.BrokerInterruptionRecovery,
                typeof(RedisBrokerFaultTests),
                nameof(RedisBrokerFaultTests.should_resume_delivery_once_after_broker_restart)
            ),
            new(
                TransportConformanceScenario.ReadFaultEndsListening,
                typeof(RedisBrokerFaultTests),
                nameof(RedisBrokerFaultTests.should_end_listening_on_a_read_fault_and_resume_on_a_rebuilt_subscription)
            ),
            _Bind(
                TransportConformanceScenario.StaleSettlement,
                nameof(
                    RedisConsumerConformanceTests.should_not_settle_another_delivery_when_a_settled_value_is_used_again
                )
            ),
            _Bind(
                TransportConformanceScenario.HandlerFailureRedelivery,
                nameof(RedisConsumerConformanceTests.should_keep_the_delivery_and_the_listener_when_the_callback_throws)
            ),
            _Bind(
                TransportConformanceScenario.BoundedGracefulShutdown,
                nameof(RedisConsumerConformanceTests.should_shutdown_idle_consumer_within_bound)
            ),
            _Bind(
                TransportConformanceScenario.BusConsumerIdentityFanOut,
                nameof(
                    RedisConsumerConformanceTests.should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete
                )
            ),
            _Bind(
                TransportConformanceScenario.BusReplicaCompetition,
                nameof(
                    RedisConsumerConformanceTests.should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete
                )
            ),
            _Bind(
                TransportConformanceScenario.QueueOwnership,
                nameof(RedisConsumerConformanceTests.should_deliver_one_owned_queue_copy_across_replicas)
            ),
            _Bind(
                TransportConformanceScenario.SameNameLaneIsolation,
                nameof(RedisConsumerConformanceTests.should_isolate_same_logical_name_between_bus_and_queue)
            ),
            _Bind(
                TransportConformanceScenario.MalformedEnvelopeTerminalSettlement,
                nameof(RedisConsumerConformanceTests.should_terminally_ack_malformed_entry_across_consumer_restart)
            ),
            _BindRequestReply(
                TransportConformanceScenario.RequestReplyRoundTrip,
                nameof(RedisRequestReplyConformanceTests.should_return_the_typed_response_of_a_request)
            ),
            _BindRequestReply(
                TransportConformanceScenario.RequestReplyCallerIsolation,
                nameof(RedisRequestReplyConformanceTests.should_give_each_caller_only_its_own_replies)
            ),
            _BindRequestReply(
                TransportConformanceScenario.RequestReplyCallerIsolation,
                nameof(RedisRequestReplyConformanceTests.should_never_deliver_a_reply_to_a_restarted_caller)
            ),
            _BindRequestReply(
                TransportConformanceScenario.RequestReplyForeignAddressRefusal,
                nameof(RedisRequestReplyConformanceTests.should_never_write_a_reply_to_a_foreign_reply_address)
            ),
            _BindRequestReply(
                TransportConformanceScenario.RequestReplyCallerCleanup,
                nameof(RedisRequestReplyConformanceTests.should_leave_no_reply_objects_after_the_caller_stops)
            ),
            _Bind(
                TransportConformanceScenario.StandardHeaderRoundTrip,
                nameof(RedisConsumerConformanceTests.should_round_trip_every_standard_header_unchanged)
            ),
            _Bind(
                TransportConformanceScenario.HandlerConcurrencyCap,
                nameof(
                    RedisConsumerConformanceTests.should_never_hand_over_more_deliveries_at_once_than_the_requested_concurrency
                )
            ),
        ];

        TransportConformanceTestBindings.GetValidationErrors(profile, bindings).Should().BeEmpty();
    }

    private static TransportConformanceTestBinding _Bind(TransportConformanceScenario scenario, string method) =>
        new(scenario, typeof(RedisConsumerConformanceTests), method);

    private static TransportConformanceTestBinding _BindRequestReply(
        TransportConformanceScenario scenario,
        string method
    ) => new(scenario, typeof(RedisRequestReplyConformanceTests), method);
}
