// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Headless.Checks;
using Headless.Messaging.AzureServiceBus.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.AzureServiceBus;

/// <summary>
/// Owns the single <see cref="ServiceBusClient"/> for the configured namespace and the pool of
/// <see cref="ServiceBusSender"/> instances keyed by entity path (topic or queue name).
/// </summary>
/// <remarks>
/// One <see cref="ServiceBusClient"/> equals one multiplexed AMQP connection; senders, processors,
/// and receivers created from it share that connection. The pool is registered as a singleton and
/// shared by the bus and queue transports and the consumer clients, so co-registering all of them
/// uses a single connection. Disposal drains every materialized sender before disposing the client;
/// consumers must stop their processors before the container disposes the pool (the bootstrapper
/// stops consumers first, so this holds under normal host shutdown).
/// </remarks>
internal interface IAzureServiceBusClientPool : IAsyncDisposable
{
    /// <summary>
    /// Gets the shared <see cref="ServiceBusSender"/> for the given entity path, creating the
    /// namespace client and the sender on first use. The returned sender is long-lived and shared;
    /// do not dispose it.
    /// </summary>
    /// <param name="entityPath">The topic or queue name the sender publishes to.</param>
    /// <exception cref="ObjectDisposedException">The pool has been disposed.</exception>
    ServiceBusSender GetSender(string entityPath);

    /// <summary>
    /// Gets the shared namespace <see cref="ServiceBusClient"/>, creating it on first use.
    /// Used by consumer clients to create processors that multiplex the same AMQP connection as
    /// the publish senders. The returned client is shared and pool-owned; do not dispose it.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The pool has been disposed.</exception>
    ServiceBusClient GetClient();

    /// <summary>
    /// Gets the shared <see cref="ServiceBusAdministrationClient"/> for topology provisioning,
    /// creating it on first use. The administration client is HTTP-based and holds no connection;
    /// it is shared for the same single-instance-per-namespace reason as the messaging client.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The pool has been disposed.</exception>
    ServiceBusAdministrationClient GetAdministrationClient();
}

/// <summary>Default implementation of <see cref="IAzureServiceBusClientPool"/>.</summary>
/// <remarks>
/// Internal implementation detail: consumers resolve <see cref="IAzureServiceBusClientPool"/> from DI and
/// never reference this concrete type. Kept <see langword="internal"/> to stay off the package's public surface.
/// </remarks>
internal sealed class AzureServiceBusClientPool : IAzureServiceBusClientPool
{
    private readonly ILogger _logger;
    private readonly IOptions<AzureServiceBusMessagingOptions> _options;
    private readonly Func<AzureServiceBusMessagingOptions, ServiceBusClient> _clientFactory;
    private readonly Func<AzureServiceBusMessagingOptions, ServiceBusAdministrationClient> _adminClientFactory;
    private readonly ConcurrentDictionary<string, Lazy<ServiceBusSender>> _senders = new(StringComparer.Ordinal);
    private readonly Lock _clientLock = new();
    private ServiceBusClient? _client;
    private ServiceBusAdministrationClient? _administrationClient;
    private int _disposed;

    public AzureServiceBusClientPool(
        ILogger<AzureServiceBusClientPool> logger,
        IOptions<AzureServiceBusMessagingOptions> options
    )
        : this(logger, options, ServiceBusHelpers.CreateClient) { }

    /// <summary>Test seam: lets unit tests substitute the clients and count creations.</summary>
    internal AzureServiceBusClientPool(
        ILogger<AzureServiceBusClientPool> logger,
        IOptions<AzureServiceBusMessagingOptions> options,
        Func<AzureServiceBusMessagingOptions, ServiceBusClient> clientFactory,
        Func<AzureServiceBusMessagingOptions, ServiceBusAdministrationClient>? adminClientFactory = null
    )
    {
        _logger = logger;
        _options = options;
        _clientFactory = clientFactory;
        _adminClientFactory =
            adminClientFactory
            ?? (static messagingOptions => ServiceBusHelpers.CreateAdministrationClient(messagingOptions));
    }

    public ServiceBusClient GetClient()
    {
        Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);

