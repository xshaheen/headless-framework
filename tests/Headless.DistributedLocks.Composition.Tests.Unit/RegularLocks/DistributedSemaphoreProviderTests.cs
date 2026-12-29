// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless;
using Headless.DistributedLocks;
using Headless.DistributedLocks.InMemory;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests.RegularLocks;

public sealed class DistributedSemaphoreProviderTests : TestBase
{
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly InMemoryDistributedSemaphoreStorage _storage;
    private readonly IGuidGenerator _guidGenerator = Substitute.For<IGuidGenerator>();

    public DistributedSemaphoreProviderTests()
    {
        _storage = new InMemoryDistributedSemaphoreStorage(_timeProvider);
    }

    [Fact]
    public void should_throw_when_max_count_is_less_than_one()
    {
        // given
        var provider = _CreateProvider();

        // when
        var act = () => provider.CreateSemaphore(Faker.Random.AlphaNumeric(10), 0);

        // then
        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("maxCount");
    }

    [Fact]
    public async Task should_allow_up_to_max_count_concurrent_holders()
    {
        // given
        var provider = _CreateProvider();
        var semaphore = provider.CreateSemaphore(Faker.Random.AlphaNumeric(10), maxCount: 2);
        var options = new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero };

        // when
        await using var first = await semaphore.TryAcquireAsync(options, AbortToken);
        await using var second = await semaphore.TryAcquireAsync(options, AbortToken);
        var third = await semaphore.TryAcquireAsync(options, AbortToken);

