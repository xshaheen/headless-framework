// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Messaging.ServiceBus.Administration;
using Headless.Messaging.AzureServiceBus;

namespace Tests;

/// <summary>
/// The raw-payload scenario on the emulator. Each test reads a queue <c>Emulator/Config.json</c> declares and no other
/// session of the run has used, because the emulator's entities are fixed at startup.
/// </summary>
[Collection("AzureServiceBusEmulator")]
public sealed class AzureServiceBusEmulatorRawPayloadTests(AzureServiceBusEmulatorFixture fixture)
    : AzureServiceBusRawPayloadTestsBase
{
    protected override string ConnectionString => fixture.ConnectionString;

    protected override Task<string> CreateQueueAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(fixture.TakeQueue());
    }

    protected override ServiceBusAdministrationClient CreateAdministrationClient() =>
        new(fixture.AdministrationConnectionString);

    // The host checks its topology at startup through the management port, and the only topic is the declared one.
    protected override void ConfigureTransport(AzureServiceBusMessagingOptions options)
    {
        options.AdministrationConnectionString = fixture.AdministrationConnectionString;
        options.TopicPath = AzureServiceBusEmulatorFixture.TopicName;
    }
}
