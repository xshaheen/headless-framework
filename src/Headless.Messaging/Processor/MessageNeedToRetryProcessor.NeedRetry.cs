// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using Headless.Checks;
using Headless.DistributedLocks;
using Headless.Fencing;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.RequestReply;
using Headless.Messaging.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Processor;

/// <summary>
/// Processes messages that need to be retried, with adaptive polling and circuit breaker awareness.
/// Dashboards and observability extensions resolve it through <see cref="IRetryProcessorMonitor"/>
/// rather than depending on this runtime implementation.
/// </summary>
internal sealed partial class MessageNeedToRetryProcessor : IProcessor, IRetryProcessorMonitor
{
    private readonly ILogger<MessageNeedToRetryProcessor> _logger;
    private readonly IDispatcher _dispatcher;
    private readonly TimeSpan _baseInterval;
    private readonly TimeSpan _maxInterval;
    private readonly TimeSpan? _startupDelayOverride;
    private readonly IOptions<MessagingOptions> _options;
    private readonly TimeSpan _initialDispatchGrace;
    private readonly ICircuitBreakerMonitor? _circuitBreakerMonitor;
    private readonly ICircuitBreakerStateManager? _circuitBreakerStateManager;
    private readonly MethodMatcherCache? _consumerResolver;
    private readonly IMessagingCapabilityModel? _capabilityModel;
    private readonly MessagingMetrics _metrics;
    private readonly InboxMetricPolicy _inboxMetricPolicy;
    private readonly IConsumerHostOwnership? _hostOwnership;
    private readonly ConsumerRateLimiters? _rateLimiters;
    private readonly bool _adaptivePolling;
    private readonly double _circuitOpenRateThreshold;
    private readonly Dictionary<RetryQuadrantKey, RetryQuadrantState> _quadrants;
    private readonly RetryQuadrantState[] _quadrantStates;
    private readonly ConcurrentDictionary<Type, byte> _unsupportedCircuitDeferralProviders = new();
    private int _monitorOnlyRetainWarned;

    private readonly Lock _pickupGate = new();
    private bool _acceptingPickup = true;

    private const int _StoragePickupErrorEscalationThreshold = 3;

    public MessageNeedToRetryProcessor(
        IOptions<MessagingOptions> options,
        IOptions<RetryProcessorOptions> retryOptions,
        ILogger<MessageNeedToRetryProcessor> logger,
        IDispatcher dispatcher,
        [FromKeyedServices(MessagingKeys.LockProvider)] IDistributedLock lockProvider,
        ICircuitBreakerMonitor? circuitBreakerMonitor = null,
        ICircuitBreakerStateManager? circuitBreakerStateManager = null,
        MethodMatcherCache? consumerResolver = null,
        IMessagingCapabilityModel? capabilityModel = null,
        InboxMetricPolicy? inboxMetricPolicy = null,
        MessagingOutboxes? outboxes = null,
        IConsumerHostOwnership? hostOwnership = null,
        ConsumerRateLimiters? rateLimiters = null,
        MessagingMetrics? metrics = null
    )
    {
        _options = options;
        _initialDispatchGrace = options.Value.RetryPolicy.InitialDispatchGrace;
        _logger = logger;
        _dispatcher = dispatcher;
        _baseInterval = retryOptions.Value.BaseInterval;
        _startupDelayOverride = retryOptions.Value.StartupDelayOverride;
        if (
            _startupDelayOverride < TimeSpan.Zero
            || _startupDelayOverride > RetryProcessorOptions.MaxStartupDelayOverride
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(retryOptions),
                _startupDelayOverride,
                $"StartupDelayOverride must be between TimeSpan.Zero and {RetryProcessorOptions.MaxStartupDelayOverride}."
            );
        }
        LockProvider = lockProvider;
        _circuitBreakerMonitor = circuitBreakerMonitor;
        _circuitBreakerStateManager = circuitBreakerStateManager;
        _consumerResolver = consumerResolver;
        _capabilityModel = capabilityModel;
        _metrics = metrics ?? MessagingMetrics.Default;
        _inboxMetricPolicy = inboxMetricPolicy ?? new InboxMetricPolicy(TenantTagName: null);
        _hostOwnership = hostOwnership;
        _rateLimiters = rateLimiters;

        _adaptivePolling = retryOptions.Value.AdaptivePolling;
        _maxInterval = retryOptions.Value.MaxPollingInterval;
        _circuitOpenRateThreshold = retryOptions.Value.CircuitOpenRateThreshold;

