// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Data.SqlClient;

namespace Headless.DistributedLocks.SqlServer;

#pragma warning disable CA2100 // SQL text is fixed except the lock owner, selected from Session/Transaction constants, and the fence sequence, built from validated and quoted identifiers.
/// <summary>
/// Low-level helpers that issue <c>sys.sp_getapplock</c> / <c>sys.sp_releaseapplock</c> and
/// <c>APPLOCK_MODE</c> T-SQL calls on behalf of the SQL Server distributed-lock provider.
/// All acquire paths encode the resource before calling these helpers.
/// </summary>
internal static class SqlServerApplicationLock
{
    /// <summary>Lock mode string for exclusive (writer) locks passed to <c>sp_getapplock @LockMode</c>.</summary>
    public const string ExclusiveLockMode = "Exclusive";

    /// <summary>Lock mode string for shared (reader) locks passed to <c>sp_getapplock @LockMode</c>.</summary>
    public const string SharedLockMode = "Shared";

    private const string _SessionOwner = "Session";
    private const string _TransactionOwner = "Transaction";
    private const int _HeldModeQueryChunkSize = 500;

    /// <summary>
    /// Attempts to acquire a session-scoped application lock on <paramref name="resource"/> using
    /// <c>sys.sp_getapplock @LockOwner = 'Session'</c>. The lock survives transaction boundaries and is
    /// released explicitly via <see cref="ReleaseSessionAsync"/> or when the connection closes.
    /// When the acquire command fails or is cancelled, a lock the server granted before the client gave up is
    /// released before the failure propagates.
    /// </summary>
    /// <param name="connection">Open SQL Server connection on which to execute the lock command.</param>
    /// <param name="resource">Encoded resource name (must already be within the 255-character limit).</param>
    /// <param name="isShared"><see langword="true"/> for a shared lock; <see langword="false"/> for exclusive.</param>
    /// <param name="acquireTimeout">
    /// Maximum time to wait for the lock. Converted to milliseconds and passed as <c>@LockTimeout</c>.
    /// <see cref="Timeout.InfiniteTimeSpan"/> maps to <c>-1</c> (wait forever).
    /// <see cref="TimeSpan.Zero"/> or negative maps to <c>0</c> (try-once, no wait).
    /// </param>
    /// <param name="commandTimeout">ADO.NET command timeout for the SQL command.</param>
    /// <param name="fenceSequence">
    /// The quoted, schema-qualified fence sequence to draw a fencing token from in the same batch that takes the lock, or
    /// <see langword="null"/> to issue no token. Drawing it in the grant batch, on the holding session, means a session
    /// that dies before the batch returns never holds a token.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the acquisition attempt.</param>
    /// <returns>
    /// <c>Acquired</c> is <see langword="true"/> if the lock was acquired and <see langword="false"/> if the resource is
    /// held in a conflicting mode and the acquire timeout was reached (including re-entrant attempts with a
    /// non-infinite timeout, which return <see langword="false"/> rather than blocking). <c>FencingToken</c> is the token
    /// drawn with a granted lock when <paramref name="fenceSequence"/> is set, otherwise <see langword="null"/>.
    /// </returns>
    /// <exception cref="ArgumentException">Thrown when SQL Server rejects the resource name or lock mode parameters (<c>sp_getapplock</c> returns -999).</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when a re-entrant infinite wait would deadlock (code 103 with infinite timeout), when SQL
    /// Server returns an unsupported upgradeable lock mode (code 104), or when an unexpected
    /// <c>sp_getapplock</c> return code is received.
    /// </exception>
    /// <exception cref="DistributedLockDeadlockException">Thrown when SQL Server detects a deadlock (<c>sp_getapplock</c> returns -3).</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> fires or SQL Server cancels the wait (<c>sp_getapplock</c> returns -2).</exception>
    /// <exception cref="LockCleanupFailedException">Thrown when the acquire failed and releasing what it may have been granted failed too.</exception>
    public static async ValueTask<(bool Acquired, LockFencingToken? FencingToken)> TryAcquireSessionAsync(
        SqlConnection connection,
        string resource,
        bool isShared,
        TimeSpan acquireTimeout,
        TimeSpan commandTimeout,
        string? fenceSequence,
        CancellationToken cancellationToken = default
    )
    {
        // A session acquire always runs on a connection that holds nothing for this resource (the storage dedicates
        // one per lock), so whatever a failed acquire leaves held is this acquire's own grant.
        var (result, fence) = await _ExecuteAcquireAsync(
                connection,
                transaction: null,
                resource,
                isShared,
                _SessionOwner,
                acquireTimeout,
                commandTimeout,
                fenceSequence,
                cancellationToken
            )
            .ConfigureAwait(false);

        var acquired = MapAcquireResult(resource, result, acquireTimeout, cancellationToken);

        return (acquired, acquired && fence is { } value ? new LockFencingToken(value) : null);
    }

