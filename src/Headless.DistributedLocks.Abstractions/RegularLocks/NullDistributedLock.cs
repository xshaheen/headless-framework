// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.DistributedLocks;

/// <summary>
/// Fallback <see cref="IDistributedLock"/> registered when no real provider is wired up.
/// Always grants the lock — every acquire succeeds and every renew returns true.
/// Single-replica deployments (no contention) work correctly; multi-replica deployments with
/// storage-based locks enabled should detect this sentinel by type and warn at startup.
/// </summary>
public sealed class NullDistributedLock(TimeProvider timeProvider, ILogger<NullDistributedLock>? logger = null)
    : IDistributedLock
{
    /// <inheritdoc />
    public TimeProvider TimeProvider { get; } = Argument.IsNotNull(timeProvider);

    /// <inheritdoc />
    public ILogger Logger { get; } = logger ?? NullLogger<NullDistributedLock>.Instance;

    /// <inheritdoc />
    public TimeSpan DefaultTimeUntilExpires => TimeSpan.FromMinutes(20);

    /// <inheritdoc />
    public TimeSpan DefaultAcquireTimeout => TimeSpan.FromSeconds(30);

    /// <inheritdoc />
    public Task<IDistributedLease> AcquireAsync(
        string resource,
        DistributedLockAcquireOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        NullDistributedLockValidation.ValidateResource(resource);
        NullDistributedLockValidation.ValidateAcquireOptions(options, allowInfinite: true);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult<IDistributedLease>(new NullDistributedLease(resource, TimeProvider));
    }

    /// <inheritdoc />
    public Task<IDistributedLease?> TryAcquireAsync(
        string resource,
        DistributedLockAcquireOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        NullDistributedLockValidation.ValidateResource(resource);
        NullDistributedLockValidation.ValidateAcquireOptions(options, allowInfinite: true);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult<IDistributedLease?>(new NullDistributedLease(resource, TimeProvider));
    }

    /// <inheritdoc />
    public Task<bool> RenewAsync(
        string resource,
        string leaseId,
        TimeSpan? timeUntilExpires = null,
        CancellationToken cancellationToken = default
    )
    {
        NullDistributedLockValidation.ValidateResource(resource);
        NullDistributedLockValidation.ValidateLeaseId(leaseId);
        NullDistributedLockValidation.ValidateRenewTimeUntilExpires(timeUntilExpires, allowInfinite: true);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(true);
    }

    /// <inheritdoc />
    public Task<string?> GetLeaseIdAsync(string resource, CancellationToken cancellationToken = default)
    {
        NullDistributedLockValidation.ValidateResource(resource);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult<string?>(null);
    }

    /// <inheritdoc />
    public Task ReleaseAsync(string resource, string leaseId, CancellationToken cancellationToken = default)
    {
        NullDistributedLockValidation.ValidateResource(resource);
        NullDistributedLockValidation.ValidateLeaseId(leaseId);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> IsLockedAsync(string resource, CancellationToken cancellationToken = default)
    {
        NullDistributedLockValidation.ValidateResource(resource);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(false);
    }

    /// <inheritdoc />
    public Task<TimeSpan?> GetExpirationAsync(string resource, CancellationToken cancellationToken = default)
    {
        NullDistributedLockValidation.ValidateResource(resource);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult<TimeSpan?>(null);
    }

    /// <inheritdoc />
    public Task<DistributedLockInfo?> GetLockInfoAsync(string resource, CancellationToken cancellationToken = default)
    {
        NullDistributedLockValidation.ValidateResource(resource);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult<DistributedLockInfo?>(null);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DistributedLockInfo>> ListActiveLocksAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult<IReadOnlyList<DistributedLockInfo>>([]);
    }

    /// <inheritdoc />
    public Task<long> GetActiveLocksCountAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(0L);
    }

    private sealed class NullDistributedLease(string resource, TimeProvider timeProvider) : IDistributedLease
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
