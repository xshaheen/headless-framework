// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Collections.Frozen;
using Headless.DistributedLocks;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Processor;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests.Simulation;

/// <summary>A queue message the pipeline tests publish; its <see cref="Id"/> names it in the probe's records.</summary>
public sealed record PipelineOrder(string Id)
{
    public const string Name = "tests.pipeline.order";

    public static readonly SignalTopic<PipelineOrder> Topic = new(Name);
}

/// <summary>Hands every <see cref="PipelineOrder"/> to the test's <see cref="PipelineProbe"/>.</summary>
[QueueConsumer(Identity)]
public sealed class PipelineOrderConsumer(PipelineProbe probe, TimeProvider clock) : IConsume<PipelineOrder>
{
    public const string Identity = "tests.pipeline.orders";

    public async ValueTask<Result> ConsumeAsync(
        ConsumeContext<PipelineOrder> context,
        CancellationToken cancellationToken
    )
    {
        await probe.HandleAsync(context.Message.Id, clock.GetUtcNow(), cancellationToken);

        return Result.Success;
    }
}

/// <summary>
/// What a pipeline test observes from the outside: each handler attempt, each completed handler, and each
/// <c>OnTerminal</c> call, each one awaitable so a test waits on the effect instead of on time.
/// </summary>
public sealed class PipelineProbe
{
    private readonly ConcurrentDictionary<string, int> _attempts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _completions = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<TerminalMessageInfo> _exhausted = new();
    private readonly ConcurrentQueue<string> _timeline = new();
    private readonly Lock _gate = new();
    private readonly List<(Func<bool> Reached, TaskCompletionSource Signal)> _waiters = [];

    /// <summary>What the handler does on each attempt; it succeeds when the test sets nothing.</summary>
    public Func<string, int, CancellationToken, ValueTask> Behavior { get; set; } =
        static (_, _, _) => ValueTask.CompletedTask;

    /// <summary>Gets every <c>OnTerminal</c> call, oldest first.</summary>
    public IReadOnlyList<TerminalMessageInfo> Exhausted => [.. _exhausted];

    /// <summary>Gets each attempt and its outcome with the simulated time it started, oldest first, for a failure message.</summary>
    public IReadOnlyList<string> Timeline => [.. _timeline];

    /// <summary>Gets how many times the handler started for <paramref name="id"/>.</summary>
    public int Attempts(string id) => _attempts.GetValueOrDefault(id);

    /// <summary>Gets how many times the handler returned without throwing for <paramref name="id"/>.</summary>
    public int Completions(string id) => _completions.GetValueOrDefault(id);

    /// <summary>Completes once the handler has started <paramref name="count"/> times for <paramref name="id"/>.</summary>
    public Task WhenAttemptsAsync(string id, int count) => _When(() => Attempts(id) >= count);

    /// <summary>Completes once the handler has returned <paramref name="count"/> times for <paramref name="id"/>.</summary>
    public Task WhenCompletedAsync(string id, int count) => _When(() => Completions(id) >= count);

    /// <summary>Completes once <c>OnTerminal</c> has been called <paramref name="count"/> times.</summary>
    public Task WhenExhaustedAsync(int count) => _When(() => _exhausted.Count >= count);

    internal async ValueTask HandleAsync(string id, DateTimeOffset startedAt, CancellationToken cancellationToken)
    {
        var attempt = _attempts.AddOrUpdate(id, 1, static (_, count) => count + 1);
        _timeline.Enqueue($"{startedAt:HH:mm:ss.fff} attempt {attempt} of {id}");
        _Notify();

        try
        {
            await Behavior(id, attempt, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _timeline.Enqueue($"  attempt {attempt} of {id} threw {ex.GetType().Name}");
            throw;
        }

        _completions.AddOrUpdate(id, 1, static (_, count) => count + 1);
        _Notify();
    }

    internal Task RecordExhaustedAsync(TerminalMessageInfo info, CancellationToken _)
    {
        _timeline.Enqueue($"  OnTerminal for row {info.StorageId}");
        _exhausted.Enqueue(info);
        _Notify();
        return Task.CompletedTask;
    }

    private Task _When(Func<bool> reached)
    {
        lock (_gate)
        {
            if (reached())
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((reached, signal));
            return signal.Task;
        }
    }

    private void _Notify()
    {
        lock (_gate)
        {
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Reached())
                {
                    _waiters[i].Signal.TrySetResult();
                    _waiters.RemoveAt(i);
                }
            }
        }
    }
}

