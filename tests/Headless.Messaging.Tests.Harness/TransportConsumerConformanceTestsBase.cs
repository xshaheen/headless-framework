// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using Headless.Messaging;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tests.Capabilities;
using Tests.Guarantees;
using Tests.Helpers;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests;

/// <summary>A broker-delivered message and the provider's opaque settlement value.</summary>
[PublicAPI]
public sealed record TransportConformanceDelivery(TransportMessage Message, object? SettlementValue);

/// <summary>What a conformance scenario asks a provider leaf to configure on one session beyond its defaults.</summary>
[PublicAPI]
public sealed record TransportConformanceSessionOptions
{
    /// <summary>The most deliveries the consumer may hand to the session at once.</summary>
    public byte Concurrency { get; init; } = 1;

    /// <summary>
    /// Stands in for an application's custom headers builder. The leaf installs the provider's builder, which calls this
    /// with the message id the native message carries, so a throw from it is a builder failure.
    /// </summary>
    public Action<string?>? HeaderBuilder { get; init; }

    /// <summary>
    /// How many times the broker may hand one message over before it gives up on it, or <see langword="null"/> for the
    /// provider default.
    /// </summary>
    public int? DeliveryLimit { get; init; }

    /// <summary>Whether a message the broker gives up on is kept in a dead-letter destination the leaf can read.</summary>
    public bool DeadLettering { get; init; }

    /// <summary>How long the broker keeps an unconsumed message before expiring it, or <see langword="null"/> for never.</summary>
    public TimeSpan? TimeToLive { get; init; }

    /// <summary>Whether the destination orders the messages of one routing affinity key.</summary>
    public bool RoutingAffinity { get; init; }
}

