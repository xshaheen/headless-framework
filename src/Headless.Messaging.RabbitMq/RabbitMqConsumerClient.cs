// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Headless.Messaging.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Headless.Messaging.RabbitMq;

internal sealed class RabbitMqConsumerClient : IConsumerClient
{
    // The fallback drain budget when the client is disposed without a shutdown budget from the messaging core.
    private static readonly TimeSpan _ShutdownDrainTimeout = TimeSpan.FromSeconds(30);

    // A prefetch equal to the concurrency leaves each handler slot idle for one ack-to-deliver round trip per message,
    // so the default buffers a few deliveries per slot. RabbitMQ holds no per-message lock that expires while a
    // delivery waits in the buffer, and a sequential consumer (concurrency 0) still dispatches one delivery at a time,
    // so the larger buffer does not change delivery order.
    private const int _DefaultPrefetchPerHandlerSlot = 4;

#pragma warning disable CA2213 // Fix makes the code worse: disposing _semaphore while PauseAsync, ResumeAsync, ConnectAsync, or _StartConsumingAsync holds it throws ObjectDisposedException from finally; SemaphoreSlim allocates no WaitHandle unless AvailableWaitHandle is read.
    private readonly SemaphoreSlim _semaphore = new(1, 1);
#pragma warning restore CA2213
    private readonly string _subscriptionName;
    private readonly byte _groupConcurrent;
    private readonly IConnectionChannelPool _connectionChannelPool;
    private readonly IServiceProvider _serviceProvider;

    // The shutdown drain waits out handlers that stopped answering, so it runs on the messaging back-off clock: real
    // time unless a test host registers a clock it steps.
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly string _exchangeName;
    private readonly RabbitMqMessagingOptions _rabbitMqOptions;
    private readonly RabbitMqConsumerConfig? _consumerConfig;
    private readonly MessageLane _lane;
    private readonly List<string> _queueNames = [];
    private readonly Dictionary<string, string> _consumerTags = [with(StringComparer.Ordinal)];
    private readonly ConsumerPauseGate _pauseGate = new();
    private readonly Func<RabbitMqConsumerLifecycleCheckpoint, ValueTask>? _lifecycleCheckpointAsync;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConsumerSubscriptionKind _kind;

    // Shared topology is the deployment's (resources provision), and the host checks it once in its topology warm-up, so
    // a client declares nothing for it and a missing queue surfaces when the client consumes. A runtime subscription,
    // which no deploy step knows, creates its own.
    private readonly bool _provisionsTopology;

    // Declared with the queue when this client provisions it, so a runtime sequential subscription gets the same queue
    // arguments that 'resources provision' gives a registered one.
    private readonly bool _singleActiveConsumer;
    private readonly TransportEnvelopeGate _envelopeGate;

    // Written only while subscribing, before the consumer starts, and read by every delivery afterwards.
    private readonly Dictionary<string, string> _arrivalNames = [with(StringComparer.Ordinal)];

    // Completes with the reason the client stopped receiving: the broker cancelled its consumer, or an every-instance
    // client's channel shut down while it was in use.
    private readonly TaskCompletionSource<string> _consumingLost = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    private readonly Lock _stateLock = new();
#pragma warning disable CA2213 // False positive: ShutdownAsync takes ownership under _stateLock and disposes them in _CloseAsync.
    private RabbitMqBasicConsumer? _consumer;
    private IChannel? _channel;

    // An every-instance client owns its connection; a competing client borrows the pool's shared one.
    private IConnection? _ownedConnection;
#pragma warning restore CA2213
    private int _disposed;

