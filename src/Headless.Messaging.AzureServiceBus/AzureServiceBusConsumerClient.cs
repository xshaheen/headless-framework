// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Headless.Checks;
using Headless.Hosting;
using Headless.Messaging.AzureServiceBus.Helpers;
using Headless.Messaging.Transport;
using Headless.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.AzureServiceBus;

internal sealed class AzureServiceBusConsumerClient(
    ILogger logger,
    string subscriptionName,
    byte groupConcurrent,
    IOptions<AzureServiceBusMessagingOptions> options,
    IServiceProvider serviceProvider,
    IAzureServiceBusClientPool clientPool,
    MessageLane lane = MessageLane.Bus,
    ConsumerSubscriptionKind kind = ConsumerSubscriptionKind.Competing,
    bool provisionsTopology = false
) : IConsumerClient
{
    // Headless must settle only after durable receive storage and handler outcome are known.
    private const bool _AutoCompleteMessages = false;

    // A malformed envelope never reaches the core, so it has no poison record: the dead-letter subqueue is the only
    // place it can still be inspected.
    private const string _MalformedEnvelopeReason = "MalformedEnvelope";

    private const string _TransportName = "Azure Service Bus";

    // How long disposing the client, rather than a shutdown with the core's budget, waits for running handlers.
    private static readonly TimeSpan _ShutdownDrainTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long Azure keeps an every-instance subscription nobody receives from: the shortest idle period Azure allows,
    /// and so the longest a crashed process leaves its subscription behind.
    /// </summary>
    internal static readonly TimeSpan EveryInstanceAutoDeleteOnIdle = TimeSpan.FromMinutes(5);

    private readonly bool _everyInstance = kind is ConsumerSubscriptionKind.EveryInstance;
    private int _recoveringSubscription;
    private IReadOnlyList<string> _subscribedMessageNames = [];

    // The message names this client subscribed, which are also its addresses: the Bus lane's Subject (its correlation
    // rule filters on the name) and the Queue lane's queue. Replaced, never mutated, so a handler reads it lock-free.
    private IReadOnlySet<string> _arrivalNames = new HashSet<string>(StringComparer.Ordinal);
    private Func<CancellationToken, Task>? _onReestablished;

    private readonly TransportEnvelopeGate _envelopeGate = serviceProvider.GetService<TransportEnvelopeGate>()
        ?? TransportEnvelopeGate.Strict;

    private readonly AzureServiceBusMessagingOptions _asbOptions = Argument.IsNotNull(options.Value);
#pragma warning disable CA2213 // Fix makes the code worse: an in-flight ConnectAsync can still release it after shutdown, and SemaphoreSlim holds no unmanaged handle until AvailableWaitHandle is read.
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
#pragma warning restore CA2213
    private readonly SemaphoreSlim _semaphore = new(groupConcurrent);
    private readonly ConsumerPauseGate _pauseGate = new();
    private readonly BrokerReachabilityReporter _reachability = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The error handler hands ListeningAsync the missing entity here. It is a result and not a fault, so a client that is
    // stopped before it reads the result leaves no unobserved exception.
    private readonly TaskCompletionSource<ResourceProvisioningException> _entityMissing = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    private readonly Lock _processorLock = new();
    private int _disposed;
    private int _hasStartedProcessing;
    private int _listeningStopped;

    // Pauses stop the processors and resumes restart them one after another on this chain, so a restart never runs
    // beside a stop. A processor's stop waits for every handler it dispatched, whichever circuit identity it serves, so
    // neither a pause nor a resume waits on the chain: each appends its step and returns. Its tail never faults.
    private readonly Lock _transitionLock = new();
    private Task _transitions = Task.CompletedTask;
    private ServiceBusAdministrationClient? _administrationClient;

#pragma warning disable CA2213 // Justification: shared client owned and disposed by AzureServiceBusClientPool
    private ServiceBusClient? _serviceBusClient;
#pragma warning restore CA2213
#pragma warning disable CA2213 // False positive: _CloseAsync takes ownership under _processorLock and disposes it.
    private ServiceBusProcessorFacade? _serviceBusProcessor;
#pragma warning restore CA2213
    private readonly List<ServiceBusProcessorFacade> _queueProcessors = [];

    // The entity the recovery probe peeks: the first one a processor reads, which shares the namespace with the rest.
    private (string EntityPath, string? Subscription)? _probeTarget;
    private readonly DisposeSignal _disposeSignal = new();
    private int _probing;

    public Func<TransportMessage, object?, Task>? OnMessageCallback { get; set; }

    public Action<LogMessageEventArgs>? OnLogCallback { get; set; }

    public void AttachCallbacks(Func<TransportMessage, object?, Task>? onMessage, Action<LogMessageEventArgs>? onLog)
    {
        OnMessageCallback = onMessage;
        OnLogCallback = onLog;
    }

    public void AttachReestablishedCallback(Func<CancellationToken, Task>? onReestablished)
    {
        Volatile.Write(ref _onReestablished, onReestablished);
    }

    public BrokerAddress BrokerAddress =>
        ServiceBusHelpers.GetBrokerAddress(_asbOptions.ConnectionString, _asbOptions.Namespace);

    public async ValueTask SubscribeAsync(
        IEnumerable<string> messageNames,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(messageNames);

        await ConnectAsync(cancellationToken).ConfigureAwait(false);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var names = messageNames.ToList();

        if (lane == MessageLane.Queue)
        {
            // Each call adds queue processors, so the queues it names join the ones already open.
            Volatile.Write(
                ref _arrivalNames,
                new HashSet<string>(Volatile.Read(ref _arrivalNames).Concat(names), StringComparer.Ordinal)
            );

            foreach (var messageName in names)
            {
                var queueName = AzureServiceBusPhysicalAddress.Queue(_asbOptions.HostPrefix, messageName);
                CheckValidQueueName(queueName);
                await _EnsureQueueProcessorAsync(queueName, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        // Each call replaces the subscription's rules, so the names it gives replace the ones before. A SQL filter's
        // rule name is not a message name, so it never names an arrival.
        Volatile.Write(ref _arrivalNames, new HashSet<string>(names, StringComparer.Ordinal));

        var ruleNames = AzureServiceBusTopology.RuleNames(_asbOptions, names);

        if (_everyInstance)
        {
            _subscribedMessageNames = ruleNames;
            await _ProvisionEveryInstanceSubscriptionAsync(ruleNames, cancellationToken).ConfigureAwait(false);
            return;
        }

        // A registered subscription's rules are the deployment's: resources provision reconciles them, and the host
        // only checks them. Only a subscription an IRuntimeSubscriber added writes its own.
        if (provisionsTopology)
        {
            await _SyncRulesAsync(ruleNames, cancellationToken).ConfigureAwait(false);
        }
    }

    // An every-instance subscription belongs to this process, so it is created on first subscribe rather than when the
    // client connects: the topology-only client the core creates and disposes never subscribes and leaves nothing.
    // Returns whether this call created it, which only then means messages published meanwhile were lost.
    private async Task<bool> _ProvisionEveryInstanceSubscriptionAsync(
        IReadOnlyList<string> ruleNames,
        CancellationToken cancellationToken
    )
    {
        try
        {
            bool created;
            try
            {
                // Created with its first rule instead of the default match-all rule, so the subscription never
                // receives messages this process does not consume.
                created = await AzureServiceBusTopology
                    .EnsureSubscriptionAsync(
                        _administrationClient!,
                        _asbOptions,
                        AzureServiceBusTopology.SubscriptionOptions(
                            _asbOptions,
                            _asbOptions.TopicPath,
                            subscriptionName,
                            EveryInstanceAutoDeleteOnIdle,
                            AzureServiceBusTopologyProvisioner.RequiresSessions(_asbOptions, _asbOptions.TopicPath)
                        ),
                        ruleNames.Count == 0 ? null : ruleNames[0],
                        logger,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (Exception e) when (AzureServiceBusTopology.IsNotFound(e))
            {
                // The subscription is this process's own, so the entity missing is the shared topic it hangs under,
                // which only resources provision creates.
                throw new ResourceProvisioningException(
                    $"Azure Service Bus topic '{_asbOptions.TopicPath}' does not exist, so the every-instance "
                        + $"subscription '{subscriptionName}' cannot be created on it. "
                        + AzureServiceBusTopology.ProvisionHint,
                    e
                );
            }

            await _SyncRulesAsync(ruleNames, cancellationToken).ConfigureAwait(false);

            return created;
        }
        catch (UnauthorizedAccessException e)
        {
            throw new InvalidOperationException(
                $"Azure Service Bus could not create the every-instance subscription '{subscriptionName}' on topic "
                    + $"'{_asbOptions.TopicPath}': every-instance consumers need Manage rights on the namespace, because "
                    + "each process creates and deletes a subscription of its own.",
                e
            );
        }
    }

    private Task _SyncRulesAsync(IReadOnlyCollection<string> ruleNames, CancellationToken cancellationToken) =>
        AzureServiceBusTopology.SyncRulesAsync(
            _administrationClient!,
            _asbOptions,
            _asbOptions.TopicPath,
            subscriptionName,
            ruleNames,
            logger,
            cancellationToken
        );

    public async ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        await ConnectAsync(cancellationToken).ConfigureAwait(false);

        List<ServiceBusProcessorFacade> processors;
        lock (_processorLock)
        {
            if (_disposed != 0)
            {
                return;
            }

            processors =
                lane == MessageLane.Queue ? [.. _queueProcessors]
                : _serviceBusProcessor is not null ? [_serviceBusProcessor]
                : [];
        }

        foreach (var processor in processors)
        {
            if (processor.IsSessionProcessor)
            {
                processor.ProcessSessionMessageAsync += _ServiceBusProcessor_ProcessSessionMessageAsync;
            }
            else
            {
                processor.ProcessMessageAsync += _ServiceBusProcessor_ProcessMessageAsync;
            }

            processor.ProcessErrorAsync += _ServiceBusProcessor_ProcessErrorAsync;
        }

        Task initialStart;
        bool startedPaused;
        lock (_transitionLock)
        {
            startedPaused = _pauseGate.IsPaused;
            Volatile.Write(ref _hasStartedProcessing, 1);
            initialStart = _AppendTransitionUnderLock(() =>
                _StartProcessorsIfActiveAsync(processors, cancellationToken)
            );
        }

        if (startedPaused)
        {
            // Complete readiness immediately when starting under an open circuit so restart/startup does not block.
            _ready.TrySetResult();
        }

        // The processors receive on their own threads, so this call is only the loop's lifetime: it ends when the caller
        // stops listening, or with the error for an entity that no longer exists, which tells the core to rebuild the
        // subscription. Keeping startup inside the same cleanup ensures a cancelled or partially-failed startup stops any
        // started processor and blocks a later resume from restarting an exited listener.
        try
        {
            await initialStart.WaitAsync(cancellationToken).ConfigureAwait(false);
            _ready.TrySetResult();

            throw await _entityMissing.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stop receiving now, without waiting: a processor's stop waits for every handler it dispatched, and those
            // still settle through it, because only shutdown closes the processors. A later resume must not restart
            // processors that nothing listens to any more.
            Volatile.Write(ref _listeningStopped, 1);
            if (Volatile.Read(ref _disposed) == 0)
            {
                _ = _AppendTransition(() => _StopProcessorsAsync([.. processors]));
            }
        }
        catch
        {
            Volatile.Write(ref _listeningStopped, 1);
            if (Volatile.Read(ref _disposed) == 0)
            {
                _ = _AppendTransition(() => _StopProcessorsAsync([.. processors]));
            }

            throw;
        }
    }

    public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default)
    {
        return new ValueTask(_ready.Task.WaitAsync(cancellationToken));
    }

    public async ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default)
    {
        var commitInput = (AzureServiceBusConsumerCommitInput)sender!;
        await commitInput.CompleteMessageAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default)
    {
        var commitInput = (AzureServiceBusConsumerCommitInput)sender!;
        await commitInput.AbandonMessageAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DeadLetterAsync(
        object? sender,
        string reason,
        string? description,
        CancellationToken cancellationToken = default
    )
    {
        var commitInput = (AzureServiceBusConsumerCommitInput)sender!;
        await commitInput.DeadLetterMessageAsync(reason, description, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask PauseAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!await _pauseGate.PauseAsync().ConfigureAwait(false))
        {
            return;
        }

        // A processor's stop does not return until every handler it dispatched has returned, and the circuit breaker
        // pauses from inside the handler whose failure tripped it. Awaiting the stop there would wait on the caller
        // itself forever, so the pause only starts it.
        List<ServiceBusProcessorFacade> processors = [.. _GetProcessors()];
        _ = _AppendTransition(() => _StopProcessorsAsync(processors));
    }

    private async Task _StopProcessorsAsync(List<ServiceBusProcessorFacade> processors)
    {
        try
        {
            // Not the caller's token: the stop outlives the call that started it.
            await Task.WhenAll(processors.ConvertAll(static processor => processor.StopProcessingAsync()))
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ConsumeError,
                    Reason = $"Failed to stop Azure Service Bus processors: {e.GetBaseException()}",
                }
            );
        }
    }

    public async ValueTask ResumeAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // ASB is push-based — release the gate first (only affects startup gating),
        // then restart the processor which delivers messages via callbacks.
        if (!await _pauseGate.ResumeAsync().ConfigureAwait(false))
        {
            return;
        }

        // A processor still stopping reports IsProcessing and would be skipped, then finish stopping and stay stopped, so
        // the restart runs after the stop. That stop drains every running handler, including a long one of another
        // circuit identity sharing this client, and the circuit's apply gate is held while this call runs: a resume
        // that waited for it would hold up every pause and resume of that client behind an unrelated handler. Only a
        // restart with no stop ahead of it runs in this call, so its failure still reaches the caller.
        bool stopPending;
        Task restart;

        lock (_transitionLock)
        {
            if (Volatile.Read(ref _hasStartedProcessing) == 0)
            {
                return;
            }

            stopPending = !_transitions.IsCompleted;
            restart = _AppendTransitionUnderLock(() =>
                _RestartProcessorsAsync(stopPending, stopPending ? CancellationToken.None : cancellationToken)
            );
        }

        if (!stopPending)
        {
            await restart.ConfigureAwait(false);
        }
    }

    private async Task _StartProcessorsIfActiveAsync(
        IReadOnlyList<ServiceBusProcessorFacade> processors,
        CancellationToken cancellationToken
    )
    {
        foreach (var processor in processors)
        {
            if (
                Volatile.Read(ref _disposed) != 0
                || Volatile.Read(ref _listeningStopped) != 0
                || _pauseGate.IsPaused
                || cancellationToken.IsCancellationRequested
            )
            {
                return;
            }

            if (processor.IsProcessing)
            {
                continue;
            }

            await processor.StartProcessingAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private Task _AppendTransition(Func<Task> step)
    {
        lock (_transitionLock)
        {
            return _AppendTransitionUnderLock(step);
        }
    }

    private Task _AppendTransitionUnderLock(Func<Task> step)
    {
        var transition = _RunAfterAsync(_transitions, step);

        // The tail only orders the next step: a failure belongs to whoever awaits the step, or is logged by it.
        _transitions = transition.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

        return transition;
    }

    private static async Task _RunAfterAsync(Task previous, Func<Task> step)
    {
        await previous.ConfigureAwait(false);
        await step().ConfigureAwait(false);
    }

    private async Task _RestartProcessorsAsync(bool deferred, CancellationToken cancellationToken)
    {
        // A pause that came after this resume, a shutdown, or the end of listening wins: the processors stay stopped.
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _listeningStopped) != 0 || _pauseGate.IsPaused)
        {
            return;
        }

        try
        {
            foreach (var processor in _GetProcessors())
            {
                if (processor.IsProcessing)
                {
                    continue;
                }

                await processor.StartProcessingAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        // Nothing awaits a restart that waited for a stop, so it logs its own failure. A start opens no connection, so
        // it fails only on a processor closed by a shutdown that began after the check above.
        catch (Exception e) when (deferred)
        {
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ConsumeError,
                    Reason = $"Failed to restart Azure Service Bus processors after a pause: {e.GetBaseException()}",
                }
            );
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync(_ShutdownDrainTimeout).ConfigureAwait(false);
    }

    // A processor's stop waits, without a bound, for every handler it dispatched, so the processors already track the
    // in-flight handlers and the client bounds that wait instead. A handler still running when the budget is spent keeps
    // its message lock and can still settle, because the processors close, and this client's own resources are
    // released, only once it returns; until then the stop runs detached.
    public async ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        lock (_processorLock)
        {
            if (_disposed != 0)
            {
                return;
            }

            _disposed = 1;
        }

        _pauseGate.Release();
        _ready.TrySetCanceled(CancellationToken.None);
        await _disposeSignal.CancelAsync().ConfigureAwait(false);

        var closing = _CloseAsync();

        try
        {
            // Measured on the real clock: the wait is for network I/O and handlers, not for anything the app schedules.
            await closing
                .WaitAsync(timeout > TimeSpan.Zero ? timeout : TimeSpan.Zero, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _ = closing.ContinueWith(
                static (task, state) =>
                    ((AzureServiceBusConsumerClient)state!).OnLogCallback?.Invoke(
                        new LogMessageEventArgs
                        {
                            LogType = MqLogType.ConsumeError,
                            Reason =
                                $"Azure Service Bus processors failed to close after shutdown gave up on them: {task.Exception!.GetBaseException()}",
                        }
                    ),
                this,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );

            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ConsumeError,
                    Reason =
                        "Timed out stopping Azure Service Bus processors with handlers still running; they close once those handlers return.",
                }
            );
        }
    }

    // Every processor stops at once, so none keeps receiving while another waits for its handlers.
    private async Task _CloseAsync()
    {
        try
        {
            List<ServiceBusProcessorFacade> processors;
            lock (_processorLock)
            {
                processors = [.. _queueProcessors];
                _queueProcessors.Clear();

                if (_serviceBusProcessor is not null)
                {
                    processors.Add(_serviceBusProcessor);
                    _serviceBusProcessor = null;
                }
            }

            await Task.WhenAll(processors.ConvertAll(static processor => processor.DisposeAsync().AsTask()))
                .ConfigureAwait(false);
        }
        finally
        {
            // The ServiceBusClient is shared and pool-owned; other consumers and the publish
            // transports keep using it after this consumer stops. Only processors are ours.
            _semaphore.Dispose();
            _disposeSignal.Dispose();
        }
    }

    // Set the moment a probe starts, well before its first peek, so a test can see a wrongly started probe at once
    // instead of waiting out the back-off that precedes the peek.
    internal bool IsProbing => Volatile.Read(ref _probing) != 0;

    // The processor reports a success only by delivering a message, so an idle consumer whose broker came back would read
    // unreachable until traffic arrived. After a failure, one probe loop peeks the entity on a real-time back-off until a
    // peek reaches Service Bus or a delivery reports the recovery first. A healthy client never probes.
    private void _StartRecoveryProbe()
    {
        if (
            Volatile.Read(ref _disposed) != 0
            || _probeTarget is null
            || _serviceBusClient is null
            || Interlocked.CompareExchange(ref _probing, 1, 0) != 0
        )
        {
            return;
        }

        _ = _ProbeUntilReachableAsync(_serviceBusClient, _probeTarget.Value, _disposeSignal.Token);
    }

    private async Task _ProbeUntilReachableAsync(
        ServiceBusClient serviceBusClient,
        (string EntityPath, string? Subscription) target,
        CancellationToken cancellationToken
    )
    {
        var backoff = new ReconnectBackoff();

        try
        {
            while (_reachability.HasPendingFailure && await backoff.WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    var receiver = target.Subscription is null
                        ? serviceBusClient.CreateReceiver(target.EntityPath)
                        : serviceBusClient.CreateReceiver(target.EntityPath, target.Subscription);

                    await using (receiver.ConfigureAwait(false))
                    {
                        // A peek reads without locking or settling, so it changes nothing a consumer would see.
                        await receiver.PeekMessageAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                    }

                    _reachability.ReportSuccess(OnLogCallback);

                    return;
                }
                catch (Exception ex)
                    when (!cancellationToken.IsCancellationRequested
                        && (
                            (ex is ServiceBusException && !AzureServiceBusFailures.IsUnreachable(ex))
                            || ex is UnauthorizedAccessException
                        )
                    )
                {
                    // Service Bus answered the peek with a refusal (for example MessagingEntityNotFound or
                    // UnauthorizedAccessException), proving the namespace is reachable again.
                    _reachability.ReportSuccess(OnLogCallback);

                    return;
                }
#pragma warning disable CA1031 // False positive: a failed peek is the outage the loop waits out; it tries again after the back-off.
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    // Still unreachable.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client is being disposed.
        }
        finally
        {
            Volatile.Write(ref _probing, 0);

            // Re-check after clearing _probing: a failure reported while the probe was exiting saw _probing == 1 and
            // skipped starting a new probe.
            if (
                Volatile.Read(ref _disposed) == 0
                && !cancellationToken.IsCancellationRequested
                && _reachability.HasPendingFailure
            )
            {
                _StartRecoveryProbe();
            }
        }
    }

    private void _ReleaseSemaphore()
    {
        if (groupConcurrent > 0)
        {
            try
            {
                _semaphore.Release();
            }
            catch (SemaphoreFullException)
            {
                // Defensive: ignore over-release
            }
        }
    }

    private Task _ServiceBusProcessor_ProcessErrorAsync(ProcessErrorEventArgs args)
    {
        var exceptionMessage =
            $"- Identifier: {args.Identifier}"
            + Environment.NewLine
            + $"- Entity Path: {args.EntityPath}"
            + Environment.NewLine
            + $"- Executing ErrorSource: {args.ErrorSource}"
            + Environment.NewLine
            + $"- Exception: {args.Exception}";

        var logArgs = new LogMessageEventArgs { LogType = MqLogType.ExceptionReceived, Reason = exceptionMessage };

        // The processor can report an error before the core attaches its log callback; the client's logger keeps it.
        if (OnLogCallback is { } onLog)
        {
            onLog(logArgs);
        }
        else
        {
            logger.ProcessorErrorWithoutCallback(args.Exception, args.ErrorSource, args.EntityPath);
        }

        // The processor retries a lost receive on its own. Only a failed receive or session accept that could not reach
        // Service Bus indicates a broker outage; a refusal the service answered (such as a missing entity, authorization
        // denial, or quota/throttling) or a settlement/handler callback says nothing about reaching the namespace.
        if (
            args.ErrorSource is ServiceBusErrorSource.Receive or ServiceBusErrorSource.AcceptSession
            && AzureServiceBusFailures.IsUnreachable(args.Exception)
        )
        {
            _reachability.ReportFailure(OnLogCallback, args.Exception);
            _StartRecoveryProbe();
        }

        if (!AzureServiceBusTopology.IsNotFound(args.Exception))
        {
            return Task.CompletedTask;
        }

        if (_everyInstance)
        {
            return _RecoverEveryInstanceSubscriptionAsync(args.CancellationToken);
        }

        // The deployment owns a competing consumer's queue or subscription, so the client cannot recreate it, and the
        // processor would retry a receive that keeps failing while the subscription still counts as healthy. Ending
        // listening lets the core mark it failed and rebuild it until the entity exists. A settlement can fail this way
        // too, but only the receive decides whether the client can still consume.
        if (args.ErrorSource is ServiceBusErrorSource.Receive or ServiceBusErrorSource.AcceptSession)
        {
            _entityMissing.TrySetResult(
                new ResourceProvisioningException(
                    $"Azure Service Bus entity '{args.EntityPath}' does not exist. {AzureServiceBusTopology.ProvisionHint}",
                    args.Exception
                )
            );
        }

        return Task.CompletedTask;
    }

    // Azure deletes an every-instance subscription nobody received from for the idle period, which a connection lost
    // for that long causes. The processor then keeps failing on the missing entity, so the client recreates the
    // subscription and reports it: whatever was published in between is gone.
    private async Task _RecoverEveryInstanceSubscriptionAsync(CancellationToken cancellationToken)
    {
        if (
            Volatile.Read(ref _disposed) != 0
            || _administrationClient is null
            || Interlocked.CompareExchange(ref _recoveringSubscription, 1, 0) != 0
        )
        {
            return;
        }

        try
        {
            var recreated = await _ProvisionEveryInstanceSubscriptionAsync(_subscribedMessageNames, cancellationToken)
                .ConfigureAwait(false);

            // A missing-entity error while the subscription still exists (a transient lookup failure, or a sibling
            // error already recovered it) lost nothing, so it must not make the consumer flush its state again.
            var onReestablished = Volatile.Read(ref _onReestablished);
            if (recreated && onReestablished is not null)
            {
                await onReestablished(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The processor reports the next failure, which retries the recovery.
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ExceptionReceived,
                    Reason = $"Azure Service Bus could not recreate subscription '{subscriptionName}': {e.Message}",
                }
            );
        }
        finally
        {
            Volatile.Write(ref _recoveringSubscription, 0);
        }
    }

    private async Task _ServiceBusProcessor_ProcessMessageAsync(ProcessMessageEventArgs arg)
    {
        // A delivered message is the only receive success the processor exposes, so it is what ends an outage.
        _reachability.ReportSuccess(OnLogCallback);

        var commitInput = new AzureServiceBusConsumerCommitInput(arg);
        if (
            await _ReadTransportMessageAsync(arg.Message, arg.EntityPath, commitInput).ConfigureAwait(false) is
            { } context
        )
        {
            await _DispatchAsync(context, commitInput, arg.CancellationToken).ConfigureAwait(false);
        }
    }

    // A queue-lane client runs one processor per queue, so the semaphore keeps their sum within the consumer's
    // concurrency; with a single processor it never waits.
    private async Task _DispatchAsync(
        TransportMessage context,
        AzureServiceBusConsumerCommitInput commitInput,
        CancellationToken cancellationToken
    )
    {
        if (groupConcurrent == 0)
        {
            await OnMessageCallback!(context, commitInput).ConfigureAwait(false);
            return;
        }

        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await OnMessageCallback!(context, commitInput).ConfigureAwait(false);
        }
        finally
        {
            _ReleaseSemaphore();
        }
    }

    private async Task _ServiceBusProcessor_ProcessSessionMessageAsync(ProcessSessionMessageEventArgs arg)
    {
        // A delivered message is the only receive success the processor exposes, so it is what ends an outage.
        _reachability.ReportSuccess(OnLogCallback);

        var commitInput = new AzureServiceBusConsumerCommitInput(arg);
        if (
            await _ReadTransportMessageAsync(arg.Message, arg.EntityPath, commitInput).ConfigureAwait(false) is
            { } context
        )
        {
            await _DispatchAsync(context, commitInput, arg.CancellationToken).ConfigureAwait(false);
        }
    }

    // A custom headers builder is application code that may call another service, so its failure says nothing about the
    // message: the delivery is abandoned for Service Bus to hand over again, and the entity's max delivery count
    // dead-letters it once the failure outlasts the delivery budget. Only the envelope check's own failure is a verdict on
    // the message, and it dead-letters at once.
    private async Task<TransportMessage?> _ReadTransportMessageAsync(
        ServiceBusReceivedMessage message,
        string entityPath,
        AzureServiceBusConsumerCommitInput commitInput
    )
    {
        var headers = _ConvertHeaders(message);

        try
        {
            _ApplyCustomHeaders(message, headers);
        }
        catch (Exception exception)
        {
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ConsumeError,
                    Reason =
                        $"Azure Service Bus custom headers builder failed; message abandoned for redelivery: {exception.GetType().Name}",
                }
            );
            await commitInput.AbandonMessageAsync(CancellationToken.None).ConfigureAwait(false);

            return null;
        }

        try
        {
            return _CreateTransportMessage(message, entityPath, headers);
        }
        catch (Exception exception)
        {
            _LogMalformedEnvelope(exception);
            await commitInput
                .DeadLetterMessageAsync(_MalformedEnvelopeReason, exception.GetType().Name, CancellationToken.None)
                .ConfigureAwait(false);

            return null;
        }
    }

    private void _LogMalformedEnvelope(Exception exception)
    {
        OnLogCallback?.Invoke(
            new LogMessageEventArgs
            {
                LogType = MqLogType.ConsumeError,
                Reason = $"Malformed Azure Service Bus transport envelope dead-lettered: {exception.GetType().Name}",
            }
        );
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_serviceBusProcessor != null || (lane == MessageLane.Queue && _serviceBusClient != null))
        {
            return;
        }

        await _connectionLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (_serviceBusProcessor == null && (lane != MessageLane.Queue || _serviceBusClient == null))
            {
                // Shared, pool-owned resources: processors created from this client multiplex the
                // same AMQP connection as the publish senders. This client is never disposed here.
                _serviceBusClient = clientPool.GetClient();

                // A process creates its own every-instance subscription, and a runtime subscription its shared
                // entities; every other client only receives from what resources provision created.
                if (provisionsTopology || _everyInstance)
                {
                    _administrationClient = clientPool.GetAdministrationClient();
                }

                if (lane == MessageLane.Bus && provisionsTopology)
                {
                    await _ProvisionRuntimeBusTopologyAsync(_administrationClient!, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (Volatile.Read(ref _disposed) != 0 || lane == MessageLane.Queue)
                {
                    return;
                }

                var processor = _CreateProcessor(_asbOptions.TopicPath, subscriptionName);
                var disposed = false;
                lock (_processorLock)
                {
                    if (_disposed != 0)
                    {
                        disposed = true;
                    }
                    else
                    {
                        _serviceBusProcessor = processor;
                    }
                }

                if (disposed)
                {
                    await processor.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    // The topics a runtime subscription publishes through and its subscription on each, as resources provision would
    // create them for a registered one. An every-instance subscription is created by SubscribeAsync, and only on the
    // topic the processor reads, so the per-process name never lands on a topic nothing receives from.
    private async Task _ProvisionRuntimeBusTopologyAsync(
        ServiceBusAdministrationClient administrationClient,
        CancellationToken cancellationToken
    )
    {
        foreach (var (topicPath, subscribe, enableSessions) in AzureServiceBusTopologyProvisioner.Topics(_asbOptions))
        {
            await AzureServiceBusTopology
                .EnsureTopicAsync(administrationClient, topicPath, logger, cancellationToken)
                .ConfigureAwait(false);

            if (subscribe && !_everyInstance)
            {
                await AzureServiceBusTopology
                    .EnsureSubscriptionAsync(
                        administrationClient,
                        _asbOptions,
                        AzureServiceBusTopology.SubscriptionOptions(
                            _asbOptions,
                            topicPath,
                            subscriptionName,
                            _asbOptions.SubscriptionAutoDeleteOnIdle,
                            enableSessions
                        ),
                        firstRule: null,
                        logger,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task _EnsureQueueProcessorAsync(string queueName, CancellationToken cancellationToken)
    {
        await ConnectAsync(cancellationToken).ConfigureAwait(false);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // A registered consumer's queue is the deployment's; only a runtime subscription creates its own.
        if (provisionsTopology && _administrationClient is not null)
        {
            await AzureServiceBusTopology
                .EnsureQueueAsync(
                    _administrationClient,
                    AzureServiceBusTopology.QueueOptions(_asbOptions, queueName),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var processor = _CreateProcessor(queueName, topicSubscription: null);
        var disposed = false;
        lock (_processorLock)
        {
            if (_disposed != 0)
            {
                disposed = true;
            }
            else
            {
                _queueProcessors.Add(processor);
            }
        }

        if (disposed)
        {
            await processor.DisposeAsync().ConfigureAwait(false);
        }
    }

    // The consumer's concurrency sizes the processor itself: the semaphore in the handler only caps the sum across the
    // processors of one queue-lane client, so a processor capped below it would leave the consumer's concurrency unused.
    // A session processor takes one message at a time per session, which keeps each session in order, and spends the
    // concurrency on sessions instead.
    private sealed class DisposeSignal : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();

        public DisposeSignal() => Token = _cts.Token;

        public CancellationToken Token { get; }

        public Task CancelAsync() => _cts.CancelAsync();

        public void Dispose() => _cts.Dispose();
    }

    private ServiceBusProcessorFacade _CreateProcessor(string entityPath, string? topicSubscription)
    {
        _probeTarget ??= (entityPath, topicSubscription);
        var concurrency = Math.Max(1, (int)groupConcurrent);
        var useSessions = topicSubscription is null
            ? _asbOptions.EnableSessions
            : AzureServiceBusTopologyProvisioner.RequiresSessions(_asbOptions, entityPath);

        if (!useSessions)
        {
            var processorOptions = new ServiceBusProcessorOptions
            {
                AutoCompleteMessages = _AutoCompleteMessages,
                MaxConcurrentCalls = concurrency,
                PrefetchCount = _asbOptions.PrefetchCount,
                MaxAutoLockRenewalDuration = _asbOptions.MaxAutoLockRenewalDuration,
            };

            return new ServiceBusProcessorFacade(
                serviceBusProcessor: topicSubscription is null
                    ? _serviceBusClient!.CreateProcessor(entityPath, processorOptions)
                    : _serviceBusClient!.CreateProcessor(entityPath, topicSubscription, processorOptions)
            );
        }

        var sessionOptions = new ServiceBusSessionProcessorOptions
        {
            AutoCompleteMessages = _AutoCompleteMessages,
            MaxConcurrentSessions = concurrency,
            MaxConcurrentCallsPerSession = 1,
            PrefetchCount = _asbOptions.PrefetchCount,
            MaxAutoLockRenewalDuration = _asbOptions.MaxAutoLockRenewalDuration,
            SessionIdleTimeout = _asbOptions.SessionIdleTimeout,
        };

        return new ServiceBusProcessorFacade(
            serviceBusSessionProcessor: topicSubscription is null
                ? _serviceBusClient!.CreateSessionProcessor(entityPath, sessionOptions)
                : _serviceBusClient!.CreateSessionProcessor(entityPath, topicSubscription, sessionOptions)
        );
    }

    private List<ServiceBusProcessorFacade> _GetProcessors()
    {
        lock (_processorLock)
        {
            List<ServiceBusProcessorFacade> processors = [with(_queueProcessors.Count + 1)];
            if (_serviceBusProcessor is not null)
            {
                processors.Add(_serviceBusProcessor);
            }

            processors.AddRange(_queueProcessors);
            return processors;
        }
    }

    #region private methods

    private static Dictionary<string, string?> _ConvertHeaders(ServiceBusReceivedMessage message)
    {
        var headers = message.ApplicationProperties.ToDictionary(
            x => x.Key,
            y => y.Value?.ToString(),
            StringComparer.Ordinal
        );

        return headers;
    }

    // A custom headers builder overwrites what the wire carries, so it can correct or translate a foreign producer's
    // headers before the gate fills only what is still missing.
    private void _ApplyCustomHeaders(ServiceBusReceivedMessage message, Dictionary<string, string?> headers)
    {
        if (_asbOptions.CustomHeadersBuilder is null)
        {
            return;
        }

        foreach (var customHeader in _asbOptions.CustomHeadersBuilder(message, serviceProvider))
        {
            headers[customHeader.Key] = customHeader.Value;
        }
    }

    // Every failure here settles the delivery as a malformed envelope.
    private TransportMessage _CreateTransportMessage(
        ServiceBusReceivedMessage message,
        string entityPath,
        Dictionary<string, string?> headers
    )
    {
        // Stamped after the custom headers builder so neither the wire nor the builder can choose the address.
        headers[Headers.TransportAddress] = entityPath;

        _envelopeGate.Admit(
            headers,
            new EnvelopeArrival(_TransportName, lane, _ResolveArrivalName(message, entityPath)),
            (Message: message, EntityPath: entityPath),
            static state => ReadNativeFacts(state.Message, state.EntityPath)
        );

        return new TransportMessage(headers, message.Body);
    }

    private string? _ResolveArrivalName(ServiceBusReceivedMessage message, string entityPath)
    {
        // A Queue-lane queue carries the host prefix in front of its message name; a Bus subject is the message name.
        var address =
            lane == MessageLane.Queue
                ? AzureServiceBusPhysicalAddress.QueueMessageName(_asbOptions.HostPrefix, entityPath)
                : message.Subject;

        return address is not null && Volatile.Read(ref _arrivalNames).Contains(address) ? address : null;
    }

    /// <summary>
    /// Reads the identity of a delivery that has no Headless message id: the producer's <c>MessageId</c>, else the
    /// entity's sequence number, which every redelivery keeps, paired with the enqueue time, which differs once the
    /// entity is recreated and its sequence numbers restart.
    /// </summary>
    internal static NativeEnvelopeFacts ReadNativeFacts(ServiceBusReceivedMessage message, string entityPath)
    {
        var enqueuedTime = message.EnqueuedTime;

        return new NativeEnvelopeFacts(
            string.IsNullOrWhiteSpace(message.MessageId) ? null : message.MessageId,
            NativeEnvelopeFacts.Position(
                "asb",
                entityPath,
                message.SequenceNumber.ToString(CultureInfo.InvariantCulture),
                enqueuedTime.UtcTicks.ToString(CultureInfo.InvariantCulture)
            ),
            enqueuedTime == default ? null : enqueuedTime
        );
    }

    internal static void CheckValidSubscriptionName(string subscriptionName)
    {
        const char pathDelimiter = '/';
        const int ruleNameMaximumLength = 50;
        char[] invalidEntityPathCharacters = ['@', '?', '#', '*'];

        if (string.IsNullOrWhiteSpace(subscriptionName))
        {
            throw new ArgumentException("Subscribe name cannot be null or whitespace.", nameof(subscriptionName));
        }

        // "\" will be converted to "/" on the REST path anyway. Gateway/REST do not
        // have to worry about the begin/end slash problem, so this is purely a client side check.
        var tmpName = subscriptionName.Replace('\\', pathDelimiter);
        if (tmpName.Length > ruleNameMaximumLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(subscriptionName),
                $"Subscribe name '{subscriptionName}' exceeds the '{ruleNameMaximumLength}' character limit."
            );
        }

        if (
            tmpName.StartsWith(pathDelimiter, StringComparison.Ordinal)
            || tmpName.EndsWith(pathDelimiter, StringComparison.Ordinal)
        )
        {
            throw new ArgumentException(
                $"The subscribe name cannot contain '/' as prefix or suffix. The supplied value is '{subscriptionName}'.",
                nameof(subscriptionName)
            );
        }

        if (tmpName.Contains(pathDelimiter, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The subscribe name '{subscriptionName}' contains an invalid character '{pathDelimiter}'.",
                nameof(subscriptionName)
            );
        }

        foreach (var uriSchemeKey in invalidEntityPathCharacters)
        {
            if (subscriptionName.Contains(uriSchemeKey, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"'{subscriptionName}' contains character '{uriSchemeKey}' which is not allowed because it is reserved in the Uri scheme.",
                    nameof(subscriptionName)
                );
            }
        }
    }

    internal static void CheckValidQueueName(string queueName)
    {
        const char pathDelimiter = '/';
        const int queueNameMaximumLength = 260;
        char[] invalidEntityPathCharacters = ['@', '?', '#', '*'];

        if (string.IsNullOrWhiteSpace(queueName))
        {
            throw new ArgumentException("Queue name cannot be null or whitespace.", nameof(queueName));
        }

        var tmpName = queueName.Replace('\\', pathDelimiter);
        if (tmpName.Length > queueNameMaximumLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(queueName),
                $"Queue name '{queueName}' exceeds the '{queueNameMaximumLength}' character limit."
            );
        }

        if (
            tmpName.StartsWith(pathDelimiter, StringComparison.Ordinal)
            || tmpName.EndsWith(pathDelimiter, StringComparison.Ordinal)
        )
        {
            throw new ArgumentException(
                $"The queue name cannot contain '/' as prefix or suffix. The supplied value is '{queueName}'.",
                nameof(queueName)
            );
        }

        foreach (var uriSchemeKey in invalidEntityPathCharacters)
        {
            if (queueName.Contains(uriSchemeKey, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"'{queueName}' contains character '{uriSchemeKey}' which is not allowed because it is reserved in the Uri scheme.",
                    nameof(queueName)
                );
            }
        }
    }

    #endregion private methods
}

internal static partial class AzureServiceBusConsumerClientLog
{
    [LoggerMessage(
        EventId = 3030,
        Level = LogLevel.Warning,
        Message = "Azure Service Bus processor reported a {ErrorSource} error on {EntityPath} before a log callback was attached"
    )]
    internal static partial void ProcessorErrorWithoutCallback(
        this ILogger logger,
        Exception exception,
        ServiceBusErrorSource errorSource,
        string entityPath
    );
}
