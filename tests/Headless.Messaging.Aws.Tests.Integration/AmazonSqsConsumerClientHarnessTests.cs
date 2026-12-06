// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.Runtime;
using Headless.Messaging.Aws;
using Headless.Messaging.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tests.Capabilities;

namespace Tests;

[Collection<LocalStackTestFixture>]
public sealed class AmazonSqsConsumerClientHarnessTests(LocalStackTestFixture fixture) : ConsumerClientTestsBase
{
    protected override ConsumerClientCapabilities Capabilities =>
        new()
        {
            SupportsFetchTopics = true,
            SupportsConcurrentProcessing = true,
            SupportsReject = true,
            SupportsGracefulShutdown = true,
        };

    protected override Task<IConsumerClient> GetConsumerClientAsync()
    {
        return Task.FromResult<IConsumerClient>(
            new AmazonSqsConsumerClient(
                $"consumer-tests-{Guid.NewGuid():N}",
                1,
                Options.Create(
                    new AmazonSqsMessagingOptions
                    {
                        Region = Amazon.RegionEndpoint.USEast1,
                        SnsServiceUrl = fixture.ConnectionString,
                        SqsServiceUrl = fixture.ConnectionString,
                        Credentials = new BasicAWSCredentials("test", "test"),
                    }
                ),
                NullLogger<AmazonSqsConsumerClient>.Instance,
                // Each test owns its topology, so the client creates it in place of 'resources provision'.
                provisionsTopology: true
            )
        );
    }

    protected override async ValueTask<IReadOnlyList<string>> ResolveSubscriptionTopicsAsync(
        IConsumerClient consumer,
        IReadOnlyList<string> messageNames
    )
    {
        var resolved = await consumer.FetchMessageNamesAsync(messageNames);
        return resolved.ToList();
    }
}
