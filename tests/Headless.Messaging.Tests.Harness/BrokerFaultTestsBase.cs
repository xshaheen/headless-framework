// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Tests.Capabilities;
using Tests.Guarantees;

namespace Tests;

/// <summary>
/// A conformance session on a broker the test may restart, with the means to restart it at the address the session
/// already uses.
/// </summary>
[PublicAPI]
public sealed class InterruptibleTransportSession(
    TransportConsumerConformanceSession session,
    Func<CancellationToken, Task> restartBroker,
    Func<ValueTask> disposeBroker
) : IAsyncDisposable
{
    public TransportConsumerConformanceSession Session { get; } = session;

    public Task RestartBrokerAsync(CancellationToken cancellationToken) => restartBroker(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Session.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await disposeBroker().ConfigureAwait(false);
        }
    }
}

/// <summary>Shared optional recovery scenarios for broker-backed transport leaves.</summary>
[PublicAPI]
public abstract class BrokerFaultTestsBase : TransportConsumerConformanceSessionTestsBase
{
    /// <summary>
    /// Creates a session on a broker of its own, so a restart cannot disturb other tests. The default declines, which
    /// leaves <see cref="should_resume_delivery_once_after_broker_restart"/> unrunnable for a provider that has not
    /// supplied one.
    /// </summary>
    protected virtual ValueTask<InterruptibleTransportSession> CreateInterruptibleSessionAsync(
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not supply an interruptible broker.");
    }

    /// <summary>
    /// Makes every later broker read of <paramref name="session"/> fail with a fault the client cannot recover from
    /// while it listens. The default declines, which leaves
    /// <see cref="should_end_listening_on_a_read_fault_and_resume_on_a_rebuilt_subscription"/> unrunnable for a provider
    /// that has not supplied one.
    /// </summary>
    protected virtual Task FaultReadsAsync(
        TransportConsumerConformanceSession session,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not supply a read fault.");
    }

    [Fact]
    public virtual async Task should_resume_delivery_once_after_consumer_pause()
    {
        RequireSupport(TransportConformanceScenario.ConsumerPauseRecovery);

        await using var session = await CreateSessionAsync(AbortToken);
        await session.StartAsync(cancellationToken: AbortToken);
        await session.Consumer.PauseAsync(AbortToken);

        var message = CreateFaultProbe(session.Destination);
        var result = await session.PublishAsync(message, AbortToken);
        result.Succeeded.Should().BeTrue();

        var stayedPaused = await session.RemainsEmptyAsync(TimeSpan.FromMilliseconds(750), AbortToken);
        stayedPaused.Should().BeTrue("a paused consumer must not dispatch new broker deliveries");

        await session.Consumer.ResumeAsync(AbortToken);
        var delivery = await session.ReceiveAsync(TimeSpan.FromSeconds(10), AbortToken);
        await session.Consumer.CommitAsync(delivery.SettlementValue, AbortToken);

        var receivedOnce = await session.RemainsEmptyAsync(session.NoRedeliveryWindow, AbortToken);
        receivedOnce.Should().BeTrue("resume must not register a duplicate callback or redeliver the committed probe");
    }

    /// <summary>
    /// A consumer and a producer that outlive a broker restart must both keep working, without the host rebuilding
    /// either, and the first delivery must not be replayed.
    /// </summary>
    [Guarantee("MSG-CONN-01")]
    [Fact]
    public virtual async Task should_resume_delivery_once_after_broker_restart()
    {
        RequireSupport(TransportConformanceScenario.BrokerInterruptionRecovery);

        await using var interruptible = await CreateInterruptibleSessionAsync(AbortToken);
        var session = interruptible.Session;
        await session.StartAsync(cancellationToken: AbortToken);

        var beforeRestart = CreateFaultProbe(session.Destination);
        (await session.PublishAsync(beforeRestart, AbortToken)).Succeeded.Should().BeTrue();
        var beforeDelivery = await session.ReceiveAsync(TimeSpan.FromSeconds(10), AbortToken);
        await session.Consumer.CommitAsync(beforeDelivery.SettlementValue, AbortToken);

        await interruptible.RestartBrokerAsync(AbortToken);

        var afterRestart = CreateFaultProbe(session.Destination);
        await session.PublishUntilSucceededAsync(afterRestart, TimeSpan.FromSeconds(60), AbortToken);

        var afterDelivery = await session.ReceiveAsync(TimeSpan.FromSeconds(60), AbortToken);
        afterDelivery.Message.Id.Should().Be(afterRestart.Id, $"the pre-restart probe {beforeRestart.Id} was settled");
        await session.Consumer.CommitAsync(afterDelivery.SettlementValue, AbortToken);

        (await session.RemainsEmptyAsync(session.NoRedeliveryWindow, AbortToken))
            .Should()
            .BeTrue("a restart must not replay the settled pre-restart delivery");
    }

    /// <summary>
    /// A read that can no longer receive must end listening rather than retry forever, because the messaging core reads
    /// an ended listener as a failed subscription and rebuilds it; a client that swallows the fault leaves a
    /// subscription that looks alive and consumes nothing. The rebuilt subscription must then consume again.
    /// </summary>
    [Fact]
    public virtual async Task should_end_listening_on_a_read_fault_and_resume_on_a_rebuilt_subscription()
    {
        RequireSupport(TransportConformanceScenario.ReadFaultEndsListening);

        await using var session = await CreateSessionAsync(AbortToken);
        await session.StartAsync(cancellationToken: AbortToken);

        await FaultReadsAsync(session, AbortToken);

        (await session.WaitForListeningToEndAsync(TimeSpan.FromSeconds(30), AbortToken))
            .Should()
            .BeTrue("a read fault the client cannot recover from must end ListeningAsync");

        // The consumer register shuts the failed client down before it builds the replacement. A client left open keeps
        // its broker membership: on Kafka it stays in the consumer group and keeps the partition the rebuilt consumer
        // needs, so the replacement owns nothing and receives nothing.
        await session.StopAsync(TimeSpan.FromSeconds(2));

        await using var rebuilt = await session.CreateReplacementAsync(AbortToken);
        await rebuilt.StartAsync(cancellationToken: AbortToken);

        var probe = CreateFaultProbe(rebuilt.Destination);
        (await rebuilt.PublishAsync(probe, AbortToken)).Succeeded.Should().BeTrue();
        var delivery = await rebuilt.ReceiveAsync(TimeSpan.FromSeconds(10), AbortToken);
        delivery.Message.Id.Should().Be(probe.Id);
        await rebuilt.Consumer.CommitAsync(delivery.SettlementValue, AbortToken);
    }

    protected virtual TransportMessage CreateFaultProbe(string destination)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString("N"),
            [Headers.MessageName] = destination,
            ["x-headless-conformance"] = "consumer-pause-recovery",
        };

        return new TransportMessage(headers, "post-pause-probe"u8.ToArray());
    }
}
