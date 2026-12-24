// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Tests.Simulation;

namespace Tests.Contracts;

/// <summary>
/// The broker-observed delivery and settlement suite, and the shared lane, ownership, and routing assertions, run
/// unchanged against the simulated broker, so the fast tier holds the simulator to what real broker leaves prove.
/// </summary>
public sealed class SimulatorConsumerConformanceTests : TransportConsumerConformanceTestsBase
{
    private readonly SimulatorConformance _simulator = new();
    private int _deadLettersTaken;

    protected override string ProviderName => SimulatedBroker.ProviderName;

    protected override void ConfigureTransport(MessagingSetupBuilder setup) =>
        setup.UseSimulatedBroker(_simulator.Broker);

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        CancellationToken cancellationToken
    ) => _simulator.CreateQueueSessionAsync(cancellationToken);

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        TransportConformanceSessionOptions options,
        CancellationToken cancellationToken
    )
    {
        // The simulator has no header builder, size limit, time-to-live, or key ordering; its manifest cells for those
        // are not applicable, and a dead-letter is a recorded broker event, so only the concurrency is configurable.
        return options with { Concurrency = 1, DeadLettering = false } == new TransportConformanceSessionOptions()
            ? _simulator.CreateQueueSessionAsync(cancellationToken, options.Concurrency)
            : throw new NotSupportedException($"The simulator does not configure {options}.");
    }

    protected override bool HasDeadLetterDestination => true;

    /// <summary>The simulator keeps no dead-letter queue; each dead-letter it records stands for the copy one would hold.</summary>
    protected override ValueTask<IReadOnlyList<string>> TakeDeadLetteredMessageIdsAsync(
        TransportConsumerConformanceSession session,
        CancellationToken cancellationToken
    )
    {
        var subscription = ((SimulatedConsumerClient)session.Consumer).Subscription;
        var deadLettered = _simulator
            .Broker.Events.Where(brokerEvent =>
                brokerEvent.Kind is BrokerEventKind.DeadLettered
                && string.Equals(brokerEvent.Subscription, subscription, StringComparison.Ordinal)
            )
            .Select(brokerEvent => brokerEvent.MessageId!)
            .ToList();
        var taken = deadLettered.Skip(_deadLettersTaken).ToList();
        _deadLettersTaken = deadLettered.Count;

        return ValueTask.FromResult<IReadOnlyList<string>>(taken);
    }

    [Fact]
    public Task should_reject_a_route_requiring_routing_affinity_at_startup_before_any_side_effect() =>
        TransportStartupRejectionConformance.AssertRoutingAffinityRejectedAsync(
            setup => setup.UseSimulatedBroker(_simulator.Broker),
            AbortToken
        );

    [Fact]
    public Task should_prove_routing_affinity_mapping_or_header() =>
        TransportRoutingAffinityConformance.AssertAsync(_simulator.Driver, AbortToken);

    [Fact]
    public Task should_run_one_key_at_a_time_on_a_sequential_consumer() =>
        TransportKeySequencingConformance.AssertAsync(_simulator.Driver, AbortToken);

    [Fact]
    public Task should_close_a_batch_on_its_maximum_size_or_its_maximum_wait() =>
        TransportBatchConsumeConformance.AssertOnFakeClockAsync(_simulator.Driver, AbortToken);

    [Fact]
    public Task should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete() =>
        TransportProviderConformance.AssertBusConsumerIdentitiesAsync(_simulator.Driver, AbortToken);

    [Fact]
    public Task should_deliver_every_bus_message_to_every_every_instance_replica() =>
        TransportProviderConformance.AssertBusEveryInstanceAsync(_simulator.Driver, AbortToken);

    [Fact]
    public Task should_deliver_one_owned_queue_copy_across_replicas() =>
        TransportProviderConformance.AssertQueueOwnershipAsync(_simulator.Driver, AbortToken);

    [Fact]
    public Task should_isolate_same_logical_name_between_bus_and_queue() =>
        TransportProviderConformance.AssertSameNameLaneIsolationAsync(_simulator.Driver, AbortToken);

    protected override async ValueTask DisposeAsyncCore()
    {
        await _simulator.DisposeAsync();
        await base.DisposeAsyncCore();
    }
}