/// <summary>Counts the circuit changes the breaker reports, so a test waits for one instead of polling the breaker.</summary>
internal sealed class PipelineCircuitChanges : ICircuitStateObserver
{
    private readonly Lock _gate = new();
    private long _changes;
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets how many changes the breaker has reported so far.</summary>
    public long Mark
    {
        get
        {
            lock (_gate)
            {
                return _changes;
            }
        }
    }

    /// <summary>Completes once a change is reported after <paramref name="mark"/>.</summary>
    public Task WhenChangedAsync(long mark, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return _changes > mark ? Task.CompletedTask : _next.Task.WaitAsync(cancellationToken);
        }
    }

    public void OnCircuitChanged(string circuitKey)
    {
        TaskCompletionSource reached;
        lock (_gate)
        {
            _changes++;
            reached = _next;
            _next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        reached.TrySetResult();
    }
}

/// <summary>One event <see cref="RegisterEventLog"/> recorded.</summary>
internal sealed record RegisterEvent(DateTimeOffset At, string Name, string Message)
{
    public override string ToString() => $"{At:HH:mm:ss.fff} {Name}: {Message}";
}

/// <summary>
/// Records, at simulated time, the events that say who held a subscription's intake lease and what the transport check
/// found, so a failure message names the holder instead of leaving it to be inferred from broker events, and a test can
/// wait for the register to reach a point that raises no broker event.
/// </summary>
internal sealed class RegisterEventLog(TimeProvider clock) : ILoggerProvider, ILogger
{
    private static readonly FrozenSet<string> _Events = new[]
    {
        "SequentialIntakeAcquired",
        "SequentialIntakeLost",
        "SequentialIntakeAcquireFailed",
        "ConsumerTopologyMissing",
        "ConsumerClientStoppedListening",
        "TransportChecking",
        "TransportUnhealthy",
        "TransportHealthy",
        "LeaseMonitorStateChanged",
        "LeaseMonitorFaulted",
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly Lock _gate = new();
    private readonly List<RegisterEvent> _entries = [];

    private readonly List<(Func<IReadOnlyList<RegisterEvent>, bool> Reached, TaskCompletionSource Signal)> _waiters =
    [];

    /// <summary>Gets each recorded event, oldest first.</summary>
    public IReadOnlyList<RegisterEvent> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    /// <summary>Adds the log to <paramref name="services"/>, at the debug level its lease-monitor events need.</summary>
    public static void AddTo(IServiceCollection services)
    {
        services.AddSingleton<RegisterEventLog>();
        services.AddSingleton<ILoggerProvider>(static provider => provider.GetRequiredService<RegisterEventLog>());
        services.Configure<LoggerFilterOptions>(static options =>
            options.AddFilter<RegisterEventLog>(category: null, LogLevel.Debug)
        );
    }

    /// <summary>Completes once the events recorded so far, oldest first, satisfy <paramref name="reached"/>.</summary>
    public Task WhenAsync(Func<IReadOnlyList<RegisterEvent>, bool> reached)
    {
        lock (_gate)
        {
            if (reached(_entries))
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((reached, signal));
            return signal.Task;
        }
    }

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    )
    {
        if (eventId.Name is not { } name || !_Events.Contains(name))
        {
            return;
        }

        var entry = new RegisterEvent(clock.GetUtcNow(), name, formatter(state, exception));
        lock (_gate)
        {
            _entries.Add(entry);
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Reached(_entries))
                {
                    _waiters[i].Signal.TrySetResult();
                    _waiters.RemoveAt(i);
                }
            }
        }
    }

    public void Dispose() { }
}

/// <summary>Starts simulation hosts that run <see cref="PipelineOrderConsumer"/> through the real pipeline.</summary>
internal static class PipelineHosts
{
    /// <summary>How often retry pickup polls; fixed, so a test steps the clock by it and never skips a poll.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    /// <summary>Bounds an event-driven wait so a broken run fails instead of hanging; a passing test never waits it out.</summary>
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>The longest wait <see cref="StepShortWaitsUntilAsync"/> steps to: back-offs and redelivery delays fit.</summary>
    public static readonly TimeSpan ShortWait = TimeSpan.FromSeconds(10);

    /// <summary>The type name of the state a distributed-lock lease monitor's loss-deadline timer carries.</summary>
    public const string LeaseDeadlineState = "Headless.DistributedLocks.LeaseMonitor+DeadlineTimerState";

    /// <summary>The type name of the state a distributed-lock lease monitor's renewal-cadence timer carries.</summary>
    public const string LeaseCadenceState = "Headless.DistributedLocks.LeaseMonitor+CadenceTimerState";

    // Far more steps than any scenario's back-offs need, so only a run that is going nowhere reaches it.
    private const int _MaxSteps = 500;

    // How far short of a lease's loss deadline AdvanceAsync stops, to wait there for the renewal that moves it.
    private static readonly TimeSpan _ShortOfLossDeadline = TimeSpan.FromMilliseconds(1);

