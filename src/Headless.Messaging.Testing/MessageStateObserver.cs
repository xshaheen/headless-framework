// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Messaging.Internal;
using Headless.Messaging.Testing.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Testing;

/// <summary>
/// Lightweight, transport-agnostic observer that records post-commit outbox and inbox storage transitions
/// and provides race-free awaitable waits without requiring the in-memory transport or replacing the host's broker.
/// </summary>
/// <remarks>
/// Register with <see cref="MessagingTestHarnessExtensions.AddMessagingStateObserver"/> on a test host when running
/// against a real broker (RabbitMQ, Kafka, Redis, Amazon SQS, Azure Service Bus, NATS, or a custom transport) and
/// needing deterministic post-commit storage settlement waits without polling outbox or inbox tables.
/// </remarks>
public sealed class MessageStateObserver
{
    /// <summary>Default timeout for <c>WaitFor*</c> methods when no explicit timeout is provided.</summary>
    public static readonly TimeSpan DefaultTimeout = MessagingTestHarness.DefaultTimeout;

    private readonly MessageObservationStore _store;

    internal MessageStateObserver(MessageObservationStore store)
    {
        _store = store;
    }

    internal static void ConfigureServices(IServiceCollection services)
    {
        if (services.Any(static d => d.ServiceType == typeof(MessageStateObserver)))
        {
            return;
        }

        var store = new MessageObservationStore();
        var observer = new MessageStateObserver(store);

        services.AddSingleton(observer);
        services.AddSingleton<IMessageStateObserver>(sp =>
        {
            var serializer = sp.GetRequiredService<IMessageSerializer>();
            var methodMatcherCache = sp.GetService<MethodMatcherCache>();
            var logger = sp.GetService<ILogger<RecordingMessageStateObserver>>();
            var metadata = sp.GetService<Headless.Messaging.Transport.IMessageMetadataRegistry>();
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

    /// <summary>Gets a snapshot of all recorded post-commit outbox storage transitions.</summary>
    public IReadOnlyCollection<RecordedStorageTransition> OutboxTransitions => _store.OutboxTransitions;

    /// <summary>Gets a snapshot of all recorded post-commit inbox storage transitions.</summary>
    public IReadOnlyCollection<RecordedStorageTransition> InboxTransitions => _store.InboxTransitions;

    /// <summary>Clears all recorded storage transitions.</summary>
    public void Clear() => _store.Clear();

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
}
