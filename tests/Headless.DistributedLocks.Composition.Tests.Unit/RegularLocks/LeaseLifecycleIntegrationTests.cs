// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.DistributedLocks;
using Headless.DistributedLocks.InMemory;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests.RegularLocks;

public sealed class LeaseLifecycleIntegrationTests : TestBase
{
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly InMemoryDistributedLockStorage _storage;

    public LeaseLifecycleIntegrationTests()
    {
        _storage = new InMemoryDistributedLockStorage(_timeProvider);
    }

    private readonly IGuidGenerator _guidGenerator = Substitute.For<IGuidGenerator>();

    [Fact]
    public async Task should_preserve_existing_expiration_when_replace_ttl_is_null()
    {
        await _storage.InsertAsync("resource", "lease-1", TimeSpan.FromMinutes(10), AbortToken);
        _timeProvider.Advance(TimeSpan.FromMinutes(2));

        var replaced = await _storage.ReplaceIfEqualAsync("resource", "lease-1", "lease-2", newTtl: null, AbortToken);

        replaced.Should().BeTrue();
        (await _storage.GetExpirationAsync("resource", AbortToken))
            .Should()
            .BeCloseTo(TimeSpan.FromMinutes(8), TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task should_not_create_monitor_by_default()
    {
        var provider = _CreateProvider();
        var resource = Faker.Random.AlphaNumeric(10);

        await using var handle = await provider.TryAcquireAsync(resource, cancellationToken: AbortToken);

        handle.Should().NotBeNull();
        handle!.CanObserveLoss.Should().BeFalse();
        handle.LostToken.Should().Be(CancellationToken.None);
        provider.GetActiveMonitorCount(resource).Should().Be(0);
        provider.GetActiveMonitorResourceCount().Should().Be(0);
    }

    [Theory]
    [InlineData(LockMonitoringMode.Monitor)]
    [InlineData(LockMonitoringMode.AutoExtend)]
    public async Task should_register_monitor_observe_loss_and_deregister_on_dispose(LockMonitoringMode mode)
    {
        var provider = _CreateProvider();
        var resource = Faker.Random.AlphaNumeric(10);

        var handle = await _AcquireAsync(provider, TimeSpan.FromSeconds(10), mode, resource);

        handle.CanObserveLoss.Should().BeTrue();
        handle.LostToken.Should().NotBe(CancellationToken.None);
        provider.GetActiveMonitorCount(resource).Should().Be(1);
        provider.GetActiveMonitorResourceCount().Should().Be(1);

        await handle.DisposeAsync();
        provider.GetActiveMonitorCount(resource).Should().Be(0);
        provider.GetActiveMonitorResourceCount().Should().Be(0);
    }

    [Fact]
    public async Task should_cancel_handle_lost_token_when_monitored_lock_id_changes()
    {
        var options = new DistributedLockOptions();
        var provider = _CreateProvider(options);
        var resource = Faker.Random.AlphaNumeric(10);
        await using var handle = await _AcquireAsync(
            provider,
            TimeSpan.FromSeconds(10),
            LockMonitoringMode.Monitor,
            resource
        );
        await _TakeOverInStorageAsync(options, resource, handle.LeaseId);

        // The released notification names a lock id the handle does not own, which must cancel its LostToken.
        ((IDistributedLockReleaseListener)provider).OnReleased(resource, "foreign-lock");

        await _WaitForLossAsync(handle);
    }

    [Fact]
    public async Task should_cancel_handle_lost_token_after_ttl_without_auto_extend()
    {
        // Monitor-only mode: after lease TTL elapses without renewal the storage row is gone,
        // so the next probe sees absence (or differing id) and declares Lost.
        var provider = _CreateProvider();
        var resource = Faker.Random.AlphaNumeric(10);
        await using var handle = await _AcquireAsync(
            provider,
            TimeSpan.FromSeconds(1),
            LockMonitoringMode.Monitor,
            resource
        );

        (await provider.IsLockedAsync(resource, AbortToken)).Should().BeTrue();
        _timeProvider.Advance(TimeSpan.FromSeconds(2));
        (await provider.IsLockedAsync(resource, AbortToken)).Should().BeFalse();
        (await provider.GetLeaseIdAsync(resource, AbortToken)).Should().BeNull();
        (await provider.GetExpirationAsync(resource, AbortToken)).Should().BeNull();

        // Re-advance each iteration until the monitor observes the lost lease (FakeTimeProvider only fires timers
        // already registered at advance time).
        for (var i = 0; i < 20 && !handle.LostToken.IsCancellationRequested; i++)
        {
            _timeProvider.Advance(TimeSpan.FromSeconds(2));
            await DistributedLockTestSupport.DrainUntilAsync(
                () => handle.LostToken.IsCancellationRequested,
                AbortToken
            );
        }

        handle.LostToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_remove_empty_monitor_bucket_after_abandoned_handle_is_collected()
    {
        var provider = _CreateProvider();
        var resource = Faker.Random.AlphaNumeric(10);
        await _AcquireMonitoredHandleAssertRegisteredAndDropReference(provider, resource);

        for (var i = 0; i < 20 && provider.GetActiveMonitorResourceCount() != 0; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            _timeProvider.Advance(TimeSpan.FromSeconds(2));
            await Task.Yield();
        }

        provider.GetActiveMonitorCount(resource).Should().Be(0);
        provider.GetActiveMonitorResourceCount().Should().Be(0);
    }

    [Fact]
    public async Task should_keep_lock_past_ttl_and_increment_renewal_count_when_auto_extend_is_enabled()
    {
        // Auto-extend mode renews via RenewAsync each cadence tick; storage row stays alive and renewals increment.
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var cadence = TimeSpan.FromSeconds(1);
        var provider = _CreateProvider(timeProvider: timeProvider);
        await using var handle = await _AcquireAsync(provider, TimeSpan.FromSeconds(3), LockMonitoringMode.AutoExtend);

        for (var i = 0; i < 5; i++)
        {
            await timeProvider.AdvanceCadenceAsync(cadence, AbortToken);
        }

        await timeProvider.WaitForTimerAsync(cadence, AbortToken);

        handle.LostToken.IsCancellationRequested.Should().BeFalse();
        handle.RenewalCount.Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task should_report_null_provider_lock_as_unmonitored()
    {
        var provider = new NullDistributedLock(_timeProvider);

        await using var handle = await provider.TryAcquireAsync(
            Faker.Random.AlphaNumeric(10),
            cancellationToken: AbortToken
        );

        handle!.CanObserveLoss.Should().BeFalse();
        handle.LostToken.Should().Be(CancellationToken.None);
    }

    [Fact]
    public async Task should_not_deadlock_when_handle_lost_callback_disposes_handle()
    {
        var options = new DistributedLockOptions();
        var provider = _CreateProvider(options);
        var resource = Faker.Random.AlphaNumeric(10);
        await using var handle = await _AcquireAsync(
            provider,
            TimeSpan.FromSeconds(10),
            LockMonitoringMode.Monitor,
            resource
        );
        var disposalDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = handle.LostToken.Register(() =>
        {
            _ = Task.Run(
                async () =>
                {
                    await handle.DisposeAsync();
                    disposalDone.TrySetResult(true);
                },
                AbortToken
            );
        });
        await _TakeOverInStorageAsync(options, resource, handle.LeaseId);

        ((IDistributedLockReleaseListener)provider).OnReleased(resource, "foreign-lock");

        await disposalDone.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
    }

    [Fact]
    public async Task should_not_signal_handle_lost_on_self_release()
    {
        var provider = _CreateProvider();
        var resource = Faker.Random.AlphaNumeric(10);
        await using var handle = await _AcquireAsync(
            provider,
            TimeSpan.FromSeconds(10),
            LockMonitoringMode.Monitor,
            resource
        );

        // Direct release of the same leaseId deregisters and disposes the monitor before returning;
        // a subsequent OnReleased nudge for the same leaseId must not declare Lost.
        await provider.ReleaseAsync(resource, handle.LeaseId, AbortToken);
        ((IDistributedLockReleaseListener)provider).OnReleased(resource, handle.LeaseId);
        _timeProvider.Advance(TimeSpan.FromSeconds(6));

        handle.LostToken.IsCancellationRequested.Should().BeFalse();
        provider.GetActiveMonitorCount(resource).Should().Be(0);

        await handle.DisposeAsync();
    }

    [Fact]
    public async Task should_throw_argument_exception_when_monitor_lease_with_infinite_ttl()
    {
        var provider = _CreateProvider();

        var act = () =>
            provider.TryAcquireAsync(
                Faker.Random.AlphaNumeric(10),
                new DistributedLockAcquireOptions
                {
                    TimeUntilExpires = Timeout.InfiniteTimeSpan,
                    Monitoring = LockMonitoringMode.Monitor,
                },
                AbortToken
            );

        var exception = await act.Should().ThrowAsync<ArgumentException>();
        exception.Which.ParamName.Should().Be("timeUntilExpires");
    }

    [Fact]
    public async Task should_signal_lease_loss_via_polling_when_no_release_transport_is_configured()
    {
        // Without a release transport, polling cadence alone must eventually surface LostToken on takeover.
        var options = new DistributedLockOptions();
        var provider = _CreateProvider(options, releaseSignal: _SilentReleaseSignal());
        var resource = Faker.Random.AlphaNumeric(10);
        await using var handle = await _AcquireAsync(
            provider,
            TimeSpan.FromSeconds(10),
            LockMonitoringMode.Monitor,
            resource
        );
        await _TakeOverInStorageAsync(options, resource, handle.LeaseId);

        for (var i = 0; i < 10 && !handle.LostToken.IsCancellationRequested; i++)
        {
            _timeProvider.Advance(TimeSpan.FromSeconds(6));
            await DistributedLockTestSupport.DrainUntilAsync(
                () => handle.LostToken.IsCancellationRequested,
                AbortToken
            );
        }

        handle.LostToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_cancel_lost_token_before_store_expiry_when_monitor_probes_keep_returning_held()
    {
        // Storage confirms ownership on every probe, but nothing renews the 10s lease, so the store drops
        // the key at 10s. The handle must report loss one margin earlier: 10s - min(10% of 10s, 5s) = 9s.
        var storage = new ScriptedLeaseStorage();
        var provider = _CreateProvider(storage: storage);
        await using var handle = await _AcquireAsync(provider, TimeSpan.FromSeconds(10), LockMonitoringMode.Monitor);

        await _AssertNotLostAfterAsync(_timeProvider, handle, TimeSpan.FromSeconds(9) - TimeSpan.FromMilliseconds(1));

        _timeProvider.Advance(TimeSpan.FromMilliseconds(1));

        await _WaitForLossAsync(handle);
        storage.Owned.Should().BeTrue("storage still holds the key, so only the deadline can have fired");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task should_anchor_lost_deadline_on_renew_send_time_when_unknown_streak_follows_renew(
        int renewReplyDelaySeconds
    )
    {
        // Auto-extend, 10s lease, 5s cadence. The first renew is sent at 5s and its reply arrives after
        // renewReplyDelaySeconds; every later renew fails while storage still reports ownership (Unknown).
        // Because the deadline anchors on send time (5s + 10s - 1s = 14s), a reply-anchored deadline for a slow
        // reply (3s) would wait until 17s, past store expiry.
        var firstRenew = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRenewSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var storage = new ScriptedLeaseStorage
        {
            OnRenew = call =>
            {
                if (call != 1)
                {
                    return ValueTask.FromResult(false);
                }

                firstRenewSent.TrySetResult();
                return new ValueTask<bool>(firstRenew.Task);
            },
        };
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var cadence = TimeSpan.FromSeconds(5);
        var provider = _CreateProvider(
            options: new DistributedLockOptions { AutoExtensionCadenceFraction = 0.5 },
            storage: storage,
            timeProvider: timeProvider
        );
        await using var handle = await _AcquireAsync(provider, TimeSpan.FromSeconds(10), LockMonitoringMode.AutoExtend);

        try
        {
            await timeProvider.AdvanceCadenceAsync(cadence, AbortToken);
            await firstRenewSent.Task.Bounded();
            storage.RenewCalls.Should().Be(1, "pre-condition: the first renew is in flight");

            if (renewReplyDelaySeconds > 0)
            {
                timeProvider.Advance(TimeSpan.FromSeconds(renewReplyDelaySeconds));
            }

            firstRenew.SetResult(true);
            await DistributedLockTestSupport.WaitUntilAsync(() => handle.RenewalCount == 1, AbortToken);
            handle.RenewalCount.Should().Be(1, "pre-condition: the renew sent at 5s succeeded");

            var remainingBeforeDeadline =
                TimeSpan.FromSeconds(9 - renewReplyDelaySeconds) - TimeSpan.FromMilliseconds(1);
            await _AssertNotLostAfterAsync(timeProvider, handle, remainingBeforeDeadline);

            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
            await _WaitForLossAsync(handle);
        }
        finally
        {
            // A failed assertion must not leave the renew blocked: disposing the handle waits on the loop.
            firstRenew.TrySetResult(false);
        }
    }

    [Fact]
    public async Task should_move_lost_deadline_when_monitor_mode_handle_is_renewed_manually()
    {
        // Monitor mode, 10s lease, probes always Held. At 5s the caller renews for 20s, so the store now
        // expires the key at 25s and the deadline moves to 5s + 20s - min(10% of 20s, 5s) = 23s.
        var storage = new ScriptedLeaseStorage { OnRenew = _ => ValueTask.FromResult(true) };
        var provider = _CreateProvider(storage: storage);
        await using var handle = await _AcquireAsync(provider, TimeSpan.FromSeconds(10), LockMonitoringMode.Monitor);

        _timeProvider.Advance(TimeSpan.FromSeconds(5));
        (await handle.RenewAsync(TimeSpan.FromSeconds(20), AbortToken)).Should().BeTrue();

        await _AssertNotLostAfterAsync(
            _timeProvider,
            handle,
            TimeSpan.FromSeconds(4),
            "the manual renew moved the deadline past 9s"
        );
        await _AssertNotLostAfterAsync(_timeProvider, handle, TimeSpan.FromSeconds(14) - TimeSpan.FromMilliseconds(1));

        _timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        await _WaitForLossAsync(handle);
    }

    [Fact]
    public async Task should_keep_lost_deadline_when_monitor_mode_mutex_is_renewed_with_infinite_ttl()
    {
        // Monitor mode, 10s lease, probes always Held. A mutex renew with an infinite TTL reaches the store as
        // "keep the current expiry", so the key still expires at 10s and the deadline must stay at 10s - 1s = 9s.
        var storage = new ScriptedLeaseStorage { OnRenew = _ => ValueTask.FromResult(true) };
        var provider = _CreateProvider(storage: storage);
        await using var handle = await _AcquireAsync(provider, TimeSpan.FromSeconds(10), LockMonitoringMode.Monitor);

        _timeProvider.Advance(TimeSpan.FromSeconds(5));
        (await handle.RenewAsync(Timeout.InfiniteTimeSpan, AbortToken)).Should().BeTrue();

        _timeProvider.Advance(TimeSpan.FromSeconds(4));

        await _WaitForLossAsync(handle);
        handle.RenewalCount.Should().Be(1);
    }

    [Fact]
    public async Task should_not_cancel_lost_token_after_deadline_when_handle_was_disposed_before_it()
    {
        var storage = new ScriptedLeaseStorage();
        var provider = _CreateProvider(storage: storage);
        var handle = await _AcquireAsync(provider, TimeSpan.FromSeconds(10), LockMonitoringMode.Monitor);
        var lostFired = false;
        await using var registration = handle.LostToken.Register(() => lostFired = true);

        _timeProvider.Advance(TimeSpan.FromSeconds(5));
        await handle.DisposeAsync();
        _timeProvider.Advance(TimeSpan.FromSeconds(20));
        await DistributedLockTestSupport.DrainUntilAsync(() => lostFired, AbortToken);

        lostFired.Should().BeFalse();
    }

    private async Task<IDistributedLease> _AcquireAsync(
        DistributedLock provider,
        TimeSpan lease,
        LockMonitoringMode monitoring,
        string? resource = null
    )
    {
        var handle = await provider.TryAcquireAsync(
            resource ?? Faker.Random.AlphaNumeric(10),
            new DistributedLockAcquireOptions { TimeUntilExpires = lease, Monitoring = monitoring },
            AbortToken
        );
        handle.Should().NotBeNull("pre-condition: the lock is free");

        return handle!;
    }

    private async Task _TakeOverInStorageAsync(DistributedLockOptions options, string resource, string currentLeaseId)
    {
        await _storage.ReplaceIfEqualAsync(
            options.KeyPrefix + resource,
            currentLeaseId,
            "foreign-lock",
            TimeSpan.FromSeconds(10),
            AbortToken
        );
    }

    private static async Task _AssertNotLostAfterAsync(
        FakeTimeProvider timeProvider,
        IDistributedLease handle,
        TimeSpan advance,
        string? because = null
    )
    {
        timeProvider.Advance(advance);
        await DistributedLockTestSupport.DrainUntilAsync(() => handle.LostToken.IsCancellationRequested, AbortToken);
        handle.LostToken.IsCancellationRequested.Should().BeFalse(because ?? string.Empty);
    }

    private static async Task _WaitForLossAsync(IDistributedLease handle)
    {
        var lostSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = handle.LostToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            lostSignal
        );
        await lostSignal.Task.Bounded();
        handle.LostToken.IsCancellationRequested.Should().BeTrue();
    }

    private DistributedLock _CreateProvider(
        DistributedLockOptions? options = null,
        IDistributedLockStorage? storage = null,
        IDistributedLockReleaseSignal? releaseSignal = null,
        FakeTimeProvider? timeProvider = null
    )
    {
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());
        var effectiveTimeProvider = timeProvider ?? _timeProvider;
        var effectiveStorage = storage
            ?? (timeProvider is null ? _storage : new InMemoryDistributedLockStorage(effectiveTimeProvider));

        return new DistributedLock(
            effectiveStorage,
            releaseSignal ?? _SilentReleaseSignal(),
            options ?? new DistributedLockOptions(),
            _guidGenerator,
            effectiveTimeProvider,
            LoggerFactory.CreateLogger<DistributedLock>()
        );
    }

    private static async Task _AcquireMonitoredHandleAssertRegisteredAndDropReference(
        DistributedLock provider,
        string resource
    )
    {
        var handle = await provider.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                Monitoring = LockMonitoringMode.Monitor,
            },
            AbortToken
        );
        handle.Should().NotBeNull();

        provider.GetActiveMonitorCount(resource).Should().Be(1);
        provider.GetActiveMonitorResourceCount().Should().Be(1);
        GC.KeepAlive(handle);
    }

    private static IDistributedLockReleaseSignal _SilentReleaseSignal() =>
        Substitute.For<IDistributedLockReleaseSignal>();

    /// <summary>
    /// Storage that grants the first insert, reports the inserted lease as the owner until it is removed, and
    /// answers renews from <see cref="OnRenew"/>, so a test controls whether and when each renew succeeds.
    /// </summary>
    private sealed class ScriptedLeaseStorage : IDistributedLockStorage
    {
        private readonly Lock _gate = new();
        private string? _leaseId;
        private int _renewCalls;

        public Func<int, ValueTask<bool>> OnRenew { get; set; } = _ => ValueTask.FromResult(true);

        public int RenewCalls => Volatile.Read(ref _renewCalls);

        public bool Owned => _CurrentLeaseId() is not null;

        public ValueTask<DistributedLockAcquireResult> InsertAsync(
            string key,
            string leaseId,
            TimeSpan? ttl = null,
            CancellationToken cancellationToken = default
        )
        {
            bool granted;

            lock (_gate)
            {
                granted = _leaseId is null;
                _leaseId ??= leaseId;
            }

            return ValueTask.FromResult(
                granted ? new DistributedLockAcquireResult(true, null) : DistributedLockAcquireResult.Failed
            );
        }

        public ValueTask<bool> ReplaceIfEqualAsync(
            string key,
            string expectedId,
            string newId,
            TimeSpan? newTtl = null,
            CancellationToken cancellationToken = default
        ) => OnRenew(Interlocked.Increment(ref _renewCalls));

        public ValueTask<bool> RemoveIfEqualAsync(
            string key,
            string expectedId,
            CancellationToken cancellationToken = default
        )
        {
            lock (_gate)
            {
                if (!string.Equals(_leaseId, expectedId, StringComparison.Ordinal))
                {
                    return ValueTask.FromResult(false);
                }

                _leaseId = null;
                return ValueTask.FromResult(true);
            }
        }

        public ValueTask<TimeSpan?> GetExpirationAsync(string key, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<TimeSpan?>(null);

        public ValueTask<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Owned);

        public ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_CurrentLeaseId());

        public ValueTask<IReadOnlyDictionary<string, string>> GetAllByPrefixAsync(
            string prefix,
            CancellationToken cancellationToken = default
        ) => ValueTask.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

        public ValueTask<
            IReadOnlyDictionary<string, (string LeaseId, TimeSpan? Ttl)>
        > GetAllWithExpirationByPrefixAsync(string prefix, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyDictionary<string, (string LeaseId, TimeSpan? Ttl)>>(
                new Dictionary<string, (string LeaseId, TimeSpan? Ttl)>()
            );

        public ValueTask<long> GetCountAsync(string prefix = "", CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Owned ? 1L : 0L);

        private string? _CurrentLeaseId()
        {
            lock (_gate)
            {
                return _leaseId;
            }
        }
    }
}