    /// <summary>Sets retry pickup to poll far less often than <see cref="ShortWait"/>, for a test that steps short waits.</summary>
    public static void QuietRetryPickup(MessagingSetupBuilder setup)
    {
        var quietInterval = TimeSpan.FromMinutes(10);
        setup.Options.RetryProcessor.BaseInterval = quietInterval;
        setup.Options.RetryProcessor.StartupDelayOverride = quietInterval;
    }

    public static Task<SimulationHost> StartAsync(
        PipelineProbe probe,
        CancellationToken cancellationToken,
        Action<MessagingSetupBuilder>? configure = null,
        SimulatedBroker? broker = null,
        Action<IServiceCollection>? configureServices = null,
        Action<IMessageContractBuilder<PipelineOrder>>? contract = null
    )
    {
        return SimulationHost.StartAsync(
            setup => _Configure(setup, probe, configure),
            services => _ConfigureServices(services, probe, configureServices, contract),
            broker,
            cancellationToken
        );
    }

    private static void _Configure(
        MessagingSetupBuilder setup,
        PipelineProbe probe,
        Action<MessagingSetupBuilder>? configure
    )
    {
        setup.AddConsumer<PipelineOrderConsumer>();
        setup.Options.RetryProcessor.AdaptivePolling = false;
        setup.Options.RetryProcessor.BaseInterval = PollInterval;
        setup.Options.RetryPolicy.OnTerminal = probe.RecordExhaustedAsync;
        configure?.Invoke(setup);
    }

    private static void _ConfigureServices(
        IServiceCollection services,
        PipelineProbe probe,
        Action<IServiceCollection>? configureServices,
        Action<IMessageContractBuilder<PipelineOrder>>? contract = null
    )
    {
        services.AddSingleton(probe);
        RegisterEventLog.AddTo(services);
        services.AddSingleton<PipelineCircuitChanges>();
        services.AddSingleton<ICircuitStateObserver>(static provider =>
            provider.GetRequiredService<PipelineCircuitChanges>()
        );
        // A message has one contract per host, so a test that needs route settings passes them here instead of
        // declaring the message a second time.
        services.ConfigureMessaging(messaging =>
        {
            var builder = messaging.Message(PipelineOrder.Topic, MessageLanes.Both);
            contract?.Invoke(builder);
        });
        configureServices?.Invoke(services);
    }

    public static Task EnqueueAsync(this SimulationHost host, string id, CancellationToken cancellationToken) =>
        host.EnqueueAsync(id, options: null, cancellationToken);

    /// <summary>Starts a host in place of <paramref name="previous"/>, on its broker and store, with the same consumer.</summary>
    public static Task<SimulationHost> RestartAsync(
        SimulationHost previous,
        PipelineProbe probe,
        CancellationToken cancellationToken,
        Action<MessagingSetupBuilder>? configure = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        return SimulationHost.RestartAsync(
            previous,
            setup => _Configure(setup, probe, configure),
            services => _ConfigureServices(services, probe, configureServices),
            cancellationToken
        );
    }

    /// <summary>
    /// Starts a second host beside <paramref name="running"/>, on its broker and store, with the same consumer; dispose
    /// it first.
    /// </summary>
    public static Task<SimulationHost> StartBesideAsync(
        SimulationHost running,
        PipelineProbe probe,
        CancellationToken cancellationToken,
        Action<MessagingSetupBuilder>? configure = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        return SimulationHost.StartBesideAsync(
            running,
            setup => _Configure(setup, probe, configure),
            services => _ConfigureServices(services, probe, configureServices),
            cancellationToken
        );
    }

