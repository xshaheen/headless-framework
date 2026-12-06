// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Tests;

[Collection("AzureServiceBus")]
public sealed class AzureServiceBusConsumerClientHarnessTests(AzureServiceBusFixture fixture)
    : TransportConsumerConformanceTestsBase
{
    protected override string ProviderName => "Azure Service Bus";

    protected override void ConfigureTransport(MessagingSetupBuilder setup)
    {
        setup.UseAzureServiceBus(fixture.ConnectionString);
    }

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        CancellationToken cancellationToken
    )
    {
        return fixture.CreateQueueSessionAsync(cancellationToken);
    }

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        TransportConformanceSessionOptions options,
        CancellationToken cancellationToken
    )
    {
        return fixture.CreateQueueSessionAsync(options, cancellationToken);
    }

    // Service Bus moves a message that spends its max delivery count to the queue's dead-letter subqueue.
    protected override bool HasDeadLetterDestination => true;

    protected override ValueTask<IReadOnlyList<string>> TakeDeadLetteredMessageIdsAsync(
        TransportConsumerConformanceSession session,
        CancellationToken cancellationToken
    )
    {
        return fixture.TakeDeadLetteredMessageIdsAsync(session, cancellationToken);
    }

    protected override string DescribeDeadLetterEvidence(TransportConsumerConformanceSession session)
    {
        return AzureServiceBusDeliveryJournal.Describe(session.Destination);
    }

    [Fact]
    public Task should_deliver_one_bus_copy_per_consumer_identity_while_replicas_compete()
    {
        return TransportProviderConformance.AssertBusConsumerIdentitiesAsync(
            new AzureServiceBusProviderConformanceDriver(fixture),
            AbortToken
        );
    }

    [Fact]
    public Task should_deliver_one_owned_queue_copy_across_replicas()
    {
        return TransportProviderConformance.AssertQueueOwnershipAsync(
            new AzureServiceBusProviderConformanceDriver(fixture),
            AbortToken
        );
    }

    [Fact]
    public Task should_isolate_same_logical_name_between_bus_and_queue()
    {
        return TransportProviderConformance.AssertSameNameLaneIsolationAsync(
            new AzureServiceBusProviderConformanceDriver(fixture),
            AbortToken
        );
    }

    [Fact]
    public async Task should_dead_letter_missing_required_headers_across_consumer_restart()
    {
        await using var session = await fixture.CreateQueueSessionAsync(AbortToken);
        await AzureServiceBusMalformedEnvelopeConformance.AssertDeadLetteredOnceAcrossRestartAsync(
            session,
            fixture.ConnectionString,
            AbortToken
        );
    }
}
