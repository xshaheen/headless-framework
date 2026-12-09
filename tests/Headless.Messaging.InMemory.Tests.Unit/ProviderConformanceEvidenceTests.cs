// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Tests.Capabilities;
using Tests.Guarantees;
using static Tests.Capabilities.TransportConformanceScenario;
using BrokerFaults = Tests.InMemoryBrokerFaultTests;
using Bus = Tests.InMemoryBusTransportTests;
using Client = Tests.InMemoryConsumerClientTests;
using Consumer = Tests.InMemoryConsumerConformanceTests;
using Provider = Tests.InMemoryProviderConformanceTests;
using Queue = Tests.InMemoryQueueTransportTests;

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
            .. _For<Provider>(
                (
                    StartupRejectionBeforeSideEffects,
                    nameof(Provider.should_reject_a_route_requiring_routing_affinity_at_startup_before_any_side_effect)
                ),
                (RoutingAffinityMappingOrHeader, nameof(Provider.should_prove_routing_affinity_mapping_or_header)),
                (KeySequencing, nameof(Provider.should_run_one_key_at_a_time_on_a_sequential_consumer)),
                (BatchConsume, nameof(Provider.should_close_a_batch_on_its_maximum_size_or_its_maximum_wait)),
                (
                    BusConsumerIdentityFanOut,
                    nameof(Provider.should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete)
                ),
                (
                    BusReplicaCompetition,
                    nameof(Provider.should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete)
                ),
                (QueueOwnership, nameof(Provider.should_deliver_one_owned_queue_copy_across_replicas)),
                (SameNameLaneIsolation, nameof(Provider.should_isolate_same_logical_name_between_bus_and_queue)),
                (RequestReplyRoundTrip, nameof(Provider.should_return_the_typed_response_of_a_request)),
                (RequestReplyCallerIsolation, nameof(Provider.should_give_each_caller_only_its_own_replies)),
                (RequestReplyCallerIsolation, nameof(Provider.should_never_deliver_a_reply_to_a_restarted_caller)),
                (
                    RequestReplyForeignAddressRefusal,
                    nameof(Provider.should_never_write_a_reply_to_a_foreign_reply_address)
                ),
                (RequestReplyCallerCleanup, nameof(Provider.should_leave_no_reply_objects_after_the_caller_stops))
            ),
            .. _For<Queue>(
                (QueueRoundTrip, nameof(Queue.should_send_message_body)),
                (HeaderRoundTrip, nameof(Queue.should_support_message_headers)),
                (EmptyBodyDispatch, nameof(Queue.should_support_message_headers))
            ),
            .. _For<Bus>((BusRoundTrip, nameof(Bus.should_fan_out_message_to_every_subscribed_group))),
            .. _For<Client>(
                (CommitSettlement, nameof(Client.should_commit_and_release_semaphore)),
                (RejectRedelivery, nameof(Client.should_reject_and_release_semaphore)),
                (BoundedGracefulShutdown, nameof(Client.should_stop_listening_on_cancellation))
            ),
            .. _For<BrokerFaults>(
                (ConsumerPauseRecovery, nameof(BrokerFaults.should_resume_delivery_once_after_consumer_pause))
            ),
            .. _For<Consumer>(
                (EmptyBodyDispatch, nameof(Consumer.should_dispatch_empty_message_body)),
                (CommitSettlement, nameof(Consumer.should_commit_real_delivery_and_prevent_redelivery)),
                (RejectRedelivery, nameof(Consumer.should_reject_real_delivery_and_observe_redelivery)),
                (BoundedGracefulShutdown, nameof(Consumer.should_bound_shutdown_while_handler_is_active)),
                (
                    StaleSettlement,
                    nameof(Consumer.should_not_settle_another_delivery_when_a_settled_value_is_used_again)
                ),
                (
                    HandlerFailureRedelivery,
                    nameof(Consumer.should_keep_the_delivery_and_the_listener_when_the_callback_throws)
                ),
                (StandardHeaderRoundTrip, nameof(Consumer.should_round_trip_every_standard_header_unchanged)),
                (
                    HandlerConcurrencyCap,
                    nameof(Consumer.should_never_hand_over_more_deliveries_at_once_than_the_requested_concurrency)
                )
            ),
        ];

        // Every bound method is itself an xUnit test in this assembly, so it already runs on its own;
        // this test only proves the manifest and the bindings still line up.
        TransportConformanceTestBindings.GetValidationErrors(profile, bindings).Should().BeEmpty();
    }

    private static TransportConformanceTestBinding[] _For<TTest>(
        params (TransportConformanceScenario Scenario, string Method)[] entries
    ) => [.. entries.Select(e => new TransportConformanceTestBinding(e.Scenario, typeof(TTest), e.Method))];
}
