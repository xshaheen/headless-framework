// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Text.Json;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Guarantees;
using Tests.Simulation;

namespace Tests.Consume;

/// <summary>
/// How the deliveries a batch consumer receives together settle with the broker once they share one inbox write: none is
/// acknowledged before the write that stores it, a copy costs no second row, and a failed write counts as one failure.
/// Each test raises deliveries on the subscription's own callback, so it knows which ones wait for the same write.
/// </summary>
public sealed class BatchGroupAdmissionTests : TestBase
{
    private static readonly TimeSpan _StoreDelay = TimeSpan.FromSeconds(5);

    private readonly BatchExecutionProbe _probe = new();
    private readonly ConcurrentQueue<string> _commits = new();
    private readonly ConcurrentQueue<string> _rejects = new();
    private Func<TransportMessage, object?, Task>? _onMessage;

    [Fact]
    [Guarantee("MSG-SETTLE-01")]
    public async Task should_acknowledge_each_delivery_only_after_the_write_that_stores_it_and_a_copy_without_a_row()
    {
        // given: both writes reach the store five seconds after they are sent
        await using var host = await _StartAsync(maxSize: 3);
        host.Faults.DelayStoreCommit(StorageOperation.AdmitReceivedMessages, _StoreDelay, onCall: 1);
        host.Faults.DelayStoreCommit(StorageOperation.AdmitReceivedMessages, _StoreDelay, onCall: 2);
        var mark = host.Clock.WaitMark;

        // when: three more deliveries, one of them a copy, arrive while the first one's write runs
        var first = _Deliver("m-1");
        await host.WhenWaitArmedAsync(mark, due => due == _StoreDelay, AbortToken);
        Task[] waiting = [_Deliver("m-2"), _Deliver("m-3"), _Deliver("m-2")];

        // then: the first write's commit acknowledges the first delivery alone
        _commits.Should().BeEmpty();
        mark = host.Clock.WaitMark;
        host.Advance(_StoreDelay);
        await host.WithinBoundAsync(first, AbortToken);
        await host.WhenWaitArmedAsync(mark, due => due == _StoreDelay, AbortToken);
        _commits.Should().Equal("m-1");

        // and: the second write acknowledges the other three together
        host.Advance(_StoreDelay);
        await host.WithinBoundAsync(Task.WhenAll(waiting), AbortToken);
        _commits.Should().BeEquivalentTo("m-1", "m-2", "m-2", "m-3");
        _rejects.Should().BeEmpty();
        host.Storage.CallsFinished(StorageOperation.AdmitReceivedMessages).Should().Be(2);
        host.Storage.CallsFinished(StorageOperation.AdmitReceivedMessage).Should().Be(0);

        // and: the handler sees each message once
        await host.WithinBoundAsync(_probe.WhenCalledAsync(1), AbortToken);
        _probe.Calls.Should().ContainSingle().Which.Ids.Should().BeEquivalentTo("m-1", "m-2", "m-3");
    }

    [Fact]
    public async Task should_hand_a_whole_group_back_and_count_one_circuit_failure_when_the_store_is_away()
    {
        // given: the write after the first one fails with each of its retries
        await using var host = await _StartAsync(maxSize: 10);
        var waiting = await _DeliverGroupAsync(host, static () => new TimeoutException("store away"));

        // when
        await host.WithinBoundAsync(Task.WhenAll(waiting), AbortToken);

        // then
        _commits.Should().Equal("m-1");
        _rejects.Should().BeEquivalentTo("m-2", "m-3", "m-4");
        host.GetRequiredService<ICircuitBreakerMonitor>()
            .GetSnapshot(MessageLane.Queue, BatchExecutionConsumer.Identity)!
            .ConsecutiveFailures.Should()
            .Be(1);
    }