        // Each additional outbox relays through its own publish quadrants: its own lock, pickup-failure count, and
        // backoff, run as its own task, so an unreachable database backs off alone while the others keep relaying.
        var secondaries = outboxes?.Secondaries ?? [];
        var storageKey = MessagingKeys.StorageKey(outboxes?.Primary);
        _quadrantStates =
        [
            _CreateState(MessageType.Publish, MessageLane.Bus, storageKey),
            _CreateState(MessageType.Publish, MessageLane.Queue, storageKey),
            _CreateState(MessageType.Subscribe, MessageLane.Bus, storageKey),
            _CreateState(MessageType.Subscribe, MessageLane.Queue, storageKey),
            .. secondaries.SelectMany(
                (outbox, index) =>
                {
                    var outboxKey = MessagingKeys.StorageKey(outbox.Storage);

                    return new[]
                    {
                        _CreateOutboxState(outbox, index + 1, MessageLane.Bus, outboxKey),
                        _CreateOutboxState(outbox, index + 1, MessageLane.Queue, outboxKey),
                    };
                }
            ),
        ];
        _quadrants = _quadrantStates.ToDictionary(state => state.Key);
    }

    /// <inheritdoc />
    public TimeSpan CurrentPollingInterval => _quadrantStates.Max(state => state.CurrentInterval);

    /// <inheritdoc />
    public bool IsBackedOff => _quadrantStates.Any(state => state.CurrentInterval > _baseInterval);

    /// <summary>The keyed-DI lock provider that was injected. Internal accessor — production code uses this; tests verify injection via InternalsVisibleTo.</summary>
    internal IDistributedLock LockProvider { get; }

    /// <summary>Sets the current polling interval. Exposed for testing via InternalsVisibleTo.</summary>
    internal void SetCurrentIntervalForTest(TimeSpan value)
    {
        SetCurrentIntervalForTest(MessageType.Subscribe, MessageLane.Bus, value);
    }

    internal void SetCurrentIntervalForTest(MessageType direction, MessageLane lane, TimeSpan value)
    {
        var state = _GetState(direction, lane);
        Interlocked.Exchange(ref state._currentIntervalTicks, value.Ticks);
    }

    internal TimeSpan GetCurrentIntervalForTest(MessageType direction, MessageLane lane)
    {
        return _GetState(direction, lane).CurrentInterval;
    }

    internal int GetPickupFailureCountForTest(MessageType direction, MessageLane lane, int outbox = 0)
    {
        return Volatile.Read(ref _GetState(direction, lane, outbox)._consecutivePickupFailures);
    }

    internal string GetLockResourceForTest(MessageType direction, MessageLane lane, int outbox = 0)
    {
        return _GetState(direction, lane, outbox).LockResource;
    }

    internal async Task WaitForQuadrantIdleForTestAsync(MessageType direction, MessageLane lane, int outbox = 0)
    {
        var state = _GetState(direction, lane, outbox);

        // The cycle the caller just triggered may finish and clear ActiveTask before this runs; awaiting the last
        // started cycle first still surfaces its exception instead of returning as if it had succeeded.
        if (state.LastStartedTask is { } last)
        {
            await last.ConfigureAwait(false);
        }

        while (state.ActiveTask is { } task)
        {
            await task.ConfigureAwait(false);
        }
    }

    internal void MarkQuadrantDueForTest(MessageType direction, MessageLane lane, int outbox = 0)
    {
        _GetState(direction, lane, outbox).MarkDue();
    }

    internal TimeSpan GetQuadrantDelayForTest(MessageType direction, MessageLane lane, DateTimeOffset now)
    {
        return _GetState(direction, lane).GetDelay(now);
    }

    internal void SetQuadrantActiveTaskForTest(MessageType direction, MessageLane lane, Task task)
    {
        _GetState(direction, lane).ActiveTask = task;
    }

    internal void StartRun()
    {
        lock (_pickupGate)
        {
            _acceptingPickup = true;
        }
    }

    internal IReadOnlyList<Task> Quiesce()
    {
        lock (_pickupGate)
        {
            _acceptingPickup = false;
            return _quadrantStates
                .Select(static state => state.ActiveTask)
                .Where(static task => task is not null)
                .Cast<Task>()
                .ToArray();
        }
    }

    /// <summary>One-shot flag set after the startup jitter delay fires on the first poll.</summary>
    /// <remarks>
    /// Unless <see cref="RetryProcessorOptions.StartupDelayOverride"/> is set, the first
    /// <see cref="ProcessAsync"/> call waits a random fraction of <see cref="_baseInterval"/>
    /// before performing any work, so that replicas booting simultaneously do not synchronize their
    /// poll ticks and overwhelm the storage layer (poll-tick storm). Subsequent polls use the
    /// configured interval. Mutated only by <see cref="ProcessAsync"/>, which is invoked sequentially
    /// per processor instance — a plain bool is sufficient.
    /// </remarks>
    internal bool StartupJitterApplied { get; private set; }

    /// <inheritdoc />
    public ValueTask ResetBackpressureAsync(CancellationToken ct = default)
    {
        foreach (var state in _quadrantStates)
        {
            state.Reset(_baseInterval);
        }

        return ValueTask.CompletedTask;
    }

    public async Task ProcessAsync(ProcessingContext context)
    {
        Argument.IsNotNull(context);

        lock (_pickupGate)
        {
            if (!_acceptingPickup)
            {
                return;
            }
        }

        if (!StartupJitterApplied)
        {
            var jitter = _startupDelayOverride
                ?? TimeSpan.FromTicks((long)(_baseInterval.Ticks * _GetRandomUnitDouble()));
            await context.WaitAsync(jitter).ConfigureAwait(false);
            StartupJitterApplied = true;
        }

        var storage = context.Provider.GetRequiredService<IDataStorage>();
        var startedThisTurn = new HashSet<RetryQuadrantKey>();
        var now = context.GetUtcNow();
        _StartDueQuadrants(storage, context, now, startedThisTurn);

        var wait = _quadrantStates.Min(state => state.GetDelay(context.GetUtcNow()));
        await context.WaitAsync(wait).ConfigureAwait(false);

        // A caller can enter just before one or more quadrants become due. Start those lanes
        // after the wait, but never start a second cycle for a quadrant already run this turn.
        _StartDueQuadrants(storage, context, context.GetUtcNow(), startedThisTurn);
    }

    private void _StartDueQuadrants(
        IDataStorage storage,
        ProcessingContext context,
        DateTimeOffset now,
        ISet<RetryQuadrantKey> startedThisTurn
    )
    {
        lock (_pickupGate)
        {
            if (!_acceptingPickup)
            {
                return;
            }

            foreach (var state in _quadrantStates)
            {
                if (
                    startedThisTurn.Contains(state.Key)
                    || state.ActiveTask is { IsCompleted: false }
                    || !state.IsDue(now)
                )
                {
                    continue;
                }

                startedThisTurn.Add(state.Key);
                state.ScheduleNext(now);

                // An outbox not initialized since startup is only rechecked, not polled: its initialization retry
                // already reports the outage, and the schema it polls may not exist yet.
                if (state.Outbox is { IsInitialized: false })
                {
                    continue;
                }

                var task = Task
                    .Factory.StartNew(
                        () => _ProcessQuadrantAsync(state, storage, context),
                        CancellationToken.None,
                        TaskCreationOptions.DenyChildAttach,
                        TaskScheduler.Default
                    )
                    .Unwrap();
                state.ActiveTask = task;
                _ = _ObserveQuadrantAsync(state, task, context);
            }
        }
    }

    /// <summary>Logs the failure that ended a cycle, if one did, and frees the quadrant for its next cycle.</summary>
    private async Task _ObserveQuadrantAsync(RetryQuadrantState state, Task cycle, ProcessingContext context)
    {
        try
        {
            await cycle.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.IsStopping)
        {
            // Expected during shutdown. A store client's own timeout has the same type and is logged below.
        }
        catch (Exception ex)
        {
            if (state.Key.Direction == MessageType.Publish)
            {
                _logger.PublishedRetryProcessingUnhandled(ex);
            }
            else
            {
                _logger.ReceivedRetryProcessingUnhandled(ex);
            }
        }
        finally
        {
            state.ClearActiveTask(cycle);
        }
    }

    private async Task _ProcessQuadrantAsync(
        RetryQuadrantState state,
        IDataStorage connection,
        ProcessingContext context
    )
    {
        context.ThrowIfStopping();
        connection = state.Outbox?.Storage ?? connection;

        if (!_options.Value.UseStorageLock)
        {
            await _ExecuteWorkAsync(state, connection, context).ConfigureAwait(false);
            return;
        }

        await using var acquiredHandle = await _TryAcquireLockAsync(state, context).ConfigureAwait(false);
        if (acquiredHandle is null || _IsLeaseAlreadyLost(state, acquiredHandle))
        {
            return;
        }

        await using var lossRegistration = _RegisterLeaseLossLogger(state, acquiredHandle);
        await _ExecuteWorkAsync(state, connection, context).ConfigureAwait(false);
    }

    private bool _IsLeaseAlreadyLost(RetryQuadrantState state, IDistributedLease lease)
    {
        if (!lease.CanObserveLoss || !lease.LostToken.IsCancellationRequested)
        {
            return false;
        }

        _logger.RetryLockLeaseLost(state.DisplayName, lease.Resource, lease.LeaseId);
        return true;
    }

    private CancellationTokenRegistration _RegisterLeaseLossLogger(RetryQuadrantState state, IDistributedLease lease)
    {
        if (!lease.CanObserveLoss)
        {
            return default;
        }

        return lease.LostToken.Register(
            static state =>
            {
                var (logger, retryKind, resource, leaseId) = ((
                    ILogger<MessageNeedToRetryProcessor>,
                    string,
                    string,
                    string
                ))
                    state!;
                logger.RetryLockLeaseLost(retryKind, resource, leaseId);
            },
            (_logger, state.DisplayName, lease.Resource, lease.LeaseId)
        );
    }

    /// <summary>
    /// Attempts to acquire the published-retry or received-retry distributed lock, wrapping
    /// <c>IDistributedLock.TryAcquireAsync</c> in a lock-specific per-kind escalation-counter pattern
    /// so adaptive polling backs off on lock-store outages rather than tight-looping.
    /// </summary>
    private async Task<IDistributedLease?> _TryAcquireLockAsync(RetryQuadrantState state, ProcessingContext context)
    {
        try
        {
            var lease = await LockProvider
                .TryAcquireAsync(
                    state.LockResource,
                    new DistributedLockAcquireOptions
                    {
                        TimeUntilExpires = state.CurrentInterval,
                        AcquireTimeout = TimeSpan.Zero,
                        Monitoring = LockMonitoringMode.AutoExtend,
                        // Every acquirer of a retry lock tries once per tick and never waits, so a release
                        // wake-up (a broadcast every instance receives) could never wake anyone.
                        NotifyWaitersOnRelease = false,
                    },
                    context.CancellationToken
                )
                .ConfigureAwait(false);

            if (lease is not null)
            {
                Interlocked.Exchange(ref state._consecutiveLockAcquireFailures, 0);
            }

            return lease;
        }
        catch (OperationCanceledException) when (context.IsStopping)
        {
            throw;
        }
        catch (Exception ex)
        {
            _RecordLockAcquireFailure(state, ex);
            return null;
        }
    }

    private Task _ExecuteWorkAsync(RetryQuadrantState state, IDataStorage connection, ProcessingContext context)
    {
        return state.Key.Direction switch
        {
            MessageType.Publish => _ExecutePublishedWorkAsync(state, connection, context),
            MessageType.Subscribe => _ExecuteReceivedWorkAsync(state, connection, context),
            _ => throw new InvalidOperationException($"Unsupported retry direction '{state.Key.Direction}'."),
        };
    }

    private async Task _ExecutePublishedWorkAsync(
        RetryQuadrantState state,
        IDataStorage connection,
        ProcessingContext context
    )
    {
        var pickup = await _GetSafelyAsync(
                token => connection.GetPublishedMessagesOfNeedRetryAsync(state.Key.Lane, token),
                state,
                context.CancellationToken
            )
            .ConfigureAwait(false);

        if (!pickup.Succeeded)
        {
            return;
        }

        var messages = pickup.Messages.ToList();
        var enqueued = 0;
        Interlocked.Exchange(ref state._consecutivePickupFailures, 0);
        var nextUnhanded = 0;
        var claimRenewal = _StartClaimRenewal(messages, connection.RenewPublishLeasesAsync, context);
        try
        {
            while (nextUnhanded < messages.Count)
            {
                context.ThrowIfStopping();

                var message = messages[nextUnhanded];
                var persistedLane = message.Lane;
                if (persistedLane != state.Key.Lane)
                {
                    throw new InvalidOperationException(
                        $"Retry pickup for lane '{state.Key.Lane}' returned persisted lane '{persistedLane}'."
                    );
                }

                await claimRenewal.TakeAsync(message).ConfigureAwait(false);
                message.OutboxStorage = state.Outbox?.Storage;

                if (_dispatcher is IRetryDispatcher retryDispatcher)
                {
                    await retryDispatcher
                        .DispatchPublishedAsync(message, context.CancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    await _dispatcher.EnqueueToPublish(message, context.CancellationToken).ConfigureAwait(false);
                }

                nextUnhanded++;
                enqueued++;
            }
        }
        finally
        {
            // Settle every waiting row's lease identity before the release reads it.
            await claimRenewal.DisposeAsync().ConfigureAwait(false);
            await _ReleaseUnhandedAsync(connection, MessageType.Publish, messages, nextUnhanded).ConfigureAwait(false);
        }

        if (_adaptivePolling)
        {
            _AdjustPollingInterval(state, enqueued, skippedCircuitOpen: 0);
        }
    }

    private async Task _ExecuteReceivedWorkAsync(
        RetryQuadrantState state,
        IDataStorage connection,
        ProcessingContext context
    )
    {
        // Resolved per cycle: runtime subscriptions attach and detach while the host runs.
        var filter = _hostOwnership?.GetRetryFilter();
        var pickup = await _GetSafelyAsync(
                token => connection.GetReceivedMessagesOfNeedRetryAsync(state.Key.Lane, filter, token),
                state,
                context.CancellationToken
            )
            .ConfigureAwait(false);

        if (!pickup.Succeeded)
        {
            return;
        }

        var messages = pickup.Messages.ToList();
        var enqueued = 0;
        var skippedCircuitOpen = 0;
        var healthy = new List<MediumMessage>(messages.Count);
        var circuitWork = new List<CircuitRetryWork>();
        var deferred = new List<DeferredRetryWork>();

        // A consumer whose retries from an earlier pickup are still queued or running gets its new rows put back for a
        // poll, so its backlog falls due behind other consumers' rows instead of filling every claim. Asked once per
        // consumer, before this pickup hands anything over, so all of one claim's rows of a consumer queue together.
        var busyConsumers = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool orphanPickupSucceeded;

        try
        {
            var orphans = await _GetSafelyAsync(
                    token =>
                        connection.GetReceivedInboxOrphansOfNeedRetryAsync(
                            state.Key.Lane,
                            filter is { LimitsInboxRows: true } ? filter.ConsumerIdentities : null,
                            token
                        ),
                    state,
                    context.CancellationToken
                )
                .ConfigureAwait(false);
            orphanPickupSucceeded = orphans.Succeeded;
            if (orphanPickupSucceeded)
            {
                // Both queries must recover before clearing a received-cycle failure streak.
                Interlocked.Exchange(ref state._consecutivePickupFailures, 0);
                messages.AddRange(orphans.Messages);
            }

            foreach (var message in messages)
            {
                context.ThrowIfStopping();
                var persistedLane = message.Lane;
                if (persistedLane != state.Key.Lane)
                {
                    throw new InvalidOperationException(
                        $"Retry pickup for lane '{state.Key.Lane}' returned persisted lane '{persistedLane}'."
                    );
                }

                ConsumerExecutorDescriptor? descriptor = null;
                if (message.InboxKey is { } inboxKey)
                {
                    if (
                        _consumerResolver is null
                        || !_consumerResolver.TryGetInboxExecutor(
                            inboxKey.ConsumerIdentity,
                            inboxKey.ContractIdentity,
                            inboxKey.ContractVersion,
                            inboxKey.Lane,
                            out descriptor
                        )
                    )
                    {
                        var orphaned = await connection
                            .DeferReceivedInboxOrphanAsync(message, CancellationToken.None)
                            .ConfigureAwait(false);
                        if (orphaned)
                        {
                            _RecordInboxRecovery(message, InboxMetricOutcome.Orphaned);
                        }

                        continue;
                    }

                    // Only an orphaned row has a flag to clear. A routable row skips the confirm: the attempt
                    // reservation its dispatch makes checks the same lease and inbox attempt fence, so a stale claim
                    // still never runs, and a recovery batch does not pay one locked write per row before dispatch.
                    if (message.IsInboxOrphaned)
                    {
                        var routable = await connection
                            .ConfirmReceivedInboxRoutableAsync(message, CancellationToken.None)
                            .ConfigureAwait(false);
                        if (!routable)
                        {
                            continue;
                        }

                        _RecordInboxRecovery(message, InboxMetricOutcome.Routable);
                    }

                    message.Origin.Headers[Headers.ConsumerIdentity] = descriptor.ResolvedConsumerIdentity;
                }

                var consumerIdentity = message.Origin.GetConsumerIdentity();

                // This host cannot run the row's subscription, so its dispatch only ends the row, or puts it back when it
                // may still wait. A busy consumer or an open circuit of another message under the same identity says
                // nothing about it, and must not defer it: that moves the due time the limit counts from, and a circuit's
                // probe would be spent on a message no handler runs.
                if (
                    message.InboxKey is null
                    && filter is not null
                    && (
                        !filter.ConsumerIdentities.Contains(consumerIdentity, StringComparer.Ordinal)
                        || _consumerResolver?.TryGetStoredMessageExecutor(message, out _) == false
                    )
                )
                {
                    healthy.Add(message);
                    continue;
                }

                // The row's own delivery is still alive on this host, waiting for its permit without a lease. That
                // delivery keeps putting the row's pickup off, so a claim lands here only when it could not, such as
                // after a failed hold. The delivery runs the row; a dispatch from here would take the lease it needs.
                // Any other rate-limited row takes its permit when it starts, not here.
                if (
                    _GetRateLimitedConsumer(message, descriptor, consumerIdentity, context) is not null
                    && _rateLimiters!.IsWaiting(message.StorageId)
                )
                {
                    deferred.Add(
                        new DeferredRetryWork(message, consumerIdentity, _initialDispatchGrace, ConsumerBusy: false)
                    );
                    continue;
                }

                var decision = consumerIdentity is null
                    ? CircuitRetryDecision.Closed
                    : _GetCircuitRetryDecision(state.Key.Lane, consumerIdentity);

                if (decision.Kind is CircuitRetryDecisionKind.Closed)
                {
                    if (_IsConsumerBusy(state.Key.Lane, consumerIdentity, busyConsumers))
                    {
                        deferred.Add(
                            new DeferredRetryWork(message, consumerIdentity, state.CurrentInterval, ConsumerBusy: true)
                        );
                        continue;
                    }

                    healthy.Add(message);
                    continue;
                }

                skippedCircuitOpen++;
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.RetrySkippedBecauseCircuitOpen(message.StorageId, LogSanitizer.Sanitize(consumerIdentity));
                }

                circuitWork.Add(new CircuitRetryWork(message, consumerIdentity!, decision));
            }
        }
        catch
        {
            try
            {
                var circuitIds = circuitWork.Select(static work => work.Message.StorageId).ToHashSet();
                await _ReleaseUnhandedAsync(
                        connection,
                        MessageType.Subscribe,
                        [.. messages.Where(message => !circuitIds.Contains(message.StorageId))],
                        0
                    )
                    .ConfigureAwait(false);
            }
            finally
            {
                foreach (
                    var work in circuitWork.Where(static work =>
                        work.Decision.Kind is CircuitRetryDecisionKind.ProbeAcquired
                    )
                )
                {
                    new HalfOpenProbeHandle(
                        _circuitBreakerStateManager,
                        CircuitBreakerKeys.For(state.Key.Lane, work.ConsumerIdentity),
                        work
                    ).ReleaseUnlessTransferred();
                }
            }

            throw;
        }

        // Before the hand-off below, so a waiting delivery's row is leased no longer than it must be. A permit that
        // arrives while this claim still holds the row is spent: the delivery's lease take is refused, and the row runs
        // from a later pickup.
        foreach (var work in deferred)
        {
            await _DeferClaimAsync(connection, work).ConfigureAwait(false);
        }

        // Circuit claims are deliberately absent from this generic release range. Once classified,
        // only their dedicated exact deferral/probe-generation path may clear the lease.
        var pendingProbes = circuitWork
            .Where(static work => work.Decision.Kind is CircuitRetryDecisionKind.ProbeAcquired)
            .Select(work => new HalfOpenProbeHandle(
                _circuitBreakerStateManager,
                CircuitBreakerKeys.For(state.Key.Lane, work.ConsumerIdentity),
                work
            ))
            .ToList();
        var nextUnhanded = 0;

        // A hand-off can still wait, behind a full sequencer or the parallel channel, so the claims waiting for theirs,
        // circuit claims included, are renewed until their turn.
        var claimRenewal = _StartClaimRenewal(
            [.. healthy, .. circuitWork.Select(static work => work.Message)],
            (batch, duration, token) => _RenewReceiveLeasesAsFlagsAsync(connection, batch, duration, token),
            context
        );
        try
        {
            try
            {
                while (nextUnhanded < healthy.Count)
                {
                    context.ThrowIfStopping();

                    var message = healthy[nextUnhanded];
                    await claimRenewal.TakeAsync(message).ConfigureAwait(false);

                    var transferred = await _DispatchReceivedAsync(message, context.CancellationToken)
                        .ConfigureAwait(false);

                    nextUnhanded++;
                    if (transferred)
                    {
                        enqueued++;
                    }
                }
            }
            finally
            {
                // Settle every waiting row's lease identity before the release and the circuit dispositions read it.
                await claimRenewal.DisposeAsync().ConfigureAwait(false);
                await _ReleaseUnhandedAsync(connection, MessageType.Subscribe, healthy, nextUnhanded)
                    .ConfigureAwait(false);
            }

            // Start the one acquired probe before disposing the remaining circuit claims.
            foreach (var probe in pendingProbes)
            {
                if (await _DispatchProbeAsync(probe, context.CancellationToken).ConfigureAwait(false))
                {
                    enqueued++;
                }
            }

            // Deferrals first; retained and pending-probe claims are no-ops that recover through
            // ordinary store-authoritative lease expiry.
            // Cycle-scoped: one rejected-deferral warning per pickup, not per row and not per process.
            var deferralRejectionLogged = false;
            foreach (var work in _OrderDispositions(circuitWork))
            {
                deferralRejectionLogged = await _DisposeCircuitClaimAsync(
                        connection,
                        context,
                        work,
                        deferralRejectionLogged
                    )
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (var probe in pendingProbes)
            {
                probe.ReleaseUnlessTransferred();
            }
        }

        if (_adaptivePolling && orphanPickupSucceeded)
        {
            _AdjustPollingInterval(state, enqueued, skippedCircuitOpen);
        }
    }

    /// <summary>
    /// The row's consumer when this host limits its rate and the row will ask for a permit, otherwise
    /// <see langword="null"/>. A row past its request or delivery deadline ends without running the handler, so it
    /// takes no permit here either.
    /// </summary>
    private ConsumerExecutorDescriptor? _GetRateLimitedConsumer(
        MediumMessage message,
        ConsumerExecutorDescriptor? descriptor,
        string? consumerIdentity,
        ProcessingContext context
    )
    {
        if (_rateLimiters is null)
        {
            return null;
        }

        if (descriptor is null && consumerIdentity is not null)
        {
            _ = _consumerResolver?.TryGetConsumerIdentityExecutor(
                message.Origin.Name,
                consumerIdentity,
                message.Lane,
                out descriptor
            );
        }

        if (descriptor?.RateLimit is null)
        {
            return null;
        }

        var now = context.GetUtcNow();
        return
            RequestEnvelope.IsExpired(message.Lane, message.Origin.Headers, now)
            || DeliverByEnvelope.IsExpired(message.Origin.Headers, now)
            ? null
            : descriptor;
    }

    /// <summary>
    /// Whether <paramref name="consumerIdentity"/>'s retries from an earlier pickup are still queued or running on this
    /// host. A dispatcher that does not queue retries reports none.
    /// </summary>
    // One pickup serves one lane, so its answers are kept by identity alone.
    private bool _IsConsumerBusy(MessageLane lane, string? consumerIdentity, Dictionary<string, bool> busyConsumers)
    {
        if (_dispatcher is not IRetryDispatcher retryDispatcher)
        {
            return false;
        }

        var key = consumerIdentity ?? string.Empty;
        if (!busyConsumers.TryGetValue(key, out var busy))
        {
            busy = retryDispatcher.HasPendingRetries(lane, consumerIdentity);
            busyConsumers.Add(key, busy);
        }

        return busy;
    }

    /// <summary>
    /// Puts a claimed row back with a later due time, so the cycle goes on without it: a busy consumer's row, or one
    /// whose own delivery waits for a rate-limit permit. The deferral spends no retry. A failure leaves the claim to its
    /// lease expiry.
    /// </summary>
    private async ValueTask _DeferClaimAsync(IDataStorage storage, DeferredRetryWork work)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            if (work.ConsumerBusy)
            {
                _logger.RetryDeferredForBusyConsumer(
                    work.Message.StorageId,
                    LogSanitizer.Sanitize(work.ConsumerIdentity)
                );
            }
            else
            {
                _logger.RetryDeferredForRateLimit(work.Message.StorageId, LogSanitizer.Sanitize(work.ConsumerIdentity));
            }
        }

        try
        {
            if (storage is ICircuitRetryDeferralStorage && work.Message.Lease.State is RowLeaseState.Active)
            {
                _ = await _DeferCircuitClaimAsync(storage, work.Message, work.Delay).ConfigureAwait(false);
                return;
            }

            // No deferral to write: the claim is released as it is, and the next pickup looks at the row again.
            await _ReleaseClaimedAsync(storage, MessageType.Subscribe, work.Message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.ClaimedRetryDeferralFailed(
                ex,
                work.Message.StorageId,
                LogSanitizer.Sanitize(work.ConsumerIdentity)
            );
        }
    }

    private readonly record struct DeferredRetryWork(
        MediumMessage Message,
        string? ConsumerIdentity,
        TimeSpan Delay,
        bool ConsumerBusy
    );

    private void _RecordInboxRecovery(MediumMessage message, InboxMetricOutcome outcome)
    {
        if (message.InboxKey is not { } key || _capabilityModel is null)
        {
            return;
        }

        var storageCapability = _capabilityModel.StorageProvider;
        if (storageCapability?.InboxGuarantee is not { } guarantee)
        {
            return;
        }

        _metrics.RecordInbox(
            InboxMetricKind.Recovery,
            key.ConsumerIdentity,
            key.Lane,
            outcome,
            guarantee,
            storageCapability.Provider,
            message.Origin.Headers.TryGetValue(Headers.TenantId, out var tenantId) ? tenantId : null,
            _inboxMetricPolicy.TenantTagName
        );
    }

    private ClaimedBatchLeaseRenewal _StartClaimRenewal(
        IEnumerable<MediumMessage> messages,
        Func<IReadOnlyList<MediumMessage>, TimeSpan, CancellationToken, ValueTask<IReadOnlyList<bool>>> renewMany,
        ProcessingContext context
    )
    {
        return ClaimedBatchLeaseRenewal.Start(
            messages.Where(static message => message.Lease.State is RowLeaseState.Active),
            renewMany,
            _options.Value.RetryPolicy,
            context.TimeProvider,
            BackoffClock.Resolve(context.Provider),
            _logger
        );
    }

    private static async ValueTask<IReadOnlyList<bool>> _RenewReceiveLeasesAsFlagsAsync(
        IDataStorage storage,
        IReadOnlyList<MediumMessage> messages,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    )
    {
        var results = await storage
            .RenewReceiveLeasesAsync(messages, leaseDuration, cancellationToken)
            .ConfigureAwait(false);
        var flags = new bool[results.Count];
        for (var i = 0; i < results.Count; i++)
        {
            flags[i] = results[i].IsApplied;
        }

        return flags;
    }

    private static ValueTask _ReleaseUnhandedAsync(
        IDataStorage storage,
        MessageType direction,
        List<MediumMessage> messages,
        int startIndex
    )
    {
        return RetryDispatchAttempt.ReleaseClaimedBatchAsync(storage, direction, messages.Skip(startIndex));
    }

    private static ValueTask _ReleaseClaimedAsync(IDataStorage storage, MessageType direction, MediumMessage message)
    {
        var attempt = RetryDispatchAttempt.TryCreate(storage, direction, message);
        return attempt?.AbandonClaimedAsync() ?? ValueTask.CompletedTask;
    }

    private async Task<RetryPickupResult<T>> _GetSafelyAsync<T>(
        Func<CancellationToken, ValueTask<IEnumerable<T>>> getMessagesAsync,
        RetryQuadrantState state,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var result = await getMessagesAsync(cancellationToken).ConfigureAwait(false);
            return new RetryPickupResult<T>(result, Succeeded: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Back off polling so a sustained storage outage isn't masked by artificially "clean"
            // cycles (empty list ≠ healthy). Escalate the log to Error after a small streak so
            // monitoring picks up persistent failures.
            var failureCount = Interlocked.Increment(ref state._consecutivePickupFailures);
            Interlocked.Exchange(ref state._consecutiveCleanCycles, 0);
            Interlocked.Exchange(ref state._consecutiveHealthyCycles, 0);
            _CompareExchangeDouble(state);

            if (failureCount >= _StoragePickupErrorEscalationThreshold)
            {
                _logger.RetryStoragePickupFailureEscalated(ex, failureCount);
            }
            else
            {
                _logger.GetMessagesFromStorageFailed(ex);
            }

            return new RetryPickupResult<T>([], Succeeded: false);
        }
    }

    private readonly record struct RetryPickupResult<T>(IEnumerable<T> Messages, bool Succeeded);

    /// <summary>
    /// Records a lock-acquire failure on a lock-specific per-kind counter so adaptive polling backs off
    /// rather than tight-looping a sick lock store. Escalates the log to Error after the same
    /// _StoragePickupErrorEscalationThreshold streak so monitoring sees persistent lock-store outages.
    /// </summary>
    private void _RecordLockAcquireFailure(RetryQuadrantState state, Exception ex)
    {
        var failureCount = Interlocked.Increment(ref state._consecutiveLockAcquireFailures);
        Interlocked.Exchange(ref state._consecutiveCleanCycles, 0);
        Interlocked.Exchange(ref state._consecutiveHealthyCycles, 0);
        _CompareExchangeDouble(state);

        switch (state.Key.Direction)
        {
            case MessageType.Publish:
                if (failureCount >= _StoragePickupErrorEscalationThreshold)
                {
                    _logger.PublishedRetryLockAcquireFailureEscalated(ex, failureCount);
                }
                else
                {
                    _logger.PublishedRetryLockAcquireFailed(ex);
                }

                break;
            case MessageType.Subscribe:
                if (failureCount >= _StoragePickupErrorEscalationThreshold)
                {
                    _logger.ReceivedRetryLockAcquireFailureEscalated(ex, failureCount);
                }
                else
                {
                    _logger.ReceivedRetryLockAcquireFailed(ex);
                }

                break;
            default:
                throw new InvalidOperationException($"Unsupported retry direction '{state.Key.Direction}'.");
        }
    }

    /// <summary>
    /// <para>
    /// Two-counter adaptive polling:
    /// - _consecutiveHealthyCycles: cycles with zero circuit-open messages → halves interval at >=2.
    /// - _consecutiveCleanCycles: cycles with zero total retry messages → resets to base at >=3.
    /// Clean cycles (total==0) increment both counters; the >=3 reset check runs before the >=2
    /// halving check, so a sustained quiet period snaps back to base rather than halving stepwise.
    /// </para>
    /// <para>
    /// All mutations of _currentIntervalTicks use CAS (CompareExchange) loops to avoid
    /// non-atomic read-modify-write races with concurrent ResetBackpressureAsync calls.
    /// </para>
    /// </summary>
    internal void AdjustPollingInterval(int enqueued, int skippedCircuitOpen)
    {
        AdjustPollingInterval(MessageType.Subscribe, MessageLane.Bus, enqueued, skippedCircuitOpen);
    }

    internal void AdjustPollingInterval(MessageType direction, MessageLane lane, int enqueued, int skippedCircuitOpen)
    {
        _AdjustPollingInterval(_GetState(direction, lane), enqueued, skippedCircuitOpen);
    }

    private void _AdjustPollingInterval(RetryQuadrantState state, int enqueued, int skippedCircuitOpen)
    {
        var total = enqueued + skippedCircuitOpen;

        // No messages at all — clean cycle.
        // Zero messages means both "healthy" (no circuit-open skips) and "clean" (no retries
        // pending), so both counters are incremented. The _consecutiveCleanCycles >= 3 check
        // resets to base interval before _consecutiveHealthyCycles >= 2 would halve, giving
        // a full reset priority over gradual step-down when the system is completely idle.
        if (total == 0)
        {
            Interlocked.Increment(ref state._consecutiveCleanCycles);
            Interlocked.Increment(ref state._consecutiveHealthyCycles);

            if (state._consecutiveCleanCycles >= 3)
            {
                Interlocked.Exchange(ref state._currentIntervalTicks, _baseInterval.Ticks);
                Interlocked.Exchange(ref state._consecutiveCleanCycles, 0);
                Interlocked.Exchange(ref state._consecutiveHealthyCycles, 0);
            }
            else if (state._consecutiveHealthyCycles >= 2)
            {
                _CompareExchangeHalve(state);
            }

            return;
        }

        var circuitOpenSkipRate = (double)skippedCircuitOpen / total;

        if (circuitOpenSkipRate > _circuitOpenRateThreshold)
        {
            // High circuit-open rate — back off
            Interlocked.Exchange(ref state._consecutiveHealthyCycles, 0);
            Interlocked.Exchange(ref state._consecutiveCleanCycles, 0);

            _CompareExchangeDouble(state);
        }
        else if (circuitOpenSkipRate <= _circuitOpenRateThreshold / 2.0)
        {
            // Healthy cycle — well below backoff threshold
            Interlocked.Increment(ref state._consecutiveHealthyCycles);
            Interlocked.Exchange(ref state._consecutiveCleanCycles, 0);

            if (state._consecutiveHealthyCycles >= 2)
            {
                _CompareExchangeHalve(state);
                Interlocked.Exchange(ref state._consecutiveHealthyCycles, 0);
            }
        }
        else
        {
            // Between backoff threshold and recovery threshold — hold steady
            Interlocked.Exchange(ref state._consecutiveHealthyCycles, 0);
            Interlocked.Exchange(ref state._consecutiveCleanCycles, 0);
        }
    }

    /// <summary>
    /// CAS loop: doubles _currentIntervalTicks, capped at _maxInterval.
    /// If a concurrent ResetBackpressureAsync modifies the value between read and write,
    /// the loop retries with the fresh value. Logs after successful CAS.
    /// </summary>
    private void _CompareExchangeDouble(RetryQuadrantState state)
    {
        long snapshot;
        long desired;
        do
        {
            snapshot = Interlocked.Read(ref state._currentIntervalTicks);
            desired = snapshot <= _maxInterval.Ticks / 2 ? snapshot * 2 : _maxInterval.Ticks;
        } while (Interlocked.CompareExchange(ref state._currentIntervalTicks, desired, snapshot) != snapshot);

        var increasedInterval = TimeSpan.FromTicks(desired);
        _logger.AdaptivePollingIntervalIncreased(increasedInterval);
    }

    /// <summary>
    /// CAS loop: halves _currentIntervalTicks, floored at _baseInterval.
    /// No-op if already at base interval. Logs after successful CAS.
    /// </summary>
    private void _CompareExchangeHalve(RetryQuadrantState state)
    {
        long snapshot;
        long desired;
        do
        {
            snapshot = Interlocked.Read(ref state._currentIntervalTicks);
            if (snapshot <= _baseInterval.Ticks)
            {
                return; // already at base — nothing to halve
            }

            desired = Math.Max(snapshot / 2, _baseInterval.Ticks);
        } while (Interlocked.CompareExchange(ref state._currentIntervalTicks, desired, snapshot) != snapshot);

        var decreasedInterval = TimeSpan.FromTicks(desired);
        _logger.AdaptivePollingIntervalDecreased(decreasedInterval);
    }

    private RetryQuadrantState _CreateState(MessageType direction, MessageLane lane, string storageKey)
    {
        var resource = direction switch
        {
            MessageType.Publish => MessagingKeys.PublishRetryResource(lane, storageKey),
            MessageType.Subscribe => MessagingKeys.ReceiveRetryResource(lane, storageKey),
            _ => throw new InvalidOperationException($"Unsupported retry direction '{direction}'."),
        };

        return new RetryQuadrantState(new RetryQuadrantKey(direction, lane), resource, _baseInterval);
    }

    private RetryQuadrantState _CreateOutboxState(
        MessagingOutbox outbox,
        int ordinal,
        MessageLane lane,
        string storageKey
    )
    {
        var resource = MessagingKeys.OutboxPublishRetryResource(lane, storageKey);

        return new RetryQuadrantState(
            new RetryQuadrantKey(MessageType.Publish, lane, ordinal),
            resource,
            _baseInterval,
            outbox
        );
    }

    private RetryQuadrantState _GetState(MessageType direction, MessageLane lane, int outbox = 0)
    {
        var key = new RetryQuadrantKey(direction, lane, outbox);
        return _quadrants.TryGetValue(key, out var state)
            ? state
            : throw new InvalidOperationException(
                string.Create(CultureInfo.InvariantCulture, $"Unsupported retry quadrant '{direction}/{(short)lane}'.")
            );
    }

    // Outbox 0 is the primary storage; additional outboxes are numbered from 1 in registration order.
    private sealed record RetryQuadrantKey(MessageType Direction, MessageLane Lane, int Outbox = 0);

