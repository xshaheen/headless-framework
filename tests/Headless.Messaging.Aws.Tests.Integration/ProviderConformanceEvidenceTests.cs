// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Tests.Capabilities;
using Tests.Guarantees;
using Tests.RequestReply;
using static Tests.Capabilities.TransportConformanceScenario;
using static Tests.Capabilities.TransportConformanceTestBindings;
using Consumer = Tests.AmazonSqsConsumerClientConformanceTests;
using NetworkFaults = Tests.AmazonSqsNetworkFaultTests;
using RawPayload = Tests.AmazonSqsRawPayloadTests;

namespace Tests;

[Collection<LocalStackTestFixture>]
public sealed class ProviderConformanceEvidenceTests(LocalStackTestFixture fixture) : TestBase
{
    [Fact]
    public void should_run_every_guarantee_this_provider_inherits() =>
        GuaranteeBindings.GetLeafErrors(typeof(ProviderConformanceEvidenceTests).Assembly).Should().BeEmpty();

    [Fact]
    public Task should_prove_routing_affinity_mapping_or_header() =>
        TransportRoutingAffinityConformance.AssertAsync(new AwsProviderConformanceDriver(fixture), AbortToken);

    [Fact]
    public Task should_run_one_key_at_a_time_on_a_sequential_consumer() =>
        TransportKeySequencingConformance.AssertAsync(new AwsProviderConformanceDriver(fixture), AbortToken);

    [Fact]
    public Task should_close_a_batch_on_its_maximum_size_or_its_maximum_wait() =>
        TransportBatchConsumeConformance.AssertAsync(new AwsProviderConformanceDriver(fixture), AbortToken);

    [Fact]
    public Task should_reject_requests_and_responders_at_startup_on_a_transport_without_request_reply() =>
        TransportRequestReplyConformance.AssertRejectedAtStartupAsync(
            new AwsProviderConformanceDriver(fixture),
            AbortToken
        );

    [Fact]
    public Task should_reject_an_every_instance_consumer_at_startup_before_any_side_effect() =>
        TransportStartupRejectionConformance.AssertEveryInstanceRejectedAsync(
            new AwsProviderConformanceDriver(fixture).ConfigureRequestReplyTransport,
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
                    nameof(should_reject_an_every_instance_consumer_at_startup_before_any_side_effect)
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
                (BusRoundTrip, nameof(Consumer.should_fan_out_bus_message_to_distinct_real_subscriptions)),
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
            .. ForNetworkFaults<NetworkFaults>(
                (
                    ConnectionDropRecovery,
                    nameof(NetworkFaults.should_stop_consuming_while_the_proxy_is_cut_and_resume_once_after)
                )
            ),
            .. ForBrokerFaults<AmazonSqsBrokerFaultTests>(
                ConsumerPauseRecovery,
                BrokerInterruptionRecovery,
                ReadFaultEndsListening
            ),
            .. For<RawPayload>(
                (
                    RawPayloadConsumption,
                    nameof(
                        RawPayload.should_consume_a_headerless_queue_message_once_across_a_redelivery_and_poison_a_malformed_body
                    )
                )
            ),
            .. For<MalformedMessageTests>(
                (
                    MalformedEnvelopeTerminalSettlement,
                    nameof(MalformedMessageTests.should_reject_message_with_invalid_json)
                )
            ),
        ];

        GetValidationErrors(TransportConformanceManifest.Providers["AWS/LocalStack"], bindings).Should().BeEmpty();
    }
}
