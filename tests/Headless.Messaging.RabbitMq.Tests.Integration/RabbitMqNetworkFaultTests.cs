// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Tests.Toxiproxy;

namespace Tests;

[Collection<RabbitMqConformanceCollection>]
public sealed class RabbitMqNetworkFaultTests(RabbitMqFixture fixture) : NetworkFaultTestsBase
{
    protected override string ProviderName => "RabbitMQ";

    protected override async ValueTask<NetworkFaultSession> CreateNetworkFaultSessionAsync(
        CancellationToken cancellationToken
    )
    {
        var toxiproxy = new ToxiproxyServer();

        try
        {
            await toxiproxy.StartAsync(cancellationToken);
            var proxy = await toxiproxy.CreateProxyAsync("rabbitmq", fixture.Port, cancellationToken);
            var session = await RabbitMqFixture.CreateConformanceSessionAsync(
                proxy.Host,
                proxy.Port,
                cancellationToken,
                fixture.VirtualHost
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
            var proxy = await toxiproxy.CreateProxyAsync("rabbitmq", fixture.Port, cancellationToken);
            var exchangeName = $"conformance-{Guid.NewGuid():N}";

            return new HostRoutes(
                proxy,
                $"conformance.unacknowledged.{Guid.NewGuid():N}",
                setup => _Configure(setup, proxy.Host, proxy.Port),
                setup => _Configure(setup, fixture.HostName, fixture.Port),
                toxiproxy.DisposeAsync
            )
            {
                // RabbitMQ requeues an unacknowledged delivery as soon as its connection closes.
                RedeliveryDelay = TimeSpan.Zero,
            };

            void _Configure(MessagingSetupBuilder setup, string host, int port) =>
                setup.UseRabbitMq(options =>
                {
                    options.HostName = host;
                    options.Port = port;
                    options.VirtualHost = fixture.VirtualHost;
                    options.UserName = fixture.UserName;
                    options.Password = fixture.Password;
                    options.ExchangeName = exchangeName;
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
