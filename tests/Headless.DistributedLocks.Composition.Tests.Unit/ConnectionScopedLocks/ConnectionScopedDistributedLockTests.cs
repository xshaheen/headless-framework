// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless;
using Headless.DistributedLocks;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Tests.InMemory;

namespace Tests.ConnectionScopedLocks;

public sealed class ConnectionScopedDistributedLockTests : TestBase
{
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly FakeConnectionScopedLockStorage _storage = new();
    private readonly FakeReleaseSignal _releaseSignal = new();
    private readonly IGuidGenerator _guidGenerator = Substitute.For<IGuidGenerator>();

    [Fact]
    public void should_expose_injected_time_provider()
    {
        var provider = _CreateProvider();

        provider.TimeProvider.Should().BeSameAs(_timeProvider);
    }

    [Fact]
    public void should_delegate_clock_and_logger_to_backing_mutex_provider_when_read_write_lock()
    {
        var mutexProvider = _CreateProvider();

        var rwProvider = new ConnectionScopedReadWriteLock(mutexProvider);

        rwProvider.TimeProvider.Should().BeSameAs(mutexProvider.TimeProvider);
        rwProvider.Logger.Should().BeSameAs(mutexProvider.Logger);
    }

    [Fact]
    public async Task should_carry_the_token_the_storage_drew_with_the_grant_when_exclusive()
    {
        _storage.GrantFencingToken = new LockFencingToken(42);
        var provider = _CreateProvider();

        await using var handle = await provider.AcquireAsync(_NewResource(), cancellationToken: AbortToken);

        handle.FencingToken.Should().Be(new LockFencingToken(42));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task should_control_release_wake_up_publication_based_on_options(
        bool notifyOnRelease,
        int expectedPublishCount
    )
    {
        var provider = _CreateProvider();
        var options = notifyOnRelease
            ? null
            : new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero, NotifyWaitersOnRelease = false };

        var handle = await provider.TryAcquireAsync(_NewResource(), options, AbortToken);
        handle.Should().NotBeNull();

        await handle!.DisposeAsync();

        _releaseSignal.PublishCount.Should().Be(expectedPublishCount);
    }

    [Fact]
    public async Task should_reject_skipping_the_release_wake_up_when_the_acquirer_waits()
    {
        var provider = _CreateProvider();
        var options = new DistributedLockAcquireOptions { NotifyWaitersOnRelease = false };

        var act = async () => await provider.TryAcquireAsync(_NewResource(), options, AbortToken);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*NotifyWaitersOnRelease*");
    }

    [Fact]
    public async Task should_issue_guid_formatted_lease_id()
    {
        var provider = _CreateProvider();
        _guidGenerator.Create().Returns(new Guid("00112233-4455-6677-8899-aabbccddeeff"));

        await using var result = await provider.AcquireAsync(_NewResource(), cancellationToken: AbortToken);

        result.LeaseId.Should().Be("00112233445566778899aabbccddeeff");
    }

    [Theory]
    [InlineData(-5_000d)]
    [InlineData((double)int.MaxValue + 1)]
    public async Task should_throw_when_acquire_timeout_is_out_of_range(double milliseconds)
    {
        var provider = _CreateProvider();
        var options = new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromMilliseconds(milliseconds) };

