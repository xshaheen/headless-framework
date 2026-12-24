// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using Confluent.Kafka;
using Headless.Checks;
using Headless.Messaging.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Kafka;

internal sealed class KafkaConsumerClient : IConsumerClient
{
    // Bounded drain budget on shutdown, matching the other transports. A handler still running past it never stores
    // its offset, so Kafka redelivers that record to the next owner of the partition (at-least-once).
    private static readonly TimeSpan _ShutdownDrainTimeout = TimeSpan.FromSeconds(30);

    // How long a revoke waits for in-flight handlers on the partitions it takes away. The group waits for this member
    // up to max.poll.interval.ms (five minutes by default), so a bounded wait well under that keeps the rebalance
    // alive; a handler still running past it loses its offset and the new owner redelivers the record.
    private static readonly TimeSpan _RevokeDrainTimeout = TimeSpan.FromSeconds(30);

    private readonly string _groupId;

    // Guards offset tracking, partition ownership, and the consumer reference. Never held across Consume, so a
    // handler can store its offset while the poll thread blocks in a rebalance callback waiting for that handler.
    private readonly Lock _lock = new();

    // Serializes Consume with Close and Dispose, which librdkafka does not allow to run concurrently. Rebalance
    // callbacks run inside Consume and Close, so they always execute while this lock is held.
    private readonly Lock _consumeLock = new();
    private readonly KafkaMessagingOptions _kafkaOptions;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // How many handlers may run at once. Every record runs off the poll loop, so the loop keeps calling Consume while
    // handlers run, and max.poll.interval.ms never counts a handler's duration.
    private readonly int _concurrency;

    // The handlers running now, guarded by _lock. A record that finds every slot busy is sought back and the assignment
    // paused until a handler finishes, instead of the poll loop waiting for a slot.
    private int _handlersInFlight;
    private readonly IServiceProvider _serviceProvider;
    private readonly KafkaConsumerConfig? _consumerConfig;
    private readonly Func<ConsumerConfig, IConsumer<string, byte[]>> _consumerFactory;
    private readonly Func<AdminClientConfig, IAdminClient> _adminClientFactory;

    // Whether this client creates the topics it subscribes to: only for a subscription added at run time.
    private readonly bool _provisionsTopology;
    private readonly KafkaOffsetCommitTracker _offsetCommitTracker = new();
    private readonly HashSet<TopicPartition> _ownedPartitions = [];

    // Kafka keeps no delivery count, so the client counts the records the transport itself failed. Every pause reason (the
    // circuit, busy handler slots, and a failed record's redelivery delay) lives in _partitionPauses. Both are guarded by
    // _lock.
    private readonly KafkaDeliveryBudget _deliveryBudget = new();
    private readonly KafkaPartitionPauses _partitionPauses;
    private readonly KafkaConsumerLagTracker _lagTracker;
    private readonly TransportEnvelopeGate _envelopeGate;
    private readonly ILogger _logger;

    // The concrete topics this client subscribed, each mapped to the message name it was derived from, so a record on
    // one of them belongs to that message even when a foreign producer sent no Headless headers. Replaced, never
    // mutated, so the handler threads read it without the lock.
    private volatile FrozenDictionary<string, string> _arrivalNames = FrozenDictionary<string, string>.Empty;

    // Every dispatched delivery, keyed by its handler task, so shutdown and a revoke can wait for the ones they affect.
    private readonly InFlightHandlerTracker _inFlightHandlers = new();

    // The first failure of a background handler to settle its record, rethrown by the poll loop.
    private ExceptionDispatchInfo? _handlerFailure;

    // The missing-topic fault librdkafka reported for a topic this client subscribed by name, rethrown by the poll loop.
    // A topic deleted while the client listens raises no ConsumeException: librdkafka keeps the partition assigned and
    // reports the loss only through the error handler, so without this the listener would idle forever.
    private Exception? _topicFault;
    private bool _hasPartitionAssignment;

    // volatile is required: Connect performs double-checked locking on this field. Without volatile a reader could
    // observe a non-null reference whose publication has not yet been flushed by the writer.
    private volatile IConsumer<string, byte[]>? _consumerClient;
    private int _disposed;

    public KafkaConsumerClient(
        string subscriptionName,
        byte groupConcurrent,
        IOptions<KafkaMessagingOptions> options,
        IServiceProvider serviceProvider,
        KafkaConsumerConfig? consumerConfig = null,
        Func<ConsumerConfig, IConsumer<string, byte[]>>? consumerFactory = null,
        Func<AdminClientConfig, IAdminClient>? adminClientFactory = null,
        bool provisionsTopology = false
    )
    {
        _kafkaOptions = Argument.IsNotNull(options.Value);
        _groupId = GroupId(subscriptionName, _kafkaOptions.HostPrefix);
        _concurrency = Math.Max((int)groupConcurrent, 1);

        _serviceProvider = serviceProvider;
        _envelopeGate = serviceProvider.GetService<TransportEnvelopeGate>() ?? TransportEnvelopeGate.Strict;
        _logger = serviceProvider.GetService<ILogger<KafkaConsumerClient>>()
            ?? NullLogger<KafkaConsumerClient>.Instance;
        _consumerConfig = consumerConfig;
        _consumerFactory = consumerFactory ?? _BuildConsumer;
        _adminClientFactory = adminClientFactory ?? KafkaTopics.BuildAdminClient;
        _provisionsTopology = provisionsTopology;

        // The redelivery delay waits for a failing dependency, so it runs on the messaging back-off clock: real time
        // unless a test host registers a clock it steps.
        _partitionPauses = new KafkaPartitionPauses(
            serviceProvider is IKeyedServiceProvider keyed
            && keyed.GetKeyedService(typeof(TimeProvider), MessagingOptions.BackoffClockServiceKey)
                is TimeProvider clock
                ? clock
                : TimeProvider.System
        );

        // Lag is reported under the group the consumer actually joins, which MainConfig may override.
        _lagTracker = new KafkaConsumerLagTracker(
            _kafkaOptions.MainConfig.GetValueOrDefault("group.id") is { Length: > 0 } configuredGroupId
                ? configuredGroupId
                : _groupId,
            serviceProvider.GetService<KafkaConsumerLagMetrics>()
        );
    }

    /// <summary>Returns the consumer group of a Queue subscription, which is named after its message.</summary>
    internal static string GroupId(string subscriptionName, string hostPrefix = "") =>
        KafkaPhysicalAddress.GroupId(hostPrefix, subscriptionName);

    public Func<TransportMessage, object?, Task>? OnMessageCallback { get; set; }

    public Action<LogMessageEventArgs>? OnLogCallback { get; set; }

