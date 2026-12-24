// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Messaging.ServiceBus;

namespace Tests;

/// <summary>
/// The malformed-envelope scenario both Azure Service Bus profiles run: a native message sent without the Headless
/// envelope headers is dead-lettered once, and a consumer that restarts does not see it again.
/// </summary>
internal static class AzureServiceBusMalformedEnvelopeConformance
{
    /// <summary>
    /// Sends a headerless message to the queue of <paramref name="session"/>, restarts its consumer, and checks that the
    /// message was dead-lettered once, with the reason an operator reads in the dead-letter subqueue.
    /// </summary>
    public static async Task AssertDeadLetteredOnceAcrossRestartAsync(
        TransportConsumerConformanceSession session,
        string connectionString,
        CancellationToken cancellationToken
    )
    {
        var terminalLogs = 0;
        var deadLetterLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await session.StartAsync(
            onLog: log =>
            {
                if (log.Reason?.Contains("dead-lettered", StringComparison.Ordinal) == true)
                {
                    Interlocked.Increment(ref terminalLogs);
                    deadLetterLogged.TrySetResult();
                }
            },
            cancellationToken: cancellationToken
        );
        await using var client = new ServiceBusClient(connectionString);
        await using var sender = client.CreateSender(session.Destination);

        await sender.SendMessageAsync(new ServiceBusMessage("valid-body"), cancellationToken);

        await deadLetterLogged.Task.Bounded();

        await session.StopAsync(TimeSpan.FromSeconds(2));
        await using var replacement = await session.CreateReplacementAsync(cancellationToken);
        await replacement.StartAsync(cancellationToken: cancellationToken);

        (await replacement.RemainsEmptyAsync(TimeSpan.FromSeconds(5), cancellationToken)).Should().BeTrue();
        Volatile.Read(ref terminalLogs).Should().Be(1);

        // The envelope never reached the core, so the dead-letter subqueue is where an operator still finds it.
        await using var deadLetters = client.CreateReceiver(
            session.Destination,
            new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter }
        );
        var deadLettered = await deadLetters.ReceiveMessageAsync(TimeSpan.FromSeconds(10), cancellationToken);
        deadLettered.Should().NotBeNull();
        deadLettered!.DeadLetterReason.Should().Be("MalformedEnvelope");
        deadLettered.DeadLetterErrorDescription.Should().Be(nameof(InvalidDataException));
    }
}
