// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.RabbitMq;
using Headless.Testing;

namespace Tests;

[Collection<RabbitMqTopologyCollection>]
public sealed class RabbitMqBrokerFaultTests(RabbitMqFixture fixture) : BrokerFaultTestsBase
{
    protected override string ProviderName => "RabbitMQ";

    protected override ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        CancellationToken cancellationToken
    )
    {
        return fixture.CreateConformanceSessionAsync(cancellationToken);
    }

    /// <summary>
    /// Deletes the session's queue as an operator would. The broker cancels the consumer and leaves its channel open, so
    /// listening ends naming the cancel; the replacement session declares the queue again, as a deploy that restores it
    /// does.
    /// </summary>
    protected override Task FaultReadsAsync(
        TransportConsumerConformanceSession session,
        CancellationToken cancellationToken
    )
    {
        var queueName = ((RabbitMqConsumerClient)session.Consumer).QueueNames.Single();
        return fixture.DeleteQueueAsOperatorAsync(queueName, cancellationToken);
    }

    /// <summary>
    /// A pause cancels the consumer on the broker too, but the broker answers the client's own cancel with
    /// basic.cancel-ok rather than basic.cancel, so it must not end listening the way a deleted queue does.
    /// </summary>
    [Fact]
    public async Task should_keep_listening_when_a_pause_cancels_the_consumer_on_the_broker()
    {
        // given
        await using var session = await CreateSessionAsync(AbortToken);
        await session.StartAsync(cancellationToken: AbortToken);

        // when - the pause returns once the broker confirmed the cancel
        await session.Consumer.PauseAsync(AbortToken);
        await session.Consumer.ResumeAsync(AbortToken);

        // then
        (await session.WaitForListeningToEndAsync(TimeSpan.FromSeconds(2), AbortToken))
            .Should()
            .BeFalse("the client's own cancel is not a read fault");
        var probe = CreateFaultProbe(session.Destination);
        (await session.PublishAsync(probe, AbortToken)).Succeeded.Should().BeTrue();
        var delivery = await session.ReceiveAsync(TimeSpan.FromSeconds(10), AbortToken);
        delivery.Message.Id.Should().Be(probe.Id);
        await session.Consumer.CommitAsync(delivery.SettlementValue, AbortToken);
    }

    protected override async ValueTask<InterruptibleTransportSession> CreateInterruptibleSessionAsync(
        CancellationToken cancellationToken
    )
    {
        // A broker of its own at a stable address: a restart must not disturb the collection's broker, and the
        // session must find the restarted broker at the address it already holds.
        var broker = new FixedPortRabbitMqFixture();

        try
        {
            await broker.StartAsync(cancellationToken);
            var session = await RabbitMqFixture.CreateConformanceSessionAsync(
                broker.ForwardedHost,
                broker.ForwardedPort,
                cancellationToken
            );

            return new InterruptibleTransportSession(
                session,
                async token =>
                {
                    // A basic.ack is never confirmed, so a stop can overtake it and the broker requeues a delivery
                    // the test already settled. Wait until the broker has applied every ack before stopping.
                    await _WaitForNoUnacknowledgedAsync(broker, token);
                    await broker.Container.StopAsync(token);
                    await broker.RestartAsync(token);
                },
                () => ((IAsyncDisposable)broker).DisposeAsync()
            );
        }
        catch
        {
            await ((IAsyncDisposable)broker).DisposeAsync();
            throw;
        }
    }

    private static async Task _WaitForNoUnacknowledgedAsync(
        FixedPortRabbitMqFixture broker,
        CancellationToken cancellationToken
    )
    {
        await Eventually.UntilAsync(
            token => _ListUnacknowledgedAsync(broker, token),
            static counts => counts is { ExitCode: 0 } && counts.Unacknowledged.All(static count => count is "0"),
            timeout: TimeSpan.FromSeconds(10),
            interval: TimeSpan.FromMilliseconds(100),
            cancellationToken: cancellationToken
        );
    }

    private static async Task<UnacknowledgedCounts?> _ListUnacknowledgedAsync(
        FixedPortRabbitMqFixture broker,
        CancellationToken cancellationToken
    )
    {
        // rabbitmqctl occasionally stalls without answering, so each call is bounded and the poll asks again.
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            var result = await broker.Container.ExecAsync(
                ["rabbitmqctl", "list_queues", "-q", "--no-table-headers", "messages_unacknowledged"],
                bounded.Token
            );

            return new UnacknowledgedCounts(
                result.ExitCode,
                result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            );
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private sealed record UnacknowledgedCounts(long? ExitCode, string[] Unacknowledged);
}