#pragma warning disable IDE1006 // Atomic state fields follow the processor's private-field convention.
    private sealed class RetryQuadrantState(
        RetryQuadrantKey key,
        string lockResource,
        TimeSpan baseInterval,
        MessagingOutbox? outbox = null
    )
    {
        private long _nextPollUtcTicks;
        private Task? _activeTask;
        private Task? _lastStartedTask;

        internal long _currentIntervalTicks = baseInterval.Ticks;
        internal int _consecutiveHealthyCycles;
        internal int _consecutiveCleanCycles;
        internal int _consecutivePickupFailures;
        internal int _consecutiveLockAcquireFailures;

        public RetryQuadrantKey Key { get; } = key;
        public string LockResource { get; } = lockResource;

        /// <summary>The additional outbox this quadrant relays, or <see langword="null" /> for the primary storage.</summary>
        public MessagingOutbox? Outbox { get; } = outbox;

        public string DisplayName =>
            Outbox is null ? $"{Key.Direction}-{Key.Lane}" : $"{Key.Direction}-{Key.Lane} ({Outbox.Name})";

        public TimeSpan CurrentInterval => TimeSpan.FromTicks(Interlocked.Read(ref _currentIntervalTicks));

        public Task? ActiveTask
        {
            get => Volatile.Read(ref _activeTask);
            set
            {
                Volatile.Write(ref _activeTask, value);
                if (value is not null)
                {
                    Volatile.Write(ref _lastStartedTask, value);
                }
            }
        }

        /// <summary>
        /// The most recently started cycle, kept after it completes. <see cref="ActiveTask" /> is cleared the moment a
        /// cycle ends, so a waiter that reads it late would miss that cycle's outcome.
        /// </summary>
        public Task? LastStartedTask => Volatile.Read(ref _lastStartedTask);

        public void ClearActiveTask(Task completed)
        {
            _ = Interlocked.CompareExchange(ref _activeTask, value: null, completed);
        }

        public bool IsDue(DateTimeOffset now)
        {
            var next = Interlocked.Read(ref _nextPollUtcTicks);
            return next == 0 || now.UtcDateTime.Ticks >= next;
        }

        public void ScheduleNext(DateTimeOffset now)
        {
            var next = now.Add(CurrentInterval).UtcDateTime.Ticks;
            Interlocked.Exchange(ref _nextPollUtcTicks, next);
        }

        public TimeSpan GetDelay(DateTimeOffset now)
        {
            var remaining = Interlocked.Read(ref _nextPollUtcTicks) - now.UtcDateTime.Ticks;
            if (remaining > 0)
            {
                return TimeSpan.FromTicks(remaining);
            }

            // An in-flight pickup can outlive its scheduled cadence. Returning zero here would make
            // InfiniteRetryProcessor re-enter this processor continuously until the task completes.
            return ActiveTask is { IsCompleted: false } ? CurrentInterval : TimeSpan.Zero;
        }

        public void MarkDue()
        {
            Interlocked.Exchange(ref _nextPollUtcTicks, 0);
        }

        public void Reset(TimeSpan basePollingInterval)
        {
            Interlocked.Exchange(ref _currentIntervalTicks, basePollingInterval.Ticks);
            Interlocked.Exchange(ref _consecutiveHealthyCycles, 0);
            Interlocked.Exchange(ref _consecutiveCleanCycles, 0);
            Interlocked.Exchange(ref _consecutivePickupFailures, 0);
            Interlocked.Exchange(ref _consecutiveLockAcquireFailures, 0);
            Interlocked.Exchange(ref _nextPollUtcTicks, 0);
        }
    }
