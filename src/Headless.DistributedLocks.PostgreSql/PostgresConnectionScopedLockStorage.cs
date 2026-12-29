// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Headless.Checks;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Headless.DistributedLocks.PostgreSql;

#pragma warning disable CA2100 // Advisory SQL text is selected from fixed code paths; lock keys and resources use parameters.

/// <summary>
/// Connection-scoped advisory-lock storage that drives acquisition through the multiplexing engine
/// (<see cref="OptimisticConnectionMultiplexingDbDistributedLock"/>). The engine decides share-vs-dedicate per
/// acquisition and, on a dedicated connection, attaches a <see cref="ConnectionMonitor"/> whose active probe backs the
/// handle's connection-lost token. This adapter keeps the observability queries (<c>pg_locks</c> counts/listing) on the
/// shared <see cref="PostgresLockDataSource"/> directly, and bridges the engine handle's
/// <see cref="IDistributedLease.LostToken"/> onto <see cref="ConnectionScopedLockHandle.ConnectionLostToken"/>.
/// </summary>
internal sealed class PostgresConnectionScopedLockStorage : IConnectionScopedLockStorage, IAsyncDisposable
{
    private readonly PostgreSqlDistributedLockOptions _options;
    private readonly string _keyPrefix;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, HeldLock> _heldByLockId = new(StringComparer.Ordinal);
    private readonly PostgresLockDataSource _dataSource;
    private readonly string _connectionString;
    private readonly int _commandTimeoutSeconds;
    private readonly TimeSpan _keepaliveCadence;
    private readonly MultiplexedConnectionLockPool _multiplexedConnectionLockPool;
    private readonly PostgresAdvisoryLock _exclusiveLock;
    private readonly PostgresAdvisoryLock _sharedLock;

    // Set at the top of DisposeAsync so an acquire racing teardown does not leave a lock that the
    // teardown loop already missed (it iterates a snapshot of _heldByLockId).
    private volatile bool _disposed;