        return _GetOrCreateClient();
    }

    public ServiceBusAdministrationClient GetAdministrationClient()
    {
        Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);

        var adminClient = Volatile.Read(ref _administrationClient);

        if (adminClient is not null)
        {
            return adminClient;
        }

        lock (_clientLock)
        {
            Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);

            return _administrationClient ??= _adminClientFactory(_options.Value);
        }
    }

    public ServiceBusSender GetSender(string entityPath)
    {
        Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);

        var lazy = _senders.GetOrAdd(
            entityPath,
            static (path, pool) =>
                new Lazy<ServiceBusSender>(
                    () => pool._CreateSender(path),
                    LazyThreadSafetyMode.ExecutionAndPublication
                ),
            this
        );

        try
        {
            return lazy.Value;
        }
        catch
        {
            // Lazy<T> caches factory exceptions; evict the faulted entry so the next
            // publish to this destination retries instead of replaying the failure forever.
            _senders.TryRemove(new KeyValuePair<string, Lazy<ServiceBusSender>>(entityPath, lazy));
            throw;
        }
    }

    /// <summary>
    /// Disposes every materialized sender, then the shared client. Idempotent and safe when no
    /// sender (or no client) was ever created. If a sender or the client fails to dispose, every
    /// failure is aggregated into a single <see cref="AggregateException"/> instead of letting one
    /// mask another.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Capture AND null the client under the creation lock before draining: creation checks
        // _disposed inside the same lock, so a client is either visible here (and disposed below)
        // or was never created — no leak window. Nulling also stops the lock-free fast path from
        // handing out the disposed client to a publish racing shutdown; it falls into the slow
        // path and throws ObjectDisposedException instead.
        ServiceBusClient? client;

        lock (_clientLock)
        {
            client = _client;
            _client = null;
        }

        // Disposal is one-shot (the Interlocked guard above), so client disposal below is
        // unconditional even when a sender drain faults — skipping it would leak the AMQP
        // connection forever. Every fault (from any sender and from the client itself) is
        // collected into `failures` instead of letting one dispose failure mask another; they
        // all surface together via a single AggregateException.
        List<Exception>? failures = null;

        // Senders close independent AMQP links; start every disposal before awaiting so they
        // drain in parallel, before the client.
        var senderDisposals = new List<Task>();

        foreach (var (entityPath, lazy) in _senders)
        {
            if (!lazy.IsValueCreated)
            {
                continue;
            }

            _senders.TryRemove(entityPath, out _);
            senderDisposals.Add(lazy.Value.DisposeAsync().AsTask());
        }

        // Await each drain individually (not Task.WhenAll, which surfaces only the first fault)
        // so a second (or later) sender fault is not silently dropped.
        foreach (var task in senderDisposals)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failures ??= [];
                failures.Add(ex);
            }
        }

        if (client is not null)
        {
            try
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failures ??= [];
                failures.Add(ex);
            }
        }

        if (failures is { Count: > 0 })
        {
            throw new AggregateException(
                "One or more failures occurred while disposing the Azure Service Bus client pool.",
                failures
            );
        }
    }

    private ServiceBusSender _CreateSender(string entityPath)
    {
        var sender = _GetOrCreateClient().CreateSender(entityPath);
        _logger.SenderCreated(entityPath);

        return sender;
    }

    private ServiceBusClient _GetOrCreateClient()
    {
        // Fast path once the client exists; the lock only guards first creation. Creating a
        // ServiceBusClient performs no I/O (the AMQP connection is established lazily), so
        // holding the lock across the factory is cheap, and a factory failure caches nothing —
        // the next call retries.
        var client = Volatile.Read(ref _client);

        if (client is not null)
        {
            return client;
        }

        lock (_clientLock)
        {
            // Re-check disposal inside the lock: DisposeAsync reads _client under the same lock
            // after setting _disposed, so a creation racing shutdown either publishes the client
            // before the disposer reads it, or observes _disposed and throws — never leaks.
            Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);

            if (_client is null)
            {
                _client = _clientFactory(_options.Value);
                _logger.ClientCreated(_client.FullyQualifiedNamespace);
            }

            return _client;
        }
    }
}

internal static partial class AzureServiceBusClientPoolLog
{
    [LoggerMessage(
        EventId = 3021,
        EventName = "ServiceBusClientCreated",
        Level = LogLevel.Debug,
        Message = "Azure Service Bus client created for namespace {Namespace}."
    )]
    internal static partial void ClientCreated(this ILogger logger, string @namespace);

    [LoggerMessage(
        EventId = 3022,
        EventName = "ServiceBusSenderCreated",
        Level = LogLevel.Debug,
        Message = "Azure Service Bus sender created for entity {EntityPath}."
    )]
    internal static partial void SenderCreated(this ILogger logger, string entityPath);
}