#pragma warning restore IDE1006

    private static double _GetRandomUnitDouble()
    {
        return RandomNumberGenerator.GetInt32(int.MaxValue) / (double)int.MaxValue;
    }
}

internal static partial class RetryProcessorLog
{
    [LoggerMessage(
        EventId = 3107,
        Level = LogLevel.Error,
        Message = "Unhandled exception in published-message retry processing"
    )]
    internal static partial void PublishedRetryProcessingUnhandled(this ILogger logger, Exception? ex);

    [LoggerMessage(
        EventId = 3108,
        Level = LogLevel.Error,
        Message = "Unhandled exception in received-message retry processing"
    )]
    internal static partial void ReceivedRetryProcessingUnhandled(this ILogger logger, Exception? ex);

    [LoggerMessage(
        EventId = 3109,
        Level = LogLevel.Debug,
        Message = "Skipping retry for message {StorageId} — circuit open for consumer {Consumer}"
    )]
    internal static partial void RetrySkippedBecauseCircuitOpen(this ILogger logger, Guid storageId, string? consumer);

    [LoggerMessage(
        EventId = 3119,
        Level = LogLevel.Warning,
        Message = "Circuit retry disposition failed for message {StorageId} for consumer {Consumer}; retaining the claimed lease"
    )]
    internal static partial void CircuitRetryDispositionFailed(
        this ILogger logger,
        Exception exception,
        Guid storageId,
        string? consumer
    );

