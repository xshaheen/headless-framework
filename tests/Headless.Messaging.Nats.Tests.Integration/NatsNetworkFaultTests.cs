// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Tests.Toxiproxy;

namespace Tests;

[Collection("NatsFault")]
public sealed class NatsNetworkFaultTests(NatsFixture fixture) : NetworkFaultTestsBase
{
    protected override string ProviderName => "NATS";

    protected override async ValueTask<NetworkFaultSession> CreateNetworkFaultSessionAsync(
        CancellationToken cancellationToken
    )
    {
#pragma warning disable CA2000 // Ownership moves to the returned session, or the catch disposes it.
        var toxiproxy = new ToxiproxyServer();
#pragma warning restore CA2000

        try
        {
            await toxiproxy.StartAsync(cancellationToken);
            var proxy = await toxiproxy.CreateProxyAsync(
                "nats",
                fixture.Container.GetMappedPublicPort(4222),
                cancellationToken
            );
            var session = await NatsFixture.CreateDurableConformanceSessionAsync(
                $"nats://{proxy.Host}:{proxy.Port}",
                cancellationToken
            );

            return new NetworkFaultSession(session, proxy, toxiproxy.DisposeAsync);
        }
        catch
        {
            await toxiproxy.DisposeAsync();
            throw;
        }
    }

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        CancellationToken cancellationToken
    )
    {
        return fixture.CreateConformanceSessionAsync(cancellationToken);
    }
}