    public void AttachCallbacks(Func<TransportMessage, object?, Task>? onMessage, Action<LogMessageEventArgs>? onLog)
    {
        OnMessageCallback = onMessage;
        OnLogCallback = onLog;
    }

    public BrokerAddress BrokerAddress => new("kafka", BrokerAddressDisplay.FormatMany(_kafkaOptions.Servers));

    public async ValueTask<ICollection<string>> FetchMessageNamesAsync(
        IEnumerable<string> messageNames,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(messageNames);

        var normalizedTopics = new List<string>();
        var concreteTopicsToCreate = new List<string>();

        foreach (var topicName in messageNames)
        {
            if (topicName.Contains('*', StringComparison.Ordinal) || topicName.Contains('#', StringComparison.Ordinal))
            {
                normalizedTopics.Add(
                    KafkaPhysicalAddress.TopicPattern(
                        _kafkaOptions.HostPrefix,
                        TransportNaming.WildcardToRegex(topicName)
                    )
                );
                continue;
            }

            // The core subscribes with the names returned here, so a concrete name stays the message name and
            // SubscribeAsync maps it to its topic.
            normalizedTopics.Add(topicName);
            concreteTopicsToCreate.Add(KafkaPhysicalAddress.Topic(_kafkaOptions.HostPrefix, topicName));
        }

        // Shared topics are the deployment's, created by resources provision. Only a subscription an
        // IRuntimeSubscriber added, which no deploy step knows about, creates its own.
        if (_provisionsTopology && concreteTopicsToCreate.Count > 0)
        {
            try
            {
                using var adminClient = _adminClientFactory(
                    new AdminClientConfig(_kafkaOptions.MainConfig) { BootstrapServers = _kafkaOptions.Servers }
                );

                await KafkaTopics
                    .CreateAsync(adminClient, concreteTopicsToCreate, _kafkaOptions.TopicOptions, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                var logArgs = new LogMessageEventArgs
                {
                    LogType = MqLogType.ConsumeError,
                    Reason = "An error was encountered when creating the topics of a runtime subscription! -->" + e,
                };
                _Log(logArgs);
            }
        }

        return normalizedTopics;
    }

    public ValueTask SubscribeAsync(IEnumerable<string> topics, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(topics);
        cancellationToken.ThrowIfCancellationRequested();

        // librdkafka reads a subscription that starts with '^' as a pattern, already built for this host's prefix; only
        // the others name one message, and they map to its topic.
        var arrivalNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var topicList = new List<string>();
        foreach (var name in topics)
        {
            if (name.StartsWith('^'))
            {
                topicList.Add(name);
                continue;
            }

            var topic = KafkaPhysicalAddress.Topic(_kafkaOptions.HostPrefix, name);
            topicList.Add(topic);
            arrivalNames.TryAdd(topic, name);
        }

        Connect();

        // ReSharper disable once InconsistentlySynchronizedField -- volatile read after Connect guarantees the instance is published.
        _consumerClient!.Subscribe(topicList);

        _arrivalNames = arrivalNames.ToFrozenDictionary(StringComparer.Ordinal);

        return ValueTask.CompletedTask;
    }

    public async ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        // The poll loop is drained with the handlers, so shutdown closes the consumer only after the loop stopped
        // dispatching: a record the loop already took past its shutdown check still gets its handler tracked and
        // waited for. Untagged, so a revoke's drain, which runs on this loop's thread inside Consume, never waits for it.
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_inFlightHandlers.TryTrack(listening.Task))
        {
            return;
        }

        try
        {
            await _PollAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            listening.TrySetResult();
        }
    }

    private async Task _PollAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        Connect();
        var readyReported = false;

        // Consume blocks, so it runs on its own thread; the async loop awaits it and holds no pool thread while idle.
        using var pollThread = new KafkaPollThread($"kafka-poll-{_groupId}");

        // Built once: the loop polls once per record, so a lambda inside it would allocate a closure per record.
#pragma warning disable IDE0039 // Fix makes code worse: a local function becomes a new delegate each time the loop passes it.
        Func<ConsumeResult<string, byte[]>?> poll = () =>
        {
            lock (_consumeLock)
            {
                return _consumerClient?.Consume(timeout);
            }
        };