/// <summary>Owns one isolated producer/consumer pair used by broker-backed conformance tests.</summary>
/// <remarks>
/// Every receive timeout, no-redelivery window, and publish retry pause runs on <see cref="TimeProvider"/>: the system
/// clock for a real broker, or a simulator's clock, which moves only while the test waits, so the same test body runs
/// against both. A leaf whose client logs through <see cref="ILogger"/> passes the list its
/// <see cref="CapturingLoggerProvider"/> fills as <c>clientLog</c>, so a timeout reports what the client was waiting on.
/// </remarks>
[PublicAPI]
public sealed class TransportConsumerConformanceSession(
    string destination,
    ITransport producer,
    IConsumerClient consumer,
    TimeSpan noRedeliveryWindow,
    Func<ValueTask>? disposeProviderResources = null,
    TimeSpan? listeningTimeout = null,
    Func<CancellationToken, ValueTask<TransportConsumerConformanceSession>>? createReplacementSession = null,
    TimeProvider? timeProvider = null,
    List<(LogLevel Level, EventId EventId, string Message)>? clientLog = null
) : IAsyncDisposable
{
    private static readonly TimeSpan _PublishRetryPause = TimeSpan.FromMilliseconds(500);

    private readonly ConcurrentQueue<LogMessageEventArgs> _logs = new();
    private readonly DeliveryInbox _inbox = new(timeProvider ?? TimeProvider.System);

    private readonly TimeSpan _listeningTimeout = listeningTimeout ?? TimeSpan.FromSeconds(2);
    private CancellationTokenSource? _listeningCts;
    private Task? _listeningTask;
    private int _stopped;
    private int _disposed;
    private int _listeningEndObserved;

    public string Destination { get; } = destination;

    public TimeSpan NoRedeliveryWindow { get; } = noRedeliveryWindow;

    /// <summary>Gets the clock the session's timeouts and windows run on; the system clock unless the session was given one.</summary>
    public TimeProvider TimeProvider { get; } = timeProvider ?? TimeProvider.System;

    public IConsumerClient Consumer { get; } = consumer;

    /// <summary>Gets whether the consumer's <see cref="IConsumerClient.ListeningAsync"/> has started and not yet returned.</summary>
    public bool IsListening => _listeningTask is { IsCompleted: false };

    public async Task StartAsync(
        Func<TransportConformanceDelivery, Task>? onDelivery = null,
        Action<LogMessageEventArgs>? onLog = null,
        CancellationToken cancellationToken = default
    )
    {
        if (_listeningTask is not null)
        {
            throw new InvalidOperationException("The conformance session has already started.");
        }

        var inbox = _inbox;
        Consumer.AttachCallbacks(
            onMessage: async (message, settlementValue) =>
            {
                var delivery = new TransportConformanceDelivery(message, settlementValue);
                inbox.Add(delivery);

                if (onDelivery is not null)
                {
                    await onDelivery(delivery).ConfigureAwait(false);
                }
            },
            onLog: log =>
            {
                _logs.Enqueue(log);
                onLog?.Invoke(log);
            }
        );

        _listeningCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _listeningTask = Task.Run(
            async () => await Consumer.ListeningAsync(_listeningTimeout, _listeningCts.Token),
            CancellationToken.None
        );

        using var readinessCts = TimeSpan.FromSeconds(10).ToCancellationTokenSource(cancellationToken);
        await Consumer.WaitUntilReadyAsync(readinessCts.Token).ConfigureAwait(false);
    }

    public Task<OperateResult> PublishAsync(TransportMessage message, CancellationToken cancellationToken = default) =>
        producer.SendAsync(message, cancellationToken);

    /// <summary>
    /// Publishes until the producer succeeds. The first publishes after a connection loss can fail while the client
    /// reconnects, and the outbox retries them, so only a publish that never succeeds within the window is a defect.
    /// </summary>
    /// <remarks>
    /// The window is a deadline read between attempts, never a timer armed before a send starts. A simulator's clock
    /// counts an armed timer as a pending wait and moves to it once the broker is idle, so a window timer armed ahead of
    /// the first send can run out, and cancel that send, while this thread is still on its way to it.
    /// </remarks>
    public async Task PublishUntilSucceededAsync(
        TransportMessage message,
        TimeSpan window,
        CancellationToken cancellationToken = default
    )
    {
        var started = TimeProvider.GetTimestamp();
        Exception? lastFailure = null;

        while (true)
        {
            var remaining = window - TimeProvider.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task<OperateResult>? send = null;
            try
            {
                // A send that completes at once arms no timer; only a send still running is bounded by the window.
                send = producer.SendAsync(message, attempt.Token);
                var result = await send.WaitAsync(remaining, TimeProvider, cancellationToken).ConfigureAwait(false);
                if (result.Succeeded)
                {
                    return;
                }

                lastFailure = result.Exception;
            }
            catch (TimeoutException ex) when (send is { IsCompleted: false })
            {
                await attempt.CancelAsync().ConfigureAwait(false);
                lastFailure = ex;
                break;
            }
#pragma warning disable CA1031 // Any publish failure during the reconnect window is retried; the window bounds it.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                lastFailure = ex;
            }

            remaining = window - TimeProvider.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            await TimeProvider
                .Delay(remaining < _PublishRetryPause ? remaining : _PublishRetryPause, cancellationToken)
                .ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new TimeoutException($"The producer did not recover within {window}.", lastFailure);
    }

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for <see cref="IConsumerClient.ListeningAsync"/> to end while nothing
    /// stopped it, and reports whether it did. A listener may end by returning or by throwing its fault; a fault seen
    /// here is the one the test asked for, so the session does not raise it again when it stops.
    /// </summary>
    public async Task<bool> WaitForListeningToEndAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var listening = _listeningTask
            ?? throw new InvalidOperationException("The conformance session has not started.");

        try
        {
            // Bounded on the system clock, not the session's. A simulator's clock moves to the nearest pending wait once
            // no client is listening, and a client stops counting as listening just before its task completes, so a
            // simulated window can run out on a listener that has already ended.
            await listening.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!listening.IsCompleted)
        {
            return false;
        }
#pragma warning disable CA1031 // The listener's own fault is the outcome under test, whatever its type.
        catch (Exception) when (listening.IsCompleted)
#pragma warning restore CA1031
        {
            // Ended with its fault.
        }

        Volatile.Write(ref _listeningEndObserved, 1);
        return true;
    }

    public ValueTask<TransportConsumerConformanceSession> CreateReplacementAsync(
        CancellationToken cancellationToken = default
    ) =>
        createReplacementSession is not null
            ? createReplacementSession(cancellationToken)
            : throw new InvalidOperationException("The conformance session does not provide a replacement consumer.");

    public async Task<TransportConformanceDelivery> ReceiveAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default
    )
    {
        var delivery = await _inbox.TakeAsync(timeout, cancellationToken).ConfigureAwait(false);
        return delivery
            ?? throw new TimeoutException(
                $"No broker delivery arrived within {timeout}. Consumer diagnostics:{Environment.NewLine}{_FormatDiagnostics()}"
            );
    }

    public async Task<bool> RemainsEmptyAsync(TimeSpan window, CancellationToken cancellationToken = default) =>
        await _inbox.TakeAsync(window, cancellationToken).ConfigureAwait(false) is null;

    public async Task StopAsync(TimeSpan timeout)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        if (_listeningCts is not null)
        {
            await _listeningCts.CancelAsync().ConfigureAwait(false);
        }

        var stopping = TimeProvider.GetTimestamp();
        var shutdown = Consumer.ShutdownAsync(timeout, CancellationToken.None).AsTask();

        try
        {
            // On the session clock, so a simulator's clock can move the client's own shutdown bound while this waits.
            await shutdown.WaitAsync(timeout + TimeSpan.FromSeconds(1), TimeProvider).ConfigureAwait(false);
        }
        catch (TimeoutException ex) when (!shutdown.IsCompleted)
        {
            throw new TimeoutException(
                $"The client's ShutdownAsync did not return within its {timeout} budget; the listener's task status is "
                    + $"{_listeningTask?.Status}. Diagnostics:{Environment.NewLine}{_FormatDiagnostics()}",
                ex
            );
        }

        var shutdownTook = TimeProvider.GetElapsedTime(stopping);

        if (_listeningTask is not null)
        {
            try
            {
                // Real time: the listener ends as soon as it sees the cancellation, and a simulator's clock could fire a
                // timer here before that completion propagates.
                await _listeningTask.WaitAsync(timeout + TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_listeningCts?.IsCancellationRequested == true)
            {
                // Expected when this session stops its listener.
            }
#pragma warning disable CA1031 // A fault the test already took through WaitForListeningToEndAsync is not a stop failure.
            catch (Exception) when (_listeningTask.IsCompleted && Volatile.Read(ref _listeningEndObserved) != 0)
#pragma warning restore CA1031
            {
                // Already observed.
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException(
                    $"Consumer listener did not stop within {timeout}. The client's ShutdownAsync returned after "
                        + $"{shutdownTook}, and ListeningAsync was still running {TimeProvider.GetElapsedTime(stopping) - shutdownTook} later. "
                        + $"Cancellation requested: {_listeningCts?.IsCancellationRequested}; task status: {_listeningTask.Status}. "
                        + $"Diagnostics:{Environment.NewLine}{_FormatDiagnostics()}",
                    ex
                );
            }
        }
    }

    private string _FormatDiagnostics()
    {
        var events = _logs.Select(log => $"{log.LogType}: {log.Reason}");
        if (clientLog is null)
        {
            return string.Join(Environment.NewLine, events);
        }

        // The capturing provider writes under the same lock, and a client that is still running still logs.
        lock (clientLog)
        {
            return string.Join(
                Environment.NewLine,
                [.. events, .. clientLog.Select(entry => $"{entry.Level} {entry.EventId.Id}: {entry.Message}")]
            );
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Every step runs whatever an earlier one did, and the failures are reported together at the end.
        var failures = new List<Exception>();
        await _CaptureAsync(() => new ValueTask(StopAsync(TimeSpan.FromSeconds(2))), failures).ConfigureAwait(false);
        await _CaptureAsync(Consumer.DisposeAsync, failures).ConfigureAwait(false);
        await _CaptureAsync(producer.DisposeAsync, failures).ConfigureAwait(false);
        if (disposeProviderResources is not null)
        {
            await _CaptureAsync(disposeProviderResources, failures).ConfigureAwait(false);
        }

        _listeningCts?.Dispose();

        // Thrown from here, a cleanup failure would replace the failure of the test body that `await using` is unwinding.
        if (failures.Count > 0 && !SessionCleanupFailures.TryDefer(failures))
        {
            SessionCleanupFailures.Throw(failures);
        }
    }

    private static async Task _CaptureAsync(Func<ValueTask> step, List<Exception> failures)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Reported once every step ran.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            failures.Add(ex);
        }
    }

    /// <summary>
    /// Holds deliveries until the test takes them. A delivery that arrives while the test waits ends that wait on the
    /// delivering thread, before the provider's callback returns, so the wait's timeout is gone by the time a simulated
    /// clock could see the consumer idle and fire it.
    /// </summary>
    private sealed class DeliveryInbox(TimeProvider clock)
    {
        private readonly Lock _gate = new();
        private readonly Queue<TransportConformanceDelivery> _queued = new();
        private readonly List<Waiter> _waiters = [];

        public void Add(TransportConformanceDelivery delivery)
        {
            Waiter waiter;
            lock (_gate)
            {
                if (_waiters.Count == 0)
                {
                    _queued.Enqueue(delivery);
                    return;
                }

                waiter = _waiters[0];
                _waiters.RemoveAt(0);
            }

            waiter.End(delivery);
        }

        /// <summary>Takes the next delivery, or <see langword="null"/> when none arrives within <paramref name="timeout"/>.</summary>
        /// <param name="timeout">How long to wait; zero does not wait, and a negative value waits until canceled.</param>
        /// <param name="cancellationToken">Abandons the wait.</param>
        public Task<TransportConformanceDelivery?> TakeAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            Waiter waiter;
            lock (_gate)
            {
                if (_queued.TryDequeue(out var queued))
                {
                    return Task.FromResult<TransportConformanceDelivery?>(queued);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (timeout == TimeSpan.Zero)
                {
                    return Task.FromResult<TransportConformanceDelivery?>(null);
                }

                waiter = new Waiter(this);
                _waiters.Add(waiter);
            }

            waiter.Arm(clock, timeout, cancellationToken);
            return waiter.Task;
        }

        private bool _TryWithdraw(Waiter waiter)
        {
            lock (_gate)
            {
                return _waiters.Remove(waiter);
            }
        }

        private sealed class Waiter(DeliveryInbox inbox)
        {
            private readonly TaskCompletionSource<TransportConformanceDelivery?> _result = new(
                TaskCreationOptions.RunContinuationsAsynchronously
            );

            private readonly Lock _gate = new();
            private ITimer? _timer;
            private CancellationTokenRegistration _cancellation;
            private bool _ended;

            public Task<TransportConformanceDelivery?> Task => _result.Task;

            public void Arm(TimeProvider clock, TimeSpan timeout, CancellationToken cancellationToken)
            {
                // A delivery can end the wait between TakeAsync registering it and this call. A timer created after
                // that would be armed for a wait that is over, and a wait clock counts an armed timer as pending and
                // may move time to it before the timer is disposed. Created under the gate, so End either finds the
                // timer to release or ran first and keeps it from being created.
                ITimer? timer = null;
                lock (_gate)
                {
                    if (_ended)
                    {
                        return;
                    }

                    if (timeout > TimeSpan.Zero)
                    {
                        timer = clock.CreateTimer(
                            static self => ((Waiter)self!)._OnTimeout(),
                            this,
                            timeout,
                            Timeout.InfiniteTimeSpan
                        );
                    }

                    // A short timer can fire inside CreateTimer and end the wait, leaving nothing for _Release.
                    if (!_ended)
                    {
                        _timer = timer;
                        timer = null;
                    }
                }

                timer?.Dispose();

                // A canceled token runs its callback inside Register, so the same check follows it.
                var cancellation = cancellationToken.Register(
                    static (self, token) => ((Waiter)self!)._OnCanceled(token),
                    this
                );

                lock (_gate)
                {
                    if (!_ended)
                    {
                        _cancellation = cancellation;
                        return;
                    }
                }

                cancellation.Dispose();
            }

            public void End(TransportConformanceDelivery delivery)
            {
                _Release();
                _result.TrySetResult(delivery);
            }

            private void _OnTimeout()
            {
                if (inbox._TryWithdraw(this))
                {
                    _Release();
                    _result.TrySetResult(null);
                }
            }

            private void _OnCanceled(CancellationToken cancellationToken)
            {
                if (inbox._TryWithdraw(this))
                {
                    _Release();
                    _result.TrySetCanceled(cancellationToken);
                }
            }

            private void _Release()
            {
                ITimer? timer;
                CancellationTokenRegistration cancellation;
                lock (_gate)
                {
                    _ended = true;
                    timer = _timer;
                    cancellation = _cancellation;
                    _timer = null;
                    _cancellation = default;
                }

                timer?.Dispose();
                cancellation.Dispose();
            }
        }
    }
}

