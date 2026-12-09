// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Tests.Capabilities;
using Tests.Guarantees;

namespace Tests;

public sealed class ProviderConformanceEvidenceTests : TestBase
{
    [Fact]
    public void should_run_every_guarantee_this_provider_inherits() =>
        GuaranteeBindings.GetLeafErrors(typeof(ProviderConformanceEvidenceTests).Assembly).Should().BeEmpty();

    [Fact]
    public void should_bind_every_supported_manifest_scenario_to_an_existing_test()
    {
        var profile = TransportConformanceManifest.Providers["InMemory"];
        TransportConformanceTestBinding[] bindings =
        [
            new(
                TransportConformanceScenario.StartupRejectionBeforeSideEffects,
                typeof(InMemoryProviderConformanceTests),
                nameof(
                    InMemoryProviderConformanceTests.should_reject_a_route_requiring_routing_affinity_at_startup_before_any_side_effect
                )
            ),
            new(
                TransportConformanceScenario.RoutingAffinityMappingOrHeader,
                typeof(InMemoryProviderConformanceTests),
                nameof(InMemoryProviderConformanceTests.should_prove_routing_affinity_mapping_or_header)
            ),
            new(
                TransportConformanceScenario.KeySequencing,
                typeof(InMemoryProviderConformanceTests),
                nameof(InMemoryProviderConformanceTests.should_run_one_key_at_a_time_on_a_sequential_consumer)
            ),
            new(
                TransportConformanceScenario.BatchConsume,
                typeof(InMemoryProviderConformanceTests),
                nameof(InMemoryProviderConformanceTests.should_close_a_batch_on_its_maximum_size_or_its_maximum_wait)
            ),
            new(
                TransportConformanceScenario.QueueRoundTrip,
                typeof(InMemoryQueueTransportTests),
                nameof(InMemoryQueueTransportTests.should_send_message_body)
            ),
            new(
                TransportConformanceScenario.BusRoundTrip,
                typeof(InMemoryBusTransportTests),
                nameof(InMemoryBusTransportTests.should_fan_out_message_to_every_subscribed_group)
            ),
            new(
                TransportConformanceScenario.HeaderRoundTrip,
                typeof(InMemoryQueueTransportTests),
                nameof(InMemoryQueueTransportTests.should_support_message_headers)
            ),
            new(
                TransportConformanceScenario.EmptyBodyDispatch,
                typeof(InMemoryQueueTransportTests),
                nameof(InMemoryQueueTransportTests.should_support_message_headers)
            ),
            new(
                TransportConformanceScenario.CommitSettlement,
                typeof(InMemoryConsumerClientTests),
                nameof(InMemoryConsumerClientTests.should_commit_and_release_semaphore)
            ),
            new(
                TransportConformanceScenario.RejectRedelivery,
                typeof(InMemoryConsumerClientTests),
                nameof(InMemoryConsumerClientTests.should_reject_and_release_semaphore)
            ),
            new(
                TransportConformanceScenario.BoundedGracefulShutdown,
                typeof(InMemoryConsumerClientTests),
                nameof(InMemoryConsumerClientTests.should_stop_listening_on_cancellation)
            ),
            _Bind(
                TransportConformanceScenario.BusConsumerIdentityFanOut,
                nameof(
                    InMemoryProviderConformanceTests.should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete
                )
            ),
            _Bind(
                TransportConformanceScenario.BusReplicaCompetition,
                nameof(
                    InMemoryProviderConformanceTests.should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete
                )
            ),
            _Bind(
                TransportConformanceScenario.QueueOwnership,
                nameof(InMemoryProviderConformanceTests.should_deliver_one_owned_queue_copy_across_replicas)
            ),
            _Bind(
                TransportConformanceScenario.SameNameLaneIsolation,
                nameof(InMemoryProviderConformanceTests.should_isolate_same_logical_name_between_bus_and_queue)
            ),
            _Bind(
                TransportConformanceScenario.RequestReplyRoundTrip,
                nameof(InMemoryProviderConformanceTests.should_return_the_typed_response_of_a_request)
            ),
            _Bind(
                TransportConformanceScenario.RequestReplyCallerIsolation,
                nameof(InMemoryProviderConformanceTests.should_give_each_caller_only_its_own_replies)
            ),
            _Bind(
                TransportConformanceScenario.RequestReplyCallerIsolation,
                nameof(InMemoryProviderConformanceTests.should_never_deliver_a_reply_to_a_restarted_caller)
            ),
            _Bind(
                TransportConformanceScenario.RequestReplyForeignAddressRefusal,
                nameof(InMemoryProviderConformanceTests.should_never_write_a_reply_to_a_foreign_reply_address)
            ),
            _Bind(
                TransportConformanceScenario.RequestReplyCallerCleanup,
                nameof(InMemoryProviderConformanceTests.should_leave_no_reply_objects_after_the_caller_stops)
            ),
            new(
                TransportConformanceScenario.ConsumerPauseRecovery,
                typeof(InMemoryBrokerFaultTests),
                nameof(InMemoryBrokerFaultTests.should_resume_delivery_once_after_consumer_pause)
            ),
            _BindConsumer(
                TransportConformanceScenario.EmptyBodyDispatch,
                nameof(InMemoryConsumerConformanceTests.should_dispatch_empty_message_body)
            ),
            _BindConsumer(
                TransportConformanceScenario.CommitSettlement,
                nameof(InMemoryConsumerConformanceTests.should_commit_real_delivery_and_prevent_redelivery)
            ),
            _BindConsumer(
                TransportConformanceScenario.RejectRedelivery,
                nameof(InMemoryConsumerConformanceTests.should_reject_real_delivery_and_observe_redelivery)
            ),
            _BindConsumer(
                TransportConformanceScenario.BoundedGracefulShutdown,
                nameof(InMemoryConsumerConformanceTests.should_bound_shutdown_while_handler_is_active)
            ),
            _BindConsumer(
                TransportConformanceScenario.StaleSettlement,
                nameof(
                    InMemoryConsumerConformanceTests.should_not_settle_another_delivery_when_a_settled_value_is_used_again
                )
            ),
            _BindConsumer(
                TransportConformanceScenario.HandlerFailureRedelivery,
                nameof(
                    InMemoryConsumerConformanceTests.should_keep_the_delivery_and_the_listener_when_the_callback_throws
                )
            ),
            _BindConsumer(
                TransportConformanceScenario.StandardHeaderRoundTrip,
                nameof(InMemoryConsumerConformanceTests.should_round_trip_every_standard_header_unchanged)
            ),
            _BindConsumer(
                TransportConformanceScenario.HandlerConcurrencyCap,
                nameof(
                    InMemoryConsumerConformanceTests.should_never_hand_over_more_deliveries_at_once_than_the_requested_concurrency
                )
            ),
        ];

        // Every bound method is itself an xUnit test in this assembly, so it already runs on its own;
        // this test only proves the manifest and the bindings still line up.
        TransportConformanceTestBindings.GetValidationErrors(profile, bindings).Should().BeEmpty();
    }

    private static TransportConformanceTestBinding _BindConsumer(
        TransportConformanceScenario scenario,
        string method
    ) => new(scenario, typeof(InMemoryConsumerConformanceTests), method);

    private static TransportConformanceTestBinding _Bind(TransportConformanceScenario scenario, string method) =>
        new(scenario, typeof(InMemoryProviderConformanceTests), method);
}
