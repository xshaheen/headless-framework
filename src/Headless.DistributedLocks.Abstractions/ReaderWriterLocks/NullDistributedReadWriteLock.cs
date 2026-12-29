// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.DistributedLocks;

/// <summary>
/// Tests-only <see cref="IDistributedReadWriteLock"/> that never contends.
/// Every read and write acquire succeeds immediately and every renew returns true.
/// </summary>
public sealed class NullDistributedReadWriteLock(
    TimeProvider timeProvider,
    ILogger<NullDistributedReadWriteLock>? logger = null
) : IDistributedReadWriteLock
{
    /// <inheritdoc />
    public TimeProvider TimeProvider { get; } = Argument.IsNotNull(timeProvider);

    /// <inheritdoc />
    public ILogger Logger { get; } = logger ?? NullLogger<NullDistributedReadWriteLock>.Instance;

    /// <inheritdoc />
    public TimeSpan DefaultTimeUntilExpires => TimeSpan.FromMinutes(20);

    /// <inheritdoc />
    public TimeSpan DefaultAcquireTimeout => TimeSpan.FromSeconds(30);

    /// <inheritdoc />
    public Task<IDistributedLease> AcquireReadLockAsync(
        string resource,
        DistributedLockAcquireOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        NullDistributedLockValidation.ValidateResource(resource);
        NullDistributedLockValidation.ValidateAcquireOptions(options, allowInfinite: true);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult<IDistributedLease>(new NullReaderWriterLock(resource, TimeProvider));
    }

    /// <inheritdoc />
    public Task<IDistributedLease?> TryAcquireReadLockAsync(
        string resource,
        DistributedLockAcquireOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        NullDistributedLockValidation.ValidateResource(resource);
        NullDistributedLockValidation.ValidateAcquireOptions(options, allowInfinite: true);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult<IDistributedLease?>(new NullReaderWriterLock(resource, TimeProvider));
    }

    /// <inheritdoc />
    public Task<IDistributedLease> AcquireWriteLockAsync(
        string resource,
        DistributedLockAcquireOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        NullDistributedLockValidation.ValidateResource(resource);
        NullDistributedLockValidation.ValidateAcquireOptions(options, allowInfinite: true);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult<IDistributedLease>(new NullReaderWriterLock(resource, TimeProvider));
    }

    /// <inheritdoc />
    public Task<IDistributedLease?> TryAcquireWriteLockAsync(
        string resource,
        DistributedLockAcquireOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        NullDistributedLockValidation.ValidateResource(resource);
        NullDistributedLockValidation.ValidateAcquireOptions(options, allowInfinite: true);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult<IDistributedLease?>(new NullReaderWriterLock(resource, TimeProvider));
    }

    /// <inheritdoc />
    public Task<bool> IsReadLockedAsync(string resource, CancellationToken cancellationToken = default)
    {
        NullDistributedLockValidation.ValidateResource(resource);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(false);
    }

    /// <inheritdoc />
    public Task<bool> IsWriteLockedAsync(string resource, CancellationToken cancellationToken = default)
    {
        NullDistributedLockValidation.ValidateResource(resource);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(false);
    }

    /// <inheritdoc />
    public Task<long> GetReaderCountAsync(string resource, CancellationToken cancellationToken = default)
    {
        NullDistributedLockValidation.ValidateResource(resource);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(0L);
    }

    private sealed class NullReaderWriterLock(string resource, TimeProvider timeProvider) : IDistributedLease
    {
        private int _renewalCount;

        public string LeaseId { get; } = Guid.NewGuid().ToString("N");

        public LockFencingToken? FencingToken => null;

        public string Resource { get; } = resource;

        public int RenewalCount => Volatile.Read(ref _renewalCount);

        public DateTimeOffset AcquiredAt { get; } = timeProvider.GetUtcNow();

        public TimeSpan TimeWaitedForLock => TimeSpan.Zero;

        public CancellationToken LostToken => CancellationToken.None;

        public bool CanObserveLoss => false;

        public Task ReleaseAsync()
        {
            return Task.CompletedTask;
        }

        public Task<bool> RenewAsync(TimeSpan? timeUntilExpires = null, CancellationToken cancellationToken = default)
        {
            NullDistributedLockValidation.ValidateRenewTimeUntilExpires(timeUntilExpires, allowInfinite: true);
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _renewalCount);

            return Task.FromResult(true);
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