    /// <summary>
    /// Attempts to acquire an exclusive transaction-scoped application lock on <paramref name="resource"/> using
    /// <c>sys.sp_getapplock @LockOwner = 'Transaction'</c>. The lock is automatically released when
    /// <paramref name="transaction"/> commits or rolls back. The transaction is the owner, so a lock it already holds
    /// is reported as acquired. When the acquire command fails or is cancelled, a lock the server granted before the
    /// client gave up is released before the failure propagates.
    /// </summary>
    /// <param name="transaction">
    /// Active SQL Server transaction that will own the lock. Its associated connection must be open.
    /// </param>
    /// <param name="resource">Encoded resource name (must already be within the 255-character limit).</param>
    /// <param name="acquireTimeout">
    /// Maximum time to wait for the lock. Converted to milliseconds and passed as <c>@LockTimeout</c>.
    /// <see cref="Timeout.InfiniteTimeSpan"/> maps to <c>-1</c> (wait forever).
    /// <see cref="TimeSpan.Zero"/> or negative maps to <c>0</c> (try-once, no wait).
    /// </param>
    /// <param name="commandTimeout">ADO.NET command timeout for the SQL command.</param>
    /// <param name="cancellationToken">Token used to cancel the acquisition attempt.</param>
    /// <returns>
    /// <see langword="true"/> if the lock was acquired; <see langword="false"/> if the resource is held in
    /// a conflicting mode and the acquire timeout was reached.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <paramref name="transaction"/> has no associated open connection (already committed,
    /// rolled back, or disposed), when SQL Server returns an unsupported upgradeable lock mode (code 104), or when
    /// an unexpected <c>sp_getapplock</c> return code is received.
    /// </exception>
    /// <exception cref="ArgumentException">Thrown when SQL Server rejects the resource name or lock mode parameters (<c>sp_getapplock</c> returns -999).</exception>
    /// <exception cref="DistributedLockDeadlockException">Thrown when SQL Server detects a deadlock (<c>sp_getapplock</c> returns -3).</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> fires or SQL Server cancels the wait (<c>sp_getapplock</c> returns -2).</exception>
    /// <exception cref="LockCleanupFailedException">Thrown when the acquire failed and releasing what it may have been granted failed too.</exception>
    public static async ValueTask<bool> TryAcquireTransactionAsync(
        SqlTransaction transaction,
        string resource,
        bool isShared,
        TimeSpan acquireTimeout,
        TimeSpan commandTimeout,
        string? logicalResource = null,
        CancellationToken cancellationToken = default
    )
    {
        var connection = _RequireConnection(transaction);

        // Its own round trip, not a guard inside the acquire batch: a failed acquire releases whatever the
        // transaction holds afterwards, which is only safe when the transaction is known to have held nothing before.
        var heldMode = await _GetHeldTransactionModeAsync(
                connection,
                transaction,
                resource,
                commandTimeout,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (_IsTransactionModeSatisfied(heldMode, isShared))
        {
            return true;
        }

        if (!string.Equals(heldMode, "NoLock", StringComparison.OrdinalIgnoreCase))
        {
            throw _SharedToExclusiveUpgradeNotSupported(logicalResource ?? resource);
        }

        var (result, _) = await _ExecuteAcquireAsync(
                connection,
                transaction,
                resource,
                isShared,
                _TransactionOwner,
                acquireTimeout,
                commandTimeout,
                fenceSequence: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        return MapAcquireResult(resource, result, acquireTimeout, cancellationToken);
    }

    /// <summary>
    /// Translates a raw <c>sp_getapplock</c> return code into a Boolean success flag or the appropriate
    /// exception. Return codes and their meanings: 0/1 = acquired; -1 = timeout (returns
    /// <see langword="false"/>); -2 = cancelled; -3 = deadlock; -999 = invalid parameters; 103 =
    /// the owner already holds the lock, reached only by a session acquire (returns <see langword="false"/> unless
    /// the acquire timeout is infinite, which would deadlock); 104 = unsupported mode.
    /// </summary>
    /// <param name="resource">Resource name, used in exception messages.</param>
    /// <param name="result">Raw integer returned by <c>sp_getapplock</c>.</param>
    /// <param name="acquireTimeout">Acquire timeout in effect; used to detect infinite re-entrant waits.</param>
    /// <param name="cancellationToken">Token embedded into the <see cref="OperationCanceledException"/> when result is -2.</param>
    /// <returns><see langword="true"/> if the lock was acquired (result ≥ 0, excluding re-entrant cases); <see langword="false"/> if the resource is contended and the timeout elapsed.</returns>
    /// <exception cref="OperationCanceledException">Thrown when result is -2 (SQL Server cancelled the wait).</exception>
    /// <exception cref="DistributedLockDeadlockException">Thrown when result is -3 (deadlock detected).</exception>
    /// <exception cref="ArgumentException">Thrown when result is -999 (invalid resource or mode parameters).</exception>
    /// <exception cref="InvalidOperationException">Thrown when result is 103 with an infinite acquire timeout (re-entrant infinite wait), result is 104 (unsupported mode), or result is any other unrecognized negative value.</exception>
    internal static bool MapAcquireResult(
        string resource,
        int result,
        TimeSpan acquireTimeout,
        CancellationToken cancellationToken = default
    )
    {
        return result switch
        {
            -1 => false,
            -2 => throw new OperationCanceledException(
                $"SQL Server cancelled distributed lock acquisition for '{resource}'.",
                cancellationToken
            ),
            -3 => throw new DistributedLockDeadlockException(resource),
            -999 => throw new ArgumentException(
                $"SQL Server rejected distributed lock resource '{resource}' or lock mode parameters.",
                nameof(resource)
            ),
            103 when acquireTimeout == Timeout.InfiniteTimeSpan => throw new InvalidOperationException(
                $"SQL Server connection already holds distributed lock '{resource}'; an infinite re-entrant wait would hang."
            ),
            103 => false,
            104 => throw new InvalidOperationException(
                $"SQL Server rejected unsupported upgradeable distributed lock mode for '{resource}'."
            ),
            >= 0 => true,
            _ => throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"SQL Server returned unexpected sp_getapplock result {result} for distributed lock '{resource}'."
                )
            ),
        };
    }

