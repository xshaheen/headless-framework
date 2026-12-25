// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Messaging;
using Headless.Messaging.AzureServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Tests.Toxiproxy;

namespace Tests;

/// <summary>
/// Cuts the network between the provider and the emulator's AMQP endpoint through a Toxiproxy route while the emulator
/// keeps running. The connection string names the route, and with <c>UseDevelopmentEmulator=true</c> the client still
/// dials the host and port the endpoint names, which
/// <see cref="should_stop_consuming_while_the_proxy_is_cut_and_resume_once_after"/> proves.
/// </summary>
[Collection("AzureServiceBusEmulator")]
public sealed class AzureServiceBusEmulatorNetworkFaultTests(AzureServiceBusEmulatorFixture fixture)
    : NetworkFaultTestsBase
{
    protected override string ProviderName => AzureServiceBusEmulatorFixture.ProviderName;

    protected override async ValueTask<NetworkFaultSession> CreateNetworkFaultSessionAsync(
        CancellationToken cancellationToken
    )
    {
        // Read before the proxy starts, so a run without the license opt-in skips before any container starts.
        var amqpHostPort = fixture.AmqpHostPort;

        var toxiproxy = new ToxiproxyServer();

        try
        {
            await toxiproxy.StartAsync(cancellationToken);
            var proxy = await toxiproxy.CreateProxyAsync("servicebus-emulator", amqpHostPort, cancellationToken);
            var session = await fixture.CreateQueueSessionAsync(
                $"{proxy.Host}:{proxy.Port.ToString(CultureInfo.InvariantCulture)}",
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
        // Read before the proxy starts, so a run without the license opt-in skips before any container starts.
        var amqpHostPort = fixture.AmqpHostPort;
        var connectionString = fixture.ConnectionString;
        var administrationConnectionString = fixture.AdministrationConnectionString;

        var toxiproxy = new ToxiproxyServer();

        try
        {
            await toxiproxy.StartAsync(cancellationToken);
            var proxy = await toxiproxy.CreateProxyAsync("servicebus-emulator", amqpHostPort, cancellationToken);
            var proxied = $"{proxy.Host}:{proxy.Port.ToString(CultureInfo.InvariantCulture)}";

            return new HostRoutes(
                proxy,
                fixture.TakeQueue(),
                setup => _Configure(setup, AzureServiceBusEmulatorContainer.ConnectionStringFor(proxied)),
                setup => _Configure(setup, connectionString),
                toxiproxy.DisposeAsync
            )
            {
                // The lock duration Config.json gives every plain queue.
                RedeliveryDelay = TimeSpan.FromSeconds(5),
            };

            // Only AMQP goes over the route. The administration endpoint serves the topology check at startup alone.
            void _Configure(MessagingSetupBuilder setup, string amqpConnectionString) =>
                setup.UseAzureServiceBus(options =>
                {
                    options.ConnectionString = amqpConnectionString;
                    options.AdministrationConnectionString = administrationConnectionString;
                    options.TopicPath = AzureServiceBusEmulatorFixture.TopicName;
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
        return fixture.CreateQueueSessionAsync(cancellationToken);
    }

    // Proves the client reaches the emulator only through the route, so the two scenarios below cut the path it uses.
    [Fact]
    public async Task should_stop_consuming_while_the_proxy_is_cut_and_resume_once_after()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
            setup.UseAzureServiceBus(options => options.ConnectionString = fixture.ConnectionString)
        );
        await using var serviceProvider = services.BuildServiceProvider();
        var directProducer = serviceProvider.GetRequiredService<IQueueTransport>();

        await AssertTrafficStopsWhileTheLinkIsCutAsync(directProducer.SendAsync);
    }
}