    public RabbitMqConsumerClient(
        string subscriptionName,
        byte groupConcurrent,
        IConnectionChannelPool connectionChannelPool,
        IOptions<RabbitMqMessagingOptions> options,
        IServiceProvider serviceProvider,
        bool provisionsTopology,
        RabbitMqConsumerConfig? consumerConfig = null,
        MessageLane lane = MessageLane.Bus,
        Func<RabbitMqConsumerLifecycleCheckpoint, ValueTask>? lifecycleCheckpointAsync = null,
        ConsumerSubscriptionKind kind = ConsumerSubscriptionKind.Competing,
        bool singleActiveConsumer = false
    )
    {
        // The subscription name is a consumer identity or a message name, not a queue name; the queue name derived from
        // it is validated when it is built.
        Argument.IsNotNullOrWhiteSpace(subscriptionName);

        _subscriptionName = subscriptionName;
        _groupConcurrent = groupConcurrent;
        _connectionChannelPool = connectionChannelPool;
        _serviceProvider = serviceProvider;
        _timeProvider =
            serviceProvider is IKeyedServiceProvider keyed
            && keyed.GetKeyedService(typeof(TimeProvider), MessagingOptions.BackoffClockServiceKey)
                is TimeProvider clock
                ? clock
                : TimeProvider.System;
        _logger = serviceProvider.GetService<ILogger<RabbitMqConsumerClient>>()
            ?? NullLogger<RabbitMqConsumerClient>.Instance;
        _envelopeGate = serviceProvider.GetService<TransportEnvelopeGate>() ?? TransportEnvelopeGate.Strict;
        _exchangeName = RabbitMqPhysicalAddress.Exchange(connectionChannelPool.Exchange, lane);
        _rabbitMqOptions = options.Value;
        _consumerConfig = consumerConfig;
        _lane = lane;
        _lifecycleCheckpointAsync = lifecycleCheckpointAsync;
        _kind = Argument.IsInEnum(kind);
        _provisionsTopology = provisionsTopology;
        _singleActiveConsumer = singleActiveConsumer;

        if (kind is ConsumerSubscriptionKind.EveryInstance && lane is not MessageLane.Bus)
        {
            throw new ArgumentException("Only the Bus lane has every-instance subscriptions.", nameof(kind));
        }

        if (lane == MessageLane.Bus)
        {
            _ = RabbitMqPhysicalAddress.Queue(
                connectionChannelPool.HostPrefix,
                lane,
                subscriptionName,
                subscriptionName
            );
        }
    }

    public Func<TransportMessage, object?, Task>? OnMessageCallback { get; set; }

    public Action<LogMessageEventArgs>? OnLogCallback { get; set; }

    public void AttachCallbacks(Func<TransportMessage, object?, Task>? onMessage, Action<LogMessageEventArgs>? onLog)
    {
        OnMessageCallback = onMessage;
        OnLogCallback = onLog;
    }

    /// <summary>The queues this client consumes; an every-instance client's one queue has a broker-generated name.</summary>
    internal IReadOnlyList<string> QueueNames => _queueNames;

    /// <summary>The message name each routing key this client bound belongs to.</summary>
    internal IReadOnlyDictionary<string, string> ArrivalNames => _arrivalNames;

    public BrokerAddress BrokerAddress =>
        new(
            "rabbitmq",
            string.Create(CultureInfo.InvariantCulture, $"{_rabbitMqOptions.HostName}:{_rabbitMqOptions.Port}")
        );