        // then
        first.Should().NotBeNull();
        second.Should().NotBeNull();
        third.Should().BeNull();
    }

    [Fact]
    public async Task should_issue_guid_formatted_lease_id()
    {
        // given
        var provider = _CreateProvider();
        var semaphore = provider.CreateSemaphore(Faker.Random.AlphaNumeric(10), maxCount: 1);
        var guid = new Guid("00112233-4455-6677-8899-aabbccddeeff");
        _guidGenerator.Create().Returns(guid);

        // when
        await using var result = await semaphore.AcquireAsync(cancellationToken: AbortToken);

        // then
        result.LeaseId.Should().Be("00112233445566778899aabbccddeeff");
    }

    [Fact]
    public async Task should_reacquire_after_release_and_advance_fencing_token()
    {
        // given
        var provider = _CreateProvider();
        var semaphore = provider.CreateSemaphore(Faker.Random.AlphaNumeric(10), maxCount: 1);
        var options = new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero };

        // when
        await using var first = await semaphore.AcquireAsync(options, AbortToken);
        await first.ReleaseAsync();
        await using var second = await semaphore.AcquireAsync(options, AbortToken);

        // then
        first.FencingToken.Should().Be(new LockFencingToken(1));
        second.FencingToken.Should().Be(new LockFencingToken(2));
    }

    [Fact]
    public async Task should_announce_release_through_the_release_signal()
    {
        // given
        var releaseSignal = Substitute.For<IDistributedLockReleaseSignal>();
        var provider = _CreateProvider(releaseSignal: releaseSignal);
        var resource = Faker.Random.AlphaNumeric(10);
        var semaphore = provider.CreateSemaphore(resource, maxCount: 1);
        await using var slot = await semaphore.AcquireAsync(cancellationToken: AbortToken);

        // when
        await slot.ReleaseAsync();

        // then
        releaseSignal.Received(1).Announce(resource, slot.LeaseId);
    }

    [Fact]
    public async Task should_release_and_log_when_the_release_signal_throws()
    {
        // given — a signal that breaks its no-throw contract, as a custom or broker-backed one might
        var logger = new LevelCapturingLogger<DistributedSemaphoreProvider>();
        var releaseSignal = Substitute.For<IDistributedLockReleaseSignal>();
        releaseSignal
            .When(x => x.Announce(Arg.Any<string>(), Arg.Any<string>()))
            .Do(_ => throw new InvalidOperationException("broker unavailable"));
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());
        var provider = new DistributedSemaphoreProvider(
            _storage,
            releaseSignal,
            new DistributedLockOptions(),
            _guidGenerator,
            _timeProvider,
            logger
        );
        var resource = Faker.Random.AlphaNumeric(10);
        var semaphore = provider.CreateSemaphore(resource, maxCount: 1);
        var slot = await semaphore.AcquireAsync(cancellationToken: AbortToken);

        // when
        var act = async () => await slot.ReleaseAsync();

        // then — the confirmed release stands and the failure is logged as a warning
        await act.Should().NotThrowAsync();
        (await provider.GetHolderCountAsync(resource, AbortToken)).Should().Be(0);
        releaseSignal.Received(1).Announce(resource, slot.LeaseId);
        logger
            .Entries.Should()
            .Contain((DistributedLockTestSupport.ReleaseSignalAnnounceFailedEventId, LogLevel.Warning));
    }

    [Fact]
    public async Task should_report_holder_count()
    {
        // given
        var provider = _CreateProvider();
        var resource = Faker.Random.AlphaNumeric(10);
        var semaphore = provider.CreateSemaphore(resource, maxCount: 2);

        // when
        await using var first = await semaphore.AcquireAsync(cancellationToken: AbortToken);
        await using var second = await semaphore.AcquireAsync(cancellationToken: AbortToken);
        var count = await provider.GetHolderCountAsync(resource, AbortToken);

        // then
        count.Should().Be(2);
        first.Should().NotBeNull();
        second.Should().NotBeNull();
    }

    [Fact]
    public async Task should_reacquire_after_expiry()
    {
        // given
        var provider = _CreateProvider();
        var semaphore = provider.CreateSemaphore(Faker.Random.AlphaNumeric(10), maxCount: 1);
        var options = new DistributedLockAcquireOptions
        {
            AcquireTimeout = TimeSpan.Zero,
            TimeUntilExpires = TimeSpan.FromSeconds(10),
        };
        await using var first = await semaphore.AcquireAsync(options, AbortToken);

        // when
        _timeProvider.Advance(TimeSpan.FromSeconds(11));
        await using var second = await semaphore.TryAcquireAsync(options, AbortToken);

        // then
        first.Should().NotBeNull();
        second.Should().NotBeNull();
    }

    [Fact]
    public async Task should_renew_slot_without_changing_fencing_token()
    {
        // given
        var provider = _CreateProvider();
        var semaphore = provider.CreateSemaphore(Faker.Random.AlphaNumeric(10), maxCount: 1);
        await using var slot = await semaphore.AcquireAsync(cancellationToken: AbortToken);

        // when
        var renewed = await slot.RenewAsync(TimeSpan.FromMinutes(5), AbortToken);

        // then
        renewed.Should().BeTrue();
        slot.FencingToken.Should().Be(new LockFencingToken(1));
    }

    [Fact]
    public async Task should_fire_handle_lost_token_one_margin_before_slot_expiry_when_renewed_manually()
    {
        // given - monitor mode, 10s slot. At 2s the caller renews with no TTL, which the provider maps to its 20-minute
        // default, so the store now expires the slot at 2s + 20m and the deadline is that minus min(10% of 20m, the
        // 5s storage deadline). The in-memory store keeps the slot the whole time, so only the deadline can fire.
        var provider = _CreateProvider();
        var semaphore = provider.CreateSemaphore(Faker.Random.AlphaNumeric(10), maxCount: 1);
        await using var slot = await semaphore.TryAcquireAsync(
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                Monitoring = LockMonitoringMode.Monitor,
            },
            AbortToken
        );
        slot.Should().NotBeNull();
        _timeProvider.Advance(TimeSpan.FromSeconds(2));
        (await slot!.RenewAsync(cancellationToken: AbortToken)).Should().BeTrue();
        var deadlineFromRenew = provider.DefaultTimeUntilExpires - TimeSpan.FromSeconds(5);

        // when - past the acquire deadline (9s) and up to just short of the renewed one
        _timeProvider.Advance(deadlineFromRenew - TimeSpan.FromMilliseconds(1));
        await DistributedLockTestSupport.DrainUntilAsync(() => slot.LostToken.IsCancellationRequested, AbortToken);

        // then
        slot.LostToken.IsCancellationRequested.Should().BeFalse();

        // when
        var lostSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = slot.LostToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            lostSignal
        );
        _timeProvider.Advance(TimeSpan.FromMilliseconds(1));

        // then
        await lostSignal.Task.Bounded();
        (await provider.ValidateAsync(slot.Resource, slot.LeaseId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_fire_handle_lost_token_when_lease_is_lost_in_poll_mode()
    {
        // given — acquire with Monitor mode; storage will expire the slot when time advances
        var options = new DistributedLockOptions();
        var provider = _CreateProvider(options);
        var semaphore = provider.CreateSemaphore(Faker.Random.AlphaNumeric(10), maxCount: 1);
        await using var slot = await semaphore.TryAcquireAsync(
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(2),
                Monitoring = LockMonitoringMode.Monitor,
            },
            AbortToken
        );
        slot.Should().NotBeNull();
        slot!.LostToken.Should().NotBe(CancellationToken.None);

        // when — advance the fake clock past TTL so storage evicts the holder entry
        _timeProvider.Advance(TimeSpan.FromSeconds(3));
        // drive multiple cadence intervals so the monitor probe fires
        for (var i = 0; i < 10 && !slot.LostToken.IsCancellationRequested; i++)
        {
            _timeProvider.Advance(TimeSpan.FromSeconds(2));
            await DistributedLockTestSupport.DrainUntilAsync(() => slot.LostToken.IsCancellationRequested, AbortToken);
        }

        // then
        slot.LostToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_retain_slot_beyond_ttl_when_auto_extend_mode()
    {
        // given — acquire with AutoExtend; each cadence tick renews the storage entry
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var cadence = TimeSpan.FromSeconds(1);
        var provider = _CreateProvider(timeProvider: timeProvider);
        var semaphore = provider.CreateSemaphore(Faker.Random.AlphaNumeric(10), maxCount: 1);
        await using var slot = await semaphore.TryAcquireAsync(
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(3),
                Monitoring = LockMonitoringMode.AutoExtend,
            },
            AbortToken
        );
        slot.Should().NotBeNull();

        // Wait for each scheduled tick so fake time cannot outrun the background renewal loop.
        for (var i = 0; i < 4; i++)
        {
            await timeProvider.AdvanceCadenceAsync(cadence, AbortToken);
        }

        await timeProvider.WaitForTimerAsync(cadence, AbortToken);

        // then
        slot!.RenewalCount.Should().Be(4);
        slot!.LostToken.IsCancellationRequested.Should().BeFalse();
        await using var contender = await semaphore.TryAcquireAsync(
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );
        contender.Should().BeNull();
    }

    [Fact]
    public async Task should_wake_waiting_acquirer_on_push_lock_released_signal()
    {
        // given — fill the semaphore (capacity 1) on a clock nothing advances, so neither the waiter's backoff nor its
        // acquire timeout can end its wait
        var clock = new TimerSignalingFakeTimeProvider();
        var resource = Faker.Random.AlphaNumeric(10);
        var provider = _CreateProvider(timeProvider: clock);
        var semaphore = provider.CreateSemaphore(resource, maxCount: 1);

        await using var holder = await semaphore.TryAcquireAsync(
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );
        holder.Should().NotBeNull();

        // the waiter arms its acquire timeout, fails its first attempt, registers for the wake-up, then arms its backoff
        var waiterParked = clock.WhenTimersCreated(clock.TimersCreated + 2);
        var waiterTask = semaphore.TryAcquireAsync(
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(4) },
            AbortToken
        );
        await waiterParked.Bounded();

        // when — release the slot and immediately send the push wake-up signal
        await holder.ReleaseAsync();
        ((IDistributedLockReleaseListener)provider).OnReleased(resource, holder.LeaseId);

        // then — only the signal can have woken the waiter
        await using var second = await waiterTask.Bounded();

        second.Should().NotBeNull();
    }

    [Fact]
    public async Task should_make_at_least_one_storage_attempt_when_acquire_timeout_is_sub_millisecond()
    {
        // given — sub-millisecond timeout; the first-attempt guard ensures one real storage call
        var provider = _CreateProvider();
        var resource = Faker.Random.AlphaNumeric(10);
        var semaphore = provider.CreateSemaphore(resource, maxCount: 1);
        var options = new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromTicks(1) };

        // when — even with a near-zero timeout, acquisition should succeed on an empty semaphore
        await using var slot = await semaphore.TryAcquireAsync(options, AbortToken);

        // then — at least one storage attempt was made (we obtained the slot)
        slot.Should().NotBeNull();
        (await provider.GetHolderCountAsync(resource, AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_throw_argument_exception_when_time_until_expires_is_infinite()
    {
        // given — a semaphore slot is a ZSET member scored by a finite expiry; an infinite lease has
        // no score to plant and would hold capacity forever, so it must be rejected up front.
        var provider = _CreateProvider();
        var semaphore = provider.CreateSemaphore(Faker.Random.AlphaNumeric(10), maxCount: 1);
        var options = new DistributedLockAcquireOptions { TimeUntilExpires = Timeout.InfiniteTimeSpan };

        // when
        var act = async () => await semaphore.AcquireAsync(options, AbortToken);

        // then
        (await act.Should().ThrowAsync<ArgumentException>()).WithParameterName("acquireOptions");
    }

    [Fact]
    public async Task should_log_safety_deadline_eventid_and_tag_metric_stalled_when_deadline_fires()
    {
        // given — storage that hangs so the non-blocking safety deadline (not contention) ends the attempt
        var storage = Substitute.For<IDistributedSemaphoreStorage>();
        storage
            .TryAcquireAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci => new ValueTask<DistributedLockAcquireResult>(
                _HangUntilCancelledAsync(ci.ArgAt<CancellationToken>(4))
            ));

        // DistributedSemaphoreProvider is internal, so NSubstitute cannot proxy
        // ILogger<DistributedSemaphoreProvider> (Castle DynamicProxy has no access to the internal
        // type arg). Use a real capturing logger instead.
        var captured = new List<int>();
        var logger = new DistributedLockTestSupport.CapturingLogger<DistributedSemaphoreProvider>(captured);

        using var meterListener = new MeterListener();
        var failedReasons = DistributedLockTestSupport.CaptureFailedReasons(meterListener, "headless.semaphore.failed");

        var semaphore = _CreateSemaphoreWithLogger(storage, logger);

        // when
        var acquireTask = semaphore.TryAcquireAsync(
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            CancellationToken.None
        );
        _timeProvider.Advance(TimeSpan.FromSeconds(DistributedLockTestSupport.NonBlockingAcquireDeadlineSeconds + 1));
        // Parked wait (not a busy spin): the safety CTS fired by Advance cancels the hung storage
        // call, so the acquire completes promptly. WaitAsync fails fast if it ever hangs.
        (await acquireTask.WaitAsync(TimeSpan.FromSeconds(30), AbortToken)).Should().BeNull();

        // then — log EventId proves the signal fires (isolated capturing logger); the metric
        // assertion is Contain-only because `headless.semaphore.failed` is process-wide.
        captured.Should().Contain(DistributedLockTestSupport.SafetyDeadlineFiredEventId);
        failedReasons.Should().Contain(DistributedLockMetrics.ReasonStalled);
    }

    [Fact]
    public async Task should_not_log_safety_deadline_eventid_and_tag_metric_contended_when_slot_is_held()
    {
        // given — storage that promptly returns "not acquired" (routine contention, no stall)
        var storage = Substitute.For<IDistributedSemaphoreStorage>();
        storage
            .TryAcquireAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ValueTask<DistributedLockAcquireResult>(DistributedLockAcquireResult.Failed));

        var captured = new List<int>();
        var logger = new DistributedLockTestSupport.CapturingLogger<DistributedSemaphoreProvider>(captured);
        using var meterListener = new MeterListener();
        var failedReasons = DistributedLockTestSupport.CaptureFailedReasons(meterListener, "headless.semaphore.failed");
        var semaphore = _CreateSemaphoreWithLogger(storage, logger);

        // when
        var result = await semaphore.TryAcquireAsync(
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            CancellationToken.None
        );

        // then — routine contention tags `contended`; the safety-deadline EventId stays silent
        result.Should().BeNull();
        captured.Should().NotContain(DistributedLockTestSupport.SafetyDeadlineFiredEventId);
        failedReasons.Should().Contain(DistributedLockMetrics.ReasonContended);
    }

    private IDistributedSemaphore _CreateSemaphoreWithLogger(
        IDistributedSemaphoreStorage storage,
        ILogger<DistributedSemaphoreProvider> logger
    )
    {
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());
        var provider = new DistributedSemaphoreProvider(
            storage,
            Substitute.For<IDistributedLockReleaseSignal>(),
            new DistributedLockOptions(),
            _guidGenerator,
            _timeProvider,
            logger
        );
        return provider.CreateSemaphore(Faker.Random.AlphaNumeric(10), maxCount: 1);
    }

    private static async Task<DistributedLockAcquireResult> _HangUntilCancelledAsync(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        return DistributedLockAcquireResult.Failed; // Unreachable — Task.Delay throws on cancellation.
    }

    [Fact]
    public async Task should_return_without_publishing_when_slot_release_exceeds_dispose_timeout()
    {
        // given — slot storage hangs forever on release. DisposeTimeout bounds the release so
        // shutdown is never blocked; on timeout the release returns without throwing, skips the
        // wake-up publish, and the slot's TTL is the fallback.
        var hangingStorage = Substitute.For<IDistributedSemaphoreStorage>();
        hangingStorage
            .ReleaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<bool>(new TaskCompletionSource<bool>().Task));
        var releaseSignal = Substitute.For<IDistributedLockReleaseSignal>();

        var provider = new DistributedSemaphoreProvider(
            hangingStorage,
            releaseSignal,
            new DistributedLockOptions { DisposeTimeout = TimeSpan.FromSeconds(5) },
            _guidGenerator,
            _timeProvider,
            LoggerFactory.CreateLogger<DistributedSemaphoreProvider>()
        );

        // when — run release and advance time past the dispose timeout
        var releaseTask = provider.ReleaseAsync("resource", "slot-lease");

        for (var i = 0; i < 10; i++)
        {
            await Task.Yield();
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
        }

        var act = async () => await releaseTask.Bounded();

        // then
        await act.Should().NotThrowAsync();
        releaseSignal.DidNotReceiveWithAnyArgs().Announce(default!, default!);
    }

    [Fact]
    public async Task should_observe_abandoned_slot_release_task_fault_after_dispose_timeout()
    {
        // given
        var releaseTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var storage = Substitute.For<IDistributedSemaphoreStorage>();
        storage
            .ReleaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<bool>(releaseTcs.Task));
        List<int> captured = [];
        var provider = new DistributedSemaphoreProvider(
            storage,
            Substitute.For<IDistributedLockReleaseSignal>(),
            new DistributedLockOptions { DisposeTimeout = TimeSpan.FromSeconds(5) },
            _guidGenerator,
            _timeProvider,
            new DistributedLockTestSupport.CapturingLogger<DistributedSemaphoreProvider>(captured)
        );

        // when
        var releaseTask = provider.ReleaseAsync("resource", "slot-lease");
        for (var i = 0; i < 10; i++)
        {
            await Task.Yield();
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
        }

        await releaseTask.Bounded();
        releaseTcs.SetException(new InvalidOperationException("late slot release fault"));

        // then
        await DistributedLockTestSupport.DrainUntilAsync(() => captured.Contains(15), AbortToken);
        captured.Should().Contain(15);
    }

    [Fact]
    public async Task should_not_record_contended_failure_metric_when_cancelled_during_backoff_wait()
    {
        // given
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var provider = _CreateProvider(timeProvider: timeProvider);
        var resource = "res-" + Faker.Random.AlphaNumeric(8);
        var semaphore = provider.CreateSemaphore(resource, maxCount: 1);
        await using var held = await semaphore.AcquireAsync(cancellationToken: AbortToken);

        // Filter measurements by this test's unique Activity resource tag so parallel tests cannot interfere.
        using var activityListener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = static s => string.Equals(s.Name, "Headless.DistributedLocks", StringComparison.Ordinal),
            Sample = static (ref _) => System.Diagnostics.ActivitySamplingResult.AllData,
        };
        System.Diagnostics.ActivitySource.AddActivityListener(activityListener);

        var failedReasons = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = static (instrument, listener) =>
        {
            if (
                string.Equals(instrument.Meter.Name, "Headless.DistributedLocks", StringComparison.Ordinal)
                && string.Equals(instrument.Name, "headless.semaphore.failed", StringComparison.Ordinal)
            )
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<int>(
            (_, _, tags, _) =>
            {
                if (
                    !string.Equals(
                        System.Diagnostics.Activity.Current?.GetTagItem("headless.lock.resource") as string,
                        resource,
                        StringComparison.Ordinal
                    )
                )
                {
                    return;
                }

                foreach (var tag in tags)
                {
                    if (
                        tag.Value is string reason
                        && string.Equals(tag.Key, "headless.semaphore.reason", StringComparison.Ordinal)
                    )
                    {
                        failedReasons.Enqueue(reason);
                    }
                }
            }
        );
        meterListener.Start();

        using var cts = new CancellationTokenSource();
        var acquireTimeout = TimeSpan.FromSeconds(30);

        // when
        var acquireTask = semaphore.TryAcquireAsync(
            new DistributedLockAcquireOptions { AcquireTimeout = acquireTimeout },
            cts.Token
        );
        await timeProvider.WaitForTimerAsync(dueTime => dueTime < acquireTimeout, AbortToken);
        await cts.CancelAsync();

        // then
        await FluentActions.Awaiting(() => acquireTask.Bounded()).Should().ThrowAsync<OperationCanceledException>();
        failedReasons.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task should_control_release_wake_up_based_on_notify_waiters_option(
        bool notifyWaitersOnRelease,
        int expectedAnnounceCount
    )
    {
        // given
        var releaseSignal = Substitute.For<IDistributedLockReleaseSignal>();
        var provider = _CreateProvider(releaseSignal: releaseSignal);
        var semaphore = provider.CreateSemaphore("res-" + Faker.Random.AlphaNumeric(8), maxCount: 1);

        // when
        var slot = await semaphore.TryAcquireAsync(
            new DistributedLockAcquireOptions
            {
                AcquireTimeout = TimeSpan.Zero,
                NotifyWaitersOnRelease = notifyWaitersOnRelease,
            },
            AbortToken
        );
        slot.Should().NotBeNull();
        await slot!.DisposeAsync();

        // then
        releaseSignal.Received(expectedAnnounceCount).Announce(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task should_reject_notify_waiters_false_with_non_zero_timeout_and_non_portable_resource()
    {
        // given
        var provider = _CreateProvider();
        var semaphore = provider.CreateSemaphore("res-" + Faker.Random.AlphaNumeric(8), maxCount: 1);

        // when / then
        var nonPortable = () => provider.CreateSemaphore("orders:1 ", maxCount: 1);
        nonPortable.Should().Throw<ArgumentException>().WithParameterName("resource");

        await FluentActions
            .Awaiting(() =>
                semaphore.TryAcquireAsync(
                    new DistributedLockAcquireOptions
                    {
                        AcquireTimeout = TimeSpan.FromSeconds(1),
                        NotifyWaitersOnRelease = false,
                    },
                    AbortToken
                )
            )
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithMessage("*NotifyWaitersOnRelease*");
    }

    private DistributedSemaphoreProvider _CreateProvider(
        DistributedLockOptions? options = null,
        IDistributedLockReleaseSignal? releaseSignal = null,
        FakeTimeProvider? timeProvider = null
    )
    {
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());

        return new DistributedSemaphoreProvider(
            timeProvider is null ? _storage : new InMemoryDistributedSemaphoreStorage(timeProvider),
            releaseSignal ?? Substitute.For<IDistributedLockReleaseSignal>(),
            options ?? new DistributedLockOptions(),
            _guidGenerator,
            timeProvider ?? _timeProvider,
            LoggerFactory.CreateLogger<DistributedSemaphoreProvider>()
        );
    }
}