/// <summary>
/// Provider wiring shared by broker-observed conformance suites: the manifest name and an isolated session factory.
/// Suites derive from this rather than from each other so that a suite inherits only the cases it means to run.
/// </summary>
[PublicAPI]
public abstract class TransportConsumerConformanceSessionTestsBase : TestBase
{
    private readonly SessionCleanupFailures _cleanupFailures = SessionCleanupFailures.Register();

    protected abstract string ProviderName { get; }

    protected abstract ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        CancellationToken cancellationToken
    );

    protected void RequireSupport(TransportConformanceScenario scenario)
    {
        if (!TransportConformanceManifest.Providers.TryGetValue(ProviderName, out var profile))
        {
            throw new InvalidOperationException($"{ProviderName} is not registered in the conformance manifest.");
        }

        var support = profile.Scenarios[scenario];
        if (support.Status == ConformanceStatus.Supported)
        {
            ConformanceDriftDrill.FailIfDrilled(ProviderName, scenario);
            return;
        }

        var evidence = support.IssueUrl is null ? support.Rationale : $"{support.Rationale} {support.IssueUrl}";
        // skip: the conformance manifest marks the scenario unsupported, with a rationale or issue
        Assert.Skip($"{ProviderName} {scenario}: {support.Status}. {evidence}");
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await base.DisposeAsyncCore();
        _cleanupFailures.ThrowIfAny();
    }
}

/// <summary>Shared broker-observed transport, delivery, and settlement invariants.</summary>
[PublicAPI]
public abstract class TransportConsumerConformanceTestsBase : TransportConsumerConformanceSessionTestsBase
{
    protected virtual void ConfigureTransport(MessagingSetupBuilder setup)
    {
        throw new NotSupportedException(
            $"{GetType().Name} does not execute the production-capability conformance scenario."
        );
    }

