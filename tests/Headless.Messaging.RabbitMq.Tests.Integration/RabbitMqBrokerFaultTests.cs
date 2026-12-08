// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.RabbitMq;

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

    protected override async ValueTask<InterruptibleTransportSession> CreateInterruptibleSessionAsync(
        CancellationToken cancellationToken
    )
    {
        // A broker of its own at a stable address: a restart must not disturb the collection's broker, and the
        // session must find the restarted broker at the address it already holds.
#pragma warning disable CA2000 // Ownership moves to the returned session, or the catch disposes it.
        var broker = new FixedPortRabbitMqFixture();
#pragma warning restore CA2000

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
        var deadline = TimeProvider.System.GetTimestamp() + (long)(10 * TimeProvider.System.TimestampFrequency);
        var lastOutput = string.Empty;

        while (TimeProvider.System.GetTimestamp() < deadline)
        {
            // rabbitmqctl occasionally stalls without answering, so each call is bounded and the loop asks again.
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bounded.CancelAfter(TimeSpan.FromSeconds(5));

            try
            {
                var result = await broker.Container.ExecAsync(
                    ["rabbitmqctl", "list_queues", "-q", "--no-table-headers", "messages_unacknowledged"],
                    bounded.Token
                );

                lastOutput = result.Stdout;

                if (
                    result.ExitCode == 0
                    && result
                        .Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .All(static count => string.Equals(count, "0", StringComparison.Ordinal))
                )
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The bounded call timed out; ask again.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }

        throw new TimeoutException($"The broker still held unacknowledged messages before the restart: {lastOutput}");
    }
}
