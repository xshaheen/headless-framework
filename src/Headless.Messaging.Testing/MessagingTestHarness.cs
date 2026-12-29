// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Messaging.InMemory;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Messaging.Storage.InMemory;
using Headless.Messaging.Testing.Internal;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Testing;

/// <summary>
/// A fully isolated in-memory test harness for the Headless Messaging pipeline.
/// Intercepts all published and consumed messages so tests can assert on them without
/// relying on timing-sensitive polling or external infrastructure.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Typical usage:</strong>
/// <code>
/// await using var harness = await MessagingTestHarness.CreateAsync(services =>
/// {
///     services.AddHeadlessMessaging(setup =>
///     {
///         setup.AddModule&lt;OrdersModule&gt;();
///     });
/// });
///
/// await harness.Publisher.PublishAsync(MyTopics.Changed, new MyMessage { ... });
/// var recorded = await harness.WaitForConsumedAsync&lt;MyMessage&gt;();
/// </code>
/// </para>
/// <para>
/// The harness keeps the production delivery default, so a plain publish is store-first: the row is durable
/// when <c>PublishAsync</c> returns and the transport send, the <see cref="Published"/> observation, and
/// consumption follow on dispatcher threads. Assert through the <c>WaitFor*</c> methods; for any one message the
/// <see cref="Published"/> observation is recorded before its <see cref="Consumed"/> or <see cref="Faulted"/> one,
/// so the collections are safe to read once the matching wait returns. When a harness is shared across tests call
/// <see cref="ResetAsync(MessagingHarnessResetOptions, CancellationToken)"/> between them — it waits for that in-flight
/// tail before clearing.
/// <see cref="RunInUnitOfWorkAsync(Func{IServiceProvider, IUnitOfWork, Task})"/> opens a scoped unit of work and
/// hands it to the delegate, so a test can exercise an enlisted publish against a live commit or rollback.
/// </para>
/// </remarks>
public sealed class MessagingTestHarness : IAsyncDisposable
{
    /// <summary>Default timeout for <c>WaitFor*</c> methods when no explicit timeout is provided.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly MessageObservationStore _store;
    private readonly bool _ownsSp;

    // Owned by the harness, not by ServiceProvider: the convenience accessors below resolve through this
    // dedicated scope so that genuinely scoped services reached via GetRequiredService are disposed with the
    // harness rather than living on the root provider.
    // Disposed with the harness regardless of who owns ServiceProvider.
    private readonly AsyncServiceScope _harnessScope;

    private MessagingTestHarness(IServiceProvider sp, MessageObservationStore store, bool ownsSp)
    {
        ServiceProvider = sp;
        _store = store;
        _ownsSp = ownsSp;
        _harnessScope = sp.CreateAsyncScope();
    }

    // -------------------------------------------------------------------------
    // Factory
    // -------------------------------------------------------------------------

