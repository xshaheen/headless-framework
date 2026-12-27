// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless;
using Headless.DistributedLocks;
using Headless.DistributedLocks.InMemory;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests.ReaderWriterLocks;

public sealed class DistributedReadWriteLockTests : TestBase
{
    // Backoff is at most a few seconds while acquire timeout is 30s, so any timer < 10s is the backoff wait.
    private static readonly TimeSpan _AcquireTimeout = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _timeProvider = new();
    private readonly IGuidGenerator _guidGenerator = Substitute.For<IGuidGenerator>();

    [Theory]
    [InlineData(DistributedLockMode.Write)]
    [InlineData(DistributedLockMode.Read)]
    public async Task should_wake_waiter_without_advancing_time_when_writer_release_signal_arrives(
        DistributedLockMode waiterMode
    )
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var provider = _CreateProvider(timeProvider: timeProvider);
        var resource = _NewResource();
        var holder = await provider.AcquireWriteLockAsync(resource, cancellationToken: AbortToken);

        var options = new DistributedLockAcquireOptions { AcquireTimeout = _AcquireTimeout };
        var waiterTask =
            waiterMode is DistributedLockMode.Write
                ? provider.TryAcquireWriteLockAsync(resource, options, AbortToken)
                : provider.TryAcquireReadLockAsync(resource, options, AbortToken);
        await _WaitForBackoffArmedAsync(timeProvider);

        await holder.ReleaseAsync();
        ((IDistributedLockReleaseListener)provider).OnReleased(resource, holder.LeaseId);

