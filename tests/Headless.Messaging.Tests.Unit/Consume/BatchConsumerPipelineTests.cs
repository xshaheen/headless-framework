// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Threading.Channels;
using Headless.Messaging;
using Headless.Messaging.Processor;
using Headless.Messaging.Retry;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tests.Registration;
using Tests.Simulation;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests.Consume;

/// <summary>
/// A batch consumer on the real consume pipeline, against the simulated broker and store: admitted messages reach the
/// batch executor grouped and closed by size, by time, and at shutdown, and a transport that raises its deliveries on a
/// thread of its own is never held by a running batch.
/// </summary>
public sealed class BatchConsumerPipelineTests : TestBase
{
    private const string _MessageName = "tests.batch.order";

    private readonly RecordingBatchExecutor _executor = new();

    [Fact]
    public async Task should_hand_a_full_batch_to_the_executor_with_completion_size()
    {
        // given
        await using var host = await _StartAsync(maxSize: 5, maxWait: TimeSpan.FromSeconds(2));
        var ids = Enumerable.Range(1, 5).Select(static i => $"m-{i}").ToArray();

        // when
        foreach (var id in ids)
        {
            await _EnqueueAsync(host, id);
        }

        // then
        var batch = await _executor.NextAsync();
        batch.Completion.Should().Be(ConsumeBatchCompletion.Size);
        batch.Descriptor.ConsumerIdentity.Should().Be(BatchConsumers.QueueIdentity);
        batch.Messages.Select(_IdOf).Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task should_hand_a_partial_batch_to_the_executor_once_its_wait_passes()
    {
        // given: three messages buffered, below the size
        await using var host = await _StartAsync(maxSize: 5, maxWait: TimeSpan.FromSeconds(2));
        var ids = new[] { "m-1", "m-2", "m-3" };
        foreach (var id in ids)
        {
            await _EnqueueAsync(host, id);
        }

        await _WhenBufferedAsync(host, ids.Length);

        // when
        host.Advance(TimeSpan.FromSeconds(2));

        // then
        var batch = await _executor.NextAsync();
        batch.Completion.Should().Be(ConsumeBatchCompletion.Time);
        batch.Messages.Select(_IdOf).Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task should_hand_every_buffered_message_to_the_executor_as_one_batch_when_the_host_stops()
    {
        // given
        await using var host = await _StartAsync(maxSize: 10, maxWait: TimeSpan.FromSeconds(2));
        var ids = Enumerable.Range(1, 7).Select(static i => $"m-{i}").ToArray();
        foreach (var id in ids)
        {
            await _EnqueueAsync(host, id);
        }

        await _WhenBufferedAsync(host, ids.Length);

        // when: a stop that moves no time, so the batch runs before its deadline
        await host.StopAsync(AbortToken);

        // then
        var batch = _executor.Batches.Should().ContainSingle().Subject;
        batch.Completion.Should().Be(ConsumeBatchCompletion.Shutdown);
        batch.Messages.Select(_IdOf).Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task should_stop_a_client_whose_shutdown_waits_for_its_own_callback_thread_while_a_batch_runs()
    {
        // given: a client that, like a broker client's dispatcher thread, raises every delivery on one thread of its own
        // and blocks its shutdown until that thread is idle; and a batch handler that runs until the host's deadline
        var clients = new ConcurrentQueue<DispatcherThreadClient>();
        _executor.Behavior = static (_, cancellationToken) =>
            new(new TaskCompletionSource().Task.WaitAsync(cancellationToken));
        var host = await _StartAsync(
            maxSize: 2,
            maxWait: TimeSpan.FromSeconds(2),
            wrapClient: inner =>
            {
                var client = new DispatcherThreadClient(inner);
                clients.Enqueue(client);
                return client;
            }
        );

        try
        {
            await _EnqueueAsync(host, "m-1");
            await _EnqueueAsync(host, "m-2");
            await _executor.NextAsync();
            await _EnqueueAsync(host, "m-3");
            await _WhenBufferedAsync(host, 3);

            // when: the host stops, and the clock moves to the batches' shutdown deadline, three quarters of the
            // shutdown budget, and no further: the rest of the stop needs no simulated time. Stepping every wait instead
            // keeps advancing the keeper of the row still waiting for the slot, whose tick each advance re-arms, and
            // spends the step budget before the thread pool runs the stop's own continuations.
            var shutdownTimeout = host.GetRequiredService<IOptions<MessagingOptions>>().Value.ShutdownTimeout;
            var deadline = shutdownTimeout - (shutdownTimeout / 4);
            var mark = host.Clock.WaitMark;
            var stopping = host.StopAsync(AbortToken);
            await host.WhenWaitArmedAsync(mark, due => due == deadline, AbortToken);
            host.Advance(deadline);
            await host.WithinBoundAsync(stopping, AbortToken);
        }
        finally
        {
            await host.DisposeAsync();
        }

        // then: every subscription client's callback thread was idle when its shutdown waited on it, and no batch ran
        // on a callback thread
        var shutDown = clients.Where(static client => client.CallbacksIdleAtShutdown is not null).ToArray();
        shutDown.Should().NotBeEmpty();
        shutDown.Should().OnlyContain(static client => client.CallbacksIdleAtShutdown == true);
        var callbackThreads = clients.Select(static client => client.ThreadId).ToHashSet();
        _executor.ThreadIds.Should().NotContain(callbackThreads);
    }

    private async Task<SimulationHost> _StartAsync(
        int maxSize,
        TimeSpan maxWait,
        Func<IConsumerClient, IConsumerClient>? wrapClient = null
    )
    {
        var broker = new SimulatedBroker(new SimulationClock());
        var factory = new ControlledClientFactory(broker);
        if (wrapClient is not null)
        {
            factory.WrapClients(wrapClient);
        }

        return await SimulationHost.StartAsync(
            setup =>
            {
                setup.AddModule<QueueBatchModule>();
                setup.Tune(BatchConsumers.QueueIdentity, consumer => consumer.Batch(maxSize, maxWait));
                setup.RegisterExtension(new ClientFactoryExtension(factory));
            },
            services =>
            {
                services.AddSingleton<IConsumeBatchExecutor>(_executor);
                services.ConfigureMessaging(messaging =>
                    messaging.Message<BatchOrderPlaced>(_MessageName, MessageLanes.Queue)
                );
            },
            broker,
            AbortToken
        );
    }

    private static async Task _EnqueueAsync(SimulationHost host, string id)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<IQueue>()
            .EnqueueAsync(new BatchOrderPlaced(id), new QueueOptions { MessageId = id }, AbortToken);
    }

    // A delivery's callback returns only once its message is buffered, so once the store admitted every message and no
    // callback runs, every one of them is in the batcher.
    private static async Task _WhenBufferedAsync(SimulationHost host, int count)
    {
        await host.WaitForCallsAsync(StorageOperation.AdmitReceivedMessage, count, AbortToken);
        await host.WithinBoundAsync(host.Broker.WhenQuiescentAsync(AbortToken), AbortToken);
    }

    private static string _IdOf(MediumMessage message) => message.Origin.Headers[MessagingHeaders.MessageId]!;

    private sealed class ClientFactoryExtension(ControlledClientFactory factory) : IMessagesOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddSingleton<IConsumerClientFactory>(factory);
        }
    }

