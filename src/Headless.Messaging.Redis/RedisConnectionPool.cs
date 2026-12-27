// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Headless.Messaging.Redis;

internal sealed class RedisConnectionPool : IRedisConnectionPool, IDisposable, IAsyncDisposable
{
    // Fixed slots coordinated by a single-flight runner: a failed connect evicts its slot before completing
    // the waiter task, so neither a sole-caller cancellation nor a concurrent retry can reuse a faulted attempt.
    private readonly ConnectionSlot[] _slots;
    private readonly Lock _slotLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;

    private readonly ILoggerFactory _loggerFactory;
    private readonly RedisMessagingOptions _redisOptions;
    private readonly TimeProvider? _timeProvider;
    private readonly Func<ConfigurationOptions, TextWriter, Task<IConnectionMultiplexer>>? _connectAsync;
    private int _isDisposed;
    private int _nextIndex = -1;

    public RedisConnectionPool(IOptions<RedisMessagingOptions> options, ILoggerFactory loggerFactory)
        : this(options, loggerFactory, timeProvider: null, connectAsync: null) { }

    internal RedisConnectionPool(
        IOptions<RedisMessagingOptions> options,
        ILoggerFactory loggerFactory,
        TimeProvider? timeProvider,
        Func<ConfigurationOptions, TextWriter, Task<IConnectionMultiplexer>>? connectAsync
    )
    {
        _redisOptions = options.Value;
        _loggerFactory = loggerFactory;
        _timeProvider = timeProvider;
        _connectAsync = connectAsync;
        _disposeToken = _disposeCts.Token;

        // A shared multiplexer belongs to the app, so the pool opens and disposes no connection of its own.
        _slots = new ConnectionSlot[_redisOptions.ConnectionMultiplexer is null ? _redisOptions.ConnectionPoolSize : 0];
        for (var index = 0; index < _slots.Length; index++)
        {
            _slots[index] = new ConnectionSlot();
        }
    }

    // How many pooled slots currently hold an established or in-flight connection. Connections open lazily, on first
    // use, so a test can show that constructing the pool attempts none without timing the constructor.
    internal int CreatedConnectionCount
    {
        get
        {
            lock (_slotLock)
            {
                return _slots.Count(static s => s.Connection is not null || s.InFlightTask is not null);
            }
        }
    }

    internal Task? GetInFlightConnectTask(int index)
    {
        lock (_slotLock)
        {
            return _slots[index].InFlightTask;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();

        RedisConnection?[] connections;
        lock (_slotLock)
        {
            connections = new RedisConnection?[_slots.Length];
            for (var i = 0; i < _slots.Length; i++)
            {
                connections[i] = _slots[i].Connection;
                _slots[i].Connection = null;
            }
        }

        foreach (var connection in connections)
        {
            connection?.Dispose();
        }

        _disposeCts.Dispose();

        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        await _disposeCts.CancelAsync().ConfigureAwait(false);

        List<Task<RedisConnection>> inFlight = [];
        List<RedisConnection> connections = [];

        lock (_slotLock)
        {
            foreach (var slot in _slots)
            {
                if (slot.InFlightTask is { } task)
                {
                    inFlight.Add(task);
                }

                if (slot.Connection is { } connection)
                {
                    connections.Add(connection);
                    slot.Connection = null;
                }
            }
        }

        foreach (var task in inFlight)
        {
            try
            {
                var created = await task.ConfigureAwait(false);
                created.Dispose();
            }
#pragma warning disable ERP022 // Disposal must continue releasing every remaining slot regardless of what a connect attempt threw.
            catch (Exception)
            {
                // ignored
            }
#pragma warning restore ERP022
        }

        foreach (var connection in connections)
        {
            connection.Dispose();
        }

        _disposeCts.Dispose();

        GC.SuppressFinalize(this);
    }

    public async Task<IConnectionMultiplexer> ConnectAsync(CancellationToken cancellationToken = default)
    {
        Ensure.NotDisposed(Volatile.Read(ref _isDisposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (_redisOptions.ConnectionMultiplexer is { } shared)
        {
            return shared;
        }

        // Taken in turn rather than by load: every publish and poll lands here, and reading each multiplexer's
        // outstanding-command counters allocates and takes its queue locks, while no command the transport sends
        // blocks a multiplexer long enough for load-aware picking to pay for that.
        var index = _slots.Length == 1 ? 0 : (int)((uint)Interlocked.Increment(ref _nextIndex) % (uint)_slots.Length);
        var slot = _slots[index];

        Task<RedisConnection> connectTask;
        lock (_slotLock)
        {
            Ensure.NotDisposed(Volatile.Read(ref _isDisposed) != 0, this);

            if (slot.Connection is { } established)
            {
                return established.Connection;
            }

            if (slot.InFlightTask is { } existing)
            {
                connectTask = existing;
            }
            else
            {
                var tcs = new TaskCompletionSource<RedisConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
                connectTask = tcs.Task;
                slot.InFlightTask = connectTask;
                _ = _RunConnectAsync(slot, tcs);
            }
        }

        return (await connectTask.WaitAsync(cancellationToken).ConfigureAwait(false)).Connection;
    }

    private async Task _RunConnectAsync(ConnectionSlot slot, TaskCompletionSource<RedisConnection> tcs)
    {
        try
        {
            var lazy = new AsyncLazyRedisConnection(
                _redisOptions,
                _loggerFactory.CreateLogger<AsyncLazyRedisConnection>(),
                _timeProvider,
                _connectAsync,
                _disposeToken
            );

            var connection = await lazy.GetValueAsync(_disposeToken).ConfigureAwait(false);

            var disposeLate = false;
            lock (_slotLock)
            {
                if (ReferenceEquals(slot.InFlightTask, tcs.Task))
                {
                    slot.InFlightTask = null;
                }

                if (Volatile.Read(ref _isDisposed) != 0)
                {
                    disposeLate = true;
                }
                else
                {
                    slot.Connection = connection;
                }
            }

            if (disposeLate)
            {
                connection.Dispose();
                tcs.TrySetException(new ObjectDisposedException(nameof(RedisConnectionPool)));
                _ = tcs.Task.Exception;
                return;
            }

            tcs.TrySetResult(connection);
        }
        catch (Exception ex)
        {
            // Evict before completing tcs so any waiter observing the failure — and any retry arriving after a sole
            // caller cancelled — starts a fresh connect attempt rather than joining this finished failure.
            lock (_slotLock)
            {
                if (ReferenceEquals(slot.InFlightTask, tcs.Task))
                {
                    slot.InFlightTask = null;
                }
            }

            if (Volatile.Read(ref _isDisposed) != 0)
            {
                tcs.TrySetException(new ObjectDisposedException(nameof(RedisConnectionPool)));
            }
            else
            {
                tcs.TrySetException(ex);
            }

            // Observe the fault in case no waiter remains (for example, a sole caller cancelled before connect failed).
            _ = tcs.Task.Exception;
        }
    }

    private sealed class ConnectionSlot
    {
        public Task<RedisConnection>? InFlightTask { get; set; }
        public RedisConnection? Connection { get; set; }
    }

#pragma warning disable MA0055 // Dispose methods should call SuppressFinalize
    ~RedisConnectionPool()
#pragma warning restore MA0055
    {
        if (Volatile.Read(ref _isDisposed) == 0)
        {
            System.Diagnostics.Debug.Fail(
                "RedisConnectionPool was not disposed. Call Dispose() or DisposeAsync() to release resources."
            );
        }
    }
}
