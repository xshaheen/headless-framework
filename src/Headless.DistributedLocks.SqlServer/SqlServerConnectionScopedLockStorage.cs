// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Headless.Checks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Headless.DistributedLocks.SqlServer;

/// <summary>
/// <see cref="IConnectionScopedLockStorage"/> implementation backed by SQL Server session-scoped
/// application locks (<c>sys.sp_getapplock @LockOwner = 'Session'</c>). Each held lock owns a dedicated
/// <see cref="SqlConnection"/>; the lock is released explicitly or when the connection closes.
/// </summary>
/// <remarks>
/// <para>
/// This storage does <em>not</em> block server-side (<see cref="BlocksServerSide"/> is
/// <see langword="false"/>): every <see cref="TryAcquireAsync"/> call passes <see cref="TimeSpan.Zero"/>
/// as <c>@LockTimeout</c>, so it is a single non-blocking attempt. Contended acquires are therefore
/// paced by the provider's own retry/wait loop and its <see cref="IReleaseSignal"/> — the in-process
/// polling signal — not by <c>sp_getapplock</c> blocking. (The separate transaction-coupled API on
/// <see cref="SqlServerDistributedLock"/> does pass a real acquire timeout and blocks server-side.)
/// </para>
/// <para>
/// Connection-loss monitoring is implemented via two complementary signals: the connection's
/// <c>StateChange</c> event (clean disconnects) and a periodic liveness probe (silent half-open
/// connections where <c>StateChange</c> never fires). When monitoring is active, loss of the connection
/// cancels the handle's <c>ConnectionLostToken</c>.
/// </para>
/// </remarks>
/// <remarks>
/// Initializes a new instance of <see cref="SqlServerConnectionScopedLockStorage"/> using the
/// resolved <see cref="SqlServerDistributedLockOptions"/> and the supplied <see cref="TimeProvider"/>.
/// </remarks>
/// <param name="options">Resolved options; validated on startup.</param>
/// <param name="lockOptions">Supplies the key prefix in front of every resource name and in the fence sequence name.</param>
/// <param name="storageOptions">Supplies the schema that holds the fence sequence.</param>
/// <param name="timeProvider">Time provider used for liveness-probe timer scheduling.</param>
internal sealed class SqlServerConnectionScopedLockStorage(
    IOptions<SqlServerDistributedLockOptions> options,
    IOptions<DistributedLockOptions> lockOptions,
    IOptions<DistributedLocksStorageOptions> storageOptions,
    TimeProvider timeProvider
) : IConnectionScopedLockStorage, IAsyncDisposable
{
    private readonly SqlServerDistributedLockOptions _options = options.Value;
    private readonly string _keyPrefix = lockOptions.Value.KeyPrefix;

    // Exclusive acquires draw their fencing token in the grant batch, on the session that holds the lock.
    private readonly string? _fenceSequence = options.Value.EnableFencing
        ? SqlServerDistributedLocksSchemaContribution.QualifiedSequence(
            storageOptions.Value.Schema,
            lockOptions.Value.KeyPrefix
        )
        : null;

    private readonly ConcurrentDictionary<string, HeldLock> _heldByLeaseId = new(StringComparer.Ordinal);

    // Deterministic concurrency seam for proving that release serializes behind an active probe. Production
    // leaves this unset; tests can pause a probe after it owns the connection gate without relying on timing.
    internal Func<ValueTask>? ProbeGateAcquiredAsync { get; init; }

    // Failure-injection seam for proving a session whose release failed is never pooled. Production leaves this
    // unset; tests make it throw just before the release command runs.
    internal Func<ValueTask>? BeforeReleaseAsync { get; init; }

    // Failure-injection seam for proving a session whose acquire cleanup failed is never pooled. Production leaves this
    // unset; tests make it throw LockCleanupFailedException after the server granted the lock.
    internal Func<ValueTask>? AfterAcquireSessionAsync { get; init; }

    // Set at the top of DisposeAsync so an acquire racing teardown does not register a lock the teardown snapshot of
    // _heldByLeaseId already iterated past (which would leak its connection and applock).
    private volatile bool _disposed;

    /// <inheritdoc/>
    /// <remarks>
    /// Always <see langword="false"/> for SQL Server. Lock contention is resolved by the caller's retry
    /// loop (paced by the registered <see cref="IReleaseSignal"/>), not by server-side blocking inside
    /// <see cref="TryAcquireAsync"/>, which always issues a zero-timeout single attempt.
    /// </remarks>
    public bool BlocksServerSide => false;

#pragma warning disable CA2000 // The acquired connection is transferred to HeldLock, which owns disposal.
    /// <inheritdoc/>
    /// <remarks>
    /// Opens a dedicated <see cref="SqlConnection"/> per lock. Invokes
    /// <c>sys.sp_getapplock @LockOwner = 'Session'</c> with a zero timeout (single, non-blocking attempt).
    /// When <paramref name="observeLoss"/> is <see langword="true"/>, starts the liveness probe timer at
    /// <see cref="SqlServerDistributedLockOptions.ConnectionProbeInterval"/>. Throws
    /// <see cref="ObjectDisposedException"/> without opening a connection when the storage has been disposed.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">Thrown when this storage instance has been disposed.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled during connection open or lock acquisition.</exception>
    public async ValueTask<ConnectionScopedLockHandle?> TryAcquireAsync(
        string resource,
        string leaseId,
        bool isShared,
        bool observeLoss,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);

        var encodedResource = _CreateResource(resource);
        HeldLock? held = null;
        var ownershipTransferred = false;
        var acquired = false;
        var cleanupFailed = false;

        try
        {
            var connection = _options.CreateConnection();

            // Build the HeldLock before opening so its StateChange handler and active probe are wired before any
            // command runs: a connection break observed between open and acquire then still cancels the lost token,
            // closing the gap where a clean disconnect could be missed.
            held = new HeldLock(
                resource,
                encodedResource,
                leaseId,
                isShared,
                connection,
                _options.CommandTimeout,
                _options.ConnectionProbeInterval,
                timeProvider,
                ProbeGateAcquiredAsync
            );

            await connection.OpenAutonomousAsync(cancellationToken).ConfigureAwait(false);

            LockFencingToken? fencingToken;

            try
            {
                (acquired, fencingToken) = await SqlServerApplicationLock
                    .TryAcquireSessionAsync(
                        connection,
                        encodedResource,
                        isShared,
                        TimeSpan.Zero,
                        _options.CommandTimeout,
                        isShared ? null : _fenceSequence,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (AfterAcquireSessionAsync is not null)
                {
                    await AfterAcquireSessionAsync().ConfigureAwait(false);
                }
            }
            catch (LockCleanupFailedException)
            {
                // The server may have granted the lock and releasing it failed, so the session must not be pooled.
                cleanupFailed = true;

                throw;
            }

            if (!acquired)
            {
                return null;
            }

            _heldByLeaseId[leaseId] = held;

            // Close the dispose race: if teardown has begun, the just-acquired lock would be missed by the teardown
            // snapshot, leaking its connection and applock. Drop it explicitly instead of leaving it registered.
            if (_disposed)
            {
                _heldByLeaseId.TryRemove(leaseId, out _);
                Ensure.NotDisposed(_disposed, this);
            }

            // Begin active liveness probing only once the lock is held and registered, so a silent half-open
            // connection (no RST, no in-flight command) surfaces as a lost token instead of going unnoticed.
            if (observeLoss)
            {
                held.StartMonitoring();
            }

            ownershipTransferred = true;

            return new ConnectionScopedLockHandle(
                resource,
                leaseId,
                ReleaseAsync,
                observeLoss ? held.ConnectionLostToken : CancellationToken.None
            )
            {
                FencingToken = fencingToken,
            };
        }
        finally
        {
            if (!ownershipTransferred && held is not null)
            {
                // If the session already holds the applock (e.g. dispose race or post-acquire failure), clear the
                // pool so the connection is never returned to SqlClient still holding the session lock.
                await held.DisposeAsync(broken: cleanupFailed || acquired).ConfigureAwait(false);
            }
        }
    }
#pragma warning restore CA2000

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
    /// Acquires the per-connection serialization gate before issuing <c>sys.sp_releaseapplock</c> so the
    /// release command never races the active liveness probe on the same <see cref="SqlConnection"/>.
    /// A no-op when no lock is registered for <paramref name="leaseId"/>.
    /// </remarks>
#pragma warning disable CA2000 // False positive: the finally always disposes held; the analyzer does not recognize the DisposeAsync(bool) overload as a dispose.
    public async ValueTask ReleaseAsync(string resource, string leaseId, CancellationToken cancellationToken = default)
    {
        if (!_heldByLeaseId.TryRemove(leaseId, out var held))
        {
            return;
        }

        // Capture before the first await while still synchronously on the caller's task/thread, so a LostToken
        // callback that synchronously releases or disposes its handle never deadlocks waiting on itself in _DisposeAsync.
        var isCalledFromLossCallback = held.IsCalledFromLossCallback;
        var releaseFailed = true;

        try
        {
            // Serialize against the active liveness probe so two commands never run concurrently on the connection.
            await held.AcquireConnectionGateAsync().ConfigureAwait(false);

            try
            {
                if (BeforeReleaseAsync is not null)
                {
                    await BeforeReleaseAsync().ConfigureAwait(false);
                }

                if (held.Connection.State == ConnectionState.Open)
                {
                    await SqlServerApplicationLock
                        .ReleaseSessionAsync(
                            held.Connection,
                            held.EncodedResource,
                            _options.CommandTimeout,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                }

                releaseFailed = false;
            }
            finally
            {
                held.ReleaseConnectionGate();
            }
        }
        finally
        {
            // The caller asked for the release, so the lock was not lost and neither path cancels
            // ConnectionLostToken; cancelling here would fire every consumer's LostToken registration on the
            // success path of an ordinary `await using`. A failed release may have left the application lock held
            // on this session, so that session is ended instead of returned to the pool, where it would keep it.
            await held.DisposeAsync(broken: releaseFailed, isCalledFromLossCallback).ConfigureAwait(false);
        }
    }
#pragma warning restore CA2000

    /// <inheritdoc/>
    /// <remarks>
    /// First checks the in-process registry. If not held locally, opens a short-lived connection and
    /// queries <c>APPLOCK_TEST</c> to detect remote holders. <paramref name="isShared"/>
    /// <see langword="null"/> tests whether any mode blocks an exclusive acquire.
    /// </remarks>
    public async ValueTask<bool> IsLockedAsync(
        string resource,
        bool? isShared = null,
        CancellationToken cancellationToken = default
    )
    {
        // Direct enumeration: .Values.Any snapshots the whole dictionary into a List per call.
        bool local = false;

        foreach (var held in _heldByLeaseId)
        {
            if (
                string.Equals(held.Value.Resource, resource, StringComparison.Ordinal)
                && (!isShared.HasValue || held.Value.IsShared == isShared.Value)
                && !held.Value.ConnectionLostToken.IsCancellationRequested
            )
            {
                local = true;

                break;
            }
        }

        return local || await _IsLockedInDatabaseAsync(resource, isShared, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Counts holders of <paramref name="resource"/>. Local (same-process) holders are counted exactly. Remote
    /// holders are reported as presence only: <c>sp_getapplock</c> exposes the current lock mode via
    /// <c>APPLOCK_TEST</c> but no holder count, so any number of remote shared readers collapses to <c>1</c>.
    /// Callers needing an exact cross-process reader count cannot get it from this backend — unlike the Postgres
    /// provider, which counts <c>pg_locks</c> rows directly. Use this as a held / not-held signal for remote locks.
    /// </summary>
    public async ValueTask<long> GetLocksCountAsync(
        string resource,
        bool? isShared = null,
        CancellationToken cancellationToken = default
    )
    {
        var localCount = 0L;

        foreach (var held in _heldByLeaseId)
        {
            if (
                string.Equals(held.Value.Resource, resource, StringComparison.Ordinal)
                && (!isShared.HasValue || held.Value.IsShared == isShared.Value)
                && !held.Value.ConnectionLostToken.IsCancellationRequested
            )
            {
                localCount++;
            }
        }

        if (localCount > 0)
        {
            return localCount;
        }

        // Remote holders: APPLOCK_TEST is boolean, so this is presence-only (0 or 1), never an exact remote count.
        return await _IsLockedInDatabaseAsync(resource, isShared, cancellationToken).ConfigureAwait(false) ? 1 : 0;
    }

    /// <inheritdoc/>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public ValueTask<string?> GetLocalLeaseIdAsync(string resource, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Direct enumeration instead of .Values.FirstOrDefault's dictionary snapshot per call.
        foreach (var held in _heldByLeaseId)
        {
            if (
                string.Equals(held.Value.Resource, resource, StringComparison.Ordinal)
                && !held.Value.ConnectionLostToken.IsCancellationRequested
            )
            {
                return ValueTask.FromResult<string?>(held.Key);
            }
        }

        return ValueTask.FromResult<string?>(null);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Local-only: looks the lease up in the in-process registry and checks the held connection's lost token, which
    /// the connection's <c>StateChange</c> cancels on every held lock and the active probe cancels on monitored ones.
    /// A silently half-open connection on an unmonitored lock still reads as held until its next command fails.
    /// </remarks>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public ValueTask<bool> IsHeldAsync(string resource, string leaseId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var isHeld =
            _heldByLeaseId.TryGetValue(leaseId, out var held)
            && string.Equals(held.Resource, resource, StringComparison.Ordinal)
            && !held.ConnectionLostToken.IsCancellationRequested;

        return ValueTask.FromResult(isHeld);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Returns only locks held by this process. Remote holders are not enumerable because the SQL Server
    /// backend does not expose a reversible mapping from <c>sp_getapplock</c> resources to logical names.
    /// <see cref="DistributedLockInfo.TimeToLive"/> and <see cref="DistributedLockInfo.FencingToken"/> are
    /// always <see langword="null"/> for session-scoped SQL Server locks.
    /// </remarks>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public ValueTask<IReadOnlyList<DistributedLockInfo>> ListActiveLocksAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var locks = new List<DistributedLockInfo>();

        foreach (var held in _heldByLeaseId)
        {
            if (held.Value.ConnectionLostToken.IsCancellationRequested)
            {
                continue;
            }

            locks.Add(
                new DistributedLockInfo
                {
                    Resource = held.Value.Resource,
                    LeaseId = held.Value.LeaseId,
                    TimeToLive = null,
                    FencingToken = null,
                }
            );
        }

        return ValueTask.FromResult<IReadOnlyList<DistributedLockInfo>>(locks);
    }

    /// <inheritdoc/>
    /// <remarks>Returns the count of locks held by this process only; remote holders are not counted.</remarks>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public ValueTask<long> GetActiveLocksCountAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var count = 0L;

        foreach (var held in _heldByLeaseId)
        {
            if (!held.Value.ConnectionLostToken.IsCancellationRequested)
            {
                count++;
            }
        }

        return ValueTask.FromResult(count);
    }

    /// <summary>
    /// Releases all held locks by disposing each <see cref="HeldLock"/> and its associated
    /// <see cref="SqlConnection"/>. Sets <c>_disposed</c> before iterating so concurrent acquires detect
    /// teardown and drop any lock they just obtained. Any lock still held at this point is dropped without
    /// its holder asking, so each one's <c>LostToken</c> is cancelled.
    /// </summary>
    /// <exception cref="AggregateException">Thrown when one or more <see cref="HeldLock"/> disposals fail; all locks are attempted regardless.</exception>
    public async ValueTask DisposeAsync()
    {
        // Set before the snapshot iteration so a concurrent acquire observes disposal and drops its just-acquired
        // lock rather than registering it after the teardown loop has already passed it.
        _disposed = true;

        List<Exception>? teardownErrors = null;

        foreach (var leaseId in _heldByLeaseId.Keys)
        {
            // Claim ownership atomically so a concurrent ReleaseAsync that already removed this entry can finish
            // cleanly without its connection or gate being disposed underneath it.
#pragma warning disable CA2000 // False positive: DisposeAsLostAsync unconditionally disposes the removed HeldLock immediately below.
            if (!_heldByLeaseId.TryRemove(leaseId, out var held))
#pragma warning restore CA2000
            {
                continue;
            }

            try
            {
                // Still-registered here means still held: a released lock has already been removed from
                // the registry by ReleaseAsync. Signal loss, and end the session so the applock goes with it.
                await held.DisposeAsLostAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                (teardownErrors ??= []).Add(exception);
            }
        }

        if (teardownErrors is not null)
        {
            throw new AggregateException(teardownErrors);
        }
    }

    private string _CreateResource(string resource)
    {
        return SqlServerResourceName.Encode(_keyPrefix + resource);
    }

    private async ValueTask<bool> _IsLockedInDatabaseAsync(
        string resource,
        bool? isShared,
        CancellationToken cancellationToken
    )
    {
        await using var connection = _options.CreateConnection();
        await connection.OpenAutonomousAsync(cancellationToken).ConfigureAwait(false);

        var encodedResource = _CreateResource(resource);

        if (isShared is null)
        {
            return !await _CanAcquireAsync(
                    connection,
                    encodedResource,
                    SqlServerApplicationLock.ExclusiveLockMode,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        if (isShared.Value)
        {
            var canAcquireShared = await _CanAcquireAsync(
                    connection,
                    encodedResource,
                    SqlServerApplicationLock.SharedLockMode,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (!canAcquireShared)
            {
                return false;
            }

            return !await _CanAcquireAsync(
                    connection,
                    encodedResource,
                    SqlServerApplicationLock.ExclusiveLockMode,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return !await _CanAcquireAsync(
                connection,
                encodedResource,
                SqlServerApplicationLock.SharedLockMode,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async ValueTask<bool> _CanAcquireAsync(
        SqlConnection connection,
        string encodedResource,
        string lockMode,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = SqlServerApplicationLock.GetCommandTimeoutSeconds(
            TimeSpan.Zero,
            _options.CommandTimeout
        );
        command.CommandText = "SELECT APPLOCK_TEST(N'public', @resource, @lockMode, N'Session');";
        command.Parameters.AddWithValue("resource", encodedResource);
        command.Parameters.AddWithValue(nameof(lockMode), lockMode);

        return Convert.ToInt32(
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture
            ) == 1;
    }

    /// <summary>
    /// A single held session-scoped lock. Owns the dedicated <see cref="SqlConnection"/> and backs the handle's
    /// connection-lost token with two complementary signals: the connection's <c>StateChange</c>
    /// event (clean disconnects) and an active bounded-timeout liveness probe (silent half-open death — a network
    /// drop with no RST where <c>StateChange</c> alone never fires until the next real query). This mirrors the
    /// intent of <c>ConnectionMonitor</c> used by the multiplexing engine providers, which the raw-connection
    /// SqlServer storage cannot reuse directly.
    /// </summary>
    private sealed class HeldLock : IAsyncDisposable
    {
        private readonly CancellationTokenSource _lostTokenSource = new();
        private readonly Lock _lossSync = new();
        private readonly TimeProvider _timeProvider;

        // Bounds how long a silently-dead connection goes unreported.
        private readonly TimeSpan _probeInterval;
        private readonly int _probeCommandTimeoutSeconds;
        private readonly Func<ValueTask>? _probeGateAcquiredAsync;

        // Serializes the active probe against release so two commands never run concurrently on the SqlConnection.
        private readonly SemaphoreSlim _connectionGate = new(1, 1);

        private ITimer? _probeTimer;
        private Task? _probeTask;
        private Task? _lossCancellationTask;
        private bool _lossSourceDisposed;
        private int _disposed;
        private int _probing;

        public HeldLock(
            string resource,
            string encodedResource,
            string leaseId,
            bool isShared,
            SqlConnection connection,
            TimeSpan commandTimeout,
            TimeSpan probeInterval,
            TimeProvider timeProvider,
            Func<ValueTask>? probeGateAcquiredAsync
        )
        {
            Resource = resource;
            EncodedResource = encodedResource;
            LeaseId = leaseId;
            IsShared = isShared;
            Connection = connection;
            ConnectionLostToken = _lostTokenSource.Token;
            _timeProvider = timeProvider;
            _probeInterval = probeInterval;
            _probeGateAcquiredAsync = probeGateAcquiredAsync;
            _probeCommandTimeoutSeconds = SqlServerApplicationLock.GetCommandTimeoutSeconds(commandTimeout);

            // Subscribe before the connection opens so a break observed at any point cancels the lost token.
            connection.StateChange += OnStateChanged;
        }

        public string Resource { get; }
        public string EncodedResource { get; }
        public string LeaseId { get; }
        public bool IsShared { get; }
        public SqlConnection Connection { get; }

        // Captured once so a renewal that races release can still read it: CancellationTokenSource.Token throws after
        // Dispose, while IsCancellationRequested on an already-captured token does not.
        public CancellationToken ConnectionLostToken { get; }

        public bool IsCalledFromLossCallback =>
            Volatile.Read(ref _lossCancellationTask) is { } lossTask && Task.CurrentId == lossTask.Id;

        public void StartMonitoring()
        {
            // Synchronize with _DisposeAsync so a concurrent teardown can never miss a newly created timer
            // and leak both the periodic callback and the HeldLock/SqlConnection it roots.
            lock (_lossSync)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                _probeTimer = _timeProvider.CreateTimer(
                    static state => ((HeldLock)state!)._ProbeFireAndForget(),
                    this,
                    _probeInterval,
                    _probeInterval
                );
            }
        }

        public void OnStateChanged(object sender, StateChangeEventArgs args)
        {
            if (args.CurrentState is ConnectionState.Broken or ConnectionState.Closed)
            {
                _TrySignalLoss(fromDisposeAsLost: false, out _);
            }
        }

        private bool _TrySignalLoss(bool fromDisposeAsLost, out Task? lossTask)
        {
            Task? taskToStart = null;

            lock (_lossSync)
            {
                if (_lossCancellationTask is not null)
                {
                    lossTask = _lossCancellationTask;
                }
                else if (_lossSourceDisposed || (!fromDisposeAsLost && Volatile.Read(ref _disposed) != 0))
                {
                    lossTask = null;

                    return false;
                }
                else
                {
                    // Dispatch Cancel() off-thread so neither OnStateChanged (which may fire inside a probe holding
                    // _connectionGate) nor _ProbeAsync (which _DisposeAsync awaits) blocks on user callbacks.
                    taskToStart = new Task(
                        static state =>
                        {
                            try
                            {
                                ((CancellationTokenSource)state!).Cancel();
                            }
#pragma warning disable ERP022 // Callback exceptions must not fault the background loss task or block teardown.
                            catch (AggregateException) { }
#pragma warning restore ERP022
                        },
                        _lostTokenSource,
                        CancellationToken.None,
                        TaskCreationOptions.DenyChildAttach
                    );

                    Volatile.Write(ref _lossCancellationTask, taskToStart);
                    lossTask = taskToStart;
                }
            }

            taskToStart?.Start(TaskScheduler.Default);

            return true;
        }

        private void _ProbeFireAndForget()
        {
            // Skip if a previous probe is still running; the timer fires on a fresh cadence next tick.
            if (Interlocked.CompareExchange(ref _probing, 1, 0) != 0)
            {
                return;
            }

            Volatile.Write(ref _probeTask, _ProbeAsync());
        }

        private async Task _ProbeAsync()
        {
            try
            {
                if (Volatile.Read(ref _disposed) != 0 || ConnectionLostToken.IsCancellationRequested)
                {
                    return;
                }

                // Zero-wait gate: if release (or another probe) holds the connection, skip this tick rather than
                // queueing a concurrent command on the non-thread-safe SqlConnection.
                if (!await _connectionGate.WaitAsync(TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false))
                {
                    return;
                }

                try
                {
                    if (_probeGateAcquiredAsync is not null)
                    {
                        await _probeGateAcquiredAsync().ConfigureAwait(false);
                    }

                    if (Connection.State != ConnectionState.Open)
                    {
                        return;
                    }

                    await using var command = Connection.CreateCommand();
                    command.CommandTimeout = _probeCommandTimeoutSeconds;
                    command.CommandText = "SELECT 1 /* Headless distributed-lock connection liveness probe */;";
                    await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    _connectionGate.Release();
                }
            }
#pragma warning disable ERP022 // Any probe failure means the connection is dead; surface loss via the lost token.
            catch
            {
                _TrySignalLoss(fromDisposeAsLost: false, out _);
            }
#pragma warning restore ERP022
            finally
            {
                Interlocked.Exchange(ref _probing, 0);
            }
        }

        public async ValueTask AcquireConnectionGateAsync()
        {
            await _connectionGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        public void ReleaseConnectionGate()
        {
            _connectionGate.Release();
        }

        /// <summary>
        /// Tears the held lock down without claiming loss: closes the connection and disposes the probe
        /// timer, leaving <see cref="ConnectionLostToken"/> uncancelled. This is the clean-teardown path
        /// (explicit release, or an acquire that never handed the handle to a caller). A clean release is
        /// not lease loss, so <c>LostToken</c> registrations must not fire — mirroring the core
        /// <c>DistributedLockHandleBase</c>, which stops its monitor on release, and the Postgres
        /// connection-scoped path, which disposes its registration without cancelling it.
        /// </summary>
        public ValueTask DisposeAsync()
        {
            return DisposeAsync(broken: false);
        }

        /// <summary>
        /// The clean teardown of <see cref="DisposeAsync()"/>, or, when <paramref name="broken"/> is set, the teardown of
        /// a connection whose session may still hold the application lock after a failed release or acquire cleanup.
        /// A broken connection's pool is cleared first so the driver closes the session instead of reusing it; that also
        /// drops every idle connection in the pool, an accepted cost on this failure path and on the provider teardown of
        /// <see cref="DisposeAsLostAsync"/>.
        /// </summary>
        public ValueTask DisposeAsync(bool broken, bool isCalledFromLossCallback = false)
        {
            return _DisposeAsync(signalLost: false, clearPool: broken, isCalledFromLossCallback);
        }

        /// <summary>
        /// Tears the held lock down as a <em>loss</em>: cancels <see cref="ConnectionLostToken"/> before
        /// closing the connection. Used when the provider itself is being torn down while this lock is
        /// still held — the applock goes away without its holder asking, which is exactly what
        /// <c>LostToken</c> exists to report.
        /// </summary>
        /// <remarks>
        /// No <c>sp_releaseapplock</c> is issued: the connection may be the one a failed probe just found unresponsive,
        /// and a release round trip on it could stall teardown for a full command timeout. The session still holds the
        /// application lock, though, so the pool is cleared as on the broken path: the driver then closes the session
        /// instead of pooling it, and the server frees the lock.
        /// </remarks>
        public ValueTask DisposeAsLostAsync()
        {
            return _DisposeAsync(signalLost: true, clearPool: true, isCalledFromLossCallback: false);
        }

        private async ValueTask _DisposeAsync(bool signalLost, bool clearPool, bool isCalledFromLossCallback)
        {
            isCalledFromLossCallback |= IsCalledFromLossCallback;

            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            ITimer? probeTimer;

            lock (_lossSync)
            {
                probeTimer = _probeTimer;
                _probeTimer = null;
            }

            if (probeTimer is not null)
            {
                await probeTimer.DisposeAsync().ConfigureAwait(false);
            }

            // The timer callback only launches the probe, so disposing the timer does not wait for one already on the
            // connection: a probe that took the gate after release freed it would otherwise run its command, release the
            // gate, and touch the token source after all three are disposed underneath it. The probe catches its own
            // failures; its outcome matters here only as "finished".
            if (Volatile.Read(ref _probeTask) is { } probe)
            {
                await probe.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            // Unsubscribe before closing the connection so the imminent StateChange to Closed is not
            // mistaken for connection death.
            Connection.StateChange -= OnStateChanged;

            Task? lossTask;

            if (signalLost)
            {
                _TrySignalLoss(fromDisposeAsLost: true, out lossTask);
            }
            else
            {
                lock (_lossSync)
                {
                    lossTask = _lossCancellationTask;
                    if (lossTask is null)
                    {
                        _lossSourceDisposed = true;
                    }
                }
            }

            if (lossTask is null)
            {
                _lostTokenSource.Dispose();
            }
            else if (!signalLost || isCalledFromLossCallback)
            {
                // ReleaseAsync runs inside ConnectionScopedDistributedLockHandle._gate, so awaiting lossTask here
                // would AB-BA deadlock with a LostToken callback that synchronously calls handle.ReleaseAsync() or
                // handle.DisposeAsync(). Defer _lostTokenSource disposal until Cancel() finishes iterating callbacks.
                _ = lossTask.ContinueWith(
                    static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                    _lostTokenSource,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
            }
            else
            {
                await lossTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                _lostTokenSource.Dispose();
            }

            _connectionGate.Dispose();

            // A closed or broken connection's session is already gone, so it holds no lock and is not pooled.
            if (clearPool && Connection.State is not (ConnectionState.Closed or ConnectionState.Broken))
            {
                SqlConnection.ClearPool(Connection);
            }

            await Connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
