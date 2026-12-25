// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using StackExchange.Redis;
using Tests.Toxiproxy;

namespace Tests;

[Collection("RedisFault")]
public sealed class RedisNetworkFaultTests(RedisMessagingFixture fixture) : NetworkFaultTestsBase
{
    protected override string ProviderName => "Redis";

    protected override async ValueTask<NetworkFaultSession> CreateNetworkFaultSessionAsync(
        CancellationToken cancellationToken
    )
    {
        var toxiproxy = new ToxiproxyServer();

        try
        {
            await toxiproxy.StartAsync(cancellationToken);
            var proxy = await toxiproxy.CreateProxyAsync(
                "redis",
                fixture.Container.GetMappedPublicPort(6379),
                cancellationToken
            );
            var destination = $"conformance-{Guid.NewGuid():N}";
            var session = await fixture.CreateSessionAsync(
                MessageLane.Queue,
                destination,
                destination,
                cancellationToken,
                configure: options =>
                    options.Configuration = ConfigurationOptions.Parse($"{proxy.Host}:{proxy.Port},abortConnect=false")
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
                "redis",
                fixture.Container.GetMappedPublicPort(6379),
                cancellationToken
            );
            var claimAfter = TimeSpan.FromSeconds(3);

            return new HostRoutes(
                proxy,
                $"conformance.unacknowledged.{Guid.NewGuid():N}",
                setup => _Configure(setup, $"{proxy.Host}:{proxy.Port},abortConnect=false"),
                setup => _Configure(setup, fixture.ConnectionString),
                toxiproxy.DisposeAsync
            )
            {
                RedeliveryDelay = claimAfter,
            };

            void _Configure(MessagingSetupBuilder setup, string configuration) =>
                setup.UseRedis(options =>
                {
                    options.Configuration = ConfigurationOptions.Parse(configuration);
                    options.PendingClaimMinIdleTime = claimAfter;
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
        var destination = $"conformance-{Guid.NewGuid():N}";
        return fixture.CreateSessionAsync(MessageLane.Queue, destination, destination, cancellationToken);
    }
}