#pragma warning restore IDE0039

        // The loop keeps calling Consume while paused instead of waiting at the pause gate: librdkafka counts
        // max.poll.interval.ms between Consume calls whether or not the partitions are paused, so a pause longer than
        // that would make the member leave its group. Paused partitions fetch nothing, Consume still serves rebalance
        // callbacks, and a record that arrives anyway is rewound below.
        while (!cancellationToken.IsCancellationRequested)
        {
            // A handler left its record unsettled. Failing the listener makes the consumer register rebuild the client,
            // which reads again from the last committed offset.
            Volatile.Read(ref _handlerFailure)?.Throw();

            // A subscribed topic was deleted: fail the listener as a missing topic at subscribe time does, so the
            // consumer register rebuilds the subscription once the deployment restores the topic.
            if (Volatile.Read(ref _topicFault) is { } topicFault)
            {
                throw topicFault;
            }

            _ResumeDueRedeliveries();

            ConsumeResult<string, byte[]>? consumerResult;

            try
            {
                var polled = await pollThread.PollAsync(poll).ConfigureAwait(false);

                // A null consumer means shutdown closed it; a null result is an empty poll. Only the former ends the loop.
                if (_consumerClient is null)
                {
                    return;
                }

                consumerResult = polled;

                if (Volatile.Read(ref _disposed) != 0)
                {
                    // Shutdown started while Consume was blocked: leave the record unstored so the next owner of
                    // the partition receives it.
                    return;
                }

                if (!readyReported)
                {
                    readyReported = true;
                    _ready.TrySetResult();
                }

                if (consumerResult == null)
                {
                    continue;
                }

                if (consumerResult.IsPartitionEOF)
                {
                    // The marker is not dispatched to a handler, so its offset never reaches
                    // CommitAsync. The concurrent-mode watermark still has to account for it or it
                    // stops at the first one and the partition is never committed again.
                    _ObserveUndispatched(consumerResult);

                    continue;
                }

                var admission = _Admit(consumerResult, out var delivery);

                if (admission is Admission.Tombstone)
                {
                    OnLogCallback?.Invoke(
                        new LogMessageEventArgs
                        {
                            LogType = MqLogType.ConsumeError,
                            Reason = "Kafka record had a null transport value and was terminally committed.",
                        }
                    );
                    _ObserveUndispatched(consumerResult);
                    continue;
                }

                if (admission is not Admission.Dispatch)
                {
                    continue;
                }

                // Every handler runs off the poll loop, the only one at concurrency 1 included, so the loop calls Consume
                // again at once and a handler of any duration never counts toward max.poll.interval.ms. At concurrency 1
                // the next record still waits for this one to settle, because it finds no free slot.
                var handlerTask = Task.Run(
                    async () =>
                    {
                        try
                        {
                            await _ConsumeAsync(delivery!).ConfigureAwait(false);
                        }
                        catch (Exception e)
                        {
                            Interlocked.CompareExchange(
                                ref _handlerFailure,
                                ExceptionDispatchInfo.Capture(e),
                                comparand: null
                            );

                            throw;
                        }
                        finally
                        {
                            _ReleaseSlot();
                        }
                    },
                    CancellationToken.None
                );

                _inFlightHandlers.Track(handlerTask, consumerResult.TopicPartition);
                _ObserveBackgroundHandler(handlerTask);
            }
            catch (ConsumeException e) when (_kafkaOptions.RetriableErrorCodes.Contains((int)e.Error.Code))
            {
                var logArgs = new LogMessageEventArgs
                {
                    LogType = MqLogType.ConsumeRetries,
                    Reason = e.Error.ToString(),
                };
                _Log(logArgs);

                continue;
            }
            catch (ConsumeException e) when (e.Error.Code is ErrorCode.UnknownTopicOrPart)
            {
                // A reachable broker without a subscribed topic is a deployment fault, as for every provisioned
                // transport: fail the listener naming the deploy step. Librdkafka names the topic in the reason.
                throw KafkaTopics.MissingTopic($"subscribed by group '{_groupId}'", e.Error.Reason, e);
            }
        }
        // ReSharper disable once FunctionNeverReturns
    }

    public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default)
    {
        return new ValueTask(_ready.Task.WaitAsync(cancellationToken));
    }

    public ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default)
    {
        // ReSharper disable once InconsistentlySynchronizedField -- volatile read; null-check fast path.
        if (!_TryGetDelivery(sender, out var delivery))
        {
            return ValueTask.CompletedTask;
        }

        lock (_lock)
        {
            var consumerClient = _consumerClient;

            if (consumerClient is null)
            {
                return ValueTask.CompletedTask;
            }

            if (!_OwnsPartition(delivery.ConsumerResult.TopicPartition))
            {
                return ValueTask.CompletedTask;
            }

            // Only stores the offset: the background auto-commit sends it to the broker, and a revoke or shutdown
            // commits it synchronously, so a handler never waits on a commit round trip.
            var consumerResult = delivery.ConsumerResult;
            _deliveryBudget.Forget(consumerResult.TopicPartition, consumerResult.Offset.Value);

            if (delivery.IsTracked)
            {
                _StoreOffsets(consumerClient, _offsetCommitTracker.MarkCommitted(delivery));
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default)
    {
        // ReSharper disable once InconsistentlySynchronizedField -- volatile read; null-check fast path.
        if (!_TryGetDelivery(sender, out var delivery))
        {
            return ValueTask.CompletedTask;
        }

        lock (_lock)
        {
            var consumerClient = _consumerClient;

            if (consumerClient is null)
            {
                return ValueTask.CompletedTask;
            }

            if (!_OwnsPartition(delivery.ConsumerResult.TopicPartition))
            {
                return ValueTask.CompletedTask;
            }

            if (delivery.IsTracked && !_offsetCommitTracker.MarkRejected(delivery))
            {
                return ValueTask.CompletedTask;
            }

            try
            {
                consumerClient.Seek(delivery.ConsumerResult.TopicPartitionOffset);
            }
            catch (KafkaException e)
            {
                // The tracker already waits for a replay this seek never started, and on a partition that receives
                // nothing more no later record arrives to repair it. Failing the listener rebuilds the client, which
                // reads again from the last committed offset, at or below the rejected record.
                Interlocked.CompareExchange(ref _handlerFailure, ExceptionDispatchInfo.Capture(e), comparand: null);

                throw;
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask PauseAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return ValueTask.CompletedTask;
        }

        lock (_lock)
        {
            if (_partitionPauses.OpenCircuit() && _consumerClient is { } consumerClient)
            {
                consumerClient.Pause(consumerClient.Assignment);
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask ResumeAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return ValueTask.CompletedTask;
        }

        lock (_lock)
        {
            // A partition still waiting to redeliver a failed record stays paused until its own delay ends, and every
            // partition stays paused while all handler slots are busy.
            if (_partitionPauses.CloseCircuit() && _consumerClient is { } consumerClient)
            {
                consumerClient.Resume(_partitionPauses.Resumable(consumerClient.Assignment));
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        return ShutdownAsync(_ShutdownDrainTimeout);
    }

    public async ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var budget = new TransportShutdownBudget(timeout, TimeProvider.System);
        _ready.TrySetCanceled(CancellationToken.None);

        // Drain in-flight handlers while the consumer is still open, so each one can store its offset and the final
        // commit below includes it. Bounded so a stuck handler cannot block shutdown; one still running past the
        // budget never stores its offset, and Kafka redelivers the record (at-least-once).
        try
        {
            await _inFlightHandlers.DrainAsync(timeout, TimeProvider.System).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Handler faults are already surfaced by _ObserveBackgroundHandler; on a drain timeout or fault,
            // log and proceed, because disposal must never block or throw.
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ExceptionReceived,
                    Reason = $"Timed out or faulted draining in-flight Kafka handlers during shutdown: {ex}",
                }
            );
        }

        IConsumer<string, byte[]>? consumerClient;
        lock (_lock)
        {
            consumerClient = _consumerClient;
            _consumerClient = null;
        }

        // Before the close, so a close that outlives the budget does not keep reporting this consumer's lag.
        _lagTracker.Dispose();

        // Close leaves the consumer group, and with cooperative-sticky assignment it first waits for a rebalance in
        // progress to finish, so it can take far longer than the drain left.
        if (!await budget.TryCloseAsync(() => _CloseAsync(consumerClient), _LogLateCloseFailure).ConfigureAwait(false))
        {
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ExceptionReceived,
                    Reason =
                        "Kafka consumer did not leave its group within the shutdown timeout; it closes in the background, and uncommitted records will be redelivered.",
                }
            );
        }
    }

    private Task _CloseAsync(IConsumer<string, byte[]>? consumerClient)
    {
        if (consumerClient is not null)
        {
            // Waits for the poll loop to leave Consume, which librdkafka does not allow to overlap Close.
            lock (_consumeLock)
            {
                try
                {
                    // With auto-commit on, Close commits the stored offsets synchronously before it leaves the group,
                    // so the drained handlers' final watermark reaches the broker without a second commit round trip.
                    consumerClient.Close();
                }
                catch (Exception e)
                {
                    // Dispose still releases native resources. Records past the last successful commit are
                    // redelivered to the next owner (at-least-once).
                    OnLogCallback?.Invoke(
                        new LogMessageEventArgs
                        {
                            LogType = MqLogType.ConsumeError,
                            Reason = $"Kafka consumer close failed; uncommitted records will be redelivered: {e}",
                        }
                    );
                }

                consumerClient.Dispose();
            }
        }

        return Task.CompletedTask;
    }

    private void _LogLateCloseFailure(Exception exception)
    {
        OnLogCallback?.Invoke(
            new LogMessageEventArgs
            {
                LogType = MqLogType.ExceptionReceived,
                Reason = $"Kafka consumer failed to close after shutdown stopped waiting for it: {exception}",
            }
        );
    }

    public void Connect()
    {
        // ReSharper disable once InconsistentlySynchronizedField -- double-checked locking; field is volatile.
        if (_consumerClient != null)
        {
            return;
        }

        lock (_lock)
        {
            // A disposed client must not reopen a consumer that shutdown would never close.
            if (_consumerClient == null && Volatile.Read(ref _disposed) == 0)
            {
                _consumerClient = _consumerFactory(BuildConfig(_kafkaOptions, _groupId, _consumerConfig));
            }
        }
    }

    /// <summary>Builds the consumer configuration for the consumer group <paramref name="groupId"/>.</summary>
    internal static ConsumerConfig BuildConfig(
        KafkaMessagingOptions options,
        string groupId,
        KafkaConsumerConfig? consumerConfig
    )
    {
        var config = new ConsumerConfig(new Dictionary<string, string>(options.MainConfig, StringComparer.Ordinal));
        config.BootstrapServers ??= options.Servers;
        config.GroupId ??= groupId;
        config.AutoOffsetReset ??= AutoOffsetReset.Earliest;
        config.IsolationLevel ??= consumerConfig?.IsolationLevel;
        // A subscribe must not create shared topics: resources provision does. An explicit MainConfig value stays.
        config.AllowAutoCreateTopics ??= false;
        config.LogConnectionClose ??= false;

        // Incremental rebalancing: a member joining or leaving moves only the partitions that change owner, instead
        // of revoking every partition from every member and stopping the whole group while it reassigns them.
        config.PartitionAssignmentStrategy ??= PartitionAssignmentStrategy.CooperativeSticky;

        // The transport owns offset commits, so MainConfig cannot override these. An offset is stored only after its
        // handler settles (at-least-once) and the background auto-commit sends the stored offsets to the broker; a
        // revoke and shutdown commit them synchronously.
        config.EnableAutoOffsetStore = false;
        config.EnableAutoCommit = true;

        return config;
    }

    /// <summary>
    /// Decides what the poll loop does with a record, in one step under the lock a finishing handler takes to free its
    /// slot, so a slot freed between the check and the pause is never missed. A record is dispatched only when nothing
    /// pauses its partition and a handler slot is free; otherwise it is sought back and its partition paused, and the
    /// loop keeps calling Consume until the reason ends.
    /// </summary>
    private Admission _Admit(ConsumeResult<string, byte[]> consumerResult, out KafkaDelivery? delivery)
    {
        delivery = null;
        var partition = consumerResult.TopicPartition;

        lock (_lock)
        {
            var consumerClient = _consumerClient;

            if (consumerClient is null)
            {
                return Admission.Skipped;
            }

            // A handler's reject sought this partition back below the record, and the replay has not arrived. The
            // record may have left the fetch queue before that seek, so dispatching it, or seeking to it, would run it
            // ahead of the rejected record or skip that record. Seeking back to the replay start instead is safe either
            // way; a record above it that still comes after this seek proves the rejected record no longer exists.
            if (_offsetCommitTracker.FenceReplay(partition, consumerResult.Offset.Value) is { } replayFrom)
            {
                if (_OwnsPartition(partition))
                {
                    consumerClient.Seek(new TopicPartitionOffset(partition, new Offset(replayFrom)));
                }

                return Admission.Skipped;
            }

            // PauseAsync does not wait for a Consume already in progress, and a partition assigned during a pause is
            // not paused, so a record can still arrive; so can one fetched before a redelivery hold paused its
            // partition. Rewind to it instead of dispatching it; the poll resumes there.
            if (_partitionPauses.IsPaused(partition))
            {
                _RewindUndispatched(consumerClient, consumerResult, pauseAssignment: false);

                return Admission.Skipped;
            }

            if (consumerResult.Message.Value is null)
            {
                return Admission.Tombstone;
            }

            if (_handlersInFlight >= _concurrency)
            {
                // Backpressure: every slot is busy. Waiting here for a slot would stop the Consume calls that keep this
                // member in its group, so the record goes back and the assignment pauses until a handler finishes.
                _RewindUndispatched(
                    consumerClient,
                    consumerResult,
                    pauseAssignment: _partitionPauses.StartBackpressure()
                );

                return Admission.Skipped;
            }

            _handlersInFlight++;
            delivery = _offsetCommitTracker.Track(consumerResult);

            return Admission.Dispatch;
        }
    }

    private void _ReleaseSlot()
    {
        lock (_lock)
        {
            _handlersInFlight--;

            // Resumes only what no other reason still pauses: an open circuit keeps the whole assignment paused, and a
            // redelivery hold keeps its own partition paused.
            if (!_partitionPauses.EndBackpressure() || _consumerClient is not { } consumerClient)
            {
                return;
            }

            try
            {
                consumerClient.Resume(_partitionPauses.Resumable(consumerClient.Assignment));
            }
            catch (KafkaException e)
            {
                // Nothing else would resume the assignment, so the listener fails and the consumer register rebuilds
                // the client, which reads again from the last committed offset.
                Interlocked.CompareExchange(ref _handlerFailure, ExceptionDispatchInfo.Capture(e), comparand: null);
            }
        }
    }

    private void _ObserveUndispatched(ConsumeResult<string, byte[]> consumerResult)
    {
        lock (_lock)
        {
            var consumerClient = _consumerClient;

            if (consumerClient is null || !_OwnsPartition(consumerResult.TopicPartition))
            {
                return;
            }

            _StoreOffsets(consumerClient, _offsetCommitTracker.MarkObserved(consumerResult));
        }
    }

    /// <summary>
    /// Seeks a record the poll loop will not dispatch back, and pauses its partition, or the whole assignment when
    /// <paramref name="pauseAssignment"/> is set, so the loop does not fetch and rewind the same record on every poll.
    /// Runs under <c>_lock</c>, which every resume takes, so a resume that already ran is never undone.
    /// </summary>
    private void _RewindUndispatched(
        IConsumer<string, byte[]> consumerClient,
        ConsumeResult<string, byte[]> consumerResult,
        bool pauseAssignment
    )
    {
        var partition = consumerResult.TopicPartition;

        if (!_OwnsPartition(partition))
        {
            return;
        }

        // A held partition was already sought back to its failed record, which is at or below any record fetched
        // before the hold paused it; seeking to this record would skip the failed one and every record between.
        if (!_partitionPauses.IsHeld(partition))
        {
            consumerClient.Seek(consumerResult.TopicPartitionOffset);
        }

        // A partition assigned during a pause starts unpaused, so its first record pauses it here.
        consumerClient.Pause(pauseAssignment ? consumerClient.Assignment : [partition]);
    }

    // Runs on the poll loop, which keeps calling Consume while partitions are paused, so a hold ends within one poll
    // timeout of its delay. While the circuit is open or every handler slot is busy the partition stays paused, and the
    // resume that ends that reason takes it.
    private void _ResumeDueRedeliveries()
    {
        lock (_lock)
        {
            var due = _partitionPauses.ReleaseDue();
            if (due.Count > 0)
            {
                _consumerClient?.Resume(due);
            }
        }
    }

    /// <summary>
    /// Handles a record the transport itself failed, before the core took it in: a custom headers builder or a message
    /// callback that threw. Below the delivery budget, it seeks back and pauses only the record's partition for the
    /// redelivery delay; the poll loop keeps running, and no handler slot waits. Once the record has failed
    /// <see cref="KafkaMessagingOptions.MaxDeliveryCount"/> times, it is committed as a handled record is, which never
    /// moves the commit past a lower record still in flight. A core reject never comes through here: it describes the
    /// consumer's state, such as a store outage, not the record, and a record past the budget is skipped for good.
    /// </summary>
    private async Task _RedeliverOrGiveUpAsync(KafkaDelivery delivery, string failure)
    {
        var consumerResult = delivery.ConsumerResult;
        var partition = consumerResult.TopicPartition;
        int failures;
        TimeSpan? redeliveryDelay = null;

        lock (_lock)
        {
            var consumerClient = _consumerClient;

            if (consumerClient is null || !_OwnsPartition(partition))
            {
                return;
            }

            // A copy the tracker no longer holds is settled by its replay, which is counted when it fails in turn.
            if (delivery.IsTracked && !_offsetCommitTracker.Holds(delivery))
            {
                return;
            }

            failures = _deliveryBudget.RecordFailure(partition, consumerResult.Offset.Value);

            if (_kafkaOptions.MaxDeliveryCount is not { } maxDeliveryCount || failures < maxDeliveryCount)
            {
                redeliveryDelay = RedeliveryBackoff.RedeliveryDelay(failures, Random.Shared);

                // The tracker says no seek is needed when an earlier seek back to a lower offset already replays it.
                if (!delivery.IsTracked || _offsetCommitTracker.MarkRejected(delivery))
                {
                    // Paused before the seek, so the poll thread cannot fetch the record again in between.
                    _partitionPauses.HoldForRedelivery(partition, redeliveryDelay.Value);
                    consumerClient.Pause([partition]);
                    consumerClient.Seek(consumerResult.TopicPartitionOffset);
                }
            }
        }

        var attempts = failures.ToString(CultureInfo.InvariantCulture);

        if (redeliveryDelay is { } delay)
        {
            _Log(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ConsumeError,
                    Reason =
                        $"{failure}; the record at {consumerResult.TopicPartitionOffset} failed {attempts} times and is redelivered after {delay}.",
                }
            );

            return;
        }

        await CommitAsync(delivery).ConfigureAwait(false);

        _Log(
            new LogMessageEventArgs
            {
                LogType = MqLogType.ConsumeError,
                Reason =
                    $"{failure}; the record at {consumerResult.TopicPartitionOffset} failed {attempts} times, reaching MaxDeliveryCount, so its offset was committed without a handler running.",
            }
        );
    }

    private static void _StoreOffsets(IConsumer<string, byte[]> consumerClient, List<TopicPartitionOffset> offsets)
    {
        foreach (var offset in offsets)
        {
            try
            {
                consumerClient.StoreOffset(offset);
            }
            catch (KafkaException e) when (e.Error.Code is ErrorCode.Local_State)
            {
                // librdkafka refuses to store an offset for a partition this member no longer holds. The new owner
                // reads from the last committed offset and redelivers the record (at-least-once).
            }
        }
    }

    private void _CommitStoredOffsets(IConsumer<string, byte[]> consumerClient)
    {
        try
        {
            consumerClient.Commit();
        }
        catch (KafkaException e) when (e.Error.Code is ErrorCode.Local_NoOffset)
        {
            // Nothing stored since the last commit.
        }
        catch (KafkaException e)
        {
            // The records past the last successful commit are redelivered to the next owner (at-least-once).
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ConsumeError,
                    Reason = $"Kafka offset commit failed; uncommitted records will be redelivered: {e.Error}",
                }
            );
        }
    }

    private async Task _ConsumeAsync(KafkaDelivery delivery)
    {
        var consumerResult = delivery.ConsumerResult;
        Dictionary<string, string?> headers;
        try
        {
            headers = new Dictionary<string, string?>(consumerResult.Message.Headers.Count, StringComparer.Ordinal);
            foreach (var header in consumerResult.Message.Headers)
            {
                var val = header.GetValueBytes();
                headers[header.Key] = val != null ? Encoding.UTF8.GetString(val) : null;
            }
        }
        catch (Exception ex)
        {
            await _TerminallyCommitMalformedEnvelopeAsync(delivery, ex).ConfigureAwait(false);
            return;
        }

        if (_kafkaOptions.CustomHeadersBuilder != null)
        {
            try
            {
                var customHeaders = _kafkaOptions.CustomHeadersBuilder(consumerResult, _serviceProvider);
                foreach (var customHeader in customHeaders)
                {
                    headers[customHeader.Key] = customHeader.Value;
                }
            }
            catch (Exception ex)
            {
                await _RedeliverOrGiveUpAsync(delivery, $"Kafka custom headers builder failed: {ex.GetType().Name}")
                    .ConfigureAwait(false);
                return;
            }
        }

        // Stamped after the custom headers builder so neither the wire nor the builder can choose the address.
        headers[Headers.TransportAddress] = consumerResult.Topic;

        TransportMessage message;
        try
        {
            _envelopeGate.Admit(
                headers,
                new EnvelopeArrival("Kafka", MessageLane.Queue, ArrivalName(consumerResult.Topic)),
                consumerResult,
                static record => NativeFacts(record)
            );
            message = new TransportMessage(headers, consumerResult.Message.Value);
        }
        catch (Exception ex)
        {
            await _TerminallyCommitMalformedEnvelopeAsync(delivery, ex).ConfigureAwait(false);
            return;
        }

        try
        {
            await OnMessageCallback!(message, delivery).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The core settles handler failures itself, so a throw here means nothing else will settle the record.
            // Seeking back redelivers it and releases its pending offset; a seek that throws fails the listener.
            await _RedeliverOrGiveUpAsync(delivery, $"Kafka message callback failed: {ex}").ConfigureAwait(false);
        }
    }

    private async Task _TerminallyCommitMalformedEnvelopeAsync(KafkaDelivery delivery, Exception exception)
    {
        OnLogCallback?.Invoke(
            new LogMessageEventArgs
            {
                LogType = MqLogType.ConsumeError,
                Reason =
                    $"Failed to build transport message; the Kafka offset was terminally committed: {exception.GetType().Name}",
            }
        );

        await CommitAsync(delivery).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the message a record on <paramref name="topic"/> belongs to: the message name this client subscribed the
    /// topic by, or <see langword="null"/> when only a wildcard pattern matched it.
    /// </summary>
    internal string? ArrivalName(string topic) => _arrivalNames.GetValueOrDefault(topic);

    /// <summary>
    /// Reads the broker metadata that identifies a record which carries no message id. Kafka has no producer
    /// idempotency key, so the identity is the record's position: the offset is fixed for the life of the record, and
    /// the timestamp keeps a recreated topic, which restarts its offsets, from reusing an earlier record's identity.
    /// </summary>
    internal static NativeEnvelopeFacts NativeFacts(ConsumeResult<string, byte[]> record)
    {
        var timestamp = record.Message.Timestamp;

        var position = NativeEnvelopeFacts.Position(
            "kafka",
            record.Topic,
            record.Partition.Value.ToString(CultureInfo.InvariantCulture),
            record.Offset.Value.ToString(CultureInfo.InvariantCulture),
            timestamp.UnixTimestampMs.ToString(CultureInfo.InvariantCulture)
        );

        DateTimeOffset? storedAt =
            timestamp.Type == TimestampType.NotAvailable ? null : new DateTimeOffset(timestamp.UtcDateTime);

        return new NativeEnvelopeFacts(ProducerMessageId: null, position, storedAt);
    }

    private IConsumer<string, byte[]> _BuildConsumer(ConsumerConfig config)
    {
        return new ConsumerBuilder<string, byte[]>(config)
            .SetErrorHandler(_ConsumerClientOnConsumeError)
            .SetPartitionsAssignedHandler((_, partitions) => PartitionsAssigned(partitions))
            .SetPartitionsRevokedHandler((_, partitions) => PartitionsRevoked(partitions))
            .SetPartitionsLostHandler((_, partitions) => PartitionsLost(partitions))
            .SetStatisticsHandler((_, statistics) => OnStatistics(statistics))
            .Build();
    }

    /// <summary>
    /// Records consumer lag from a librdkafka statistics payload. librdkafka emits one only when
    /// <c>statistics.interval.ms</c> is above zero, and calls this from <c>Consume</c> on the poll thread.
    /// </summary>
    internal void OnStatistics(string statistics)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        HashSet<TopicPartition> owned;
        lock (_lock)
        {
            owned = [.. _ownedPartitions];
        }

        try
        {
            _lagTracker.Update(statistics, owned.Contains);
        }
#pragma warning disable CA1031 // Native callback boundary: a bad payload must cost one metric sample, never the poll loop.
        catch (Exception e)
#pragma warning restore CA1031
        {
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ConsumeError,
                    Reason = $"Failed to read Kafka consumer lag from librdkafka statistics: {e}",
                }
            );
        }
    }

    internal void PartitionsAssigned(IEnumerable<TopicPartition> partitions)
    {
        lock (_lock)
        {
            _hasPartitionAssignment = true;

            foreach (var partition in partitions)
            {
                _ownedPartitions.Add(partition);
                _offsetCommitTracker.Reset(partition);
                _deliveryBudget.Reset(partition);
                _partitionPauses.Remove(partition);
            }
        }
    }

    internal void PartitionsRevoked(IEnumerable<TopicPartitionOffset> partitions)
    {
        var revoked = partitions.Select(x => x.TopicPartition).ToHashSet();

        // A revoke during shutdown comes from Close, after the drain; Close itself commits the stored offsets.
        if (Volatile.Read(ref _disposed) == 0)
        {
            _DrainRevokedHandlers(revoked);

            IConsumer<string, byte[]>? consumerClient;
            lock (_lock)
            {
                consumerClient = _consumerClient;
            }

            // The partitions are still assigned until this callback returns, so their final watermark, stored by
            // the handlers that just finished, can still be committed before the next owner starts reading.
            if (consumerClient is not null)
            {
                _CommitStoredOffsets(consumerClient);
            }
        }

        _PartitionsRemoved(revoked);
    }

    private void _DrainRevokedHandlers(HashSet<TopicPartition> revoked)
    {
        var affected = _inFlightHandlers.Snapshot(tag =>
            tag is TopicPartition partition && revoked.Contains(partition)
        );

        if (affected.Length == 0)
        {
            return;
        }

        try
        {
            // Rebalance callbacks are synchronous and run on the poll thread, so the wait has to block. The handlers
            // never need the poll thread: they store offsets under _lock, which this thread does not hold.
#pragma warning disable VSTHRD002, CA1849 // A rebalance callback is synchronous; blocking the poll thread is the point.
            if (!Task.WaitAll(affected, _RevokeDrainTimeout))
#pragma warning restore VSTHRD002, CA1849
            {
                OnLogCallback?.Invoke(
                    new LogMessageEventArgs
                    {
                        LogType = MqLogType.ConsumeError,
                        Reason =
                            $"Kafka handlers on revoked partitions were still running after {_RevokeDrainTimeout}; their records will be redelivered to the new owner.",
                    }
                );
            }
        }
#pragma warning disable ERP022 // Handler faults are already surfaced by _ObserveBackgroundHandler.
        catch (AggregateException) { }
#pragma warning restore ERP022
    }

    internal void PartitionsLost(IEnumerable<TopicPartitionOffset> partitions)
    {
        _PartitionsRemoved(partitions.Select(x => x.TopicPartition));
    }

    private void _PartitionsRemoved(IEnumerable<TopicPartition> partitions)
    {
        lock (_lock)
        {
            _hasPartitionAssignment = true;

            foreach (var partition in partitions)
            {
                _ownedPartitions.Remove(partition);
                _offsetCommitTracker.Reset(partition);
                _deliveryBudget.Reset(partition);
                _partitionPauses.Remove(partition);
                _lagTracker.Remove(partition);
            }
        }
    }

    private bool _OwnsPartition(TopicPartition partition)
    {
        return !_hasPartitionAssignment || _ownedPartitions.Contains(partition);
    }

    private void _ObserveBackgroundHandler(Task task)
    {
        _ = task.ContinueWith(
            completedTask =>
            {
                var exception = completedTask.Exception?.GetBaseException();
                if (exception is not null)
                {
                    OnLogCallback?.Invoke(
                        new LogMessageEventArgs { LogType = MqLogType.ConsumeError, Reason = exception.Message }
                    );
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private void _ConsumerClientOnConsumeError(IConsumer<string, byte[]> consumer, Error e)
    {
        ConsumerError(e);
    }

    /// <summary>
    /// Handles an error librdkafka reports outside <c>Consume</c>'s results. A topic this client subscribed by name that
    /// the broker no longer knows ends listening on the next poll; a topic a pattern matched may come and go, so its
    /// loss does not.
    /// </summary>
    internal void ConsumerError(Error e)
    {
        if (e.Code is ErrorCode.UnknownTopicOrPart && _SubscribedTopicOf(e.Reason) is { } topic)
        {
            Interlocked.CompareExchange(
                ref _topicFault,
                KafkaTopics.MissingTopic($"'{topic}' subscribed by group '{_groupId}'", e.Reason),
                comparand: null
            );
        }

        var logArgs = new LogMessageEventArgs
        {
            LogType = MqLogType.ServerConnError,
            Reason = $"An error occurred during connect kafka --> {e.Reason}",
        };
        _Log(logArgs);
    }

    // librdkafka names the partition first in a partition error's reason: "<topic> [<partition>]: <message>". Only a
    // topic subscribed by name counts; the integration read-fault test fails if librdkafka changes that format.
    private string? _SubscribedTopicOf(string reason)
    {
        var end = reason.IndexOf(" [", StringComparison.Ordinal);
        if (end <= 0)
        {
            return null;
        }

        var topic = reason[..end];
        return _arrivalNames.ContainsKey(topic) ? topic : null;
    }

    // A broker error can arrive before the core attaches its log callback (topic creation runs first), so it goes to
    // the client's own logger rather than being lost or replaced by a NullReferenceException.
    private void _Log(LogMessageEventArgs logArgs)
    {
        if (OnLogCallback is { } onLog)
        {
            onLog(logArgs);
            return;
        }

        _logger.LogKafkaConsumerEventWithoutCallback(logArgs.LogType, logArgs.Reason);
    }

    private static bool _TryGetDelivery(object? sender, out KafkaDelivery delivery)
    {
        switch (sender)
        {
            case KafkaDelivery tracked:
                delivery = tracked;

                return true;

            case ConsumeResult<string, byte[]> consumerResult:
                delivery = new KafkaDelivery(consumerResult, KafkaDelivery.UntrackedId);

                return true;

            default:
                delivery = null!;

                return false;
        }
    }

    private enum Admission
    {
        /// <summary>A handler slot was taken for the record; the poll loop dispatches it.</summary>
        Dispatch,

        /// <summary>The record was rewound or is replayed later; the poll loop polls again.</summary>
        Skipped,

        /// <summary>The record has no value; the poll loop commits past it without a handler.</summary>
        Tombstone,
    }

    internal sealed class KafkaDelivery(ConsumeResult<string, byte[]> consumerResult, long trackingId)
    {
        public const long UntrackedId = -1;

        public ConsumeResult<string, byte[]> ConsumerResult { get; } = consumerResult;

        /// <summary>
        /// Identifies this hand-out of the offset. The same offset can be handed out twice — once from a
        /// prefetch and once from the replay after a seek — and only the copy the tracker holds may settle it.
        /// </summary>
        public long TrackingId { get; } = trackingId;

        public bool IsTracked => TrackingId != UntrackedId;
    }

    /// <summary>
    /// Tracks which offsets are still being handled per partition so concurrent handlers can only ever
    /// commit a watermark that no in-flight delivery sits below.
    /// </summary>
    internal sealed class KafkaOffsetCommitTracker
    {
        private readonly Dictionary<TopicPartition, PartitionCommitState> _partitions = [];
        private long _nextTrackingId;

        public KafkaDelivery Track(ConsumeResult<string, byte[]> consumerResult)
        {
            var offset = consumerResult.TopicPartitionOffset.Offset.Value;

            if (offset < 0)
            {
                return new KafkaDelivery(consumerResult, KafkaDelivery.UntrackedId);
            }

            var state = _GetOrAddState(consumerResult.TopicPartition);

            if (state.NextCommitOffset is null || offset < state.NextCommitOffset.Value)
            {
                state.NextCommitOffset = offset;
            }

            var trackingId = _nextTrackingId++;

            // A replay of an offset that is still in flight supersedes the earlier copy: the replayed copy is
            // the one that must finish before the watermark may pass the offset.
            state.PendingOffsets[offset] = trackingId;
            _Observe(state, offset, offset + 1);

            return new KafkaDelivery(consumerResult, trackingId);
        }

        /// <summary>
        /// Records an offset the poll loop saw but never dispatched — a tombstone, or an end-of-partition
        /// marker — and returns the highest commit offset that does not pass an in-flight delivery.
        /// </summary>
        public List<TopicPartitionOffset> MarkObserved(ConsumeResult<string, byte[]> consumerResult)
        {
            var offset = consumerResult.TopicPartitionOffset.Offset.Value;

            if (offset < 0)
            {
                return [];
            }

            var state = _GetOrAddState(consumerResult.TopicPartition);
            var isInitialObservation = state.NextCommitOffset is null;
            state.NextCommitOffset ??= offset;

            // An end-of-partition result already carries the log-end offset (the next offset that will be
            // produced there), whereas a record carries its own offset.
            var nextOffset = consumerResult.IsPartitionEOF ? offset : offset + 1;

            if (!_Observe(state, offset, nextOffset))
            {
                return [];
            }

            var candidate =
                state.PendingOffsets.Count > 0
                    ? Math.Min(state.PendingOffsets.Keys[0], state.NextObservedOffset)
                    : state.NextObservedOffset;
            var nextCommitOffset = state.NextCommitOffset.Value;

            // The first EOF observation is itself a useful commit even though its offset is already the
            // next offset to read. Subsequent observations at the same frontier need no duplicate commit.
            if (candidate < nextCommitOffset || (candidate == nextCommitOffset && !isInitialObservation))
            {
                return [];
            }

            state.NextCommitOffset = candidate;

            return [new TopicPartitionOffset(consumerResult.TopicPartition, new Offset(candidate))];
        }

        /// <summary>
        /// Decides a record handed out above a reject's pending replay. The first such record may have been fetched
        /// before the reject's seek, so this returns the replay start for the caller to seek back to. A record above it
        /// that arrives after that seek proves the replay start no longer exists (compacted, or deleted by retention),
        /// so the replay ends and this returns <see langword="null"/>, as it does for any record outside a replay.
        /// </summary>
        public long? FenceReplay(TopicPartition partition, long offset)
        {
            if (
                !_partitions.TryGetValue(partition, out var state)
                || !state.IsReplaying
                || offset <= state.NextObservedOffset
            )
            {
                return null;
            }

            if (!state.IsReplayFenced)
            {
                state.IsReplayFenced = true;

                return state.NextObservedOffset;
            }

            state.IsReplaying = false;

            return null;
        }

        /// <summary>Whether <paramref name="delivery"/> is the copy of its offset that settles it.</summary>
        public bool Holds(KafkaDelivery delivery) => _TryGetPendingState(delivery, out _);

        /// <summary>
        /// Forgets <paramref name="partition"/>. Tracking ids stay unique across resets, so a late handler from an
        /// earlier assignment never settles a delivery of the next one.
        /// </summary>
        public void Reset(TopicPartition partition)
        {
            _partitions.Remove(partition);
        }

        public List<TopicPartitionOffset> MarkCommitted(KafkaDelivery delivery)
        {
            var consumerResult = delivery.ConsumerResult;
            var offset = consumerResult.TopicPartitionOffset.Offset.Value;

            if (!_TryGetPendingState(delivery, out var state) || state.NextCommitOffset is not { } nextCommitOffset)
            {
                return [];
            }

            state.PendingOffsets.Remove(offset);

            // Everything below the lowest still-in-flight offset is done. With nothing in flight the
            // watermark moves up to everything the poll loop has seen, which is what carries it over the
            // offsets the broker never delivers — transaction control records, aborted batches under
            // read_committed, and compaction holes — instead of stalling on them forever.
            var candidate =
                state.PendingOffsets.Count > 0
                    ? Math.Min(state.PendingOffsets.Keys[0], state.NextObservedOffset)
                    : state.NextObservedOffset;

            if (candidate <= nextCommitOffset)
            {
                return [];
            }

            state.NextCommitOffset = candidate;

            return [new TopicPartitionOffset(consumerResult.TopicPartition, new Offset(candidate))];
        }

        /// <summary>
        /// Records a reject the caller is about to seek back for, and returns whether it should seek. A
        /// delivery the tracker no longer holds needs no seek: an earlier seek to a lower offset already
        /// replays it, or a replayed copy of the same offset is in flight and settles it. Nor does a delivery
        /// above a replay that has not arrived yet, because that replay hands it out again.
        /// </summary>
        public bool MarkRejected(KafkaDelivery delivery)
        {
            if (!_TryGetPendingState(delivery, out var state))
            {
                return false;
            }

            var offset = delivery.ConsumerResult.TopicPartitionOffset.Offset.Value;

            if (state.IsReplaying && offset > state.NextObservedOffset)
            {
                // Handed out before an earlier seek back to a lower offset: the pending replay delivers it again,
                // and seeking forward to it would cancel the replay of the range below.
                state.PendingOffsets.Remove(offset);

                return false;
            }

            // The seek replays this offset and everything above it, so those deliveries no longer hold the
            // watermark: their replays do. Lower deliveries are not replayed and stay in flight, which keeps
            // the watermark from passing them while the replay commits.
            while (
                state.PendingOffsets.Count > 0 && state.PendingOffsets.Keys[state.PendingOffsets.Count - 1] >= offset
            )
            {
                state.PendingOffsets.RemoveAt(state.PendingOffsets.Count - 1);
            }

            // The range from this offset up is about to be replayed and must not count as seen until the
            // replay actually delivers it.
            state.NextObservedOffset = offset;
            state.IsReplaying = true;
            state.IsReplayFenced = false;

            if (state.NextCommitOffset is null || offset < state.NextCommitOffset.Value)
            {
                state.NextCommitOffset = offset;
            }

            return true;
        }

        private bool _TryGetPendingState(KafkaDelivery delivery, [NotNullWhen(true)] out PartitionCommitState? state)
        {
            var consumerResult = delivery.ConsumerResult;

            if (
                delivery.IsTracked
                && _partitions.TryGetValue(consumerResult.TopicPartition, out state)
                && state.PendingOffsets.TryGetValue(
                    consumerResult.TopicPartitionOffset.Offset.Value,
                    out var trackingId
                )
                && trackingId == delivery.TrackingId
            )
            {
                return true;
            }

            state = null;

            return false;
        }

        private PartitionCommitState _GetOrAddState(TopicPartition topicPartition)
        {
            if (_partitions.TryGetValue(topicPartition, out var state))
            {
                return state;
            }

            state = new PartitionCommitState();
            _partitions.Add(topicPartition, state);

            return state;
        }

        private static bool _Observe(PartitionCommitState state, long offset, long nextOffset)
        {
            if (state.IsReplaying)
            {
                if (offset > state.NextObservedOffset)
                {
                    // A delivery the poll loop already held when the reject seeked back. The replay will
                    // hand out the whole range again, so it is not proof that the gap below is finished.
                    return false;
                }

                state.IsReplaying = false;
            }

            state.NextObservedOffset = Math.Max(state.NextObservedOffset, nextOffset);

            return true;
        }

        private sealed class PartitionCommitState
        {
            /// <summary>The offset to commit, meaning the next offset this consumer would read.</summary>
            public long? NextCommitOffset { get; set; }

            /// <summary>
            /// The offset the poll loop expects next: one past the highest delivery it has seen. Deliveries
            /// are ordered within a partition, so nothing below this can still be on its way.
            /// </summary>
            public long NextObservedOffset { get; set; }

            /// <summary>Whether a reject seeked back and the replay has not reached that offset yet.</summary>
            public bool IsReplaying { get; set; }

            /// <summary>Whether the poll loop sought back to the replay start since the last reject.</summary>
            public bool IsReplayFenced { get; set; }

            /// <summary>
            /// Tracked deliveries that have not been committed yet, by offset, with the tracking id of the copy
            /// that settles each one. Bounded by the group concurrency.
            /// </summary>
            public SortedList<long, long> PendingOffsets { get; } = [];
        }
    }
}

internal static partial class KafkaConsumerClientLog
{
    [LoggerMessage(
        EventId = 5,
        EventName = "KafkaConsumerEventWithoutCallback",
        Level = LogLevel.Warning,
        Message = "Kafka consumer reported {LogType} before a log callback was attached: {Reason}"
    )]
    internal static partial void LogKafkaConsumerEventWithoutCallback(
        this ILogger logger,
        MqLogType logType,
        string? reason
    );
}
