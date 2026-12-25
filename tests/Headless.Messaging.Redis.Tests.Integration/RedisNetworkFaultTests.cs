// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Redis;
using Headless.Testing;
using StackExchange.Redis;
using Tests.Toxiproxy;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests;

[Collection("RedisFault")]
public sealed class RedisNetworkFaultTests(RedisMessagingFixture fixture) : NetworkFaultTestsBase
{
    protected override string ProviderName => "Redis";

    /// <summary>
    /// Redis appends the entry, but the reply never reaches the client. The send ends when its token is cancelled,
    /// which the core does at the publish timeout, and not only when the Redis client stops waiting for the reply.
    /// </summary>
    [Fact]
    public async Task should_end_a_send_at_its_token_when_the_reply_is_lost()
    {
        // given: a client that waits longer for a reply than this test, on a stream it has already published to, so the
        // next send is the append alone
        await using var toxiproxy = new ToxiproxyServer();
        await toxiproxy.StartAsync(AbortToken);
        var proxy = await toxiproxy.CreateProxyAsync("redis", fixture.Container.GetMappedPublicPort(6379), AbortToken);
        var destination = $"lost-reply-{Guid.NewGuid():N}";
        await using var session = await fixture.CreateSessionAsync(
            MessageLane.Queue,
            destination,
            destination,
            AbortToken,
            configure: options =>
                options.Configuration = ConfigurationOptions.Parse(
                    $"{proxy.Host}:{proxy.Port},abortConnect=false,asyncTimeout=30000"
                )
        );
        (await session.PublishAsync(_Message(destination), AbortToken)).Succeeded.Should().BeTrue();

        // A timeout of 0 drops the replies and leaves the connection open.
        await proxy.AddToxicAsync(
            "lost-reply",
            "timeout",
            new Dictionary<string, object>(StringComparer.Ordinal) { ["timeout"] = 0 },
            AbortToken
        );

        try
        {
            using var publishTimeout = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
            var database = (await fixture.GetAdminConnectionAsync()).GetDatabase();
            var stream = RedisPhysicalAddress.QueueStream("", destination);

            // when: the token is cancelled once the entry is on the server
            var act = async () =>
            {
                var send = session.PublishAsync(_Message(destination), publishTimeout.Token);
                await Eventually.UntilAsync(
                    async _ => await database.StreamLengthAsync(stream) == 2,
                    cancellationToken: AbortToken
                );
                await publishTimeout.CancelAsync();
                await send;
            };

            // then
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            // Closes the connection that lost a reply, so the session's cleanup does not wait on it.
            await proxy.DisableAsync(CancellationToken.None);
            await proxy.ResetServerAsync(CancellationToken.None);
        }
    }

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

    private static TransportMessage _Message(string destination) =>
        new(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [MessagingHeaders.MessageId] = Guid.NewGuid().ToString("N"),
                [MessagingHeaders.MessageName] = destination,
                [MessagingHeaders.Intent] = nameof(MessageLane.Queue),
            },
            "{}"u8.ToArray()
        );
}
