// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using NATS.Client.JetStream.Models;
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
        var toxiproxy = new ToxiproxyServer();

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

    protected override async ValueTask<HostRoutes> CreateHostRoutesAsync(CancellationToken cancellationToken)
    {
        var toxiproxy = new ToxiproxyServer();

        try
        {
            await toxiproxy.StartAsync(cancellationToken);
            var proxy = await toxiproxy.CreateProxyAsync(
                "nats",
                fixture.Container.GetMappedPublicPort(4222),
                cancellationToken
            );
            var ackWait = TimeSpan.FromSeconds(5);

            return new HostRoutes(
                proxy,
                $"conformance.unacknowledged.{Guid.NewGuid():N}",
                setup => _Configure(setup, $"nats://{proxy.Host}:{proxy.Port}"),
                setup => _Configure(setup, fixture.ConnectionString),
                toxiproxy.DisposeAsync
            )
            {
                RedeliveryDelay = ackWait,
            };

            void _Configure(MessagingSetupBuilder setup, string servers) =>
                setup.UseNats(options =>
                {
                    options.Servers = servers;
                    options.StreamOptions = static config => config.Storage = StreamConfigStorage.Memory;
                    options.ConsumerOptions = config => config.AckWait = ackWait;
                });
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
