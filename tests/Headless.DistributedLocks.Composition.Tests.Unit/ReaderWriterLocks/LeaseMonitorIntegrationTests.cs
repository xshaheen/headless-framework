// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.DistributedLocks;
using Headless.DistributedLocks.InMemory;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests.ReaderWriterLocks;

public sealed class LeaseMonitorIntegrationTests : TestBase
{
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly InMemoryDistributedReadWriteLockStorage _storage;
    private readonly IGuidGenerator _guidGenerator = Substitute.For<IGuidGenerator>();

    public LeaseMonitorIntegrationTests()
    {
        _storage = new InMemoryDistributedReadWriteLockStorage(_timeProvider);
    }

    [Theory]
    [InlineData(DistributedLockMode.Read)]
    [InlineData(DistributedLockMode.Write)]
    public async Task should_renew_lease_when_auto_extend_succeeds(DistributedLockMode mode)
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var cadence = TimeSpan.FromSeconds(1);
        var provider = _CreateProvider(timeProvider: timeProvider);
        await using var handle = await _AcquireAsync(
            provider,
            mode,
            _NewResource(),
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(3),
                Monitoring = LockMonitoringMode.AutoExtend,
            }
        );

        for (var i = 0; i < 5; i++)
        {
            await timeProvider.AdvanceCadenceAsync(cadence, AbortToken);
        }

        await timeProvider.WaitForTimerAsync(cadence, AbortToken);

        handle.RenewalCount.Should().BeGreaterThanOrEqualTo(3);
        handle.LostToken.IsCancellationRequested.Should().BeFalse();
    }

    [Theory]
    [InlineData(DistributedLockMode.Read, LockMonitoringMode.AutoExtend, 3, 1)]
    [InlineData(DistributedLockMode.Write, LockMonitoringMode.AutoExtend, 3, 1)]
    [InlineData(DistributedLockMode.Read, LockMonitoringMode.Monitor, 10, 3)]
    [InlineData(DistributedLockMode.Write, LockMonitoringMode.Monitor, 10, 3)]
    public async Task should_signal_lease_loss_when_probe_returns_false(
        DistributedLockMode mode,
        LockMonitoringMode monitoring,
        int leaseSeconds,
        int advanceStepSeconds
    )
    {
        var provider = _CreateProvider();
        var resource = _NewResource();
        var scopedResource = $"distributed-lock:{resource}";
        await using var handle = await _AcquireAsync(
            provider,
            mode,
            resource,
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(leaseSeconds),
                Monitoring = monitoring,
            }
        );

        if (mode is DistributedLockMode.Read)
        {
            await _storage.ReleaseReadAsync(scopedResource, handle.LeaseId, AbortToken);
        }
        else
        {
            await _storage.ReleaseWriteAsync(scopedResource, handle.LeaseId, AbortToken);
            await _storage.TryAcquireWriteAsync(
                scopedResource,
                "foreign-writer",
                DistributedLockCoreHelpers.GetWriterWaitingId("foreign-writer"),
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(2),
                AbortToken
            );
        }

        for (var i = 0; i < 10 && !handle.LostToken.IsCancellationRequested; i++)
        {
            _timeProvider.Advance(TimeSpan.FromSeconds(advanceStepSeconds));
            await DistributedLockTestSupport.DrainUntilAsync(
                () => handle.LostToken.IsCancellationRequested,
                AbortToken
            );
        }

        handle.LostToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_hold_read_handle_when_monitor_only_validate_succeeds()
    {
        var provider = _CreateProvider();
        await using var handle = await provider.AcquireReadLockAsync(
            _NewResource(),
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                Monitoring = LockMonitoringMode.Monitor,
            },
            AbortToken
        );

        for (var i = 0; i < 3; i++)
        {
            _timeProvider.Advance(TimeSpan.FromSeconds(2));
            await Task.Yield();
        }

        handle.RenewalCount.Should().Be(0);
        handle.LostToken.IsCancellationRequested.Should().BeFalse();
    }

    [Theory]
    [InlineData(LockMonitoringMode.Monitor)]
    [InlineData(LockMonitoringMode.AutoExtend)]
    public async Task should_not_signal_lease_loss_when_storage_throws_transient_exception(
        LockMonitoringMode monitoring
    )
    {
        var faulty = new InterceptingStorage(_timeProvider);
        var provider = _CreateProvider(faulty);
        await using var handle = await provider.AcquireReadLockAsync(
            _NewResource(),
            new DistributedLockAcquireOptions { TimeUntilExpires = TimeSpan.FromSeconds(10), Monitoring = monitoring },
            AbortToken
        );

        // Transient probe failures record Unknown and do not fire LostToken before the safety-net deadline.
        faulty.FaultProbes = true;
        for (var i = 0; i < 2; i++)
        {
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        handle.LostToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task should_coalesce_concurrent_lease_probes_into_single_storage_call()
    {
        var counting = new InterceptingStorage(_timeProvider);
        var provider = _CreateProvider(counting);
        await using var handle = await provider.AcquireReadLockAsync(
            _NewResource(),
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                Monitoring = LockMonitoringMode.AutoExtend,
            },
            AbortToken
        );
        var leaseHandle = (LeaseMonitor.ILeaseHandle)handle;
        counting.ExtendCalls = 0;

        counting.BlockExtend();
        var t1 = leaseHandle.RenewOrValidateLeaseAsync(AbortToken);
        var t2 = leaseHandle.RenewOrValidateLeaseAsync(AbortToken);
        counting.ReleaseExtend();
        await Task.WhenAll(t1, t2);

        counting.ExtendCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_keep_handle_lost_token_none_when_monitoring_is_disabled()
    {
        var provider = _CreateProvider();

        await using var handle = await provider.AcquireReadLockAsync(_NewResource(), cancellationToken: AbortToken);

        handle.LostToken.Should().Be(CancellationToken.None);
        handle.CanObserveLoss.Should().BeFalse();
    }

    [Theory]
    [InlineData(DistributedLockMode.Read)]
    [InlineData(DistributedLockMode.Write)]
    public async Task should_fire_handle_lost_token_one_margin_before_lease_expiry_when_monitor_probes_stay_held(
        DistributedLockMode mode
    )
    {
        // Monitor mode, 10s lease, no renewals -> safety deadline is 10s - min(10% of 10s, 5s) = 9s.
        var provider = _CreateProvider();
        var resource = _NewResource();
        await using var handle = await _AcquireAsync(
            provider,
            mode,
            resource,
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                Monitoring = LockMonitoringMode.Monitor,
            }
        );

        _timeProvider.Advance(TimeSpan.FromSeconds(9) - TimeSpan.FromMilliseconds(1));
        await DistributedLockTestSupport.DrainUntilAsync(() => handle.LostToken.IsCancellationRequested, AbortToken);
        handle.LostToken.IsCancellationRequested.Should().BeFalse();

        var lostSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = handle.LostToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            lostSignal
        );
        _timeProvider.Advance(TimeSpan.FromMilliseconds(1));

        await lostSignal.Task.Bounded();
        var rwMode = mode is DistributedLockMode.Read ? ReaderWriterLockMode.Read : ReaderWriterLockMode.Write;
        (await provider.ValidateAsync(rwMode, resource, handle.LeaseId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_dispose_handle_without_firing_handle_lost_when_monitoring_is_enabled()
    {
        var provider = _CreateProvider();
        var resource = _NewResource();
        var handle = await provider.AcquireWriteLockAsync(
            resource,
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                Monitoring = LockMonitoringMode.Monitor,
            },
            AbortToken
        );

        await handle.DisposeAsync();

        handle.LostToken.IsCancellationRequested.Should().BeFalse();
        provider.GetActiveMonitorCount(resource).Should().Be(0);
    }

    private string _NewResource() => Faker.Random.AlphaNumeric(10);

    private static Task<IDistributedLease> _AcquireAsync(
        DistributedReadWriteLock provider,
        DistributedLockMode mode,
        string resource,
        DistributedLockAcquireOptions options
    ) =>
        mode is DistributedLockMode.Read
            ? provider.AcquireReadLockAsync(resource, options, AbortToken)
            : provider.AcquireWriteLockAsync(resource, options, AbortToken);

    private DistributedReadWriteLock _CreateProvider(
        IDistributedReadWriteLockStorage? storage = null,
        FakeTimeProvider? timeProvider = null
    )
    {
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());
        var effectiveTimeProvider = timeProvider ?? _timeProvider;

        return new DistributedReadWriteLock(
            storage
                ?? (
                    timeProvider is null ? _storage : new InMemoryDistributedReadWriteLockStorage(effectiveTimeProvider)
                ),
            Substitute.For<IDistributedLockReleaseSignal>(),
            new DistributedLockOptions(),
            _guidGenerator,
            effectiveTimeProvider,
            LoggerFactory.CreateLogger<DistributedReadWriteLock>()
        );
    }

    private sealed class InterceptingStorage(TimeProvider timeProvider) : IDistributedReadWriteLockStorage
    {
        private readonly InMemoryDistributedReadWriteLockStorage _inner = new(timeProvider);
        private volatile TaskCompletionSource? _extendGate;
        private int _extendCalls;

        public bool FaultProbes { get; set; }

        public int ExtendCalls
        {
            get => Volatile.Read(ref _extendCalls);
            set => Volatile.Write(ref _extendCalls, value);
        }

        public void BlockExtend() =>
            _extendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseExtend() => _extendGate?.TrySetResult();

        public ValueTask<bool> TryAcquireReadAsync(
            string resource,
            string leaseId,
            TimeSpan? ttl = null,
            CancellationToken cancellationToken = default
        ) => _inner.TryAcquireReadAsync(resource, leaseId, ttl, cancellationToken);

        public async ValueTask<bool> TryExtendReadAsync(
            string resource,
            string leaseId,
            TimeSpan? ttl = null,
            CancellationToken cancellationToken = default
        )
        {
            if (FaultProbes)
            {
                throw new TimeoutException("transient");
            }

            Interlocked.Increment(ref _extendCalls);

            if (_extendGate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return await _inner.TryExtendReadAsync(resource, leaseId, ttl, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask ReleaseReadAsync(
            string resource,
            string leaseId,
            CancellationToken cancellationToken = default
        ) => _inner.ReleaseReadAsync(resource, leaseId, cancellationToken);

        public ValueTask<bool> TryAcquireWriteAsync(
            string resource,
            string leaseId,
            string waitingId,
            TimeSpan? ttl = null,
            TimeSpan? markerTtl = null,
            CancellationToken cancellationToken = default
        ) => _inner.TryAcquireWriteAsync(resource, leaseId, waitingId, ttl, markerTtl, cancellationToken);

        public ValueTask<bool> TryExtendWriteAsync(
            string resource,
            string leaseId,
            TimeSpan? ttl = null,
            CancellationToken cancellationToken = default
        ) =>
            FaultProbes
                ? ValueTask.FromException<bool>(new TimeoutException("transient"))
                : _inner.TryExtendWriteAsync(resource, leaseId, ttl, cancellationToken);

        public ValueTask ReleaseWriteAsync(
            string resource,
            string leaseId,
            CancellationToken cancellationToken = default
        ) => _inner.ReleaseWriteAsync(resource, leaseId, cancellationToken);

        public ValueTask<bool> ValidateReadAsync(
            string resource,
            string leaseId,
            CancellationToken cancellationToken = default
        ) =>
            FaultProbes
                ? ValueTask.FromException<bool>(new TimeoutException("transient"))
                : _inner.ValidateReadAsync(resource, leaseId, cancellationToken);

        public ValueTask<bool> ValidateWriteAsync(
            string resource,
            string leaseId,
            CancellationToken cancellationToken = default
        ) =>
            FaultProbes
                ? ValueTask.FromException<bool>(new TimeoutException("transient"))
                : _inner.ValidateWriteAsync(resource, leaseId, cancellationToken);

        public ValueTask<bool> IsReadLockedAsync(string resource, CancellationToken cancellationToken = default) =>
            _inner.IsReadLockedAsync(resource, cancellationToken);

        public ValueTask<bool> IsWriteLockedAsync(string resource, CancellationToken cancellationToken = default) =>
            _inner.IsWriteLockedAsync(resource, cancellationToken);

        public ValueTask<long> GetReaderCountAsync(string resource, CancellationToken cancellationToken = default) =>
            _inner.GetReaderCountAsync(resource, cancellationToken);
    }
}
