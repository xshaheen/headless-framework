// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Tests.RequestReply;

namespace Tests.Capabilities;

/// <summary>The shared test that fails when a provider declares a capability it does not have.</summary>
/// <param name="Owner">The type that declares the flag.</param>
/// <param name="Flag">The flag's property name.</param>
/// <param name="Suite">The shared suite that holds the test.</param>
/// <param name="Test">
/// The test method, or the shared assertion a provider's evidence test calls when the scenario needs the provider's
/// driver.
/// </param>
[PublicAPI]
public sealed record CapabilityProof(Type Owner, string Flag, Type Suite, string Test);

/// <summary>
/// Names, for every capability flag a provider can declare, the test that fails when the provider breaks it. A flag
/// with no such test only lets a provider claim what nobody checks, so the catalogue policy test rejects it.
/// </summary>
[PublicAPI]
public static class CapabilityProofs
{
    public static IReadOnlyList<CapabilityProof> All { get; } =
    [
        _Transport(
            nameof(TransportCapabilities.SupportsBusTransport),
            typeof(TransportBusConformance),
            nameof(TransportBusConformance.AssertFanOutAsync)
        ),
        _Transport(
            nameof(TransportCapabilities.SupportsQueueTransport),
            typeof(TransportConsumerConformanceTestsBase),
            nameof(TransportConsumerConformanceTestsBase.should_round_trip_queue_message_body_and_headers)
        ),
        _Transport(
            nameof(TransportCapabilities.SupportsHeaders),
            typeof(TransportConsumerConformanceTestsBase),
            nameof(TransportConsumerConformanceTestsBase.should_round_trip_queue_message_body_and_headers)
        ),
        _Consumer(
            nameof(ConsumerClientCapabilities.SupportsFetchTopics),
            typeof(ConsumerClientTestsBase),
            nameof(ConsumerClientTestsBase.should_fetch_topics)
        ),
        _Consumer(
            nameof(ConsumerClientCapabilities.SupportsConcurrentProcessing),
            typeof(TransportConsumerConformanceTestsBase),
            nameof(
                TransportConsumerConformanceTestsBase.should_never_hand_over_more_deliveries_at_once_than_the_requested_concurrency
            )
        ),
        _Consumer(
            nameof(ConsumerClientCapabilities.SupportsReject),
            typeof(TransportConsumerConformanceTestsBase),
            nameof(TransportConsumerConformanceTestsBase.should_reject_real_delivery_and_observe_redelivery)
        ),
        _Consumer(
            nameof(ConsumerClientCapabilities.SupportsGracefulShutdown),
            typeof(TransportConsumerConformanceTestsBase),
            nameof(TransportConsumerConformanceTestsBase.should_bound_shutdown_while_handler_is_active)
        ),
        _Storage(
            nameof(DataStorageCapabilities.SupportsExpiration),
            nameof(DataStorageTestsBase.should_delete_expired_messages)
        ),
        _Storage(
            nameof(DataStorageCapabilities.SupportsConcurrentOperations),
            nameof(DataStorageTestsBase.should_handle_concurrent_storage_operations)
        ),
        _Storage(
            nameof(DataStorageCapabilities.SupportsDelayedScheduling),
            nameof(DataStorageTestsBase.should_schedule_messages_of_delayed)
        ),
        _Storage(
            nameof(DataStorageCapabilities.SupportsMonitoringApi),
            nameof(DataStorageTestsBase.should_count_only_pending_rows_when_reading_the_backlog)
        ),
        _Driver(
            nameof(TransportProviderConformanceDriver.SupportsRoutingAffinity),
            typeof(TransportRoutingAffinityConformance),
            nameof(TransportRoutingAffinityConformance.AssertAsync)
        ),
        _Driver(
            nameof(TransportProviderConformanceDriver.DeliversInPublishOrder),
            typeof(TransportKeySequencingConformance),
            nameof(TransportKeySequencingConformance.AssertAsync)
        ),
        _Driver(
            nameof(TransportProviderConformanceDriver.SupportsEveryInstance),
            typeof(TransportBusConformance),
            nameof(TransportBusConformance.AssertEveryInstanceFanOutAsync)
        ),
        _Driver(
            nameof(TransportProviderConformanceDriver.SupportsRequestReply),
            typeof(TransportRequestReplyConformanceTestsBase),
            nameof(TransportRequestReplyConformanceTestsBase.should_return_the_typed_response_of_a_request)
        ),
    ];

    private static CapabilityProof _Transport(string flag, Type suite, string test) =>
        new(typeof(TransportCapabilities), flag, suite, test);

    private static CapabilityProof _Consumer(string flag, Type suite, string test) =>
        new(typeof(ConsumerClientCapabilities), flag, suite, test);

    private static CapabilityProof _Storage(string flag, string test) =>
        new(typeof(DataStorageCapabilities), flag, typeof(DataStorageTestsBase), test);

    private static CapabilityProof _Driver(string flag, Type suite, string test) =>
        new(typeof(TransportProviderConformanceDriver), flag, suite, test);
}