    [LoggerMessage(
        EventId = 3120,
        Level = LogLevel.Warning,
        Message = "Storage provider {Provider} does not support atomic circuit retry deferral; retaining circuit-open leases until expiry"
    )]
    internal static partial void CircuitRetryDeferralUnsupported(this ILogger logger, string provider);

    [LoggerMessage(
        EventId = 3121,
        Level = LogLevel.Warning,
        Message = "Circuit retry deferral was rejected by the store fence for message {StorageId} for consumer {Consumer} (stale generation, lapsed lease, or terminal row); the claim is retained until its lease expires"
    )]
    internal static partial void CircuitRetryDeferralRejected(this ILogger logger, Guid storageId, string? consumer);

    [LoggerMessage(
        EventId = 3122,
        Level = LogLevel.Warning,
        Message = "No ICircuitBreakerStateManager is registered; circuit-open retry claims (first: message {StorageId} for consumer {Consumer}) are retained until lease expiry instead of being deferred or probed"
    )]
    internal static partial void CircuitRetryRetainedWithoutStateManager(
        this ILogger logger,
        Guid storageId,
        string? consumer
    );

    [LoggerMessage(
        EventId = 3123,
        Level = LogLevel.Debug,
        Message = "Deferring retry for message {StorageId}: consumer {Consumer} has no rate-limit permit"
    )]
    internal static partial void RetryDeferredForRateLimit(this ILogger logger, Guid storageId, string? consumer);