        var act = async () => await provider.TryAcquireAsync(_NewResource(), options, AbortToken);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("acquireTimeout");
    }

    [Fact]
    public async Task should_jitter_polling_fallback_across_waits_when_waiting_for_contention()
    {
        const int contendedAttempts = 50;
        var pollingFallback = TimeSpan.FromSeconds(7);

        for (var i = 0; i < contendedAttempts; i++)
        {
            _storage.AcquireResults.Enqueue(false);
        }

        _storage.AcquireResults.Enqueue(true);
        var provider = _CreateProvider(pollingFallback: pollingFallback);

        await using var handle = await provider.TryAcquireAsync(
            _NewResource(),
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromMinutes(10) },
            AbortToken
        );

        handle.Should().NotBeNull();
        var waits = _releaseSignal.WaitDurations;
        waits.Should().HaveCount(contendedAttempts);
        waits
            .Should()
            .AllSatisfy(wait =>
                wait.Should()
                    .BeGreaterThanOrEqualTo(pollingFallback * 0.8)
                    .And.BeLessThanOrEqualTo(pollingFallback * 1.2)
            );
        // Distinct values on both sides of base prove real jitter (not a constant offset).
        waits.Distinct().Should().HaveCountGreaterThan(1);
        waits.Should().Contain(wait => wait < pollingFallback);
        waits.Should().Contain(wait => wait > pollingFallback);
    }

    [Fact]
    public async Task should_pace_contended_storage_retries_through_the_real_polling_signal()
    {
        _storage.AcquireResults.Enqueue(false);
        _storage.AcquireResults.Enqueue(true);
        var provider = _CreateProvider(
            pollingFallback: TimeSpan.FromMilliseconds(100),
            releaseSignal: new PollingReleaseSignal(_timeProvider)
        );

        var acquire = provider.TryAcquireAsync(
            _NewResource(),
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromMinutes(1) },
            AbortToken
        );

        await DistributedLockTestSupport.WaitUntilAsync(() => _storage.AcquireCount == 1, AbortToken);

        // Jitter stays in [80ms, 120ms): no second attempt before the lower bound.
        _timeProvider.Advance(TimeSpan.FromMilliseconds(80) - TimeSpan.FromTicks(1));
        await Task.Yield();
        _storage.AcquireCount.Should().Be(1);

        // Crossing the upper bound completes the polling signal and re-probes storage.
        _timeProvider.Advance(TimeSpan.FromMilliseconds(40) + TimeSpan.FromTicks(1));
        await DistributedLockTestSupport.WaitUntilAsync(() => _storage.AcquireCount == 2, AbortToken);

        await using var handle = await acquire.Bounded();
        handle.Should().NotBeNull();
        _storage.AcquireCount.Should().Be(2);
    }

    [Fact]
    public async Task should_emit_a_lock_acquire_activity_with_the_resource_tag_when_a_lock_is_acquired()
    {
        using var telemetry = new TelemetryRecorder("Headless.DistributedLocks", metrics: false);
        var provider = _CreateProvider();
        var resource = _NewResource();

        await using var handle = await provider.AcquireAsync(resource, cancellationToken: AbortToken);

        // Filter by this test's unique resource tag so parallel tests sharing the process-wide source cannot interfere.
        telemetry
            .Activities.Should()
            .ContainSingle(a =>
                a.OperationName == "lock.acquire" && (string?)a.GetTagItem("headless.lock.resource") == resource
            );
    }

    [Theory]
    [InlineData(LockMonitoringMode.None, false)]
    [InlineData(LockMonitoringMode.Monitor, true)]
    public async Task should_expose_handle_lost_token_only_when_monitoring_is_enabled(
        LockMonitoringMode monitoring,
        bool expectedCanObserveLoss
    )
    {
        using var connectionLostCts = new CancellationTokenSource();
        _storage.ConnectionLostToken = connectionLostCts.Token;
        var provider = _CreateProvider();
        var options =
            monitoring is LockMonitoringMode.None
                ? null
                : new DistributedLockAcquireOptions { Monitoring = monitoring };

        await using var handle = await provider.AcquireAsync(_NewResource(), options, AbortToken);

        handle.CanObserveLoss.Should().Be(expectedCanObserveLoss);
        handle.LostToken.Should().Be(expectedCanObserveLoss ? connectionLostCts.Token : CancellationToken.None);
    }

    [Fact]
    public async Task should_return_lock_info_for_remote_holder_without_local_lease_id()
    {
        var resource = _NewResource();
        var storage = new FakeConnectionScopedLockStorage();
        storage.RemoteLockedResources.Add(resource);
        var provider = _CreateProvider(storage: storage);

        var leaseId = await provider.GetLeaseIdAsync(resource, AbortToken);
        var isLocked = await provider.IsLockedAsync(resource, AbortToken);
        var info = await provider.GetLockInfoAsync(resource, AbortToken);

        leaseId.Should().BeNull();
        isLocked.Should().BeTrue();
        info.Should().NotBeNull();
        info!.Resource.Should().Be(resource);
        info.LeaseId.Should().BeNull();
        info.TimeToLive.Should().BeNull();
    }

    [Fact]
    public async Task should_renew_held_lease_by_resource_and_lease_id()
    {
        var provider = _CreateProvider();
        var resource = _NewResource();

        await using var handle = await provider.AcquireAsync(resource, cancellationToken: AbortToken);

        (await provider.RenewAsync(resource, handle.LeaseId, cancellationToken: AbortToken)).Should().BeTrue();
        (await provider.RenewAsync(resource, handle.LeaseId, Timeout.InfiniteTimeSpan, AbortToken)).Should().BeTrue();
        (await provider.RenewAsync(resource, handle.LeaseId, TimeSpan.FromSeconds(30), AbortToken)).Should().BeTrue();
        (await handle.RenewAsync(cancellationToken: AbortToken)).Should().BeTrue();
        (await handle.RenewAsync(Timeout.InfiniteTimeSpan, AbortToken)).Should().BeTrue();
        (await handle.RenewAsync(TimeSpan.FromSeconds(30), AbortToken)).Should().BeTrue();
        handle.RenewalCount.Should().Be(0, "a connection-scoped renewal confirms ownership and extends nothing");
    }

    [Theory]
    [InlineData("released")]
    [InlineData("out-of-band-released")]
    [InlineData("connection-lost")]
    public async Task should_not_renew_lease_after_invalidation(string invalidation)
    {
        using var connectionLostCts = new CancellationTokenSource();
        _storage.ConnectionLostToken = connectionLostCts.Token;
        var provider = _CreateProvider();
        var resource = _NewResource();
        var options = invalidation switch
        {
            "out-of-band-released" => new DistributedLockAcquireOptions { ReleaseOnDispose = false },
            "connection-lost" => new DistributedLockAcquireOptions
            {
                Monitoring = LockMonitoringMode.Monitor,
                ReleaseOnDispose = false,
            },
            _ => null,
        };

        await using var handle = await provider.AcquireAsync(resource, options, AbortToken);

        switch (invalidation)
        {
            case "released":
                await handle.ReleaseAsync();
                break;
            case "out-of-band-released":
                await provider.ReleaseAsync(resource, handle.LeaseId, AbortToken);
                break;
            case "connection-lost":
                await connectionLostCts.CancelAsync();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(invalidation));
        }

        (await handle.RenewAsync(cancellationToken: AbortToken)).Should().BeFalse();
        (await provider.RenewAsync(resource, handle.LeaseId, cancellationToken: AbortToken)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_renew_when_resource_or_lease_id_does_not_match(bool wrongResource)
    {
        var provider = _CreateProvider();
        var resource = _NewResource();

        await using var handle = await provider.AcquireAsync(resource, cancellationToken: AbortToken);

        var probeResource = wrongResource ? resource + "-other" : resource;
        var probeLeaseId = wrongResource ? handle.LeaseId : Faker.Random.AlphaNumeric(32);

        (await provider.RenewAsync(probeResource, probeLeaseId, cancellationToken: AbortToken)).Should().BeFalse();
        (await provider.RenewAsync(resource, handle.LeaseId, cancellationToken: AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_not_renew_read_write_handles_after_release()
    {
        var rwProvider = new ConnectionScopedReadWriteLock(_CreateProvider());

        await using var reader = await rwProvider.AcquireReadLockAsync(_NewResource(), cancellationToken: AbortToken);
        await using var writer = await rwProvider.AcquireWriteLockAsync(_NewResource(), cancellationToken: AbortToken);

        (await reader.RenewAsync(cancellationToken: AbortToken)).Should().BeTrue();
        (await writer.RenewAsync(cancellationToken: AbortToken)).Should().BeTrue();

        await reader.ReleaseAsync();
        await writer.ReleaseAsync();

        (await reader.RenewAsync(cancellationToken: AbortToken)).Should().BeFalse();
        (await writer.RenewAsync(cancellationToken: AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_fence_write_handles_but_not_read_handles()
    {
        // Storage returns a token for every grant; readers must still carry none.
        _storage.GrantFencingToken = new LockFencingToken(7);
        var rwProvider = new ConnectionScopedReadWriteLock(_CreateProvider());

        await using var reader = await rwProvider.AcquireReadLockAsync(_NewResource(), cancellationToken: AbortToken);
        await using var writer = await rwProvider.AcquireWriteLockAsync(_NewResource(), cancellationToken: AbortToken);

        reader.FencingToken.Should().BeNull();
        writer.FencingToken.Should().Be(new LockFencingToken(7));
    }

    [Theory]
    [InlineData(null, "lease")]
    [InlineData("resource", null)]
    [InlineData(" ", "lease")]
    [InlineData("resource", " ")]
    public async Task should_reject_invalid_renew_arguments(string? resource, string? leaseId)
    {
        var provider = _CreateProvider();

        var act = async () => await provider.RenewAsync(resource!, leaseId!, cancellationToken: AbortToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(-5_000d)]
    [InlineData((double)int.MaxValue + 1)]
    public async Task should_reject_invalid_time_until_expires_on_renew(double milliseconds)
    {
        var provider = _CreateProvider();
        var resource = _NewResource();
        await using var handle = await provider.AcquireAsync(resource, cancellationToken: AbortToken);
        var invalid = TimeSpan.FromMilliseconds(milliseconds);

        var providerRenew = async () => await provider.RenewAsync(resource, handle.LeaseId, invalid, AbortToken);
        var handleRenew = async () => await handle.RenewAsync(invalid, AbortToken);

        await providerRenew.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await handleRenew.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(true, "Maximum waiters per resource")]
    [InlineData(false, "Maximum concurrent waiting resources")]
    public async Task should_throw_when_waiter_cap_is_exceeded(bool sameResource, string expectedMessage)
    {
        var options = sameResource
            ? new DistributedLockOptions { MaxWaitersPerResource = 1 }
            : new DistributedLockOptions { MaxConcurrentWaitingResources = 1 };
        var blockingSignal = new BlockingReleaseSignal();
        _storage.AlwaysContended = true;
        var provider = _CreateProvider(options: options, releaseSignal: blockingSignal);
        var acquireOptions = new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromMinutes(10) };
        var firstResource = _NewResource();

        var first = provider.TryAcquireAsync(firstResource, acquireOptions, AbortToken);
        await DistributedLockTestSupport.WaitUntilAsync(() => blockingSignal.ActiveWaiters >= 1, AbortToken);

        var secondResource = sameResource ? firstResource : _NewResource();
        var act = async () => await provider.TryAcquireAsync(secondResource, acquireOptions, AbortToken);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(expectedMessage);

        _storage.AlwaysContended = false;
        blockingSignal.ReleaseAll();
        await using var handle = await first.Bounded();
    }

    [Theory]
    [InlineData("exclusive")]
    [InlineData("read")]
    [InlineData("write")]
    public async Task should_throw_lock_acquisition_timeout_when_acquire_times_out(string mode)
    {
        _storage.AlwaysContended = true;
        var provider = _CreateProvider();
        var rwProvider = new ConnectionScopedReadWriteLock(provider);
        var resource = _NewResource();
        var options = new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero };

        var act = async () =>
            _ = mode switch
            {
                "exclusive" => await provider.AcquireAsync(resource, options, AbortToken),
                "read" => await rwProvider.AcquireReadLockAsync(resource, options, AbortToken),
                "write" => await rwProvider.AcquireWriteLockAsync(resource, options, AbortToken),
                _ => throw new ArgumentOutOfRangeException(nameof(mode)),
            };

        await act.Should().ThrowAsync<LockAcquisitionTimeoutException>();
    }

    [Fact]
    public async Task should_track_acquire_timeout_monotonically_across_wall_clock_jumps_and_near_max_value()
    {
        // given — forward NTP jump must not end a contended wait before monotonic elapsed time reaches AcquireTimeout
        var innerClock = new FakeTimeProvider();
        var steppingClock = new WallClockSteppingTimeProvider(innerClock);
        var storage = new FakeConnectionScopedLockStorage();
        storage.AcquireResults.Enqueue(false);
        storage.AcquireResults.Enqueue(false);
        storage.AcquireResults.Enqueue(true);

        var signal = new FakeReleaseSignal { OnWait = () => steppingClock.WallClockOffset = TimeSpan.FromHours(1) };

        var provider = _CreateProvider(storage: storage, releaseSignal: signal, timeProvider: steppingClock);

        // when
        await using var handle = await provider.TryAcquireAsync(
            _NewResource(),
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(10) },
            AbortToken
        );

        // then
        handle.Should().NotBeNull();
        storage.AcquireCount.Should().Be(3);

        // and — a clock near DateTimeOffset.MaxValue must not overflow DateTimeOffset.Add
        var maxClock = new FakeTimeProvider(DateTimeOffset.MaxValue - TimeSpan.FromSeconds(5));
        var maxProvider = _CreateProvider(timeProvider: maxClock);
        await using var maxHandle = await maxProvider.AcquireAsync(
            _NewResource(),
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(10) },
            AbortToken
        );
        maxHandle.Should().NotBeNull();
    }

    [Fact]
    public async Task should_validate_arguments_across_inspection_release_and_acquire_ttl()
    {
        // given
        var provider = _CreateProvider();
        var rwProvider = new ConnectionScopedReadWriteLock(provider);

        // when / then — blank and non-portable resource names are rejected everywhere
        await FluentActions
            .Awaiting(() => provider.GetLeaseIdAsync(" ", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");
        await FluentActions
            .Awaiting(() => provider.ReleaseAsync(" ", "lease", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");
        await FluentActions
            .Awaiting(() => provider.ReleaseAsync("resource", " ", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("leaseId");
        await FluentActions
            .Awaiting(() => provider.IsLockedAsync(" ", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");
        await FluentActions
            .Awaiting(() => provider.GetExpirationAsync(null!, AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>()
            .WithParameterName("resource");
        await FluentActions
            .Awaiting(() => provider.GetLockInfoAsync(" ", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");
        await FluentActions
            .Awaiting(() => rwProvider.IsReadLockedAsync(" ", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");
        await FluentActions
            .Awaiting(() => rwProvider.IsWriteLockedAsync(" ", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");
        await FluentActions
            .Awaiting(() => rwProvider.GetReaderCountAsync(" ", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");
        await FluentActions
            .Awaiting(() => provider.TryAcquireAsync("orders:1 ", cancellationToken: AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");

        // and — invalid finite TimeUntilExpires values are rejected
        await FluentActions
            .Awaiting(() =>
                provider.TryAcquireAsync(
                    _NewResource(),
                    new DistributedLockAcquireOptions { TimeUntilExpires = TimeSpan.Zero },
                    AbortToken
                )
            )
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions
            .Awaiting(() =>
                provider.TryAcquireAsync(
                    _NewResource(),
                    new DistributedLockAcquireOptions { TimeUntilExpires = TimeSpan.FromSeconds(-5) },
                    AbortToken
                )
            )
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task should_never_round_sub_millisecond_poll_waits_down_to_zero()
    {
        // given — a 1-tick remaining budget multiplied by jitter < 1.0 truncates to 0 ticks without a 1-tick floor
        const int contendedAttempts = 30;
        for (var i = 0; i < contendedAttempts; i++)
        {
            _storage.AcquireResults.Enqueue(false);
        }

        _storage.AcquireResults.Enqueue(true);
        var provider = _CreateProvider(pollingFallback: TimeSpan.FromMilliseconds(100));

        // when
        await using var handle = await provider.TryAcquireAsync(
            _NewResource(),
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromTicks(1) },
            AbortToken
        );

        // then
        handle.Should().NotBeNull();
        _releaseSignal.WaitDurations.Should().HaveCount(contendedAttempts);
        _releaseSignal.WaitDurations.Should().AllSatisfy(wait => wait.Should().Be(TimeSpan.FromTicks(1)));
    }

    [Fact]
    public async Task should_swallow_release_exceptions_on_dispose_while_rethrowing_on_explicit_release()
    {
        // given
        _storage.ReleaseException = new InvalidOperationException("unlock failed");
        var provider = _CreateProvider();
        var explicitHandle = await provider.AcquireAsync(_NewResource(), cancellationToken: AbortToken);
        var disposeHandle = await provider.AcquireAsync(_NewResource(), cancellationToken: AbortToken);

        // when / then — explicit ReleaseAsync still throws
        await FluentActions
            .Awaiting(() => explicitHandle.ReleaseAsync())
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("unlock failed");

        // and — DisposeAsync swallows the already-logged failure so await using never masks caller exceptions
        await FluentActions.Awaiting(() => disposeHandle.DisposeAsync().AsTask()).Should().NotThrowAsync();
    }

    private string _NewResource() => Faker.Random.AlphaNumeric(12);

    private ConnectionScopedDistributedLock _CreateProvider(
        TimeSpan? pollingFallback = null,
        DistributedLockOptions? options = null,
        IConnectionScopedLockStorage? storage = null,
        IReleaseSignal? releaseSignal = null,
        TimeProvider? timeProvider = null
    )
    {
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());

        return new ConnectionScopedDistributedLock(
            storage ?? _storage,
            releaseSignal ?? _releaseSignal,
            options ?? new DistributedLockOptions(),
            _guidGenerator,
            timeProvider ?? _timeProvider,
            LoggerFactory.CreateLogger<ConnectionScopedDistributedLock>(),
            pollingFallback
        );
    }

    private sealed class FakeConnectionScopedLockStorage : IConnectionScopedLockStorage
    {
        private readonly ConcurrentDictionary<string, string> _localLeaseIds = new(StringComparer.Ordinal);
        private volatile bool _alwaysContended;
        private int _acquireCount;

        public Queue<bool> AcquireResults { get; } = new();
        public HashSet<string> RemoteLockedResources { get; } = [with(StringComparer.Ordinal)];
        public CancellationToken ConnectionLostToken { get; set; } = CancellationToken.None;
        public LockFencingToken? GrantFencingToken { get; set; }
        public Exception? ReleaseException { get; set; }
        public int AcquireCount => Volatile.Read(ref _acquireCount);

        public bool AlwaysContended
        {
            get => _alwaysContended;
            set => _alwaysContended = value;
        }

        public ValueTask<ConnectionScopedLockHandle?> TryAcquireAsync(
            string resource,
            string leaseId,
            bool isShared,
            bool observeLoss,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _acquireCount);

            if (_alwaysContended || (AcquireResults.Count > 0 && !AcquireResults.Dequeue()))
            {
                return ValueTask.FromResult<ConnectionScopedLockHandle?>(null);
            }

            _localLeaseIds[resource] = leaseId;

            var handle = new ConnectionScopedLockHandle(
                resource,
                leaseId,
                ReleaseAsync,
                observeLoss ? ConnectionLostToken : CancellationToken.None
            )
            {
                FencingToken = GrantFencingToken,
            };

            return ValueTask.FromResult<ConnectionScopedLockHandle?>(handle);
        }

        public ValueTask ReleaseAsync(ConnectionScopedLockHandle handle, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReleaseException is not null)
            {
                return ValueTask.FromException(ReleaseException);
            }

            _localLeaseIds.TryRemove(handle.Resource, out _);
            return ValueTask.CompletedTask;
        }

        public ValueTask ReleaseAsync(string resource, string leaseId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _localLeaseIds.TryRemove(resource, out _);
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> IsLockedAsync(
            string resource,
            bool? isShared = null,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(
                _localLeaseIds.ContainsKey(resource) || RemoteLockedResources.Contains(resource)
            );
        }

        public ValueTask<long> GetLocksCountAsync(
            string resource,
            bool? isShared = null,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(
                _localLeaseIds.ContainsKey(resource) || RemoteLockedResources.Contains(resource) ? 1L : 0L
            );
        }

        public ValueTask<string?> GetLocalLeaseIdAsync(string resource, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(_localLeaseIds.TryGetValue(resource, out var leaseId) ? leaseId : null);
        }

        public ValueTask<bool> IsHeldAsync(
            string resource,
            string leaseId,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isHeld =
                _localLeaseIds.TryGetValue(resource, out var heldLeaseId)
                && string.Equals(heldLeaseId, leaseId, StringComparison.Ordinal)
                && !ConnectionLostToken.IsCancellationRequested;
            return ValueTask.FromResult(isHeld);
        }

        public ValueTask<IReadOnlyList<DistributedLockInfo>> ListActiveLocksAsync(
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<DistributedLockInfo> result =
            [
                .. _localLeaseIds.Select(x => new DistributedLockInfo
                {
                    Resource = x.Key,
                    LeaseId = x.Value,
                    TimeToLive = null,
                    FencingToken = null,
                }),
            ];
            return ValueTask.FromResult(result);
        }

        public ValueTask<long> GetActiveLocksCountAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult((long)_localLeaseIds.Count);
        }
    }

    private sealed class FakeReleaseSignal : IReleaseSignal
    {
        public List<TimeSpan> WaitDurations { get; } = [];
        public int PublishCount { get; private set; }
        public Action? OnWait { get; set; }

        public ValueTask WaitAsync(
            string resource,
            TimeSpan pollingFallback,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            WaitDurations.Add(pollingFallback);
            OnWait?.Invoke();
            return ValueTask.CompletedTask;
        }

        public ValueTask PublishAsync(string resource, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PublishCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingReleaseSignal : IReleaseSignal
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _activeWaiters;

        public int ActiveWaiters => Volatile.Read(ref _activeWaiters);

        public void ReleaseAll() => _gate.TrySetResult();

        public async ValueTask WaitAsync(
            string resource,
            TimeSpan pollingFallback,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref _activeWaiters);

            try
            {
                await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _activeWaiters);
            }
        }

        public ValueTask PublishAsync(string resource, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }
}
