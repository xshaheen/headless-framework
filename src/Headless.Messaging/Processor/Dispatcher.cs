// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Threading.Channels;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;
using Headless.Messaging.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Processor;

internal sealed class Dispatcher
    : IDispatcher,
        ICommittedDelayedMessageDispatcher,
        ICommittedMessageDispatcher,
        IRetryDispatcher,
        IProcessingServerShutdown
{
    // A release of the key wakes its waiting rows, so this only bounds how long a missed wake could strand one. It is
    // long because every waiting row is claimed once per interval, out of the pickup capacity all keys share.
    private static readonly TimeSpan _ParkedKeyRecheck = TimeSpan.FromDays(1);

    private readonly ISubscribeExecutor _executor;
    private readonly MessagingMetrics _metrics;
    private readonly ILogger<Dispatcher> _logger;
    private readonly MessagingOptions _options;
    private readonly IMessageSender _sender;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IDataStorage _storage;
    private readonly TimeProvider _timeProvider;
    private readonly IHostApplicationLifetime? _hostApplicationLifetime;
    private readonly MethodMatcherCache? _methodMatcherCache;
    private readonly TimeProvider _backoffClock;
    private readonly ICircuitBreakerStateManager? _circuitBreaker;
    private readonly IConsumeBatchExecutor? _batchExecutor;
    private readonly IMessageWorkObserver? _workObserver;
#pragma warning disable CA2213 // Disposed by deadline-bounded asynchronous finalization.
    private readonly ScheduledMediumMessageQueue _schedulerQueue;
#pragma warning restore CA2213
    private readonly bool _enableParallelExecute;
    private readonly bool _enableParallelSend;
    private readonly int _publishChannelSize;
    private readonly Lock _retryDispatchGate = new();
    private readonly Lock _shutdownGate = new();
    private bool _acceptingRetryDispatch;

#pragma warning disable CA2213 // Disposed by deadline-bounded asynchronous finalization.
    private CancellationTokenSource? _tasksCts;
#pragma warning restore CA2213
    private Task? _sendingTask;
    private Task[] _processingTasks = [];
    private Task? _schedulerTask;
    private Task? _eventualCleanupTask;
    private Task? _quiesceTask;

    // One set per start: a restarted dispatcher gets fresh sequencers and retry queues, as it gets fresh channels.
    private ConsumerKeySequencers? _sequencers;
    private ConsumerRetryQueues? _retryQueues;

    // One per start, like the sequencers; absent when the dispatcher was built without a batch executor.
    private ConsumerBatcher? _batcher;

    // Set when the shutdown begins and never cleared: the dispatcher cannot start again after it.
    // Volatile because that write races readers on channel-writer and processing-loop threads.
    // Without the barrier, a stale `false` read can slip past the
    // post-dispose guard in _WriteToChannelAsync and only get caught by the ObjectDisposedException
    // → OCE fallback. Volatile makes the post-dispose visibility deterministic.
    private volatile bool _disposed;

    internal Action? StartPublicationHookForTest { get; set; }

    internal Func<MediumMessage, Task>? OnScheduledMessageDequeuedForTest { get; set; }

    internal Action<MediumMessage>? OnScheduledMessageQueuedForPublishForTest { get; set; }

    /// <summary>
    /// The messages <paramref name="consumerIdentity"/> holds on this host that have not started, behind an earlier
    /// message of their key or waiting for a slot; zero when it holds none, and <see langword="null"/> while the
    /// dispatcher is not running. The <c>headless.messaging.sequential.waiting</c> gauge reports the same count.
    /// </summary>
    internal int? SequentialWaiting(string consumerIdentity)
    {
        if (Volatile.Read(ref _sequencers) is not { } sequencers)
        {
            return null;
        }

        foreach (var (identity, waiting) in sequencers.WaitingByConsumer())
        {
            if (string.Equals(identity, consumerIdentity, StringComparison.Ordinal))
            {
                return waiting;
            }
        }

        return 0;
    }

    /// <summary>
    /// The messages of a batch consumer on this host that joined a batch which has not started; zero when it holds none,
    /// and <see langword="null"/> while the dispatcher is not running. A message is stored before it joins its batch, so
    /// a test on a frozen clock waits for this count, not for the stored row, before it moves the clock past the
    /// maximum wait.
    /// </summary>
    internal int? BatchBuffered(MessageLane lane, string consumerIdentity)
    {
        return Volatile.Read(ref _batcher)?.BufferedOf(CircuitBreakerKeys.For(lane, consumerIdentity));
    }

    /// <summary>
    /// Closes every batch the batch consumers are still gathering and hands it to its consumer without waiting for the
    /// clock, so a test on a frozen clock never waits out a maximum wait.
    /// </summary>
    /// <returns>
    /// A task that completes once no closed batch is waiting or running; already complete while the dispatcher is not
    /// running or no consumer batches.
    /// </returns>
    internal Task FlushBatchesAsync()
    {
        return Volatile.Read(ref _batcher)?.FlushAsync() ?? Task.CompletedTask;
    }

    // The sent rows the default send loop may still be marking when it starts the next send. A host that dies leaves at
    // most this many sent rows unmarked, and the relay sends those again. Each one holds a storage connection, so the
    // window stays small: on PostgreSQL and SQL Server it gave about three times the throughput of waiting for each
    // mark, and 64 gave no more.
    private const int _MarkingWindow = 8;

    // How long a committed publish (or one unit-of-work flush) may wait for room in a full publish channel. Long
    // enough to ride out a burst the sender is about to drain, short enough that a saturated host adds a small,
    // fixed cost to the commit rather than holding it until the sender catches up; past it the relay delivers.
    private static readonly TimeSpan _CommittedCapacityWaitBudget = TimeSpan.FromMilliseconds(100);

    // Settable so a test can widen the budget and let only the sender's progress decide whether a wait succeeds.
    internal TimeSpan CommittedCapacityWait { get; set; } = _CommittedCapacityWaitBudget;

    // Pre-cancelled token used for OCEs surfaced when the dispatcher is pre-start or post-dispose.
    // Downstream code that pattern-matches on oce.CancellationToken (e.g., RetryHelper.IsCancellation)
    // sees IsCancellationRequested = true and classifies the failure as cancellation rather than
    // a non-cancellation fault.
    private static readonly CancellationToken _DispatcherStoppedToken = new(canceled: true);

    private CancellationTokenSource TasksCts =>
        _tasksCts ?? throw new InvalidOperationException("Dispatcher is not started.");

    // Ends a publish waiting for its next in-process retry when the dispatcher stops. A send started from a caller's own
    // thread can read it before the dispatcher starts or after its shutdown disposed the source.
    private CancellationToken RunToken
    {
        get
        {
            try
            {
                return _tasksCts?.Token ?? CancellationToken.None;
            }
            catch (ObjectDisposedException)
            {
                return _DispatcherStoppedToken;
            }
        }
    }

    private Channel<PublishedDispatchWork> PublishedChannel
    {
        get => field ?? throw new InvalidOperationException("Published channel is not initialized.");
        set;
    }

    private Channel<ReceivedDispatchWork> ReceivedChannel
    {
        get => field ?? throw new InvalidOperationException("Received channel is not initialized.");
        set;
    }

    public Dispatcher(
        ILogger<Dispatcher> logger,
        IMessageSender sender,
        IOptions<MessagingOptions> options,
        ISubscribeExecutor executor,
        IDataStorage storage,
        TimeProvider timeProvider,
        IServiceScopeFactory scopeFactory,
        IHostApplicationLifetime? hostApplicationLifetime = null,
        MethodMatcherCache? methodMatcherCache = null,
        IServiceProvider? serviceProvider = null
    )
    {
        _metrics = serviceProvider?.GetService<MessagingMetrics>() ?? MessagingMetrics.Default;
        _logger = logger;
        _sender = sender;
        _options = options.Value;
        _executor = executor;
        _storage = storage;
        _timeProvider = timeProvider;
        _scopeFactory = scopeFactory;
        _hostApplicationLifetime = hostApplicationLifetime;
        _methodMatcherCache = methodMatcherCache;
        // The bound on a lease call waits out a store that stopped answering, the committed capacity wait a sender that
        // fell behind, and the shutdown budget work that does not finish, so all of them run apart from the app clock.
        _backoffClock = serviceProvider is null ? TimeProvider.System : BackoffClock.Resolve(serviceProvider);
        _circuitBreaker = serviceProvider?.GetService<ICircuitBreakerStateManager>();
        _batchExecutor = serviceProvider?.GetService<IConsumeBatchExecutor>();
        _workObserver = serviceProvider?.GetService<IMessageWorkObserver>();
        _schedulerQueue = new ScheduledMediumMessageQueue(timeProvider, _options.SchedulerBatchSize);
        _enableParallelExecute = _options.EnableSubscriberParallelExecute;
        _enableParallelSend = _options.EnablePublishParallelSend;
        _publishChannelSize = Environment.ProcessorCount * 500;
    }

    #region Public Methods

    public ValueTask StartAsync(CancellationToken stoppingToken)
    {
        lock (_shutdownGate)
        {
            _ResetStateIfNeeded();
            StartPublicationHookForTest?.Invoke();

            stoppingToken.ThrowIfCancellationRequested();
            _tasksCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, CancellationToken.None);

            _InitializePublishedChannel();
            _StartSendingTask();

            if (_enableParallelExecute)
            {
                _InitializeReceivedChannel();
                _StartProcessingTasks();
            }

            _sequencers = new ConsumerKeySequencers(
                _RunSequencedAsync,
                _storage.DeferReceivedDispatchAsync,
                _storage.RenewReceiveLeaseAsync,
                _options.RetryPolicy,
                _timeProvider,
                _backoffClock,
                _logger,
                _metrics,
                _storage.DeferReceivedDispatchesAsync,
                _storage.RenewReceiveLeasesAsync
            );

            _retryQueues = new ConsumerRetryQueues(
                work =>
                    _ProcessReceivedMessageAsync(
                        new ReceivedDispatchWork(work.Message, Descriptor: null, work.Attempt)
                    ),
                _storage.DeferReceivedDispatchAsync,
                _storage.RenewReceiveLeaseAsync,
                _options.RetryPolicy,
                _timeProvider,
                _backoffClock,
                _logger,
                _storage.DeferReceivedDispatchesAsync,
                _storage.RenewReceiveLeasesAsync
            );
            if (_batchExecutor is not null)
            {
                _batcher = new ConsumerBatcher(
                    _batchExecutor,
                    _storage.DeferReceivedDispatchesAsync,
                    _storage.RenewReceiveLeaseAsync,
                    _storage.RenewReceiveLeasesAsync,
                    _storage.ReleaseReceiveLeasesAsync,
                    _options.RetryPolicy,
                    _timeProvider,
                    _backoffClock,
                    _circuitBreaker,
                    _logger
                );
            }

            _schedulerTask = _StartSchedulerTaskAsync();
            lock (_retryDispatchGate)
            {
                _acceptingRetryDispatch = true;
            }

            _ = _schedulerTask.ContinueWith(
                _OnSchedulerLoopFaulted,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default
            );
        }

        return ValueTask.CompletedTask;
    }

    private void _OnSchedulerLoopFaulted(Task task)
    {
        if (task.Exception is { } ex)
        {
            _SignalLoopTermination("scheduler", ex);
        }
    }

    /// <summary>
    /// Surfaces a terminal loop fault to operators and to the host. The diagnostic is logged at
    /// Critical level (a dispatcher loop has died and cannot be restarted in-place; published
    /// channel backpressure will eventually block <see cref="EnqueueToPublish"/> forever otherwise),
    /// then <see cref="IHostApplicationLifetime.StopApplication"/> is requested so process supervisors
    /// (Kubernetes, systemd, IIS) trigger a clean restart instead of leaving a "healthy" host with
    /// a dead message pipeline.
    /// </summary>
    private void _SignalLoopTermination(string loopName, Exception exception)
    {
        _logger.DispatcherLoopFaultedAndTerminated(exception, loopName);

        try
        {
            _hostApplicationLifetime?.StopApplication();
        }
        catch (Exception stopEx)
        {
            // StopApplication may throw if the host is already shutting down; log and absorb so
            // the fault continuation does not propagate to the thread-pool unobserved exception
            // hook (which would crash the process for a benign double-signal).
            _logger.DispatcherLoopStopApplicationFailed(stopEx, loopName);
        }
    }

    public async Task EnqueueToScheduler(
        MediumMessage message,
        DateTimeOffset publishTime,
        DbTransaction? transaction = null,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        IMessageWorkObserver.Notify(_workObserver, _logger, MessageType.Publish, message.StorageId);

        message.ExpiresAt = publishTime;

        var timeSpan = publishTime - _timeProvider.GetUtcNow();
        var statusName = timeSpan <= TimeSpan.FromMinutes(1) ? StatusName.Queued : StatusName.Delayed;

        // The transaction, when there is one, belongs to the storage that holds this row, and so must the write.
        var storage = message.OutboxStorage ?? _storage;
        var changed = await storage
            .ChangePublishStateAsync(
                message,
                statusName,
                transaction: transaction,
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);

        if (!changed)
        {
            return;
        }

        if (statusName == StatusName.Queued)
        {
            if (!_schedulerQueue.TryEnqueue(message, publishTime.Ticks))
            {
                await storage
                    .ChangePublishStateAsync(
                        message,
                        StatusName.Delayed,
                        transaction: transaction,
                        cancellationToken: CancellationToken.None
                    )
                    .ConfigureAwait(false);
            }
        }
    }

    bool ICommittedDelayedMessageDispatcher.IsSchedulerFull => _schedulerQueue.IsFull;

    bool ICommittedDelayedMessageDispatcher.EnqueueCommittedDelayedMessage(MediumMessage message)
    {
        IMessageWorkObserver.Notify(_workObserver, _logger, MessageType.Publish, message.StorageId);

        if (_IsCancellationRequested())
        {
            _logger.MessagePersistButSystemStopped();
            return false;
        }

        if (message.ExpiresAt is not { } publishTime)
        {
            throw new InvalidOperationException("A committed delayed message must have an expiration time.");
        }

        // Never waits for capacity: a refusal goes back to the caller, which knows whether the row is an unclaimed
        // hand-off (still durable as Delayed work) or a claim it must hand back.
        return _schedulerQueue.TryEnqueue(message, publishTime.Ticks);
    }

    bool ICommittedDelayedMessageDispatcher.HandOffCommittedDelayedMessage(MediumMessage message)
    {
        // A row due after the claim lookahead would hold a scheduler slot until it is due, and a scheduler full of
        // such rows stops this host claiming any Delayed row, including ones due now. The delayed claim picks the
        // row up once it is within the lookahead, so leaving it in storage loses no time.
        if (
            message.ExpiresAt is { } publishTime
            && publishTime - _timeProvider.GetUtcNow() >= RelationalDataStorage.DelayedMessageLookahead
        )
        {
            return false;
        }

        return ((ICommittedDelayedMessageDispatcher)this).EnqueueCommittedDelayedMessage(message);
    }

    long ICommittedMessageDispatcher.StartCommittedCapacityWait() => _backoffClock.GetTimestamp();

    async ValueTask ICommittedMessageDispatcher.EnqueueCommittedMessageAsync(MediumMessage message, long waitStartedAt)
    {
        IMessageWorkObserver.Notify(_workObserver, _logger, MessageType.Publish, message.StorageId);

        if (_IsCancellationRequested())
        {
            _logger.MessagePersistButSystemStopped();
            return;
        }

        var work = new PublishedDispatchWork(message, RetryAttempt: null);

        if (PublishedChannel.Writer.TryWrite(work))
        {
            return;
        }

        // A full channel is not a publish failure: the row already committed, so the relay is the recovery
        // authority. But a dropped signal leaves the row idle for InitialDispatchGrace plus a retry poll, so a burst
        // that briefly outruns the sender waits a short, bounded time for a free slot instead. The bound runs on
        // the back-off clock, not the app clock, and is shared by every message of one committing operation.
        var remaining = CommittedCapacityWait - _backoffClock.GetElapsedTime(waitStartedAt);

        if (remaining <= TimeSpan.Zero)
        {
            return;
        }

        using var budget = new CancellationTokenSource(remaining, _backoffClock);

        try
        {
            await _WriteToChannelAsync(PublishedChannel, work, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The budget ran out or the dispatcher stopped: drop the signal and leave the committed row to the relay.
        }
    }

    public async ValueTask EnqueueToPublish(MediumMessage message, CancellationToken cancellationToken = default)
    {
        IMessageWorkObserver.Notify(_workObserver, _logger, MessageType.Publish, message.StorageId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_IsCancellationRequested())
            {
                _logger.MessagePersistButSystemStopped();
                return;
            }

            if (_ShouldUseParallelSend(message))
            {
                await _WriteToChannelAsync(
                        PublishedChannel,
                        new PublishedDispatchWork(message, RetryAttempt: null),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            else
            {
                await _SendMessageDirectlyAsync(message).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown
        }
    }

    public async ValueTask EnqueueToExecute(
        MediumMessage message,
        ConsumerExecutorDescriptor? descriptor = null,
        CancellationToken cancellationToken = default
    )
    {
        IMessageWorkObserver.Notify(_workObserver, _logger, MessageType.Subscribe, message.StorageId);
        var handedOff = false;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_IsCancellationRequested())
            {
                return;
            }

            if (descriptor is { Sequential: true } && _sequencers is { } sequencers)
            {
                // The hand-over returns once the message is queued behind its key, so the transport callback that
                // admitted it is free to admit the next one; a full sequencer makes it wait here instead.
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(TasksCts.Token, cancellationToken);
                handedOff = await sequencers
                    .EnqueueAsync(new SequencedWork(message, descriptor, RetryAttempt: null), linked.Token)
                    .ConfigureAwait(false);
            }
            else if (
                descriptor is null
                && _batchExecutor is { } batchExecutor
                && _ResolveStoredConsumer(message) is { IsBatch: true } batchConsumer
            )
            {
                // A stored row handed over without its consumer is a retry the pickup could not claim, so it runs as a
                // batch of one, never through the batcher, which only takes claimed rows from the pickup.
                await _ExecuteBatchRetryAsync(batchExecutor, message, batchConsumer, new RetryExecutionState())
                    .ConfigureAwait(false);
            }
            else if (descriptor is { IsBatch: true } && _batcher is { } batcher)
            {
                // Returns once the message is buffered for its batch; the batch runs on a thread of its own, so the
                // transport callback that admitted the message is free to admit the next one. A stopped batcher leaves
                // the stored row to the retry pickup.
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(TasksCts.Token, cancellationToken);
                handedOff = await batcher.EnqueueAsync(message, descriptor, linked.Token).ConfigureAwait(false);
            }
            else if (_ShouldUseParallelExecute(message))
            {
                handedOff = await _WriteToChannelAsync(
                        ReceivedChannel,
                        new ReceivedDispatchWork(message, descriptor, RetryAttempt: null),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            else
            {
                // Per-message scope, surfaced to OnTerminal as TerminalMessageInfo.ServiceProvider. The consumer and its
                // consume middleware do not run in it: every attempt, an immediate retry included, opens its own
                // scope so a scoped service a failed attempt left dirty (a DbContext with tracked changes) never
                // carries into the next attempt.
                await using var dispatchScope = _scopeFactory.CreateAsyncScope();
                await _executor
                    .ExecuteAsync(message, dispatchScope.ServiceProvider, descriptor, TasksCts.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested || _IsCancellationRequested())
        {
            // Expected during shutdown. A store client's own timeout has the same type and is logged below.
        }
        catch (Exception e)
        {
            _logger.SubscriberInvocationFailed(e, message.StorageId);
        }
        finally
        {
            if (!handedOff)
            {
                _ReleaseHalfOpenProbe(message);
            }
        }
    }

    async ValueTask IRetryDispatcher.DispatchPublishedAsync(MediumMessage message, CancellationToken cancellationToken)
    {
        IMessageWorkObserver.Notify(_workObserver, _logger, MessageType.Publish, message.StorageId);

        var attempt = RetryDispatchAttempt.TryCreate(message.OutboxStorage ?? _storage, MessageType.Publish, message);
        if (attempt is null)
        {
            await EnqueueToPublish(message, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_IsCancellationRequested())
            {
                await attempt.AbandonClaimedAsync().ConfigureAwait(false);
                return;
            }

            if (_ShouldUseParallelSend(message))
            {
                await _WritePublishedRetryAsync(message, attempt, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!await _TryStartRetryAsync(attempt).ConfigureAwait(false))
            {
                return;
            }

            var executionState = new RetryExecutionState();
            try
            {
                await _SendMessageDirectlyAsync(message, executionState).ConfigureAwait(false);
            }
            finally
            {
                await _CompleteRetryAsync(attempt, executionState).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            await attempt.AbandonClaimedAsync().ConfigureAwait(false);
        }
    }

    ValueTask<bool> IRetryDispatcher.DispatchReceivedAsync(MediumMessage message, CancellationToken cancellationToken)
    {
        return ((IRetryDispatcher)this).DispatchReceivedAsync(
            message,
            onAbandonedBeforeExecution: null,
            cancellationToken
        );
    }

    async ValueTask<bool> IRetryDispatcher.DispatchReceivedAsync(
        MediumMessage message,
        Action? onAbandonedBeforeExecution,
        CancellationToken cancellationToken
    )
    {
        IMessageWorkObserver.Notify(_workObserver, _logger, MessageType.Subscribe, message.StorageId);

        // A retry of a sequential consumer takes its turn behind whatever its key has queued, so it never runs beside
        // another message of that key on this host. A batch consumer's row that never ran joins a batch; any other
        // retry of a batch consumer runs as a batch of one.
        var consumer = _ResolveStoredConsumer(message);
        var sequential = consumer is { Sequential: true } ? consumer : null;
        var batch = consumer is { IsBatch: true } && _batchExecutor is not null ? consumer : null;
        var attempt = RetryDispatchAttempt.TryCreate(
            _storage,
            MessageType.Subscribe,
            message,
            onAbandonedBeforeExecution
        );
        if (attempt is null)
        {
            if (batch is not null)
            {
                await EnqueueToExecute(message, descriptor: null, cancellationToken).ConfigureAwait(false);
                return true;
            }

            await EnqueueToExecute(message, sequential, cancellationToken).ConfigureAwait(false);
            return true;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_IsCancellationRequested())
            {
                await attempt.AbandonClaimedAsync().ConfigureAwait(false);
                return false;
            }

            if (sequential is not null && _sequencers is { } sequencers)
            {
                return await _EnqueueSequencedRetryAsync(sequencers, message, sequential, attempt, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (batch is not null && _batcher is { } batcher && ConsumerBatcher.CanRebatch(message))
            {
                // A row a stop or a crash left in some host's buffer batches again, keeping this claim, instead of
                // making a deploy run every such row alone. A full buffer declines it, and it runs alone below.
                switch (batcher.TryEnqueueClaimed(message, batch, () => _TryStartRetry(attempt)))
                {
                    case ClaimedHandOver.Buffered:
                        return true;
                    case ClaimedHandOver.NotTaken:
                        await attempt.AbandonAsync().ConfigureAwait(false);
                        return false;
                    case ClaimedHandOver.Stopped:
                        // The claim moved to the batcher, which stopped before it buffered the row: let it go.
                        await attempt.CompleteAsync().ConfigureAwait(false);
                        return false;
                }
            }

            if (_ShouldUseParallelExecute(message))
            {
                return await _WriteReceivedRetryAsync(message, attempt, cancellationToken).ConfigureAwait(false);
            }

            // Queued behind the consumer's earlier retries and run off the pickup, so a slow handler never holds the
            // pickup or another consumer's retry.
            return await _EnqueueRetryAsync(message, attempt).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await attempt.AbandonClaimedAsync().ConfigureAwait(false);
            return false;
        }
        catch (Exception e)
        {
            // Logged first so a failing release cannot hide the original error. A failure before the attempt started
            // leaves the claim unused; release it so the row is retried now instead of after DispatchTimeout. Once the
            // attempt started this is a no-op and its completion releases it.
            _logger.SubscriberInvocationFailed(e, message.StorageId);
            await attempt.AbandonClaimedAsync().ConfigureAwait(false);
            return false;
        }
    }

    bool IRetryDispatcher.HasPendingRetries(MessageLane lane, string? consumerIdentity)
    {
        return Volatile.Read(ref _retryQueues)?.IsBusy(lane, consumerIdentity) ?? false;
    }

    public ValueTask DisposeAsync()
    {
        return DisposeAsync(_options.ShutdownTimeout);
    }

    void IProcessingServerShutdown.Quiesce()
    {
        _Quiesce();
    }

    ValueTask IProcessingServerShutdown.StopAsync(TimeSpan timeout)
    {
        return DisposeAsync(timeout, CancellationToken.None);
    }

    public async ValueTask DisposeAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        _Quiesce();

        Task shutdownTask;
        TaskCompletionSource? shutdownCompletion = null;
        lock (_shutdownGate)
        {
            if (_eventualCleanupTask is { } existingShutdownTask)
            {
                shutdownTask = existingShutdownTask;
            }
            else
            {
                shutdownCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                shutdownTask = shutdownCompletion.Task;
                _eventualCleanupTask = shutdownTask;
            }
        }

        if (shutdownCompletion is not null)
        {
            _ = _CompleteShutdownAsync(shutdownCompletion, timeout);
        }

        await _WaitForShutdownAsync(shutdownTask, timeout).ConfigureAwait(false);
    }

    private void _Quiesce()
    {
        lock (_shutdownGate)
        {
            lock (_retryDispatchGate)
            {
                _acceptingRetryDispatch = false;
            }

            _disposed = true;
            if (_tasksCts is not null)
            {
                _quiesceTask ??= _tasksCts.CancelAsync();
            }
        }
    }

    private async Task _WaitForShutdownAsync(Task shutdownTask, TimeSpan timeout)
    {
        if (shutdownTask.IsCompleted)
        {
            await shutdownTask.ConfigureAwait(false);
            return;
        }

        if (timeout <= TimeSpan.Zero)
        {
            _LogShutdownTimeout();
            return;
        }

        try
        {
            await shutdownTask.WaitAsync(timeout, _backoffClock, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            _logger.ProcessorStopFailed(ex, nameof(Dispatcher));
        }
    }

    private async Task _FinalizeShutdownAsync()
    {
        // Flush after the scheduler task has observed cancellation, so no concurrent consumer can
        // remove and publish a row while this shutdown path is moving remaining queued ids back to Delayed.
        await _FlushSchedulerQueueAsync().ConfigureAwait(false);

        if (_tasksCts is not null)
        {
            await castAndDispose(_tasksCts).ConfigureAwait(false);
        }

        await castAndDispose(_schedulerQueue).ConfigureAwait(false);

        static async ValueTask castAndDispose(IDisposable resource)
        {
            if (resource is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                resource.Dispose();
            }
        }
    }

    private Task _FlushSchedulerQueueAsync()
    {
        List<MediumMessage>? remaining = null;
        if (_schedulerQueue.Count > 0)
        {
            remaining = [.. _schedulerQueue.UnorderedItems];
        }

        // Drain any scheduled work written to PublishedChannel between _AbandonUnreadRetryWorkAsync and
        // _schedulerTask observing cancellation, now that both the scheduler and sending loops have stopped.
        if (_tasksCts is not null)
        {
            while (PublishedChannel.Reader.TryRead(out var published))
            {
                if (published.IsScheduled)
                {
                    (remaining ??= []).Add(published.Message);
                }
            }
        }

        return remaining is { Count: > 0 } ? _ReturnScheduledMessagesToDelayedAsync(remaining) : Task.CompletedTask;
    }

    private async Task _ReturnScheduledMessagesToDelayedAsync(IEnumerable<MediumMessage> scheduledMessages)
    {
        try
        {
            // Each row goes back to Delayed in its own outbox; one unreachable database must not keep the others'
            // rows queued, so every group is attempted. The rows may hold leases this node claimed or unleased
            // copies of rows another node may have claimed since, so each carries the lease it recorded and the
            // store resets only rows still under it.
            var groups = scheduledMessages
                .GroupBy(x => x.OutboxStorage ?? _storage)
                .Select(group => (Storage: group.Key, Messages: group.ToArray()))
                .ToArray();

            foreach (var (storage, messages) in groups)
            {
                try
                {
                    await storage.ChangePublishStateToDelayedAsync(messages).ConfigureAwait(false);
                    _logger.DelayedStorageUpdateSuccess();
                }
                catch (Exception e)
                {
                    _logger.DelayedStorageUpdateFailed(e);
                }
            }
        }
        catch (Exception e)
        {
            _logger.DelayedStorageUpdateFailed(e);
        }
    }

    #endregion

    #region Initialization Methods

    /// <summary>
    /// Refuses a start once the shutdown began, and otherwise clears a generation whose start token was canceled so
    /// the dispatcher can start again.
    /// </summary>
    /// <remarks>
    /// A shutdown is final because it disposes the scheduler queue, which belongs to the instance and not to one
    /// start: a later start would fault its scheduler loop and stop the application.
    /// </remarks>
    private void _ResetStateIfNeeded()
    {
        if (_disposed)
        {
            throw new ProcessorStoppingException(
                _eventualCleanupTask is { IsCompleted: true }
                    ? "Dispatcher was shut down and cannot start again."
                    : "Dispatcher shutdown is still in progress."
            );
        }

        if (_tasksCts is { IsCancellationRequested: true })
        {
            if (
                _sendingTask is { IsCompleted: false }
                || _processingTasks.Any(static task => !task.IsCompleted)
                || _schedulerTask is { IsCompleted: false }
            )
            {
                throw new ProcessorStoppingException("Dispatcher shutdown is still in progress.");
            }

            _tasksCts.Dispose();
            _tasksCts = null;
            _sendingTask = null;
            _processingTasks = [];
            _schedulerTask = null;
            _sequencers = null;
            _retryQueues = null;
            _batcher = null;
        }
    }

    private void _InitializePublishedChannel()
    {
        PublishedChannel = Channel.CreateBounded<PublishedDispatchWork>(
            new BoundedChannelOptions(_publishChannelSize)
            {
                AllowSynchronousContinuations = false,
                SingleReader = true,
                // Public publishes, relay pickup, and post-commit acceleration can all write concurrently.
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            }
        );
    }

    private void _InitializeReceivedChannel()
    {
        var bufferSize = checked(
            _options.SubscriberParallelExecuteThreadCount * _options.SubscriberParallelExecuteBufferFactor
        );
        var isSingleReader = _options.SubscriberParallelExecuteThreadCount == 1;

        ReceivedChannel = Channel.CreateBounded<ReceivedDispatchWork>(
            new BoundedChannelOptions(bufferSize)
            {
                AllowSynchronousContinuations = true,
                SingleReader = isSingleReader,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            }
        );
    }

    #endregion

    #region Task Startup Methods

    private void _StartSendingTask()
    {
        // Fire-and-forget the sending loop on the thread pool, but attach a fault continuation so
        // unobserved exceptions surface in logs AND signal host shutdown. Using `async Task`
        // (changed from `async ValueTask`) ensures Task.Run picks the unwrapping overload, so the
        // returned Task tracks the loop's lifetime rather than completing the moment the ValueTask
        // struct is returned.
        //
        // The fault path MUST notify the host. A non-OCE exception that kills the sending loop
        // would otherwise leave PublishedChannel filling indefinitely (BoundedChannelFullMode.Wait)
        // and every subsequent EnqueueToPublish would block forever while the host still reports
        // "healthy".
        _sendingTask = Task.Run(_SendingAsync, TasksCts.Token);
        _ = _sendingTask.ContinueWith(
            t => _SignalLoopTermination("sending", t.Exception!),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default
        );
    }

    private void _StartProcessingTasks()
    {
        // Fire-and-forget per-thread processing loops; faults are signalled to the host
        // via _SignalLoopTermination. A dead processing loop would leave ReceivedChannel filling
        // and EnqueueToExecute would block forever, masking the failure from the host.
        _processingTasks =
        [
            .. Enumerable
                .Range(0, _options.SubscriberParallelExecuteThreadCount)
                .Select(_ => Task.Run(_ProcessingAsync, TasksCts.Token)),
        ];

        foreach (var loop in _processingTasks)
        {
            _ = loop.ContinueWith(
                t => _SignalLoopTermination("processing", t.Exception!),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default
            );
        }
    }

    private Task _StartSchedulerTaskAsync()
    {
        return Task.Run(
            async () =>
            {
                while (!TasksCts.Token.IsCancellationRequested)
                {
                    try
                    {
                        await _ProcessScheduledMessagesAsync().ConfigureAwait(false);
                        await _timeProvider.Delay(TimeSpan.FromMilliseconds(100), TasksCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected during shutdown
                    }
                    catch (Exception ex)
                    {
                        _logger.DelayedMessagePublishFailed(ex, ex.Message);
                        throw;
                    }
                }
            },
            TasksCts.Token
        );
    }

    private List<Task> _GetBackgroundTasks()
    {
        var tasks = new List<Task>(_processingTasks.Length + 2);
        if (_sendingTask is { } sendingTask)
        {
            tasks.Add(sendingTask);
        }

        tasks.AddRange(_processingTasks);
        if (_schedulerTask is { } schedulerTask)
        {
            tasks.Add(schedulerTask);
        }

        return tasks;
    }

    private async Task _CompleteShutdownAsync(TaskCompletionSource completion, TimeSpan timeout)
    {
        try
        {
            // Read once, before any await, so the rest of this cleanup never depends on the live fields.
            var tasksCts = _tasksCts;
            var backgroundTasks = _GetBackgroundTasks();
            var sequencers = _sequencers;
            var retryQueues = _retryQueues;
            var batcher = _batcher;

            if (tasksCts is not null)
            {
                var cancellationTask = _quiesceTask ?? tasksCts.CancelAsync();

                // Every open batch closes now and the closed ones run until the shutdown deadline, instead of being
                // cancelled with the other in-flight work: putting them back would send each buffered row through the
                // retry pickup one handler call at a time.
                // A quarter of the budget stays for putting back the rows the deadline finds waiting for a slot, so the
                // write lands before the host's own wait for this shutdown runs out.
                if (batcher is not null)
                {
                    backgroundTasks.Add(batcher.StopAsync(timeout - (timeout / 4)));
                }

                var unrecoverableReceived = await _AbandonUnreadRetryWorkAsync().ConfigureAwait(false);
                if (unrecoverableReceived.Count > 0)
                {
                    backgroundTasks.Add(_DrainUnrecoverableReceivedWorkAsync(unrecoverableReceived, timeout));
                }
                if (sequencers is not null)
                {
                    await _AbandonSequencedWorkAsync(sequencers).ConfigureAwait(false);

                    // The messages that had started observe the cancelled token and finish with the other loops.
                    backgroundTasks.Add(sequencers.Completion);
                }

                if (retryQueues is not null)
                {
                    await _AbandonQueuedRetryWorkAsync(retryQueues).ConfigureAwait(false);
                    backgroundTasks.Add(retryQueues.Completion);
                }

                await cancellationTask.ConfigureAwait(false);

                await _CompleteBackgroundTasksAsync(backgroundTasks).ConfigureAwait(false);
            }

            await _ObserveFinalizationAsync(_FinalizeShutdownAsync()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.ProcessorStopFailed(ex, nameof(Dispatcher));
        }
        finally
        {
            completion.TrySetResult();
        }
    }

    private async Task _CompleteBackgroundTasksAsync(IReadOnlyCollection<Task> tasks)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }
        catch (Exception ex)
        {
            _logger.ProcessorStopFailed(ex, nameof(Dispatcher));
        }

        _ClearBackgroundTasks();
    }

    private async Task _ObserveFinalizationAsync(Task finalizationTask)
    {
        try
        {
            await finalizationTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.ProcessorStopFailed(ex, nameof(Dispatcher));
        }
    }

    private void _LogShutdownTimeout()
    {
        _logger.ProcessorStopFailed(
            new TimeoutException("The shared messaging shutdown deadline has expired."),
            nameof(Dispatcher)
        );
    }

    private void _ClearBackgroundTasks()
    {
        _sendingTask = null;
        _processingTasks = [];
        _schedulerTask = null;
    }

    #endregion

    #region Scheduler Methods

    private async Task _ProcessScheduledMessagesAsync()
    {
        await foreach (var nextMessage in _schedulerQueue.GetConsumingEnumerable(TasksCts.Token))
        {
            var handedOff = false;
            try
            {
                if (OnScheduledMessageDequeuedForTest is { } onDequeued)
                {
                    await onDequeued(nextMessage).ConfigureAwait(false);
                }

                TasksCts.Token.ThrowIfCancellationRequested();

                if (_ShouldUseParallelSend(nextMessage))
                {
                    await _WriteToChannelAsync(
                            PublishedChannel,
                            new PublishedDispatchWork(nextMessage, RetryAttempt: null, IsScheduled: true)
                        )
                        .ConfigureAwait(false);
                    handedOff = true;
                    OnScheduledMessageQueuedForPublishForTest?.Invoke(nextMessage);
                }
                else
                {
                    handedOff = true;
                    await _SendScheduledMessageDirectlyAsync(nextMessage).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!handedOff)
            {
                // The row has already been dequeued from _schedulerQueue and did not reach PublishedChannel or a
                // direct send; hand it back to Delayed immediately instead of waiting out DispatchTimeout.
                await _ReturnScheduledMessagesToDelayedAsync([nextMessage]).ConfigureAwait(false);
                throw;
            }
        }
    }

    private async Task _SendScheduledMessageDirectlyAsync(MediumMessage message)
    {
        var stoppingToken = RunToken;
        try
        {
            await using var dispatchScope = _scopeFactory.CreateAsyncScope();
            var result = await _sender
                .SendAsync(message, dispatchScope.ServiceProvider, stoppingToken)
                .ConfigureAwait(false);
            if (!result.Succeeded && !_IsDeliverByDrop(result) && !_IsStopped(result.Exception, stoppingToken))
            {
                _logger.DelayedMessageSendFailed(message.StorageId);
            }
        }
        catch (Exception ex)
        {
            if (!_IsStopped(ex, stoppingToken))
            {
                _logger.ScheduledMessageSendError(ex, message.StorageId);
            }
        }
    }

    #endregion

    #region Background Workers - Sending

    // Both modes send on a sliding window. In parallel mode the window bounds whole sends, so one slow send holds only
    // its own slot instead of every other send of its batch. In the default mode the next send starts once the broker
    // accepted the previous one, which keeps the send order, and the window bounds the sent rows still being marked.
    // Waiting for each mark instead would cap the host at one message per durable commit.
    private async Task _SendingAsync()
    {
        var width = _enableParallelSend ? _CalculateBatchSize() : _MarkingWindow;
        using var window = new SemaphoreSlim(width, width);

        try
        {
            while (await PublishedChannel.Reader.WaitToReadAsync(TasksCts.Token).ConfigureAwait(false))
            {
                await window.WaitAsync(TasksCts.Token).ConfigureAwait(false);

                if (TasksCts.Token.IsCancellationRequested)
                {
                    window.Release();
                    break;
                }

                // The sending loop is the channel's only reader, so a ready channel always yields an item; the
                // release only covers a reader that completed between the check and the read.
                if (!PublishedChannel.Reader.TryRead(out var work))
                {
                    window.Release();
                    continue;
                }

#pragma warning disable CA2025 // False positive: the finally block re-acquires every slot, so no send outlives the semaphore.
                if (_enableParallelSend)
                {
                    _ = _SendInWindowAsync(work, window);
                    continue;
                }

                var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                work.Message.BrokerAccepted = accepted;

                // A send the broker never accepts ends without the signal, once its immediate retries are spent.
                _ = await Task.WhenAny(accepted.Task, _SendInWindowAsync(work, window)).ConfigureAwait(false);
#pragma warning restore CA2025
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown
        }
        finally
        {
            // Shutdown waits for every in-flight send; taking all the slots back proves none is still running.
            for (var i = 0; i < width; i++)
            {
                await window.WaitAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task _SendInWindowAsync(PublishedDispatchWork work, SemaphoreSlim window)
    {
        try
        {
            await _SendMessageAsync(work).ConfigureAwait(false);
        }
        finally
        {
            window.Release();
        }
    }

    private async Task _SendMessageAsync(PublishedDispatchWork work)
    {
        var (message, retryAttempt, _) = work;
        if (retryAttempt is not null && !await _TryStartRetryAsync(retryAttempt).ConfigureAwait(false))
        {
            return;
        }

        RetryExecutionState? executionState = retryAttempt is null ? null : new RetryExecutionState();
        var stoppingToken = RunToken;
        try
        {
            await using var dispatchScope = _scopeFactory.CreateAsyncScope();
            var result = executionState is null
                ? await _sender.SendAsync(message, dispatchScope.ServiceProvider, stoppingToken).ConfigureAwait(false)
                : await _sender
                    .SendRetryAsync(message, dispatchScope.ServiceProvider, executionState, stoppingToken)
                    .ConfigureAwait(false);
            if (!result.Succeeded && !_IsDeliverByDrop(result) && !_IsStopped(result.Exception, stoppingToken))
            {
                _logger.MessagePublishException(result.Exception, message.Origin.Id, result.ToString());
            }
        }
        catch (Exception ex)
        {
            if (!_IsStopped(ex, stoppingToken))
            {
                _logger.TransportSendError(ex, message.StorageId);
            }
        }
        finally
        {
            _ReleaseHalfOpenProbe(message);
            if (retryAttempt is not null)
            {
                await _CompleteRetryAsync(retryAttempt, executionState!).ConfigureAwait(false);
            }
        }
    }

    private async Task _SendMessageDirectlyAsync(MediumMessage message, RetryExecutionState? executionState = null)
    {
        var stoppingToken = RunToken;
        try
        {
            await using var dispatchScope = _scopeFactory.CreateAsyncScope();
            var result = executionState is null
                ? await _sender.SendAsync(message, dispatchScope.ServiceProvider, stoppingToken).ConfigureAwait(false)
                : await _sender
                    .SendRetryAsync(message, dispatchScope.ServiceProvider, executionState, stoppingToken)
                    .ConfigureAwait(false);
            if (!result.Succeeded && !_IsDeliverByDrop(result) && !_IsStopped(result.Exception, stoppingToken))
            {
                _logger.MessagePublishException(result.Exception, message.Origin.Id, result.ToString());
            }
        }
        catch (Exception ex)
        {
            // Match _SendMessageAsync (parallel sibling): exceptions from the scope factory, sender
            // construction, or transport itself must not propagate to the channel-reader loop. The
            // outer EnqueueToPublish catches OCEs only — non-OCE exceptions previously escaped
            // through this method and unwound to the caller.
            if (!_IsStopped(ex, stoppingToken))
            {
                _logger.TransportSendError(ex, message.StorageId);
            }
        }
    }

    // A row past its delivery deadline is a designed drop the sender already logged and counted, not a publish failure.
    private static bool _IsDeliverByDrop(OperateResult result) => result.Exception is MessageDeliverByExceededException;

    // A publish that the dispatcher's or the host's stop cut off wrote nothing and stays due for persisted retry, so it is
    // not a failure to report either.
    private bool _IsStopped(Exception? exception, CancellationToken stoppingToken)
    {
        return exception is not null
            && (
                RetryHelper.IsCancellation(exception, stoppingToken)
                || RetryHelper.IsCancellation(
                    exception,
                    _hostApplicationLifetime?.ApplicationStopping ?? CancellationToken.None
                )
            );
    }

    #endregion

    #region Background Workers - Processing

    private async Task _ProcessingAsync()
    {
        try
        {
            while (await ReceivedChannel.Reader.WaitToReadAsync(TasksCts.Token).ConfigureAwait(false))
            {
                while (!TasksCts.Token.IsCancellationRequested && ReceivedChannel.Reader.TryRead(out var work))
                {
                    await _ProcessReceivedMessageAsync(work).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown
        }
    }

    private async Task _ProcessReceivedMessageAsync(
        ReceivedDispatchWork work,
        CancellationToken? cancellationToken = null
    )
    {
        var token = cancellationToken ?? TasksCts.Token;
        var (message, descriptor, retryAttempt) = work;
        if (retryAttempt is not null && !await _TryStartRetryAsync(retryAttempt).ConfigureAwait(false))
        {
            return;
        }

        // A persisted retry holds its row's claim, so a throttled one is put back rather than waiting for a permit.
        RetryExecutionState? executionState = retryAttempt is null
            ? null
            : new RetryExecutionState { DefersWhenThrottled = true };
        try
        {
            // A batch consumer's retry that reaches here runs as a batch of one, never through the single-message path.
            if (
                executionState is not null
                && _batchExecutor is { } batchExecutor
                && (descriptor ?? _ResolveStoredConsumer(message)) is { IsBatch: true } batchConsumer
            )
            {
                await _ExecuteBatchRetryAsync(batchExecutor, message, batchConsumer, executionState)
                    .ConfigureAwait(false);
                return;
            }

            await using var dispatchScope = _scopeFactory.CreateAsyncScope();
            if (executionState is null)
            {
                await _executor
                    .ExecuteAsync(message, dispatchScope.ServiceProvider, descriptor, token)
                    .ConfigureAwait(false);
            }
            else
            {
                await _executor
                    .ExecuteRetryAsync(message, dispatchScope.ServiceProvider, executionState, descriptor, token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Expected during shutdown. A store client's own timeout has the same type and is logged below.
        }
        catch (Exception e)
        {
            _logger.SubscriberInvocationFailed(e, message.StorageId);
        }
        finally
        {
            _ReleaseHalfOpenProbe(message);
            if (retryAttempt is not null)
            {
                await _CompleteRetryAsync(retryAttempt, executionState!).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Completes once every message handed to a sequential consumer's sequencer has finished.</summary>
    internal Task WhenSequencedWorkIdleAsync()
    {
        return _sequencers?.WhenIdleAsync() ?? Task.CompletedTask;
    }

    /// <summary>Completes once every retry handed to a consumer's retry queue has finished.</summary>
    internal Task WhenRetryQueuesIdleAsync()
    {
        return _retryQueues?.WhenIdleAsync() ?? Task.CompletedTask;
    }

    /// <summary>
    /// Completes once the stop that began has ended every attempt it cancelled, including one it stopped waiting for at
    /// its bound; at once when no stop began. A stop that returns at its bound leaves such an attempt running until the
    /// cancellation reaches it, renewing its lease all the while, so a simulated run that moves the clock next awaits this.
    /// </summary>
    internal Task WhenStopCompletedAsync()
    {
        lock (_shutdownGate)
        {
            return _eventualCleanupTask ?? Task.CompletedTask;
        }
    }

    /// <summary>
    /// Runs one message a sequential consumer's sequencer hands over, unless an earlier message of its key is still
    /// unfinished in the store, on this host or another: queued, running, or waiting for a delayed retry.
    /// </summary>
    /// <remarks>
    /// A blocked message does not run and reserves no attempt. It goes back to the store, due when its blocker is (at
    /// least one dispatch grace from now), and the sequencer moves on to the key's next work as if it had finished;
    /// the retry pickup brings it back and it asks again. A message without a key never asks.
    /// </remarks>
    private async Task _RunSequencedAsync(SequencedWork work)
    {
        if (work.Message.RoutingAffinityKey is not null && await _HoldBehindSequenceAsync(work).ConfigureAwait(false))
        {
            return;
        }

        await _ProcessReceivedMessageAsync(new ReceivedDispatchWork(work.Message, work.Descriptor, work.RetryAttempt))
            .ConfigureAwait(false);
    }

    /// <summary>Puts <paramref name="work"/> back when an earlier message of its key is unfinished.</summary>
    /// <returns><see langword="true"/> when the work must not run now.</returns>
    private async ValueTask<bool> _HoldBehindSequenceAsync(SequencedWork work)
    {
        var message = work.Message;
        var grace = _options.RetryPolicy.InitialDispatchGrace;
        var isParked = false;
        TimeSpan wait;
        try
        {
            if (await _storage.GetSequenceBlockAsync(message, TasksCts.Token).ConfigureAwait(false) is not { } block)
            {
                return false;
            }

            isParked = block.IsParked;
            wait = block.Wait > grace ? block.Wait : grace;
        }
        catch (OperationCanceledException) when (TasksCts.IsCancellationRequested)
        {
            // Stopping: a first dispatch falls due on its own, and a claimed retry gives its claim back now.
            _ReleaseHalfOpenProbe(message);
            if (work.RetryAttempt is { } stopping)
            {
                await stopping.AbandonAsync().ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception e)
        {
            // Without the answer the message may run out of its key's order, so it waits one grace and asks again.
            _logger.SequenceGateReadFailed(e, message.StorageId);
            wait = grace;
        }

        // A message that carried the HalfOpen probe gives the slot back, so the circuit can admit another probe.
        _ReleaseHalfOpenProbe(message);

        if (work.RetryAttempt is not { } attempt)
        {
            if (await _PutBackFirstDispatchAsync(message, wait).ConfigureAwait(false) && isParked)
            {
                await _ParkAsync(message).ConfigureAwait(false);
            }

            return true;
        }

        if (_storage is not ICircuitRetryDeferralStorage deferral)
        {
            // Without a deferral the claim is released, and the retry pickup claims the row again on its next poll.
            await attempt.AbandonAsync().ConfigureAwait(false);
            if (isParked)
            {
                await _ParkAsync(message).ConfigureAwait(false);
            }

            return true;
        }

        if (!await _TryStartRetryAsync(attempt).ConfigureAwait(false))
        {
            return true;
        }

        try
        {
            // Not cancellable: a deferral cut off by shutdown would leave the row claimed for the whole claim timeout.
            _ = await deferral
                .DeferReceivedRetryAsync(new CircuitRetryDeferral(attempt.Identity, wait), CancellationToken.None)
                .ConfigureAwait(false);
            await attempt.CompleteAsync(leaseClearedByTransition: true).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.SequenceGatePutBackFailed(e, message.StorageId);
            await attempt.CompleteAsync(leaseClearedByTransition: false).ConfigureAwait(false);
            return true;
        }

        if (isParked)
        {
            await _ParkAsync(message).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Keeps a message that was just put back out of retry pickup while its key is parked. The put-back stands on its
    /// own: when this fails, the message is claimed and put back again each time it falls due.
    /// </summary>
    private async ValueTask _ParkAsync(MediumMessage message)
    {
        if (_storage is not IKeyParkingStorage parking)
        {
            return;
        }

        try
        {
            // Refused when the key was released since the block was read: the message then runs at its put-back time.
            _ = await parking
                .ParkReceivedMessageAsync(message, _ParkedKeyRecheck, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.SequenceKeyParkFailed(e, message.StorageId);
        }
    }

    private async ValueTask<bool> _PutBackFirstDispatchAsync(MediumMessage message, TimeSpan wait)
    {
        try
        {
            // A refused write means another attempt touched the row since, and that attempt asks the store itself.
            return await _storage
                .DeferReceivedDispatchAsync(message, wait, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The row keeps its earlier due time, so the retry pickup still takes it, and asks again.
            _logger.SequenceGatePutBackFailed(e, message.StorageId);
            return false;
        }
    }

    #endregion

    #region Helper Methods

    private bool _IsCancellationRequested()
    {
        return _tasksCts?.IsCancellationRequested ?? true;
    }

    private bool _ShouldUseParallelSend(MediumMessage message)
    {
        return _enableParallelSend && message.Retries == 0;
    }

    private bool _ShouldUseParallelExecute(MediumMessage message)
    {
        return _enableParallelExecute && message.Retries == 0;
    }

    private async ValueTask _WritePublishedRetryAsync(
        MediumMessage message,
        RetryDispatchAttempt attempt,
        CancellationToken cancellationToken
    )
    {
        _ = await _WriteRetryAsync(
                PublishedChannel,
                new PublishedDispatchWork(message, attempt),
                attempt,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private ValueTask<bool> _WriteReceivedRetryAsync(
        MediumMessage message,
        RetryDispatchAttempt attempt,
        CancellationToken cancellationToken
    )
    {
        return _WriteRetryAsync(
            ReceivedChannel,
            new ReceivedDispatchWork(message, Descriptor: null, RetryAttempt: attempt),
            attempt,
            cancellationToken
        );
    }

    private async ValueTask<bool> _WriteRetryAsync<T>(
        Channel<T> channel,
        T work,
        RetryDispatchAttempt attempt,
        CancellationToken cancellationToken
    )
    {
        if (!attempt.TryQueue())
        {
            return false;
        }

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(TasksCts.Token, cancellationToken);
            while (true)
            {
                lock (_retryDispatchGate)
                {
                    if (!_acceptingRetryDispatch)
                    {
                        break;
                    }

                    if (channel.Writer.TryWrite(work))
                    {
                        return true;
                    }
                }

                if (await channel.Writer.WaitToWriteAsync(linkedCts.Token).ConfigureAwait(false))
                {
                    continue;
                }

                await attempt.AbandonQueuedAsync().ConfigureAwait(false);
                return false;
            }
        }
        catch
        {
            await attempt.AbandonQueuedAsync().ConfigureAwait(false);
            throw;
        }

        await attempt.AbandonQueuedAsync().ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// The consumer a stored row belongs to, or <see langword="null"/> when it is no longer registered or the
    /// dispatcher has no consumer cache to ask.
    /// </summary>
    private ConsumerExecutorDescriptor? _ResolveStoredConsumer(MediumMessage message)
    {
        return
            _methodMatcherCache is not null
            && _methodMatcherCache.TryGetStoredMessageExecutor(message, out var descriptor)
            ? descriptor
            : null;
    }

    /// <summary>
    /// Runs a batch consumer's retried row as a batch of one, on the caller's task: a row that already ran, or one the
    /// batcher declined. It never runs through the single-message executor, which has no handler to call for a batch
    /// consumer.
    /// </summary>
    private async Task _ExecuteBatchRetryAsync(
        IConsumeBatchExecutor batchExecutor,
        MediumMessage message,
        ConsumerExecutorDescriptor descriptor,
        RetryExecutionState executionState
    )
    {
        // Surfaced to OnTerminal; the handler runs in a scope of each attempt's own.
        await using var dispatchScope = _scopeFactory.CreateAsyncScope();
        await batchExecutor
            .ExecuteRetryAsync(message, descriptor, dispatchScope.ServiceProvider, executionState, TasksCts.Token)
            .ConfigureAwait(false);
    }

    private async ValueTask<bool> _EnqueueSequencedRetryAsync(
        ConsumerKeySequencers sequencers,
        MediumMessage message,
        ConsumerExecutorDescriptor descriptor,
        RetryDispatchAttempt attempt,
        CancellationToken cancellationToken
    )
    {
        if (!attempt.TryQueue())
        {
            return false;
        }

        try
        {
            bool accepting;
            lock (_retryDispatchGate)
            {
                accepting = _acceptingRetryDispatch;
            }

            if (accepting)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(TasksCts.Token, cancellationToken);
                if (
                    await sequencers
                        .EnqueueAsync(new SequencedWork(message, descriptor, attempt), linked.Token)
                        .ConfigureAwait(false)
                )
                {
                    return true;
                }
            }
        }
        catch
        {
            await attempt.AbandonQueuedAsync().ConfigureAwait(false);
            throw;
        }

        await attempt.AbandonQueuedAsync().ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// Stops the sequencers and releases the claims of their unstarted retries, so another host or the next start
    /// picks those rows up without waiting out the claim. An unstarted first dispatch holds nothing: its row falls due
    /// when the last deferral runs out.
    /// </summary>
    private async Task _AbandonSequencedWorkAsync(ConsumerKeySequencers sequencers)
    {
        var unstarted = await sequencers.StopAsync().ConfigureAwait(false);

        foreach (var work in unstarted)
        {
            if (work.RetryAttempt is null)
            {
                _ReleaseHalfOpenProbe(work.Message);
            }
        }

        await _ReleaseAbandonedAsync(unstarted.Select(static work => work.RetryAttempt).OfType<RetryDispatchAttempt>())
            .ConfigureAwait(false);
    }

    private async ValueTask<bool> _EnqueueRetryAsync(MediumMessage message, RetryDispatchAttempt attempt)
    {
        if (!attempt.TryQueue())
        {
            return false;
        }

        bool accepting;
        lock (_retryDispatchGate)
        {
            accepting = _acceptingRetryDispatch;
        }

        if (
            accepting
            && _retryQueues is { } queues
            && queues.Enqueue(new RetryQueueWork(message, message.Origin.GetConsumerIdentity(), attempt))
        )
        {
            return true;
        }

        await attempt.AbandonQueuedAsync().ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// Stops the retry queues and releases the claims of their unstarted retries in one batch, so another host or the
    /// next start picks those rows up without waiting out the claim.
    /// </summary>
    private async Task _AbandonQueuedRetryWorkAsync(ConsumerRetryQueues queues)
    {
        var unstarted = await queues.StopAsync().ConfigureAwait(false);

        await _ReleaseAbandonedAsync(unstarted.Select(static work => work.Attempt)).ConfigureAwait(false);
    }

    private async ValueTask<bool> _TryStartRetryAsync(RetryDispatchAttempt attempt)
    {
        if (_TryStartRetry(attempt))
        {
            return true;
        }

        await attempt.AbandonAsync().ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// Starts <paramref name="attempt"/> while retries are still accepted, so a stop that quiesces the retries either
    /// releases its claim or finds it started, never both; the caller abandons it otherwise.
    /// </summary>
    private bool _TryStartRetry(RetryDispatchAttempt attempt)
    {
        lock (_retryDispatchGate)
        {
            return _acceptingRetryDispatch && attempt.TryStart();
        }
    }

    /// <summary>
    /// Releases the claim of a persisted retry that has run, unless its state write already cleared it, and only logs a
    /// release the store fails: the claim runs out on its own, while a fault that left here would end the loop the
    /// retry ran on and stop the host with it.
    /// </summary>
    private async ValueTask _CompleteRetryAsync(RetryDispatchAttempt attempt, RetryExecutionState executionState)
    {
        try
        {
            await attempt.CompleteAsync(executionState.LeaseClearedByTransition).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.RetryClaimReleaseFailed(e, attempt.Identity.StorageId);
        }
    }

    private async Task<List<ReceivedDispatchWork>> _AbandonUnreadRetryWorkAsync()
    {
        // Durable ordinary items already committed to storage and fall due on their own for retry pickup; dropping
        // them avoids post-quiesce dispatch. Scheduled rows already moved to Queued are handed back to Delayed, retry
        // claims are released in one batch, and process-local runtime subscription items (whose delegates exist only
        // in this process and whose broker deliveries were already acknowledged) are returned to drain before stop.
        var retryAttempts = new List<RetryDispatchAttempt>();
        List<MediumMessage>? scheduledToHandBack = null;
        while (PublishedChannel.Reader.TryRead(out var published))
        {
            if (published.RetryAttempt is not null)
            {
                retryAttempts.Add(published.RetryAttempt);
            }
            else if (published.IsScheduled)
            {
                (scheduledToHandBack ??= []).Add(published.Message);
            }
        }

        var unrecoverableReceived = new List<ReceivedDispatchWork>();
        if (_enableParallelExecute)
        {
            while (ReceivedChannel.Reader.TryRead(out var received))
            {
                if (received.RetryAttempt is not null)
                {
                    retryAttempts.Add(received.RetryAttempt);
                }
                else if (_IsProcessLocalRuntimeWork(received.Descriptor))
                {
                    unrecoverableReceived.Add(received);
                }
                else
                {
                    _ReleaseHalfOpenProbe(received.Message);
                }
            }
        }

        await _ReleaseAbandonedAsync(retryAttempts).ConfigureAwait(false);
        if (scheduledToHandBack is not null)
        {
            await _ReturnScheduledMessagesToDelayedAsync(scheduledToHandBack).ConfigureAwait(false);
        }

        return unrecoverableReceived;
    }

    private static bool _IsProcessLocalRuntimeWork(ConsumerExecutorDescriptor? descriptor) =>
        descriptor is not null
        && (
            string.IsNullOrWhiteSpace(descriptor.ConsumerIdentity)
            || string.IsNullOrWhiteSpace(descriptor.MessageContractVersion)
        );

    private async Task _DrainUnrecoverableReceivedWorkAsync(List<ReceivedDispatchWork> items, TimeSpan timeout)
    {
        using var drainCts =
            timeout > TimeSpan.Zero
                ? new CancellationTokenSource(timeout, _backoffClock)
                : new CancellationTokenSource();
        if (timeout <= TimeSpan.Zero)
        {
            await drainCts.CancelAsync().ConfigureAwait(false);
        }

        foreach (var work in items)
        {
            if (drainCts.Token.IsCancellationRequested)
            {
                _ReleaseHalfOpenProbe(work.Message);
                continue;
            }

            await _ProcessReceivedMessageAsync(work, drainCts.Token).ConfigureAwait(false);
        }
    }

    private async Task _ReleaseAbandonedAsync(IEnumerable<RetryDispatchAttempt> attempts)
    {
        try
        {
            await RetryDispatchAttempt.ReleaseAbandonedBatchAsync(attempts).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.ProcessorStopFailed(ex, nameof(Dispatcher));
        }
    }

    private int _CalculateBatchSize()
    {
        // If configured explicitly, use it (clamped to valid range)
        if (_options.PublishBatchSize.HasValue)
        {
            return Math.Clamp(_options.PublishBatchSize.Value, 1, 500);
        }

        // Auto-calculate using logarithmic formula with bounds
        // Low traffic (< 1K/sec): 10-50
        // Medium traffic (1K-10K/sec): 50-200
        // High traffic (> 10K/sec): 100-500
        return Math.Min(500, Math.Max(10, (int)Math.Log2(_publishChannelSize) * 10));
    }

    private void _ReleaseHalfOpenProbe(MediumMessage message)
    {
        if (_circuitBreaker is null || message.ProbeEpoch <= 0 || !message.TryClaimProbeRelease(out var epoch))
        {
            return;
        }

        _circuitBreaker.ReleaseHalfOpenProbe(CircuitBreakerKeys.For(message), epoch);
    }

    private async ValueTask<bool> _WriteToChannelAsync<T>(
        Channel<T> channel,
        T item,
        CancellationToken cancellationToken = default
    )
    {
        // Guard against post-dispose access. Two pre/post-dispose shapes to cover:
        //   (1) Pre-start / never-initialized:  `_tasksCts is null`
        //   (2) Post-dispose: `_disposed == true`. DisposeAsync only flips the flag and disposes
        //       the CTS; it does not null `_tasksCts`, so `_tasksCts is null` does NOT catch this.
        //       Accessing `_tasksCts.Token` after dispose throws ObjectDisposedException, which
        //       the callers (EnqueueToExecute / EnqueueToPublish) do not catch.
        // Producing an OCE in both shapes keeps the catch contract uniform: a write after dispose
        // unwinds as benign cancellation, not as an unhandled exception escaping the dispatch loop.
        if (_tasksCts is null || _disposed)
        {
            throw new OperationCanceledException(
                "Dispatcher is not started or has been disposed.",
                _DispatcherStoppedToken
            );
        }

        if (channel.Writer.TryWrite(item))
        {
            return true;
        }

        // A concurrent DisposeAsync between the guard above and CreateLinkedTokenSource below
        // can still race ObjectDisposedException out of the access to _tasksCts.Token.
        // Convert any such race to OCE so the catch contract holds end-to-end.
        CancellationTokenSource linkedCts;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_tasksCts.Token, cancellationToken);
        }
        catch (ObjectDisposedException ex)
        {
            throw new OperationCanceledException("Dispatcher was disposed during write.", ex, _DispatcherStoppedToken);
        }

        try
        {
            while (await channel.Writer.WaitToWriteAsync(linkedCts.Token).ConfigureAwait(false))
            {
                if (channel.Writer.TryWrite(item))
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            linkedCts.Dispose();
        }
    }

    #endregion

    private readonly record struct PublishedDispatchWork(
        MediumMessage Message,
        RetryDispatchAttempt? RetryAttempt,
        bool IsScheduled = false
    );

    private readonly record struct ReceivedDispatchWork(
        MediumMessage Message,
        ConsumerExecutorDescriptor? Descriptor,
        RetryDispatchAttempt? RetryAttempt
    );
}
