// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.DistributedLocks;

/// <summary>
/// The lock calls that take a declared <see cref="LockKey{TKey}" /> or <see cref="LockKey" /> instead of a string. Each one
/// forms the resource and calls the string member, so every provider behaves the same for both.
/// </summary>
[PublicAPI]
public static class LockKeyExtensions
{
    extension(IDistributedLock provider)
    {
        /// <inheritdoc cref="IDistributedLock.AcquireAsync(string, DistributedLockAcquireOptions?, CancellationToken)" />
        public Task<IDistributedLease> AcquireAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            DistributedLockAcquireOptions? options = null,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(provider)
                .AcquireAsync(Argument.IsNotNull(lockKey).GetResource(key), options, cancellationToken);

        /// <inheritdoc cref="IDistributedLock.TryAcquireAsync(string, DistributedLockAcquireOptions?, CancellationToken)" />
        public Task<IDistributedLease?> TryAcquireAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            DistributedLockAcquireOptions? options = null,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(provider)
                .TryAcquireAsync(Argument.IsNotNull(lockKey).GetResource(key), options, cancellationToken);

        /// <inheritdoc cref="IDistributedLock.RenewAsync(string, string, TimeSpan?, CancellationToken)" />
        public Task<bool> RenewAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            string leaseId,
            TimeSpan? timeUntilExpires = null,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(provider)
                .RenewAsync(Argument.IsNotNull(lockKey).GetResource(key), leaseId, timeUntilExpires, cancellationToken);

        /// <inheritdoc cref="IDistributedLock.GetLeaseIdAsync(string, CancellationToken)" />
        public Task<string?> GetLeaseIdAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(provider)
                .GetLeaseIdAsync(Argument.IsNotNull(lockKey).GetResource(key), cancellationToken);

        /// <inheritdoc cref="IDistributedLock.ReleaseAsync(string, string, CancellationToken)" />
        public Task ReleaseAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            string leaseId,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(provider)
                .ReleaseAsync(Argument.IsNotNull(lockKey).GetResource(key), leaseId, cancellationToken);

        /// <inheritdoc cref="IDistributedLock.IsLockedAsync(string, CancellationToken)" />
        public Task<bool> IsLockedAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(provider).IsLockedAsync(Argument.IsNotNull(lockKey).GetResource(key), cancellationToken);

        /// <inheritdoc cref="IDistributedLock.GetExpirationAsync(string, CancellationToken)" />
        public Task<TimeSpan?> GetExpirationAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(provider)
                .GetExpirationAsync(Argument.IsNotNull(lockKey).GetResource(key), cancellationToken);

        /// <inheritdoc cref="IDistributedLock.GetLockInfoAsync(string, CancellationToken)" />
        public Task<DistributedLockInfo?> GetLockInfoAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(provider)
                .GetLockInfoAsync(Argument.IsNotNull(lockKey).GetResource(key), cancellationToken);