    [LoggerMessage(
        EventId = 3133,
        Level = LogLevel.Debug,
        Message = "Deferring retry for message {StorageId}: consumer {Consumer} still has retries queued or running from an earlier pickup"
    )]
    internal static partial void RetryDeferredForBusyConsumer(this ILogger logger, Guid storageId, string? consumer);

    [LoggerMessage(
        EventId = 3124,
        Level = LogLevel.Warning,
        Message = "Deferring the retry of message {StorageId} for consumer {Consumer} failed; the claim is retained until its lease expires"
    )]
    internal static partial void ClaimedRetryDeferralFailed(
        this ILogger logger,
        Exception exception,
        Guid storageId,
        string? consumer
    );

    [LoggerMessage(EventId = 3110, Level = LogLevel.Warning, Message = "Get messages from storage failed. Retrying...")]
    internal static partial void GetMessagesFromStorageFailed(this ILogger logger, Exception ex);

    [LoggerMessage(
        EventId = 3111,
        Level = LogLevel.Debug,
        Message = "Adaptive polling: circuit-open rate exceeds threshold, interval increased to {Interval}"
    )]
    internal static partial void AdaptivePollingIntervalIncreased(this ILogger logger, TimeSpan interval);

    [LoggerMessage(
        EventId = 3112,
        Level = LogLevel.Debug,
        Message = "Adaptive polling: healthy for 2 cycles, interval decreased to {Interval}"
    )]
    internal static partial void AdaptivePollingIntervalDecreased(this ILogger logger, TimeSpan interval);
}