    /// <summary>Records each batch handed to it, then does what the test set.</summary>
    private sealed class RecordingBatchExecutor : IConsumeBatchExecutor
    {
        private readonly Channel<ClosedConsumeBatch> _started = Channel.CreateUnbounded<ClosedConsumeBatch>();
        private readonly ConcurrentQueue<ClosedConsumeBatch> _batches = new();
        private readonly ConcurrentQueue<int> _threadIds = new();

        public Func<ClosedConsumeBatch, CancellationToken, ValueTask> Behavior { get; set; } = static (_, _) => default;

        public IReadOnlyList<ClosedConsumeBatch> Batches => [.. _batches];

        public IReadOnlyList<int> ThreadIds => [.. _threadIds];

        public Task<ClosedConsumeBatch> NextAsync() => _started.Reader.ReadAsync().AsTask().Bounded();

        public async ValueTask ExecuteAsync(ClosedConsumeBatch batch, CancellationToken cancellationToken)
        {
            _batches.Enqueue(batch);
            _threadIds.Enqueue(Environment.CurrentManagedThreadId);
            _started.Writer.TryWrite(batch);
            await Behavior(batch, cancellationToken).ConfigureAwait(false);
        }

        // The batcher never retries a row; the retry pickup does, through the dispatcher.
        public ValueTask ExecuteRetryAsync(
            MediumMessage message,
            ConsumerExecutorDescriptor descriptor,
            IServiceProvider dispatchServices,
            RetryExecutionState executionState,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("The batcher never hands a retried row to the executor.");
    }