    /// <summary>Creates a fully isolated in-memory messaging test harness.</summary>
    /// <param name="configure">
    /// Delegate to configure the service collection.
    /// Call <c>services.AddHeadlessMessaging(…)</c> inside this delegate
    /// to register consumers and set messaging options.
    /// </param>
    /// <param name="cancellationToken">Cancellation token for bootstrap.</param>
    /// <returns>A started <see cref="MessagingTestHarness"/> ready for assertions.</returns>
    public static async Task<MessagingTestHarness> CreateAsync(
        Action<IServiceCollection> configure,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(configure);

        var services = new ServiceCollection();

        services.AddLogging();

        // Let the caller register AddHeadlessMessaging + consumers
        configure(services);

        // Shared setup: observation store, decorators, options
        ConfigureServices(services);

        // ValidateScopes mirrors what a host does in Development, so a scoped dependency captured by a singleton
        // — in the harness or in caller code — fails fast here rather than silently resolving against the root
        // provider and outliving the scope it was meant to belong to.
        var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        IBootstrapper? bootstrapper = null;
        try
        {
            // Bootstrap without hosted-service infrastructure
            bootstrapper = sp.GetRequiredService<IBootstrapper>();
            await bootstrapper.BootstrapAsync(cancellationToken).ConfigureAwait(false);

            var store = sp.GetRequiredService<MessageObservationStore>();

            return new MessagingTestHarness(sp, store, ownsSp: true);
        }
        catch (Exception bootstrapException)
        {
            List<Exception>? cleanupExceptions = null;

            if (bootstrapper is not null)
            {
                try
                {
                    await bootstrapper.DisposeAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (Exception disposeException)
                {
                    cleanupExceptions ??= [bootstrapException];
                    cleanupExceptions.Add(disposeException);
                }
            }

            try
            {
                await sp.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception disposeException)
            {
                cleanupExceptions ??= [bootstrapException];
                cleanupExceptions.Add(disposeException);
            }

            if (cleanupExceptions is not null)
            {
                throw new AggregateException(cleanupExceptions);
            }

            throw;
        }
    }

    // -------------------------------------------------------------------------
    // DI registration (for hosted scenarios — WebApplicationFactory, IHost, etc.)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Registers the messaging test harness recording infrastructure into an existing
    /// <see cref="IServiceCollection"/>. Called by the
    /// <see cref="MessagingTestHarnessExtensions.AddMessagingTestHarness"/> extension method.
    /// </summary>
    internal static void ConfigureServices(IServiceCollection services)
    {
        // Idempotency guard — safe to call multiple times (e.g., integration test setup)
        if (IsRegistered(services))
        {
            return;
        }

        // Checked before the marker goes in, so a rejected collection is not left looking already configured.
        _EnsureInMemoryInfrastructure(services);

        services.AddSingleton<TestHarnessMarkerService>();
        services.AddMessagingStorageInspector();

        // Disable parallelism for deterministic single-threaded test execution
        services.Configure<MessagingOptions>(opt =>
        {
            opt.EnablePublishParallelSend = false;
            opt.EnableSubscriberParallelExecute = false;
        });

        var store = new MessageObservationStore();
        services.AddSingleton(store);

        var busRecorded = _DecorateBusTransport(services, store);
        var queueRecorded = _DecorateQueueTransport(services, store);
        _DecoratePipeline(services, store, awaitPublishedRecord: busRecorded || queueRecorded);
        _DecorateBatchPipeline(services, store, awaitPublishedRecord: busRecorded || queueRecorded);
        _DecorateOnTerminal(services, store);
        _RegisterStorageObserver(services, store);

        // Registered with the rest of the harness, before the host runs, so the rows a host stores while it starts
        // (seeders, startup publishes) count as its own when a reset is scoped to this host.
        var hostWork = new HostStorageWork();
        services.AddSingleton(hostWork);
        services.AddSingleton<IMessageWorkObserver>(hostWork);
        services.AddSingleton<IMessageStateObserver>(hostWork);

        // Register the harness itself — does NOT own the ServiceProvider.
        services.AddSingleton(sp => new MessagingTestHarness(sp, store, ownsSp: false));
    }

    // -------------------------------------------------------------------------
    // Observable collections (snapshots)
    // -------------------------------------------------------------------------

    /// <summary>Gets a snapshot of all messages that were sent to the transport.</summary>
    public IReadOnlyCollection<RecordedMessage> Published => _store.Published;

    /// <summary>Gets a snapshot of all messages that were consumed successfully.</summary>
    public IReadOnlyCollection<RecordedMessage> Consumed => _store.Consumed;

    /// <summary>Gets a snapshot of all messages whose consumer threw an unhandled exception.</summary>
    public IReadOnlyCollection<RecordedMessage> Faulted => _store.Faulted;

    /// <summary>
    /// Gets a snapshot of all stored messages the framework gave up on: it invoked <c>RetryPolicy.OnTerminal</c>
    /// because the retry budget was spent, a permanent failure ended the message (a fail rule, the built-in permanent
    /// set, an undeserializable payload, an unregistered consumer, or poison on arrival), its delivery deadline
    /// passed, or no transport serves its lane.
    /// Observed BEFORE the user-supplied callback runs.
    /// </summary>
    public IReadOnlyCollection<RecordedMessage> Terminal => _store.Terminal;

    /// <summary>Gets a snapshot of all outbox storage state transitions observed after persistence committed.</summary>
    public IReadOnlyCollection<RecordedStorageTransition> OutboxTransitions => _store.OutboxTransitions;

    /// <summary>Gets a snapshot of all inbox storage state transitions observed after persistence committed.</summary>
    public IReadOnlyCollection<RecordedStorageTransition> InboxTransitions => _store.InboxTransitions;

    // -------------------------------------------------------------------------
    // Awaitable assertions — Published
    // -------------------------------------------------------------------------

    /// <summary>
    /// Waits until a message of type <typeparamref name="T"/> is published,
    /// or throws <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedMessage> WaitForPublishedAsync<T>(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return _store.WaitForAsync(
            typeof(T),
            MessageObservationType.Published,
            lane: null,
            predicate: null,
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits until a published message of type <typeparamref name="T"/> satisfies <paramref name="predicate"/>,
    /// or throws <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedMessage> WaitForPublishedAsync<T>(
        Func<T, bool> predicate,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(predicate);

        return _store.WaitForAsync(
            typeof(T),
            MessageObservationType.Published,
            lane: null,
            obj => predicate((T)obj),
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits until a message of type <typeparamref name="T"/> is published for the given
    /// <paramref name="lane"/> (Bus vs Queue), or throws
    /// <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedMessage> WaitForPublishedAsync<T>(
        MessageLane lane,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return _store.WaitForAsync(
            typeof(T),
            MessageObservationType.Published,
            lane,
            predicate: null,
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    // -------------------------------------------------------------------------
    // Awaitable assertions — Consumed
    // -------------------------------------------------------------------------

    /// <summary>
    /// Waits until a message of type <typeparamref name="T"/> is consumed successfully,
    /// or throws <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedMessage> WaitForConsumedAsync<T>(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return _store.WaitForAsync(
            typeof(T),
            MessageObservationType.Consumed,
            lane: null,
            predicate: null,
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits until a consumed message of type <typeparamref name="T"/> satisfies <paramref name="predicate"/>,
    /// or throws <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedMessage> WaitForConsumedAsync<T>(
        Func<T, bool> predicate,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(predicate);

        return _store.WaitForAsync(
            typeof(T),
            MessageObservationType.Consumed,
            lane: null,
            obj => predicate((T)obj),
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits until a message of type <typeparamref name="T"/> is consumed for the given
    /// <paramref name="lane"/> (Bus vs Queue), or throws
    /// <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedMessage> WaitForConsumedAsync<T>(
        MessageLane lane,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return _store.WaitForAsync(
            typeof(T),
            MessageObservationType.Consumed,
            lane,
            predicate: null,
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    // -------------------------------------------------------------------------
    // Awaitable assertions — Faulted
    // -------------------------------------------------------------------------

    /// <summary>
    /// Waits until processing of a message of type <typeparamref name="T"/> faults,
    /// or throws <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedMessage> WaitForFaultedAsync<T>(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return _store.WaitForAsync(
            typeof(T),
            MessageObservationType.Faulted,
            lane: null,
            predicate: null,
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits until a faulted message of type <typeparamref name="T"/> satisfies <paramref name="predicate"/>,
    /// or throws <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedMessage> WaitForFaultedAsync<T>(
        Func<T, bool> predicate,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(predicate);

        return _store.WaitForAsync(
            typeof(T),
            MessageObservationType.Faulted,
            lane: null,
            obj => predicate((T)obj),
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits until processing of a message of type <typeparamref name="T"/> faults for the given
    /// <paramref name="lane"/> (Bus vs Queue), or throws
    /// <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedMessage> WaitForFaultedAsync<T>(
        MessageLane lane,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return _store.WaitForAsync(
            typeof(T),
            MessageObservationType.Faulted,
            lane,
            predicate: null,
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    // -------------------------------------------------------------------------
    // Awaitable assertions — Terminal
    // -------------------------------------------------------------------------

    /// <summary>
    /// Waits until a message of type <typeparamref name="T"/> fails for good (the framework invoked
    /// <c>RetryPolicy.OnTerminal</c>; see <see cref="Terminal"/> for every terminal path), or throws
    /// <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedMessage> WaitForTerminalAsync<T>(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return _store.WaitForAsync(
            typeof(T),
            MessageObservationType.Terminal,
            lane: null,
            predicate: null,
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits until a message of type <typeparamref name="T"/> that failed for good satisfies <paramref name="predicate"/>,
    /// or throws <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedMessage> WaitForTerminalAsync<T>(
        Func<T, bool> predicate,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(predicate);

        return _store.WaitForAsync(
            typeof(T),
            MessageObservationType.Terminal,
            lane: null,
            obj => predicate((T)obj),
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits until a message of type <typeparamref name="T"/> fails for good
    /// for the given <paramref name="lane"/> (Bus vs Queue), or throws
    /// <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedMessage> WaitForTerminalAsync<T>(
        MessageLane lane,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return _store.WaitForAsync(
            typeof(T),
            MessageObservationType.Terminal,
            lane,
            predicate: null,
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    // -------------------------------------------------------------------------
    // Awaitable assertions — Outbox storage settlement
    // -------------------------------------------------------------------------

    /// <summary>
    /// Waits until an outbox row of type <typeparamref name="T"/> persists <paramref name="status"/>,
    /// signaled after the storage update commits, or throws <see cref="MessageObservationTimeoutException"/>
    /// if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedStorageTransition> WaitForOutboxStatusAsync<T>(
        StatusName status,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return _store.WaitForStorageTransitionAsync(
            typeof(T),
            MessageType.Publish,
            status,
            lane: null,
            predicate: null,
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits until an outbox row of type <typeparamref name="T"/> satisfying <paramref name="predicate"/>
    /// persists <paramref name="status"/>, signaled after the storage update commits, or throws
    /// <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedStorageTransition> WaitForOutboxStatusAsync<T>(
        StatusName status,
        Func<T, bool> predicate,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(predicate);

        return _store.WaitForStorageTransitionAsync(
            typeof(T),
            MessageType.Publish,
            status,
            lane: null,
            transition => predicate((T)transition.Message),
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits until an outbox row of type <typeparamref name="T"/> on <paramref name="lane"/> persists
    /// <paramref name="status"/>, signaled after the storage update commits, or throws
    /// <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedStorageTransition> WaitForOutboxStatusAsync<T>(
        StatusName status,
        MessageLane lane,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return _store.WaitForStorageTransitionAsync(
            typeof(T),
            MessageType.Publish,
            status,
            lane,
            predicate: null,
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    // -------------------------------------------------------------------------
    // Awaitable assertions — Inbox storage settlement
    // -------------------------------------------------------------------------

    /// <summary>
    /// Waits until an inbox row of type <typeparamref name="T"/> commits as <see cref="StatusName.Succeeded"/>.
    /// In transactional inbox mode this signals only after the database transaction (including consumer-written
    /// rows and the inbox completion) has durably committed; in non-transactional mode it signals after the
    /// storage status update returns.
    /// </summary>
    public Task<RecordedStorageTransition> WaitForInboxCommittedAsync<T>(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return WaitForInboxStatusAsync<T>(StatusName.Succeeded, timeout, cancellationToken);
    }

    /// <summary>
    /// Waits until an inbox row of type <typeparamref name="T"/> satisfying <paramref name="predicate"/>
    /// commits as <see cref="StatusName.Succeeded"/>.
    /// </summary>
    public Task<RecordedStorageTransition> WaitForInboxCommittedAsync<T>(
        Func<T, bool> predicate,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return WaitForInboxStatusAsync(StatusName.Succeeded, predicate, timeout, cancellationToken);
    }

    /// <summary>
    /// Waits until an inbox row of type <typeparamref name="T"/> on <paramref name="lane"/> commits as
    /// <see cref="StatusName.Succeeded"/>.
    /// </summary>
    public Task<RecordedStorageTransition> WaitForInboxCommittedAsync<T>(
        MessageLane lane,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return WaitForInboxStatusAsync<T>(StatusName.Succeeded, lane, timeout, cancellationToken);
    }

    /// <summary>
    /// Waits until an inbox row of type <typeparamref name="T"/> persists <paramref name="status"/>,
    /// signaled after the storage update or database transaction commits, or throws
    /// <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedStorageTransition> WaitForInboxStatusAsync<T>(
        StatusName status,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return _store.WaitForStorageTransitionAsync(
            typeof(T),
            MessageType.Subscribe,
            status,
            lane: null,
            predicate: null,
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits until an inbox row of type <typeparamref name="T"/> satisfying <paramref name="predicate"/>
    /// persists <paramref name="status"/>, signaled after the storage update or database transaction commits,
    /// or throws <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedStorageTransition> WaitForInboxStatusAsync<T>(
        StatusName status,
        Func<T, bool> predicate,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(predicate);

        return _store.WaitForStorageTransitionAsync(
            typeof(T),
            MessageType.Subscribe,
            status,
            lane: null,
            transition => predicate((T)transition.Message),
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits until an inbox row of type <typeparamref name="T"/> on <paramref name="lane"/> persists
    /// <paramref name="status"/>, signaled after the storage update or database transaction commits,
    /// or throws <see cref="MessageObservationTimeoutException"/> if <paramref name="timeout"/> elapses.
    /// </summary>
    public Task<RecordedStorageTransition> WaitForInboxStatusAsync<T>(
        StatusName status,
        MessageLane lane,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        return _store.WaitForStorageTransitionAsync(
            typeof(T),
            MessageType.Subscribe,
            status,
            lane,
            predicate: null,
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits for an inbox row of type <typeparamref name="T"/> for <paramref name="consumerIdentity"/> to commit as
    /// <see cref="StatusName.Succeeded"/>, optionally filtering on the payload.
    /// </summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="consumerIdentity">The registered consumer identity, compared ordinally to <see cref="Headers.ConsumerIdentity"/>.</param>
    /// <param name="predicate">An optional, side-effect-free predicate over the message payload.</param>
    /// <param name="timeout">The maximum wait, or <see langword="null"/> for <see cref="DefaultTimeout"/>.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The matching post-commit storage transition.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="consumerIdentity"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="consumerIdentity"/> is empty or whitespace.</exception>
    /// <exception cref="MessageObservationTimeoutException">No matching transition was recorded before the timeout.</exception>
    [OverloadResolutionPriority(-1)]
    public Task<RecordedStorageTransition> WaitForInboxCommittedAsync<T>(
        string consumerIdentity,
        Func<T, bool>? predicate = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    ) => WaitForInboxStatusAsync(StatusName.Succeeded, consumerIdentity, predicate, timeout, cancellationToken);

    /// <summary>
    /// Waits for an inbox row of type <typeparamref name="T"/> for <paramref name="consumerIdentity"/> to persist
    /// <paramref name="status"/>, signaled after the storage update or database transaction commits.
    /// </summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="status">The expected persisted status.</param>
    /// <param name="consumerIdentity">The registered consumer identity, compared ordinally to <see cref="Headers.ConsumerIdentity"/>.</param>
    /// <param name="predicate">An optional, side-effect-free predicate over the message payload.</param>
    /// <param name="timeout">The maximum wait, or <see langword="null"/> for <see cref="DefaultTimeout"/>.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The matching post-commit storage transition.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="consumerIdentity"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="consumerIdentity"/> is empty or whitespace.</exception>
    /// <exception cref="MessageObservationTimeoutException">No matching transition was recorded before the timeout.</exception>
    [OverloadResolutionPriority(-1)]
    public Task<RecordedStorageTransition> WaitForInboxStatusAsync<T>(
        StatusName status,
        string consumerIdentity,
        Func<T, bool>? predicate = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    ) =>
        _store.WaitForConsumerInboxStatusAsync(
            status,
            consumerIdentity,
            predicate,
            timeout ?? DefaultTimeout,
            cancellationToken
        );

    // -------------------------------------------------------------------------
    // State management
    // -------------------------------------------------------------------------

    /// <summary>
    /// Closes every batch a batch consumer is still gathering and hands it to its consumer at once, without the clock
    /// advancing, then waits for the batches to settle.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A batch consumer gathers messages until its batch is full or its maximum wait passes on the host
    /// <see cref="TimeProvider"/>. A test that freezes that clock calls this instead of advancing it past the wait, then
    /// asserts through <c>WaitForConsumedAsync</c> as for any consumer. Each flushed batch closes as if its wait had
    /// passed.
    /// </para>
    /// <para>
    /// It also flushes messages that reach a batch consumer while it waits, and returns once no received row is still
    /// in flight and the in-memory transport holds no message a consumer has not taken in yet, so a message published
    /// just before the call is not left behind. A message waiting on a paused consumer, such as one whose circuit is
    /// open, holds the flush until its timeout. A message a consumer rejected for a later redelivery is not awaited. On
    /// a storage with no monitoring API it returns once the batches it closed have run.
    /// </para>
    /// </remarks>
    /// <param name="timeout">How long to wait for the batches to settle; defaults to <see cref="DefaultTimeout"/>.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <exception cref="TimeoutException">
    /// The batches did not settle within <paramref name="timeout"/>. The call can spend up to 5 more seconds reading storage to name what is in flight.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The host replaced <see cref="IDispatcher"/>, so the harness cannot reach the batches to close them.
    /// </exception>
    public Task FlushBatchesAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        FlushBatchesAsync(StorageWaitScope.All, timeout, cancellationToken);

    /// <summary>
    /// Closes open batches, then waits for them and the in-flight work selected by <paramref name="storageWait"/>.
    /// With a storage monitoring API, the flush also waits for pending deliveries on this host's transport.
    /// </summary>
    /// <param name="storageWait">Which stored rows to wait for. Use <see cref="StorageWaitScope.ThisHost"/> when hosts share storage.</param>
    /// <param name="timeout">How long to wait for the work to settle, or <see langword="null"/> for <see cref="DefaultTimeout"/>.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <exception cref="System.ComponentModel.InvalidEnumArgumentException"><paramref name="storageWait"/> is undefined.</exception>
    /// <exception cref="TimeoutException">
    /// The work did not settle in time. The call can spend up to 5 more seconds reading storage to name what is in flight.
    /// </exception>
    /// <exception cref="InvalidOperationException">The host replaced <see cref="IDispatcher"/>.</exception>
    // Keep positional default arguments bound to the original overload.
    [OverloadResolutionPriority(-1)]
    public Task FlushBatchesAsync(
        StorageWaitScope storageWait,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsInEnum(storageWait);

        // A flush that closed nothing would leave the test waiting out its own timeout with no hint why; the reset keeps
        // its quiet path, because a host with its own dispatcher still resets.
        if (_Dispatcher() is null)
        {
            throw new InvalidOperationException(
                "FlushBatchesAsync closes batches through the messaging dispatcher, but this host replaced IDispatcher. "
                    + "Close the batches through the replacement dispatcher, or advance the host TimeProvider past the "
                    + "batch's maximum wait."
            );
        }

        // The transport hands a message to its consumer before the consumer stores the received row, so between the
        // two only the transport knows the message is still in flight.
        return _FlushBatchesAsync(
            _GetMemoryQueues(),
            _GetHostStorageWork(storageWait),
            dropPausedConsumerMessages: false,
            nameof(FlushBatchesAsync),
            TimeProvider.System.GetTimestamp(),
            timeout ?? DefaultTimeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Waits for in-flight messaging work to settle, then resets the harness: recorded observations, pending
    /// transport messages, and, on in-memory storage, the stored rows. Call between tests that share a harness.
    /// </summary>
    /// <remarks>
    /// Equivalent to <see cref="ResetAsync(MessagingHarnessResetOptions, CancellationToken)"/> with
    /// <see cref="MessagingHarnessResetOptions.Timeout"/> set to <paramref name="timeout"/> and the default
    /// <see cref="StorageWaitScope.All"/>, which waits on every in-flight row in the storage.
    /// </remarks>
    /// <param name="timeout">How long to wait for in-flight work; defaults to <see cref="DefaultTimeout"/>.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <exception cref="TimeoutException">
    /// In-flight work did not settle within <paramref name="timeout"/>. The call can spend up to 5 more seconds reading storage to name what is in flight.
    /// </exception>
    public Task ResetAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        return ResetAsync(new MessagingHarnessResetOptions { Timeout = timeout }, cancellationToken);
    }

    /// <summary>
    /// Waits for in-flight messaging work to settle, then resets the harness: recorded observations, pending
    /// transport messages, and, on in-memory storage, the stored rows. Call between tests that share a harness.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Default publishes are durable: <c>PublishAsync</c> returns once the row is stored, and the transport send,
    /// the <see cref="Published"/> observation, and consumption all run afterwards on dispatcher threads. A
    /// synchronous clear would race that tail, so this method first waits until no published row is
    /// <c>Scheduled</c> or <c>Queued</c>, no received row is <c>Scheduled</c>, and the in-memory transport holds no
    /// message a running consumer has not stored yet. Between the transport send and the received row only the
    /// transport knows a message is in flight, so a message published just before the reset runs before it returns.
    /// The reset then drops any transport message still pending, waits once more for anything taken in between, and
    /// only then clears observations and in-memory storage.
    /// </para>
    /// <para>
    /// A reset that times out or is canceled still drops the transport messages no consumer has started, before it
    /// throws, so a caller that catches the <see cref="TimeoutException"/> and moves on never sees them run afterwards.
    /// A message a consumer is already running finishes on its own, and the reset clears neither observations nor
    /// storage.
    /// </para>
    /// <para>
    /// A paused consumer, such as one whose circuit is open, starts nothing until it resumes, so the reset drops the
    /// messages it holds instead of waiting on them; a paused consumer never holds the reset until its timeout.
    /// </para>
    /// <para>
    /// The wait reads the registered storage through its <see cref="IMonitoringApi"/>, so it holds on every storage.
    /// A relational store keeps its rows after the reset. With the default <see cref="StorageWaitScope.All"/>, the wait
    /// counts every row in its tables: a row another host or an earlier test left <c>Scheduled</c> holds the reset
    /// until the timeout. When several hosts share one database, such as a host variant a test disposed, a host that
    /// ran seeders, or a tool host, set <see cref="MessagingHarnessResetOptions.StorageWait"/> to
    /// <see cref="StorageWaitScope.ThisHost"/>: the wait then counts only the rows this host stored or picked up, so a
    /// row another host stored and abandoned does not hold the reset, and the transport and batch waits stay the same.
    /// A successful scoped reset also forgets tracked rows that settled elsewhere or disappeared.
    /// A row an open transaction is moving out of an
    /// in-flight state, such as a received row whose inbox commit is in progress, still counts as in flight on every
    /// engine. On SQL Server without snapshot reads, any messaging row an open transaction has written holds the reset,
    /// whichever host wrote it, so a reset called while the test's own transaction holds one times out.
    /// </para>
    /// <para>
    /// A publish that is not yet due is clock-parked and is not awaited: the dispatcher stores it as <c>Queued</c>
    /// when it is due within a minute and as <c>Delayed</c> beyond that, holds it either way, and publishes it when
    /// its time arrives on the host <see cref="TimeProvider"/>. The wait therefore counts a <c>Queued</c> publish as
    /// in flight only once it is due on that clock. A shared harness should not carry pending delays across tests,
    /// or should advance its <c>FakeTimeProvider</c> past them before resetting. Pending <c>WaitFor*</c> calls
    /// fault when the reset clears the store. A message a consumer rejected for a later redelivery is not awaited
    /// and is dropped with the rest.
    /// </para>
    /// <para>
    /// Messages a batch consumer is still gathering would otherwise wait for its maximum wait to pass on the host clock,
    /// so the reset first flushes them as <see cref="FlushBatchesAsync(TimeSpan?, CancellationToken)"/> does, and keeps flushing while it waits.
    /// </para>
    /// </remarks>
    /// <param name="options">The reset's timeout and which stored rows it waits on.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">
    /// <see cref="MessagingHarnessResetOptions.StorageWait"/> is not a defined <see cref="StorageWaitScope"/>.
    /// </exception>
    /// <exception cref="TimeoutException">
    /// In-flight work did not settle within <see cref="MessagingHarnessResetOptions.Timeout"/>. The transport messages
    /// no consumer had started are dropped first. The call can spend up to 5 more seconds reading storage to name what is in flight.
    /// </exception>
    public async Task ResetAsync(MessagingHarnessResetOptions options, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(options);
        Argument.IsInEnum(options.StorageWait);

        // Read through the monitoring API rather than a storage type, so a relational store is drained as the
        // in-memory one is.
        var monitoring = ServiceProvider.GetService<IDataStorage>()?.GetMonitoringApi();
        // The dispatcher decides when a parked publish is due on the host clock, which a test host may fake.
        var hostClock = ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
        var waitBudget = options.Timeout ?? DefaultTimeout;
        var startedAt = TimeProvider.System.GetTimestamp();
        var hostWork = _GetHostStorageWork(options.StorageWait);

        // The transport hands a message to its consumer before the consumer stores the received row, so between the
        // two only the transport knows the message is still in flight; a drain there would drop it. A paused consumer
        // takes nothing in until it resumes, so what it holds is dropped on each pass instead of holding the reset.
        var transports = _GetMemoryQueues();

        // A rejected message waits out its redelivery delay outside the transport, so nothing below waits on it; left
        // pending, a delay that ends during the wait hands it to its consumer again, and the reset then waits for a
        // message it promised to drop.
        _DropPendingRedeliveries(transports);

        try
        {
            // Batches first: their buffered rows stay in flight until the batch runs, which a frozen clock never
            // allows. With a monitoring API this is also the wait for in-flight work to settle.
            await _FlushBatchesAsync(
                    transports,
                    hostWork,
                    dropPausedConsumerMessages: true,
                    nameof(ResetAsync),
                    startedAt,
                    waitBudget,
                    cancellationToken
                )
                .ConfigureAwait(false);

            _DrainAllPendingMessages(transports);

            if (monitoring is not null)
            {
                // A consumer that dequeued a message just before the drain stores its received row next; the second
                // wait covers that hand-off instead of clearing underneath it.
                await _WaitForStorageIdleAsync(
                        monitoring,
                        hostClock,
                        _Dispatcher(),
                        transports,
                        hostWork,
                        dropPausedConsumerMessages: true,
                        nameof(ResetAsync),
                        startedAt,
                        waitBudget,
                        pruneSettledWork: true,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            // A caller whose reset is best effort catches the timeout and moves on, for example to truncate a shared
            // database; a delivery still queued in the transport would then run against the next test's state.
            _DrainAllPendingMessages(transports);
            throw;
        }

        _store.Clear();
        ServiceProvider.GetService<InMemoryDataStorage>()?.Clear();
    }

    // -------------------------------------------------------------------------
    // Scoped unit of work
    // -------------------------------------------------------------------------

    /// <summary>
    /// Runs <paramref name="action"/> inside a fresh service scope with a resource-less unit of work active —
    /// the harness stand-in for an application transaction — completing the unit when the delegate returns and
    /// rolling it back when it throws.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The scope and the unit of work are created here, in the frame that owns them, so
    /// <paramref name="action"/> receives both: that scope's <see cref="IServiceProvider"/> for resolving
    /// services, and the <see cref="IUnitOfWork"/> itself. An enlisted publish goes through the unit —
    /// <c>unit.Outbox.PublishAsync(...)</c> or <c>unit.Outbox.EnqueueAsync(...)</c> — never through
    /// <see cref="IBus"/> or <see cref="IQueue"/>, which publish autonomously from any scope and whose rows
    /// survive a rollback. In-memory storage captures every enlisted publish on the unit; completion stores the
    /// captured rows and hands them to the dispatcher, so they surface through
    /// <see cref="WaitForPublishedAsync{T}(TimeSpan?, CancellationToken)"/> and
    /// <see cref="WaitForConsumedAsync{T}(TimeSpan?, CancellationToken)"/>, while rollback discards them and nothing
    /// is recorded.
    /// </para>
    /// <para>
    /// Every call opens an independent scope and root unit of work: a nested call does not join the outer one,
    /// its rows commit or roll back on their own, and the outer unit is unaffected once the inner call returns.
    /// </para>
    /// </remarks>
    /// <param name="action">The work to run with the scope's <see cref="IServiceProvider"/> and its unit of work.</param>
    /// <exception cref="ArgumentNullException"><paramref name="action"/> is <see langword="null"/>.</exception>
    public async Task RunInUnitOfWorkAsync(Func<IServiceProvider, IUnitOfWork, Task> action)
    {
        Argument.IsNotNull(action);

        await RunInUnitOfWorkAsync(
                async (sp, unitOfWork) =>
                {
                    await action(sp, unitOfWork).ConfigureAwait(false);
                    return true;
                }
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <paramref name="action"/> inside a fresh service scope with a resource-less unit of work active and
    /// returns its result; see <see cref="RunInUnitOfWorkAsync(Func{IServiceProvider, IUnitOfWork, Task})"/> for
    /// the completion and rollback semantics.
    /// </summary>
    /// <typeparam name="TResult">The delegate's result type.</typeparam>
    /// <param name="action">The work to run with the scope's <see cref="IServiceProvider"/> and its unit of work.</param>
    /// <returns>
    /// The delegate's result, after the unit of work has completed. A failed <see cref="Result"/> or
    /// <see cref="Result{T}"/> rolls the unit back first, as <c>RunAsync</c> does.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="action"/> is <see langword="null"/>.</exception>
    public async Task<TResult> RunInUnitOfWorkAsync<TResult>(Func<IServiceProvider, IUnitOfWork, Task<TResult>> action)
    {
        Argument.IsNotNull(action);

        await using var scope = ServiceProvider.CreateAsyncScope();
        var unitOfWork = await ServiceProvider
            .GetRequiredService<IUnitOfWorkFactory>()
            .BeginAsync()
            .ConfigureAwait(false);

        TResult result;
        try
        {
            result = await action(scope.ServiceProvider, unitOfWork).ConfigureAwait(false);
        }
        catch (Exception actionException)
        {
            // Disposal alone would roll back, but rolling back here disposes the scope-local buffers before the
            // caller observes the exception, so the captured rows are already discarded when the test asserts.
            // A rollback fault must not replace the action's own exception, so both travel together.
            try
            {
                await unitOfWork.RollbackAsync().ConfigureAwait(false);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Unit-of-work action failed and the rollback faulted as well.",
                    actionException,
                    rollbackException
                );
            }

            throw;
        }

        // Same rule as RunAsync: a returned failure rolls the unit back and is the caller's answer.
        if (ResultOutcome.TryGetError(result, out _))
        {
            await unitOfWork.RollbackAsync().ConfigureAwait(false);

            return result;
        }

        await unitOfWork.CompleteAsync().ConfigureAwait(false);

        return result;
    }

    // -------------------------------------------------------------------------
    // Service access
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns a bus publisher backed by the in-memory transport, resolved from a harness-owned scope that
    /// carries no unit of work — a publish through this property always writes standalone.
    /// </summary>
    /// <remarks>To enlist a publish instead, publish through the <c>Outbox</c> of the <see cref="IUnitOfWork"/> handed to <see cref="RunInUnitOfWorkAsync(Func{IServiceProvider, IUnitOfWork, Task})"/>.</remarks>
    public IBus Publisher => _harnessScope.ServiceProvider.GetRequiredService<IBus>();

    /// <summary>
    /// Returns a queue publisher backed by the in-memory transport, resolved from a harness-owned scope that
    /// carries no unit of work — a publish through this property always writes standalone.
    /// </summary>
    /// <remarks>To enlist a publish instead, publish through the <c>Outbox</c> of the <see cref="IUnitOfWork"/> handed to <see cref="RunInUnitOfWorkAsync(Func{IServiceProvider, IUnitOfWork, Task})"/>.</remarks>
    public IQueue Queue => _harnessScope.ServiceProvider.GetRequiredService<IQueue>();

    /// <summary>Inspects persisted rows and seeds the primary outbox without sending to the transport.</summary>
    public MessagingStorageInspector Storage => GetRequiredService<MessagingStorageInspector>();

    /// <summary>
    /// Resolves an arbitrary service from the harness-owned scope (see <see cref="Publisher"/>), so a scoped
    /// service resolves against a real scope instead of the root provider and is disposed with the harness.
    /// </summary>
    public T GetRequiredService<T>()
        where T : notnull
    {
        return _harnessScope.ServiceProvider.GetRequiredService<T>();
    }

    /// <summary>Provides direct access to the harness <see cref="IServiceProvider"/>.</summary>
    public IServiceProvider ServiceProvider { get; }

    // -------------------------------------------------------------------------
    // Disposal
    // -------------------------------------------------------------------------

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // Owned by the harness regardless of who owns ServiceProvider — the DI container never created it, so
        // its disposal would not otherwise reach it.
        await _harnessScope.DisposeAsync().ConfigureAwait(false);

        if (!_ownsSp)
        {
            // The host owns the ServiceProvider — nothing else to dispose here.
            // The host's disposal will clean up the bootstrapper and DI container.
            return;
        }

        // Cancel the bootstrapper first — its registered callback stops all processing servers.
        // Directly calling DisposeAsync on processors before the bootstrapper cancels its CTS
        // causes a race where the CTS cancel-callback fires on an already-disposed processor CTS.
        var bootstrapper = ServiceProvider.GetService<IBootstrapper>();

        if (bootstrapper is not null)
        {
            try
            {
                await bootstrapper.DisposeAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        }

        // Dispose the DI container — remaining singletons are released here.
        if (ServiceProvider is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
    }

    // -------------------------------------------------------------------------
    // Private helpers
    // -------------------------------------------------------------------------

    /// <summary>Whether <see cref="ConfigureServices"/> already ran on <paramref name="services"/>.</summary>
    internal static bool IsRegistered(IServiceCollection services) =>
        services.Any(static d => d.ServiceType == typeof(TestHarnessMarkerService));

    /// <summary>Marker service for idempotency guard in <see cref="ConfigureServices"/>.</summary>
    private sealed class TestHarnessMarkerService;

    private static readonly TimeSpan _ResetPollInterval = TimeSpan.FromMilliseconds(5);

    // The states that bracket work still running on a dispatcher thread: a published row is Scheduled from store until
    // after the send and its Published observation, and a received row is Scheduled from admission until after the
    // consumer and its Consumed/Faulted observation. A Queued published row is a delayed publish due within a minute;
    // it counts only once due on the host clock, because until then the dispatcher parks it and no thread works on it.
    private static readonly MessageListQuery _ScheduledPublishes = new()
    {
        MessageType = MessageType.Publish,
        Status = StatusName.Scheduled,
    };

    private static readonly MessageListQuery _QueuedPublishes = new()
    {
        MessageType = MessageType.Publish,
        Status = StatusName.Queued,
    };

    private static readonly MessageListQuery _ScheduledReceives = new()
    {
        MessageType = MessageType.Subscribe,
        Status = StatusName.Scheduled,
    };

    private static readonly MessageListQuery[] _RetainedHostRows =
    [
        // Retain clock-parked publishes so a later reset still sees them when due. Follow their dispatch order.
        new() { MessageType = MessageType.Publish, Status = StatusName.Delayed },
        _QueuedPublishes,
        _ScheduledPublishes,
        _ScheduledReceives,
    ];

    private const int _DescribedRowLimit = 10;

    // One polling read runs for what is left of the timeout, between MinimumReadTime and this ceiling. A read that waits
    // on a row an open transaction holds (SQL Server without snapshot reads) is cut off and counts as in flight, so the
    // reset polls to its own timeout instead of blocking until that transaction ends: the floor lets a reset whose budget
    // is spent still read once, and the ceiling stays under the storage's default 30-second command timeout.
    private static readonly TimeSpan _MaximumReadTime = TimeSpan.FromSeconds(10);

    private const string _HeldRowDescription = "a storage row an open transaction holds";
    private const string _SettledLateDescription = "storage work that settled only after the timeout";

    /// <summary>The shortest budget of one polling read; tests shorten it to cut a read off without a real wait.</summary>
    internal TimeSpan MinimumReadTime { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The budget of the read that names the rows still in flight once a wait has timed out. It is separate from the
    /// polling budget, which a short timeout shrinks to <see cref="MinimumReadTime"/>: a merely slow store would then
    /// be reported as holding a locked row.
    /// </summary>
    internal TimeSpan DiagnosticReadTimeout { get; set; } = TimeSpan.FromSeconds(5);

    // Absent when the host replaced the dispatcher, which then owns its own batching.
    private Dispatcher? _Dispatcher() => ServiceProvider.GetService<IDispatcher>() as Dispatcher;

    private HostStorageWork? _GetHostStorageWork(StorageWaitScope storageWait) =>
        storageWait is StorageWaitScope.ThisHost ? ServiceProvider.GetRequiredService<HostStorageWork>() : null;

    // Collects the default unkeyed in-memory queue plus every named in-memory transport's keyed queue so flush and
    // reset observe and drain every in-memory transport the host registered.
    private List<MemoryQueue> _GetMemoryQueues()
    {
        List<MemoryQueue> queues = [];
        if (ServiceProvider.GetService<MemoryQueue>() is { } defaultQueue)
        {
            queues.Add(defaultQueue);
        }

        foreach (var marker in ServiceProvider.GetServices<MessageQueueMarkerService>())
        {
            if (
                marker.TransportName is { } transportName
                && ServiceProvider.GetKeyedService<MemoryQueue>(transportName) is { } namedQueue
                && !queues.Contains(namedQueue)
            )
            {
                queues.Add(namedQueue);
            }
        }

        return queues;
    }

    private static InMemoryDeliveryCounts _ReadDeliveryCounts(List<MemoryQueue> transports)
    {
        long handedOver = 0;
        long outstanding = 0;

        for (var i = 0; i < transports.Count; i++)
        {
            var counts = transports[i].ReadDeliveryCounts();
            handedOver += counts.HandedOver;
            outstanding += counts.Outstanding;
        }

        return new InMemoryDeliveryCounts(handedOver, outstanding);
    }

    private static void _DropPendingRedeliveries(List<MemoryQueue> transports)
    {
        for (var i = 0; i < transports.Count; i++)
        {
            transports[i].DropPendingRedeliveries();
        }
    }

    private static void _DrainPausedConsumers(List<MemoryQueue> transports)
    {
        for (var i = 0; i < transports.Count; i++)
        {
            transports[i].DrainPausedConsumers();
        }
    }

    private static void _DrainAllPendingMessages(List<MemoryQueue> transports)
    {
        for (var i = 0; i < transports.Count; i++)
        {
            transports[i].DrainAllPendingMessages();
        }
    }

    /// <summary>
    /// Flushes the open batches, then waits for the storage, and <paramref name="transports"/> when present, to go idle
    /// while flushing every batch that opens meanwhile, or, on a storage with no monitoring API, for the flushed batches
    /// to finish. With <paramref name="hostWork"/>, only the rows this host took on count as in flight.
    /// </summary>
    private async Task _FlushBatchesAsync(
        List<MemoryQueue> transports,
        HostStorageWork? hostWork,
        bool dropPausedConsumerMessages,
        string operation,
        long startedAt,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        var dispatcher = _Dispatcher();
        var monitoring = ServiceProvider.GetService<IDataStorage>()?.GetMonitoringApi();

        if (monitoring is not null)
        {
            // The dispatcher decides when a parked publish is due on the host clock, which a test host may fake.
            var hostClock = ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
            await _WaitForStorageIdleAsync(
                    monitoring,
                    hostClock,
                    dispatcher,
                    transports,
                    hostWork,
                    dropPausedConsumerMessages,
                    operation,
                    startedAt,
                    timeout,
                    pruneSettledWork: false,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return;
        }

        if (dispatcher is null)
        {
            return;
        }

        var remaining = timeout - TimeProvider.System.GetElapsedTime(startedAt);
        await dispatcher
            .FlushBatchesAsync()
            .WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, TimeProvider.System, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until the storage holds no row in flight and <paramref name="transports"/> hold no message a consumer has
    /// not taken in, or throws <see cref="TimeoutException"/> naming <paramref name="operation"/> once
    /// <paramref name="timeout"/> passes. With <paramref name="dropPausedConsumerMessages"/>, each pass first drops
    /// what paused consumers hold, so only consumers that will take their messages in are waited on, and every
    /// redelivery still waiting out its delay. With <paramref name="hostWork"/>, a stored row counts only when this
    /// host took it on, so a row another host stored and abandoned does not hold the wait.
    /// </summary>
    private async Task _WaitForStorageIdleAsync(
        IMonitoringApi monitoring,
        TimeProvider hostClock,
        Dispatcher? dispatcher,
        List<MemoryQueue> transports,
        HostStorageWork? hostWork,
        bool dropPausedConsumerMessages,
        string operation,
        long startedAt,
        TimeSpan timeout,
        bool pruneSettledWork,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // A received row a batch consumer is gathering stays in flight until its batch runs, and a message can reach
            // the consumer after the last flush; each pass closes whatever opened since, and the idle check below waits
            // for the batches it started.
            _ = dispatcher?.FlushBatchesAsync();

            if (dropPausedConsumerMessages)
            {
                _DrainPausedConsumers(transports);

                // A consumer that rejects a message during the wait schedules a redelivery the reset's first drop
                // never saw.
                _DropPendingRedeliveries(transports);
            }

            // The transport is read on both sides of the storage probe: a message no consumer has taken in yet has no
            // received row the probe could see, and its published row may already read Succeeded. Outstanding nothing
            // before, and handed over nothing new after, means every message sent before the probe has its row there.
            var transportBefore = _ReadDeliveryCounts(transports);
            var remaining = timeout - TimeProvider.System.GetElapsedTime(startedAt);
            var pollBudget = TimeSpan.FromTicks(
                Math.Clamp(remaining.Ticks, MinimumReadTime.Ticks, _MaximumReadTime.Ticks)
            );
            var probe = await _ReadAsync(
                    pollBudget,
                    async token =>
                    {
                        if (
                            await _HasInFlightWorkAsync(monitoring, hostClock.GetUtcNow(), hostWork, token)
                                .ConfigureAwait(false)
                        )
                        {
                            return true;
                        }

                        if (pruneSettledWork && hostWork is not null)
                        {
                            await hostWork
                                .PruneSettledAsync(monitoring, _RetainedHostRows, token)
                                .ConfigureAwait(false);
                        }

                        return false;
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
            var transportAfter = _ReadDeliveryCounts(transports);
            var transportInFlight = _DescribeTransportInFlight(transportBefore, transportAfter);

            if (probe is { Completed: true, Value: false } && transportInFlight is null)
            {
                return;
            }

            if (TimeProvider.System.GetElapsedTime(startedAt) >= timeout)
            {
                // Name the rows even when the last poll was cut off: only a row that outlasts the longer read is
                // described as held instead. A failed poll is reported as it is.
                var described = probe.Failure is null
                    ? await _ReadAsync(
                            DiagnosticReadTimeout,
                            token => _DescribeInFlightAsync(monitoring, hostClock.GetUtcNow(), hostWork, token),
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                    : default;

                var failure = probe.Failure ?? described.Failure;
                var storageInFlight =
                    described.Completed ? string.Join(", ", described.Value.Take(_DescribedRowLimit))
                    : failure is not null ? $"unknown, because the storage read failed: {failure.Message}"
                    : _HeldRowDescription;
                var inFlight =
                    storageInFlight.Length == 0 ? transportInFlight ?? _SettledLateDescription
                    : transportInFlight is null ? storageInFlight
                    : $"{storageInFlight}, {transportInFlight}";

                throw new TimeoutException(
                    $"MessagingTestHarness.{operation} waited {timeout} for in-flight messages that never settled: "
                        + $"{inFlight}. Await the matching WaitFor* first, or raise the timeout.",
                    failure
                );
            }

            // The system clock on purpose: this waits for dispatcher threads to make real progress, and a host that
            // fakes the app clock or the messaging back-off clock would otherwise never advance the poll.
            await Task.Delay(_ResetPollInterval, TimeProvider.System, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Describes the transport messages still in flight across one storage probe, or returns <see langword="null"/> when
    /// every message handed over before the probe was taken in and none arrived during it.
    /// </summary>
    private static string? _DescribeTransportInFlight(InMemoryDeliveryCounts before, InMemoryDeliveryCounts after)
    {
        var outstanding = Math.Max(before.Outstanding, after.Outstanding);
        if (outstanding > 0)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{outstanding} transport message(s) no consumer has taken in yet"
            );
        }

        return after.HandedOver == before.HandedOver ? null : "transport messages still reaching their consumers";
    }

    /// <summary>
    /// Runs <paramref name="read"/> for <paramref name="budget"/>. A read cut off there, or failed by the store
    /// (a deadlock victim or a command timeout while it waited on a held row), is reported as not completed, with the
    /// store's exception, so the caller treats the storage as busy and reads again.
    /// </summary>
    private static async Task<StorageRead<T>> _ReadAsync<T>(
        TimeSpan budget,
        Func<CancellationToken, Task<T>> read,
        CancellationToken cancellationToken
    )
    {
        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readTimeout.CancelAfter(budget);

        try
        {
            return new StorageRead<T>(
                Completed: true,
                await read(readTimeout.Token).ConfigureAwait(false),
                Failure: null
            );
        }
        // A driver reports a command cancelled mid-read as its own exception type (SqlException on SQL Server), so the
        // read's own cancellation, not the exception type, says it was waiting on a held row.
        catch (Exception) when (readTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new StorageRead<T>(Completed: false, Value: default!, Failure: null);
        }
        catch (DbException exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new StorageRead<T>(Completed: false, Value: default!, exception);
        }
    }

    private readonly record struct StorageRead<T>(bool Completed, T Value, DbException? Failure);

    private static async Task<bool> _HasInFlightWorkAsync(
        IMonitoringApi monitoring,
        DateTimeOffset now,
        HostStorageWork? hostWork,
        CancellationToken cancellationToken
    )
    {
        // When scoped to this host, skip querying storage for message types this host has no tracked rows for.
        var checkPublishes = hostWork is null || hostWork.HasWork(MessageType.Publish);
        var checkReceives = hostWork is null || hostWork.HasWork(MessageType.Subscribe);

        if (
            (
                checkPublishes
                && await _AnyAsync(
                        monitoring,
                        _ScheduledPublishes,
                        _TakenBy(hostWork, MessageType.Publish),
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            )
            || (
                checkReceives
                && await _AnyAsync(
                        monitoring,
                        _ScheduledReceives,
                        _TakenBy(hostWork, MessageType.Subscribe),
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            )
        )
        {
            return true;
        }

        if (
            !checkPublishes
            || !await _AnyAsync(
                    monitoring,
                    _QueuedPublishes,
                    _TakenBy(hostWork, MessageType.Publish),
                    cancellationToken
                )
                .ConfigureAwait(false)
        )
        {
            return false;
        }

        var due = await _ReadDueQueuedPublishesAsync(monitoring, now, hostWork, 1, cancellationToken)
            .ConfigureAwait(false);

        return due.Count > 0;
    }

    private static async Task<bool> _AnyAsync(
        IMonitoringApi monitoring,
        MessageListQuery query,
        Func<MessageView, bool>? include,
        CancellationToken cancellationToken
    )
    {
        // A list, not CountMessagesAsync: SQL Server counts skip a row an open transaction holds, such as a received row
        // whose inbox commit is in progress, while a list waits for it (or, under snapshot reads, sees it as last
        // committed, as PostgreSQL always does), so a held row stays in flight instead of reading as idle.
        var rows = await _ListAsync(monitoring, query, include, limit: 1, cancellationToken).ConfigureAwait(false);

        return rows.Count > 0;
    }

    /// <summary>
    /// Lists up to <paramref name="limit"/> rows of <paramref name="query"/> that <paramref name="include"/> accepts,
    /// or the first <paramref name="limit"/> rows when it is <see langword="null"/>.
    /// </summary>
    private static async Task<List<MessageView>> _ListAsync(
        IMonitoringApi monitoring,
        MessageListQuery query,
        Func<MessageView, bool>? include,
        int limit,
        CancellationToken cancellationToken
    )
    {
        List<MessageView> rows = [];
        MessageListPosition? after = null;

        do
        {
            // Without a filter every row counts, so one page of the limit answers; with one, a page can hold only rows
            // the filter rejects, such as rows another host left, so the read pages on past them.
            var page = await monitoring
                .ListMessagesAsync(
                    query,
                    after,
                    include is null ? limit : MessageListPage.MaxPageSize,
                    cancellationToken
                )
                .ConfigureAwait(false);

            rows.AddRange((include is null ? page.Items : page.Items.Where(include)).Take(limit - rows.Count));
            after = page.Next;
        } while (include is not null && after is not null && rows.Count < limit);

        return rows;
    }

    /// <summary>
    /// Accepts the rows of <paramref name="messageType"/> that <paramref name="hostWork"/> took on, or returns
    /// <see langword="null"/> to count every row when the wait is not scoped to this host.
    /// </summary>
    private static Func<MessageView, bool>? _TakenBy(HostStorageWork? hostWork, MessageType messageType)
    {
        return hostWork is null ? null : row => hostWork.Holds(messageType, row.StorageId);
    }

    private static async Task<List<string>> _DescribeInFlightAsync(
        IMonitoringApi monitoring,
        DateTimeOffset now,
        HostStorageWork? hostWork,
        CancellationToken cancellationToken
    )
    {
        var checkPublishes = hostWork is null || hostWork.HasWork(MessageType.Publish);
        var checkReceives = hostWork is null || hostWork.HasWork(MessageType.Subscribe);

        var scheduledPublishes = checkPublishes
            ? await _ListAsync(
                    monitoring,
                    _ScheduledPublishes,
                    _TakenBy(hostWork, MessageType.Publish),
                    _DescribedRowLimit,
                    cancellationToken
                )
                .ConfigureAwait(false)
            : [];
        var duePublishes = checkPublishes
            ? await _ReadDueQueuedPublishesAsync(monitoring, now, hostWork, _DescribedRowLimit, cancellationToken)
                .ConfigureAwait(false)
            : [];
        var scheduledReceives = checkReceives
            ? await _ListAsync(
                    monitoring,
                    _ScheduledReceives,
                    _TakenBy(hostWork, MessageType.Subscribe),
                    _DescribedRowLimit,
                    cancellationToken
                )
                .ConfigureAwait(false)
            : [];

        return
        [
            .. scheduledPublishes
                .Concat(duePublishes)
                .Select(static row => $"published '{row.Name}' ({row.StatusName})"),
            .. scheduledReceives.Select(static row => $"received '{row.Name}' ({row.StatusName})"),
        ];
    }

    /// <summary>
    /// Reads up to <paramref name="limit"/> Queued published rows whose publish time has arrived, only those
    /// <paramref name="hostWork"/> took on when it is given.
    /// </summary>
    private static Task<List<MessageView>> _ReadDueQueuedPublishesAsync(
        IMonitoringApi monitoring,
        DateTimeOffset now,
        HostStorageWork? hostWork,
        int limit,
        CancellationToken cancellationToken
    )
    {
        var taken = _TakenBy(hostWork, MessageType.Publish);

        // Every store keeps a published row's scheduled publish time in ExpiresAt; a Queued row with no time is treated
        // as due.
        return _ListAsync(
            monitoring,
            _QueuedPublishes,
            row => (row.ExpiresAt is not { } publishAt || publishAt <= now) && (taken is null || taken(row)),
            limit,
            cancellationToken
        );
    }

    /// <summary>
    /// Verifies that the host sends through the in-memory transport and has a storage. Any storage passes, so a test can
    /// keep the application's database; a broker transport does not, because recording over it would make every
    /// assertion depend on a reachable broker.
    /// </summary>
    /// <exception cref="InvalidOperationException">No transport or storage is registered, or the transport is not in-memory.</exception>
    private static void _EnsureInMemoryInfrastructure(IServiceCollection services)
    {
        var transports = services
            .Where(static d =>
                d.ServiceType == typeof(MessageQueueMarkerService)
                && d.Lifetime == ServiceLifetime.Singleton
                && !d.IsKeyedService
            )
            .Select(static d => (d.ImplementationInstance as MessageQueueMarkerService)?.Name)
            .ToArray();

        var hasStorageMarker = services.Any(d =>
            d.ServiceType == typeof(MessageStorageMarkerService) && d.Lifetime == ServiceLifetime.Singleton
        );

        if (transports.Length == 0)
        {
            throw new InvalidOperationException(
                "MessagingTestHarness requires an in-memory transport. "
                    + "Call setup.UseInMemory() inside your AddHeadlessMessaging callback."
            );
        }

        var brokers = transports
            .Where(static name =>
                !string.Equals(name, InMemoryTransportReplacement.InMemoryTransportName, StringComparison.Ordinal)
            )
            .Select(static name => $"'{name ?? "unnamed"}'")
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (brokers.Length != 0)
        {
            throw new InvalidOperationException(
                $"MessagingTestHarness records over the in-memory transport, but the host registers the {string.Join(", ", brokers)} "
                    + "transport. Call services.ReplaceMessagingTransportWithInMemory() before AddMessagingTestHarness() to "
                    + "swap it for the in-memory transport, or call setup.UseInMemory() when the test builds its own host."
            );
        }

        if (!hasStorageMarker)
        {
            throw new InvalidOperationException(
                "MessagingTestHarness requires a messaging storage. "
                    + "Call setup.UseInMemoryStorage() inside your AddHeadlessMessaging callback, or keep the application's storage."
            );
        }
    }

    /// <summary>
    /// Wraps the last unkeyed registration of <typeparamref name="TService"/>, the default transport's, and every keyed
    /// one, a named transport's, with a decorator.
    /// </summary>
    /// <returns>Whether a registration existed to decorate.</returns>
    private static bool _DecorateLast<TService>(
        IServiceCollection services,
        Func<IServiceProvider, Func<TService, TService>> createDecorator
    )
        where TService : class
    {
        // A named transport registers its transports keyed by its name; each is recorded like the default one, so a
        // publish through it is observed and a consume of it does not wait for a publish record that never comes.
        foreach (var keyed in services.Where(d => d.ServiceType == typeof(TService) && d.IsKeyedService).ToArray())
        {
            var index = services.IndexOf(keyed);
            services[index] = new ServiceDescriptor(
                typeof(TService),
                keyed.ServiceKey,
                (sp, key) => createDecorator(sp)(_ResolveFromKeyedDescriptor<TService>(sp, keyed, key)),
                keyed.Lifetime
            );
        }

        var original = services.LastOrDefault(d => d.ServiceType == typeof(TService) && !d.IsKeyedService);

        if (original is null)
        {
            return false;
        }

        services.Remove(original);

        services.Add(
            new ServiceDescriptor(
                typeof(TService),
                sp =>
                {
                    var inner = _ResolveFromDescriptor<TService>(sp, original);
                    return createDecorator(sp)(inner);
                },
                original.Lifetime
            )
        );

        return true;
    }

    private static void _DecoratePipeline(
        IServiceCollection services,
        MessageObservationStore store,
        bool awaitPublishedRecord
    )
    {
        var original = services.FirstOrDefault(d => d.ServiceType == typeof(IConsumeMiddlewarePipeline));

        if (original is null)
        {
            return;
        }

        services.Remove(original);

        services.AddSingleton<IConsumeMiddlewarePipeline>(sp =>
        {
            var inner = _ResolveFromDescriptor<IConsumeMiddlewarePipeline>(sp, original);
            return new RecordingConsumeMiddlewarePipeline(inner, store, awaitPublishedRecord, DefaultTimeout);
        });
    }

    /// <summary>
    /// Wraps <c>RetryPolicy.OnTerminal</c> with a recording decorator that captures the
    /// observation BEFORE invoking the user-supplied callback. <c>PostConfigure</c> runs after
    /// all <c>Configure&lt;MessagingOptions&gt;</c> calls (including the harness's own and the
    /// caller's), so the wrap is always the outermost layer.
    /// </summary>
    private static void _DecorateOnTerminal(IServiceCollection services, MessageObservationStore store)
    {
        services.PostConfigure<MessagingOptions>(opt =>
        {
            var original = opt.RetryPolicy.OnTerminal;
            opt.RetryPolicy.OnTerminal = async (info, ct) =>
            {
                // Record FIRST so a hanging or throwing user callback doesn't lose the observation, unless a reset
                // already cleared this message's round.
                var generation = store.Generation;
                if (!RecordingHeaders.IsFromClearedRound(info.Message.Headers, generation))
                {
                    var serializer = info.ServiceProvider.GetService<IMessageSerializer>();
                    var metadata = info.ServiceProvider.GetService<IMessageMetadataRegistry>();
                    var consumers = info.ServiceProvider.GetService<IConsumerRegistry>();
                    var resolvedType = ObservedPayloadResolver.ResolveType(
                        info.Message.Headers,
                        info.Lane,
                        metadata,
                        consumers,
                        direction: info.MessageType
                    );
                    var (payload, payloadType) = ObservedPayloadResolver.ResolvePayload(
                        info.Message.Value,
                        resolvedType,
                        info.Message,
                        serializer
                    );

                    store.Record(
                        RecordedMessage.FromHeaders(
                            info.Message.Headers,
                            payload,
                            payloadType,
                            store.GetUtcNow(),
                            info.Lane,
                            info.Exception
                        ),
                        MessageObservationType.Terminal,
                        expectedGeneration: generation
                    );
                }

                if (original is not null)
                {
                    await original(info, ct).ConfigureAwait(false);
                }
            };
        });
    }

    private static void _RegisterStorageObserver(IServiceCollection services, MessageObservationStore store)
    {
        services.AddSingleton<IMessageStateObserver>(sp =>
        {
            var serializer = sp.GetRequiredService<IMessageSerializer>();
            var methodMatcherCache = sp.GetService<MethodMatcherCache>();
            var logger = sp.GetService<ILogger<RecordingMessageStateObserver>>();
            var metadata = sp.GetService<IMessageMetadataRegistry>();
            var consumers = sp.GetService<IConsumerRegistry>();
            return new RecordingMessageStateObserver(
                store,
                serializer,
                methodMatcherCache,
                logger,
                metadata,
                consumers
            );
        });
    }

    private static bool _DecorateBusTransport(IServiceCollection services, MessageObservationStore store)
    {
        return _DecorateLast<IBusTransport>(services, sp =>
        {
            var serializer = sp.GetRequiredService<IMessageSerializer>();
            var logger = sp.GetService<ILogger<RecordingBusTransport>>();
            var metadata = sp.GetService<IMessageMetadataRegistry>();
            var consumers = sp.GetService<IConsumerRegistry>();
            return inner => new RecordingBusTransport(inner, store, serializer, logger, metadata, consumers);
        });
    }

    private static bool _DecorateQueueTransport(IServiceCollection services, MessageObservationStore store)
    {
        return _DecorateLast<IQueueTransport>(services, sp =>
        {
            var serializer = sp.GetRequiredService<IMessageSerializer>();
            var logger = sp.GetService<ILogger<RecordingQueueTransport>>();
            var metadata = sp.GetService<IMessageMetadataRegistry>();
            var consumers = sp.GetService<IConsumerRegistry>();
            return inner => new RecordingQueueTransport(inner, store, serializer, logger, metadata, consumers);
        });
    }

    /// <summary>Resolves a service from a captured keyed <see cref="ServiceDescriptor"/>.</summary>
    private static T _ResolveFromKeyedDescriptor<T>(IServiceProvider sp, ServiceDescriptor descriptor, object? key)
    {
        if (descriptor.KeyedImplementationInstance is T instance)
        {
            return instance;
        }

        if (descriptor.KeyedImplementationFactory is not null)
        {
            return (T)descriptor.KeyedImplementationFactory(sp, key);
        }

        if (descriptor.KeyedImplementationType is not null)
        {
            return (T)ActivatorUtilities.CreateInstance(sp, descriptor.KeyedImplementationType);
        }

        throw new InvalidOperationException(
            $"Cannot resolve keyed service of type {typeof(T).Name} from descriptor: "
                + "descriptor has no implementation type, factory, or instance."
        );
    }

    /// <summary>
    /// Resolves a service from a captured <see cref="ServiceDescriptor"/>, handling all three
    /// registration shapes: implementation type, factory, and instance.
    /// </summary>
    private static void _DecorateBatchPipeline(
        IServiceCollection services,
        MessageObservationStore store,
        bool awaitPublishedRecord
    )
    {
        var original = services.FirstOrDefault(d => d.ServiceType == typeof(IConsumeBatchMiddlewarePipeline));

        if (original is null)
        {
            return;
        }

        services.Remove(original);

        services.AddSingleton<IConsumeBatchMiddlewarePipeline>(sp =>
        {
            var inner = _ResolveFromDescriptor<IConsumeBatchMiddlewarePipeline>(sp, original);
            return new RecordingConsumeBatchMiddlewarePipeline(inner, store, awaitPublishedRecord, DefaultTimeout);
        });
    }

    private static T _ResolveFromDescriptor<T>(IServiceProvider sp, ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is T instance)
        {
            return instance;
        }

        if (descriptor.ImplementationFactory is not null)
        {
            return (T)descriptor.ImplementationFactory(sp);
        }

        if (descriptor.ImplementationType is not null)
        {
            return (T)ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType);
        }

        throw new InvalidOperationException(
            $"Cannot resolve service of type {typeof(T).Name} from descriptor: "
                + "descriptor has no implementation type, factory, or instance."
        );
    }
}
