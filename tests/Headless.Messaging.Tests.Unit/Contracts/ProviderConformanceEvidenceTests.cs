// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Tests.Capabilities;
using static Tests.Capabilities.TransportConformanceScenario;
using BrokerFaults = Tests.Contracts.SimulatorBrokerFaultTests;
using Consumer = Tests.Contracts.SimulatorConsumerConformanceTests;
using NetworkFaults = Tests.Contracts.SimulatorNetworkFaultTests;
using RequestReplySuite = Tests.Contracts.SimulatorRequestReplyConformanceTests;

namespace Tests.Contracts;

[Collection(Tests.RequestReply.RequestReplyCollection.Name)]
public sealed class ProviderConformanceEvidenceTests : TestBase
{
    [Fact]
    public void should_bind_every_supported_simulator_scenario_to_an_existing_test()
    {
        TransportConformanceTestBinding[] bindings =
        [
            .. _For<Consumer>(
                (
                    StartupRejectionBeforeSideEffects,
                    nameof(Consumer.should_reject_a_route_requiring_routing_affinity_at_startup_before_any_side_effect)
                ),
                (RoutingAffinityMappingOrHeader, nameof(Consumer.should_prove_routing_affinity_mapping_or_header)),
                (KeySequencing, nameof(Consumer.should_run_one_key_at_a_time_on_a_sequential_consumer)),
                (BatchConsume, nameof(Consumer.should_close_a_batch_on_its_maximum_size_or_its_maximum_wait)),
                (QueueRoundTrip, nameof(Consumer.should_round_trip_queue_message_body_and_headers)),
                (
                    BusRoundTrip,
                    nameof(Consumer.should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete)
                ),
                (HeaderRoundTrip, nameof(Consumer.should_round_trip_queue_message_body_and_headers)),
                (EmptyBodyDispatch, nameof(Consumer.should_dispatch_empty_message_body)),
                (CommitSettlement, nameof(Consumer.should_commit_real_delivery_and_prevent_redelivery)),
                (RejectRedelivery, nameof(Consumer.should_reject_real_delivery_and_observe_redelivery)),
                (
                    StaleSettlement,
                    nameof(Consumer.should_not_settle_another_delivery_when_a_settled_value_is_used_again)
                ),
                (
                    HandlerFailureRedelivery,
                    nameof(Consumer.should_keep_the_delivery_and_the_listener_when_the_callback_throws)
                ),
                (BoundedGracefulShutdown, nameof(Consumer.should_bound_shutdown_while_handler_is_active)),
                (
                    BusConsumerIdentityFanOut,
                    nameof(Consumer.should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete)
                ),
                (
                    BusReplicaCompetition,
                    nameof(Consumer.should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete)
                ),
                (QueueOwnership, nameof(Consumer.should_deliver_one_owned_queue_copy_across_replicas)),
                (SameNameLaneIsolation, nameof(Consumer.should_isolate_same_logical_name_between_bus_and_queue)),
                (DeadLetterSingleCopy, nameof(Consumer.should_keep_one_dead_letter_copy_and_settle_the_original_once)),
                (StandardHeaderRoundTrip, nameof(Consumer.should_round_trip_every_standard_header_unchanged)),
                (
                    HandlerConcurrencyCap,
                    nameof(Consumer.should_never_hand_over_more_deliveries_at_once_than_the_requested_concurrency)
                )
            ),
            .. _For<BrokerFaults>(
                (ConsumerPauseRecovery, nameof(BrokerFaults.should_resume_delivery_once_after_consumer_pause)),
                (BrokerInterruptionRecovery, nameof(BrokerFaults.should_resume_delivery_once_after_broker_restart)),
                (
                    ReadFaultEndsListening,
                    nameof(BrokerFaults.should_end_listening_on_a_read_fault_and_resume_on_a_rebuilt_subscription)
                )
            ),
            .. _For<NetworkFaults>(
                (
                    ConnectionDropRecovery,
                    nameof(NetworkFaults.should_resume_delivery_once_after_the_connection_is_dropped)
                ),
                (PublishDuringOutage, nameof(NetworkFaults.should_keep_consuming_after_publishes_during_an_outage))
            ),
            .. _For<RequestReplySuite>(
                (RequestReplyRoundTrip, nameof(RequestReplySuite.should_return_the_typed_response_of_a_request)),
                (RequestReplyCallerIsolation, nameof(RequestReplySuite.should_give_each_caller_only_its_own_replies)),
                (
                    RequestReplyCallerIsolation,
                    nameof(RequestReplySuite.should_never_deliver_a_reply_to_a_restarted_caller)
                ),
                (
                    RequestReplyForeignAddressRefusal,
                    nameof(RequestReplySuite.should_never_write_a_reply_to_a_foreign_reply_address)
                ),
                (
                    RequestReplyCallerCleanup,
                    nameof(RequestReplySuite.should_leave_no_reply_objects_after_the_caller_stops)
                )
            ),
        ];

        // Every bound method is itself an xUnit test in this assembly, so it already runs on its own;
        // this test only proves the manifest and the bindings still line up.
        TransportConformanceTestBindings
            .GetValidationErrors(TransportConformanceManifest.Simulator, bindings)
            .Should()
            .BeEmpty();
    }

    private static TransportConformanceTestBinding[] _For<TTest>(
        params (TransportConformanceScenario Scenario, string Method)[] entries
    ) => [.. entries.Select(e => new TransportConformanceTestBinding(e.Scenario, typeof(TTest), e.Method))];
}
