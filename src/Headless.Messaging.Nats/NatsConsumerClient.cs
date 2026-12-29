// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Threading.Channels;
using Headless.Checks;
using Headless.Hosting;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Headless.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace Headless.Messaging.Nats;

internal sealed class NatsConsumerClient(
    string name,
    byte groupConcurrent,
    IOptions<NatsMessagingOptions> options,
    IServiceProvider serviceProvider,
    Func<string, ConsumerConfig, CancellationToken, Task<INatsJSConsumer>>? consumerFactory = null,
    MessageLane lane = MessageLane.Bus,
    TimeProvider? timeProvider = null,
    Func<NatsConnection, Task>? connect = null,
    Func<NatsConnection, ValueTask>? disposeConnection = null,
    ConsumerSubscriptionKind kind = ConsumerSubscriptionKind.Competing,
    bool provisionsTopology = false
) : IConsumerClient
{
    private readonly Lock _receiveLock = new();
    private readonly NatsMessagingOptions _natsOptions = Argument.IsNotNull(options.Value);

    private readonly NatsStreamProvisioner _streamProvisioner = new(
        options,
        externalSubjects: _ResolveExternalSubjects(serviceProvider)
    );

    private readonly NatsConsumerTopology _topology = new(
        name,
        lane,
        Argument.IsNotNull(options.Value),
        _ResolveExternalSubjects(serviceProvider),
        serviceProvider
    );

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    // Tests build the client without a container, and a client without raw routes keeps the strict header check.
    private readonly TransportEnvelopeGate _envelopeGate = serviceProvider.GetService<TransportEnvelopeGate>()
        ?? TransportEnvelopeGate.Strict;

    private readonly SemaphoreSlim? _semaphore = groupConcurrent > 0 ? new SemaphoreSlim(groupConcurrent) : null;

    // Tracks every running handler, the inline one included, so shutdown drains them before it disposes the semaphore
    // and the connection their settlement needs. The core stops a client without awaiting its listening task, so an
    // untracked inline handler would acknowledge on a disposed connection and its message would run again.
    private readonly InFlightHandlerTracker _inFlightHandlers = new();

    // Cancelled when shutdown starts, so a delivery waiting for a handler slot gives up instead of starting a handler
    // after the drain looked. Pre-caches its token so concurrent consume loops never hit ObjectDisposedException.
    private readonly StoppingSignal _stopping = new();

#pragma warning disable CA2213 // Fix makes the code worse: PauseAsync/ResumeAsync serialize through this gate without disposing it while held; SemaphoreSlim allocates no WaitHandle unless AvailableWaitHandle is read.
    private readonly SemaphoreSlim _pauseTransitionLock = new(1, 1);
#pragma warning restore CA2213

    private string? _brokerEndpoint;

    // Bounded drain budget on shutdown. Aligned with the default AckWait (30s): a handler still
    // running past this would have its message redelivered by JetStream anyway (at-least-once).
    private static readonly TimeSpan _ShutdownDrainTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The transport name malformed-envelope reasons carry.</summary>
    internal const string TransportDisplayName = "NATS";

    /// <summary>The header JetStream deduplicates publishes on; Headless sets it to the message ID.</summary>
    internal const string NatsMsgIdHeader = "Nats-Msg-Id";

    // The first server release that parses "+TERM <reason>"; earlier ones match the exact "+TERM" bytes only.
    private static readonly Version _TerminateReasonServerVersion = new(2, 10, 4);

    // The longest a drain waits for the server to confirm the unsubscribe; see ConnectAsync.
    private static readonly TimeSpan _MaxDrainPingTimeout = TimeSpan.FromSeconds(1);

    // How long one pull request lives on the server. The consume loop re-pulls before it expires, so this bounds only
    // how long a pull the server lost stays unnoticed; 30 s is the nats.go and NATS.Net default.
    private static readonly TimeSpan _PullExpires = TimeSpan.FromSeconds(30);

    // The server sends a heartbeat this often on an idle pull, and NATS.Net reports a timeout after two missed ones, so a
    // dead pull or connection shows up within ten seconds instead of the 30 s NATS.Net derives from the expiry.
    private static readonly TimeSpan _PullIdleHeartbeat = TimeSpan.FromSeconds(5);

#pragma warning disable CA2213 // Disposal is deferred until the tokenless SDK connection attempt settles.
    private NatsConnection? _connection;
#pragma warning restore CA2213
    private Task? _connectTask;
    private NatsJSContext? _jsContext;
    private ReceiveTokenState _receiveTokenState = new();
    private IEnumerable<string>? _subscribedMessageNames;
    private volatile NatsArrivalNames _arrivalNames = NatsArrivalNames.Empty;
    private int _disposed;
    private int _openPulls;

    // Set by ConnectAsync for an every-instance client, which listens on core subscriptions instead of JetStream.
    private NatsEveryInstanceListener? _everyInstance;

    public Func<TransportMessage, object?, Task>? OnMessageCallback { get; set; }

    public Action<LogMessageEventArgs>? OnLogCallback { get; set; }

    public void AttachCallbacks(Func<TransportMessage, object?, Task>? onMessage, Action<LogMessageEventArgs>? onLog)
    {
        OnMessageCallback = onMessage;
        OnLogCallback = onLog;
    }

    public void AttachReestablishedCallback(Func<CancellationToken, Task>? onReestablished)
    {
        OnReestablished = onReestablished;
    }

    /// <summary>Whether shutdown has started; a listener stops reporting to the consumer from then on.</summary>
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Completes once the client receives; the every-instance listener completes it for its subscriptions.</summary>
    internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The pause gate every receive loop waits on.</summary>
    internal ConsumerPauseGate PauseGate { get; } = new();

    /// <summary>
    /// The JetStream consumes that still hold a pull subscription. A pause cancels each one, and it closes only after its
    /// drain: the client unsubscribes, the server confirms with a PONG, and any message the pull already carried goes
    /// back to the stream. At zero the server has no pull left to hand this client a message.
    /// </summary>
    internal int OpenPullCount => Volatile.Read(ref _openPulls);

    /// <summary>The core's re-established callback, reported when the subscription may have missed messages.</summary>
    internal Func<CancellationToken, Task>? OnReestablished { get; private set; }

    public BrokerAddress BrokerAddress => new("nats", _brokerEndpoint ??= _ResolveBrokerEndpoint());

    private string _ResolveBrokerEndpoint()
    {
        if (_natsOptions.ConnectionFactory is not null)
        {
            return serviceProvider.GetRequiredService<INatsConnectionPool>().ServersAddress;
        }

        return serviceProvider.GetService<INatsConnectionPool>()?.ServersAddress
            ?? BrokerAddressDisplay.FormatMany(_natsOptions.BuildNatsOpts().Url);
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        // MaxReconnectRetry = 0 does not disable reconnect: NATS.Net only enforces the limit when it is positive, so
        // 0 (like the -1 default) retries without limit and the SDK re-sends every SUB on reconnect. A competing
        // client's JetStream consumer is durable, so its consume loop resumes on the reconnected socket, and a loop
        // that keeps failing trips MaxConsecutiveConsumeFailures and surfaces for a supervised rebuild. An
        // every-instance client learns about the gap through ConnectionOpened below. The circuit breaker is
        // per-message and never observes connection-level faults.
        // A connection the application supplied decides the servers and credentials; the consumer copies its options
        // onto a socket of its own (see NatsMessagingOptions.UseConnection).
        var baseOpts = _natsOptions.ConnectionFactory is null
            ? _natsOptions.BuildNatsOpts()
            : serviceProvider.GetRequiredService<INatsConnectionPool>().ConnectionOpts;
        // A pause or shutdown drains each pull (DrainOnCancel), and NATS.Net waits up to DrainPingTimeout for the
        // server's PONG under no caller token. Its five-second default outlasts a short shutdown budget, so it is
        // capped here; a message still on the wire when the cap expires redelivers after AckWait. The range check
        // also caps Timeout.InfiniteTimeSpan, which is negative.
        var drainPingTimeout =
            baseOpts.DrainPingTimeout >= TimeSpan.Zero && baseOpts.DrainPingTimeout < _MaxDrainPingTimeout
                ? baseOpts.DrainPingTimeout
                : _MaxDrainPingTimeout;
        var opts = baseOpts with { MaxReconnectRetry = 0, DrainPingTimeout = drainPingTimeout };

        var connection = new NatsConnection(opts);
        _connection = connection;

        if (kind is ConsumerSubscriptionKind.EveryInstance)
        {
            _everyInstance = new NatsEveryInstanceListener(this, name, _timeProvider, connection);
        }

        var connectTask = connect?.Invoke(connection) ?? connection.ConnectAsync().AsTask();
        _connectTask = connectTask;

        await connectTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        _jsContext = new NatsJSContext(connection);
    }

    public async ValueTask<ICollection<string>> FetchMessageNamesAsync(
        IEnumerable<string> messageNames,
        CancellationToken cancellationToken = default
    )
    {
        // Materialize once: the source is consumed by provisioning and the return value, so a lazy
        // input would otherwise be enumerated twice.
        var names = messageNames.AsIReadOnlyList();

        // A registered subscription's streams are the deployment's, made by resources provision; only a runtime
        // subscription, which no deploy step knows, creates its own.
        if (provisionsTopology)
        {
            await _streamProvisioner
                .EnsureAsync(_jsContext!, lane, names, ResolveShardedMessageNames(names), cancellationToken)
                .ConfigureAwait(false);
        }

        return [.. names];
    }

    internal static IReadOnlyList<string> BuildConsumerSubjects(
        IEnumerable<string> messageNames,
        ISet<string> shardedMessageNames
    )
    {
        return _BuildSubjects(messageNames, shardedMessageNames);
    }

    // A consumer filters on each message's own subject plus, for a sharded name, the 'base.>' wildcard. The stream it
    // reads from covers these: a derived stream carries the whole stream key (NatsStreamProvisioner.BuildStreamSubjects),
    // and a declared stream is chosen because its subjects cover the name.
    private static List<string> _BuildSubjects(IEnumerable<string> messageNames, ISet<string> shardedMessageNames)
    {
        Argument.IsNotNull(messageNames);
        Argument.IsNotNull(shardedMessageNames);

        var subjects = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var messageName in messageNames)
        {
            if (seen.Add(messageName))
            {
                subjects.Add(messageName);
            }

            if (shardedMessageNames.Contains(messageName))
            {
                var shardedSubject = $"{messageName}.>";
                if (seen.Add(shardedSubject))
                {
                    subjects.Add(shardedSubject);
                }
            }
        }

        return subjects;
    }

    // Removes subjects covered by a broader wildcard ('*' or '>') in the same set. JetStream rejects a stream config
    // whose subject list overlaps (e.g. "orders.*" with "orders.placed", or "a.b.>" with "a.b.foo"), so a union that
    // mixes a wildcard with subjects it already covers collapses to the covering wildcard. A bare token equal to a
    // '.>' wildcard's base (e.g. "a.b" vs "a.b.>") is NOT covered and is kept.
    internal static List<string> PruneOverlappingSubjects(IEnumerable<string> subjects)
    {
        var all = subjects.Distinct(StringComparer.Ordinal).ToList();

        return
        [
            .. all.Where(subject =>
                !all.Exists(other =>
                    !string.Equals(other, subject, StringComparison.Ordinal)
                    && NatsStreamReconciliation.Covers(other, subject)
                )
            ),
        ];
    }

    public ValueTask SubscribeAsync(IEnumerable<string> messageNames, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(messageNames);
        cancellationToken.ThrowIfCancellationRequested();

        var names = messageNames.ToList();
        var derivedNames = names.Where(name => ExternalBinding(name) is null).ToList();
        _subscribedMessageNames = names;
        _arrivalNames = NatsArrivalNames.Create(
            lane,
            derivedNames,
            ResolveShardedMessageNames(derivedNames),
            _LaneMessageNames(),
            names.Select(ExternalBinding).OfType<NatsExternalBinding>(),
            _natsOptions.HostPrefix
        );

        return ValueTask.CompletedTask;
    }

    /// <summary>Returns the external subject binding of a message on this client's lane, if it has one.</summary>
    /// <summary>The host isolation prefix this client's subjects and durables carry, or empty for none.</summary>
    internal string HostPrefix => _natsOptions.HostPrefix;

    internal void RecordEveryInstanceDrop(string identity, string errorType) =>
        TransportMetrics.RecordEveryInstanceDrop(serviceProvider, identity, errorType);

    internal NatsExternalBinding? ExternalBinding(string messageName) => _topology.ExternalBinding(messageName);

    // Tests build the client without a container; such a client binds no external subject.
    private static NatsExternalSubjects _ResolveExternalSubjects(IServiceProvider serviceProvider) =>
        serviceProvider.GetService<NatsExternalSubjects>() ?? NatsExternalSubjects.Empty;

    private IEnumerable<string> _LaneMessageNames()
    {
        var metadata = serviceProvider.GetService<IMessageMetadataRegistry>();

        return metadata is null
            ? []
            : metadata
                .GetAll()
                .Where(route => route.Route.Lane == lane && ExternalBinding(route.Route.MessageName) is null)
                .Select(route => route.Route.MessageName);
    }

    public async ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (kind is ConsumerSubscriptionKind.EveryInstance)
        {
            var everyInstance = _everyInstance
                ?? throw new InvalidOperationException("ConnectAsync must complete before the NATS consumer listens.");
            await everyInstance.ListenAsync(_subscribedMessageNames!, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var listeningCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Group by the stream each name lives on (a declared stream, or the one derived from the name), so every
        // durable consumer is created on the stream that carries its subject.
        var streamGroups = _subscribedMessageNames!.GroupBy(
            x => _streamProvisioner.StreamName(lane, x),
            StringComparer.Ordinal
        );
        var tasks = new List<Task>();
        var startupTasks = new List<Task>();

        foreach (var streamGroup in streamGroups)
        {
            var streamName = streamGroup.Key;
            foreach (var binding in ConsumerBindings(streamGroup))
            {
                var consumerConfig = _topology.BuildConsumerConfig(binding);

                var startupReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                startupTasks.Add(startupReady.Task);
                tasks.Add(
                    _ConsumeDurableAsync(
                        streamName,
                        consumerConfig,
                        binding.LegacyDurables,
                        startupReady,
                        listeningCts.Token
                    )
                );
            }
        }

        if (startupTasks.Count == 0)
        {
            Ready.TrySetResult();
        }
        else
        {
            try
            {
                await Task.WhenAll(startupTasks).ConfigureAwait(false);
            }
            catch
            {
                await listeningCts.CancelAsync().ConfigureAwait(false);

                // A sibling subject may already be using the linked token. Join all loops before the
                // token source leaves scope, while preserving the original startup failure.
                try
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
#pragma warning disable ERP022 // The outer startup exception is the actionable failure and is rethrown below.
                catch
                {
                    // ignored
                }
#pragma warning restore ERP022

                throw;
            }

            Ready.TrySetResult();
        }

        if (tasks.Count == 0)
        {
            // Nothing to pull, but the loop still lives until the caller stops it: a returned listener reads as a dead
            // one.
            await WaitUntilCanceledAsync(_timeProvider, cancellationToken).ConfigureAwait(false);
            return;
        }

        // A durable's loop only completes on shutdown or an unrecoverable failure. Stop its sibling
        // loops when either happens so Task.WhenAll cannot hide the failure behind still-running durables.
        _ = await Task.WhenAny(tasks).ConfigureAwait(false);
        await listeningCts.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    // Returns once cancellationToken is canceled, for a listener with nothing to read.
    internal static async Task WaitUntilCanceledAsync(TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        try
        {
            await timeProvider.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped by the caller.
        }
    }

    /// <inheritdoc cref="NatsConsumerTopology.ConsumerFilters" />
    internal List<(string DurableKey, string Subject)> ConsumerFilters(IEnumerable<string> messageNames) =>
        _topology.ConsumerFilters(messageNames);

    /// <inheritdoc cref="NatsConsumerTopology.ConsumerBindings" />
    internal List<NatsDurableBinding> ConsumerBindings(IEnumerable<string> messageNames) =>
        _topology.ConsumerBindings(messageNames);

    /// <inheritdoc cref="NatsConsumerTopology.ResolveShardedMessageNames" />
    internal HashSet<string> ResolveShardedMessageNames(IEnumerable<string> messageNames) =>
        _topology.ResolveShardedMessageNames(messageNames);

    public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default)
    {
        return new ValueTask(Ready.Task.WaitAsync(cancellationToken));
    }

    private async Task _ConsumeDurableAsync(
        string streamName,
        ConsumerConfig consumerConfig,
        IReadOnlyList<string> legacyDurables,
        TaskCompletionSource startupReady,
        CancellationToken cancellationToken
    )
    {
        var maxConsecutiveFailures = _natsOptions.MaxConsecutiveConsumeFailures;
        var ackWait = consumerConfig.AckWait;

        // Written by the consume loop and by NATS.Net's notification loop, so every access is interlocked.
        var consecutiveFailures = 0;

        // Escalates a run of consecutive consume-loop failures into a supervised restart. Only a delivered message
        // resets the counter: every failure rebinds the durable, so a bind proves nothing about the consume, and
        // resetting on it would let a consume that fails after each bind spin forever. A genuinely stuck loop — e.g. a
        // dead, non-reconnecting connection whose error is not one of the classified connection-failure types — trips
        // it. Surfaces a BrokerConnectionException (which the consumer register treats as a
        // terminal broker fault), faulting startupReady and logging the ConnectError itself so every call site
        // terminates identically.
        void RecordConsumeFailureOrThrow(Exception failure)
        {
            var failures = Interlocked.Increment(ref consecutiveFailures);
            if (failures < maxConsecutiveFailures)
            {
                return;
            }

            var terminal = new BrokerConnectionException(failure);

            startupReady.TrySetException(terminal);
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ConnectError,
                    Reason = string.Create(
                        CultureInfo.InvariantCulture,
                        $"NATS consume loop for stream '{streamName}' failed {failures} times consecutively, terminating listener for supervised restart: {failure}"
                    ),
                }
            );

            throw terminal;
        }

        // NATS.Net re-pulls on its own after missed heartbeats, so a silent pull never ends the consume; counting each
        // timeout toward the streak is what hands a pull that stays silent back for a rebuild. An exception thrown here
        // ends the consume with that exception. A deleted consumer is not a notification: the consume throws, and the
        // loop below counts it and binds the durable again.
        Task OnConsumeNotificationAsync(INatsJSNotification notification, CancellationToken _)
        {
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.AsyncErrorEvent,
                    Reason = $"NATS consume notification for stream '{streamName}': {notification.Name}",
                }
            );

            if (notification is NatsJSTimeoutNotification)
            {
                RecordConsumeFailureOrThrow(
                    new TimeoutException($"NATS pull on stream '{streamName}' missed its idle heartbeats.")
                );
            }

            return Task.CompletedTask;
        }

        var consumeOpts = BuildConsumeOpts(groupConcurrent, OnConsumeNotificationAsync);

        try
        {
            await _ConsumeDurableLoopAsync(
                    streamName,
                    consumerConfig,
                    legacyDurables,
                    consumeOpts,
                    ackWait,
                    startupReady,
                    RecordConsumeFailureOrThrow,
                    () => Interlocked.Exchange(ref consecutiveFailures, 0),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancelled while awaiting retry backoff between bind attempts.
        }
        finally
        {
            if (!startupReady.Task.IsCompleted)
            {
                startupReady.TrySetCanceled(cancellationToken);
            }
        }
    }

    private async Task _ConsumeDurableLoopAsync(
        string streamName,
        ConsumerConfig consumerConfig,
        IReadOnlyList<string> legacyDurables,
        NatsJSConsumeOpts consumeOpts,
        TimeSpan ackWait,
        TaskCompletionSource startupReady,
        Action<Exception> recordConsumeFailureOrThrow,
        Action resetConsecutiveFailures,
        CancellationToken cancellationToken
    )
    {
        var readyReported = false;
        var retryDelay = TimeSpan.FromSeconds(1);

        // A disposed client stops for good: its connection is gone, so binding again could only fail.
        while (!cancellationToken.IsCancellationRequested && !IsDisposed)
        {
            try
            {
                var consumer =
                    consumerFactory is not null
                        ? await consumerFactory(streamName, consumerConfig, cancellationToken).ConfigureAwait(false)
                    // A registered subscription's durable is the deployment's: bind the one resources provision made.
                    : provisionsTopology
                        ? await NatsDurableBinder
                            .BindAsync(
                                _jsContext!,
                                streamName,
                                consumerConfig,
                                legacyDurables,
                                _LogTransportWarning,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    : await NatsDurableBinder
                        .RequireAsync(_jsContext!, streamName, consumerConfig, cancellationToken)
                        .ConfigureAwait(false);

                var effectiveAckWait = consumer.Info?.Config?.AckWait is { Ticks: > 0 } liveAckWait
                    ? liveAckWait
                    : ackWait;

                if (!readyReported)
                {
                    readyReported = true;
                    startupReady.TrySetResult();
                }

                void OnMessageReceived()
                {
                    resetConsecutiveFailures();
                    retryDelay = TimeSpan.FromSeconds(1);
                }

                while (!cancellationToken.IsCancellationRequested && !IsDisposed)
                {
                    await PauseGate.WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                    if (cancellationToken.IsCancellationRequested || IsDisposed)
                    {
                        break;
                    }

                    using var receiveLease = AcquireReceiveLease(cancellationToken);

                    if (groupConcurrent > 1)
                    {
                        await using var dispatcher = new BufferedDeliveryDispatcher(this, receiveLease.Token);
                        await _ConsumeWithBackpressureAsync(
                                consumer,
                                consumeOpts,
                                effectiveAckWait,
                                dispatcher,
                                OnMessageReceived,
                                receiveLease.Token,
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await _ConsumeDirectAsync(
                                consumer,
                                consumeOpts,
                                effectiveAckWait,
                                OnMessageReceived,
                                receiveLease.Token,
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }

                    if (cancellationToken.IsCancellationRequested || IsDisposed)
                    {
                        break;
                    }

                    if (receiveLease.Token.IsCancellationRequested)
                    {
                        // Drained for a pause; the gate holds the loop until a resume renews the lease.
                        continue;
                    }

                    // ConsumeAsync ends without cancellation only when the server ended the pull subscription.
                    throw new NatsJSException($"NATS consume on stream '{streamName}' ended without cancellation.");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                startupReady.TrySetCanceled(cancellationToken);
                break;
            }
            catch (ObjectDisposedException) when (IsDisposed)
            {
                break;
            }
            catch (ResourceProvisioningException ex)
            {
                // The stream or durable is missing or stale: retrying cannot create it, so the listener stops with the
                // error naming resources provision, and readiness reports it. The server answered, so this is no
                // connect error: reporting one would count a reachable broker as down.
                startupReady.TrySetException(ex);

                throw;
            }
            catch (BrokerConnectionException)
            {
                // Raised by the consecutive-failure cap, which already faulted startupReady and logged the
                // ConnectError. The NATS SDK never throws this framework type, so catching it here uniquely
                // matches the cap signal; propagate so the listener terminates and the consumer register
                // rebuilds this client on a fresh connection.
                throw;
            }
            catch (Exception ex) when (_IsConnectionFailure(ex))
            {
                // Reconnect is deliberately owned by ConsumerRegister. Let the receive loop
                // terminate so its health watchdog can replace this failed client.
                startupReady.TrySetException(ex);
                OnLogCallback?.Invoke(
                    new LogMessageEventArgs
                    {
                        LogType = MqLogType.ConnectError,
                        Reason =
                            $"NATS connection failed for stream '{streamName}', terminating listener for supervised restart: {ex}",
                    }
                );

                throw;
            }
            catch (NatsJSApiException ex)
            {
                // A 4xx JetStream API error (such as permissions violation or invalid request) is a refusal the server
                // answered, not an outage; only 5xx server failures report ConnectError or escalate into a
                // BrokerConnectionException toward broker reachability.
                if (ex.Error.Code >= 500)
                {
                    recordConsumeFailureOrThrow(ex);
                }

                OnLogCallback?.Invoke(
                    new LogMessageEventArgs
                    {
                        LogType = ex.Error.Code >= 500 ? MqLogType.ConnectError : MqLogType.AsyncErrorEvent,
                        Reason = $"JetStream API error for stream '{streamName}', will retry: {ex}",
                    }
                );

                retryDelay = NextBackoff(retryDelay, floor: TimeSpan.FromSeconds(5));
                await _timeProvider.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                recordConsumeFailureOrThrow(ex);

                OnLogCallback?.Invoke(
                    new LogMessageEventArgs
                    {
                        LogType = MqLogType.ExceptionReceived,
                        Reason = $"Consumer error for stream '{streamName}', will retry: {ex}",
                    }
                );

                retryDelay = NextBackoff(retryDelay);
                await _timeProvider.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // Single-slot (concurrency 0 or 1) pull loop: MaxMsgs is 1 and ThresholdMsgs is 0, so NATS.Net never holds an
    // unread message while this loop waits on the single handler slot, and every pulled message is already wrapped in
    // NatsJSDelivery before waiting.
    private async Task _ConsumeDirectAsync(
        INatsJSConsumer consumer,
        NatsJSConsumeOpts consumeOpts,
        TimeSpan effectiveAckWait,
        Action onMessageReceived,
        CancellationToken leaseToken,
        CancellationToken cancellationToken
    )
    {
        Interlocked.Increment(ref _openPulls);

        try
        {
            // DrainOnCancel: a pause or shutdown cancels the lease token, NATS.Net stops pulling and still yields what
            // it already buffered, so every pulled message is settled below instead of waiting out its AckWait.
            await foreach (
                var msg in consumer
                    .ConsumeAsync(NatsRawSerializer<ReadOnlyMemory<byte>>.Default, consumeOpts, leaseToken)
                    .ConfigureAwait(false)
            )
            {
                onMessageReceived();

                if (leaseToken.IsCancellationRequested || _stopping.IsCancellationRequested)
                {
                    await _ReleaseUndispatchedAsync(msg).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    await _DispatchMessageAsync(msg, effectiveAckWait, leaseToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                    when (leaseToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    // Paused while waiting for the slot: _DispatchMessageAsync already released msg; keep draining.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Listener stopping.
        }
        catch (OperationCanceledException)
            when (leaseToken.IsCancellationRequested || _stopping.IsCancellationRequested)
        {
            // Lease paused or shutdown started.
        }
        finally
        {
            // NATS.Net ends the enumeration only after it drained or disposed the pull subscription.
            Interlocked.Decrement(ref _openPulls);
        }
    }

    // Concurrent (concurrency > 1) pull loop: reads every message off ConsumeAsync immediately and wraps it in
    // NatsJSDelivery so in-progress heartbeats run from receipt. When every handler slot is busy, cancels the local
    // pull token so NATS.Net stops refilling and drains what it already buffered into our heartbeated queue, keeping
    // total held deliveries bounded by MaxMsgs plus the in-flight handlers until the queue empties.
    private async Task _ConsumeWithBackpressureAsync(
        INatsJSConsumer consumer,
        NatsJSConsumeOpts consumeOpts,
        TimeSpan effectiveAckWait,
        BufferedDeliveryDispatcher dispatcher,
        Action onMessageReceived,
        CancellationToken leaseToken,
        CancellationToken cancellationToken
    )
    {
        while (!leaseToken.IsCancellationRequested && !IsDisposed && !_stopping.IsCancellationRequested)
        {
            using var pullCts = CancellationTokenSource.CreateLinkedTokenSource(leaseToken, _stopping.Token);
            var backpressured = false;

            Interlocked.Increment(ref _openPulls);

            try
            {
                await foreach (
                    var msg in consumer
                        .ConsumeAsync(NatsRawSerializer<ReadOnlyMemory<byte>>.Default, consumeOpts, pullCts.Token)
                        .ConfigureAwait(false)
                )
                {
                    onMessageReceived();

                    if (leaseToken.IsCancellationRequested || _stopping.IsCancellationRequested)
                    {
                        await _ReleaseUndispatchedAsync(msg).ConfigureAwait(false);
                        continue;
                    }

#pragma warning disable CA2000 // Ownership transfers to dispatcher, which disposes on completion or refusal.
                    var delivery = new NatsJSDelivery(msg, effectiveAckWait, _timeProvider, _LogAckProgressFailure);
#pragma warning restore CA2000

                    var buffered = await dispatcher.EnqueueOrDispatchAsync(delivery).ConfigureAwait(false);
                    if (buffered && !backpressured)
                    {
                        backpressured = true;
                        await pullCts.CancelAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
                when (backpressured && !leaseToken.IsCancellationRequested && !_stopping.IsCancellationRequested)
            {
                // A pull ended by backpressure cancellation rather than draining quietly.
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
                when (leaseToken.IsCancellationRequested || _stopping.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                // NATS.Net ends the enumeration only after it drained or disposed the pull subscription.
                Interlocked.Decrement(ref _openPulls);
            }

            if (!backpressured)
            {
                // Ended by lease cancellation, shutdown, or the server ending the pull; let the outer loop classify.
                return;
            }

            try
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(leaseToken, _stopping.Token);
                await dispatcher.WaitUntilEmptyAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
                when (leaseToken.IsCancellationRequested || _stopping.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>
    /// The pull settings of one subject's consume. Each pull requests at most the handler concurrency (one for a
    /// sequential client) and refills once half the batch is read while handlers keep up. When every handler slot is
    /// busy, the concurrent consume loop drains the pull into its heartbeated buffer and pauses pulling until that
    /// buffer empties, keeping total held deliveries bounded by <c>MaxMsgs</c> plus the in-flight handlers.
    /// </summary>
    internal static NatsJSConsumeOpts BuildConsumeOpts(
        int concurrency,
        Func<INatsJSNotification, CancellationToken, Task>? notificationHandler
    )
    {
        var maxMsgs = Math.Max(1, concurrency);

        return new NatsJSConsumeOpts
        {
            MaxMsgs = maxMsgs,
            ThresholdMsgs = maxMsgs / 2,
            Expires = _PullExpires,
            IdleHeartbeat = _PullIdleHeartbeat,
            DrainOnCancel = true,
            NotificationHandler = notificationHandler,
        };
    }

    // A message pulled after the consume was told to stop goes straight back to the stream, so it redelivers now (to
    // this consumer after a resume, or to another instance) instead of after AckWait.
    private async Task _ReleaseUndispatchedAsync(INatsJSMsg<ReadOnlyMemory<byte>> msg)
    {
        try
        {
            await msg.NakAsync(cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.AsyncErrorEvent,
                    Reason = $"NATS message release on stop failed; it redelivers after AckWait: {ex}",
                }
            );
        }
    }

    private static bool _IsConnectionFailure(Exception exception)
    {
        return exception
            is NatsConnectionFailedException
                or NatsJSConnectionException
                or NatsException { InnerException: SocketException or IOException };
    }

    private ValueTask _DispatchMessageAsync(
        INatsJSMsg<ReadOnlyMemory<byte>> msg,
        TimeSpan ackWait,
        CancellationToken cancellationToken
    )
    {
        return DispatchEnvelopeAsync(msg.Subject, msg.Headers, msg.Data, msg, msg, cancellationToken, ackWait);
    }

    // A JetStream delivery is its own settlement token. A core delivery passes the core message instead, which
    // CommitAsync and RejectAsync ignore: an every-instance subscription neither acknowledges nor redelivers.
    internal async ValueTask DispatchEnvelopeAsync(
        string subject,
        NatsHeaders? natsHeaders,
        ReadOnlyMemory<byte> data,
        INatsJSMsg<ReadOnlyMemory<byte>>? jsMsg,
        object settlement,
        CancellationToken cancellationToken,
        TimeSpan ackWait = default
    )
    {
        // Reports the delivery in progress from receipt, so the wait for a handler slot counts as well as the handler.
#pragma warning disable CA2000 // False positive: every path below disposes it, the concurrent one inside the handler task it moves to.
        var delivery = jsMsg is null ? null : new NatsJSDelivery(jsMsg, ackWait, _timeProvider, _LogAckProgressFailure);
#pragma warning restore CA2000

        if (_semaphore is not null)
        {
            bool entered;
            try
            {
                entered = await _TryEnterSlotAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (delivery is not null)
            {
                await _RefuseUndispatchedAsync(delivery).ConfigureAwait(false);
                throw;
            }

            if (!entered)
            {
                await _RefuseUndispatchedAsync(delivery).ConfigureAwait(false);
                return;
            }

            if (!_TryBeginHandler(out var handlerDone))
            {
                _ReleaseSemaphore();
                await _RefuseUndispatchedAsync(delivery).ConfigureAwait(false);
                return;
            }

            _StartConcurrentHandler(subject, natsHeaders, data, delivery, delivery ?? settlement, handlerDone);
        }
        else
        {
            if (!_TryBeginHandler(out var handlerDone))
            {
                await _RefuseUndispatchedAsync(delivery).ConfigureAwait(false);
                return;
            }

            try
            {
                await _ProcessEnvelopeAsync(subject, natsHeaders, data, delivery, delivery ?? settlement)
                    .ConfigureAwait(false);
            }
            finally
            {
                if (delivery is not null)
                {
                    await delivery.DisposeAsync().ConfigureAwait(false);
                }

                handlerDone.TrySetResult();
            }
        }
    }

    private void _StartConcurrentHandler(
        string subject,
        NatsHeaders? natsHeaders,
        ReadOnlyMemory<byte> data,
        NatsJSDelivery? delivery,
        object settlement,
        TaskCompletionSource handlerDone
    )
    {
        var handlerTask = Task.Run(
            async () =>
            {
                try
                {
                    await _ProcessEnvelopeAsync(subject, natsHeaders, data, delivery, settlement).ConfigureAwait(false);
                }
                finally
                {
                    if (delivery is not null)
                    {
                        await delivery.DisposeAsync().ConfigureAwait(false);
                    }

                    _ReleaseSemaphore();
                    handlerDone.TrySetResult();
                }
            },
            CancellationToken.None // Ensure semaphore release even if cancellation is requested during handler execution
        );

        _ObserveBackgroundHandler(handlerTask);
    }

    private bool _TryEnterSlotImmediately()
    {
        if (_stopping.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            return _semaphore!.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    // Waits for a handler slot until shutdown starts; false when shutdown refused the delivery.
    private async ValueTask<bool> _TryEnterSlotAsync(CancellationToken cancellationToken)
    {
        if (_stopping.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
            await _semaphore!.WaitAsync(linked.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            // Shutdown already disposed the slot semaphore or the stopping token: it stopped dispatching.
            return false;
        }
    }

    // A completion source stands in for the handler, so the shutdown drain sees it before any of the handler runs; it
    // always completes successfully, and the handler's own faults surface where they already do.
    private bool _TryBeginHandler([NotNullWhen(true)] out TaskCompletionSource? handlerDone)
    {
        var candidate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_inFlightHandlers.TryTrack(candidate.Task))
        {
            handlerDone = null;
            return false;
        }

        handlerDone = candidate;
        return true;
    }

    // A delivery shutdown refused goes back to the stream at once, so it redelivers now instead of after AckWait. A core
    // delivery has nothing to hand back.
    private async Task _RefuseUndispatchedAsync(NatsJSDelivery? delivery)
    {
        if (delivery is null)
        {
            return;
        }

        await delivery.DisposeAsync().ConfigureAwait(false);
        await _ReleaseUndispatchedAsync(delivery.Msg).ConfigureAwait(false);
    }

    private void _LogTransportWarning(string reason)
    {
        OnLogCallback?.Invoke(
            new LogMessageEventArgs { LogType = MqLogType.TransportConfigurationWarning, Reason = reason }
        );
    }

    private void _LogAckProgressFailure(Exception exception)
    {
        OnLogCallback?.Invoke(
            new LogMessageEventArgs
            {
                LogType = MqLogType.AsyncErrorEvent,
                Reason = $"NATS in-progress acknowledgement failed: {exception}",
            }
        );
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
                        new LogMessageEventArgs
                        {
                            LogType = MqLogType.ExceptionReceived,
                            Reason = $"Unhandled exception in concurrent message handler: {exception}",
                        }
                    );
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    /// <summary>
    /// Doubles the reconnect backoff, then returns a jittered delay within <c>[floor, 30s]</c>, so consumers that lose
    /// the connection at the same instant do not retry in lockstep. The AWS SQS and Redis transports both jitter
    /// their equivalent loops; <see cref="ReconnectBackoff.Jitter"/> explains the band.
    /// </summary>
    internal static TimeSpan NextBackoff(TimeSpan current, TimeSpan floor = default)
    {
        var next = TimeSpan.FromTicks(Math.Min(current.Ticks * 2, ReconnectBackoff.Ceiling.Ticks));
        return ReconnectBackoff.Jitter(next, floor, Random.Shared);
    }

    private async Task _ProcessEnvelopeAsync(
        string subject,
        NatsHeaders? natsHeaders,
        ReadOnlyMemory<byte> data,
        NatsJSDelivery? delivery,
        object settlement
    )
    {
        var jsMsg = delivery?.Msg;
        Dictionary<string, string?> headers;
        try
        {
            headers = NatsTransport.ReadHeaders(natsHeaders);
        }
        catch (Exception ex)
        {
            await _TerminallyAcknowledgeMalformedEnvelopeAsync(delivery, ex).ConfigureAwait(false);
            return;
        }

        if (_natsOptions.CustomHeadersBuilder is not null)
        {
            try
            {
                var metadata = jsMsg?.Metadata;
                var customHeaders = _natsOptions.CustomHeadersBuilder(metadata, natsHeaders, serviceProvider);
                foreach (var customHeader in customHeaders)
                {
                    headers[customHeader.Key] = customHeader.Value;
                }
            }
            catch (Exception ex)
            {
                OnLogCallback?.Invoke(
                    new LogMessageEventArgs
                    {
                        LogType = MqLogType.ConsumeError,
                        Reason = jsMsg is null
                            ? $"NATS custom headers builder failed; message dropped: {ex.GetType().Name}"
                            : $"NATS custom headers builder failed; message negatively acknowledged: {ex.GetType().Name}",
                    }
                );

                await RejectAsync(delivery).ConfigureAwait(false);
                return;
            }
        }

        // Stamped after the custom headers builder so neither the wire nor the builder can choose the address.
        headers[Headers.TransportAddress] = subject;

        TransportMessage message;
        try
        {
            _envelopeGate.Admit(
                headers,
                _arrivalNames.Arrival(TransportDisplayName, lane, subject),
                (Headers: headers, JetStream: jsMsg),
                static state => NativeFacts(state.Headers, state.JetStream)
            );
            message = new TransportMessage(headers, data);
        }
        catch (Exception ex)
        {
            await _TerminallyAcknowledgeMalformedEnvelopeAsync(delivery, ex).ConfigureAwait(false);
            return;
        }

        // Let exceptions propagate. The framework's OnMessageCallback handler
        // calls CommitAsync on success and RejectAsync on failure.
        var onMessage = OnMessageCallback
            ?? throw new InvalidOperationException(
                "OnMessageCallback must be set before the NATS consumer client starts listening."
            );

        await onMessage(message, settlement).ConfigureAwait(false);
    }

    private async Task _TerminallyAcknowledgeMalformedEnvelopeAsync(NatsJSDelivery? delivery, Exception exception)
    {
        if (delivery is null)
        {
            // A core delivery is never redelivered, so dropping it is already terminal.
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ConsumeError,
                    Reason = $"Malformed NATS transport envelope dropped: {exception.GetType().Name}",
                }
            );

            return;
        }

        OnLogCallback?.Invoke(
            new LogMessageEventArgs
            {
                LogType = MqLogType.ConsumeError,
                Reason = $"Malformed NATS transport envelope terminally acknowledged: {exception.GetType().Name}",
            }
        );

        try
        {
            await delivery.StopProgressAsync().ConfigureAwait(false);

            // A terminate, not an ack: the consumer's stats count the message as terminated and JetStream publishes a
            // MSG_TERMINATED advisory naming it, so an operator can find a poison message an ack would hide.
            await delivery
                .Msg.AckTerminateAsync(
                    new AckOpts
                    {
                        DoubleAck = true,
                        TerminateReason = TerminateReason(
                            _connection?.ServerInfo?.Version,
                            $"malformed headless envelope: {exception.GetType().Name}"
                        ),
                    },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.AsyncErrorEvent,
                    Reason = $"NATS terminal acknowledgement of a malformed envelope failed: {ex}",
                }
            );
        }
    }

    /// <summary>
    /// Returns the reason a terminate carries, or <see langword="null"/> for a server that predates reasons. A server
    /// before 2.10.4 matches the exact <c>+TERM</c> bytes and silently ignores <c>+TERM reason</c>, so sending one there
    /// would leave the poison message to redeliver forever.
    /// </summary>
    internal static string? TerminateReason(string? serverVersion, string reason)
    {
        if (serverVersion is null)
        {
            return null;
        }

        // A pre-release suffix ("2.11.0-beta") does not change which acks the server parses.
        var dash = serverVersion.IndexOf('-', StringComparison.Ordinal);
        var core = dash < 0 ? serverVersion : serverVersion[..dash];

        return Version.TryParse(core, out var version) && version >= _TerminateReasonServerVersion ? reason : null;
    }

    /// <summary>
    /// The broker facts that complete a raw delivery's envelope. The producer's <c>Nats-Msg-Id</c>, JetStream's own
    /// publish idempotency key, comes first. A JetStream delivery's position is its stream sequence plus the time the
    /// stream stored it, so every redelivery of one stored message gets one identifier, and a sequence a recreated stream
    /// reuses gets another. A core delivery has no position and no inbox to deduplicate against, so it gets a fresh
    /// identifier.
    /// </summary>
    internal static NativeEnvelopeFacts NativeFacts(
        IDictionary<string, string?> headers,
        INatsJSMsg<ReadOnlyMemory<byte>>? jetStream
    )
    {
        var producerMessageId = headers.TryGetValue(NatsMsgIdHeader, out var msgId) ? msgId : null;

        if (jetStream is null)
        {
            return new NativeEnvelopeFacts(producerMessageId, Guid.CreateVersion7().ToString("D"), StoredAt: null);
        }

        if (jetStream.Metadata is not { } metadata)
        {
            return new NativeEnvelopeFacts(producerMessageId, PositionId: null, StoredAt: null);
        }

        var position = NativeEnvelopeFacts.Position(
            "nats",
            metadata.Stream,
            metadata.Sequence.Stream.ToString(CultureInfo.InvariantCulture),
            StoredUnixNanos(jetStream.ReplyTo, metadata).ToString(CultureInfo.InvariantCulture)
        );

        return new NativeEnvelopeFacts(producerMessageId, position, metadata.Timestamp);
    }

    /// <summary>
    /// The nanosecond time the stream stored a message, from the acknowledgement subject the metadata was parsed from.
    /// NATS.Net truncates <see cref="NatsJSMsgMetadata.Timestamp"/> to milliseconds; the full value keeps a message a
    /// recreated stream stores at a reused sequence apart from the old one even within one millisecond.
    /// </summary>
    internal static long StoredUnixNanos(string? replyTo, NatsJSMsgMetadata metadata)
    {
        // "$JS.ACK.<stream>.<consumer>.<delivered>.<sseq>.<cseq>.<tm>.<pending>", or the form with domain and account
        // hash after "ACK" (and an optional random token at the end) that moves the time two tokens later.
        var tokens = replyTo?.Split('.');
        var timeToken =
            tokens is null ? null
            : tokens.Length == 9 ? tokens[7]
            : tokens.Length >= 11 ? tokens[9]
            : null;

        return long.TryParse(timeToken, NumberStyles.None, CultureInfo.InvariantCulture, out var nanos)
            ? nanos
            : (metadata.Timestamp - DateTimeOffset.UnixEpoch).Ticks * 100;
    }

    public async ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default)
    {
        try
        {
            if (await _SettlingMessageAsync(sender).ConfigureAwait(false) is { } msg)
            {
                await msg.AckAsync(new AckOpts { DoubleAck = true }, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Not rethrown: the message is already handled, and JetStream redelivers an unacknowledged one after its
            // ack wait, which the inbox deduplicates. The operator still needs to see that settlement is failing.
            TransportMetrics.RecordSettlementFailure(
                serviceProvider,
                "nats",
                TransportMetrics.OperationAck,
                TransportMetrics.ErrorTypeOf(ex)
            );
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.SettlementFailed,
                    Reason = $"NATS message ACK failed; JetStream will redeliver it: {ex}",
                }
            );
        }
    }

    // JetStream has no dead-letter destination: a terminate stops redelivery, counts the message as terminated in the
    // consumer's stats, and publishes a MSG_TERMINATED advisory carrying the reason, which is where an operator or a
    // stream sourced from the advisory subject finds the poisoned message.
    public async ValueTask DeadLetterAsync(
        object? sender,
        string reason,
        string? description,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            if (await _SettlingMessageAsync(sender).ConfigureAwait(false) is { } msg)
            {
                await msg.AckTerminateAsync(
                        new AckOpts
                        {
                            DoubleAck = true,
                            TerminateReason = TerminateReason(
                                _connection?.ServerInfo?.Version,
                                description is null ? reason : $"{reason}: {description}"
                            ),
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.AsyncErrorEvent,
                    Reason = $"NATS message terminate failed: {ex}",
                }
            );
        }
    }

    public ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default)
    {
        return _NakAsync(sender, TimeSpan.Zero, cancellationToken);
    }

    // JetStream delays the redelivery itself, so the delivery is released at once rather than held for the delay.
    public ValueTask RejectAsync(object? sender, TimeSpan redeliveryDelay, CancellationToken cancellationToken)
    {
        return _NakAsync(sender, redeliveryDelay, CancellationToken.None);
    }

    private async ValueTask _NakAsync(object? sender, TimeSpan minimumDelay, CancellationToken cancellationToken)
    {
        try
        {
            if (await _SettlingMessageAsync(sender).ConfigureAwait(false) is { } msg)
            {
                // JetStream redelivers a plain NAK on the next pull, so every reject carries a delay that grows with
                // the delivery count; the core's own delay wins when it is longer.
                var delay = NakDelay(msg.Metadata?.NumDelivered ?? 1, Random.Shared);
                if (minimumDelay > delay)
                {
                    delay = minimumDelay;
                }

                await msg.NakAsync(new AckOpts { NakDelay = delay }, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.AsyncErrorEvent,
                    Reason = $"NATS message NAK failed: {ex}",
                }
            );
        }
    }

    // Stops a delivery's in-progress signals before it settles, so none reaches the server after the settlement.
    private static async ValueTask<INatsJSMsg<ReadOnlyMemory<byte>>?> _SettlingMessageAsync(object? sender)
    {
        switch (sender)
        {
            case NatsJSDelivery delivery:
                await delivery.StopProgressAsync().ConfigureAwait(false);
                return delivery.Msg;
            case INatsJSMsg<ReadOnlyMemory<byte>> msg:
                return msg;
            default:
                return null;
        }
    }

    /// <summary>
    /// The delay before JetStream redelivers a rejected delivery: about one second for the first delivery, doubling with
    /// each redelivery up to 30 seconds, and jittered so the deliveries rejected by one open circuit do not return
    /// together.
    /// </summary>
    /// <param name="numDelivered">How many times JetStream has delivered the message, this delivery included.</param>
    /// <param name="random">The jitter source.</param>
    internal static TimeSpan NakDelay(ulong numDelivered, Random random)
    {
        return RedeliveryBackoff.RedeliveryDelay((long)Math.Min(numDelivered, long.MaxValue), random);
    }

    private void _ReleaseSemaphore()
    {
        if (_semaphore is null)
        {
            return;
        }

        try
        {
            _semaphore.Release();
        }
        catch (SemaphoreFullException)
        {
            // Defensive: ignore over-release.
        }
        catch (ObjectDisposedException)
        {
            // Shutdown in progress. Semaphore already disposed.
        }
    }

    public async ValueTask PauseAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        ReceiveTokenState? stateToCancel = null;
        await _pauseTransitionLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || !await PauseGate.PauseAsync().ConfigureAwait(false))
            {
                return;
            }

            lock (_receiveLock)
            {
                // Capture and ref-count this pause's generation so a concurrent ResumeAsync that replaces
                // _receiveTokenState cannot have its new generation cancelled by this pause.
                stateToCancel = _receiveTokenState;
                stateToCancel.RefCount++;
            }
        }
        finally
        {
            _pauseTransitionLock.Release();
        }

        try
        {
            await _CancelReceiveStateAsync(stateToCancel).ConfigureAwait(false);
        }
        finally
        {
            _ReleaseReceiveTokenState(stateToCancel);
        }
    }

    public async ValueTask ResumeAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        ReceiveTokenState? stateToDispose = null;
        await _pauseTransitionLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || !PauseGate.IsPaused)
            {
                return;
            }

            stateToDispose = _ResetReceiveTokenUnderLock();
            _ = await PauseGate.ResumeAsync().ConfigureAwait(false);
        }
        finally
        {
            _pauseTransitionLock.Release();
        }

        stateToDispose?.Dispose();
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

        var budget = new TransportShutdownBudget(timeout, _timeProvider);
        PauseGate.Release();
        Ready.TrySetCanceled(CancellationToken.None);
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _CancelReceives().ConfigureAwait(false);

        // Drain every running handler, inline or concurrent, before disposing the semaphore and connection, so a
        // running handler does not Ack/Nak on a disposed connection. The drain also refuses any handler that has not
        // started yet; its delivery goes back to the stream. Bounded so a stuck handler cannot block shutdown
        // indefinitely; any handler still running past the budget has its Ack/Nak swallowed and the message is
        // redelivered (at-least-once).
        try
        {
            await _inFlightHandlers.DrainAsync(timeout, _timeProvider).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The tracked stand-ins never fault (handler faults surface where they run), so this is a drain timeout:
            // log and proceed, because disposal must never block or throw.
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ExceptionReceived,
                    Reason = $"Timed out draining in-flight handlers during shutdown: {ex}",
                }
            );
        }

        ReceiveTokenState? receiveTokenStateToDispose = null;
        lock (_receiveLock)
        {
            _receiveTokenState.Retired = true;
            if (_receiveTokenState.RefCount == 0)
            {
                receiveTokenStateToDispose = _receiveTokenState;
            }
        }

        receiveTokenStateToDispose?.Dispose();
        _semaphore?.Dispose();
        _stopping.Dispose();

        if (_connection is { } connection)
        {
            // A tokenless NATS connection attempt cannot be canceled. Do not make caller cancellation
            // wait for it, but retain ownership until it settles so disposal cannot race socket setup.
            if (_connectTask?.IsCompleted != false)
            {
                await _CloseWithinAsync(budget, connection).ConfigureAwait(false);
            }
            else
            {
                _DisposeConnectionAfterConnectAsync(connection, _connectTask).Forget();
            }
        }
    }

    private async Task _CloseWithinAsync(TransportShutdownBudget budget, NatsConnection connection)
    {
        // Disposing flushes pending commands to the server first, which a stalled connection never completes.
        var closed = await budget
            .TryCloseAsync(() => _DisposeConnectionAsync(connection).AsTask(), _LogLateCloseFailure)
            .ConfigureAwait(false);

        if (!closed)
        {
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ExceptionReceived,
                    Reason =
                        "NATS connection did not close within the shutdown timeout; it closes in the background, and unacknowledged messages will be redelivered.",
                }
            );
        }
    }

    private void _LogLateCloseFailure(Exception exception)
    {
        OnLogCallback?.Invoke(
            new LogMessageEventArgs
            {
                LogType = MqLogType.ExceptionReceived,
                Reason = $"NATS connection failed to close after shutdown stopped waiting for it: {exception}",
            }
        );
    }

    private async Task _DisposeConnectionAfterConnectAsync(NatsConnection connection, Task? connectTask)
    {
        if (connectTask is not null)
        {
            try
            {
                await connectTask.ConfigureAwait(false);
            }
#pragma warning disable ERP022 // The original ConnectAsync caller observes the failure; cleanup must continue.
            catch
            {
                // The original ConnectAsync caller observes the connection failure or cancellation.
                // Disposal still owns the connection and must run after the attempt reaches a terminal state.
            }
#pragma warning restore ERP022
        }

        try
        {
            await _DisposeConnectionAsync(connection).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ExceptionReceived,
                    Reason = $"Failed to dispose NATS connection after connection attempt settled: {ex}",
                }
            );
        }
    }

    private ValueTask _DisposeConnectionAsync(NatsConnection connection)
    {
        return disposeConnection?.Invoke(connection) ?? connection.DisposeAsync();
    }

    internal ReceiveTokenLease AcquireReceiveLease(CancellationToken cancellationToken)
    {
        ReceiveTokenState receiveTokenState;
        lock (_receiveLock)
        {
            Ensure.NotDisposed(_receiveTokenState.Retired, this);
            receiveTokenState = _receiveTokenState;
            receiveTokenState.RefCount++;
        }

        try
        {
            return new ReceiveTokenLease(this, receiveTokenState, cancellationToken);
        }
        catch
        {
            _ReleaseReceiveTokenState(receiveTokenState);
            throw;
        }
    }

    private async Task _CancelReceives()
    {
        ReceiveTokenState receiveTokenState;
        lock (_receiveLock)
        {
            receiveTokenState = _receiveTokenState;
            receiveTokenState.RefCount++;
        }

        try
        {
            await _CancelReceiveStateAsync(receiveTokenState).ConfigureAwait(false);
        }
        finally
        {
            _ReleaseReceiveTokenState(receiveTokenState);
        }
    }

    private static async Task _CancelReceiveStateAsync(ReceiveTokenState receiveTokenState)
    {
        try
        {
            await receiveTokenState.Source.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Shutdown already disposed the receive CTS.
        }
    }

    private ReceiveTokenState? _ResetReceiveTokenUnderLock()
    {
        lock (_receiveLock)
        {
            var previousState = _receiveTokenState;
            previousState.Retired = true;
            _receiveTokenState = new ReceiveTokenState();

            return previousState.RefCount == 0 ? previousState : null;
        }
    }

    private sealed class StoppingSignal : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();

        public StoppingSignal() => Token = _cts.Token;

        public CancellationToken Token { get; }

        public bool IsCancellationRequested => Token.IsCancellationRequested;

        public Task CancelAsync() => _cts.CancelAsync();

        public void Dispose() => _cts.Dispose();
    }

    private void _ReleaseReceiveTokenState(ReceiveTokenState receiveTokenState)
    {
        bool shouldDispose;

        lock (_receiveLock)
        {
            receiveTokenState.RefCount--;
            shouldDispose = receiveTokenState is { RefCount: 0, Retired: true };
        }

        if (shouldDispose)
        {
            receiveTokenState.Dispose();
        }
    }

    // Holds already-heartbeated JetStream deliveries while every handler slot is busy and dispatches them in FIFO
    // order as slots open. On pause, shutdown, or pull error, stops their heartbeats and plain-NAKs every undispatched
    // delivery back to the stream immediately.
    private sealed class BufferedDeliveryDispatcher : IAsyncDisposable
    {
        private readonly NatsConsumerClient _owner;
        private readonly CancellationToken _leaseToken;
        private readonly CancellationTokenSource _pumpCts;
        private readonly Channel<NatsJSDelivery> _queue = Channel.CreateUnbounded<NatsJSDelivery>(
            new UnboundedChannelOptions { SingleWriter = true, SingleReader = true }
        );
        private readonly Lock _countLock = new();
        private int _bufferedCount;
        private TaskCompletionSource? _drainedSignal;
        private readonly Task _pumpTask;

        public BufferedDeliveryDispatcher(NatsConsumerClient owner, CancellationToken leaseToken)
        {
            _owner = owner;
            _leaseToken = leaseToken;
            _pumpCts = CancellationTokenSource.CreateLinkedTokenSource(leaseToken, owner._stopping.Token);
            _pumpTask = _PumpAsync();
        }

        // Dispatches straight to a free slot when nothing earlier is waiting; otherwise buffers in FIFO order.
        // Returns true when the delivery was buffered (signaling backpressure to the pull loop).
        public async ValueTask<bool> EnqueueOrDispatchAsync(NatsJSDelivery delivery)
        {
            if (_leaseToken.IsCancellationRequested || _owner._stopping.IsCancellationRequested)
            {
                await _owner._RefuseUndispatchedAsync(delivery).ConfigureAwait(false);
                return false;
            }

            lock (_countLock)
            {
                if (_bufferedCount > 0)
                {
                    _bufferedCount++;
                    _queue.Writer.TryWrite(delivery);
                    return true;
                }
            }

            if (_owner._TryEnterSlotImmediately())
            {
                if (!_owner._TryBeginHandler(out var handlerDone))
                {
                    _owner._ReleaseSemaphore();
                    await _owner._RefuseUndispatchedAsync(delivery).ConfigureAwait(false);
                    return false;
                }

                var msg = delivery.Msg;
                _owner._StartConcurrentHandler(msg.Subject, msg.Headers, msg.Data, delivery, delivery, handlerDone);
                return false;
            }

            lock (_countLock)
            {
                _bufferedCount++;
                _queue.Writer.TryWrite(delivery);
            }

            return true;
        }

        public Task WaitUntilEmptyAsync(CancellationToken cancellationToken)
        {
            Task waitTask;
            lock (_countLock)
            {
                if (_bufferedCount == 0)
                {
                    return Task.CompletedTask;
                }

                _drainedSignal ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _drainedSignal.Task;
            }

            return waitTask.WaitAsync(cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            _queue.Writer.TryComplete();
            await _pumpCts.CancelAsync().ConfigureAwait(false);
            await _pumpTask.ConfigureAwait(false);
            // Refuses any delivery written concurrently while _PumpAsync was already exiting.
            await _RefuseRemainingAsync().ConfigureAwait(false);
            _pumpCts.Dispose();
        }

        private async Task _PumpAsync()
        {
            try
            {
                while (await _queue.Reader.WaitToReadAsync(_pumpCts.Token).ConfigureAwait(false))
                {
                    // Peek without popping until a handler slot is held so _bufferedCount stays accurate.
                    while (_queue.Reader.TryPeek(out _))
                    {
                        if (_pumpCts.IsCancellationRequested)
                        {
                            return;
                        }

                        var entered = await _owner._TryEnterSlotAsync(_pumpCts.Token).ConfigureAwait(false);
                        if (!entered)
                        {
                            return;
                        }

#pragma warning disable CA2000 // Ownership transfers to _StartConcurrentHandler or _RefuseUndispatchedAsync, which dispose delivery.
                        if (!_queue.Reader.TryRead(out var delivery))
#pragma warning restore CA2000
                        {
                            _owner._ReleaseSemaphore();
                            break;
                        }

                        if (!_owner._TryBeginHandler(out var handlerDone))
                        {
                            _owner._ReleaseSemaphore();
                            await _owner._RefuseUndispatchedAsync(delivery).ConfigureAwait(false);
                            _DecrementAndSignalIfEmpty();
                            return;
                        }

                        var msg = delivery.Msg;
                        _owner._StartConcurrentHandler(
                            msg.Subject,
                            msg.Headers,
                            msg.Data,
                            delivery,
                            delivery,
                            handlerDone
                        );
                        _DecrementAndSignalIfEmpty();
                    }
                }
            }
            catch (OperationCanceledException) when (_pumpCts.IsCancellationRequested)
            {
                // Lease paused, shutdown started, or dispatcher disposing; finally refuses remaining deliveries.
            }
            finally
            {
                await _RefuseRemainingAsync().ConfigureAwait(false);
            }
        }

        private async Task _RefuseRemainingAsync()
        {
            while (_queue.Reader.TryRead(out var delivery))
            {
                await _owner._RefuseUndispatchedAsync(delivery).ConfigureAwait(false);
                _DecrementAndSignalIfEmpty();
            }
        }

        private void _DecrementAndSignalIfEmpty()
        {
            TaskCompletionSource? signal = null;
            lock (_countLock)
            {
                _bufferedCount--;
                if (_bufferedCount == 0)
                {
                    signal = _drainedSignal;
                    _drainedSignal = null;
                }
            }

            signal?.TrySetResult();
        }
    }

    internal sealed class ReceiveTokenState : IDisposable
    {
        public CancellationTokenSource Source { get; } = new();

        public int RefCount { get; set; }

        public bool Retired { get; set; }

        public void Dispose()
        {
            Source.Dispose();
        }
    }

    internal sealed class ReceiveTokenLease : IDisposable
    {
        private readonly NatsConsumerClient _owner;
        private readonly ReceiveTokenState _receiveTokenState;

        // Each lease owns its link. A consume holds its lease for as long as it runs, so a link shared between leases
        // and replaced when another caller's token arrives would leave the earlier holder a token that never cancels.
        private readonly CancellationTokenSource? _linkedSource;
        private int _disposed;

        public ReceiveTokenLease(
            NatsConsumerClient owner,
            ReceiveTokenState receiveTokenState,
            CancellationToken cancellationToken
        )
        {
            _owner = owner;
            _receiveTokenState = receiveTokenState;

            if (cancellationToken.CanBeCanceled)
            {
                _linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    receiveTokenState.Source.Token
                );
                Token = _linkedSource.Token;
            }
            else
            {
                Token = receiveTokenState.Source.Token;
            }
        }

        public CancellationToken Token { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _linkedSource?.Dispose();
            _owner._ReleaseReceiveTokenState(_receiveTokenState);
        }
    }
}