    /// <summary>
    /// Initializes the connection-scoped lock storage over the shared Npgsql data source, wiring the
    /// advisory-lock engines, multiplexed connection pool, and keepalive cadence from the resolved options.
    /// </summary>
    /// <param name="options">Resolved provider options (polling fallback, command timeout, keepalive).</param>
    /// <param name="lockOptions">Supplies the key prefix in front of every resource name.</param>
    /// <param name="storageOptions">Supplies the schema that holds the fence sequence.</param>
    /// <param name="dataSource">
    /// The provider's <see cref="PostgresLockDataSource"/> connection source, never the application's unkeyed
    /// <see cref="NpgsqlDataSource"/> itself. Not
    /// disposed by this instance; disposal is owned by the DI registration.
    /// </param>
    /// <param name="timeProvider">Time source used for monitoring sleeps and keepalive cadence.</param>
    public PostgresConnectionScopedLockStorage(
        IOptions<PostgreSqlDistributedLockOptions> options,
        IOptions<DistributedLockOptions> lockOptions,
        IOptions<DistributedLocksStorageOptions> storageOptions,
        PostgresLockDataSource dataSource,
        TimeProvider timeProvider
    )
    {
        _options = options.Value;
        _keyPrefix = lockOptions.Value.KeyPrefix;
        _timeProvider = timeProvider;
        // The data source is owned and disposed by the DI registration (a single shared instance across the
        // Postgres consumers), so this storage never disposes it.
        _dataSource = dataSource;
        _connectionString = _dataSource.ConnectionString;
        _commandTimeoutSeconds = PostgreSqlDistributedLockOptions.ToWholeSeconds(_options.CommandTimeout);
        // Exclusive acquires draw their fencing token in the grant statement, on the session that holds the lock.
        _exclusiveLock = new PostgresAdvisoryLock(
            isShared: false,
            timeProvider,
            fenceSequence: PostgreSqlDistributedLocksSchemaContribution.QualifiedSequence(storageOptions.Value.Schema)
        );
        _sharedLock = new PostgresAdvisoryLock(isShared: true, timeProvider);

        // The ConnectionMonitor's keepalive probe is complementary to TCP keepalive (configured on the data source):
        // a positive interval keeps an idle holder's connection warm so a provider idle-timeout cannot silently drop
        // it. Zero leaves keepalive to the monitoring/StateChange paths only.
        _keepaliveCadence = _options.KeepAlive > TimeSpan.Zero ? _options.KeepAlive : Timeout.InfiniteTimeSpan;

        // The factory ignores the engine's per-acquire connection-string argument: every acquisition for this storage
        // uses the one owned data source (which already carries the resolved connection string used as the pool key).
        _multiplexedConnectionLockPool = new MultiplexedConnectionLockPool(_CreateConnection);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Internally uses <c>pg_try_advisory_lock</c> (non-blocking) via the multiplexing engine, which
    /// returns <see langword="null"/> immediately when the resource is held in a conflicting mode.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">
    /// Thrown when <see cref="DisposeAsync"/> has already been called and the just-acquired engine
    /// handle is dropped to avoid leaking it.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled before the engine returns.
    /// </exception>
    public async ValueTask<ConnectionScopedLockHandle?> TryAcquireAsync(
        string resource,
        string leaseId,
        bool isShared,
        bool observeLoss,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);

        var name = _keyPrefix + resource;
        var strategy = isShared ? _sharedLock : _exclusiveLock;

        // Built per acquire: the engine is a thin readonly wrapper whose shared state lives in the pool, and caching it
        // per resource name grew without bound across a per-entity resource space.
        var engine = new OptimisticConnectionMultiplexingDbDistributedLock(
            name,
            _connectionString,
            _multiplexedConnectionLockPool,
            _keepaliveCadence
        );

        // A zero timeout maps to a single non-blocking try (pg_try_advisory_lock): the provider owns the wait/retry
        // loop, so the engine must never block here.
        var engineHandle = await engine
            .TryAcquireAsync(TimeSpan.Zero, strategy, contextHandle: null, cancellationToken)
            .ConfigureAwait(false);

        if (engineHandle is null)
        {
            return null;
        }

        HeldLock? held = null;
        var ownershipTransferred = false;

        try
        {
#pragma warning disable CA2000 // Ownership transfers to _heldByLockId on success; disposed in finally on failure.
            held = new HeldLock(resource, leaseId, engineHandle, observeLoss);
#pragma warning restore CA2000
            _heldByLockId[leaseId] = held;

            // Close the dispose race: register before re-checking _disposed so either DisposeAsync claims the entry,
            // or we observe _disposed here and remove + drop the engine handle explicitly.
            if (_disposed)
            {
                _heldByLockId.TryRemove(leaseId, out _);
                Ensure.NotDisposed(_disposed, this);
            }

            ownershipTransferred = true;

            return new ConnectionScopedLockHandle(resource, leaseId, ReleaseAsync, held.ConnectionLostToken)
            {
                FencingToken = engineHandle.FencingToken,
            };
        }
        finally
        {
            if (!ownershipTransferred)
            {
                if (held is not null)
                {
                    await held.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    await engineHandle.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    /// <inheritdoc/>
    public async ValueTask ReleaseAsync(
        ConnectionScopedLockHandle handle,
        CancellationToken cancellationToken = default
    )
    {
        await ReleaseAsync(handle.Resource, handle.LeaseId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// If no lock with the given <paramref name="leaseId"/> is registered, the call is a no-op. The
    /// engine handle is disposed with a non-cancellable release path so the advisory lock and
    /// connection are always returned to the pool regardless of caller cancellation.
    /// </remarks>
    public async ValueTask ReleaseAsync(string resource, string leaseId, CancellationToken cancellationToken = default)
    {
        if (!_heldByLockId.TryRemove(leaseId, out var held))
        {
            return;
        }

        // Disposing the engine handle releases the advisory lock and the monitoring registration, then returns the
        // connection to the multiplexing pool (or tears it down on the dedicated path). This must not be abandoned on
        // caller cancellation, so the engine release path uses its own non-cancellable unlock internally.
        await held.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Queries <c>pg_catalog.pg_locks</c> on a freshly-opened connection from the owned data source.
    /// Returns <see langword="true"/> when the granted-lock count for the resource key exceeds zero.
    /// Underlying Npgsql errors propagate to the caller.
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled before the query completes.
    /// </exception>
    public async ValueTask<bool> IsLockedAsync(
        string resource,
        bool? isShared = null,
        CancellationToken cancellationToken = default
    )
    {
        var count = await GetLocksCountAsync(resource, isShared, cancellationToken).ConfigureAwait(false);

        return count > 0;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Queries <c>pg_catalog.pg_locks</c> for the resource key across the current database, optionally
    /// filtered by lock mode (<c>ShareLock</c> or <c>ExclusiveLock</c>). Underlying Npgsql errors
    /// propagate to the caller.
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled before the query completes.
    /// </exception>
    public async ValueTask<long> GetLocksCountAsync(
        string resource,
        bool? isShared = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var key = _CreateKey(resource);

        await using var command = connection.CreateCommand();
        command.CommandTimeout = _commandTimeoutSeconds;
        command.CommandText = $"""
            SELECT COUNT(*)
            FROM pg_catalog.pg_locks l
            JOIN pg_catalog.pg_database d ON d.oid = l.database
            WHERE l.locktype = 'advisory'
              AND l.granted
              AND d.datname = pg_catalog.current_database()
              AND {key.AddLockFilter(command)}
            """;

        if (isShared.HasValue)
        {
            command.CommandText += " AND l.mode = @mode";
            command.Parameters.AddWithValue("mode", isShared.Value ? "ShareLock" : "ExclusiveLock");
        }

        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The lookup is local-only: it scans the in-process <c>_heldByLockId</c> dictionary and does not
    /// query the database. Returns <see langword="null"/> when this process does not hold the resource.
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is already cancelled on entry (checked
    /// synchronously via <see cref="CancellationToken.ThrowIfCancellationRequested"/>).
    /// </exception>
    public ValueTask<string?> GetLocalLeaseIdAsync(string resource, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Direct enumeration instead of .Values.FirstOrDefault's dictionary snapshot per call.
        foreach (var held in _heldByLockId)
        {
            if (string.Equals(held.Value.Resource, resource, StringComparison.Ordinal) && !held.Value.IsLost)
            {
                return ValueTask.FromResult<string?>(held.Value.LeaseId);
            }
        }

        return ValueTask.FromResult<string?>(null);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Local-only: looks the lease up in the in-process registry and checks the engine handle's lost token. The
    /// engine only observes connection death when the lock was acquired with monitoring, so an unmonitored lock whose
    /// connection died silently still reads as held here until its next command fails.
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is already cancelled on entry.
    /// </exception>
    public ValueTask<bool> IsHeldAsync(string resource, string leaseId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var isHeld =
            _heldByLockId.TryGetValue(leaseId, out var held)
            && string.Equals(held.Resource, resource, StringComparison.Ordinal)
            && !held.IsLost;

        return ValueTask.FromResult(isHeld);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Returns only the locks held by this process. Because long resource names are hashed into advisory
    /// integer keys, <c>pg_locks</c> cannot reverse-map them to the original resource name; a
    /// database-wide listing is therefore not possible and the result is limited to the local
    /// in-process tracking dictionary. <see cref="DistributedLockInfo.TimeToLive"/> and
    /// <see cref="DistributedLockInfo.FencingToken"/> are always <see langword="null"/> for advisory locks.
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is already cancelled on entry.
    /// </exception>
    public ValueTask<IReadOnlyList<DistributedLockInfo>> ListActiveLocksAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // pg_locks can answer "is resource X locked?" because the caller supplies the resource key, but it cannot
        // enumerate this provider's resource names across the whole namespace once long keys are hashed into advisory
        // integers. Provider-wide listing therefore remains local-handle only.
        IReadOnlyList<DistributedLockInfo> locks = _heldByLockId
            .Values.Where(static x => !x.IsLost)
            .Select(static x => new DistributedLockInfo
            {
                Resource = x.Resource,
                LeaseId = x.LeaseId,
                TimeToLive = null,
                FencingToken = null,
            })
            .ToList();

        return ValueTask.FromResult(locks);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Returns the in-process count of currently tracked lock handles. Does not query the database.
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is already cancelled on entry.
    /// </exception>
    public ValueTask<long> GetActiveLocksCountAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var count = 0L;

        foreach (var held in _heldByLockId)
        {
            if (!held.Value.IsLost)
            {
                count++;
            }
        }

        return ValueTask.FromResult(count);
    }

    /// <summary>Tears down every held advisory lock. The shared data source is not disposed here.</summary>
    /// <remarks>
    /// A single teardown failure does not strand the remaining locks; all errors are collected and
    /// surfaced after teardown completes. When exactly one error was collected it is rethrown
    /// preserving its original type and stack trace; two or more are wrapped in an
    /// <see cref="AggregateException"/>.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        // Set before draining so a concurrent acquire observes disposal and drops its just-acquired lock rather than
        // registering it after teardown finishes.
        _disposed = true;

        List<Exception>? teardownErrors = null;

        foreach (var leaseId in _heldByLockId.Keys)
        {
#pragma warning disable CA2000 // False positive: the removed HeldLock is unconditionally disposed in the try block immediately below.
            if (!_heldByLockId.TryRemove(leaseId, out var held))
#pragma warning restore CA2000
            {
                continue;
            }

            try
            {
                // Still-registered here means still held without the holder releasing it: cancel LostToken before
                // freeing the advisory lock so active holders observe loss immediately.
                await held.DisposeAsLostAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // A single held lock failing to tear down must not strand the remaining locks
                // (which would leak their connections and advisory locks under No Reset On Close).
                // Collect and surface after every lock has had a chance to dispose.
                (teardownErrors ??= []).Add(exception);
            }
        }

        // The data source is shared and owned by the DI registration; it is not disposed here.

        if (teardownErrors is null)
        {
            return;
        }

        if (teardownErrors.Count == 1)
        {
            // Preserve the original exception type and stack trace; reserve AggregateException for 2+.
            ExceptionDispatchInfo.Capture(teardownErrors[0]).Throw();
        }

        throw new AggregateException(teardownErrors);
    }

    private PostgresDatabaseConnection _CreateConnection(string connectionString)
    {
        // connectionString is the engine's pool key; the storage always opens against its shared connection source so
        // an injected DataSource (with its configuration and pooling) is honored.
        return _dataSource.CreateLockConnection(_timeProvider, _commandTimeoutSeconds);
    }

    private PostgreSqlAdvisoryLockKey _CreateKey(string resource)
    {
        return PostgreSqlAdvisoryLockKey.FromString(_keyPrefix + resource, allowHashing: true);
    }

    /// <summary>
    /// A single held lock: owns the engine handle (which owns the connection lifecycle, the advisory unlock, and the
    /// connection-monitoring registration) and, for monitored locks, a linked loss token source so storage teardown
    /// can cancel <see cref="ConnectionScopedLockHandle.ConnectionLostToken"/> before freeing the advisory lock.
    /// </summary>
    private sealed class HeldLock : IAsyncDisposable
    {
        private readonly IDistributedLease _engineHandle;
        private readonly CancellationTokenSource? _lossTokenSource;
        private int _disposed;

        public HeldLock(string resource, string leaseId, IDistributedLease engineHandle, bool observeLoss)
        {
            Resource = resource;
            LeaseId = leaseId;
            _engineHandle = engineHandle;
            _lossTokenSource = observeLoss
                ? CancellationTokenSource.CreateLinkedTokenSource(engineHandle.LostToken)
                : null;
            ConnectionLostToken = _lossTokenSource?.Token ?? CancellationToken.None;
        }

        public string Resource { get; }

        public string LeaseId { get; }

        public CancellationToken ConnectionLostToken { get; }

        public bool IsLost => ConnectionLostToken.IsCancellationRequested;

        public ValueTask DisposeAsync()
        {
            return _DisposeAsync(signalLost: false);
        }

        public ValueTask DisposeAsLostAsync()
        {
            return _DisposeAsync(signalLost: true);
        }

        private async ValueTask _DisposeAsync(bool signalLost)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                if (signalLost && _lossTokenSource is not null)
                {
                    // Run callbacks before unlocking so holders see loss before another host can acquire, while
                    // suppressing user callback faults so teardown never leaks the advisory lock or connection.
                    await _lossTokenSource.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
            finally
            {
                try
                {
                    await _engineHandle.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    _lossTokenSource?.Dispose();
                }
            }
        }
    }
}
#pragma warning restore CA2100