        /// <inheritdoc cref="IDistributedLock.AcquireAsync(string, DistributedLockAcquireOptions?, CancellationToken)" />
        public Task<IDistributedLease> AcquireAsync(
            LockKey lockKey,
            DistributedLockAcquireOptions? options = null,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(provider).AcquireAsync(Argument.IsNotNull(lockKey).Name, options, cancellationToken);

        /// <inheritdoc cref="IDistributedLock.TryAcquireAsync(string, DistributedLockAcquireOptions?, CancellationToken)" />
        public Task<IDistributedLease?> TryAcquireAsync(
            LockKey lockKey,
            DistributedLockAcquireOptions? options = null,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(provider).TryAcquireAsync(Argument.IsNotNull(lockKey).Name, options, cancellationToken);

        /// <inheritdoc cref="IDistributedLock.RenewAsync(string, string, TimeSpan?, CancellationToken)" />
        public Task<bool> RenewAsync(
            LockKey lockKey,
            string leaseId,
            TimeSpan? timeUntilExpires = null,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(provider)
                .RenewAsync(Argument.IsNotNull(lockKey).Name, leaseId, timeUntilExpires, cancellationToken);

        /// <inheritdoc cref="IDistributedLock.GetLeaseIdAsync(string, CancellationToken)" />
        public Task<string?> GetLeaseIdAsync(LockKey lockKey, CancellationToken cancellationToken = default) =>
            Argument.IsNotNull(provider).GetLeaseIdAsync(Argument.IsNotNull(lockKey).Name, cancellationToken);

        /// <inheritdoc cref="IDistributedLock.ReleaseAsync(string, string, CancellationToken)" />
        public Task ReleaseAsync(LockKey lockKey, string leaseId, CancellationToken cancellationToken = default) =>
            Argument.IsNotNull(provider).ReleaseAsync(Argument.IsNotNull(lockKey).Name, leaseId, cancellationToken);

        /// <inheritdoc cref="IDistributedLock.IsLockedAsync(string, CancellationToken)" />
        public Task<bool> IsLockedAsync(LockKey lockKey, CancellationToken cancellationToken = default) =>
            Argument.IsNotNull(provider).IsLockedAsync(Argument.IsNotNull(lockKey).Name, cancellationToken);

        /// <inheritdoc cref="IDistributedLock.GetExpirationAsync(string, CancellationToken)" />
        public Task<TimeSpan?> GetExpirationAsync(LockKey lockKey, CancellationToken cancellationToken = default) =>
            Argument.IsNotNull(provider).GetExpirationAsync(Argument.IsNotNull(lockKey).Name, cancellationToken);

        /// <inheritdoc cref="IDistributedLock.GetLockInfoAsync(string, CancellationToken)" />
        public Task<DistributedLockInfo?> GetLockInfoAsync(
            LockKey lockKey,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(provider).GetLockInfoAsync(Argument.IsNotNull(lockKey).Name, cancellationToken);
    }

    extension(IDistributedReadWriteLock provider)
    {
        /// <inheritdoc cref="IDistributedReadWriteLock.AcquireReadLockAsync(string, DistributedLockAcquireOptions?, CancellationToken)" />
        public Task<IDistributedLease> AcquireReadLockAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            DistributedLockAcquireOptions? options = null,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(provider)
                .AcquireReadLockAsync(Argument.IsNotNull(lockKey).GetResource(key), options, cancellationToken);

        /// <inheritdoc cref="IDistributedReadWriteLock.TryAcquireReadLockAsync(string, DistributedLockAcquireOptions?, CancellationToken)" />
        public Task<IDistributedLease?> TryAcquireReadLockAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            DistributedLockAcquireOptions? options = null,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(provider)
                .TryAcquireReadLockAsync(Argument.IsNotNull(lockKey).GetResource(key), options, cancellationToken);

        /// <inheritdoc cref="IDistributedReadWriteLock.AcquireWriteLockAsync(string, DistributedLockAcquireOptions?, CancellationToken)" />
        public Task<IDistributedLease> AcquireWriteLockAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            DistributedLockAcquireOptions? options = null,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(provider)
                .AcquireWriteLockAsync(Argument.IsNotNull(lockKey).GetResource(key), options, cancellationToken);

        /// <inheritdoc cref="IDistributedReadWriteLock.TryAcquireWriteLockAsync(string, DistributedLockAcquireOptions?, CancellationToken)" />
        public Task<IDistributedLease?> TryAcquireWriteLockAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            DistributedLockAcquireOptions? options = null,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(provider)
                .TryAcquireWriteLockAsync(Argument.IsNotNull(lockKey).GetResource(key), options, cancellationToken);

        /// <inheritdoc cref="IDistributedReadWriteLock.IsReadLockedAsync(string, CancellationToken)" />
        public Task<bool> IsReadLockedAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(provider)
                .IsReadLockedAsync(Argument.IsNotNull(lockKey).GetResource(key), cancellationToken);

        /// <inheritdoc cref="IDistributedReadWriteLock.IsWriteLockedAsync(string, CancellationToken)" />
        public Task<bool> IsWriteLockedAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(provider)
                .IsWriteLockedAsync(Argument.IsNotNull(lockKey).GetResource(key), cancellationToken);

        /// <inheritdoc cref="IDistributedReadWriteLock.GetReaderCountAsync(string, CancellationToken)" />
        public Task<long> GetReaderCountAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(provider)
                .GetReaderCountAsync(Argument.IsNotNull(lockKey).GetResource(key), cancellationToken);

        /// <inheritdoc cref="IDistributedReadWriteLock.AcquireReadLockAsync(string, DistributedLockAcquireOptions?, CancellationToken)" />
        public Task<IDistributedLease> AcquireReadLockAsync(
            LockKey lockKey,
            DistributedLockAcquireOptions? options = null,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(provider)
                .AcquireReadLockAsync(Argument.IsNotNull(lockKey).Name, options, cancellationToken);

        /// <inheritdoc cref="IDistributedReadWriteLock.TryAcquireReadLockAsync(string, DistributedLockAcquireOptions?, CancellationToken)" />
        public Task<IDistributedLease?> TryAcquireReadLockAsync(
            LockKey lockKey,
            DistributedLockAcquireOptions? options = null,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(provider)
                .TryAcquireReadLockAsync(Argument.IsNotNull(lockKey).Name, options, cancellationToken);

        /// <inheritdoc cref="IDistributedReadWriteLock.AcquireWriteLockAsync(string, DistributedLockAcquireOptions?, CancellationToken)" />
        public Task<IDistributedLease> AcquireWriteLockAsync(
            LockKey lockKey,
            DistributedLockAcquireOptions? options = null,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(provider)
                .AcquireWriteLockAsync(Argument.IsNotNull(lockKey).Name, options, cancellationToken);

        /// <inheritdoc cref="IDistributedReadWriteLock.TryAcquireWriteLockAsync(string, DistributedLockAcquireOptions?, CancellationToken)" />
        public Task<IDistributedLease?> TryAcquireWriteLockAsync(
            LockKey lockKey,
            DistributedLockAcquireOptions? options = null,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(provider)
                .TryAcquireWriteLockAsync(Argument.IsNotNull(lockKey).Name, options, cancellationToken);

        /// <inheritdoc cref="IDistributedReadWriteLock.IsReadLockedAsync(string, CancellationToken)" />
        public Task<bool> IsReadLockedAsync(LockKey lockKey, CancellationToken cancellationToken = default) =>
            Argument.IsNotNull(provider).IsReadLockedAsync(Argument.IsNotNull(lockKey).Name, cancellationToken);

        /// <inheritdoc cref="IDistributedReadWriteLock.IsWriteLockedAsync(string, CancellationToken)" />
        public Task<bool> IsWriteLockedAsync(LockKey lockKey, CancellationToken cancellationToken = default) =>
            Argument.IsNotNull(provider).IsWriteLockedAsync(Argument.IsNotNull(lockKey).Name, cancellationToken);

        /// <inheritdoc cref="IDistributedReadWriteLock.GetReaderCountAsync(string, CancellationToken)" />
        public Task<long> GetReaderCountAsync(LockKey lockKey, CancellationToken cancellationToken = default) =>
            Argument.IsNotNull(provider).GetReaderCountAsync(Argument.IsNotNull(lockKey).Name, cancellationToken);
    }

    extension(IDistributedSemaphoreProvider provider)
    {
        /// <inheritdoc cref="IDistributedSemaphoreProvider.CreateSemaphore(string, int)" />
        public IDistributedSemaphore CreateSemaphore<TKey>(LockKey<TKey> lockKey, TKey key, int maxCount)
            where TKey : notnull =>
            Argument.IsNotNull(provider).CreateSemaphore(Argument.IsNotNull(lockKey).GetResource(key), maxCount);

        /// <inheritdoc cref="IDistributedSemaphoreProvider.GetHolderCountAsync(string, CancellationToken)" />
        public Task<long> GetHolderCountAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(provider)
                .GetHolderCountAsync(Argument.IsNotNull(lockKey).GetResource(key), cancellationToken);

        /// <inheritdoc cref="IDistributedSemaphoreProvider.CreateSemaphore(string, int)" />
        public IDistributedSemaphore CreateSemaphore(LockKey lockKey, int maxCount) =>
            Argument.IsNotNull(provider).CreateSemaphore(Argument.IsNotNull(lockKey).Name, maxCount);

        /// <inheritdoc cref="IDistributedSemaphoreProvider.GetHolderCountAsync(string, CancellationToken)" />
        public Task<long> GetHolderCountAsync(LockKey lockKey, CancellationToken cancellationToken = default) =>
            Argument.IsNotNull(provider).GetHolderCountAsync(Argument.IsNotNull(lockKey).Name, cancellationToken);
    }

    extension(UnitOfWorkTransactionLocks locks)
    {
        /// <inheritdoc cref="UnitOfWorkTransactionLocks.AcquireAsync(string, TimeSpan?, CancellationToken)" />
        public ValueTask<TransactionLockHandle> AcquireAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            TimeSpan? acquireTimeout = null,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(locks)
                .AcquireAsync(Argument.IsNotNull(lockKey).GetResource(key), acquireTimeout, cancellationToken);

        /// <inheritdoc cref="UnitOfWorkTransactionLocks.TryAcquireAsync(string, TimeSpan?, CancellationToken)" />
        public ValueTask<TransactionLockHandle?> TryAcquireAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            TimeSpan? acquireTimeout = null,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(locks)
                .TryAcquireAsync(Argument.IsNotNull(lockKey).GetResource(key), acquireTimeout, cancellationToken);

        /// <inheritdoc cref="UnitOfWorkTransactionLocks.AcquireSharedAsync(string, TimeSpan?, CancellationToken)" />
        public ValueTask<TransactionLockHandle> AcquireSharedAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            TimeSpan? acquireTimeout = null,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(locks)
                .AcquireSharedAsync(Argument.IsNotNull(lockKey).GetResource(key), acquireTimeout, cancellationToken);

        /// <inheritdoc cref="UnitOfWorkTransactionLocks.TryAcquireSharedAsync(string, TimeSpan?, CancellationToken)" />
        public ValueTask<TransactionLockHandle?> TryAcquireSharedAsync<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            TimeSpan? acquireTimeout = null,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(locks)
                .TryAcquireSharedAsync(Argument.IsNotNull(lockKey).GetResource(key), acquireTimeout, cancellationToken);

        /// <inheritdoc cref="UnitOfWorkTransactionLocks.Acquire(string, TimeSpan?)" />
        public TransactionLockHandle Acquire<TKey>(LockKey<TKey> lockKey, TKey key, TimeSpan? acquireTimeout = null)
            where TKey : notnull =>
            Argument.IsNotNull(locks).Acquire(Argument.IsNotNull(lockKey).GetResource(key), acquireTimeout);

        /// <inheritdoc cref="UnitOfWorkTransactionLocks.TryAcquire(string, TimeSpan?)" />
        public TransactionLockHandle? TryAcquire<TKey>(LockKey<TKey> lockKey, TKey key, TimeSpan? acquireTimeout = null)
            where TKey : notnull =>
            Argument.IsNotNull(locks).TryAcquire(Argument.IsNotNull(lockKey).GetResource(key), acquireTimeout);

        /// <inheritdoc cref="UnitOfWorkTransactionLocks.AcquireShared(string, TimeSpan?)" />
        public TransactionLockHandle AcquireShared<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            TimeSpan? acquireTimeout = null
        )
            where TKey : notnull =>
            Argument.IsNotNull(locks).AcquireShared(Argument.IsNotNull(lockKey).GetResource(key), acquireTimeout);

        /// <inheritdoc cref="UnitOfWorkTransactionLocks.TryAcquireShared(string, TimeSpan?)" />
        public TransactionLockHandle? TryAcquireShared<TKey>(
            LockKey<TKey> lockKey,
            TKey key,
            TimeSpan? acquireTimeout = null
        )
            where TKey : notnull =>
            Argument.IsNotNull(locks).TryAcquireShared(Argument.IsNotNull(lockKey).GetResource(key), acquireTimeout);

        /// <inheritdoc cref="UnitOfWorkTransactionLocks.AcquireAsync(string, TimeSpan?, CancellationToken)" />
        public ValueTask<TransactionLockHandle> AcquireAsync(
            LockKey lockKey,
            TimeSpan? acquireTimeout = null,
            CancellationToken cancellationToken = default
        ) =>
            Argument.IsNotNull(locks).AcquireAsync(Argument.IsNotNull(lockKey).Name, acquireTimeout, cancellationToken);

        /// <inheritdoc cref="UnitOfWorkTransactionLocks.TryAcquireAsync(string, TimeSpan?, CancellationToken)" />
        public ValueTask<TransactionLockHandle?> TryAcquireAsync(
            LockKey lockKey,
            TimeSpan? acquireTimeout = null,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(locks)
                .TryAcquireAsync(Argument.IsNotNull(lockKey).Name, acquireTimeout, cancellationToken);

        /// <inheritdoc cref="UnitOfWorkTransactionLocks.AcquireSharedAsync(string, TimeSpan?, CancellationToken)" />
        public ValueTask<TransactionLockHandle> AcquireSharedAsync(
            LockKey lockKey,
            TimeSpan? acquireTimeout = null,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(locks)
                .AcquireSharedAsync(Argument.IsNotNull(lockKey).Name, acquireTimeout, cancellationToken);

        /// <inheritdoc cref="UnitOfWorkTransactionLocks.TryAcquireSharedAsync(string, TimeSpan?, CancellationToken)" />
        public ValueTask<TransactionLockHandle?> TryAcquireSharedAsync(
            LockKey lockKey,
            TimeSpan? acquireTimeout = null,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(locks)
                .TryAcquireSharedAsync(Argument.IsNotNull(lockKey).Name, acquireTimeout, cancellationToken);

        /// <inheritdoc cref="UnitOfWorkTransactionLocks.Acquire(string, TimeSpan?)" />
        public TransactionLockHandle Acquire(LockKey lockKey, TimeSpan? acquireTimeout = null) =>
            Argument.IsNotNull(locks).Acquire(Argument.IsNotNull(lockKey).Name, acquireTimeout);

        /// <inheritdoc cref="UnitOfWorkTransactionLocks.TryAcquire(string, TimeSpan?)" />
        public TransactionLockHandle? TryAcquire(LockKey lockKey, TimeSpan? acquireTimeout = null) =>
            Argument.IsNotNull(locks).TryAcquire(Argument.IsNotNull(lockKey).Name, acquireTimeout);

        /// <inheritdoc cref="UnitOfWorkTransactionLocks.AcquireShared(string, TimeSpan?)" />
        public TransactionLockHandle AcquireShared(LockKey lockKey, TimeSpan? acquireTimeout = null) =>
            Argument.IsNotNull(locks).AcquireShared(Argument.IsNotNull(lockKey).Name, acquireTimeout);

        /// <inheritdoc cref="UnitOfWorkTransactionLocks.TryAcquireShared(string, TimeSpan?)" />
        public TransactionLockHandle? TryAcquireShared(LockKey lockKey, TimeSpan? acquireTimeout = null) =>
            Argument.IsNotNull(locks).TryAcquireShared(Argument.IsNotNull(lockKey).Name, acquireTimeout);
    }
}