    [Fact]
    public async Task should_hand_back_only_the_delivery_the_store_refuses()
    {
        // given: the store refuses the group, then m-3 when each delivery is stored on its own
        await using var host = await _StartAsync(maxSize: 10);
        var waiting = await _DeliverGroupAsync(
            host,
            static () => new InvalidOperationException("refused"),
            refusedAlone: 2
        );

        // when
        await host.WithinBoundAsync(Task.WhenAll(waiting), AbortToken);

        // then
        _commits.Should().BeEquivalentTo("m-1", "m-2", "m-4");
        _rejects.Should().Equal("m-3");
    }

    [Fact]
    public async Task should_admit_one_probe_through_the_group_write_and_close_the_half_open_circuit_when_it_succeeds()
    {
        // given: a half-open circuit, whose one probe waits for the write that stores it
        await using var host = await _StartAsync(maxSize: 10);
        var circuit = host.GetRequiredService<ICircuitBreakerStateManager>();
        (await circuit.ForceOpenAsync(MessageLane.Queue, BatchExecutionConsumer.Identity, AbortToken))
            .Should()
            .BeTrue();
        host.Advance(new CircuitBreakerOptions().OpenDuration);
        _CircuitState(circuit).Should().Be(CircuitBreakerState.HalfOpen);
        host.Faults.DelayStoreCommit(StorageOperation.AdmitReceivedMessages, _StoreDelay, onCall: 1);
        var mark = host.Clock.WaitMark;
        var probe = _Deliver("m-1");
        await host.WhenWaitArmedAsync(mark, due => due == _StoreDelay, AbortToken);

        // when: another delivery arrives while the probe is out
        await host.WithinBoundAsync(_Deliver("m-2"), AbortToken);

        // then: it goes back to the broker instead of joining the probe's group
        _rejects.Should().Equal("m-2");
        _commits.Should().BeEmpty();

        // when: the probe is stored
        host.Advance(_StoreDelay);
        await host.WithinBoundAsync(probe, AbortToken);

        // then: it runs alone at once, without waiting for its batch to fill, and closes the circuit
        var changes = host.GetRequiredService<PipelineCircuitChanges>();
        for (var seen = changes.Mark; _CircuitState(circuit) != CircuitBreakerState.Closed; seen = changes.Mark)
        {
            await host.WithinBoundAsync(changes.WhenChangedAsync(seen, AbortToken), AbortToken);
        }

        _commits.Should().Equal("m-1");
        _probe.Calls.Should().ContainSingle().Which.Ids.Should().Equal("m-1");
        host.Storage.CallsFinished(StorageOperation.AdmitReceivedMessages).Should().Be(1);
    }

    private static CircuitBreakerState? _CircuitState(ICircuitBreakerStateManager circuit) =>
        circuit.GetState(MessageLane.Queue, BatchExecutionConsumer.Identity);

    /// <summary>
    /// Holds the write of <c>m-1</c> while <c>m-2</c> to <c>m-4</c> arrive, then lets it through, so the three leave as
    /// one group whose first write and every in-process retry of it fail.
    /// </summary>
    private async Task<Task[]> _DeliverGroupAsync(
        SimulationHost host,
        Func<Exception> failure,
        int? refusedAlone = null
    )
    {
        const StorageOperation admit = StorageOperation.AdmitReceivedMessages;
        const int failures = 1 + RedeliveryBackoff.AdmissionRetries;
        host.Faults.DelayStoreCommit(admit, _StoreDelay, onCall: 1);
        for (var i = 1; i <= failures; i++)
        {
            host.Faults.FailStore(admit, onCall: 1 + i, failure());
        }

        if (refusedAlone is { } position)
        {
            host.Faults.FailStore(admit, onCall: 1 + failures + position, failure());
        }

        var mark = host.Clock.WaitMark;
        var first = _Deliver("m-1");
        await host.WhenWaitArmedAsync(mark, due => due == _StoreDelay, AbortToken);
        Task[] waiting = [_Deliver("m-2"), _Deliver("m-3"), _Deliver("m-4")];
        mark = host.Clock.WaitMark;
        host.Advance(_StoreDelay);
        await host.WithinBoundAsync(first, AbortToken);

        // The clock moves to a retry only once that retry waits on it. The stored message has timers of its own, so
        // time could otherwise run on them while the group's write is still waiting for a thread.
        for (var retry = 1; retry <= RedeliveryBackoff.AdmissionRetries; retry++)
        {
            await host.WhenWaitArmedAsync(mark, _IsRetryWait, AbortToken);
            var due = host.Clock.PendingWaitsArmedSince(mark).First(_IsRetryWait);
            mark = host.Clock.WaitMark;
            host.Advance(due);
        }

        return waiting;
    }

