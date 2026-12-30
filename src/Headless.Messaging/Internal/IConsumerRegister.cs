// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Headless.DistributedLocks;
using Headless.Hosting;
using Headless.Messaging.Persistence;
using Headless.Messaging.RequestReply;
using Headless.Messaging.Retry;
using Headless.Messaging.Transport;
using Headless.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Internal;

/// <summary>
/// Handler received message of subscribed.
/// </summary>
internal interface IConsumerRegister : IProcessingServer
{
    bool IsHealthy();

    ValueTask ReStartAsync(bool force = false, CancellationToken cancellationToken = default);
    ValueTask OnTopologyChangedAsync(CancellationToken cancellationToken = default);
}

internal sealed partial class ConsumerRegister(
    ILogger<ConsumerRegister> logger,
    IServiceProvider serviceProvider,
    IServiceScopeFactory serviceScopeFactory
) : IConsumerRegister, IProcessingServerShutdown
{
    private static readonly TimeSpan _RestartShutdownTimeout = TimeSpan.FromSeconds(2);

    // The lease a sequential subscription's listening host holds. Renewed at a third of it while the host listens, so it
    // bounds only how long a host that died without releasing keeps the others waiting.
    internal static readonly TimeSpan ActiveHostLeaseDuration = TimeSpan.FromSeconds(30);

    // How often a host that does not hold a sequential subscription's lock tries for it again. A holder that stops
    // releases the lock, so this is the usual takeover delay; one acquire per interval per subscription is cheap.
    internal static readonly TimeSpan ActiveHostRetryInterval = TimeSpan.FromSeconds(5);

    // Bounds how many subscription groups connect and resolve names in parallel during start or restart, so a host with
    // many groups starts concurrently without bursting broker connections on high-core machines.
    private static readonly int _MaxGroupStartupConcurrency = Math.Clamp(Environment.ProcessorCount * 2, 4, 16);

    private readonly ConcurrentDictionary<string, SubscriptionHandle> _subscriptionHandles = new(
        StringComparer.Ordinal
    );

    private readonly ILogger _logger = logger;
    private readonly MessagingOptions _options = serviceProvider.GetRequiredService<IOptions<MessagingOptions>>().Value;

    private readonly TimeProvider _timeProvider = serviceProvider.GetRequiredService<TimeProvider>();

    // Admission retries wait for a store to come back in real time, and shutdown budgets bound real I/O. An app clock
    // that a test host fakes and never advances would never end either, so both run on the back-off clock rather than
    // the registered TimeProvider.
    private readonly TimeProvider _backoffClock = BackoffClock.Resolve(serviceProvider);

    private readonly MessagingTelemetry _telemetry = serviceProvider.GetService<MessagingTelemetry>()
        ?? MessagingTelemetry.Default;

    private readonly InboxMetricPolicy _inboxMetricPolicy = serviceProvider.GetService<InboxMetricPolicy>()
        ?? new InboxMetricPolicy(TenantTagName: null);

    private readonly IMessagingCapabilityModel _capabilityModel =
        serviceProvider.GetRequiredService<IMessagingCapabilityModel>();

    private readonly TransportConnectivity _connectivity = serviceProvider.GetRequiredService<TransportConnectivity>();

    // The subscriptions already warned that every host listens to them, so a restart does not repeat the warning.
    private readonly ConcurrentDictionary<string, byte> _unguardedSequentialLogged = new(StringComparer.Ordinal);

    // Resolved on start, beside the other pipeline services; null only in a host built without messaging's setup.
    private IDistributedLock? _lockProvider;
    private SequentialIntakeHolds? _intakeHolds;
    private IMessageWorkObserver? _workObserver;

#pragma warning disable CA2213 // False positive: the container owns the shared singleton and disposes it with the host.
    private readonly ConsumerRateLimiters? _rateLimiters = serviceProvider.GetService<ConsumerRateLimiters>();
#pragma warning restore CA2213

    private readonly Guid _instanceId = (
        serviceProvider.GetService<MessagingInstanceId>() ?? new MessagingInstanceId()
    ).Value;

    private ICircuitBreakerStateManager? _circuitBreakerStateManager;

    private readonly IMiddlewareDescriptorRegistry? _middlewareDescriptorRegistry =
        serviceProvider.GetService<IMiddlewareDescriptorRegistry>();

    private readonly IRuntimeConsumerRegistry? _runtimeConsumers =
        serviceProvider.GetService<IRuntimeConsumerRegistry>();

    private readonly string? _hostName = HostIdentity.GetInstanceHostname();

    private ResponderReplies? _responderReplies;

    private IConsumerClientFactory _consumerClientFactory = null!;

    // The named transports a subscription can be bound to; absent in a host built without messaging's setup.
    private MessagingTransports? _transports;
#pragma warning disable CA2213 // Disposed through the remaining-budget DisposeAsync(TimeSpan) overload.
    private IDispatcher _dispatcher = null!;
#pragma warning restore CA2213
    private int _state = (int)LifecycleState.NotStarted;
    private readonly Lock _shutdownLock = new();
#pragma warning disable CA2213 // Disposed under the gate in _TeardownUnderGateAsync after the drain-reacquire.
    private readonly SemaphoreSlim _restartGate = new(1, 1);
#pragma warning restore CA2213
    private Task? _shutdownTask;
    private Task? _quiesceTask;

    // Set by a failure no single subscription owns: the broker refused a subscription before it had a handle, or a
    // generation did not stop in time, or a rebuild discarded every handle. Only a full restart recovers from it.
    private volatile bool _needsFullRestart;

    // Set when a subscription's replacement failed to start: it has no handle to carry the failure, so the register
    // holds it until the next pass recreates the missing subscription.
    private volatile bool _needsPartialRestart;

    // Counts the restarts in flight that an unhealthy register asked for. A rebuild retires the degraded handles before
    // their replacements start, so for that window no handle carries the failure; without this the register would read
    // healthy until each replacement started or failed again.
    private int _healthRestarts;
    private int _pendingTopologyRefresh;
    private int _initialStartInProgress;
    private const int _PendingRestartNone = 0;
    private const int _PendingRestartHealth = 1;
    private const int _PendingRestartForced = 2;
    private int _pendingRestart;

    private MethodMatcherCache _selector = null!;
    private IMessageSerializer _serializer = null!;
    private CancellationToken _hostStoppingToken;
#pragma warning disable CA2213 // Disposed under the gate in _TeardownUnderGateAsync after the drain-reacquire.
    private CancellationTokenSource _stoppingCts = new();
#pragma warning restore CA2213
    private CancellationTokenRegistration _stoppingCtsRegistration;
    private IDataStorage _storage = null!;
    private ISubscribeInvoker _subscribeInvoker = null!;

    public bool IsHealthy()
    {
        return Volatile.Read(ref _healthRestarts) == 0 && !_HasUnhealthyState();
    }

    private bool _HasUnhealthyState()
    {
        if (_needsFullRestart || _needsPartialRestart)
        {
            return true;
        }

        // Enumerating the dictionary itself takes no locks; its Values property locks every bucket and copies them.
        foreach (var (_, handle) in _subscriptionHandles)
        {
            if (handle.IsDegraded)
            {
                return true;
            }
        }

        return false;
    }

    public async ValueTask StartAsync(CancellationToken stoppingToken)
    {
        lock (_shutdownLock)
        {
            if (
                _shutdownTask is not null
                || (LifecycleState)Volatile.Read(ref _state) is LifecycleState.Disposing or LifecycleState.Disposed
            )
            {
                return;
            }

            _hostStoppingToken = stoppingToken;
            _stoppingCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            _stoppingCtsRegistration = _stoppingCts.Token.Register(_OnCancellationRequested);
            Interlocked.Exchange(ref _pendingTopologyRefresh, 0);
            Interlocked.Exchange(ref _pendingRestart, _PendingRestartNone);
            Interlocked.Exchange(ref _initialStartInProgress, 1);
            Interlocked.Exchange(ref _state, (int)LifecycleState.Starting);
        }

        _selector = serviceProvider.GetRequiredService<MethodMatcherCache>();
        _dispatcher = serviceProvider.GetRequiredService<IDispatcher>();
        _serializer = serviceProvider.GetRequiredService<IMessageSerializer>();
        _storage = serviceProvider.GetRequiredService<IDataStorage>();
        _consumerClientFactory = serviceProvider.GetRequiredService<IConsumerClientFactory>();
        _transports = serviceProvider.GetService<MessagingTransports>();
        _circuitBreakerStateManager = serviceProvider.GetService<ICircuitBreakerStateManager>();
        _subscribeInvoker = serviceProvider.GetRequiredService<ISubscribeInvoker>();
        _lockProvider = serviceProvider.GetKeyedService<IDistributedLock>(MessagingKeys.LockProvider);
        _intakeHolds = serviceProvider.GetService<SequentialIntakeHolds>();
        _workObserver = serviceProvider.GetService<IMessageWorkObserver>();

        try
        {
            var establishments = await _StartSubscriptionsAsync().ConfigureAwait(false);

            // A started host has resynchronized its every-instance consumers. Each hook is bounded, so a stuck one cannot
            // hold startup, and none holds the restart gate: a hook that changes the topology only marks a refresh here.
            await Task.WhenAll(establishments).ConfigureAwait(false);

            // Acquire the restart gate so topology-change-driven restarts cannot overlap
            // with the drain loop that follows the initial startup.
            await _restartGate.WaitAsync(stoppingToken).ConfigureAwait(false);
            try
            {
                Interlocked.Exchange(ref _initialStartInProgress, 0);
                if (
                    Interlocked.CompareExchange(ref _state, (int)LifecycleState.Running, (int)LifecycleState.Starting)
                    == (int)LifecycleState.Starting
                )
                {
                    await _DrainPendingWorkAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                try
                {
                    _restartGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // If we failed to acquire the gate above, it means DisposeAsync has already run, and we should not attempt to release.
                }
            }
        }
        // A shutdown does not wait for a start still opening its clients, so it can dispose the sources that start reads
        // next. That is the stop cutting the start off, not a start failure.
        catch (ObjectDisposedException e)
            when ((LifecycleState)Volatile.Read(ref _state) is LifecycleState.Disposing or LifecycleState.Disposed)
        {
            throw new ProcessorStoppingException("Consumer register was shut down while it was starting.", e);
        }
        catch
        {
            // Host cancellation can race this failure path with DisposeAsync. Only the startup
            // owner may reset state; once disposal wins, it owns cleanup and the terminal state.
            if ((LifecycleState)Volatile.Read(ref _state) == LifecycleState.Starting)
            {
                try
                {
                    await PulseAsync().ConfigureAwait(false);
                }
#pragma warning disable ERP022 // Best-effort cleanup — state reset below prevents stale handles from being accessible.
                // ReSharper disable once EmptyGeneralCatchClause
                catch { }
#pragma warning restore ERP022

                Interlocked.CompareExchange(ref _state, (int)LifecycleState.NotStarted, (int)LifecycleState.Starting);
            }

            Interlocked.Exchange(ref _pendingTopologyRefresh, 0);
            Interlocked.Exchange(ref _pendingRestart, _PendingRestartNone);
            Interlocked.Exchange(ref _initialStartInProgress, 0);
            _ShutDownIfHostIsStopping();
            throw;
        }
    }

    /// <summary>
    /// Restarts consumers when the register is unhealthy, or every subscription when <paramref name="force"/> is set.
    /// Without it, only the subscriptions that hold a degraded client are rebuilt, so the healthy ones keep consuming;
    /// a failure no single subscription owns still rebuilds every subscription.
    /// </summary>
    public async ValueTask ReStartAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        var current = (LifecycleState)Volatile.Read(ref _state);
        if (current is LifecycleState.Disposing or LifecycleState.Disposed)
        {
            return;
        }

        var restoringHealth = !IsHealthy();
        if (!restoringHealth && !force)
        {
            return;
        }

        if (Volatile.Read(ref _initialStartInProgress) == 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _RecordPendingRestart(force);

            // A start that finished between the read above and the write may already have drained,
            // and then nothing would run this restart. Claim the mark back and run it here.
            if (
                Volatile.Read(ref _initialStartInProgress) == 0
                && (LifecycleState)Volatile.Read(ref _state) == LifecycleState.Running
            )
            {
                var pending = Interlocked.Exchange(ref _pendingRestart, _PendingRestartNone);
                if (pending != _PendingRestartNone)
                {
                    await _ExecuteReStartAsync(force: pending == _PendingRestartForced, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            return;
        }

        await _ExecuteReStartAsync(force, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask _ExecuteReStartAsync(bool force, CancellationToken cancellationToken)
    {
        var restoringHealth = !IsHealthy();
        if (!restoringHealth && !force)
        {
            return;
        }

        // Counted before the gate: the degraded handles still report the failure while this restart waits.
        if (restoringHealth)
        {
            Interlocked.Increment(ref _healthRestarts);
        }

        try
        {
            await _restartGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (restoringHealth)
            {
                Interlocked.Decrement(ref _healthRestarts);
            }

            throw;
        }

        try
        {
            var current = (LifecycleState)Volatile.Read(ref _state);
            if (current is LifecycleState.Disposing or LifecycleState.Disposed)
            {
                return;
            }

            // StartAsync sets Starting before taking _restartGate and must acquire this gate before transitioning
            // to Running and draining pending work, so recording here guarantees it runs right after startup.
            if (Volatile.Read(ref _initialStartInProgress) == 1 || current == LifecycleState.Starting)
            {
                _RecordPendingRestart(force);
                return;
            }

            await _RebuildAsync(force).ConfigureAwait(false);
            await _DrainPendingWorkAsync().ConfigureAwait(false);
        }
        finally
        {
            if (restoringHealth)
            {
                Interlocked.Decrement(ref _healthRestarts);
            }

            try
            {
                _restartGate.Release();
            }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Rebuilds every subscription, or only the degraded ones when that is enough, under the restart gate. Rebuilding
    /// single subscriptions needs a running generation to keep: before one runs, or once a failed rebuild discarded it,
    /// only a full restart starts the consumers again.
    /// </summary>
    private ValueTask _RebuildAsync(bool force)
    {
        return force || _needsFullRestart || (LifecycleState)Volatile.Read(ref _state) != LifecycleState.Running
            ? _RestartCoreAsync()
            : _ApplyTopologyChangeAsync(rebuildDegraded: true);
    }

    private void _RecordPendingRestart(bool force)
    {
        var desired = force ? _PendingRestartForced : _PendingRestartHealth;
        while (true)
        {
            var current = Volatile.Read(ref _pendingRestart);
            if (current >= desired)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _pendingRestart, desired, current) == current)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Applies a runtime subscription change. Only the subscription groups whose shape changed are rebuilt: an added
    /// group starts its clients, a removed one stops them, and a changed one does both. Every other group keeps its
    /// clients, so an unrelated every-instance consumer is not re-established and its hook does not run.
    /// </summary>
    public async ValueTask OnTopologyChangedAsync(CancellationToken cancellationToken = default)
    {
        var current = (LifecycleState)Volatile.Read(ref _state);

        if (current == LifecycleState.Running)
        {
            await _RefreshTopologyAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (current == LifecycleState.Starting)
        {
            Interlocked.Exchange(ref _pendingTopologyRefresh, 1);

            // A start or restart that finished between the read above and the write may already have drained, and then
            // nothing would apply this change. Claim the mark back and restart here; an establishment hook running
            // beside a restart reaches this window.
            if (
                (LifecycleState)Volatile.Read(ref _state) == LifecycleState.Running
                && Interlocked.CompareExchange(ref _pendingTopologyRefresh, 0, 1) == 1
            )
            {
                await _RefreshTopologyAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async ValueTask _RefreshTopologyAsync(CancellationToken cancellationToken)
    {
        if ((LifecycleState)Volatile.Read(ref _state) is LifecycleState.Disposing or LifecycleState.Disposed)
        {
            return;
        }

        await _restartGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A wait that is cancelled just as the gate opens can still enter it, and the caller has withdrawn by then.
            cancellationToken.ThrowIfCancellationRequested();

            await _ApplyTopologyChangeAsync().ConfigureAwait(false);
            await _DrainPendingWorkAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                _restartGate.Release();
            }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Rebuilds the subscription groups whose shape differs from the running ones, under the restart gate. A group's
    /// shape is its concurrency and its consumers, so it changes when a runtime subscription joins or leaves it. With
    /// <paramref name="rebuildDegraded"/>, a group holding a degraded client is rebuilt too; its group is resolved
    /// against the current subscriptions like any other, so a group removed or reshaped since is not recreated as it was.
    /// </summary>
    private async ValueTask _ApplyTopologyChangeAsync(bool rebuildDegraded = false)
    {
        if ((LifecycleState)Volatile.Read(ref _state) != LifecycleState.Running)
        {
            return;
        }

        // The diff below recreates every desired subscription missing from the map, so it owns the one a failed start
        // left behind; a failure in this pass marks it again.
        _needsPartialRestart = false;

        var desired = _selector
            .GetCandidatesBySubscription()
            .ToDictionary(
                group => _CreateHandleName(group.Key),
                group => (Group: group, Shape: _GetGroupShape(group.Key, group.Value)),
                StringComparer.Ordinal
            );

        var stale = _subscriptionHandles
            .Where(handle =>
                (rebuildDegraded && handle.Value.IsDegraded)
                || !desired.TryGetValue(handle.Key, out var wanted)
                || !string.Equals(wanted.Shape, handle.Value.Shape, StringComparison.Ordinal)
            )
            .ToArray();
        var staleNames = stale.Select(static handle => handle.Key).ToHashSet(StringComparer.Ordinal);
        var added = desired
            .Where(wanted => !_subscriptionHandles.ContainsKey(wanted.Key) || staleNames.Contains(wanted.Key))
            .Select(static wanted => wanted.Value.Group)
            .ToArray();

        if (stale.Length == 0 && added.Length == 0)
        {
            return;
        }

        // Circuit state outlives the clients, as it does on a full rebuild: a consumer that returns keeps its history.
        if (
            !await _RetireHandlesAsync([.. stale.Select(static x => x.Value)], _RestartShutdownTimeout)
                .ConfigureAwait(false)
        )
        {
            _needsFullRestart = true;
            _logger.ProcessorStopFailed(
                new TimeoutException("The changed subscriptions did not stop before the topology deadline."),
                nameof(ConsumerRegister)
            );
            return;
        }

        foreach (var handle in stale)
        {
            _subscriptionHandles.TryRemove(handle);
        }

        // Final shutdown can win while the stale clients drain; replacements started now would outlive it.
        if ((LifecycleState)Volatile.Read(ref _state) != LifecycleState.Running)
        {
            return;
        }

        _RegisterKnownCircuits(desired.Values.Select(static x => x.Group));

        try
        {
            // Nothing waits for the establishment hooks under the restart gate, for the reason a rebuild gives.
            await _StartWithoutFlow(async () => _ = await _StartSubscriptionsAsync(added).ConfigureAwait(false))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
            when ((LifecycleState)Volatile.Read(ref _state) is LifecycleState.Disposing or LifecycleState.Disposed)
        {
            // Final shutdown owns the handles that were published before it won.
        }
        catch
        {
            // A group that failed to start leaves the host short of a subscription, which the transport check's next
            // pass recreates.
            _needsPartialRestart = true;
            throw;
        }
        finally
        {
            // A group aborts its circuits' half-open probes before its clients start, so a group whose start then
            // failed has still reopened them, and the subscriptions sharing those circuits must be paused all the same.
            if ((LifecycleState)Volatile.Read(ref _state) == LifecycleState.Running)
            {
                await _PauseSurvivorsOfOpenCircuitsAsync(added).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Starting a group aborts any half-open probe of the circuits it delivers to, which reopens them without the pause
    /// callback. A full rebuild pre-pauses every new handle, so nothing else is affected; after a partial one, a group
    /// that kept running and shares such a circuit would stay resumed while it is Open, so it is paused here too.
    /// </summary>
    private async ValueTask _PauseSurvivorsOfOpenCircuitsAsync(
        KeyValuePair<ConsumerSubscriptionKey, IReadOnlyList<ConsumerExecutorDescriptor>>[] started
    )
    {
        if (_circuitBreakerStateManager is null || started.Length == 0)
        {
            return;
        }

        var startedNames = started.Select(static x => _CreateHandleName(x.Key)).ToHashSet(StringComparer.Ordinal);
        var circuitKeys = started
            .SelectMany(static x => x.Value)
            .Where(static x => !x.EveryInstance)
            .Select(CircuitBreakerKeys.For)
            .Distinct(StringComparer.Ordinal);

        foreach (var circuitKey in circuitKeys)
        {
            if (!_circuitBreakerStateManager.TryGetOpenEpoch(circuitKey, out var openEpoch))
            {
                continue;
            }

            foreach (var handle in _subscriptionHandles.Values)
            {
                if (
                    !startedNames.Contains(handle.SubscriptionName)
                    && handle.CircuitKeys.Contains(circuitKey)
                    && !handle.IsPauseAppliedForEpoch(openEpoch)
                )
                {
                    await _PauseSubscriptionAsync(handle, openEpoch).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// The shape of one subscription group, compared ordinally to decide whether a topology change touches it: the
    /// concurrency its clients run with and every consumer they deliver to.
    /// </summary>
    private string _GetGroupShape(
        ConsumerSubscriptionKey subscriptionKey,
        IReadOnlyList<ConsumerExecutorDescriptor> descriptors
    )
    {
        var consumers = descriptors
            .Select(static x =>
                string.Join(
                    '\u001f',
                    x.MessageName,
                    x.ResolvedConsumerIdentity,
                    x.HandlerId,
                    x.ConsumerType?.AssemblyQualifiedName,
                    x.MessageType?.AssemblyQualifiedName,
                    x.MessageContractVersion
                )
            )
            .Order(StringComparer.Ordinal);

        return string.Join(
            '\u001e',
            consumers.Prepend(
                _selector.GetSubscriptionConcurrentLimit(subscriptionKey).ToString(CultureInfo.InvariantCulture)
            )
        );
    }

    /// <summary>
    /// Shuts the register down and returns only once its teardown finished or ran out of
    /// <see cref="MessagingOptions.ShutdownTimeout"/>, so a container disposed synchronously does not dispose the
    /// transport, storage, or clock while consumer clients are still being torn down against them.
    /// </summary>
    public void Dispose()
    {
        try
        {
            Async.RunSync(() => DisposeAsync().AsTask());
        }
        catch (Exception ex)
        {
            // Dispose must not throw; the async path surfaces the same failure to an awaiting caller.
            _logger.ProcessorStopFailed(ex, nameof(ConsumerRegister));
        }
    }

    /// <summary>
    /// Callback for <see cref="CancellationToken.Register(Action)"/>. Fires <see cref="DisposeAsync"/>
    /// on the thread-pool because the registration callback is synchronous and must not block.
    /// </summary>
    private void _OnCancellationRequested()
    {
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await DisposeAsync().ConfigureAwait(false);
                }
#pragma warning disable ERP022 // Best-effort teardown — nothing useful to do with the exception
                // ReSharper disable once EmptyGeneralCatchClause
                catch { }
#pragma warning restore ERP022
            },
            CancellationToken.None
        );
    }

    /// <summary>
    /// Starts the shutdown after a failed start or restart cleaned up, when the host is stopping. The cleanup removes
    /// the callback that starts it, and a start that the host's stop canceled can clean up before that callback runs.
    /// A shutdown that already started stays the only one.
    /// </summary>
    private void _ShutDownIfHostIsStopping()
    {
        if (_hostStoppingToken.IsCancellationRequested)
        {
            _OnCancellationRequested();
        }
    }

    public ValueTask DisposeAsync()
    {
        return new ValueTask(_StartShutdown(_options.ShutdownTimeout));
    }

    void IProcessingServerShutdown.Quiesce()
    {
        _Quiesce();
    }

    ValueTask IProcessingServerShutdown.StopAsync(TimeSpan timeout)
    {
        return new ValueTask(_StartShutdown(timeout));
    }

    private Task _StartShutdown(TimeSpan timeout)
    {
        _Quiesce();

        TaskCompletionSource completion;
        Task shutdownTask;
        Task quiesceTask;

        lock (_shutdownLock)
        {
            if (_shutdownTask is not null)
            {
                return _shutdownTask;
            }

            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            shutdownTask = completion.Task;
            _shutdownTask = shutdownTask;
            quiesceTask = _quiesceTask ?? Task.CompletedTask;
        }

        _ = _RunShutdownAsync(timeout, quiesceTask, completion);
        return shutdownTask;
    }

    private void _Quiesce()
    {
        lock (_shutdownLock)
        {
            // A later call finds the shutdown running or finished, and must not move Disposed back to Disposing.
            if (_shutdownTask is null)
            {
                Interlocked.Exchange(ref _state, (int)LifecycleState.Disposing);
            }

            _quiesceTask ??= _stoppingCts.CancelAsync();
        }
    }

    private async Task _RunShutdownAsync(TimeSpan timeout, Task quiesceTask, TaskCompletionSource completion)
    {
        try
        {
            try
            {
                await quiesceTask.ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // A concurrent restart already drained and disposed this exact generation.
            }

            await _DisposeCoreAsync(timeout).ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private async Task _DisposeCoreAsync(TimeSpan timeout)
    {
        var shutdownStarted = _backoffClock.GetTimestamp();

        if (!await _TryEnterRestartGateAsync(_GetRemainingTimeout(shutdownStarted, timeout)).ConfigureAwait(false))
        {
            _logger.ProcessorStopFailed(
                new TimeoutException("The restart gate was not released before the shutdown deadline."),
                nameof(ConsumerRegister)
            );

            // A restart still owns the gate, so this path must not release or dispose it. Detach the
            // real teardown to acquire the gate unbounded in the background; returning here is the
            // intended behavior: _RunShutdownAsync completes its TCS when this method returns, so the
            // host-facing shutdown stays bounded while the eventual cleanup continues fault-observed
            // until the lifecycle reaches Disposed.
            _ = _RunEventualTeardownAsync(shutdownStarted, timeout);
            return;
        }

        await _TeardownUnderGateAsync(shutdownStarted, timeout).ConfigureAwait(false);
    }

    // A semaphore's own timeout always runs in real time, so the wait is cancelled from the clock the budget is
    // measured on.
    private async Task<bool> _TryEnterRestartGateAsync(TimeSpan timeout)
    {
        if (await _restartGate.WaitAsync(TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false))
        {
            return true;
        }

        if (timeout <= TimeSpan.Zero)
        {
            return false;
        }

        using var deadline = new CancellationTokenSource(timeout, _backoffClock);
        try
        {
            await _restartGate.WaitAsync(deadline.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task _RunEventualTeardownAsync(long shutdownStarted, TimeSpan timeout)
    {
        try
        {
            await _restartGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            await _TeardownUnderGateAsync(shutdownStarted, timeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.ProcessorStopFailed(ex, nameof(ConsumerRegister));
        }
    }

    private async Task _TeardownUnderGateAsync(long shutdownStarted, TimeSpan timeout)
    {
        try
        {
            if (!await PulseAsync(waitTimeout: _GetRemainingTimeout(shutdownStarted, timeout)).ConfigureAwait(false))
            {
                // The drain budget ran out before PulseAsync reached its handle-disposal and
                // finalization stages. This generation is terminal (final disposal, never a restart),
                // so still initiate broker-client shutdown and finalization best-effort in the
                // background instead of abandoning the clients outright.
                _ = _ObserveBestEffortHandleTeardownAsync(_subscriptionHandles.Values.ToArray());
            }
        }
        catch (AggregateException e)
        {
            var innerEx = e.InnerExceptions[0];
            if (innerEx is not OperationCanceledException)
            {
                _logger.ExpectedOperationCanceledException(innerEx, innerEx.Message);
            }
        }
        finally
        {
            try
            {
                // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
                if (_dispatcher is not null)
                {
                    await _dispatcher
                        .DisposeAsync(_GetRemainingTimeout(shutdownStarted, timeout), _hostStoppingToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _state, (int)LifecycleState.Disposed);
                _restartGate.Release();

                // Disposal marked the lifecycle terminal before releasing the gate, so no new
                // restart can enqueue. Reacquiring lets every restart already queued at that
                // boundary observe Disposed and leave before the synchronization primitive closes.
                await _restartGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                _stoppingCts.Dispose();
                _restartGate.Dispose();
            }
        }
    }

    private async Task _ObserveBestEffortHandleTeardownAsync(IReadOnlyCollection<SubscriptionHandle> handles)
    {
        try
        {
            // SubscriptionHandle.DisposeAsync is idempotent via its cached dispose task; TimeSpan.Zero bounds
            // each client ShutdownAsync to its immediate path so shutdown is at least initiated.
            await Task.WhenAll(handles.Select(handle => handle.DisposeAsync(TimeSpan.Zero).AsTask()))
                .ConfigureAwait(false);

            await _FinalizePulseAsync(handles, removeCircuitState: true, _stoppingCtsRegistration, _stoppingCts)
                .ConfigureAwait(false);

            _subscriptionHandles.Clear();
        }
        catch (Exception ex)
        {
            _logger.ProcessorStopFailed(ex, nameof(ConsumerRegister));
        }
    }

    public async Task<bool> PulseAsync(bool removeCircuitState = true, TimeSpan? waitTimeout = null)
    {
        var shutdownTimeout = waitTimeout ?? _RestartShutdownTimeout;
        var shutdownStarted = _backoffClock.GetTimestamp();
        var handles = _subscriptionHandles.Values.ToArray();

        if (!await _RetireHandlesAsync(handles, shutdownTimeout, shutdownStarted).ConfigureAwait(false))
        {
            return false;
        }

        var finalizationTask = _FinalizePulseAsync(handles, removeCircuitState, _stoppingCtsRegistration, _stoppingCts);
        if (
            !await _WaitWithinShutdownBudgetAsync(finalizationTask, shutdownStarted, shutdownTimeout)
                .ConfigureAwait(false)
        )
        {
            return false;
        }

        _subscriptionHandles.Clear();
        return true;
    }

    /// <summary>
    /// Stops the clients of <paramref name="handles"/> within one budget: cancels every subscription concurrently,
    /// waits for their consumer tasks, then disposes them. Returns <see langword="false"/> when the budget expires.
    /// </summary>
    private async Task<bool> _RetireHandlesAsync(
        IReadOnlyCollection<SubscriptionHandle> handles,
        TimeSpan shutdownTimeout,
        long? started = null
    )
    {
        if (handles.Count == 0)
        {
            return true;
        }

        var shutdownStarted = started ?? _backoffClock.GetTimestamp();

        // Signal every subscription concurrently so one slow cancellation callback cannot delay the others.
        var cancellationTask = Task.WhenAll(handles.Select(handle => handle.CancelAsync().AsTask()));
        if (
            !await _WaitWithinShutdownBudgetAsync(cancellationTask, shutdownStarted, shutdownTimeout)
                .ConfigureAwait(false)
        )
        {
            return false;
        }

        // Wait for all consumer tasks to complete
        var allTasks = handles.SelectMany(handle => handle.ConsumerTasks).ToArray();
        if (allTasks.Length > 0)
        {
            try
            {
                if (
                    !await _WaitWithinShutdownBudgetAsync(Task.WhenAll(allTasks), shutdownStarted, shutdownTimeout)
                        .ConfigureAwait(false)
                )
                {
                    return false;
                }
            }
#pragma warning disable ERP022 // Listener cancellation/failure must not prevent client cleanup.
            catch (Exception)
            {
                // ignored
            }
#pragma warning restore ERP022
        }

        // Circuit state is not touched here: only final teardown removes it, because it must survive a rebuild.
        var remaining = _GetRemainingTimeout(shutdownStarted, shutdownTimeout);
        var disposalTask = Task.WhenAll(handles.Select(handle => handle.DisposeAsync(remaining).AsTask()));
        return await _WaitWithinShutdownBudgetAsync(disposalTask, shutdownStarted, shutdownTimeout)
            .ConfigureAwait(false);
    }

    private async Task _FinalizePulseAsync(
        IReadOnlyCollection<SubscriptionHandle> handles,
        bool removeCircuitState,
        CancellationTokenRegistration stoppingRegistration,
        CancellationTokenSource stoppingCts
    )
    {
        if (removeCircuitState && _circuitBreakerStateManager is not null)
        {
            await Task.WhenAll(
                    handles
                        .SelectMany(static handle => handle.CircuitKeys)
                        .Distinct(StringComparer.Ordinal)
                        .Select(circuitKey => _circuitBreakerStateManager.RemoveConsumerAsync(circuitKey).AsTask())
                )
                .ConfigureAwait(false);
        }

        // Dispose the token registration before disposing the CTS to prevent accumulated callbacks
        // across successive restarts. Snapshots keep eventual cleanup isolated from replacement state.
        await stoppingRegistration.DisposeAsync().ConfigureAwait(false);
        stoppingCts.Dispose();
    }

    private TimeSpan _GetRemainingTimeout(long started, TimeSpan timeout)
    {
        var remaining = timeout - _backoffClock.GetElapsedTime(started);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private async Task<bool> _WaitWithinShutdownBudgetAsync(Task task, long started, TimeSpan timeout)
    {
        if (task.IsCompleted)
        {
            await task.ConfigureAwait(false);
            return true;
        }

        var remaining = _GetRemainingTimeout(started, timeout);
        if (remaining == TimeSpan.Zero)
        {
            task.Forget();
            return false;
        }

        try
        {
            await task.WaitAsync(remaining, _backoffClock, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            task.Forget();
            return false;
        }
    }

    /// <summary>
    /// Starts a client generation for every subscription and returns once each client receives, with the establishment
    /// hooks that generation raised. The hooks run on their own and never fault; host startup waits for them.
    /// </summary>
    private ValueTask<IReadOnlyCollection<Task>> _StartSubscriptionsAsync()
    {
        var subscriptions = _selector.GetCandidatesBySubscription();
        _RegisterKnownCircuits(subscriptions);
        return _StartSubscriptionsAsync([.. subscriptions]);
    }

    /// <summary>
    /// Circuits belong to consumer identities, not to the subscriptions their clients consume, so an identity whose
    /// messages arrive through several clients trips once and pauses all of them. Arming the known set also stops
    /// unrecognized keys from reaching the OTel cardinality. Every-instance consumers have no circuit: their deliveries
    /// are at most once, so there is no retry backlog for a breaker to protect.
    /// </summary>
    private void _RegisterKnownCircuits(
        IEnumerable<KeyValuePair<ConsumerSubscriptionKey, IReadOnlyList<ConsumerExecutorDescriptor>>> subscriptions
    )
    {
        _circuitBreakerStateManager?.RegisterKnownConsumers(
            subscriptions
                .SelectMany(static x => x.Value)
                .Where(static x => !x.EveryInstance)
                .Select(CircuitBreakerKeys.For)
                .Distinct(StringComparer.Ordinal)
        );
    }

    /// <summary>
    /// Queues <paramref name="start"/> without the caller's execution context. A consumer loop outlives a caller that
    /// starts it while the host runs, such as the request that adds a runtime subscription or the delivery that closes
    /// a circuit, so it must not keep that caller's ambient tenant, culture, activity, or log scopes and lend them to
    /// every later message. The host's own start keeps its context, which belongs to no request.
    /// </summary>
    private static Task _StartWithoutFlow(Func<Task> start)
    {
        // SuppressFlow throws when the caller already suppressed flow; the start then captures nothing anyway.
        if (ExecutionContext.IsFlowSuppressed())
        {
            return Task.Run(start);
        }

        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(start);
        }
    }

    /// <summary>
    /// Starts a client generation for each of <paramref name="subscriptions"/> concurrently and returns once each
    /// client receives, with the establishment hooks that generation raised.
    /// </summary>
    private async ValueTask<IReadOnlyCollection<Task>> _StartSubscriptionsAsync(
        KeyValuePair<ConsumerSubscriptionKey, IReadOnlyList<ConsumerExecutorDescriptor>>[] subscriptions
    )
    {
        if (subscriptions.Length == 0)
        {
            return [];
        }

        var establishments = new ConcurrentQueue<Task>();
        var startupTasks = new ConcurrentQueue<Task>();

        // The transports whose broker refused a subscription in this pass: their remaining subscriptions would only wait
        // out the same connect failure, so they are left for the next pass.
        var unreachableTransports = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        if (subscriptions.Length == 1)
        {
            await _StartSubscriptionGroupAsync(
                    subscriptions[0],
                    unreachableTransports,
                    establishments,
                    startupTasks,
                    _stoppingCts.Token
                )
                .ConfigureAwait(false);
        }
        else
        {
            await Parallel
                .ForEachAsync(
                    subscriptions,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = _MaxGroupStartupConcurrency,
                        CancellationToken = _stoppingCts.Token,
                    },
                    (match, ct) =>
                        _StartSubscriptionGroupAsync(match, unreachableTransports, establishments, startupTasks, ct)
                )
                .ConfigureAwait(false);
        }

        if (!startupTasks.IsEmpty)
        {
            await Task.WhenAll(startupTasks).ConfigureAwait(false);
        }

        return establishments;
    }

    private async ValueTask _StartSubscriptionGroupAsync(
        KeyValuePair<ConsumerSubscriptionKey, IReadOnlyList<ConsumerExecutorDescriptor>> match,
        ConcurrentDictionary<string, byte> unreachableTransports,
        ConcurrentQueue<Task> establishments,
        ConcurrentQueue<Task> startupTasks,
        CancellationToken cancellationToken
    )
    {
        var subscriptionKey = match.Key;
        var transportKey = subscriptionKey.TransportName ?? string.Empty;
        if (unreachableTransports.ContainsKey(transportKey))
        {
            return;
        }

        var connectivity = _ConnectivityOf(subscriptionKey);
        var handleName = _CreateHandleName(subscriptionKey);
        var everyInstance = subscriptionKey.Kind is ConsumerSubscriptionKind.EveryInstance;
        var descriptors = match.Value;

        var requestedNames = new string[descriptors.Count];
        // A sequential consumer orders by the order its deliveries are admitted in, so they must be admitted one
        // at a time: one client that hands over one delivery at a time. Its concurrency applies after admission,
        // in the dispatcher, where it bounds how many keys run at once.
        var sequential = false;
        // A runtime subscription carries a handler id; no deploy step knows it, so its client creates its topology.
        var provisionsTopology = false;

        for (var i = 0; i < descriptors.Count; i++)
        {
            var descriptor = descriptors[i];
            requestedNames[i] = descriptor.MessageName;

            if (!everyInstance && descriptor.Sequential)
            {
                sequential = true;
            }

            if (descriptor.HandlerId is not null)
            {
                provisionsTopology = true;
            }
        }

        var limit = sequential ? (byte)1 : _selector.GetSubscriptionConcurrentLimit(subscriptionKey);

        // Across hosts, one at a time must take the subscription in, or each would order only its share.
        var intake = _ResolveSequentialIntake(subscriptionKey, descriptors);
        var singleActiveConsumer = intake is SequentialIntake.BrokerSingleActiveConsumer;
        if (intake is SequentialIntake.Unguarded && _unguardedSequentialLogged.TryAdd(handleName, 0))
        {
            _logger.LogSequentialIntakeUnguarded(handleName);
        }

        if (intake is SequentialIntake.DistributedLock)
        {
            var lockedHandle = await _RegisterSubscriptionHandleAsync(
                    subscriptionKey,
                    handleName,
                    everyInstance,
                    descriptors,
                    connectivity
                )
                .ConfigureAwait(false);

            var lockedStartupReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lockedGroupToken = lockedHandle.Cts.Token;
            var lockedTask = Task.Run(
                () =>
                    _ListenWhileHoldingLockAsync(
                        subscriptionKey,
                        lockedHandle,
                        limit,
                        provisionsTopology,
                        requestedNames,
                        lockedStartupReady,
                        lockedGroupToken
                    ),
                CancellationToken.None
            );

            lockedHandle.ConsumerTasks.Add(lockedTask);
            startupTasks.Enqueue(lockedStartupReady.Task);
            return;
        }

        IConsumerClient? firstClient = null;
        ICollection<string> messageNames;
        try
        {
            firstClient = await _CreateConsumerClientAsync(
                    subscriptionKey,
                    limit,
                    provisionsTopology,
                    singleActiveConsumer,
                    cancellationToken
                )
                .ConfigureAwait(false);
            // Before the handle exists, failures surface here, so events log and report connectivity without touching
            // any subscription's health. Once the handle is registered below, _RegisterMessageProcessor replaces these.
            firstClient.AttachCallbacks(onMessage: null, onLog: log =>
                _WriteLog(log, handle: null, client: null, connectivity)
            );
            messageNames = await firstClient
                .FetchMessageNamesAsync(requestedNames, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (BrokerConnectionException e)
        {
            if (firstClient is not null)
            {
                await firstClient.DisposeAsync().ConfigureAwait(false);
            }

            connectivity.ReportBrokerFailure();
            _logger.FailedToConnectToBroker(e);

            if (_transports is not { Named.Count: > 0 })
            {
                // This and every later subscription in the pass get no handle, so no handle can carry the failure.
                _needsFullRestart = true;
                unreachableTransports.TryAdd(transportKey, 0);
                return;
            }

            // With several brokers, one that is down must not stop the others: the subscriptions of this transport
            // stay missing, and the next pass recreates exactly those, leaving the running ones alone.
            _needsPartialRestart = true;
            unreachableTransports.TryAdd(transportKey, 0);
            return;
        }
        // A group that creates its own topology has no deploy step to wait for, so its failure reaches the caller.
        catch (ResourceProvisioningException e) when (!provisionsTopology)
        {
            if (firstClient is not null)
            {
                await firstClient.DisposeAsync().ConfigureAwait(false);
            }

            // The broker answered, so only this subscription's objects are missing: it stays without a handle, the
            // others start, and the next transport check recreates it once the deployment provisions them.
            _needsPartialRestart = true;
            _logger.LogConsumerTopologyMissing(e, handleName);
            return;
        }
        catch
        {
            if (firstClient is not null)
            {
                await firstClient.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }

        var firstClientOwned = false;
        try
        {
            var handle = await _RegisterSubscriptionHandleAsync(
                    subscriptionKey,
                    handleName,
                    everyInstance,
                    descriptors,
                    connectivity
                )
                .ConfigureAwait(false);

            // An every-instance subscription belongs to this process, so a second client would open a second
            // subscription and deliver every message twice here; its concurrency still applies inside the one client.
            // A second client on a sequential subscription would compete for its deliveries and admit them out of order.
            var clientCount = everyInstance || sequential ? 1 : _options.ConsumerThreadCount;

            // Read once: the handle disposes its token source after cancelling it, and a disposed source refuses .Token.
            var groupToken = handle.Cts.Token;

            for (var i = 0; i < clientCount; i++)
            {
                var startupReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var precreatedClient = i == 0 ? firstClient : null;
                if (precreatedClient is not null)
                {
                    firstClientOwned = true;
                }

                var task = Task.Run(
                    async () =>
                    {
                        try
                        {
                            var failureMark = connectivity.FailureMark;
                            var innerClient = precreatedClient
                                ?? await _CreateConsumerClientAsync(
                                        subscriptionKey,
                                        limit,
                                        provisionsTopology,
                                        singleActiveConsumer,
                                        groupToken
                                    )
                                    .ConfigureAwait(false);

                            if (!await handle.AddClientAsync(innerClient).ConfigureAwait(false))
                            {
                                startupReady.TrySetCanceled(groupToken);
                                return;
                            }

                            _RegisterMessageProcessor(innerClient, subscriptionKey, handle, groupToken);

                            Action? onReady = null;
                            if (everyInstance)
                            {
                                onReady = () =>
                                    establishments.Enqueue(
                                        _RaiseSubscriptionEstablished(handleName, descriptors, groupToken)
                                    );

                                // A transport that recovers the subscription on its own reports it here, so the
                                // consumer learns about a gap the core never saw.
                                innerClient.AttachReestablishedCallback(_ =>
                                    _RaiseSubscriptionEstablished(handleName, descriptors, groupToken)
                                );
                            }

                            await innerClient.SubscribeAsync(messageNames, groupToken).ConfigureAwait(false);
                            await _AwaitConsumerReadyThenListenAsync(
                                    innerClient,
                                    startupReady,
                                    onReady,
                                    connectivity,
                                    failureMark,
                                    groupToken
                                )
                                .ConfigureAwait(false);

                            // A client listens until its subscription stops, so one that returned while the
                            // subscription runs consumes nothing more: report it, and the next transport check
                            // rebuilds the subscription.
                            if (!groupToken.IsCancellationRequested)
                            {
                                handle.MarkClientLoopFailed();
                                _logger.LogConsumerClientStoppedListening(handleName);
                            }
                        }
                        // Only the subscription's own cancellation is a stop; a client's internal cancellation that
                        // ends its loop is a failure, handled below.
                        catch (OperationCanceledException) when (groupToken.IsCancellationRequested)
                        {
                            startupReady.TrySetCanceled(groupToken);
                        }
                        catch (BrokerConnectionException e)
                        {
                            handle.MarkClientLoopFailed();
                            connectivity.ReportBrokerFailure();
                            _logger.FailedToConnectToBroker(e);
                            startupReady.TrySetResult();
                        }
                        catch (ResourceProvisioningException e) when (!provisionsTopology)
                        {
                            _OnTopologyMissing(handle, startupReady, e);
                        }
                        catch (Exception e)
                        {
                            startupReady.TrySetException(e);
                            handle.MarkClientLoopFailed();
                            _logger.ConsumerProcessingLoopFailed(e);
                        }
                    },
                    CancellationToken.None
                );

                handle.ConsumerTasks.Add(task);
                startupTasks.Enqueue(startupReady.Task);
            }
        }
        finally
        {
            if (!firstClientOwned)
            {
                await firstClient.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async ValueTask<SubscriptionHandle> _RegisterSubscriptionHandleAsync(
        ConsumerSubscriptionKey subscriptionKey,
        string handleName,
        bool everyInstance,
        IReadOnlyList<ConsumerExecutorDescriptor> descriptors,
        TransportConnectivity connectivity
    )
    {
        var shape = _GetGroupShape(subscriptionKey, descriptors);
        var messageNames = descriptors.Select(static x => x.MessageName).ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        FrozenSet<string> circuitKeys = everyInstance
            ? []
            : descriptors.Select(CircuitBreakerKeys.For).ToFrozenSet(StringComparer.Ordinal);
        SubscriptionHandle handle;

        lock (_shutdownLock)
        {
            // The shutdown sets this state and then lists the handles to retire. A client can finish connecting after
            // that, and nothing would retire a handle added then, so the caller keeps the client and disposes it.
            if ((LifecycleState)Volatile.Read(ref _state) is LifecycleState.Disposing or LifecycleState.Disposed)
            {
                throw new OperationCanceledException("Consumer register was shut down while it was starting.");
            }

            handle = new SubscriptionHandle
            {
                Logger = _logger,
                Cts = CancellationTokenSource.CreateLinkedTokenSource(_stoppingCts.Token),
                SubscriptionName = handleName,
                Admissions = new InboxAdmissionGatherer(_storage, _backoffClock, _logger),
                Shape = shape,
                Connectivity = connectivity,
                MessageNames = messageNames,
                CircuitKeys = circuitKeys,
            };

            _subscriptionHandles[handleName] = handle;
        }

        if (_circuitBreakerStateManager is not null)
        {
            foreach (var circuitKey in handle.CircuitKeys)
            {
                // Re-registering on restart replaces the previous generation's callbacks; they resolve the handles
                // at call time, so they always reach the current clients.
                _circuitBreakerStateManager.RegisterConsumerCallbacks(
                    circuitKey,
                    onPause: epoch => _ApplyCircuitIntentAsync(circuitKey, pause: true, epoch),
                    onResume: epoch => _ApplyCircuitIntentAsync(circuitKey, pause: false, epoch)
                );

                // Normalize HalfOpen → Open: the aborted probe is invalid on rebuilt transport clients.
                // This is a no-op during initial startup (no circuits are in HalfOpen then).
                await _circuitBreakerStateManager.AbortHalfOpenProbeAsync(circuitKey).ConfigureAwait(false);

                // If the circuit is Open (or was just re-normalized from HalfOpen),
                // pre-pause the new handle so newly created clients get paused via AddClientAsync.
                if (_circuitBreakerStateManager.TryGetOpenEpoch(circuitKey, out var openEpoch))
                {
                    await _PauseSubscriptionAsync(handle, openEpoch).ConfigureAwait(false);
                }
            }
        }

        return handle;
    }

    private SequentialIntake _ResolveSequentialIntake(
        ConsumerSubscriptionKey subscriptionKey,
        IReadOnlyList<ConsumerExecutorDescriptor> descriptors
    )
    {
        var capabilities =
            subscriptionKey.TransportName is { } transportName && _transports is not null
                ? _transports.Get(transportName).Capabilities
                : _capabilityModel;

        return SequentialIntakeResolver.Resolve(
            subscriptionKey,
            descriptors,
            capabilities.Providers.FirstOrDefault(static p => p.Role is MessagingProviderRole.Transport),
            _lockProvider is not null && SequentialIntakeResolver.IsDistributedLockConfigured(_lockProvider)
        );
    }

    /// <summary>
    /// Runs a sequential subscription's one client on this host only while the host holds the subscription's lock, so
    /// one host at a time takes its deliveries in. A host without the lock creates no client and tries again every
    /// <see cref="ActiveHostRetryInterval"/>. A holder that loses the lease stops its client and competes again; the
    /// handlers it already admitted finish, because they run on <paramref name="stoppingToken"/>, not on the lease.
    /// </summary>
    private async Task _ListenWhileHoldingLockAsync(
        ConsumerSubscriptionKey subscriptionKey,
        SubscriptionHandle handle,
        byte limit,
        bool provisionsTopology,
        ICollection<string> messageNames,
        TaskCompletionSource startupReady,
        CancellationToken stoppingToken
    )
    {
        var lockProvider = _lockProvider!;
        var resource = MessagingKeys.SequentialIntakeResource(subscriptionKey.Lane, subscriptionKey.SubscriptionName);

        try
        {
            while (!stoppingToken.IsCancellationRequested && !handle.IsDisposing)
            {
                var lease = await _TryAcquireActiveHostAsync(lockProvider, resource, handle, stoppingToken)
                    .ConfigureAwait(false);

                if (lease is null)
                {
                    // Another host listens, so this host's start does not wait for the subscription. The next try is
                    // scheduled before the start completes, so a started host is always already waiting for it.
                    var retry = Task.Delay(ActiveHostRetryInterval, _backoffClock, stoppingToken);
                    startupReady.TrySetResult();
                    await retry.ConfigureAwait(false);
                    continue;
                }

                bool lost;

                await using (lease.ConfigureAwait(false))
                {
                    _logger.LogSequentialIntakeAcquired(handle.SubscriptionName, resource);
                    _intakeHolds?.Hold(resource, lease.LeaseId);

                    try
                    {
                        await _ListenUnderLeaseAsync(
                                subscriptionKey,
                                handle,
                                limit,
                                provisionsTopology,
                                messageNames,
                                startupReady,
                                lease,
                                stoppingToken
                            )
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        _intakeHolds?.Release(resource, lease.LeaseId);
                    }

                    // Read while the lease is alive: a disposed lease owes its caller no loss state.
                    lost = lease.IsLost;
                }

                if (stoppingToken.IsCancellationRequested || handle.IsDisposing)
                {
                    break;
                }

                if (lost)
                {
                    _logger.LogSequentialIntakeLost(handle.SubscriptionName, resource);
                    continue;
                }

                // The client stopped listening on its own and the lock is released, so another host can take over;
                // this one competes again after the interval instead of rebuilding a client that just stopped.
                _logger.LogConsumerClientStoppedListening(handle.SubscriptionName);
                await Task.Delay(ActiveHostRetryInterval, _backoffClock, stoppingToken).ConfigureAwait(false);
            }

            startupReady.TrySetCanceled(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            startupReady.TrySetCanceled(stoppingToken);
        }
        catch (BrokerConnectionException e)
        {
            handle.MarkClientLoopFailed();
            _ConnectivityOf(handle).ReportBrokerFailure();
            _logger.FailedToConnectToBroker(e);
            startupReady.TrySetResult();
        }
        catch (ResourceProvisioningException e) when (!provisionsTopology)
        {
            _OnTopologyMissing(handle, startupReady, e);
        }
        catch (Exception e)
        {
            startupReady.TrySetException(e);
            handle.MarkClientLoopFailed();
            _logger.ConsumerProcessingLoopFailed(e);
        }
    }

    /// <summary>
    /// A client that found its broker objects missing leaves its subscription degraded instead of failing the start: the
    /// deployment's <c>resources provision</c> creates them while the host runs unready, and the transport check rebuilds
    /// the subscription once they exist. Marked before the start is released, so a started host already reports it. A
    /// group that creates its own topology (a runtime subscription) never takes this path: no deploy step would create
    /// what it is missing, so its failure reaches the caller as any other start failure does.
    /// </summary>
    private void _OnTopologyMissing(
        SubscriptionHandle handle,
        TaskCompletionSource startupReady,
        ResourceProvisioningException exception
    )
    {
        handle.MarkClientLoopFailed();
        _logger.LogConsumerTopologyMissing(exception, handle.SubscriptionName);
        startupReady.TrySetResult();
    }

    private async Task<IDistributedLease?> _TryAcquireActiveHostAsync(
        IDistributedLock lockProvider,
        string resource,
        SubscriptionHandle handle,
        CancellationToken stoppingToken
    )
    {
        try
        {
            return await lockProvider
                .TryAcquireAsync(
                    resource,
                    new DistributedLockAcquireOptions
                    {
                        TimeUntilExpires = ActiveHostLeaseDuration,
                        AcquireTimeout = TimeSpan.Zero,
                        Monitoring = LockMonitoringMode.AutoExtend,
                        // Every other host tries once per interval and never waits, so a release wake-up would reach no
                        // one.
                        NotifyWaitersOnRelease = false,
                    },
                    stoppingToken
                )
                .ConfigureAwait(false);
        }
        catch (Exception e) when (!RetryHelper.IsCancellation(e, stoppingToken))
        {
            // A lock store outage leaves the subscription to whichever host still holds it; this one keeps trying.
            _logger.LogSequentialIntakeAcquireFailed(e, handle.SubscriptionName, resource, ActiveHostRetryInterval);
            return null;
        }
    }

    private async Task _ListenUnderLeaseAsync(
        ConsumerSubscriptionKey subscriptionKey,
        SubscriptionHandle handle,
        byte limit,
        bool provisionsTopology,
        ICollection<string> messageNames,
        TaskCompletionSource startupReady,
        IDistributedLease lease,
        CancellationToken stoppingToken
    )
    {
        using var listening = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lease.LostToken);
        IConsumerClient? client = null;

        try
        {
            var failureMark = _ConnectivityOf(handle).FailureMark;
            client = await _CreateConsumerClientAsync(
                    subscriptionKey,
                    limit,
                    provisionsTopology,
                    singleActiveConsumer: false,
                    listening.Token
                )
                .ConfigureAwait(false);

            if (!await handle.AddClientAsync(client).ConfigureAwait(false))
            {
                client = null;
                return;
            }

            // Admitted deliveries run on the host's token, so losing the lease stops intake but not their handlers.
            _RegisterMessageProcessor(client, subscriptionKey, handle, stoppingToken);

            var resolvedMessageNames = await client
                .FetchMessageNamesAsync(messageNames, listening.Token)
                .ConfigureAwait(false);

            await client.SubscribeAsync(resolvedMessageNames, listening.Token).ConfigureAwait(false);
            await _AwaitConsumerReadyThenListenAsync(
                    client,
                    startupReady,
                    onReady: null,
                    _ConnectivityOf(handle),
                    failureMark,
                    listening.Token
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lease.IsLost && !stoppingToken.IsCancellationRequested)
        {
            // The lease is gone: stop taking deliveries in, below, and let the caller compete again.
        }
        finally
        {
            // A handle being disposed shuts its own clients down; otherwise this client is no longer the handle's to
            // report on, so it leaves the handle before it closes, and a late event from it cannot degrade the handle.
            if (client is not null && handle.TryRetireClient(client))
            {
                await client.ShutdownAsync(_RestartShutdownTimeout, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private TransportConnectivity _ConnectivityOf(SubscriptionHandle handle) => handle.Connectivity ?? _connectivity;

    // A subscription reports into its own broker's connectivity, so one broker's outage never reads as another's.
    private TransportConnectivity _ConnectivityOf(ConsumerSubscriptionKey subscriptionKey) =>
        subscriptionKey.TransportName is { } transportName
        && _transports?.TryGet(transportName, out var transport) == true
            ? transport.Connectivity
            : _connectivity;

    private Task<IConsumerClient> _CreateConsumerClientAsync(
        ConsumerSubscriptionKey subscriptionKey,
        byte groupConcurrent,
        bool provisionsTopology,
        bool singleActiveConsumer,
        CancellationToken cancellationToken
    )
    {
        var factory = subscriptionKey.TransportName is { } transportName
            ? _transports!.Get(transportName).ConsumerClientFactory
            : _consumerClientFactory;

        return factory.CreateAsync(
            new ConsumerClientRequest(
                subscriptionKey.SubscriptionName,
                groupConcurrent,
                subscriptionKey.Lane,
                subscriptionKey.Kind,
                _instanceId
            )
            {
                ProvisionsTopology = provisionsTopology,
                SingleActiveConsumer = singleActiveConsumer,
            },
            cancellationToken
        );
    }

    // Names the clients of one subscription on one lane; circuits are keyed by consumer identity instead. The kind is
    // part of the name because a competing and an every-instance subscription never share clients.
    private static string _CreateHandleName(ConsumerSubscriptionKey subscriptionKey)
    {
        // A named transport's subscription is its own broker object, never the default one's of the same name.
        if (subscriptionKey.TransportName is { } transportName)
        {
            return $"{transportName}/{_CreateHandleName(subscriptionKey with { TransportName = null })}";
        }

        return subscriptionKey.Kind is ConsumerSubscriptionKind.EveryInstance
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{(short)subscriptionKey.Lane}:{subscriptionKey.SubscriptionName}:every-instance"
            )
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{(short)subscriptionKey.Lane}:{subscriptionKey.SubscriptionName}"
            );
    }

    private async Task _AwaitConsumerReadyThenListenAsync(
        IConsumerClient innerClient,
        TaskCompletionSource startupReady,
        Action? onReady,
        TransportConnectivity connectivity,
        long failureMark,
        CancellationToken cancellationToken
    )
    {
        var readinessTask = innerClient.WaitUntilReadyAsync(cancellationToken).AsTask();

        if (readinessTask.IsCompleted)
        {
            await readinessTask.ConfigureAwait(false);
            // A ready client is the success that ends an outage on a transport whose clients the register rebuilds.
            connectivity.ReportEstablished(failureMark);
            onReady?.Invoke();
            startupReady.TrySetResult();
            await innerClient.ListeningAsync(_options.ConsumerPollTimeout, cancellationToken).ConfigureAwait(false);
            return;
        }

        var listeningTask = Task.Run(
            () => innerClient.ListeningAsync(_options.ConsumerPollTimeout, cancellationToken).AsTask(),
            CancellationToken.None
        );

        var completedTask = await Task.WhenAny(readinessTask, listeningTask).ConfigureAwait(false);
        if (completedTask == listeningTask)
        {
            await listeningTask.ConfigureAwait(false);

            // A client that returned before it was ready will never be: waiting for it would hold the start forever.
            if (!readinessTask.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The consumer client stopped listening before it was ready.");
            }
        }

        await readinessTask.ConfigureAwait(false);
        connectivity.ReportEstablished(failureMark);

        // The hook is raised once the subscription receives and runs beside the listening client, so no message
        // published after establishment is lost to it. The listening loop never waits for it: a hook that restarts the
        // clients would otherwise wait on its own consumer task.
        onReady?.Invoke();
        startupReady.TrySetResult();
        await listeningTask.ConfigureAwait(false);
    }

    private async ValueTask _RestartCoreAsync()
    {
        var current = (LifecycleState)Volatile.Read(ref _state);
        if (current is LifecycleState.Disposing or LifecycleState.Disposed or LifecycleState.Starting)
        {
            return;
        }

        Interlocked.Exchange(ref _pendingTopologyRefresh, 0);
        Interlocked.Exchange(ref _pendingRestart, _PendingRestartNone);

        if (Interlocked.CompareExchange(ref _state, (int)LifecycleState.Starting, (int)current) != (int)current)
        {
            return;
        }

        // Preserve circuit breaker state across transport restarts — broker reconnects
        // are orthogonal to handler failures tracked by the circuit breaker.
        if (!await PulseAsync(removeCircuitState: false).ConfigureAwait(false))
        {
            _needsFullRestart = true;
            _logger.ProcessorStopFailed(
                new TimeoutException("The previous consumer generation did not stop before the restart deadline."),
                nameof(ConsumerRegister)
            );
            Interlocked.Exchange(ref _pendingRestart, _PendingRestartNone);
            Interlocked.CompareExchange(ref _state, (int)LifecycleState.Running, (int)LifecycleState.Starting);
            return;
        }

        // Final shutdown can win while the old clients are draining. Re-check the lifecycle
        // before allocating replacement state so a queued stop cannot be undone by this restart.
        lock (_shutdownLock)
        {
            current = (LifecycleState)Volatile.Read(ref _state);
            if (current is LifecycleState.Disposing or LifecycleState.Disposed)
            {
                return;
            }

            _stoppingCts = CancellationTokenSource.CreateLinkedTokenSource(_hostStoppingToken);
            _stoppingCtsRegistration = _stoppingCts.Token.Register(_OnCancellationRequested);
        }

        // Every handle is recreated below, so no earlier failure survives this generation.
        _needsFullRestart = false;
        _needsPartialRestart = false;

        try
        {
            // Nothing waits for the establishment hooks under the restart gate: a hook that attaches a runtime
            // subscription restarts the clients again, and that restart needs the gate this one holds.
            await _StartWithoutFlow(async () => _ = await _StartSubscriptionsAsync().ConfigureAwait(false))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
            when ((LifecycleState)Volatile.Read(ref _state) is LifecycleState.Disposing or LifecycleState.Disposed)
        {
            // Final shutdown canceled the replacement generation after it won publication.
            // The shutdown owner will drain and dispose the captured handles under the gate.
            return;
        }
        catch
        {
            // Clean up any partially created consumer handles and the CTS created above.
            try
            {
                await PulseAsync().ConfigureAwait(false);
            }
#pragma warning disable ERP022 // Best-effort cleanup — state reset below prevents stale handles from being accessible.
            catch
            {
                // ignore
            }
#pragma warning restore ERP022

            // The cleanup discarded every handle and the degraded clients they held, so the register itself must say
            // that no consumer runs.
            _needsFullRestart = true;
            Interlocked.CompareExchange(ref _state, (int)LifecycleState.NotStarted, (int)LifecycleState.Starting);
            Interlocked.Exchange(ref _pendingTopologyRefresh, 0);
            Interlocked.Exchange(ref _pendingRestart, _PendingRestartNone);
            _ShutDownIfHostIsStopping();
            throw;
        }

        Interlocked.CompareExchange(ref _state, (int)LifecycleState.Running, (int)LifecycleState.Starting);
    }

    private async ValueTask _DrainPendingWorkAsync()
    {
        while (true)
        {
            if ((LifecycleState)Volatile.Read(ref _state) is LifecycleState.Disposing or LifecycleState.Disposed)
            {
                return;
            }

            var pendingRestart = Interlocked.Exchange(ref _pendingRestart, _PendingRestartNone);
            if (pendingRestart != _PendingRestartNone)
            {
                var force = pendingRestart == _PendingRestartForced;
                var restoringHealth = _HasUnhealthyState();
                if (force || restoringHealth)
                {
                    if (restoringHealth)
                    {
                        Interlocked.Increment(ref _healthRestarts);
                    }

                    try
                    {
                        await _RebuildAsync(force).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (restoringHealth)
                        {
                            Interlocked.Decrement(ref _healthRestarts);
                        }
                    }
                }

                continue;
            }

            if (Interlocked.Exchange(ref _pendingTopologyRefresh, 0) == 1)
            {
                await _ApplyTopologyChangeAsync().ConfigureAwait(false);
                continue;
            }

            break;
        }
    }

    /// <summary>
    /// Applies a circuit's pause or resume to every client that consumes the circuit's identity. A client shared by
    /// several identities resumes only once none of its other circuits is still Open, so one identity recovering never
    /// releases deliveries of another that is still tripped.
    /// </summary>
    private async ValueTask _ApplyCircuitIntentAsync(string circuitKey, bool pause, long epoch)
    {
        foreach (var handle in _subscriptionHandles.Values)
        {
            if (!handle.CircuitKeys.Contains(circuitKey))
            {
                continue;
            }

            if (!pause && _IsAnotherCircuitOpen(handle, circuitKey))
            {
                continue;
            }

            await _ApplySubscriptionIntentAsync(handle, pause, epoch).ConfigureAwait(false);
        }
    }

    private bool _IsAnotherCircuitOpen(SubscriptionHandle handle, string circuitKey)
    {
        foreach (var other in handle.CircuitKeys)
        {
            if (
                !string.Equals(other, circuitKey, StringComparison.Ordinal)
                && _circuitBreakerStateManager?.GetState(other) is CircuitBreakerState.Open
            )
            {
                return true;
            }
        }

        return false;
    }

    private ValueTask _PauseSubscriptionAsync(SubscriptionHandle handle, long epoch)
    {
        return _ApplySubscriptionIntentAsync(handle, pause: true, epoch);
    }

    private async ValueTask _ApplySubscriptionIntentAsync(SubscriptionHandle handle, bool pause, long epoch)
    {
        if (
            handle.IsDisposing
            || (LifecycleState)Volatile.Read(ref _state) is LifecycleState.Disposing or LifecycleState.Disposed
        )
        {
            return;
        }

        try
        {
            await handle.ApplyGate.WaitAsync(handle.Cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (handle.IsDisposing || epoch < handle.LastAppliedEpoch)
            {
                _logger.StaleCircuitIntentSkipped(handle.SubscriptionName, epoch, handle.LastAppliedEpoch);
                return;
            }

            if (pause)
            {
                await _PauseClientsAsync(handle).ConfigureAwait(false);
            }
            else
            {
                await _ResumeClientsAsync(handle).ConfigureAwait(false);
            }

            handle.LastAppliedEpoch = epoch;
        }
        finally
        {
            handle.ApplyGate.Release();
        }
    }

    private async ValueTask _PauseClientsAsync(SubscriptionHandle handle)
    {
        _logger.CircuitBreakerOpenedPausingConsumers(handle.SubscriptionName);

        // Do NOT cancel the CTS here — the ListeningAsync loops must stay alive so they can
        // resume without restarting tasks. Transport-level pause (PauseAsync) is sufficient:
        // MRES-based transports block at the pause gate, RabbitMQ cancels the consumer,
        // and Kafka pauses partition polling.
        handle.IsPaused = true;
        var snapshot = handle.SnapshotClients();

        await Task.WhenAll(
                snapshot.Select(async client =>
                {
                    try
                    {
                        await client.PauseAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.PauseConsumerClientFailed(ex, handle.SubscriptionName);
                    }
                })
            )
            .ConfigureAwait(false);
    }

    private async ValueTask _ResumeClientsAsync(SubscriptionHandle handle)
    {
        _logger.ResumingConsumersHalfOpen(handle.SubscriptionName);

        // No CTS recreation needed — the original CTS was never cancelled during pause,
        // so ListeningAsync loops are still running. Just un-gate the transport.
        handle.IsPaused = false;
        var snapshot = handle.SnapshotClients();
        ConcurrentBag<Exception> failures = [];

        // Some transports start their deliveries again on resume, so a resume leaves the caller's context like a start.
        await _StartWithoutFlow(() => Task.WhenAll(snapshot.Select(resumeAsync))).ConfigureAwait(false);

        async Task resumeAsync(IConsumerClient client)
        {
            try
            {
                await client.ResumeAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.ResumeConsumerClientFailed(ex, handle.SubscriptionName);
                failures.Add(ex);
            }
        }

        if (failures.IsEmpty)
        {
            return;
        }

        var failureList = failures.ToArray();

        if (failureList.Length == 1)
        {
            throw failureList[0];
        }

        throw new AggregateException(
            $"Failed to resume one or more consumer clients for subscription '{handle.SubscriptionName}'.",
            failureList
        );
    }

    private void _RegisterMessageProcessor(
        IConsumerClient client,
        ConsumerSubscriptionKey subscriptionKey,
        SubscriptionHandle clientHandle,
        CancellationToken hostShutdownToken
    )
    {
        if (subscriptionKey.Kind is ConsumerSubscriptionKind.EveryInstance)
        {
            client.AttachCallbacks(
                (transportMessage, sender) =>
                {
                    // A delivery proves the broker answers, so it ends any failure run, a sends' run included.
                    _ConnectivityOf(clientHandle).ReportBrokerSuccess();

                    return _OnEveryInstanceMessageAsync(
                        client,
                        subscriptionKey,
                        transportMessage,
                        sender,
                        hostShutdownToken
                    );
                },
                log => _WriteLog(log, clientHandle, client, _ConnectivityOf(clientHandle))
            );

            return;
        }

        client.AttachCallbacks(
            (transportMessage, sender) =>
            {
                _ConnectivityOf(clientHandle).ReportBrokerSuccess();

                return _OnCompetingMessageAsync(
                    client,
                    subscriptionKey,
                    clientHandle,
                    transportMessage,
                    sender,
                    hostShutdownToken
                );
            },
            log => _WriteLog(log, clientHandle, client, _ConnectivityOf(clientHandle))
        );
    }

    /// <summary>
    /// Logs a client's transport event and applies it to that client's health on <paramref name="handle"/>, the handle
    /// the client was created for. Binding the handle object rather than its name keeps a retired client's late event
    /// on the retired handle, which nothing reads, instead of on its replacement.
    /// </summary>
    private void _WriteLog(
        LogMessageEventArgs logMessage,
        SubscriptionHandle? handle,
        IConsumerClient? client,
        TransportConnectivity connectivity
    )
    {
        var reason = LogSanitizer.Sanitize(logMessage.Reason) ?? string.Empty;

        switch (logMessage.LogType)
        {
            case MqLogType.ConsumerCancelled:
                // A transport that pauses by cancelling its consumer reports that cancel too, so a paused handle's
                // cancel is not a failure. A broker cancel during the pause surfaces when the resume consumes again.
                if (handle is not null && client is not null && !handle.IsPausedForEvent)
                {
                    handle.MarkClientDegraded(client);
                }

                _logger.RabbitMqConsumerCancelled(reason);
                break;
            case MqLogType.ConsumerRegistered:
                if (client is not null)
                {
                    handle?.MarkClientHealthy(client);
                }

                connectivity.ReportBrokerSuccess();
                _logger.RabbitMqConsumerRegistered(reason);
                break;
            case MqLogType.ConsumerUnregistered:
                _logger.RabbitMqConsumerUnregistered(reason);
                break;
            case MqLogType.ConsumerShutdown:
                _ReportClientFailure(handle, client, connectivity);
                _logger.RabbitMqConsumerShutdown(reason);
                break;
            case MqLogType.ConsumeError:
                _logger.KafkaClientConsumeError(reason);
                break;
            case MqLogType.ConsumeRetries:
                _logger.KafkaClientConsumeRetrying(reason);
                break;
            case MqLogType.ServerConnError:
                _ReportClientFailure(handle, client, connectivity);
                _logger.KafkaServerConnectionError(reason);
                break;
            case MqLogType.ExceptionReceived:
                _logger.AzureServiceBusSubscriberReceivedError(reason);
                break;
            case MqLogType.AsyncErrorEvent:
                _logger.NatsSubscriberReceivedError(reason);
                break;
            case MqLogType.ConnectError:
                _ReportClientFailure(handle, client, connectivity);
                _logger.NatsServerConnectionError(reason);
                break;
            case MqLogType.InvalidIdFormat:
                _logger.AmazonSqsInvalidIdFormat(reason);
                break;
            case MqLogType.MessageNotInflight:
                _logger.AmazonSqsMessageNotInflight(reason);
                break;
            // A malformed stream entry says nothing about the client's connection, so it is diagnostic only.
            case MqLogType.RedisConsumeError:
                _logger.RedisClientConsumeError(reason);
                break;
            case MqLogType.TransportConfigurationWarning:
                _logger.TransportConfigurationWarning(reason);
                break;
            // The client recovers on its own, so these leave its health alone: rebuilding a client that is
            // already retrying would only add churn while the broker is down.
            case MqLogType.BrokerUnreachable:
            {
                // A client that retries on a timer reports every retry. Once the run has made the broker unreachable,
                // the outage is already logged, so further retries stay quiet until the broker is reachable again.
                var counted = connectivity.IsReachable;
                if (!_IsRetired(handle, client))
                {
                    connectivity.ReportBrokerFailure();
                }

                if (counted)
                {
                    _logger.TransportBrokerUnreachable(reason);
                }

                break;
            }
            case MqLogType.BrokerReachable:
                connectivity.ReportBrokerSuccess();
                _logger.TransportBrokerReachable(reason);
                break;
            case MqLogType.SettlementFailed:
                _logger.TransportSettlementFailed(reason);
                break;
            default:
                throw new InvalidOperationException($"Unknown {nameof(MqLogType)}={logMessage.LogType}");
        }
    }

    // A transport may still be closing a client in the background after its shutdown returned. What such a client reports
    // is its own close, and counting it would fail the broker its replacement is already using.
    private static void _ReportClientFailure(
        SubscriptionHandle? handle,
        IConsumerClient? client,
        TransportConnectivity connectivity
    )
    {
        if (_IsRetired(handle, client))
        {
            return;
        }

        if (handle is not null && client is not null)
        {
            handle.MarkClientDegraded(client);
        }

        connectivity.ReportBrokerFailure();
    }

    private static bool _IsRetired(SubscriptionHandle? handle, IConsumerClient? client)
    {
        return handle is not null && client is not null && handle.IsRetired(client);
    }

    private enum LifecycleState
    {
        NotStarted = 0,
        Starting = 1,
        Running = 2,
        Disposing = 3,
        Disposed = 4,
    }

    private sealed class SubscriptionHandle
    {
        private readonly Lock _clientsLock = new();
        private Task? _disposeTask;
        private bool _disposing;
        private bool _isPaused;

        // SemaphoreSlim.Dispose never completes queued waiters and breaks the holder's release.
        // This handle-generation gate is intentionally left undisposed; disposal is signalled by
        // _disposing and checked before waiting and after acquiring the gate.
        public SemaphoreSlim ApplyGate { get; } = new(1, 1);

#pragma warning disable IDE0032 // Uses Volatile read/write for cross-thread visibility between ApplyGate and admission logging.
        private long _lastAppliedEpoch;
#pragma warning restore IDE0032

        public long LastAppliedEpoch
        {
            get => Volatile.Read(ref _lastAppliedEpoch);
            set => Volatile.Write(ref _lastAppliedEpoch, value);
        }

        private long _consecutiveDeliveryFailures;

        /// <summary>
        /// Counts a delivery the core could not take in and returns the count since the last one it took in, so the
        /// redelivery delay grows while the cause, usually a store outage, lasts.
        /// </summary>
        public long RecordDeliveryFailure() => Interlocked.Increment(ref _consecutiveDeliveryFailures);

        /// <summary>The count <see cref="RecordDeliveryFailure"/> last returned, for a delivery whose failure another one counts.</summary>
        public long DeliveryFailures => Interlocked.Read(ref _consecutiveDeliveryFailures);

        /// <summary>Starts the redelivery delay over once a delivery is taken in again.</summary>
        public void RecordDeliveryTakenIn() => Interlocked.Exchange(ref _consecutiveDeliveryFailures, 0);

        private readonly List<IConsumerClient> _clients = [];

        // A client loop that ended in failure no longer consumes, and no later event from its client can revive it, so
        // it is recorded under this marker, which no client's ConsumerRegistered removes; only the replacement clears it.
        private static readonly object _FailedClientLoop = new();

        // Client event callbacks read and write health, and a transport can raise them on its own dispatcher thread
        // while a thread holding _clientsLock waits on that dispatcher (a RabbitMQ channel's synchronous Dispose during
        // shutdown does), so health never takes _clientsLock.
        private readonly Lock _healthLock = new();

        // Health is kept per client because one client's ConsumerRegistered says nothing about a sibling that lost its
        // channel; the handle is degraded while any entry remains.
        private readonly HashSet<object> _degraded = [with(ReferenceEqualityComparer.Instance)];

        public required ILogger Logger { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required string SubscriptionName { get; init; }

        /// <summary>Gathers the inbox writes of the batch consumers this handle delivers to.</summary>
        public required InboxAdmissionGatherer Admissions { get; init; }

        /// <summary>The group shape the clients were started for; a topology change rebuilds the handle when it differs.</summary>
        public required string Shape { get; init; }

        /// <summary>The lane-qualified circuit keys of the consumer identities this handle's clients deliver to.</summary>
        // The broker this subscription's clients report their sends and receives into; null reports into the default one.
        public TransportConnectivity? Connectivity { get; init; }

        /// <summary>The message names this handle's clients were started for.</summary>
        public FrozenSet<string> MessageNames { get; init; } = [];

        public bool WasStartedFor(string messageName) => MessageNames.Contains(messageName);

        public FrozenSet<string> CircuitKeys { get; init; } = [];
        public ConcurrentBag<Task> ConsumerTasks { get; init; } = [];

        public bool IsPaused
        {
            get
            {
                lock (_clientsLock)
                {
                    return _isPaused;
                }
            }
            set
            {
                lock (_clientsLock)
                {
                    _isPaused = value;
                }
            }
        }

        public bool IsDisposing
        {
            get
            {
                lock (_clientsLock)
                {
                    return _disposing;
                }
            }
        }

        public bool IsDegraded
        {
            get
            {
                lock (_healthLock)
                {
                    return _degraded.Count > 0;
                }
            }
        }

        /// <summary>
        /// Gets whether the circuit breaker has paused the handle, for a client event callback. It reads the flag without
        /// <c>_clientsLock</c> for the reason <c>_healthLock</c> exists; a pause racing the event decides it either way.
        /// </summary>
        public bool IsPausedForEvent => Volatile.Read(ref _isPaused);

        // Clients a sequential subscription stopped when its host lost the lock: they no longer belong to the handle, so
        // the events they raise while closing must not degrade it.
        private readonly HashSet<IConsumerClient> _retired = [with(ReferenceEqualityComparer.Instance)];

        public void MarkClientDegraded(IConsumerClient client)
        {
            lock (_healthLock)
            {
                if (!_retired.Contains(client))
                {
                    _degraded.Add(client);
                }
            }
        }

        /// <summary>
        /// Gets whether <paramref name="client"/> was taken out of the handle or the handle is being disposed. It reads
        /// the disposal flag without <c>_clientsLock</c> for the reason <c>_healthLock</c> exists.
        /// </summary>
        public bool IsRetired(IConsumerClient client)
        {
            if (Volatile.Read(ref _disposing))
            {
                return true;
            }

            lock (_healthLock)
            {
                return _retired.Contains(client);
            }
        }

        /// <summary>
        /// Takes <paramref name="client"/> out of the handle, so its caller shuts it down. Returns
        /// <see langword="false"/> when the handle is being disposed, which shuts the client down itself.
        /// </summary>
        public bool TryRetireClient(IConsumerClient client)
        {
            lock (_clientsLock)
            {
                if (_disposing || !_clients.Remove(client))
                {
                    return false;
                }
            }

            lock (_healthLock)
            {
                _retired.Add(client);
                _degraded.Remove(client);
            }

            return true;
        }

        public void MarkClientHealthy(IConsumerClient client)
        {
            lock (_healthLock)
            {
                _degraded.Remove(client);
            }
        }

        public void MarkClientLoopFailed()
        {
            lock (_healthLock)
            {
                _degraded.Add(_FailedClientLoop);
            }
        }

        public bool IsPauseAppliedForEpoch(long epoch)
        {
            lock (_clientsLock)
            {
                return LastAppliedEpoch == epoch && _isPaused;
            }
        }

        public async ValueTask<bool> AddClientAsync(IConsumerClient client)
        {
            bool shouldPause;
            bool shouldDispose;
            lock (_clientsLock)
            {
                if (_disposing)
                {
                    shouldDispose = true;
                    shouldPause = false;
                }
                else
                {
                    shouldDispose = false;
                    _clients.Add(client);
                    shouldPause = _isPaused;
                }
            }

            if (shouldDispose)
            {
                // Already shutting down — dispose outside the lock so we can properly await.
                await client.DisposeAsync().ConfigureAwait(false);
                return false;
            }

            // The client is already in the list, so a circuit transition that runs while its pause is in flight reaches
            // it, and a resume can complete before that pause does. Applying only the state read above would then leave
            // the client paused under a resumed circuit, so re-read the state after each change until it holds still;
            // the last change always follows the last transition's own call on this client.
            var applied = false;
            while (shouldPause != applied)
            {
                try
                {
                    if (shouldPause)
                    {
                        await client.PauseAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        await client.ResumeAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    if (shouldPause)
                    {
                        Logger.LogPauseNewlyAddedClientFailed(ex, SubscriptionName);
                    }
                    else
                    {
                        Logger.ResumeConsumerClientFailed(ex, SubscriptionName);
                    }

                    lock (_clientsLock)
                    {
                        _clients.Remove(client);
                    }

                    await client.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                applied = shouldPause;

                lock (_clientsLock)
                {
                    if (_disposing)
                    {
                        return false;
                    }

                    shouldPause = _isPaused;
                }
            }

            return true;
        }

        public IConsumerClient[] SnapshotClients()
        {
            lock (_clientsLock)
            {
                return [.. _clients];
            }
        }

        public async ValueTask CancelAsync()
        {
            lock (_clientsLock)
            {
                if (_disposeTask is not null)
                {
                    return;
                }
            }

            try
            {
                await Cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // A concurrent idempotent disposal already canceled and retired this generation.
            }
        }

        public ValueTask DisposeAsync(TimeSpan shutdownTimeout)
        {
            lock (_clientsLock)
            {
                if (_disposeTask is { } disposeTask)
                {
                    return new ValueTask(disposeTask);
                }

                _disposing = true;
                _disposeTask = _DisposeCoreAsync([.. _clients], shutdownTimeout);
                return new ValueTask(_disposeTask);
            }
        }

        private async Task _DisposeCoreAsync(IReadOnlyCollection<IConsumerClient> clients, TimeSpan shutdownTimeout)
        {
            await Cts.CancelAsync().ConfigureAwait(false);
            Cts.Dispose();

            await Task.WhenAll(clients.Select(client => client.ShutdownAsync(shutdownTimeout).AsTask()))
                .ConfigureAwait(false);
        }
    }
}

internal static partial class ConsumerRegisterLog
{
    // Logs the message's identity, never its body or headers: the body is the caller's payload, and TransportMessage has
    // no ToString, so passing it whole logged only its type name. The headers are read without the throwing Id and
    // Name accessors because a message that failed processing may be the one missing them.
    internal static void LogProcessReceivedMessageFailed(
        this ILogger logger,
        Exception exception,
        TransportMessage message
    )
    {
        message.Headers.TryGetValue(Headers.MessageId, out var messageId);
        message.Headers.TryGetValue(Headers.MessageName, out var messageName);

        // Broker-supplied header values are untrusted, so strip line breaks and control characters before they reach
        // a log line.
        logger.LogProcessReceivedMessageFailed(
            exception,
            LogSanitizer.Sanitize(messageId),
            LogSanitizer.Sanitize(messageName)
        );
    }

    [LoggerMessage(
        EventId = 126,
        EventName = "ProcessReceivedMessageFailed",
        Level = LogLevel.Error,
        Message = "An exception occurred when processing received message {MessageId} ({MessageName})."
    )]
    private static partial void LogProcessReceivedMessageFailed(
        this ILogger logger,
        Exception exception,
        string? messageId,
        string? messageName
    );

    [LoggerMessage(
        EventId = 2,
        EventName = "PauseNewlyAddedClientFailed",
        Level = LogLevel.Error,
        Message = "Failed to pause newly added consumer client for subscription '{SubscriptionName}'."
    )]
    internal static partial void LogPauseNewlyAddedClientFailed(
        this ILogger logger,
        Exception exception,
        string subscriptionName
    );

    [LoggerMessage(
        EventId = 4134,
        EventName = "InboxAdmissionRetrying",
        Level = LogLevel.Warning,
        Message = "Storing received message '{MessageId}' in the inbox failed; retry {Retry} of {Retries} in {Delay}."
    )]
    internal static partial void LogInboxAdmissionRetrying(
        this ILogger logger,
        Exception exception,
        string? messageId,
        int retry,
        int retries,
        TimeSpan delay
    );

    [LoggerMessage(
        EventId = 4170,
        EventName = "InboxGroupAdmissionSplit",
        Level = LogLevel.Warning,
        Message = "The inbox write of {Count} messages for consumer '{ConsumerIdentity}' failed for a reason that is not an outage; each message is now stored on its own."
    )]
    internal static partial void InboxGroupAdmissionSplit(
        this ILogger logger,
        Exception exception,
        int count,
        string? consumerIdentity
    );

    [LoggerMessage(
        EventId = 4142,
        EventName = "SequentialIntakeUnguarded",
        Level = LogLevel.Warning,
        Message = "Sequential consumer subscription '{SubscriptionName}' is listened to by every host: its transport does not route each key to one consumer or deliver the subscription to one consumer at a time, and messaging has no distributed lock (UseDistributedLock) to elect one host. Each host orders only the deliveries it receives; run one host, or configure a messaging distributed lock."
    )]
    internal static partial void LogSequentialIntakeUnguarded(this ILogger logger, string subscriptionName);

    [LoggerMessage(
        EventId = 4143,
        EventName = "SequentialIntakeAcquired",
        Level = LogLevel.Information,
        Message = "This host holds lock '{Resource}' and takes in sequential consumer subscription '{SubscriptionName}'."
    )]
    internal static partial void LogSequentialIntakeAcquired(
        this ILogger logger,
        string subscriptionName,
        string resource
    );

    [LoggerMessage(
        EventId = 4144,
        EventName = "SequentialIntakeLost",
        Level = LogLevel.Warning,
        Message = "This host lost lock '{Resource}' and stopped taking in sequential consumer subscription '{SubscriptionName}'; handlers already running finish, and the host competes for the lock again."
    )]
    internal static partial void LogSequentialIntakeLost(this ILogger logger, string subscriptionName, string resource);

    [LoggerMessage(
        EventId = 4145,
        EventName = "SequentialIntakeAcquireFailed",
        Level = LogLevel.Warning,
        Message = "Acquiring lock '{Resource}' for sequential consumer subscription '{SubscriptionName}' failed; the host tries again in {Delay}."
    )]
    internal static partial void LogSequentialIntakeAcquireFailed(
        this ILogger logger,
        Exception exception,
        string subscriptionName,
        string resource,
        TimeSpan delay
    );

    [LoggerMessage(
        EventId = 4146,
        EventName = "ConsumerClientStoppedListening",
        Level = LogLevel.Error,
        Message = "A consumer client of subscription '{SubscriptionName}' stopped listening before its subscription was stopped; the subscription consumes nothing on it until it is rebuilt."
    )]
    internal static partial void LogConsumerClientStoppedListening(this ILogger logger, string subscriptionName);

    [LoggerMessage(
        EventId = 4147,
        EventName = "ConsumerTopologyMissing",
        Level = LogLevel.Error,
        Message = "Subscription '{SubscriptionName}' consumes nothing: the broker objects it reads are not provisioned. The transport check retries it every 30 seconds until the deployment provisions them."
    )]
    internal static partial void LogConsumerTopologyMissing(
        this ILogger logger,
        ResourceProvisioningException exception,
        string subscriptionName
    );

    [LoggerMessage(
        EventId = 4164,
        EventName = "DetachedSubscriptionDeliveryRejected",
        Level = LogLevel.Debug,
        Message = "Rejected message '{MessageId}' ({MessageName}) on subscription '{SubscriptionName}' because its runtime handler was detached while the client was stopping."
    )]
    internal static partial void DetachedSubscriptionDeliveryRejected(
        this ILogger logger,
        string? messageId,
        string? messageName,
        string? subscriptionName
    );
}