        await using var lease = await waiterTask.Bounded();
        lease.Should().NotBeNull();
    }

    [Fact]
    public async Task should_throw_operation_canceled_when_caller_cancels_during_backoff_wait()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var provider = _CreateProvider(timeProvider: timeProvider);
        var resource = _NewResource();
        await using var holder = await provider.AcquireWriteLockAsync(resource, cancellationToken: AbortToken);

        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var waiterTask = provider.TryAcquireWriteLockAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = _AcquireTimeout },
            callerCts.Token
        );
        await _WaitForBackoffArmedAsync(timeProvider);

        await callerCts.CancelAsync();

        var act = async () => await waiterTask.Bounded();
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_not_enforce_waiter_caps_when_reader_writer_waiters_exceed_them()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var provider = _CreateProvider(
            options: new DistributedLockOptions { MaxWaitersPerResource = 1, MaxConcurrentWaitingResources = 1 },
            timeProvider: timeProvider
        );
        var resource = _NewResource();
        var writer = await provider.AcquireWriteLockAsync(resource, cancellationToken: AbortToken);
        var acquireOptions = new DistributedLockAcquireOptions { AcquireTimeout = _AcquireTimeout };

        var firstReader = provider.TryAcquireReadLockAsync(resource, acquireOptions, AbortToken);
        var secondReader = provider.TryAcquireReadLockAsync(resource, acquireOptions, AbortToken);
        await _WaitForBackoffArmedAsync(timeProvider);
        await _WaitForBackoffArmedAsync(timeProvider);

        await writer.ReleaseAsync();
        timeProvider.Advance(TimeSpan.FromSeconds(5));

        await using var firstLease = await firstReader.Bounded();
        await using var secondLease = await secondReader.Bounded();
        firstLease.Should().NotBeNull();
        secondLease.Should().NotBeNull();
    }

    [Fact]
    public async Task should_return_without_throwing_when_release_exceeds_dispose_timeout()
    {
        var storage = Substitute.For<IDistributedReadWriteLockStorage>();
        storage
            .ReleaseWriteAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(_ => new ValueTask(new TaskCompletionSource().Task));
        var provider = _CreateProvider(
            storage,
            options: new DistributedLockOptions { DisposeTimeout = TimeSpan.FromSeconds(5) }
        );

        var releaseTask = provider.ReleaseAsync(ReaderWriterLockMode.Write, "resource", "lease-1");

        for (var i = 0; i < 10; i++)
        {
            await Task.Yield();
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
        }

        var act = async () => await releaseTask.Bounded();
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_release_and_log_when_the_release_signal_throws()
    {
        var logger = new LevelCapturingLogger<DistributedReadWriteLock>();
        var releaseSignal = Substitute.For<IDistributedLockReleaseSignal>();
        releaseSignal
            .When(x => x.Announce(Arg.Any<string>(), Arg.Any<string>()))
            .Do(_ => throw new InvalidOperationException("broker unavailable"));
        var storage = Substitute.For<IDistributedReadWriteLockStorage>();
        storage.ReleaseWriteAsync(default!, default!, AbortToken).ReturnsForAnyArgs(ValueTask.CompletedTask);
        var provider = _CreateProvider(storage, releaseSignal, logger: logger);
        var resource = _NewResource();
        var leaseId = _NewResource();

        var act = async () => await provider.ReleaseAsync(ReaderWriterLockMode.Write, resource, leaseId);

        await act.Should().NotThrowAsync();
        await storage.Received(1).ReleaseWriteAsync(Arg.Any<string>(), leaseId, Arg.Any<CancellationToken>());
        releaseSignal.Received(1).Announce(resource, leaseId);
        logger
            .Entries.Should()
            .Contain((DistributedLockTestSupport.ReleaseSignalAnnounceFailedEventId, LogLevel.Warning));
    }

    [Fact]
    public async Task should_announce_release_through_the_release_signal()
    {
        var storage = Substitute.For<IDistributedReadWriteLockStorage>();
        storage.ReleaseWriteAsync(default!, default!, AbortToken).ReturnsForAnyArgs(ValueTask.CompletedTask);
        var releaseSignal = Substitute.For<IDistributedLockReleaseSignal>();
        var provider = _CreateProvider(storage, releaseSignal);
        var resource = _NewResource();
        var leaseId = _NewResource();

        await provider.ReleaseAsync(ReaderWriterLockMode.Write, resource, leaseId);

        releaseSignal.Received(1).Announce(resource, leaseId);
    }

    [Theory]
    [InlineData(DistributedLockMode.Write)]
    [InlineData(DistributedLockMode.Read)]
    public async Task should_log_safety_deadline_eventid_and_tag_metric_stalled_when_deadline_fires(
        DistributedLockMode mode
    )
    {
        var storage = Substitute.For<IDistributedReadWriteLockStorage>();

        if (mode is DistributedLockMode.Write)
        {
            storage
                .TryAcquireWriteAsync(default!, default!, default!, default, default, AbortToken)
                .ReturnsForAnyArgs(ci => new ValueTask<bool>(_HangUntilCancelledAsync(ci.ArgAt<CancellationToken>(5))));
        }
        else
        {
            storage
                .TryAcquireReadAsync(default!, default!, default, AbortToken)
                .ReturnsForAnyArgs(ci => new ValueTask<bool>(_HangUntilCancelledAsync(ci.ArgAt<CancellationToken>(3))));
        }

        List<int> captured = [];
        using var meterListener = new MeterListener();
        var failedReasons = DistributedLockTestSupport.CaptureFailedReasons(meterListener, "headless.lock.failed");
        var provider = _CreateProvider(
            storage,
            logger: new DistributedLockTestSupport.CapturingLogger<DistributedReadWriteLock>(captured)
        );
        var resource = _NewResource();
        var options = new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero };

        var acquireTask =
            mode is DistributedLockMode.Write
                ? provider.TryAcquireWriteLockAsync(resource, options, CancellationToken.None)
                : provider.TryAcquireReadLockAsync(resource, options, CancellationToken.None);
        _timeProvider.Advance(TimeSpan.FromSeconds(DistributedLockTestSupport.NonBlockingAcquireDeadlineSeconds + 1));

        (await acquireTask.WaitAsync(TimeSpan.FromSeconds(30), AbortToken)).Should().BeNull();
        captured.Should().Contain(DistributedLockTestSupport.SafetyDeadlineFiredEventId);
        failedReasons.Should().Contain(DistributedLockMetrics.ReasonStalled);

        if (mode is DistributedLockMode.Write)
        {
            await storage
                .Received(1)
                .ReleaseWriteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        }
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
        var storage = new InMemoryDistributedReadWriteLockStorage(_timeProvider);
        var releaseSignal = Substitute.For<IDistributedLockReleaseSignal>();
        var provider = _CreateProvider(storage, releaseSignal);
        var resource = _NewResource();

        // when
        var handle = await provider.TryAcquireWriteLockAsync(
            resource,
            new DistributedLockAcquireOptions
            {
                AcquireTimeout = TimeSpan.Zero,
                NotifyWaitersOnRelease = notifyWaitersOnRelease,
            },
            AbortToken
        );
        handle.Should().NotBeNull();
        await handle!.DisposeAsync();

        // then
        releaseSignal.Received(expectedAnnounceCount).Announce(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task should_reject_notify_waiters_false_with_non_zero_timeout_and_non_portable_resource()
    {
        // given
        var provider = _CreateProvider(new InMemoryDistributedReadWriteLockStorage(_timeProvider));

        // when / then
        await FluentActions
            .Awaiting(() =>
                provider.TryAcquireReadLockAsync(
                    _NewResource(),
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

        await FluentActions
            .Awaiting(() => provider.TryAcquireWriteLockAsync("orders:1 ", cancellationToken: AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");
    }

    [Fact]
    public async Task should_observe_abandoned_release_task_fault_after_dispose_timeout()
    {
        // given
        var releaseTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var storage = Substitute.For<IDistributedReadWriteLockStorage>();
        storage
            .ReleaseWriteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask(releaseTcs.Task));
        List<int> captured = [];
        var provider = _CreateProvider(
            storage,
            logger: new DistributedLockTestSupport.CapturingLogger<DistributedReadWriteLock>(captured),
            options: new DistributedLockOptions { DisposeTimeout = TimeSpan.FromSeconds(5) }
        );

        // when — timeout expires first, then the abandoned background release task faults
        var releaseTask = provider.ReleaseAsync(ReaderWriterLockMode.Write, "resource", "lease-1");
        for (var i = 0; i < 10; i++)
        {
            await Task.Yield();
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
        }

        await releaseTask.Bounded();
        releaseTcs.SetException(new InvalidOperationException("late release failure"));

        // then — fault is observed and logged as BestEffortLockCleanupFailed (EventId 15)
        await DistributedLockTestSupport.DrainUntilAsync(() => captured.Contains(15), AbortToken);
        captured.Should().Contain(15);
    }

    [Fact]
    public async Task should_not_log_safety_deadline_eventid_and_tag_metric_contended_when_write_is_held()
    {
        var storage = Substitute.For<IDistributedReadWriteLockStorage>();
        storage
            .TryAcquireWriteAsync(default!, default!, default!, default, default, AbortToken)
            .ReturnsForAnyArgs(new ValueTask<bool>(false));

        List<int> captured = [];
        using var meterListener = new MeterListener();
        var failedReasons = DistributedLockTestSupport.CaptureFailedReasons(meterListener, "headless.lock.failed");
        var provider = _CreateProvider(
            storage,
            logger: new DistributedLockTestSupport.CapturingLogger<DistributedReadWriteLock>(captured)
        );

        var result = await provider.TryAcquireWriteLockAsync(
            _NewResource(),
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            CancellationToken.None
        );

        result.Should().BeNull();
        captured.Should().NotContain(DistributedLockTestSupport.SafetyDeadlineFiredEventId);
        failedReasons.Should().Contain(DistributedLockMetrics.ReasonContended);
    }

    [Fact]
    public async Task should_acquire_multiple_readers_for_same_resource()
    {
        var provider = _CreateProvider();
        var resource = _NewResource();
        _guidGenerator.Create().Returns(new Guid("00112233-4455-6677-8899-aabbccddeeff"), Guid.NewGuid());

        await using var first = await provider.AcquireReadLockAsync(resource, cancellationToken: AbortToken);
        await using var second = await provider.AcquireReadLockAsync(resource, cancellationToken: AbortToken);

        first.Resource.Should().Be(resource);
        first.LeaseId.Should().Be("00112233445566778899aabbccddeeff");
        second.Resource.Should().Be(resource);
        (await provider.GetReaderCountAsync(resource, AbortToken)).Should().Be(2);
    }

    [Theory]
    [InlineData(DistributedLockMode.Read)]
    [InlineData(DistributedLockMode.Write)]
    public async Task should_dispatch_renew_and_release_to_mode_specific_storage_methods(DistributedLockMode mode)
    {
        var storage = Substitute.For<IDistributedReadWriteLockStorage>();
        var isRead = mode is DistributedLockMode.Read;

        if (isRead)
        {
            storage
                .TryAcquireReadAsync(default!, default!, default, AbortToken)
                .ReturnsForAnyArgs(ValueTask.FromResult(true));
            storage
                .TryExtendReadAsync(default!, default!, default, AbortToken)
                .ReturnsForAnyArgs(ValueTask.FromResult(true));
        }
        else
        {
            storage
                .TryAcquireWriteAsync(default!, default!, default!, default, default, AbortToken)
                .ReturnsForAnyArgs(ValueTask.FromResult(true));
            storage
                .TryExtendWriteAsync(default!, default!, default, AbortToken)
                .ReturnsForAnyArgs(ValueTask.FromResult(true));
        }

        var provider = _CreateProvider(storage);
        var resource = _NewResource();
        var scopedResource = $"distributed-lock:{resource}";

        await using var handle = isRead
            ? await provider.AcquireReadLockAsync(resource, cancellationToken: AbortToken)
            : await provider.AcquireWriteLockAsync(resource, cancellationToken: AbortToken);
        var renewed = await handle.RenewAsync(cancellationToken: AbortToken);
        await handle.ReleaseAsync();

        renewed.Should().BeTrue();

        if (isRead)
        {
            await storage
                .Received(1)
                .TryExtendReadAsync(scopedResource, handle.LeaseId, Arg.Any<TimeSpan?>(), AbortToken);
            await storage.Received(1).ReleaseReadAsync(scopedResource, handle.LeaseId, Arg.Any<CancellationToken>());
            await storage.DidNotReceiveWithAnyArgs().TryExtendWriteAsync(default!, default!, default, AbortToken);
        }
        else
        {
            await storage
                .Received(1)
                .TryExtendWriteAsync(scopedResource, handle.LeaseId, Arg.Any<TimeSpan?>(), AbortToken);
            await storage.Received(1).ReleaseWriteAsync(scopedResource, handle.LeaseId, Arg.Any<CancellationToken>());
            await storage.DidNotReceiveWithAnyArgs().TryExtendReadAsync(default!, default!, default, AbortToken);
        }
    }

    [Fact]
    public async Task should_cleanup_writer_waiting_marker_when_try_write_times_out()
    {
        var (storage, provider) = _CreateObservedProvider();
        var resource = _NewResource();
        await _SeedReaderAsync(storage, resource);

        var result = await provider.TryAcquireWriteLockAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );

        result.Should().BeNull();
        storage.WriteReleaseCount.Should().Be(1);
        (await provider.IsWriteLockedAsync(resource, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_return_null_when_non_zero_write_acquire_timeout_elapses()
    {
        var (storage, provider) = _CreateObservedProvider();
        var resource = _NewResource();
        await _SeedReaderAsync(storage, resource);

        var acquireTask = provider.TryAcquireWriteLockAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(1) },
            AbortToken
        );
        await Task.Yield();
        _timeProvider.Advance(TimeSpan.FromSeconds(2));
        var result = await acquireTask.Bounded();

        result.Should().BeNull();
        storage.WriteReleaseCount.Should().BePositive();
    }

    [Fact]
    public async Task should_cleanup_writer_waiting_marker_when_try_write_storage_observes_caller_cancellation()
    {
        var (releaseObserver, provider) = _CreateObservedProvider();
        var resource = _NewResource();
        await _SeedReaderAsync(releaseObserver, resource);

        using var cts = new CancellationTokenSource();
        releaseObserver.OnTryAcquireWriteCancellation = () => cts.Cancel();

        var act = async () =>
            await provider.TryAcquireWriteLockAsync(
                resource,
                new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
                cts.Token
            );

        await act.Should().ThrowAsync<OperationCanceledException>();
        releaseObserver.WriteReleaseCount.Should().Be(1);
    }

    [Fact]
    public async Task should_release_committed_reader_when_read_acquire_is_cancelled_after_storage_commits()
    {
        var (releaseObserver, provider) = _CreateObservedProvider();
        var resource = _NewResource();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        releaseObserver.AfterReadCommit = () =>
        {
            cts.Cancel();
            return new OperationCanceledException(cts.Token);
        };

        var act = async () =>
            await provider.TryAcquireReadLockAsync(
                resource,
                new DistributedLockAcquireOptions { AcquireTimeout = _AcquireTimeout },
                cts.Token
            );

        await act.Should().ThrowAsync<OperationCanceledException>();
        releaseObserver.ReadReleaseCount.Should().Be(1);
        await using var writer = await provider.TryAcquireWriteLockAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );
        writer.Should().NotBeNull();
    }

    [Fact]
    public async Task should_release_committed_reader_when_try_read_storage_faults_after_commit()
    {
        var (releaseObserver, provider) = _CreateObservedProvider();
        var resource = _NewResource();
        releaseObserver.AfterReadCommit = () => new TimeoutException("reply lost");

        var result = await provider.TryAcquireReadLockAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );

        result.Should().BeNull();
        releaseObserver.ReadReleaseCount.Should().Be(1);
        (await provider.GetReaderCountAsync(resource, AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_acquire_write_on_retry_when_first_write_attempt_faults_after_commit()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var (releaseObserver, provider) = _CreateObservedProvider(timeProvider);
        var resource = _NewResource();
        var faults = 1;
        releaseObserver.AfterWriteCommit = () => faults-- > 0 ? new TimeoutException("reply lost") : null;

        var acquireTask = provider.TryAcquireWriteLockAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = _AcquireTimeout },
            AbortToken
        );
        var backoff = await _WaitForBackoffArmedAsync(timeProvider);
        timeProvider.Advance(backoff);

        await using var lease = await acquireTask.Bounded();
        lease.Should().NotBeNull();
        releaseObserver.WriteReleaseCount.Should().BePositive();
    }

    [Fact]
    public async Task should_throw_when_monitoring_uses_infinite_lease()
    {
        var provider = _CreateProvider();

        var act = async () =>
            await provider.AcquireReadLockAsync(
                _NewResource(),
                new DistributedLockAcquireOptions
                {
                    TimeUntilExpires = Timeout.InfiniteTimeSpan,
                    Monitoring = LockMonitoringMode.Monitor,
                },
                AbortToken
            );

        await act.Should().ThrowAsync<ArgumentException>();
    }

    private string _NewResource() => Faker.Random.AlphaNumeric(10);

    private DistributedReadWriteLock _CreateProvider(
        IDistributedReadWriteLockStorage? storage = null,
        IDistributedLockReleaseSignal? releaseSignal = null,
        DistributedLockOptions? options = null,
        FakeTimeProvider? timeProvider = null,
        ILogger<DistributedReadWriteLock>? logger = null
    )
    {
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());
        timeProvider ??= _timeProvider;

        return new DistributedReadWriteLock(
            storage ?? new InMemoryDistributedReadWriteLockStorage(timeProvider),
            releaseSignal ?? Substitute.For<IDistributedLockReleaseSignal>(),
            options ?? new DistributedLockOptions(),
            _guidGenerator,
            timeProvider,
            logger ?? LoggerFactory.CreateLogger<DistributedReadWriteLock>()
        );
    }

    private (
        ReleaseObservingReaderWriterLockStorage Storage,
        DistributedReadWriteLock Provider
    ) _CreateObservedProvider(FakeTimeProvider? timeProvider = null)
    {
        var effectiveTimeProvider = timeProvider ?? _timeProvider;
        var storage = new ReleaseObservingReaderWriterLockStorage(
            new InMemoryDistributedReadWriteLockStorage(effectiveTimeProvider)
        );
        return (storage, _CreateProvider(storage, timeProvider: effectiveTimeProvider));
    }

    private static ValueTask<bool> _SeedReaderAsync(IDistributedReadWriteLockStorage storage, string resource) =>
        storage.TryAcquireReadAsync($"distributed-lock:{resource}", "reader-1", TimeSpan.FromSeconds(10), AbortToken);

    private static Task<TimeSpan> _WaitForBackoffArmedAsync(TimerSignalingFakeTimeProvider timeProvider) =>
        timeProvider.WaitForTimerAsync(dueTime => dueTime < TimeSpan.FromSeconds(10), AbortToken);

    private static async Task<bool> _HangUntilCancelledAsync(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        return false; // Unreachable — Task.Delay throws on cancellation.
    }

    private sealed class ReleaseObservingReaderWriterLockStorage(IDistributedReadWriteLockStorage inner)
        : IDistributedReadWriteLockStorage
    {
        public Action? OnTryAcquireWriteCancellation { get; set; }
        public Func<Exception?>? AfterReadCommit { get; set; }
        public Func<Exception?>? AfterWriteCommit { get; set; }
        public int ReadReleaseCount { get; private set; }
        public int WriteReleaseCount { get; private set; }

        public async ValueTask<bool> TryAcquireReadAsync(
            string resource,
            string leaseId,
            TimeSpan? ttl = null,
            CancellationToken cancellationToken = default
        )
        {
            var acquired = await inner.TryAcquireReadAsync(resource, leaseId, ttl, cancellationToken);
            return AfterReadCommit?.Invoke() is { } failure ? throw failure : acquired;
        }

        public ValueTask<bool> TryExtendReadAsync(
            string resource,
            string leaseId,
            TimeSpan? ttl = null,
            CancellationToken cancellationToken = default
        ) => inner.TryExtendReadAsync(resource, leaseId, ttl, cancellationToken);

        public ValueTask ReleaseReadAsync(
            string resource,
            string leaseId,
            CancellationToken cancellationToken = default
        )
        {
            ReadReleaseCount++;
            return inner.ReleaseReadAsync(resource, leaseId, cancellationToken);
        }

        public async ValueTask<bool> TryAcquireWriteAsync(
            string resource,
            string leaseId,
            string waitingId,
            TimeSpan? ttl = null,
            TimeSpan? markerTtl = null,
            CancellationToken cancellationToken = default
        )
        {
            OnTryAcquireWriteCancellation?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            var acquired = await inner.TryAcquireWriteAsync(
                resource,
                leaseId,
                waitingId,
                ttl,
                markerTtl,
                cancellationToken
            );
            return AfterWriteCommit?.Invoke() is { } failure ? throw failure : acquired;
        }

        public ValueTask<bool> TryExtendWriteAsync(
            string resource,
            string leaseId,
            TimeSpan? ttl = null,
            CancellationToken cancellationToken = default
        ) => inner.TryExtendWriteAsync(resource, leaseId, ttl, cancellationToken);

        public ValueTask ReleaseWriteAsync(
            string resource,
            string leaseId,
            CancellationToken cancellationToken = default
        )
        {
            WriteReleaseCount++;
            return inner.ReleaseWriteAsync(resource, leaseId, cancellationToken);
        }

        public ValueTask<bool> ValidateReadAsync(
            string resource,
            string leaseId,
            CancellationToken cancellationToken = default
        ) => inner.ValidateReadAsync(resource, leaseId, cancellationToken);

        public ValueTask<bool> ValidateWriteAsync(
            string resource,
            string leaseId,
            CancellationToken cancellationToken = default
        ) => inner.ValidateWriteAsync(resource, leaseId, cancellationToken);

        public ValueTask<bool> IsReadLockedAsync(string resource, CancellationToken cancellationToken = default) =>
            inner.IsReadLockedAsync(resource, cancellationToken);

        public ValueTask<bool> IsWriteLockedAsync(string resource, CancellationToken cancellationToken = default) =>
            inner.IsWriteLockedAsync(resource, cancellationToken);

        public ValueTask<long> GetReaderCountAsync(string resource, CancellationToken cancellationToken = default) =>
            inner.GetReaderCountAsync(resource, cancellationToken);
    }
}
