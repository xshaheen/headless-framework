// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Messaging.ServiceBus.Administration;

namespace Tests;

[Collection("AzureServiceBusEmulator")]
public sealed class AzureServiceBusEmulatorBrokerFaultTests(AzureServiceBusEmulatorFixture fixture)
    : BrokerFaultTestsBase
{
    protected override string ProviderName => AzureServiceBusEmulatorFixture.ProviderName;

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        CancellationToken cancellationToken
    )
    {
        return fixture.CreateDeletableQueueSessionAsync(cancellationToken);
    }

    /// <summary>
    /// Deletes the session's queue. The processor's next receive fails with <c>MessagingEntityNotFound</c>, which ends
    /// listening naming <c>resources provision</c>; the replacement session creates the queue again.
    /// </summary>
    protected override async Task FaultReadsAsync(
        TransportConsumerConformanceSession session,
        CancellationToken cancellationToken
    )
    {
        var administration = new ServiceBusAdministrationClient(fixture.AdministrationConnectionString);
        await administration.DeleteQueueAsync(session.Destination, cancellationToken);
    }

    // The restart drops every message and recreates the Config.json entities, so delivery resumes on the same queue
    // without the provider provisioning anything.
    protected override ValueTask<InterruptibleTransportSession> CreateInterruptibleSessionAsync(
        CancellationToken cancellationToken
    )
    {
        return fixture.CreateInterruptibleSessionAsync(cancellationToken);
    }
}
