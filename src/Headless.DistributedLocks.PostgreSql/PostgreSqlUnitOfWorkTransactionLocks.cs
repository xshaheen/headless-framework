// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.UnitOfWork;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Headless.DistributedLocks.PostgreSql;

/// <summary>
/// The PostgreSQL <c>unit.TransactionLocks</c> feature: takes <c>pg_advisory_xact_lock</c> /
/// <c>pg_try_advisory_xact_lock</c> (exclusive) and <c>pg_advisory_xact_lock_shared</c> /
/// <c>pg_try_advisory_xact_lock_shared</c> (shared) on the unit's own Npgsql transaction, encoding each resource
/// exactly as the session-scoped provider does so both mutually exclude on one logical name.
/// </summary>
/// <remarks>
/// A bounded wait is a server-side <c>lock_timeout</c> that the unit's previous value replaces once the lock is held.
/// Every acquire runs inside a savepoint, and a set of two or more inside an outer one, so a timeout expiry (SqlState
/// <c>55P03</c>), a cancellation, or any other failed acquire rolls back to it and leaves the unit's transaction
/// usable instead of aborted, holding none of the set's new locks.
/// </remarks>
internal sealed class PostgreSqlUnitOfWorkTransactionLocks(IOptions<PostgreSqlDistributedLockOptions> options)
    : IUnitOfWorkTransactionLocks
{
    private const string _Operation = "transaction-scoped PostgreSQL lock";

    public async ValueTask<bool> TryAcquireAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyList<DistributedReadWriteLockRequest> canonicalRequests,
        TimeSpan acquireTimeout,
        CancellationToken cancellationToken
    )
    {
        var entries = _Keys(canonicalRequests);
        var transaction = UnitOfWorkTransactions.RequireTransaction<NpgsqlTransaction>(unitOfWork, _Operation);
        var tracker = unitOfWork.GetOrAdd(static _ => new SharedLockTracker());

        if (tracker.HasAcquiredShared)
        {
            await PostgreSqlDistributedLock
                .ThrowIfUpgradingSharedAsync(entries, transaction, cancellationToken)
                .ConfigureAwait(false);
        }

        var acquired = await PostgreSqlDistributedLock
            .AcquireAllInSavepointAsync(entries, transaction, acquireTimeout, cancellationToken)
            .ConfigureAwait(false);

        if (acquired && _HasAnyShared(entries))
        {
            tracker.HasAcquiredShared = true;
        }

        return acquired;
    }

    public bool TryAcquire(
        IUnitOfWork unitOfWork,
        IReadOnlyList<DistributedReadWriteLockRequest> canonicalRequests,
        TimeSpan acquireTimeout
    )
    {
        var entries = _Keys(canonicalRequests);
        var transaction = UnitOfWorkTransactions.RequireTransaction<NpgsqlTransaction>(unitOfWork, _Operation);
        var tracker = unitOfWork.GetOrAdd(static _ => new SharedLockTracker());

        if (tracker.HasAcquiredShared)
        {
            PostgreSqlDistributedLock.ThrowIfUpgradingShared(entries, transaction);
        }

        var acquired = PostgreSqlDistributedLock.AcquireAllInSavepoint(entries, transaction, acquireTimeout);

        if (acquired && _HasAnyShared(entries))
        {
            tracker.HasAcquiredShared = true;
        }

        return acquired;
    }

    private (string Resource, PostgreSqlAdvisoryLockKey Key, bool IsShared)[] _Keys(
        IReadOnlyList<DistributedReadWriteLockRequest> canonicalRequests
    )
    {
        Argument.IsNotNullOrEmpty(canonicalRequests);

        var prefix = options.Value.KeyPrefix;
        var keys = new (string Resource, PostgreSqlAdvisoryLockKey Key, bool IsShared)[canonicalRequests.Count];

        for (var i = 0; i < keys.Length; i++)
        {
            var request = Argument.IsNotNull(canonicalRequests[i], paramName: nameof(canonicalRequests));
            var resource = Argument.IsNotNullOrWhiteSpace(request.Resource, paramName: nameof(canonicalRequests));
            Argument.IsNotDefault(request.Mode, paramName: nameof(canonicalRequests));
            Argument.IsInEnum(request.Mode, paramName: nameof(canonicalRequests));

            // Same encoding as PostgresConnectionScopedLockStorage, so a session lock and a transaction lock on one
            // logical name derive the same advisory key and contend.
            keys[i] = (
                resource,
                PostgreSqlAdvisoryLockKey.FromString(prefix + resource, allowHashing: true),
                request.Mode is DistributedLockMode.Read
            );
        }

        return keys;
    }

    private static bool _HasAnyShared((string Resource, PostgreSqlAdvisoryLockKey Key, bool IsShared)[] entries)
    {
        foreach (var (_, _, isShared) in entries)
        {
            if (isShared)
            {
                return true;
            }
        }

        return false;
    }

    private sealed class SharedLockTracker
    {
        public bool HasAcquiredShared { get; set; }
    }
}
