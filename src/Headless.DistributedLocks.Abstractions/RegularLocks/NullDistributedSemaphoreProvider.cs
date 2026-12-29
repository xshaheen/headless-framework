// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.DistributedLocks;

/// <summary>
/// No-op <see cref="IDistributedSemaphoreProvider"/> where every acquire succeeds immediately. This
/// is opt-in: it is never registered automatically, and there is no fallback wiring when a real
/// semaphore provider is absent. Register it explicitly (e.g. for tests or single-node scenarios
/// that want a permissive semaphore) when this behavior is desired.
/// </summary>
public sealed class NullDistributedSemaphoreProvider(
    TimeProvider timeProvider,
    ILogger<NullDistributedSemaphoreProvider>? logger = null
) : IDistributedSemaphoreProvider
{
    /// <inheritdoc />
    public TimeProvider TimeProvider { get; } = Argument.IsNotNull(timeProvider);

    /// <inheritdoc />
    public ILogger Logger { get; } = logger ?? NullLogger<NullDistributedSemaphoreProvider>.Instance;

    /// <inheritdoc />
    public TimeSpan DefaultTimeUntilExpires => TimeSpan.FromMinutes(20);

    /// <inheritdoc />
    public TimeSpan DefaultAcquireTimeout => TimeSpan.FromSeconds(30);

    /// <inheritdoc />
    public IDistributedSemaphore CreateSemaphore(string resource, int maxCount)
    {
        NullDistributedLockValidation.ValidateResource(resource);
        Argument.IsGreaterThanOrEqualTo(maxCount, 1);

        return new NullDistributedSemaphore(resource, maxCount, TimeProvider);
    }

    /// <inheritdoc />
    public Task<long> GetHolderCountAsync(string resource, CancellationToken cancellationToken = default)
    {
        NullDistributedLockValidation.ValidateResource(resource);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(0L);
    }

    private sealed class NullDistributedSemaphore(string resource, int maxCount, TimeProvider timeProvider)
        : IDistributedSemaphore
    {
        public string Resource { get; } = resource;

        public int MaxCount { get; } = maxCount;

        public Task<IDistributedLease> AcquireAsync(
            DistributedLockAcquireOptions? options = null,
            CancellationToken cancellationToken = default
        )
        {
            NullDistributedLockValidation.ValidateAcquireOptions(options, allowInfinite: false);
            cancellationToken.ThrowIfCancellationRequested();

            return Task.FromResult<IDistributedLease>(new NullSemaphoreSlot(Resource, timeProvider));
        }

        public Task<IDistributedLease?> TryAcquireAsync(
            DistributedLockAcquireOptions? options = null,
            CancellationToken cancellationToken = default
        )
        {
            NullDistributedLockValidation.ValidateAcquireOptions(options, allowInfinite: false);
            cancellationToken.ThrowIfCancellationRequested();

            return Task.FromResult<IDistributedLease?>(new NullSemaphoreSlot(Resource, timeProvider));
        }
    }

    private sealed class NullSemaphoreSlot(string resource, TimeProvider timeProvider) : IDistributedLease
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
