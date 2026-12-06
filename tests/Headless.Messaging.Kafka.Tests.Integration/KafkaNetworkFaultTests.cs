// Copyright (c) Mahmoud Shaheen. All rights reserved.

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
#pragma warning disable CA2000 // Ownership moves to the returned session, or the catch disposes it.
        var toxiproxy = new ToxiproxyServer();
#pragma warning restore CA2000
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

            return new NetworkFaultSession(
                session,
                broker.Proxy,
                async () =>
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
            );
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
}