    /// <summary>
    /// Releases the session-scoped application lock on <paramref name="resource"/> via
    /// <c>sys.sp_releaseapplock @LockOwner = 'Session'</c>. A no-op when the connection is not open or
    /// the lock is not currently held (<c>APPLOCK_MODE</c> is <c>NoLock</c>).
    /// </summary>
    /// <param name="connection">The SQL Server connection that holds the session-scoped lock.</param>
    /// <param name="resource">Encoded resource name to release.</param>
    /// <param name="commandTimeout">ADO.NET command timeout for the release command.</param>
    /// <param name="cancellationToken">Token used to cancel the release command.</param>
    /// <remarks>Underlying <see cref="Microsoft.Data.SqlClient.SqlException"/> errors from the release command propagate to the caller.</remarks>
    public static async ValueTask ReleaseSessionAsync(
        SqlConnection connection,
        string resource,
        TimeSpan commandTimeout,
        CancellationToken cancellationToken = default
    )
    {
        if (connection.State != System.Data.ConnectionState.Open)
        {
            return;
        }

        await using var command = _CreateReleaseIfHeldCommand(
            connection,
            transaction: null,
            resource,
            _SessionOwner,
            commandTimeout
        );
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Synchronous form of <see cref="TryAcquireTransactionAsync"/> for callers on a synchronous path, such as an
    /// EF Core <c>SavingChanges</c> interceptor. Same return codes and exceptions; no cancellation token, so the
    /// wait is bounded only by <paramref name="acquireTimeout"/> and <paramref name="commandTimeout"/>.
    /// </summary>
    /// <param name="transaction">Open SQL Server transaction that will own the lock.</param>
    /// <param name="resource">Encoded resource name.</param>
    /// <param name="acquireTimeout">Maximum time to wait for the lock; passed as <c>@LockTimeout</c>.</param>
    /// <param name="commandTimeout">ADO.NET command timeout for the SQL command.</param>
    /// <returns><see langword="true"/> if the lock was acquired or the transaction already held it; <see langword="false"/> on contention.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the transaction has no open connection, an unsupported mode (code 104), or an unexpected return code.</exception>
    /// <exception cref="ArgumentException">Thrown when SQL Server rejects the parameters (<c>sp_getapplock</c> returns -999).</exception>
    /// <exception cref="DistributedLockDeadlockException">Thrown when SQL Server detects a deadlock (<c>sp_getapplock</c> returns -3).</exception>
    /// <exception cref="LockCleanupFailedException">Thrown when the acquire failed and releasing what it may have been granted failed too.</exception>
    public static bool TryAcquireTransaction(
        SqlTransaction transaction,
        string resource,
        TimeSpan acquireTimeout,
        TimeSpan commandTimeout,
        bool isShared = false,
        string? logicalResource = null
    )
    {
        var connection = _RequireConnection(transaction);

        // Its own round trip for the same reason as TryAcquireTransactionAsync.
        var heldMode = _GetHeldTransactionMode(connection, transaction, resource, commandTimeout);

        if (_IsTransactionModeSatisfied(heldMode, isShared))
        {
            return true;
        }

        if (!string.Equals(heldMode, "NoLock", StringComparison.OrdinalIgnoreCase))
        {
            throw _SharedToExclusiveUpgradeNotSupported(logicalResource ?? resource);
        }

        var result = _ExecuteTransactionAcquire(
            connection,
            transaction,
            resource,
            isShared,
            acquireTimeout,
            commandTimeout
        );

        return MapAcquireResult(resource, result, acquireTimeout, CancellationToken.None);
    }

    /// <summary>
    /// Acquires a transaction-owned application lock in the requested mode on every entry in
    /// <paramref name="resources"/>, in the order given and under one wait budget, all-or-nothing: when a resource is
    /// contended past the budget or its acquire fails, the locks this call newly granted are released in reverse order,
    /// and the ones the transaction held before the call stay held.
    /// </summary>
    /// <param name="transaction">The active <see cref="SqlTransaction"/> that will own the locks.</param>
    /// <param name="resources">One or more logical/encoded resource names and modes in acquisition order.</param>
    /// <param name="acquireTimeout">The budget for the whole set; each resource waits only for what is left.</param>
    /// <param name="commandTimeout">ADO.NET command timeout for each SQL command.</param>
    /// <param name="cancellationToken">Token that cancels the set.</param>
    /// <returns><see langword="false"/> when a resource was held in a conflicting mode as the budget ran out.</returns>
    /// <exception cref="InvalidOperationException">
    /// The transaction already holds one of the requested exclusive resources in shared mode.
    /// </exception>
    /// <exception cref="LockCleanupFailedException">
    /// Releasing the locks this call granted failed, so the transaction may still hold some of the set.
    /// </exception>
    public static async ValueTask<bool> TryAcquireTransactionSetAsync(
        SqlTransaction transaction,
        IReadOnlyList<(string LogicalResource, string EncodedResource, bool IsShared)> resources,
        TimeSpan acquireTimeout,
        TimeSpan commandTimeout,
        CancellationToken cancellationToken = default
    )
    {
        if (resources.Count == 1)
        {
            return await TryAcquireTransactionAsync(
                    transaction,
                    resources[0].EncodedResource,
                    resources[0].IsShared,
                    acquireTimeout,
                    commandTimeout,
                    resources[0].LogicalResource,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        var connection = _RequireConnection(transaction);

        // Inspect every resource before acquiring any lock: refuse any Shared -> Exclusive upgrade up front (SQL
        // Server sp_releaseapplock cannot downgrade a converted lock mode back to Shared without dropping the lock to
        // NoLock), and record which entries are already satisfied so every subsequent acquire starts from NoLock.
        var alreadySatisfied = await _InspectTransactionSetModesAsync(
                connection,
                transaction,
                resources,
                commandTimeout,
                cancellationToken
            )
            .ConfigureAwait(false);

        var budget = TransactionLockBudget.Start(acquireTimeout);
        var granted = new List<string>(resources.Count);

        try
        {
            for (var i = 0; i < resources.Count; i++)
            {
                if (alreadySatisfied[i])
                {
                    continue;
                }

                if (!budget.TryGetRemaining(out var wait))
                {
                    await _ReleaseGrantedAsync(connection, transaction, granted, commandTimeout, primaryFailure: null)
                        .ConfigureAwait(false);

                    return false;
                }

                var (_, encodedResource, isShared) = resources[i];

                var (result, _) = await _ExecuteAcquireAsync(
                        connection,
                        transaction,
                        encodedResource,
                        isShared,
                        _TransactionOwner,
                        wait,
                        commandTimeout,
                        fenceSequence: null,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (!MapAcquireResult(encodedResource, result, wait, cancellationToken))
                {
                    await _ReleaseGrantedAsync(connection, transaction, granted, commandTimeout, primaryFailure: null)
                        .ConfigureAwait(false);

                    return false;
                }

                granted.Add(encodedResource);
            }

            return true;
        }
        catch (Exception exception)
        {
            await _ReleaseGrantedAsync(connection, transaction, granted, commandTimeout, exception)
                .ConfigureAwait(false);

            throw;
        }
    }

    /// <summary>Synchronous form of <see cref="TryAcquireTransactionSetAsync"/>.</summary>
    /// <param name="transaction">The active <see cref="SqlTransaction"/> that will own the locks.</param>
    /// <param name="resources">One or more logical/encoded resource names and modes in acquisition order.</param>
    /// <param name="acquireTimeout">The budget for the whole set.</param>
    /// <param name="commandTimeout">ADO.NET command timeout for each SQL command.</param>
    /// <returns><see langword="false"/> when a resource was held in a conflicting mode as the budget ran out.</returns>
    /// <exception cref="InvalidOperationException">
    /// The transaction already holds one of the requested exclusive resources in shared mode.
    /// </exception>
    /// <exception cref="LockCleanupFailedException">
    /// Releasing the locks this call granted failed, so the transaction may still hold some of the set.
    /// </exception>
    public static bool TryAcquireTransactionSet(
        SqlTransaction transaction,
        IReadOnlyList<(string LogicalResource, string EncodedResource, bool IsShared)> resources,
        TimeSpan acquireTimeout,
        TimeSpan commandTimeout
    )
    {
        if (resources.Count == 1)
        {
            return TryAcquireTransaction(
                transaction,
                resources[0].EncodedResource,
                acquireTimeout,
                commandTimeout,
                resources[0].IsShared,
                resources[0].LogicalResource
            );
        }

        var connection = _RequireConnection(transaction);
        var alreadySatisfied = _InspectTransactionSetModes(connection, transaction, resources, commandTimeout);
        var budget = TransactionLockBudget.Start(acquireTimeout);
        var granted = new List<string>(resources.Count);

        try
        {
            for (var i = 0; i < resources.Count; i++)
            {
                if (alreadySatisfied[i])
                {
                    continue;
                }

                if (!budget.TryGetRemaining(out var wait))
                {
                    _ReleaseGranted(connection, transaction, granted, commandTimeout, primaryFailure: null);

                    return false;
                }

                var (_, encodedResource, isShared) = resources[i];
                var result = _ExecuteTransactionAcquire(
                    connection,
                    transaction,
                    encodedResource,
                    isShared,
                    wait,
                    commandTimeout
                );

                if (!MapAcquireResult(encodedResource, result, wait, CancellationToken.None))
                {
                    _ReleaseGranted(connection, transaction, granted, commandTimeout, primaryFailure: null);

                    return false;
                }

                granted.Add(encodedResource);
            }

            return true;
        }
        catch (Exception exception)
        {
            _ReleaseGranted(connection, transaction, granted, commandTimeout, exception);

            throw;
        }
    }

    private static async ValueTask _ReleaseGrantedAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        List<string> granted,
        TimeSpan commandTimeout,
        Exception? primaryFailure
    )
    {
        if (granted.Count == 0 || !_CanStillRelease(connection, transaction))
        {
            return;
        }

        List<Exception>? failures = null;

        for (var i = granted.Count - 1; i >= 0; i--)
        {
            try
            {
                await using var release = _CreateReleaseIfHeldCommand(
                    connection,
                    transaction,
                    granted[i],
                    _TransactionOwner,
                    commandTimeout
                );
                // Never cancelled: the release is what undoes the set, so it must run after a cancelled acquire too.
                await release.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanupFailure)
            {
                (failures ??= []).Add(cleanupFailure);
            }
        }

        _ThrowIfSetCleanupFailed(primaryFailure, failures);
    }

    private static void _ReleaseGranted(
        SqlConnection connection,
        SqlTransaction transaction,
        List<string> granted,
        TimeSpan commandTimeout,
        Exception? primaryFailure
    )
    {
        if (granted.Count == 0 || !_CanStillRelease(connection, transaction))
        {
            return;
        }

        List<Exception>? failures = null;

        for (var i = granted.Count - 1; i >= 0; i--)
        {
            try
            {
                using var release = _CreateReleaseIfHeldCommand(
                    connection,
                    transaction,
                    granted[i],
                    _TransactionOwner,
                    commandTimeout
                );
                release.ExecuteNonQuery();
            }
            catch (Exception cleanupFailure)
            {
                (failures ??= []).Add(cleanupFailure);
            }
        }

        _ThrowIfSetCleanupFailed(primaryFailure, failures);
    }

    private static void _ThrowIfSetCleanupFailed(Exception? primaryFailure, List<Exception>? failures)
    {
        if (failures is null)
        {
            return;
        }

        if (primaryFailure is not null)
        {
            failures.Insert(0, primaryFailure);
        }

        throw new LockCleanupFailedException(
            failures,
            "Acquiring a set of transaction-owned application locks failed and releasing the locks it had granted "
                + "failed too; some may stay held until the transaction ends."
        );
    }

    // Sync twin of _ExecuteAcquireAsync for a transaction owner: the server can grant the lock just before the client
    // stops listening, so a failed command releases whatever the transaction now holds for the resource. Every caller
    // checked first that the transaction held NoLock for it, so this never drops an earlier hold.
    private static int _ExecuteTransactionAcquire(
        SqlConnection connection,
        SqlTransaction transaction,
        string resource,
        bool isShared,
        TimeSpan acquireTimeout,
        TimeSpan commandTimeout
    )
    {
        using var command = _CreateAcquireCommand(
            connection,
            transaction,
            resource,
            isShared,
            _TransactionOwner,
            acquireTimeout,
            commandTimeout,
            fenceSequence: null
        );

        try
        {
            return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (_CanStillRelease(connection, transaction))
        {
            try
            {
                using var release = _CreateReleaseIfHeldCommand(
                    connection,
                    transaction,
                    resource,
                    _TransactionOwner,
                    commandTimeout
                );
                release.ExecuteNonQuery();
            }
            catch (Exception cleanupFailure)
            {
                throw _CleanupFailed(resource, exception, cleanupFailure);
            }

            throw;
        }
    }

    private static async ValueTask<(int Result, long? Fence)> _ExecuteAcquireAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        string resource,
        bool isShared,
        string lockOwner,
        TimeSpan acquireTimeout,
        TimeSpan commandTimeout,
        string? fenceSequence,
        CancellationToken cancellationToken
    )
    {
        await using var command = _CreateAcquireCommand(
            connection,
            transaction,
            resource,
            isShared,
            lockOwner,
            acquireTimeout,
            commandTimeout,
            fenceSequence
        );

        try
        {
            if (fenceSequence is null)
            {
                var result = Convert.ToInt32(
                    await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    CultureInfo.InvariantCulture
                );

                return (result, null);
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    $"The fenced sp_getapplock batch for distributed lock '{resource}' returned no row."
                );
            }

            var grant = reader.GetInt32(0);
            long? fence = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetInt64(1);

            return (grant, fence);
        }
        catch (Exception exception)
        {
            // The server can grant the lock just before the client stops listening (a cancel or a command timeout
            // racing the grant), so release whatever this owner now holds before reporting the failure. Both callers
            // guarantee the owner held NoLock for this resource before the acquire, so this never drops an earlier
            // hold. A connection or transaction that is already gone took its locks with it.
            if (_CanStillRelease(connection, transaction))
            {
                try
                {
                    await using var release = _CreateReleaseIfHeldCommand(
                        connection,
                        transaction,
                        resource,
                        lockOwner,
                        commandTimeout
                    );
                    await release.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanupFailure)
                {
                    throw _CleanupFailed(resource, exception, cleanupFailure);
                }
            }

            // SqlClient reports a cancel that interrupts a running command as a SqlException (number 0, "Operation
            // cancelled by user"), not as an OperationCanceledException.
            if (exception is not OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    $"Distributed lock acquisition for '{resource}' was cancelled.",
                    exception,
                    cancellationToken
                );
            }

            throw;
        }
    }

    private static async ValueTask<bool[]> _InspectTransactionSetModesAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        IReadOnlyList<(string LogicalResource, string EncodedResource, bool IsShared)> resources,
        TimeSpan commandTimeout,
        CancellationToken cancellationToken
    )
    {
        var alreadySatisfied = new bool[resources.Count];

        for (var offset = 0; offset < resources.Count; offset += _HeldModeQueryChunkSize)
        {
            var count = Math.Min(_HeldModeQueryChunkSize, resources.Count - offset);
            await using var command = _CreateHeldModesChunkCommand(
                connection,
                transaction,
                resources,
                offset,
                count,
                commandTimeout
            );

            try
            {
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException(
                        "Inspecting transaction-scoped application locks returned no row."
                    );
                }

                for (var i = 0; i < count; i++)
                {
                    var heldMode = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
                        ? "NoLock"
                        : reader.GetString(i);
                    var (logicalResource, _, isShared) = resources[offset + i];

                    if (_IsTransactionModeSatisfied(heldMode, isShared))
                    {
                        alreadySatisfied[offset + i] = true;
                    }
                    else if (!string.Equals(heldMode, "NoLock", StringComparison.OrdinalIgnoreCase))
                    {
                        throw _SharedToExclusiveUpgradeNotSupported(logicalResource);
                    }
                }
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    "Distributed lock acquisition was cancelled.",
                    exception,
                    cancellationToken
                );
            }
        }

        return alreadySatisfied;
    }

    private static bool[] _InspectTransactionSetModes(
        SqlConnection connection,
        SqlTransaction transaction,
        IReadOnlyList<(string LogicalResource, string EncodedResource, bool IsShared)> resources,
        TimeSpan commandTimeout
    )
    {
        var alreadySatisfied = new bool[resources.Count];

        for (var offset = 0; offset < resources.Count; offset += _HeldModeQueryChunkSize)
        {
            var count = Math.Min(_HeldModeQueryChunkSize, resources.Count - offset);
            using var command = _CreateHeldModesChunkCommand(
                connection,
                transaction,
                resources,
                offset,
                count,
                commandTimeout
            );
            using var reader = command.ExecuteReader();

            if (!reader.Read())
            {
                throw new InvalidOperationException("Inspecting transaction-scoped application locks returned no row.");
            }

            for (var i = 0; i < count; i++)
            {
                var heldMode = reader.IsDBNull(i) ? "NoLock" : reader.GetString(i);
                var (logicalResource, _, isShared) = resources[offset + i];

                if (_IsTransactionModeSatisfied(heldMode, isShared))
                {
                    alreadySatisfied[offset + i] = true;
                }
                else if (!string.Equals(heldMode, "NoLock", StringComparison.OrdinalIgnoreCase))
                {
                    throw _SharedToExclusiveUpgradeNotSupported(logicalResource);
                }
            }
        }

        return alreadySatisfied;
    }

    private static SqlCommand _CreateHeldModesChunkCommand(
        SqlConnection connection,
        SqlTransaction transaction,
        IReadOnlyList<(string LogicalResource, string EncodedResource, bool IsShared)> resources,
        int offset,
        int count,
        TimeSpan commandTimeout
    )
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = GetCommandTimeoutSeconds(commandTimeout);

        var sql = new StringBuilder("SELECT ");

        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                sql.Append(", ");
            }

            var paramName = string.Create(CultureInfo.InvariantCulture, $"r{i}");
            sql.Append("APPLOCK_MODE(N'public', @").Append(paramName).Append(", N'Transaction')");
            command.Parameters.AddWithValue(paramName, resources[offset + i].EncodedResource);
        }

        command.CommandText = sql.ToString();

        return command;
    }

    private static InvalidOperationException _SharedToExclusiveUpgradeNotSupported(string resource)
    {
        return new InvalidOperationException(
            $"Cannot upgrade transaction-scoped lock '{resource}' from shared to exclusive inside the same unit of "
                + "work. Acquire the exclusive lock up front, or pass the complete set in one AcquireAllAsync call "
                + "(where Write subsumes Read)."
        );
    }

    private static async ValueTask<string> _GetHeldTransactionModeAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string resource,
        TimeSpan commandTimeout,
        CancellationToken cancellationToken
    )
    {
        await using var command = _CreateHeldModeCommand(connection, transaction, resource, commandTimeout);

        try
        {
            return Convert.ToString(
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture
            ) ?? "NoLock";
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            // SqlClient reports a cancel that interrupts a running command as a SqlException, as in the acquire.
            throw new OperationCanceledException(
                $"Distributed lock acquisition for '{resource}' was cancelled.",
                exception,
                cancellationToken
            );
        }
    }

    private static string _GetHeldTransactionMode(
        SqlConnection connection,
        SqlTransaction transaction,
        string resource,
        TimeSpan commandTimeout
    )
    {
        using var command = _CreateHeldModeCommand(connection, transaction, resource, commandTimeout);

        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "NoLock";
    }

    private static bool _IsTransactionModeSatisfied(string heldMode, bool isShared)
    {
        return string.Equals(heldMode, ExclusiveLockMode, StringComparison.OrdinalIgnoreCase)
            || (isShared && string.Equals(heldMode, SharedLockMode, StringComparison.OrdinalIgnoreCase));
    }

    private static SqlCommand _CreateHeldModeCommand(
        SqlConnection connection,
        SqlTransaction transaction,
        string resource,
        TimeSpan commandTimeout
    )
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = GetCommandTimeoutSeconds(commandTimeout);
        command.CommandText = "SELECT APPLOCK_MODE(N'public', @resource, N'Transaction');";
        command.Parameters.AddWithValue(nameof(resource), resource);

        return command;
    }

    private static SqlCommand _CreateReleaseIfHeldCommand(
        SqlConnection connection,
        SqlTransaction? transaction,
        string resource,
        string lockOwner,
        TimeSpan commandTimeout
    )
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = GetCommandTimeoutSeconds(commandTimeout);
        command.CommandText = $$"""
            IF APPLOCK_MODE(N'public', @resource, N'{{lockOwner}}') <> N'NoLock'
                EXEC sys.sp_releaseapplock @Resource = @resource, @LockOwner = N'{{lockOwner}}', @DbPrincipal = N'public';
            """;
        command.Parameters.AddWithValue(nameof(resource), resource);

        return command;
    }

    private static bool _CanStillRelease(SqlConnection connection, SqlTransaction? transaction)
    {
        // SqlClient detaches a transaction the server rolled back (a cancel under XACT_ABORT ON does that), and the
        // rollback already released every lock it owned.
        return connection.State == System.Data.ConnectionState.Open
            && (transaction is null || transaction.Connection is not null);
    }

    private static LockCleanupFailedException _CleanupFailed(
        string resource,
        Exception acquireFailure,
        Exception cleanupFailure
    )
    {
        return new LockCleanupFailedException(
            [acquireFailure, cleanupFailure],
            $"Acquiring distributed lock '{resource}' failed and releasing what the server may have granted failed "
                + "too; the lock may stay held until its connection or transaction ends."
        );
    }

    private static SqlConnection _RequireConnection(SqlTransaction transaction)
    {
        return transaction.Connection
            ?? throw new InvalidOperationException(
                "The transaction has no associated open connection (already committed, rolled back, or disposed)."
            );
    }

    private static SqlCommand _CreateAcquireCommand(
        SqlConnection connection,
        SqlTransaction? transaction,
        string resource,
        bool isShared,
        string lockOwner,
        TimeSpan acquireTimeout,
        TimeSpan commandTimeout,
        string? fenceSequence
    )
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = GetCommandTimeoutSeconds(acquireTimeout, commandTimeout);
        command.CommandText = fenceSequence is null
            ? $$"""
                DECLARE @result int;

                IF APPLOCK_MODE(N'public', @resource, N'{{lockOwner}}') <> N'NoLock'
                    SELECT CAST(103 AS int);
                ELSE
                BEGIN
                    EXEC @result = sys.sp_getapplock
                        @Resource = @resource,
                        @LockMode = @lockMode,
                        @LockOwner = N'{{lockOwner}}',
                        @LockTimeout = @lockTimeout,
                        @DbPrincipal = N'public';
                    SELECT @result;
                END;
                """
            // NEXT VALUE FOR is not allowed inside CASE, so the grant decides the draw with IF. Only a granted lock
            // consumes a token, and it is drawn on the session that now holds the lock.
            : $$"""
                DECLARE @result int;

                IF APPLOCK_MODE(N'public', @resource, N'{{lockOwner}}') <> N'NoLock'
                    SELECT CAST(103 AS int), CAST(NULL AS bigint);
                ELSE
                BEGIN
                    EXEC @result = sys.sp_getapplock
                        @Resource = @resource,
                        @LockMode = @lockMode,
                        @LockOwner = N'{{lockOwner}}',
                        @LockTimeout = @lockTimeout,
                        @DbPrincipal = N'public';
                    IF @result >= 0
                        SELECT @result, NEXT VALUE FOR {{fenceSequence}};
                    ELSE
                        SELECT @result, CAST(NULL AS bigint);
                END;
                """;
        command.Parameters.AddWithValue(nameof(resource), resource);
        command.Parameters.AddWithValue("lockMode", isShared ? SharedLockMode : ExclusiveLockMode);
        command.Parameters.AddWithValue("lockTimeout", _ToLockTimeoutMilliseconds(acquireTimeout));

        return command;
    }

    /// <summary>
    /// Converts <paramref name="commandTimeout"/> to an ADO.NET whole-second budget, clamping sub-second
    /// values up to 1 so the result never collapses to 0 (ADO's infinite-wait sentinel).
    /// </summary>
    /// <param name="commandTimeout">Desired command timeout.</param>
    /// <returns>
    /// The ceiling of <paramref name="commandTimeout"/> in whole seconds, clamped to at least 1 and at
    /// most <see cref="int.MaxValue"/>.
    /// </returns>
    internal static int GetCommandTimeoutSeconds(TimeSpan commandTimeout)
    {
        return commandTimeout.TotalSeconds >= int.MaxValue
            ? int.MaxValue
            : Math.Max(1, (int)Math.Ceiling(commandTimeout.TotalSeconds));
    }

    /// <summary>
    /// Computes the ADO.NET command timeout for a lock-acquire command, ensuring the command deadline
    /// encompasses the full <c>sp_getapplock</c> blocking window. When <paramref name="acquireTimeout"/>
    /// is <see cref="Timeout.InfiniteTimeSpan"/>, returns 0 (ADO's infinite sentinel). Otherwise, the
    /// effective command timeout is the larger of <paramref name="commandTimeout"/> and
    /// <paramref name="acquireTimeout"/> plus one second of overhead.
    /// </summary>
    /// <param name="acquireTimeout">
    /// Maximum lock-wait time passed to <c>sp_getapplock @LockTimeout</c>. When
    /// <see cref="Timeout.InfiniteTimeSpan"/>, the ADO command must also wait indefinitely (returns 0).
    /// </param>
    /// <param name="commandTimeout">
    /// Minimum ADO command timeout floor; applied when it exceeds the acquire timeout.
    /// </param>
    /// <returns>ADO.NET command timeout in whole seconds; 0 when infinite.</returns>
    internal static int GetCommandTimeoutSeconds(TimeSpan acquireTimeout, TimeSpan commandTimeout)
    {
        if (acquireTimeout == Timeout.InfiniteTimeSpan)
        {
            return 0;
        }

        if (acquireTimeout <= TimeSpan.Zero)
        {
            return GetCommandTimeoutSeconds(commandTimeout);
        }

        var effectiveSeconds =
            commandTimeout > acquireTimeout ? commandTimeout.TotalSeconds : acquireTimeout.TotalSeconds + 1.0;

        return effectiveSeconds >= int.MaxValue ? int.MaxValue : Math.Max(1, (int)Math.Ceiling(effectiveSeconds));
    }

    private static int _ToLockTimeoutMilliseconds(TimeSpan acquireTimeout)
    {
        if (acquireTimeout == Timeout.InfiniteTimeSpan)
        {
            return -1;
        }

        if (acquireTimeout <= TimeSpan.Zero)
        {
            return 0;
        }

        return acquireTimeout.TotalMilliseconds >= int.MaxValue
            ? int.MaxValue
            : (int)Math.Ceiling(acquireTimeout.TotalMilliseconds);
    }
}
#pragma warning restore CA2100