    // All of a write's retries together wait less than two seconds; nothing else in the host waits that briefly.
    private static bool _IsRetryWait(TimeSpan due) => due > TimeSpan.Zero && due < TimeSpan.FromSeconds(2);

    // The callback runs on this thread up to its first wait, so a delivery that has not completed waits for its write.
    private Task _Deliver(string id) =>
        _onMessage!(
            new TransportMessage(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = id,
                    [Headers.MessageName] = BatchExecutionOrder.Name,
                },
                JsonSerializer.SerializeToUtf8Bytes(
                    new BatchExecutionOrder(id),
                    JsonConstants.DefaultStorageJsonOptions
                )
            ),
            id
        );

    private Task<SimulationHost> _StartAsync(int maxSize)
    {
        return SimulationHost.StartAsync(
            setup =>
            {
                setup.AddModule<BatchExecutionModule>();
                PipelineHosts.QuietRetryPickup(setup);
                setup.Tune(BatchExecutionConsumer.Identity, consumer =>
                    consumer.Batch(maxSize, TimeSpan.FromSeconds(20)).Intake(10)
                );
                setup.RegisterExtension(new ClientFactoryExtension(_CreateClient()));
            },
            services =>
            {
                services.AddSingleton(_probe);
                services.AddSingleton<PipelineCircuitChanges>();
                services.AddSingleton<ICircuitStateObserver>(static provider =>
                    provider.GetRequiredService<PipelineCircuitChanges>()
                );
                services.ConfigureMessaging(messaging =>
                    messaging.Message(BatchExecutionOrder.Topic, MessageLanes.Queue)
                );
            },
            broker: null,
            AbortToken
        );
    }

    private IConsumerClient _CreateClient()
    {
        var client = Substitute.For<IConsumerClient>();
        client.BrokerAddress.Returns(new BrokerAddress("test", "captured"));
        client
            .When(static x =>
                x.AttachCallbacks(
                    Arg.Any<Func<TransportMessage, object?, Task>?>(),
                    Arg.Any<Action<LogMessageEventArgs>?>()
                )
            )
            .Do(call => _onMessage = call.Arg<Func<TransportMessage, object?, Task>?>());
        client
            .FetchMessageNamesAsync(null!)
            .ReturnsForAnyArgs(static call =>
                ValueTask.FromResult<ICollection<string>>([.. call.Arg<IEnumerable<string>>()])
            );
        client
            .ListeningAsync(TimeSpan.Zero, CancellationToken.None)
            .ReturnsForAnyArgs(static call => new ValueTask(
                Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>())
            ));
        client
            .CommitAsync(null)
            .ReturnsForAnyArgs(call =>
            {
                _commits.Enqueue((string)call.Args()[0]);
                return ValueTask.CompletedTask;
            });
        client
            .RejectAsync(null, TimeSpan.Zero, CancellationToken.None)
            .ReturnsForAnyArgs(call =>
            {
                _rejects.Enqueue((string)call.Args()[0]);
                return ValueTask.CompletedTask;
            });

        return client;
    }

    private sealed class ClientFactoryExtension(IConsumerClient client) : IMessagesOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            var factory = Substitute.For<IConsumerClientFactory>();
            factory.CreateAsync(null!).ReturnsForAnyArgs(Task.FromResult(client));
            services.AddSingleton(factory);
        }
    }
}