    /// <summary>
    /// Stops the host gracefully, moving the clock past each wait shutdown arms (its drain and close bounds) until it
    /// finishes; waits armed before the stop began are left alone.
    /// </summary>
    /// <remarks>
    /// The clock moves as soon as the stop is still running and a wait armed since it began is pending, without waiting
    /// for the stop's own work to run first. So a stop that needs no simulated time but is slow in wall time is cut
    /// short at its bounds, and a host with a delivery still waiting for its rate-limit permit or behind its key keeps
    /// re-arming that row's keeper tick until the stop's cancellation reaches the delivery. Stop such a host with
    /// <see cref="SimulationHost.StopAsync"/>, which moves no time and fails fast when the stop does wait on the clock.
    /// </remarks>
    public static async Task ShutDownAsync(this SimulationHost host, CancellationToken cancellationToken)
    {
        var mark = host.Clock.WaitMark;
        await host.FinishShutdownAsync(host.StopAsync(cancellationToken), mark, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Drives a shutdown that began at <paramref name="mark"/> to its end, then waits, without moving time, until every
    /// attempt the stop cancelled has ended; see <see cref="ShutDownAsync"/>.
    /// </summary>
    /// <remarks>
    /// A stop that reaches its bound returns while an attempt it cancelled may still be running: the cancellation
    /// reaches the handler on a thread-pool continuation, which a busy pool runs late. Until it does, the attempt keeps
    /// renewing its lease on the clock, so a test that moved the clock next, through this host or one started on its
    /// store, would see the row held long after the stop the real clock would have let it go at.
    /// </remarks>
    public static async Task FinishShutdownAsync(
        this SimulationHost host,
        Task stopping,
        long mark,
        CancellationToken cancellationToken
    )
    {
        // No wait of the stop is longer than this. A longer one belongs to an attempt still running, such as the next
        // renewal of its lease: moving to it only makes the attempt renew and arm another, while the stop needs no time.
        var longestWait = host.Services.GetRequiredService<IOptions<MessagingOptions>>().Value.ShutdownTimeout;

        for (var step = 0; !stopping.IsCompleted; step++)
        {
            if (step == _MaxSteps)
            {
                throw new TimeoutException($"Shutdown did not finish after {step} steps.");
            }

            var armed = host.Clock.WaitMark;
            var nearest = host.Clock.PendingWaitsArmedSince(mark).FirstOrDefault(static due => due > TimeSpan.Zero);
            if (nearest > TimeSpan.Zero && nearest <= longestWait)
            {
                await host.AdvanceAsync(nearest, cancellationToken).ConfigureAwait(false);
                continue;
            }

            await host.WithinBoundAsync(
                    Task.WhenAny(stopping, host.Clock.WhenWaitArmedAsync(armed, cancellationToken)),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        await stopping.ConfigureAwait(false);

        var dispatcher = (Dispatcher)host.Services.GetRequiredService<IDispatcher>();
        await host.WithinBoundAsync(dispatcher.WhenStopCompletedAsync(), cancellationToken).ConfigureAwait(false);
    }

    public static async Task EnqueueAsync(
        this SimulationHost host,
        string id,
        QueueOptions? options,
        CancellationToken cancellationToken
    )
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<IQueue>()
            .EnqueueAsync(PipelineOrder.Topic, new PipelineOrder(id), options, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Moves the clock to each short wait in turn until <paramref name="effect"/> happens: a wait due within
    /// <see cref="ShortWait"/>, such as an admission back-off or a broker's redelivery delay. Between steps it waits,
    /// without moving time, for the next short wait to be armed, which the pipeline does only once the work the last
    /// step released has run as far as its next wait.
    /// </summary>
    /// <remarks>
    /// Only a host whose polling loops wait longer than <see cref="ShortWait"/> can be stepped this way, so its own
    /// polls are never mistaken for the work in flight; start it with <see cref="QuietRetryPickup"/>. Start stepping
    /// only once the pipeline waits on time.
    /// </remarks>
    public static async Task StepShortWaitsUntilAsync(
        this SimulationHost host,
        Task effect,
        CancellationToken cancellationToken
    )
    {
        for (var step = 0; !effect.IsCompleted; step++)
        {
            if (step == _MaxSteps)
            {
                throw new TimeoutException(
                    $"The awaited effect did not happen after {step} steps.{Environment.NewLine}"
                        + await host.DescribeAsync(cancellationToken).ConfigureAwait(false)
                );
            }

            var mark = host.Clock.WaitMark;
            var nearest = host.Clock.PendingWaitsArmedSince(0).FirstOrDefault(static due => due > TimeSpan.Zero);
            if (nearest > TimeSpan.Zero && nearest <= ShortWait)
            {
                await host.AdvanceAsync(nearest, cancellationToken).ConfigureAwait(false);
                continue;
            }

            await host.WithinBoundAsync(
                    Task.WhenAny(effect, host.Clock.WhenWaitArmedAsync(mark, cancellationToken)),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        await effect.ConfigureAwait(false);
    }

    /// <summary>
    /// Waits, without moving time, until <paramref name="reached"/> holds about the broker, checking it after each broker
    /// change.
    /// </summary>
    public static async Task WaitUntilAsync(
        this SimulationHost host,
        Func<bool> reached,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            var seen = host.Broker.Events.Count;
            if (reached())
            {
                return;
            }

            await host.WithinBoundAsync(
                    host.Broker.WaitForEventsAsync(static _ => true, seen + 1, cancellationToken),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    /// <summary>Waits, without moving time, until <paramref name="count"/> calls of <paramref name="operation"/> finished.</summary>
    public static async Task WaitForCallsAsync(
        this SimulationHost host,
        StorageOperation operation,
        int count,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            var mark = host.Storage.CallMark;
            if (host.Storage.CallsFinished(operation) >= count)
            {
                return;
            }

            await host.WithinBoundAsync(host.Storage.WhenCallFinishedAsync(mark, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Gets the circuit of <see cref="PipelineOrderConsumer"/>, which every pipeline host registers.</summary>
    public static CircuitBreakerSnapshot ConsumerCircuit(this SimulationHost host)
    {
        return host.GetRequiredService<ICircuitBreakerMonitor>()
            .GetSnapshot(MessageLane.Queue, PipelineOrderConsumer.Identity)
            ?? throw new InvalidOperationException($"{PipelineOrderConsumer.Identity} has no circuit.");
    }

    /// <summary>
    /// Waits, without moving time, until the circuit of <see cref="PipelineOrderConsumer"/> matches
    /// <paramref name="predicate"/>, checking it after each change the breaker reports.
    /// </summary>
    /// <remarks>
    /// A stored outcome is not the breaker's: the pipeline writes the row first and reports the attempt to the breaker
    /// after, so a test that asserts the circuit after a row waits for it here.
    /// </remarks>
    public static async Task<CircuitBreakerSnapshot> WaitForConsumerCircuitAsync(
        this SimulationHost host,
        Func<CircuitBreakerSnapshot, bool> predicate,
        CancellationToken cancellationToken
    )
    {
        var changes = host.GetRequiredService<PipelineCircuitChanges>();
        while (true)
        {
            var mark = changes.Mark;
            var circuit = host.ConsumerCircuit();
            if (predicate(circuit))
            {
                return circuit;
            }

            await host.WithinBoundAsync(changes.WhenChangedAsync(mark, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Waits, without moving time, until a wait due within <paramref name="due"/> is armed after <paramref name="mark"/>.</summary>
    public static Task WhenWaitArmedAsync(
        this SimulationHost host,
        long mark,
        TimeSpan due,
        CancellationToken cancellationToken
    ) => host.WhenWaitArmedAsync(mark, pending => pending > TimeSpan.Zero && pending <= due, cancellationToken);

    /// <summary>Waits, without moving time, until a wait armed after <paramref name="mark"/> is due as <paramref name="match"/> says.</summary>
    public static async Task WhenWaitArmedAsync(
        this SimulationHost host,
        long mark,
        Func<TimeSpan, bool> match,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            var next = host.Clock.WaitMark;
            if (host.Clock.PendingWaitsArmedSince(mark).Any(match))
            {
                return;
            }

            await host.WithinBoundAsync(host.Clock.WhenWaitArmedAsync(next, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Moves the clock <paramref name="advance"/> once retry pickup is parked, then waits, without moving time, until
    /// the pickup that advance released has claimed due rows and run every attempt it claimed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A pickup runs its claim and its attempts after the advance returns, on other threads, so time must not move again
    /// until it finishes: a later poll would find the pickup still running and skip it, and a long run of steps could
    /// outrun the attempt's lease. Waiting on the pickup itself keeps every step at rest without waiting real time. The
    /// advance itself holds for the renewals of the leases the host holds; see <see cref="AdvanceAsync"/>.
    /// </para>
    /// <para>
    /// A pickup hands each received retry to its consumer's retry queue and returns, so the wait also covers those retries
    /// until they finish and write their outcomes. A test whose handler is held open passes
    /// <paramref name="awaitHandedOffWork"/> as <see langword="false"/> and waits on what it needs. A sequential
    /// consumer's row goes to its sequencer instead, which this wait does not cover; see
    /// <see cref="RunRetryPickupsUntilAsync"/>. It must not: a test that holds a sequencer's success write on the simulated
    /// clock can move the clock only after this returns. A published row that never failed is the exception too: its pickup hands it
    /// to the publish channel, so wait on the send itself.
    /// </para>
    /// </remarks>
    /// <param name="host">The host whose retry pickup runs.</param>
    /// <param name="advance">How far to move the clock once the pickup is parked.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <param name="claim">
    /// The claim the released pickup must finish: received rows by default, or
    /// <see cref="StorageOperation.GetPublishedMessagesOfNeedRetry"/> for the outbox relay.
    /// </param>
    /// <param name="awaitHandedOffWork">Whether to wait for the retries the pickup handed to retry queues to finish.</param>
    public static async Task RunRetryPickupAsync(
        this SimulationHost host,
        TimeSpan advance,
        CancellationToken cancellationToken,
        StorageOperation claim = StorageOperation.GetReceivedMessagesOfNeedRetry,
        bool awaitHandedOffWork = true
    )
    {
        await host.WhenRetryPickupParkedAsync(cancellationToken).ConfigureAwait(false);

        var claims = host.Storage.CallsFinished(claim);
        await host.AdvanceAsync(advance, cancellationToken).ConfigureAwait(false);

        // The mark is read before the count, so a claim finishing between the two still ends the wait.
        while (true)
        {
            var mark = host.Storage.CallMark;
            if (host.Storage.CallsFinished(claim) != claims)
            {
                break;
            }

            await host.WithinBoundAsync(host.Storage.WhenCallFinishedAsync(mark, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }

        await host.WhenRetryPickupParkedAsync(cancellationToken).ConfigureAwait(false);

        if (awaitHandedOffWork)
        {
            var dispatcher = (Dispatcher)host.Services.GetRequiredService<IDispatcher>();
            await host.WithinBoundAsync(dispatcher.WhenRetryQueuesIdleAsync(), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs one retry pickup per poll interval until <paramref name="effect"/> completes, at most
    /// <paramref name="polls"/> times. A pickup hands a sequential consumer's row to its sequencer and returns, so each
    /// poll also waits for the handed-over rows to finish before the clock moves again.
    /// </summary>
    public static async Task RunRetryPickupsUntilAsync(
        this SimulationHost host,
        Task effect,
        int polls,
        CancellationToken cancellationToken
    )
    {
        var dispatcher = (Dispatcher)host.Services.GetRequiredService<IDispatcher>();

        for (var poll = 0; poll < polls && !effect.IsCompleted; poll++)
        {
            await host.RunRetryPickupAsync(PollInterval, cancellationToken).ConfigureAwait(false);
            await host.WithinBoundAsync(dispatcher.WhenSequencedWorkIdleAsync(), cancellationToken)
                .ConfigureAwait(false);
        }

        await host.WithinBoundAsync(effect, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs one retry pickup per poll interval for <paramref name="duration"/>, each one to completion.</summary>
    public static async Task RunForAsync(
        this SimulationHost host,
        TimeSpan duration,
        CancellationToken cancellationToken
    )
    {
        var until = host.Clock.GetUtcNow() + duration;

        while (host.Clock.GetUtcNow() < until)
        {
            await host.RunRetryPickupAsync(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Moves the clock <paramref name="delta"/> as real time would pass for the leases the host holds: it does not move
    /// while a lease's renewal is owed, and it stops just short of each loss deadline it would reach until the renewal
    /// moves that deadline.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A lease monitor renews on a thread-pool continuation after its cadence fires, and arms its next cadence on that
    /// thread once the renewal lands, while its loss deadline is a timer that fires inline on the thread that advances
    /// the clock. The renewal, and the next cadence, queue behind the continuations of whoever drives the clock, so steps
    /// taken back to back can reach the deadline with the renewal still owed, or move the clock past the point the next
    /// cadence counts from, and a 30-second auto-extended lease is lost at 27 seconds. Production runs on the real
    /// clock, which cannot jump past a renewal that is ready to run, so the loss would be the simulation's alone.
    /// </para>
    /// <para>
    /// So each step first waits, without moving time, until every lease has its next renewal scheduled: a cadence timer
    /// of that lease's own monitor, due before its loss deadline. An advance that would reach a loss
    /// deadline stops just short of it, which fires the cadence the renewal comes from, and waits there for the renewal
    /// to move the deadline. An advance of any length therefore keeps a lease whose store accepts its renewals, even one
    /// longer than the 17 seconds between a 30-second lease's first renewal and its loss deadline.
    /// </para>
    /// <para>
    /// Only the deadline is held: the renewal may land on any step before it, so a test must not assert when a lease
    /// renews. A lease whose monitor stops renewing while its deadline stands, because its store reported it lost or
    /// never answers, holds the clock until <see cref="WithinBoundAsync"/> fails the test with the timers it waits on;
    /// move such a host's clock with <see cref="SimulationHost.Advance"/>.
    /// </para>
    /// </remarks>
    public static async Task AdvanceAsync(this SimulationHost host, TimeSpan delta, CancellationToken cancellationToken)
    {
        var target = host.Clock.GetUtcNow() + delta;

        while (true)
        {
            await host.WithinBoundAsync(
                    host.Clock.WhenTimersAsync(_LeaseRenewalsScheduled, cancellationToken),
                    cancellationToken
                )
                .ConfigureAwait(false);

            var now = host.Clock.GetUtcNow();
            var stopAt = target;
            foreach (var timer in host.Clock.PendingTimers())
            {
                if (_IsLeaseLossDeadline(timer.State) && timer.DueAt - _ShortOfLossDeadline < stopAt)
                {
                    stopAt = timer.DueAt - _ShortOfLossDeadline;
                }
            }

            // A step of zero fires only what is already due, as an advance of zero does; the next pass holds it.
            host.Advance(stopAt > now ? stopAt - now : TimeSpan.Zero);

            if (stopAt >= target)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Whether every lease's next renewal is scheduled: its loss deadline is not within the stop just short of it, and a
    /// cadence timer of the same monitor falls due before it. Another lease's cadence never counts, so one lease cannot
    /// stand in for another whose renewal is unscheduled.
    /// </summary>
    private static bool _LeaseRenewalsScheduled(DateTimeOffset now, IReadOnlyList<PendingTimer> timers)
    {
        foreach (var deadline in timers)
        {
            if (!_IsLeaseLossDeadline(deadline.State))
            {
                continue;
            }

            // At the stop: the cadence fired on the way here, so the renewal is owed whatever else is pending.
            if (deadline.DueAt - now <= _ShortOfLossDeadline)
            {
                return false;
            }

            var lease = _LeaseMonitorOf(deadline.State);
            var cadenceArmed = timers.Any(cadence =>
                _IsLeaseCadence(cadence.State)
                && ReferenceEquals(_LeaseMonitorOf(cadence.State), lease)
                && cadence.DueAt < deadline.DueAt
            );

            if (!cadenceArmed)
            {
                return false;
            }
        }

        return true;
    }

    // A lease monitor's loss deadline and its cadence are the only timers created with these states, and both states
    // carry the same Monitor reference. The monitor is internal to the distributed-lock package, so the states are
    // matched by name and the reference is read by reflection. LeaseRenewalStepTests fails if either name stops matching.
    private static bool _IsLeaseLossDeadline(object? state) =>
        string.Equals(state?.GetType().FullName, LeaseDeadlineState, StringComparison.Ordinal);

    private static bool _IsLeaseCadence(object? state) =>
        string.Equals(state?.GetType().FullName, LeaseCadenceState, StringComparison.Ordinal);

    private static object? _LeaseMonitorOf(object? state) => state?.GetType().GetProperty("Monitor")?.GetValue(state);

    /// <summary>
    /// Completes once retry pickup is at rest: no quadrant is picking up, and its next poll is armed. A poll is never
    /// further away than one interval, so a pending wait that close is that poll.
    /// </summary>
    public static async Task WhenRetryPickupParkedAsync(this SimulationHost host, CancellationToken cancellationToken)
    {
        var retry = host.Services.GetRequiredService<MessageNeedToRetryProcessor>();

        while (true)
        {
            var mark = host.Clock.WaitMark;
            foreach (var direction in (MessageType[])[MessageType.Publish, MessageType.Subscribe])
            {
                foreach (var lane in (MessageLane[])[MessageLane.Bus, MessageLane.Queue])
                {
                    await host.WithinBoundAsync(
                            retry.WaitForQuadrantIdleForTestAsync(direction, lane),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }
            }

            if (host.Clock.PendingWaitsArmedSince(0).Any(due => due > TimeSpan.Zero && due <= PollInterval))
            {
                return;
            }

            await host.WithinBoundAsync(host.Clock.WhenWaitArmedAsync(mark, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits, without moving time, until the received row of <see cref="PipelineOrder"/> matches
    /// <paramref name="predicate"/>. Rows change only through the store, so it reads them again after each store call.
    /// </summary>
    public static async Task<MessageView> WaitForRowAsync(
        this SimulationHost host,
        Func<MessageView, bool> predicate,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            var mark = host.Storage.CallMark;
            var rows = await host.ReceivedRowsAsync(cancellationToken).ConfigureAwait(false);
            if (rows.FirstOrDefault(predicate) is { } row)
            {
                return row;
            }

            await host.WithinBoundAsync(host.Storage.WhenCallFinishedAsync(mark, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits, without moving time, until every received row of <see cref="PipelineOrder"/> matches
    /// <paramref name="predicate"/>. Rows change only through the store, so it reads them again after each store call.
    /// </summary>
    /// <remarks>
    /// A handler returning is not its row finishing: the pipeline writes the outcome after the handler, on its own task,
    /// so a test that asserts a stored outcome waits for it here rather than on the handler.
    /// </remarks>
    public static async Task WaitForEveryRowAsync(
        this SimulationHost host,
        Func<MessageView, bool> predicate,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            var mark = host.Storage.CallMark;
            var rows = await host.ReceivedRowsAsync(cancellationToken).ConfigureAwait(false);
            if (rows.Count > 0 && rows.All(predicate))
            {
                return;
            }

            await host.WithinBoundAsync(host.Storage.WhenCallFinishedAsync(mark, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Awaits <paramref name="effect"/> within <see cref="Bound"/>, failing with the stored rows and the broker's record,
    /// which is what a reader needs to see where the run stopped.
    /// </summary>
    public static async Task WithinBoundAsync(
        this SimulationHost host,
        Task effect,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await effect.WaitAsync(Bound, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"The awaited effect did not happen.{Environment.NewLine}"
                    + await host.DescribeAsync(cancellationToken).ConfigureAwait(false),
                ex
            );
        }
    }

    /// <summary>
    /// Describes the host's received rows, the broker's record, the messaging locks held, and the register's lease and
    /// transport-check events, for a failure message.
    /// </summary>
    public static async Task<string> DescribeAsync(this SimulationHost host, CancellationToken cancellationToken)
    {
        var received = await host.ReceivedRowsAsync(cancellationToken).ConfigureAwait(false);
        var published = await host.PublishedRowsAsync(cancellationToken).ConfigureAwait(false);
        var locks = host.Services.GetKeyedService<IDistributedLock>(MessagingKeys.LockProvider) is { } lockProvider
            ? await lockProvider.ListActiveLocksAsync(cancellationToken).ConfigureAwait(false)
            : [];
        var events = host.Services.GetService<RegisterEventLog>()?.Entries ?? [];
        var lines = received
            .Select(row => ("received", row))
            .Concat(published.Select(row => ("published", row)))
            .Select(entry =>
                $"  {entry.Item1} row {entry.row.StorageId}: {entry.row.StatusName}, retries {entry.row.Retries}, "
                + $"next retry {entry.row.NextRetryAt}, locked until {entry.row.LockedUntil}"
            )
            .Concat(
                host.Broker.Events.Select(e =>
                    $"  broker {e.At:HH:mm:ss.fff} {e.Kind} {e.Subscription} {e.MessageId} #{e.DeliveryCount}"
                )
            )
            .Concat(locks.Select(l => $"  lock {l.Resource} held by {l.LeaseId}, expires in {l.TimeToLive}"))
            .Concat(events.Select(entry => $"  log {entry}"));

        var pending = string.Join(", ", host.Clock.PendingWaitsArmedSince(0));
        var timeline = host.Services.GetService<PipelineProbe>()?.Timeline ?? [];
        var now = host.Clock.GetUtcNow();

        // Whose each timer is, by the state its creator passed, so a hold that waits on a timer names it.
        var timers = host
            .Clock.PendingTimers()
            .Select(timer =>
                $"  timer due in {timer.DueAt - now} (armed #{timer.ArmedAt}): {timer.State?.GetType().Name ?? "no state"}"
            );
        var calls = Enum.GetValues<StorageOperation>()
            .Select(operation => (operation, count: host.Storage.CallsFinished(operation)))
            .Where(static entry => entry.count > 0)
            .Select(static entry => $"{entry.operation} x{entry.count}");

        return $"Simulated now {now:HH:mm:ss.fff}; pending waits due in {pending}."
            + $"{Environment.NewLine}  store calls finished: {string.Join(", ", calls)}"
            + $"{Environment.NewLine}{string.Join(Environment.NewLine, timeline.Select(entry => $"  handler {entry}").Concat(lines).Concat(timers))}";
    }

    /// <summary>Returns the received rows of <see cref="PipelineOrder"/>.</summary>
    public static Task<IReadOnlyList<MessageView>> ReceivedRowsAsync(
        this SimulationHost host,
        CancellationToken cancellationToken
    ) => host.RowsAsync(MessageType.Subscribe, cancellationToken);

    /// <summary>Returns the published rows of <see cref="PipelineOrder"/>.</summary>
    public static Task<IReadOnlyList<MessageView>> PublishedRowsAsync(
        this SimulationHost host,
        CancellationToken cancellationToken
    ) => host.RowsAsync(MessageType.Publish, cancellationToken);

    /// <summary>Waits, without moving time, until a published row of <see cref="PipelineOrder"/> matches <paramref name="predicate"/>.</summary>
    public static async Task<MessageView> WaitForPublishedRowAsync(
        this SimulationHost host,
        Func<MessageView, bool> predicate,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            var mark = host.Storage.CallMark;
            var rows = await host.PublishedRowsAsync(cancellationToken).ConfigureAwait(false);
            if (rows.FirstOrDefault(predicate) is { } row)
            {
                return row;
            }

            await host.WithinBoundAsync(host.Storage.WhenCallFinishedAsync(mark, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task<IReadOnlyList<MessageView>> RowsAsync(
        this SimulationHost host,
        MessageType messageType,
        CancellationToken cancellationToken
    )
    {
        var page = await host
            .Storage.GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = messageType,
                    Name = PipelineOrder.Name,
                    CurrentPage = 0,
                    PageSize = 100,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return page.Items;
    }
}