    /// <summary>
    /// Raises every delivery on one dispatcher thread of its own, one at a time, and blocks its shutdown until that
    /// thread has run every delivery raised before it, as a broker client's synchronous channel close does.
    /// </summary>
    private sealed class DispatcherThreadClient : IConsumerClient
    {
        private static readonly TimeSpan _DispatcherWait = TimeSpan.FromSeconds(10);

        private readonly IConsumerClient _inner;
        private readonly BlockingCollection<Action> _deliveries = [];
        private readonly Thread _dispatcher;

        public DispatcherThreadClient(IConsumerClient inner)
        {
            _inner = inner;
            _dispatcher = new Thread(_Dispatch) { IsBackground = true };
            _dispatcher.Start();
            ThreadId = _dispatcher.ManagedThreadId;
        }

        public int ThreadId { get; }

        public bool? CallbacksIdleAtShutdown { get; private set; }

        public BrokerAddress BrokerAddress => _inner.BrokerAddress;

        public Action<LogMessageEventArgs>? OnLogCallback => _inner.OnLogCallback;

        public Func<TransportMessage, object?, Task>? OnMessageCallback => _inner.OnMessageCallback;

        public ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            _deliveries.CompleteAdding();
#pragma warning disable CA1849 // The synchronous wait is the transport behavior this double reproduces.
            CallbacksIdleAtShutdown = _dispatcher.Join(_DispatcherWait);
#pragma warning restore CA1849

            return _inner.ShutdownAsync(timeout, cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            _deliveries.CompleteAdding();
#pragma warning disable CA1849 // The synchronous wait is the transport behavior this double reproduces.
            if (_dispatcher.Join(_DispatcherWait))
#pragma warning restore CA1849
            {
                _deliveries.Dispose();
            }

            return _inner.DisposeAsync();
        }

        public ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        ) => _inner.FetchMessageNamesAsync(messageNames, cancellationToken);

        public ValueTask SubscribeAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        ) => _inner.SubscribeAsync(messageNames, cancellationToken);

        public ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            _inner.ListeningAsync(timeout, cancellationToken);

        public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default) =>
            _inner.WaitUntilReadyAsync(cancellationToken);

        public ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default) =>
            _inner.CommitAsync(sender, cancellationToken);

        public ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default) =>
            _inner.RejectAsync(sender, cancellationToken);

        public ValueTask RejectAsync(object? sender, TimeSpan redeliveryDelay, CancellationToken cancellationToken) =>
            _inner.RejectAsync(sender, redeliveryDelay, cancellationToken);

        public ValueTask DeadLetterAsync(
            object? sender,
            string reason,
            string? description,
            CancellationToken cancellationToken = default
        ) => _inner.DeadLetterAsync(sender, reason, description, cancellationToken);

        public ValueTask PauseAsync(CancellationToken cancellationToken = default) =>
            _inner.PauseAsync(cancellationToken);

        public ValueTask ResumeAsync(CancellationToken cancellationToken = default) =>
            _inner.ResumeAsync(cancellationToken);

        public void AttachCallbacks(
            Func<TransportMessage, object?, Task>? onMessage,
            Action<LogMessageEventArgs>? onLog
        ) =>
            _inner.AttachCallbacks(
                onMessage is null ? null : (message, sender) => _Raise(onMessage, message, sender),
                onLog
            );

        public void AttachReestablishedCallback(Func<CancellationToken, Task>? onReestablished) =>
            _inner.AttachReestablishedCallback(onReestablished);

        private Task _Raise(Func<TransportMessage, object?, Task> onMessage, TransportMessage message, object? sender)
        {
            var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                _deliveries.Add(() =>
                {
                    try
                    {
#pragma warning disable CA1849, VSTHRD002 // The dispatcher thread runs each delivery to its end before the next, as the transport's does.
                        onMessage(message, sender).GetAwaiter().GetResult();
#pragma warning restore CA1849, VSTHRD002
                        handled.SetResult();
                    }
#pragma warning disable CA1031 // Handed back to the receive loop that raised the delivery.
                    catch (Exception exception)
#pragma warning restore CA1031
                    {
                        handled.SetException(exception);
                    }
                });
            }
            catch (InvalidOperationException)
            {
                // The client is shutting down and raises nothing more.
                handled.SetCanceled();
            }

            return handled.Task;
        }

        private void _Dispatch()
        {
            foreach (var delivery in _deliveries.GetConsumingEnumerable())
            {
                delivery();
            }
        }
    }
}
