// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Messaging;
using Tests.Toxiproxy;

namespace Tests;

/// <summary>
/// The network-fault suite. Every scenario starts a proxy and a broker of its own and never reaches the broker of
/// <see cref="KafkaCollection"/>, so the class sits with the outage suite and runs beside that collection.
/// </summary>
[Collection("KafkaConnectivity")]
public sealed class KafkaNetworkFaultTests : NetworkFaultTestsBase
{
    private ProxiedKafkaContainer? _broker;

    protected override string ProviderName => "Kafka";

    protected override async ValueTask<NetworkFaultSession> CreateNetworkFaultSessionAsync(
        CancellationToken cancellationToken
    )
    {
        // A broker shared with other suites advertises its own mapped port, so a client would leave the proxy after
        // the bootstrap: this broker advertises the route instead.
        var toxiproxy = new ToxiproxyServer();
        ProxiedKafkaContainer? broker = null;

        try
        {
            await toxiproxy.StartAsync(cancellationToken);
            broker = await ProxiedKafkaContainer.StartAsync(toxiproxy, cancellationToken);
            var session = await KafkaFixture.CreateConformanceSessionAsync(
                broker.ProxiedBootstrap,
                cancellationToken,
                createReplacement: false
            );
            _broker = broker;

            return new NetworkFaultSession(session, broker.Proxy, () => _DisposeAsync(broker, toxiproxy));
        }
        catch
        {
            if (broker is not null)
            {
                await broker.DisposeAsync();
            }

            await toxiproxy.DisposeAsync();
            throw;
        }
    }

    protected override async ValueTask<HostRoutes> CreateHostRoutesAsync(CancellationToken cancellationToken)
    {
        var toxiproxy = new ToxiproxyServer();
        ProxiedKafkaContainer? broker = null;

        try
        {
            await toxiproxy.StartAsync(cancellationToken);
            broker = await ProxiedKafkaContainer.StartAsync(toxiproxy, cancellationToken);
            var started = broker;

            // The shortest session timeout the broker accepts by default (group.min.session.timeout.ms).
            var sessionTimeout = TimeSpan.FromSeconds(6);

            return new HostRoutes(
                started.Proxy,
                $"conformance.unacknowledged.{Guid.NewGuid():N}",
                setup => _Configure(setup, started.ProxiedBootstrap),
                setup => _Configure(setup, started.DirectBootstrap),
                () => _DisposeAsync(started, toxiproxy)
            )
            {
                RedeliveryDelay = sessionTimeout,
            };

            void _Configure(MessagingSetupBuilder setup, string servers) =>
                setup.UseKafka(options =>
                {
                    options.Servers = servers;
                    options.MainConfig["session.timeout.ms"] = sessionTimeout.TotalMilliseconds.ToString(
                        CultureInfo.InvariantCulture
                    );
                    options.MainConfig["heartbeat.interval.ms"] = "2000";
                });
        }
        catch
        {
            if (broker is not null)
            {
                await broker.DisposeAsync();
            }

            await toxiproxy.DisposeAsync();
            throw;
        }
    }

    // No scenario of this suite opens a session off the proxied route, and the class holds no broker between scenarios
    // to open one on.
    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException(
            $"{nameof(KafkaNetworkFaultTests)} opens its sessions through {nameof(CreateNetworkFaultSessionAsync)}."
        );
    }

    [Fact]
    public Task should_stop_consuming_while_the_proxy_is_cut_and_resume_once_after()
    {
        return AssertTrafficStopsWhileTheLinkIsCutAsync(
            (message, cancellationToken) =>
                (
                    _broker ?? throw new InvalidOperationException("The proxied broker has not started.")
                ).PublishDirectAsync(message, cancellationToken)
        );
    }

    private static async ValueTask _DisposeAsync(ProxiedKafkaContainer broker, ToxiproxyServer toxiproxy)
    {
        try
        {
            await broker.DisposeAsync();
        }
        finally
        {
            await toxiproxy.DisposeAsync();
        }
    }
}
