// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Tests;

/// <summary>
/// The shared broker-observed delivery and settlement suite against the in-process broker, each session on a queue of
/// its own.
/// </summary>
public sealed class InMemoryConsumerConformanceTests : TransportConsumerConformanceTestsBase
{
    private readonly InMemoryProviderConformanceTests.InMemoryProviderConformanceDriver _driver =
        InMemoryProviderConformanceTests.CreateDriver();

    protected override string ProviderName => _driver.ProviderName;

    protected override void ConfigureTransport(MessagingSetupBuilder setup) => setup.UseInMemory();

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        CancellationToken cancellationToken
    ) => CreateSessionAsync(new TransportConformanceSessionOptions(), cancellationToken);

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        TransportConformanceSessionOptions options,
        CancellationToken cancellationToken
    )
    {
        // InMemory has no header builder, delivery budget, dead-letter destination, time-to-live, or key ordering, so
        // its cells for those are not applicable and only the concurrency is configurable.
        if (options with { Concurrency = 1 } != new TransportConformanceSessionOptions())
        {
            throw new NotSupportedException($"The in-memory transport does not configure {options}.");
        }

        var destination = $"conformance-{Guid.NewGuid():N}";

        return _driver.CreateSessionAsync(
            new TransportConformanceEndpoint(MessageLane.Queue, destination, destination, "replica-1"),
            options.Concurrency,
            cancellationToken
        );
    }
}
