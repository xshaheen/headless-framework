// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Messaging.ServiceBus.Administration;

namespace Tests;

[Collection("AzureServiceBus")]
public sealed class AzureServiceBusRawPayloadTests(AzureServiceBusFixture fixture) : AzureServiceBusRawPayloadTestsBase
{
    protected override string ConnectionString => fixture.ConnectionString;

    protected override async Task<string> CreateQueueAsync(CancellationToken cancellationToken)
    {
        var queueName = $"hfraw-{Guid.NewGuid():N}";
        await fixture.CreateQueueAsync(queueName, cancellationToken);
        return queueName;
    }

    protected override ServiceBusAdministrationClient CreateAdministrationClient() => new(fixture.ConnectionString);
}