    /// <summary>
    /// Opens an isolated session configured as <paramref name="options"/> asks. A leaf that declares a scenario needing
    /// one of the options overrides this; the default serves only the default options.
    /// </summary>
    protected virtual ValueTask<TransportConsumerConformanceSession> CreateSessionAsync(
        TransportConformanceSessionOptions options,
        CancellationToken cancellationToken
    )
    {
        return options == new TransportConformanceSessionOptions()
            ? CreateSessionAsync(cancellationToken)
            : throw new NotSupportedException($"{GetType().Name} does not configure {options}.");
    }

    /// <summary>
    /// Whether the provider keeps a message it gives up on in a dead-letter destination that
    /// <see cref="TakeDeadLetteredMessageIdsAsync"/> reads. Without one, giving up only stops redelivery.
    /// </summary>
    protected virtual bool HasDeadLetterDestination => false;

    /// <summary>
    /// Removes what the dead-letter destination of <paramref name="session"/> holds and returns the message id of each
    /// copy it removed, so one message dead-lettered twice shows twice.
    /// </summary>
    protected virtual ValueTask<IReadOnlyList<string>> TakeDeadLetteredMessageIdsAsync(
        TransportConsumerConformanceSession session,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not read a dead-letter destination.");
    }

    /// <summary>
    /// What the broker reported about each delivery of <paramref name="session"/> and each dead-letter copy taken from it,
    /// such as sequence numbers and delivery counts, so a failed single-copy check says whether two copies were sent or
    /// one copy was returned twice. Empty when the provider records nothing.
    /// </summary>
    protected virtual string DescribeDeadLetterEvidence(TransportConsumerConformanceSession session)
    {
        return string.Empty;
    }

    /// <summary>
    /// The largest body the provider accepts with the conformance headers, from the broker's documented message limit;
    /// a leaf that supports the body-size scenario overrides it.
    /// </summary>
    protected virtual int MaximumBodySize =>
        throw new NotSupportedException($"{GetType().Name} does not declare a maximum body size.");

    /// <summary>
    /// The destination time-to-live the expiry scenario asks for. The destination expires the scenario's fresh message
    /// after it as well, so a leaf whose consumer can take longer than one second to get its first message overrides it
    /// with a time-to-live that covers that.
    /// </summary>
    protected virtual TimeSpan MessageTimeToLive => TimeSpan.FromSeconds(1);

    [Fact]
    public virtual async Task should_match_production_runtime_capabilities()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(ConfigureTransport);
        await using var serviceProvider = services.BuildServiceProvider();

        var actual = serviceProvider
            .GetServices<MessagingProviderCapabilities>()
            .Where(capabilities => capabilities.Role == MessagingProviderRole.Transport)
            .Should()
            .ContainSingle()
            .Subject;