    public async ValueTask SubscribeAsync(
        IEnumerable<string> messageNames,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(messageNames);

        if (_kind is ConsumerSubscriptionKind.EveryInstance)
        {
            await _SubscribeEveryInstanceAsync(messageNames, cancellationToken).ConfigureAwait(false);
            return;
        }

        var subscriptions = messageNames
            .Select(messageName =>
            {
                RabbitMqValidation.ValidateMessageName(messageName);
                return (
                    MessageName: messageName,
                    QueueName: _GetQueueName(messageName),
                    RoutingKey: RabbitMqPhysicalAddress.RoutingKey(_lane, messageName)
                );
            })
            .ToArray();

        await ConnectAsync(cancellationToken).ConfigureAwait(false);

        if (Volatile.Read(ref _disposed) != 0 || _channel is not { } channel)
        {
            return;
        }

        foreach (var (messageName, queueName, routingKey) in subscriptions)
        {
            _arrivalNames[routingKey] = messageName;

            if (!_queueNames.Contains(queueName, StringComparer.Ordinal))
            {
                await _EnsureQueueIfProvisioningAsync(channel, queueName, cancellationToken).ConfigureAwait(false);
                _queueNames.Add(queueName);
            }

            // A registered subscription's bindings are the deployment's, made by resources provision.
            if (_provisionsTopology)
            {
                await RabbitMqQueueTopology
                    .BindQueueAsync(channel, _exchangeName, queueName, routingKey, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    public async ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        await ConnectAsync(cancellationToken).ConfigureAwait(false);

        if (Volatile.Read(ref _disposed) != 0 || _channel is not { } channel)
        {
            return;
        }

        if (_consumerConfig?.PrefetchCount is { } configuredPrefetch)
        {
            await channel.BasicQosAsync(0, configuredPrefetch, global: false, cancellationToken).ConfigureAwait(false);
        }
        else if (_rabbitMqOptions.BasicQosOptions != null)
        {
            await channel
                .BasicQosAsync(
                    0,
                    _rabbitMqOptions.BasicQosOptions.PrefetchCount,
                    _rabbitMqOptions.BasicQosOptions.Global,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        else
        {
            // The concurrency is a byte, so the product stays within ushort (at most 1020).
            var prefetch = (ushort)(Math.Max(1, (int)_groupConcurrent) * _DefaultPrefetchPerHandlerSlot);
            await channel
                .BasicQosAsync(prefetchSize: 0, prefetchCount: prefetch, global: false, cancellationToken)
                .ConfigureAwait(false);
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_lifecycleCheckpointAsync is not null)
        {
            await _lifecycleCheckpointAsync(RabbitMqConsumerLifecycleCheckpoint.BeforeStartLock).ConfigureAwait(false);
        }

        RabbitMqBasicConsumer? pendingConsumer = new(
            channel,
            _groupConcurrent,
            OnMessageCallback!,
            _Log,
            _rabbitMqOptions.CustomHeadersBuilder,
            _serviceProvider,
            _OnConsumerCancelledByBroker,
            _envelopeGate,
            _lane,
            _arrivalNames
        );

        try
        {
            if (await _StartConsumingAsync(pendingConsumer, cancellationToken).ConfigureAwait(false))
            {
                pendingConsumer = null;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _ready.TrySetResult();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (ReferenceEquals(_consumer, pendingConsumer))
            {
                pendingConsumer = null;
            }

            return;
        }
        catch (ResourceProvisioningException ex)
        {
            if (ReferenceEquals(_consumer, pendingConsumer))
            {
                pendingConsumer = null;
            }

            _ready.TrySetException(ex);
            throw;
        }
        catch (TimeoutException ex)
        {
            await pendingConsumer!
                .HandleChannelShutdownAsync(
                    null!,
                    new ShutdownEventArgs(
                        ShutdownInitiator.Application,
                        0,
                        ex.Message + "-->" + nameof(_channel.BasicConsumeAsync)
                    )
                )
                .ConfigureAwait(false);
            if (ReferenceEquals(_consumer, pendingConsumer))
            {
                pendingConsumer = null;
            }

            _ready.TrySetException(ex);
            throw;
        }
        catch
        {
            if (ReferenceEquals(_consumer, pendingConsumer))
            {
                pendingConsumer = null;
            }

            throw;
        }
        finally
        {
            pendingConsumer?.Dispose();
        }

        // RabbitMQ pushes deliveries through the consumer callback, so listening only waits until the client stops
        // receiving or the caller stops it.
        await _WaitUntilConsumingLostAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default)
    {
        return new ValueTask(_ready.Task.WaitAsync(cancellationToken));
    }

    public async ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default)
    {
        await _consumer!.BasicAck((ulong)sender!, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default)
    {
        await _consumer!.BasicReject((ulong)sender!, cancellationToken).ConfigureAwait(false);
    }

    // AMQP's reject carries no reason: the dead-lettered copy's x-death header records "rejected", and the reason stays
    // in the core's poison record.
    public async ValueTask DeadLetterAsync(
        object? sender,
        string reason,
        string? description,
        CancellationToken cancellationToken = default
    )
    {
        await _consumer!.BasicDeadLetter((ulong)sender!, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask PauseAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (Volatile.Read(ref _disposed) != 0 || !await _pauseGate.PauseAsync().ConfigureAwait(false))
            {
                return;
            }

            try
            {
                foreach (var (queueName, consumerTag) in _consumerTags.ToArray())
                {
                    await _channel!
                        .BasicCancelAsync(consumerTag, cancellationToken: CancellationToken.None)
                        .ConfigureAwait(false);
                    _consumerTags.Remove(queueName);
                }
            }
            catch (Exception cancellationException)
            {
                try
                {
                    await _ConsumeQueuesAsync(CancellationToken.None).ConfigureAwait(false);
                    await _pauseGate.ResumeAsync().ConfigureAwait(false);
                }
                catch (Exception rollbackException)
                {
                    throw new AggregateException(
                        "RabbitMQ consumer pause failed and the active registrations could not be restored.",
                        cancellationException,
                        rollbackException
                    );
                }

                throw;
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async ValueTask ResumeAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (Volatile.Read(ref _disposed) != 0 || !_pauseGate.IsPaused)
            {
                return;
            }

            // Register while the gate is still paused. If broker registration or caller cancellation
            // fails, _ConsumeQueuesAsync rolls back the partial registration and the gate stays paused.
            if (_consumer is not null)
            {
                await _ConsumeQueuesAsync(cancellationToken).ConfigureAwait(false);
            }

            await _pauseGate.ResumeAsync().ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        return ShutdownAsync(_ShutdownDrainTimeout);
    }

    public async ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        RabbitMqBasicConsumer? consumer;
        lock (_stateLock)
        {
            if (_disposed != 0)
            {
                return;
            }

            _disposed = 1;
            consumer = _consumer;
        }

        var budget = new TransportShutdownBudget(timeout, _timeProvider);
        _pauseGate.Release();
        _ready.TrySetCanceled(CancellationToken.None);

        // Drain in-flight handlers before closing the channel, so a running handler's ack reaches the broker instead of
        // being skipped on a closed channel and redelivered. Bounded so a stuck handler cannot block shutdown; a handler
        // still running past the budget has its ack skipped and the message is redelivered (at-least-once). Deliveries
        // that arrive during the drain are not dispatched and return to the queue when the channel closes.
        if (consumer is not null)
        {
            try
            {
                await consumer.DrainAsync(timeout, _timeProvider).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Handler faults are already surfaced by the consumer; on a drain timeout, log and proceed — shutdown
                // must never block or throw.
                _Log(
                    new LogMessageEventArgs
                    {
                        LogType = MqLogType.ExceptionReceived,
                        Reason = $"Timed out draining in-flight RabbitMQ handlers during shutdown: {ex}",
                    }
                );
            }
        }

        IChannel? channel;
        IConnection? ownedConnection;
        lock (_stateLock)
        {
            consumer = _consumer;
            _consumer = null;
            channel = _channel;
            _channel = null;
            ownedConnection = _ownedConnection;
            _ownedConnection = null;
        }

        // Closing the channel and the connection waits for the broker's answer. A client that never connected has neither.
        if (
            (consumer is not null || channel is not null || ownedConnection is not null)
            && !await budget
                .TryCloseAsync(() => _CloseAsync(consumer, channel, ownedConnection), _LogLateCloseFailure)
                .ConfigureAwait(false)
        )
        {
            _Log(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ExceptionReceived,
                    Reason =
                        "RabbitMQ did not confirm the channel close within the shutdown timeout; it closes in the background, and unacknowledged messages will be redelivered.",
                }
            );
        }
    }

    private async Task _CloseAsync(RabbitMqBasicConsumer? consumer, IChannel? channel, IConnection? ownedConnection)
    {
        consumer?.Dispose();
        channel?.Dispose();

        // A competing client leaves the pool's shared connection open for its other users. An every-instance client
        // closes its own, and the broker deletes the exclusive queue with it.
        if (ownedConnection is not null)
        {
            await _CloseOwnedConnectionAsync(ownedConnection).ConfigureAwait(false);
        }
    }

    private void _LogLateCloseFailure(Exception exception)
    {
        _Log(
            new LogMessageEventArgs
            {
                LogType = MqLogType.ExceptionReceived,
                Reason = $"RabbitMQ consumer failed to close after shutdown stopped waiting for it: {exception}",
            }
        );
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        var connection =
            _kind is ConsumerSubscriptionKind.EveryInstance
                ? null
                : await _connectionChannelPool.GetConnectionAsync(cancellationToken).ConfigureAwait(false);

        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _channel?.IsClosed == false)
            {
                return;
            }

            if (_kind is ConsumerSubscriptionKind.EveryInstance)
            {
                // The exclusive queue died with the channel's connection, so a fresh channel would consume nothing;
                // failing lets the core rebuild the client with a new queue and tell the consumer about the gap.
                if (_channel is not null)
                {
                    throw new BrokerConnectionException(
                        new InvalidOperationException(
                            "The every-instance RabbitMQ consumer lost its connection and must be rebuilt."
                        )
                    );
                }

                // A retry after a failed declare reuses the connection; it has no queue on it yet.
                connection = _ownedConnection;
                if (connection is null)
                {
                    var createdConnection = await _connectionChannelPool
                        .CreateNonRecoveringConnectionAsync(cancellationToken)
                        .ConfigureAwait(false);

                    var disposed = false;
                    lock (_stateLock)
                    {
                        if (_disposed != 0)
                        {
                            disposed = true;
                        }
                        else
                        {
                            _ownedConnection = createdConnection;
                        }
                    }

                    if (disposed)
                    {
                        await _CloseOwnedConnectionAsync(createdConnection).ConfigureAwait(false);
                        return;
                    }

                    connection = createdConnection;
                }
            }

            var channel = await connection!
                .CreateChannelAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (_kind is ConsumerSubscriptionKind.EveryInstance)
            {
                channel.ChannelShutdownAsync += _OnEveryInstanceChannelShutdownAsync;
            }

            try
            {
                if (_provisionsTopology)
                {
                    await RabbitMqQueueTopology
                        .EnsureExchangeAsync(
                            channel,
                            _exchangeName,
                            RabbitMqPhysicalAddress.ExchangeType(_lane),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }

                var disposed = false;
                lock (_stateLock)
                {
                    if (_disposed != 0)
                    {
                        disposed = true;
                    }
                    else
                    {
                        _channel = channel;
                    }
                }

                if (disposed)
                {
                    await channel.DisposeAsync().ConfigureAwait(false);
                    return;
                }

                // An every-instance client declares its queue only when it subscribes, so the topology-only client
                // the core opens to provision message names leaves no queue behind.
                var busQueue = RabbitMqPhysicalAddress.Queue(
                    _connectionChannelPool.HostPrefix,
                    MessageLane.Bus,
                    _subscriptionName,
                    _subscriptionName
                );
                if (
                    _lane == MessageLane.Bus
                    && _kind is ConsumerSubscriptionKind.Competing
                    && !_queueNames.Contains(busQueue, StringComparer.Ordinal)
                )
                {
                    await _EnsureQueueIfProvisioningAsync(channel, busQueue, cancellationToken).ConfigureAwait(false);
                    _queueNames.Add(busQueue);
                }
            }
            catch (TimeoutException ex)
            {
                // RabbitMQ channel timed out during queue/exchange declare; surface to caller so the
                // outer reconnect loop can recover instead of leaving a half-initialized channel.
                await channel.DisposeAsync().ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (ReferenceEquals(_channel, channel))
                    {
                        _channel = null;
                    }
                }

                var args = new LogMessageEventArgs
                {
                    LogType = MqLogType.ConsumerShutdown,
                    Reason = ex.Message + "-->" + nameof(channel.QueueDeclareAsync),
                };

                _Log(args);
                throw;
            }
            catch
            {
                await channel.DisposeAsync().ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (ReferenceEquals(_channel, channel))
                    {
                        _channel = null;
                    }
                }

                throw;
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    // Reads the callback at each event, so the broker consumer sees one attached after it was built, and an event raised
    // before any callback is attached reaches the client's own logger instead of throwing a NullReferenceException.
    private void _Log(LogMessageEventArgs args)
    {
        if (OnLogCallback is { } onLog)
        {
            onLog(args);
            return;
        }

        _logger.ConsumerEventWithoutCallback(args.LogType, args.Reason);
    }

    private async Task<bool> _StartConsumingAsync(RabbitMqBasicConsumer consumer, CancellationToken cancellationToken)
    {
        var owned = false;
        while (true)
        {
            bool waitForResume;
            await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                // Publish the consumer under the same lock as registration so ResumeAsync can safely
                // take ownership when PauseAsync wins the lifecycle race.
                lock (_stateLock)
                {
                    if (_disposed != 0)
                    {
                        return owned;
                    }

                    _consumer = consumer;
                    owned = true;
                }

                if (_pauseGate.IsPaused)
                {
                    waitForResume = true;
                }
                else
                {
                    await _ConsumeQueuesAsync(cancellationToken).ConfigureAwait(false);
                    return owned;
                }
            }
            finally
            {
                _semaphore.Release();
            }

            if (waitForResume)
            {
                _ready.TrySetResult();

                if (_lifecycleCheckpointAsync is not null)
                {
                    await _lifecycleCheckpointAsync(RabbitMqConsumerLifecycleCheckpoint.StartDeferredByPause)
                        .ConfigureAwait(false);
                }

                await _pauseGate.WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);

                if (Volatile.Read(ref _disposed) != 0)
                {
                    return owned;
                }
            }
        }
    }

    private async Task _ConsumeQueuesAsync(CancellationToken cancellationToken)
    {
        List<KeyValuePair<string, string>> registrations = [];

        try
        {
            foreach (var queueName in _queueNames)
            {
                if (_consumerTags.ContainsKey(queueName))
                {
                    continue;
                }

                // The first call that names a shared queue the client never declared: a queue resources provision did not
                // create fails here naming the fix, not as a bare NOT_FOUND.
                var consumerTag = await RabbitMqQueueTopology
                    .RequireAsync("queue", queueName, () =>
                        _channel!.BasicConsumeAsync(queueName, autoAck: false, _consumer!, cancellationToken)
                    )
                    .ConfigureAwait(false);

                _consumerTags.Add(queueName, consumerTag);
                registrations.Add(KeyValuePair.Create(queueName, consumerTag));
            }
        }
        catch (Exception) when (_channel is { IsClosed: true })
        {
            // The broker closed the channel on the refused call, and its consumers went with it: nothing is left to
            // cancel, and the original error (a missing queue, say) stays the one the caller sees.
            foreach (var (queueName, _) in registrations)
            {
                _consumerTags.Remove(queueName);
            }

            throw;
        }
        catch (Exception registrationException)
        {
            List<Exception> rollbackExceptions = [];

            foreach (var (queueName, consumerTag) in registrations)
            {
                try
                {
                    await _channel!
                        .BasicCancelAsync(consumerTag, cancellationToken: CancellationToken.None)
                        .ConfigureAwait(false);
                    _consumerTags.Remove(queueName);
                }
                catch (Exception rollbackException)
                {
                    rollbackExceptions.Add(rollbackException);
                }
            }

            if (rollbackExceptions.Count > 0)
            {
                throw new AggregateException(
                    "RabbitMQ consumer registration failed and its partial registrations could not be cancelled.",
                    [registrationException, .. rollbackExceptions]
                );
            }

            throw;
        }
    }

    private async Task _SubscribeEveryInstanceAsync(
        IEnumerable<string> messageNames,
        CancellationToken cancellationToken
    )
    {
        var subscriptions = messageNames
            .Select(messageName =>
            {
                RabbitMqValidation.ValidateMessageName(messageName);
                return (
                    MessageName: messageName,
                    RoutingKey: RabbitMqPhysicalAddress.RoutingKey(MessageLane.Bus, messageName)
                );
            })
            .ToArray();

        await ConnectAsync(cancellationToken).ConfigureAwait(false);

        if (Volatile.Read(ref _disposed) != 0 || _channel is not { } channel)
        {
            return;
        }

        if (_queueNames.Count == 0)
        {
            var declared = await channel
                .QueueDeclareAsync(
                    queue: string.Empty,
                    durable: false,
                    exclusive: true,
                    autoDelete: false,
                    arguments: BuildEveryInstanceQueueArguments(),
                    cancellationToken: cancellationToken
                )
                .ConfigureAwait(false);

            _queueNames.Add(declared.QueueName);
        }

        foreach (var (messageName, routingKey) in subscriptions)
        {
            _arrivalNames[routingKey] = messageName;

            // The queue was declared just above, so a NOT_FOUND here is the shared exchange, which only resources
            // provision creates: fail naming that step, as a missing shared queue does.
            await RabbitMqQueueTopology
                .RequireAsync("exchange", _exchangeName, () =>
                    channel.QueueBindAsync(
                        _queueNames[0],
                        _exchangeName,
                        routingKey,
                        cancellationToken: cancellationToken
                    )
                )
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// How long an every-instance queue keeps a message nobody has taken. A fixed minute, not the competing queues'
    /// <see cref="RabbitMqMessagingOptions.QueueArgumentsOptions.MessageLifetime"/>: a queue that stalls or stays paused
    /// would otherwise hand the process days-old per-process state when it resumes.
    /// </summary>
    internal static readonly TimeSpan EveryInstanceMessageTtl = TimeSpan.FromSeconds(60);

    /// <summary>The arguments of an every-instance client's server-named queue.</summary>
    /// <remarks>
    /// The queue is exclusive to the client's own connection, so the broker deletes it when the connection closes or
    /// the process dies. It is deliberately not auto-delete: pausing cancels the queue's only consumer, and an
    /// auto-delete queue would disappear then and fail the resume. Nothing carries over from
    /// <see cref="RabbitMqMessagingOptions.QueueArguments"/>: quorum and stream queue types cannot be exclusive, and the
    /// message TTL is <see cref="EveryInstanceMessageTtl"/>.
    /// </remarks>
    internal static Dictionary<string, object?> BuildEveryInstanceQueueArguments()
    {
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            { "x-message-ttl", (int)EveryInstanceMessageTtl.TotalMilliseconds },
        };
    }

    private async Task _WaitUntilConsumingLostAsync(CancellationToken cancellationToken)
    {
        string reason;
        try
        {
            reason = await _consumingLost.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        // The listener fails so the core marks the subscription failed and rebuilds the client.
        if (_kind is ConsumerSubscriptionKind.EveryInstance)
        {
            // Its connection does not recover on its own, and its exclusive queue went with it.
            throw new BrokerConnectionException(
                new InvalidOperationException($"The every-instance RabbitMQ consumer stopped receiving: {reason}")
            );
        }

        // Not a BrokerConnectionException: the broker answered, so this is no outage. A broker cancel cannot say whether
        // the queue was deleted or its node went away. The broker answers the rebuild's consume with NOT_FOUND in both
        // cases, so the rebuild fails with ResourceProvisioningException naming 'resources provision' until the queue
        // is provisioned again or its node returns.
        throw new InvalidOperationException(
            $"The RabbitMQ consumer of subscription '{_subscriptionName}' stopped receiving: {reason}."
        );
    }

    // The channel stays open when the broker cancels the consumer, so without this the listener would wait forever on a
    // queue that no longer exists instead of failing for the core to rebuild it. The client's own cancel, on a pause,
    // is answered with basic.cancel-ok and never reaches this.
    private void _OnConsumerCancelledByBroker(string consumerTag)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            _consumingLost.TrySetResult(
                $"the broker cancelled consumer '{consumerTag}', as it does when its queue is deleted or the node holding it becomes unavailable"
            );
        }
    }

    private Task _OnEveryInstanceChannelShutdownAsync(object sender, ShutdownEventArgs reason)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            _consumingLost.TrySetResult($"the channel shut down: {reason.ReplyText}");
        }

        return Task.CompletedTask;
    }

    private async Task _CloseOwnedConnectionAsync(IConnection connection)
    {
        try
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The connection is already gone, and the broker dropped the exclusive queue with it.
            _Log(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ExceptionReceived,
                    Reason = $"Closing the every-instance RabbitMQ connection failed: {ex}",
                }
            );
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private string _GetQueueName(string messageName)
    {
        return GetQueueName(_subscriptionName, messageName, _lane, _connectionChannelPool.HostPrefix);
    }

    internal static string GetQueueName(
        string subscriptionName,
        string messageName,
        MessageLane lane,
        string hostPrefix = ""
    )
    {
        return RabbitMqPhysicalAddress.Queue(hostPrefix, lane, subscriptionName, messageName);
    }

    // Bindings go with SubscribeAsync, which knows the routing keys; the declare here only creates the queue. A shared
    // queue is left alone: the topology warm-up checks it once per host, and consuming it proves it exists.
    private Task _EnsureQueueIfProvisioningAsync(
        IChannel channel,
        string queueName,
        CancellationToken cancellationToken
    )
    {
        return _provisionsTopology
            ? RabbitMqQueueTopology.EnsureQueueAsync(
                channel,
                _rabbitMqOptions,
                _exchangeName,
                queueName,
                routingKey: null,
                cancellationToken,
                _singleActiveConsumer
            )
            : Task.CompletedTask;
    }
}

internal static partial class RabbitMqConsumerClientLog
{
    [LoggerMessage(
        EventId = 3015,
        Level = LogLevel.Warning,
        Message = "RabbitMQ consumer reported {LogType} before a log callback was attached: {Reason}"
    )]
    internal static partial void ConsumerEventWithoutCallback(this ILogger logger, MqLogType logType, string? reason);
}

internal enum RabbitMqConsumerLifecycleCheckpoint
{
    BeforeStartLock = 0,
    StartDeferredByPause = 1,
}