        TransportConformanceManifest
            .Providers[ProviderName]
            .ExpectedRuntimeCapabilities.GetMismatchErrors(actual)
            .Should()
            .BeEmpty("the broker-backed manifest must describe the shipped provider descriptor exactly");
    }

    [Fact]
    public virtual async Task should_round_trip_queue_message_body_and_headers()
    {
        RequireSupport(TransportConformanceScenario.QueueRoundTrip);
        RequireSupport(TransportConformanceScenario.HeaderRoundTrip);

        await using var session = await CreateSessionAsync(AbortToken);
        await session.StartAsync(cancellationToken: AbortToken);

        var expectedBody = "broker-observed-body"u8.ToArray();
        var (message, delivery) = await _PublishAndReceiveAsync(session, expectedBody);
        delivery.Message.Body.ToArray().Should().Equal(expectedBody);
        delivery.Message.Id.Should().Be(message.Id);
        delivery.Message.Name.Should().Be(session.Destination);
        delivery.Message.Headers[MessagingHeaders.Intent].Should().Be(nameof(MessageLane.Queue));
        delivery.Message.Headers["x-headless-conformance"].Should().Be("round-trip");
        delivery.SettlementValue.Should().NotBeNull();

        await session.Consumer.CommitAsync(delivery.SettlementValue, AbortToken);
    }

    [Fact]
    public virtual async Task should_dispatch_empty_message_body()
    {
        RequireSupport(TransportConformanceScenario.EmptyBodyDispatch);

        await using var session = await CreateSessionAsync(AbortToken);
        await session.StartAsync(cancellationToken: AbortToken);

        var (_, delivery) = await _PublishAndReceiveAsync(session, ReadOnlyMemory<byte>.Empty);
        delivery.Message.Body.Length.Should().Be(0);
        await session.Consumer.CommitAsync(delivery.SettlementValue, AbortToken);
    }

    [Guarantee("MSG-SETTLE-03")]
    [Fact]
    public virtual async Task should_commit_real_delivery_and_prevent_redelivery()
    {
        RequireSupport(TransportConformanceScenario.CommitSettlement);

        await using var session = await CreateSessionAsync(AbortToken);
        await session.StartAsync(cancellationToken: AbortToken);

        var (_, delivery) = await _PublishAndReceiveAsync(session, "commit-conformance"u8.ToArray());
        delivery.SettlementValue.Should().NotBeNull();
        await session.Consumer.CommitAsync(delivery.SettlementValue, AbortToken);
        await session.StopAsync(TimeSpan.FromSeconds(2));

        await using var replacement = await session.CreateReplacementAsync(AbortToken);
        await replacement.StartAsync(cancellationToken: AbortToken);
        (await replacement.RemainsEmptyAsync(replacement.NoRedeliveryWindow, AbortToken))
            .Should()
            .BeTrue("a replacement consumer must not receive a committed broker delivery");

        var (replacementProbe, probeDelivery) = await _PublishAndReceiveAsync(
            replacement,
            "replacement-consumer-live"u8.ToArray()
        );
        probeDelivery.Message.Id.Should().Be(replacementProbe.Id);
        await replacement.Consumer.CommitAsync(probeDelivery.SettlementValue, AbortToken);
    }

    [Guarantee("MSG-SETTLE-03")]
    [Fact]
    public virtual async Task should_reject_real_delivery_and_observe_redelivery()
    {
        RequireSupport(TransportConformanceScenario.RejectRedelivery);

        await using var session = await CreateSessionAsync(AbortToken);
        await session.StartAsync(cancellationToken: AbortToken);

        var (message, first) = await _PublishAndReceiveAsync(session, "reject-conformance"u8.ToArray());
        first.SettlementValue.Should().NotBeNull();
        await session.Consumer.RejectAsync(first.SettlementValue, AbortToken);

        var redelivery = await session.ReceiveAsync(TimeSpan.FromSeconds(10), AbortToken);
        redelivery.Message.Id.Should().Be(message.Id);
        redelivery.SettlementValue.Should().NotBeNull();
        ReferenceEquals(first.SettlementValue, redelivery.SettlementValue).Should().BeFalse();
        await session.Consumer.CommitAsync(redelivery.SettlementValue, AbortToken);
    }

    /// <summary>
    /// A settlement value that was already used must not settle anything else. Brokers that settle by a running
    /// delivery tag or offset can otherwise acknowledge a different in-flight delivery when the stale value is replayed.
    /// </summary>
    [Guarantee("MSG-SETTLE-04")]
    [Fact]
    public virtual async Task should_not_settle_another_delivery_when_a_settled_value_is_used_again()
    {
        RequireSupport(TransportConformanceScenario.StaleSettlement);

        await using var session = await CreateSessionAsync(AbortToken);
        await session.StartAsync(cancellationToken: AbortToken);

        var (_, firstDelivery) = await _PublishAndReceiveAsync(session, "stale-first"u8.ToArray());
        await session.Consumer.CommitAsync(firstDelivery.SettlementValue, AbortToken);

        var (second, secondDelivery) = await _PublishAndReceiveAsync(session, "stale-second"u8.ToArray());
        secondDelivery.Message.Id.Should().Be(second.Id);

        try
        {
            await session.Consumer.CommitAsync(firstDelivery.SettlementValue, AbortToken);
        }
#pragma warning disable CA1031, ERP022 // A provider may refuse the stale value; the invariant under test is that nothing else settles.
        catch (Exception)
        {
            // Refusing a stale value is as valid as ignoring it.
        }
#pragma warning restore CA1031, ERP022

        await session.Consumer.RejectAsync(secondDelivery.SettlementValue, AbortToken);

        var redelivery = await session.ReceiveAsync(TimeSpan.FromSeconds(15), AbortToken);
        redelivery.Message.Id.Should().Be(second.Id, "the stale commit must not have settled the in-flight delivery");
        await session.Consumer.CommitAsync(redelivery.SettlementValue, AbortToken);

        (await session.RemainsEmptyAsync(session.NoRedeliveryWindow, AbortToken))
            .Should()
            .BeTrue("the stale commit must not replay the first delivery either");
    }

    /// <summary>
    /// A callback that throws is how a dispatch failure reaches the client. The delivery must stay available and the
    /// listener must keep consuming; a lost delivery or a dead receive loop shows only as silence.
    /// </summary>
    [Guarantee("MSG-SETTLE-05")]
    [Fact]
    public virtual async Task should_keep_the_delivery_and_the_listener_when_the_callback_throws()
    {
        RequireSupport(TransportConformanceScenario.HandlerFailureRedelivery);

        await using var session = await CreateSessionAsync(AbortToken);
        var attempts = 0;
        await session.StartAsync(
            _ =>
                Interlocked.Increment(ref attempts) == 1
                    ? throw new InvalidOperationException("conformance callback failure")
                    : Task.CompletedTask,
            cancellationToken: AbortToken
        );

        var (message, first) = await _PublishAndReceiveAsync(session, "callback-fails"u8.ToArray());
        first.Message.Id.Should().Be(message.Id);

        // The failed delivery is never settled by the test: only the client may make it available again.
        var again = await session.ReceiveAsync(TimeSpan.FromSeconds(30), AbortToken);
        again.Message.Id.Should().Be(message.Id, "a delivery whose callback threw must not be lost");
        await session.Consumer.CommitAsync(again.SettlementValue, AbortToken);

        var (probe, probeDelivery) = await _PublishAndReceiveAsync(session, "after-failure"u8.ToArray());
        probeDelivery.Message.Id.Should().Be(probe.Id, "the listener must survive a callback failure");
        await session.Consumer.CommitAsync(probeDelivery.SettlementValue, AbortToken);
    }

    [Fact]
    public virtual async Task should_isolate_unique_destinations()
    {
        RequireSupport(TransportConformanceScenario.QueueRoundTrip);

        await using var firstSession = await CreateSessionAsync(AbortToken);
        await using var secondSession = await CreateSessionAsync(AbortToken);
        await firstSession.StartAsync(cancellationToken: AbortToken);
        await secondSession.StartAsync(cancellationToken: AbortToken);

        var (_, delivery) = await _PublishAndReceiveAsync(firstSession, "isolated-destination"u8.ToArray());
        await firstSession.Consumer.CommitAsync(delivery.SettlementValue, AbortToken);

        (await secondSession.RemainsEmptyAsync(TimeSpan.FromSeconds(1), AbortToken))
            .Should()
            .BeTrue("providers must isolate independently provisioned destinations");
    }

    [Guarantee("MSG-SHUT-03")]
    [Fact]
    public virtual async Task should_shutdown_idle_consumer_within_bound()
    {
        RequireSupport(TransportConformanceScenario.BoundedGracefulShutdown);

        await using var session = await CreateSessionAsync(AbortToken);
        await session.StartAsync(cancellationToken: AbortToken);

        // On the pool, so a shutdown that blocks its caller also runs into the bound.
        await Task.Run(() => session.StopAsync(TimeSpan.FromSeconds(2)), AbortToken)
            .WaitAsync(TimeSpan.FromSeconds(3), AbortToken);
    }

    /// <summary>
    /// A client listens until its token is canceled. One that returns earlier, as a push-based client that only starts
    /// the broker's receivers would, leaves the messaging core with no loop to watch, so the core reads it as a failure.
    /// </summary>
    [Fact]
    public virtual async Task should_keep_listening_until_the_listening_token_is_canceled()
    {
        RequireSupport(TransportConformanceScenario.BoundedGracefulShutdown);

        await using var session = await CreateSessionAsync(AbortToken);
        await session.StartAsync(cancellationToken: AbortToken);

        (await session.RemainsEmptyAsync(TimeSpan.FromSeconds(1), AbortToken)).Should().BeTrue();
        session.IsListening.Should().BeTrue("ListeningAsync must not return before its token is canceled");

        await session.StopAsync(TimeSpan.FromSeconds(2));
        session.IsListening.Should().BeFalse("ListeningAsync must return once its token is canceled");
    }

    [Guarantee("MSG-SHUT-03")]
    [Fact]
    public virtual async Task should_bound_shutdown_while_handler_is_active()
    {
        RequireSupport(TransportConformanceScenario.BoundedGracefulShutdown);

        await using var session = await CreateSessionAsync(AbortToken);
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await session.StartAsync(
            async _ =>
            {
                handlerStarted.TrySetResult();
                await releaseHandler.Task.ConfigureAwait(false);
            },
            cancellationToken: AbortToken
        );

        await _PublishAsync(session, "active-shutdown"u8.ToArray());
        await handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        try
        {
            // On the pool, so a shutdown that blocks its caller also runs into the bound.
            await Task.Run(() => session.StopAsync(TimeSpan.FromMilliseconds(500)), AbortToken)
                .WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        }
        finally
        {
            releaseHandler.TrySetResult();
        }
    }

    /// <summary>
    /// A custom headers builder that fails on a transient error, such as its lookup service timing out, must not cost the
    /// message: the broker hands it over again, and once the delivery budget is spent it gives up on it, keeping a
    /// dead-letter copy when it has a destination for one, instead of retrying forever.
    /// </summary>
    [Fact]
    [Guarantee("MSG-SETTLE-08")]
    public virtual async Task should_redeliver_then_give_up_when_the_header_builder_fails_transiently()
    {
        RequireSupport(TransportConformanceScenario.HeaderBuilderFailureRedelivery);

        const int deliveryLimit = 3;
        var recovering = Guid.NewGuid().ToString("N");
        var poisoned = Guid.NewGuid().ToString("N");
        var attempts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        await using var session = await CreateSessionAsync(
            new TransportConformanceSessionOptions
            {
                HeaderBuilder = messageId =>
                {
                    var attempt = attempts.AddOrUpdate(messageId ?? string.Empty, 1, static (_, count) => count + 1);
                    if (
                        string.Equals(messageId, poisoned, StringComparison.Ordinal)
                        || (string.Equals(messageId, recovering, StringComparison.Ordinal) && attempt == 1)
                    )
                    {
                        throw new TimeoutException("The conformance header lookup timed out.");
                    }
                },
                DeliveryLimit = deliveryLimit,
                DeadLettering = HasDeadLetterDestination,
            },
            AbortToken
        );
        await session.StartAsync(cancellationToken: AbortToken);

        var (_, delivery) = await _PublishAndReceiveAsync(
            session,
            "recovers"u8.ToArray(),
            receiveTimeout: TimeSpan.FromSeconds(30),
            messageId: recovering
        );
        delivery.Message.Id.Should().Be(recovering, "a transient builder failure must lead to redelivery, not loss");
        attempts[recovering].Should().Be(2);
        await session.Consumer.CommitAsync(delivery.SettlementValue, AbortToken);

        await _PublishAsync(session, "keeps-failing"u8.ToArray(), messageId: poisoned);
        List<string> deadLettered = [];
        await _WaitUntilAsync(
            session,
            async token =>
            {
                if (!HasDeadLetterDestination)
                {
                    return attempts.GetValueOrDefault(poisoned) >= deliveryLimit;
                }

                deadLettered.AddRange(await TakeDeadLetteredMessageIdsAsync(session, token).ConfigureAwait(false));
                return deadLettered.Contains(poisoned, StringComparer.Ordinal);
            },
            TimeSpan.FromSeconds(60),
            () =>
                $"the broker never gave up on a message whose builder kept failing, after {attempts.GetValueOrDefault(poisoned)} attempts; {DescribeDeadLetterEvidence(session)}"
        );

        (await session.RemainsEmptyAsync(session.NoRedeliveryWindow, AbortToken))
            .Should()
            .BeTrue("a message whose builder never succeeded must not reach the consumer");
        attempts[poisoned]
            .Should()
            .BeInRange(
                2,
                deliveryLimit,
                "the broker must redeliver the message, and only within its budget; {0}",
                DescribeDeadLetterEvidence(session)
            );

        if (HasDeadLetterDestination)
        {
            deadLettered.AddRange(await TakeDeadLetteredMessageIdsAsync(session, AbortToken));
            deadLettered
                .Count(id => string.Equals(id, poisoned, StringComparison.Ordinal))
                .Should()
                .Be(
                    1,
                    "the broker keeps one dead-letter copy of a message it gave up on; {0}",
                    DescribeDeadLetterEvidence(session)
                );
        }
    }

    /// <summary>
    /// Dead-lettering a poisoned delivery settles it once: the original is not handed over again, and the dead-letter
    /// destination holds exactly one copy for broker tooling to inspect or move.
    /// </summary>
    [Fact]
    [Guarantee("MSG-SETTLE-07")]
    public virtual async Task should_keep_one_dead_letter_copy_and_settle_the_original_once()
    {
        RequireSupport(TransportConformanceScenario.DeadLetterSingleCopy);

        await using var session = await CreateSessionAsync(
            new TransportConformanceSessionOptions { DeadLettering = true },
            AbortToken
        );
        await session.StartAsync(cancellationToken: AbortToken);

        var (message, delivery) = await _PublishAndReceiveAsync(session, "poisoned"u8.ToArray());
        delivery.Message.Id.Should().Be(message.Id);

        await session.Consumer.DeadLetterAsync(
            delivery.SettlementValue,
            "ConformancePoison",
            "The conformance suite poisoned this delivery.",
            AbortToken
        );

        List<string> deadLettered = [];
        await _WaitUntilAsync(
            session,
            async token =>
            {
                deadLettered.AddRange(await TakeDeadLetteredMessageIdsAsync(session, token).ConfigureAwait(false));
                return deadLettered.Contains(message.Id, StringComparer.Ordinal);
            },
            TimeSpan.FromSeconds(30),
            () => "the dead-lettered delivery never reached the dead-letter destination"
        );

        (await session.RemainsEmptyAsync(session.NoRedeliveryWindow, AbortToken))
            .Should()
            .BeTrue("a dead-lettered delivery is settled and must not be redelivered");
        deadLettered.AddRange(await TakeDeadLetteredMessageIdsAsync(session, AbortToken));
        deadLettered
            .Should()
            .ContainSingle("a dead-lettered delivery leaves one copy; {0}", DescribeDeadLetterEvidence(session))
            .Which.Should()
            .Be(message.Id);
    }

    /// <summary>
    /// Every standard header the core writes on publish reaches the consumer unchanged. A provider that maps one onto a
    /// native property, or drops one, otherwise shows up downstream as a lost tenant, a broken trace, or a wrong type.
    /// </summary>
    [Fact]
    [Guarantee("MSG-ENV-01")]
    public virtual async Task should_round_trip_every_standard_header_unchanged()
    {
        RequireSupport(TransportConformanceScenario.StandardHeaderRoundTrip);

        await using var session = await CreateSessionAsync(AbortToken);
        await session.StartAsync(cancellationToken: AbortToken);

        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MessagingHeaders.Type] = "ConformanceOrderPlaced",
            [MessagingHeaders.CorrelationId] = Guid.NewGuid().ToString("N"),
            [MessagingHeaders.SentTime] = new DateTimeOffset(2026, 10, 17, 18, 54, 3, 120, TimeSpan.Zero).ToString(
                "O",
                CultureInfo.InvariantCulture
            ),
            [MessagingHeaders.TenantId] = "tenant-42",
            [MessagingHeaders.Culture] = "fr-FR",
            [MessagingHeaders.UICulture] = "ar-EG",
            [MessagingHeaders.TraceParent] = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
        };
        var (message, delivery) = await _PublishAndReceiveAsync(
            session,
            "standard-headers"u8.ToArray(),
            extraHeaders: expected
        );

        delivery.Message.Id.Should().Be(message.Id);
        foreach (var (name, value) in expected)
        {
            delivery
                .Message.Headers.Should()
                .ContainKey(name)
                .WhoseValue.Should()
                .Be(value, $"{name} must arrive unchanged");
        }

        await session.Consumer.CommitAsync(delivery.SettlementValue, AbortToken);
    }

    /// <summary>
    /// A consumer asked for concurrency two never runs a third delivery while two are in flight. Each delivery holds
    /// until the next one starts, so a client that ignores its cap overlaps every published message.
    /// </summary>
    [Fact]
    [Guarantee("MSG-CONSUME-09")]
    public virtual async Task should_never_hand_over_more_deliveries_at_once_than_the_requested_concurrency()
    {
        RequireSupport(TransportConformanceScenario.HandlerConcurrencyCap);

        const byte concurrency = 2;
        const int messageCount = 6;
        var started = new TaskCompletionSource[messageCount + 1];
        for (var i = 0; i < started.Length; i++)
        {
            started[i] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        // The extra slot stands for "every message has started", so the last delivery does not wait for a next one.
        started[messageCount].TrySetResult();
        var startCount = 0;
        var inFlight = 0;
        var peak = 0;

        await using var session = await CreateSessionAsync(
            new TransportConformanceSessionOptions { Concurrency = concurrency },
            AbortToken
        );
        await session.StartAsync(
            async delivery =>
            {
                var current = Interlocked.Increment(ref inFlight);
                _RaiseTo(ref peak, current);
                var index = Math.Min(Interlocked.Increment(ref startCount), messageCount) - 1;
                started[index].TrySetResult();

                try
                {
                    // A client that hands deliveries over one at a time never starts the next one while this waits, so
                    // the wait gives up after a while rather than deadlock.
                    try
                    {
                        await started[index + 1]
                            .Task.WaitAsync(TimeSpan.FromSeconds(1), session.TimeProvider, AbortToken)
                            .ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // Serial delivery stays within any cap.
                    }

                    await session.Consumer.CommitAsync(delivery.SettlementValue, CancellationToken.None);
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            },
            cancellationToken: AbortToken
        );

        List<string> published = [];
        for (var i = 0; i < messageCount; i++)
        {
            published.Add((await _PublishAsync(session, "concurrency"u8.ToArray())).Id);
        }

        List<string> received = [];
        for (var i = 0; i < messageCount; i++)
        {
            received.Add((await session.ReceiveAsync(TimeSpan.FromSeconds(30), AbortToken)).Message.Id);
        }

        received.Should().BeEquivalentTo(published);
        Volatile.Read(ref peak).Should().BeLessThanOrEqualTo(concurrency, "the client must honor its concurrency cap");
    }

    /// <summary>
    /// Messages that share a routing affinity key arrive in the order they were published, even when another key's
    /// messages are interleaved with them.
    /// </summary>
    [Fact]
    [Guarantee("MSG-LANE-03")]
    public virtual async Task should_deliver_the_messages_of_one_key_in_publish_order()
    {
        RequireSupport(TransportConformanceScenario.PerKeyOrdering);

        const int messagesPerKey = 5;
        string[] keys = ["order-a", "order-b"];
        var published = keys.ToDictionary(key => key, _ => new List<string>(), StringComparer.Ordinal);

        await using var session = await CreateSessionAsync(
            new TransportConformanceSessionOptions { RoutingAffinity = true },
            AbortToken
        );
        await session.StartAsync(cancellationToken: AbortToken);

        for (var i = 0; i < messagesPerKey; i++)
        {
            foreach (var key in keys)
            {
                var message = await _PublishAsync(
                    session,
                    "ordered"u8.ToArray(),
                    extraHeaders: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [MessagingHeaders.RoutingAffinityKey] = key,
                    }
                );
                published[key].Add(message.Id);
            }
        }

        var received = keys.ToDictionary(key => key, _ => new List<string>(), StringComparer.Ordinal);
        for (var i = 0; i < messagesPerKey * keys.Length; i++)
        {
            var delivery = await session.ReceiveAsync(TimeSpan.FromSeconds(30), AbortToken);
            received[delivery.Message.RoutingAffinityKey!].Add(delivery.Message.Id);
            await session.Consumer.CommitAsync(delivery.SettlementValue, AbortToken);
        }

        foreach (var key in keys)
        {
            received[key].Should().Equal(published[key], $"the messages of {key} must arrive in publish order");
        }
    }

    /// <summary>
    /// A body at the broker's documented limit arrives intact, and one byte more fails at publish instead of being
    /// accepted and lost.
    /// </summary>
    [Fact]
    [Guarantee("MSG-ENV-02")]
    public virtual async Task should_round_trip_a_body_at_the_size_limit_and_refuse_one_byte_more()
    {
        RequireSupport(TransportConformanceScenario.BodySizeLimit);

        var limit = MaximumBodySize;
        await using var session = await CreateSessionAsync(AbortToken);
        await session.StartAsync(cancellationToken: AbortToken);

        var atLimit = _CreateMessage(session.Destination, Guid.NewGuid().ToString("N"), _PatternBody(limit));
        var result = await session.PublishAsync(atLimit, AbortToken);
        result.Succeeded.Should().BeTrue($"a {limit}-byte body is within the limit: {result.Exception}");
        var delivery = await session.ReceiveAsync(TimeSpan.FromSeconds(30), AbortToken);
        delivery.Message.Id.Should().Be(atLimit.Id);
        delivery.Message.Body.Span.SequenceEqual(atLimit.Body.Span).Should().BeTrue("the body must arrive intact");
        await session.Consumer.CommitAsync(delivery.SettlementValue, AbortToken);

        var overLimit = _CreateMessage(session.Destination, Guid.NewGuid().ToString("N"), _PatternBody(limit + 1));
        var refusal = await session.PublishAsync(overLimit, AbortToken);
        refusal.Succeeded.Should().BeFalse("a body one byte over the limit must fail at publish");
        refusal
            .IsPermanent.Should()
            .BeTrue($"no resend makes an oversized body fit, so the outbox must not retry it: {refusal.Exception}");
        refusal.IsBrokerUnreachable.Should().BeFalse("the broker answered the publish");

        // A publish reported as failed must also have left nothing behind: an oversized message the broker kept anyway
        // would reach the consumer, or break it, instead of the next message.
        var next = _CreateMessage(session.Destination, Guid.NewGuid().ToString("N"), "after-refusal"u8.ToArray());
        await session.PublishUntilSucceededAsync(next, TimeSpan.FromSeconds(30), AbortToken);
        var nextDelivery = await session.ReceiveAsync(TimeSpan.FromSeconds(30), AbortToken);
        nextDelivery.Message.Id.Should().Be(next.Id, "the refused message must not be delivered");
        await session.Consumer.CommitAsync(nextDelivery.SettlementValue, AbortToken);
        (await session.RemainsEmptyAsync(session.NoRedeliveryWindow, AbortToken))
            .Should()
            .BeTrue("a refused publish must not be delivered");
    }

    /// <summary>
    /// A message left unconsumed past its time-to-live is expired by the broker and never delivered, while a fresh one
    /// published afterwards is.
    /// </summary>
    [Fact]
    [Guarantee("MSG-ENV-03")]
    public virtual async Task should_not_deliver_a_message_that_expired_before_it_was_consumed()
    {
        RequireSupport(TransportConformanceScenario.MessageExpiry);

        var timeToLive = MessageTimeToLive;
        await using var session = await CreateSessionAsync(
            new TransportConformanceSessionOptions { TimeToLive = timeToLive },
            AbortToken
        );

        await _PublishAsync(session, "expires"u8.ToArray());
        await session.TimeProvider.Delay(timeToLive * 3, AbortToken);

        await session.StartAsync(cancellationToken: AbortToken);
        // The destination's time-to-live covers the fresh message too, so the consumer must take it within
        // MessageTimeToLive of this publish, or it expires and the receive below times out.
        var (fresh, delivery) = await _PublishAndReceiveAsync(session, "fresh"u8.ToArray());
        delivery.Message.Id.Should().Be(fresh.Id, "the expired message must not be delivered");
        await session.Consumer.CommitAsync(delivery.SettlementValue, AbortToken);
        (await session.RemainsEmptyAsync(session.NoRedeliveryWindow, AbortToken)).Should().BeTrue();
    }

    private static async Task<TransportMessage> _PublishAsync(
        TransportConsumerConformanceSession session,
        ReadOnlyMemory<byte> body,
        string? messageId = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null
    )
    {
        var message = _CreateMessage(
            session.Destination,
            messageId ?? Guid.NewGuid().ToString("N"),
            body,
            extraHeaders
        );
        (await session.PublishAsync(message, AbortToken)).Succeeded.Should().BeTrue();
        return message;
    }

    private static async Task<(
        TransportMessage Message,
        TransportConformanceDelivery Delivery
    )> _PublishAndReceiveAsync(
        TransportConsumerConformanceSession session,
        ReadOnlyMemory<byte> body,
        TimeSpan? receiveTimeout = null,
        string? messageId = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null
    )
    {
        var message = await _PublishAsync(session, body, messageId, extraHeaders);
        var delivery = await session.ReceiveAsync(receiveTimeout ?? TimeSpan.FromSeconds(10), AbortToken);
        return (message, delivery);
    }

    /// <summary>Polls <paramref name="condition"/> on the session clock until it holds, or fails with <paramref name="because"/>.</summary>
    private async Task _WaitUntilAsync(
        TransportConsumerConformanceSession session,
        Func<CancellationToken, ValueTask<bool>> condition,
        TimeSpan timeout,
        Func<string> because
    )
    {
        var startedAt = session.TimeProvider.GetTimestamp();
        while (!await condition(AbortToken))
        {
            if (session.TimeProvider.GetElapsedTime(startedAt) > timeout)
            {
                throw new TimeoutException($"Waited {timeout}: {because()}.");
            }

            await session.TimeProvider.Delay(TimeSpan.FromMilliseconds(100), AbortToken);
        }
    }

    private static void _RaiseTo(ref int peak, int value)
    {
        var observed = Volatile.Read(ref peak);
        while (value > observed)
        {
            var previous = Interlocked.CompareExchange(ref peak, value, observed);
            if (previous == observed)
            {
                return;
            }

            observed = previous;
        }
    }

    /// <summary>
    /// A body whose bytes cycle through ASCII letters and digits, so a truncated or shifted copy cannot pass for it. It
    /// stays ASCII because a provider whose broker carries text bodies, such as SQS, sends the body as UTF-8.
    /// </summary>
    private static byte[] _PatternBody(int length)
    {
        const string alphabet = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var body = new byte[length];
        for (var i = 0; i < body.Length; i++)
        {
            body[i] = (byte)alphabet[i % alphabet.Length];
        }

        return body;
    }

    private static TransportMessage _CreateMessage(
        string destination,
        string messageId,
        ReadOnlyMemory<byte> body,
        IReadOnlyDictionary<string, string>? extraHeaders = null
    )
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [MessagingHeaders.MessageId] = messageId,
            [MessagingHeaders.MessageName] = destination,
            [MessagingHeaders.Intent] = nameof(MessageLane.Queue),
            ["x-headless-conformance"] = "round-trip",
        };

        if (extraHeaders is not null)
        {
            foreach (var (name, value) in extraHeaders)
            {
                headers[name] = value;
            }
        }

        return new TransportMessage(headers, body);
    }
}
