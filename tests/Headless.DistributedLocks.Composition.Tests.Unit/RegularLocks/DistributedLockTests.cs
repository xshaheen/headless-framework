// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless;
using Headless.DistributedLocks;
using Headless.DistributedLocks.InMemory;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute.Core;

namespace Tests.RegularLocks;

public sealed class DistributedLockTests : TestBase
{
    private const int _SafetyDeadlineSeconds = DistributedLockTestSupport.NonBlockingAcquireDeadlineSeconds;
    private const int _SafetyDeadlineFiredEventId = DistributedLockTestSupport.SafetyDeadlineFiredEventId;
    private const int _FailedToAcquireLockAfterEventId = DistributedLockTestSupport.FailedToAcquireLockAfterEventId;

    private readonly FakeTimeProvider _timeProvider = new();
    private readonly InMemoryDistributedLockStorage _storage;
    private readonly IDistributedLockReleaseSignal _releaseSignal = Substitute.For<IDistributedLockReleaseSignal>();
    private readonly IGuidGenerator _guidGenerator = Substitute.For<IGuidGenerator>();

    public DistributedLockTests()
    {
        _storage = new InMemoryDistributedLockStorage(_timeProvider);
    }

    private DistributedLock _CreateProvider(
        DistributedLockOptions? options = null,
        IDistributedLockStorage? storage = null,
        ILogger<DistributedLock>? logger = null,
        bool useSilentSignal = false,
        IDistributedLockReleaseSignal? releaseSignal = null,
        TimeProvider? timeProvider = null
    )
    {
        options ??= new DistributedLockOptions();
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());

        return new DistributedLock(
            storage ?? _storage,
            // A signal that announces nothing, so a waiter can only wake on its poll.
            releaseSignal ?? (useSilentSignal ? Substitute.For<IDistributedLockReleaseSignal>() : _releaseSignal),
            options,
            _guidGenerator,
            timeProvider ?? _timeProvider,
            logger ?? LoggerFactory.CreateLogger<DistributedLock>()
        );
    }

    private string _NewResource() => Faker.Random.AlphaNumeric(10);

    private static IDistributedLockStorage _CreateStorageWithInsert(
        Func<CallInfo, ValueTask<DistributedLockAcquireResult>> handler
    )
    {
        var storage = Substitute.For<IDistributedLockStorage>();
        storage
            .InsertAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(handler);
        return storage;
    }

    private static IDistributedLockStorage _CreateHangingStorage() =>
        _CreateStorageWithInsert(ci => new ValueTask<DistributedLockAcquireResult>(
            _HangUntilCancelledAsync(ci.ArgAt<CancellationToken>(3))
        ));

    private static async Task<DistributedLockAcquireResult> _HangUntilCancelledAsync(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        return DistributedLockAcquireResult.Failed;
    }

    private static async Task _AssertOrphanCleanupAsync(
        IDistributedLockStorage storage,
        string resource,
        int expectedCalls = 1,
        string? expectedLeaseId = null
    )
    {
        if (expectedLeaseId is not null)
        {
            await storage
                .Received(expectedCalls)
                .RemoveIfEqualAsync(
                    Arg.Is<string>(s => s.EndsWith(resource, StringComparison.Ordinal)),
                    expectedLeaseId,
                    Arg.Any<CancellationToken>()
                );
        }
        else
        {
            await storage
                .Received(expectedCalls)
                .RemoveIfEqualAsync(
                    Arg.Is<string>(s => s.EndsWith(resource, StringComparison.Ordinal)),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>()
                );
        }
    }

    [Fact]
    public void should_expose_injected_time_provider()
    {
        var provider = _CreateProvider();

        provider.TimeProvider.Should().BeSameAs(_timeProvider);
    }

    #region TryAcquireAsync Tests

    [Fact]
    public async Task should_throw_when_resource_is_null()
    {
        var provider = _CreateProvider();

        var act = async () => await provider.TryAcquireAsync(null!, cancellationToken: AbortToken);

        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("resource");
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("aaaaaaaaaaa")]
    public async Task should_throw_when_resource_is_whitespace_or_exceeds_max_length(string resource)
    {
        var provider = _CreateProvider(new DistributedLockOptions { MaxResourceNameLength = 10 });

        var act = async () => await provider.TryAcquireAsync(resource, cancellationToken: AbortToken);

        await act.Should().ThrowAsync<ArgumentException>().WithParameterName(nameof(resource));
    }

    [Theory]
    [InlineData(-5000d)]
    [InlineData((double)int.MaxValue + 1)]
    public async Task should_throw_when_acquire_timeout_is_out_of_range(double timeoutMs)
    {
        var provider = _CreateProvider();

        var act = async () =>
            await provider.TryAcquireAsync(
                _NewResource(),
                new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromMilliseconds(timeoutMs) },
                AbortToken
            );

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("acquireTimeout");
    }

    [Theory]
    [InlineData(LockMonitoringMode.Monitor)]
    [InlineData(LockMonitoringMode.AutoExtend)]
    public async Task should_throw_when_time_until_expires_is_infinite_and_monitoring_requested(LockMonitoringMode mode)
    {
        var provider = _CreateProvider();

        var act = async () =>
            await provider.TryAcquireAsync(
                _NewResource(),
                new DistributedLockAcquireOptions { TimeUntilExpires = Timeout.InfiniteTimeSpan, Monitoring = mode },
                AbortToken
            );

        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("timeUntilExpires");
    }

    [Fact]
    public async Task should_acquire_lock_when_not_held()
    {
        var provider = _CreateProvider();
        var resource = _NewResource();
        var guid = new Guid(0x00112233, 0x4455, 0x6677, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff);
        _guidGenerator.Create().Returns(guid);

        var result = await provider.TryAcquireAsync(resource, cancellationToken: AbortToken);

        result.Should().NotBeNull();
        result!.Resource.Should().Be(resource);
        result.LeaseId.Should().Be("00112233445566778899aabbccddeeff");
        result.FencingToken.Should().Be(new LockFencingToken(1));
    }

    [Fact]
    public async Task should_issue_monotonic_fencing_tokens_per_resource()
    {
        var provider = _CreateProvider();
        var resource = _NewResource();

        await using var first = await provider.AcquireAsync(resource, cancellationToken: AbortToken);
        var firstToken = first.FencingToken;
        await first.ReleaseAsync();
        await using var second = await provider.AcquireAsync(resource, cancellationToken: AbortToken);

        firstToken.Should().Be(new LockFencingToken(1));
        second.FencingToken.Should().Be(new LockFencingToken(2));
    }

    [Fact]
    public async Task should_allow_protected_resource_to_reject_stale_fencing_token()
    {
        var provider = _CreateProvider();
        var protectedResource = new FencedProtectedResource();
        var resource = _NewResource();

        await using var first = await provider.AcquireAsync(resource, cancellationToken: AbortToken);
        var staleToken = first.FencingToken;
        protectedResource.TryWrite(staleToken).Should().BeTrue();
        await first.ReleaseAsync();

        await using var second = await provider.AcquireAsync(resource, cancellationToken: AbortToken);
        protectedResource.TryWrite(second.FencingToken).Should().BeTrue();

        protectedResource.TryWrite(staleToken).Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_fencing_token_stable_on_renew()
    {
        var provider = _CreateProvider();
        var resource = _NewResource();
        await using var handle = await provider.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { TimeUntilExpires = TimeSpan.FromMinutes(5) },
            AbortToken
        );

        var renewed = await handle.RenewAsync(TimeSpan.FromMinutes(5), AbortToken);

        renewed.Should().BeTrue();
        handle.FencingToken.Should().Be(new LockFencingToken(1));
    }

    [Fact]
    public async Task should_preserve_positional_cancellation_token_argument()
    {
        var provider = _CreateProvider();
        var resource = _NewResource();

        var result = await provider.TryAcquireAsync(resource, cancellationToken: AbortToken);

        result.Should().NotBeNull();
        result!.Resource.Should().Be(resource);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_return_null_when_already_locked_and_acquire_timeout_is_zero(bool preLockInStorage)
    {
        var options = new DistributedLockOptions();
        var provider = _CreateProvider(options);
        var resource = _NewResource();

        if (preLockInStorage)
        {
            await _storage.InsertAsync(
                options.KeyPrefix + resource,
                "existing-lock",
                TimeSpan.FromMinutes(5),
                AbortToken
            );
        }
        else
        {
            (await provider.TryAcquireAsync(resource, cancellationToken: AbortToken)).Should().NotBeNull();
        }

        var result = await provider.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );

        result.Should().BeNull();
    }

    [Fact]
    public async Task should_acquire_lock_with_acquire_async_when_not_held()
    {
        var provider = _CreateProvider();
        var resource = _NewResource();

        await using (var result = await provider.AcquireAsync(resource, cancellationToken: AbortToken))
        {
            result.Resource.Should().Be(resource);
            result.LeaseId.Should().NotBeNullOrEmpty();
            result.RenewalCount.Should().Be(0);
        }

        // Default ReleaseOnDispose releases the resource.
        await using var reacquired = await provider.TryAcquireAsync(resource, cancellationToken: AbortToken);
        reacquired.Should().NotBeNull();
    }

    [Fact]
    public async Task should_throw_lock_acquisition_timeout_when_acquire_async_times_out()
    {
        var provider = _CreateProvider();
        var resource = _NewResource();
        await using var existing = await provider.AcquireAsync(resource, cancellationToken: AbortToken);

        var act = async () =>
            await provider.AcquireAsync(
                resource,
                new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
                AbortToken
            );

        var assertion = await act.Should().ThrowAsync<LockAcquisitionTimeoutException>();
        assertion.Which.Resource.Should().Be(resource);
    }

    [Theory]
    [InlineData(true, false, null)]
    [InlineData(false, true, 60)]
    [InlineData(false, false, 0)]
    public async Task should_throw_operation_canceled_when_caller_token_is_already_cancelled(
        bool useAcquireAsync,
        bool preLock,
        int? timeoutSeconds
    )
    {
        var lockOptions = new DistributedLockOptions();
        var provider = _CreateProvider(lockOptions);
        var resource = _NewResource();

        if (preLock)
        {
            await _storage.InsertAsync(
                lockOptions.KeyPrefix + resource,
                "existing-lock",
                TimeSpan.FromMinutes(5),
                AbortToken
            );
        }

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var acquireOptions = timeoutSeconds.HasValue
            ? new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(timeoutSeconds.Value) }
            : null;

        Func<Task> act = useAcquireAsync
            ? async () => _ = await provider.AcquireAsync(resource, acquireOptions, cts.Token)
            : async () => _ = await provider.TryAcquireAsync(resource, acquireOptions, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_throw_operation_canceled_when_acquire_async_wait_is_cancelled()
    {
        var provider = _CreateProvider();
        var resource = _NewResource();
        await using var existing = await provider.AcquireAsync(resource, cancellationToken: AbortToken);
        var acquireTimeout = TimeSpan.FromSeconds(30);
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var waiter = _CreateProvider(timeProvider: timeProvider);
        using var cts = new CancellationTokenSource();

        // Cancelled once the waiter is parked on its retry backoff, so the cancel interrupts the wait.
        var acquireTask = waiter.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = acquireTimeout },
            cts.Token
        );
        await timeProvider.WaitForTimerAsync(dueTime => dueTime < acquireTimeout, AbortToken);
        await cts.CancelAsync();

        var act = async () => await acquireTask.Bounded();
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_respect_release_on_dispose_false_and_explicit_release(bool explicitRelease)
    {
        var provider = _CreateProvider();
        var resource = _NewResource();
        var handle = await provider.AcquireAsync(
            resource,
            new DistributedLockAcquireOptions { ReleaseOnDispose = false },
            AbortToken
        );

        if (explicitRelease)
        {
            await handle.ReleaseAsync();
        }

        await handle.DisposeAsync();

        (await provider.IsLockedAsync(resource, AbortToken)).Should().Be(!explicitRelease);

        if (!explicitRelease)
        {
            await provider.ReleaseAsync(resource, handle.LeaseId, AbortToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_acquire_lock_when_resource_is_free_and_acquire_timeout_is_zero(bool useDedicatedCts)
    {
        // Regression guard for issue #282 and the CanBeCanceled short-circuit: TimeSpan.Zero means
        // "try once with no wait/retry budget", not "fail immediately", for both non-cancellable and
        // cancellable caller tokens.
        var provider = _CreateProvider();
        var resource = _NewResource();
        using var callerCts = new CancellationTokenSource();

        var result = await provider.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            useDedicatedCts ? callerCts.Token : AbortToken
        );

        result.Should().NotBeNull();
        result!.Resource.Should().Be(resource);
        result.LeaseId.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task should_retry_with_exponential_backoff()
    {
        var callCount = 0;
        var storage = _CreateStorageWithInsert(_ =>
        {
            callCount++;
            return ValueTask.FromResult(
                callCount >= 3
                    ? new DistributedLockAcquireResult(Acquired: true, FencingToken: new LockFencingToken(1))
                    : DistributedLockAcquireResult.Failed
            );
        });

        var acquireTimeout = TimeSpan.FromSeconds(30);
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var provider = _CreateProvider(storage: storage, timeProvider: timeProvider);

        var acquireTask = provider.TryAcquireAsync(
            _NewResource(),
            new DistributedLockAcquireOptions { AcquireTimeout = acquireTimeout },
            AbortToken
        );

        // Fire each retry delay only after the provider has armed it; the acquire-timeout timer is the only longer one.
        List<TimeSpan> retryDelays = [];

        for (var retry = 0; retry < 2; retry++)
        {
            var retryDelay = await timeProvider.WaitForTimerAsync(dueTime => dueTime < acquireTimeout, AbortToken);
            retryDelays.Add(retryDelay);
            timeProvider.Advance(retryDelay);
        }

        var result = await acquireTask.Bounded();

        result.Should().NotBeNull();
        callCount.Should().Be(3);
        retryDelays[1].Should().BeGreaterThan(retryDelays[0]);
    }

    [Theory]
    [InlineData(null, 20)]
    [InlineData(5, 5)]
    [InlineData(-1, null)]
    public async Task should_apply_default_custom_and_infinite_time_until_expires(
        int? requestedMinutes,
        int? expectedExpirationMinutes
    )
    {
        var provider = _CreateProvider();
        var resource = _NewResource();
        var options = requestedMinutes switch
        {
            null => null,
            < 0 => new DistributedLockAcquireOptions { TimeUntilExpires = Timeout.InfiniteTimeSpan },
            int minutes => new DistributedLockAcquireOptions { TimeUntilExpires = TimeSpan.FromMinutes(minutes) },
        };

        var result = await provider.TryAcquireAsync(resource, options, AbortToken);

        result.Should().NotBeNull();

        if (requestedMinutes is null)
        {
            provider.DefaultTimeUntilExpires.Should().Be(TimeSpan.FromMinutes(20));
        }

        var expiration = await provider.GetExpirationAsync(resource, AbortToken);

        if (expectedExpirationMinutes.HasValue)
        {
            expiration.Should().NotBeNull();
            expiration!
                .Value.Should()
                .BeCloseTo(TimeSpan.FromMinutes(expectedExpirationMinutes.Value), TimeSpan.FromSeconds(1));
        }
        else
        {
            expiration.Should().BeNull();
        }
    }

    [Theory]
    [InlineData(true, "*Maximum waiters per resource*")]
    [InlineData(false, "*Maximum concurrent waiting resources*")]
    public async Task should_throw_when_waiter_guardrail_exceeded(bool sameResource, string expectedMessage)
    {
        var options = sameResource
            ? new DistributedLockOptions { MaxWaitersPerResource = 2 }
            : new DistributedLockOptions { MaxConcurrentWaitingResources = 2 };
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var provider = _CreateProvider(options, timeProvider: timeProvider);
        var acquireTimeout = TimeSpan.FromSeconds(30);
        string[] resources = sameResource
            ? ["resource1", "resource1", "resource1"]
            : ["resource1", "resource2", "resource3"];

        foreach (var resource in resources.Distinct(StringComparer.Ordinal))
        {
            await _storage.InsertAsync(
                options.KeyPrefix + resource,
                "lock-" + resource,
                TimeSpan.FromMinutes(5),
                AbortToken
            );
        }

        using var cts = new CancellationTokenSource();
        var waiterToken = cts.Token;
        List<Task<IDistributedLease?>> waiters = [];
        try
        {
            // Start 2 waiters; each is registered once it arms its retry backoff.
            for (var i = 0; i < 2; i++)
            {
                waiters.Add(
                    provider.TryAcquireAsync(
                        resources[i],
                        new DistributedLockAcquireOptions { AcquireTimeout = acquireTimeout },
                        waiterToken
                    )
                );
                await timeProvider.WaitForTimerAsync(dueTime => dueTime < acquireTimeout, AbortToken);
            }

            var act = async () =>
                await provider
                    .TryAcquireAsync(
                        resources[2],
                        new DistributedLockAcquireOptions { AcquireTimeout = acquireTimeout },
                        waiterToken
                    )
                    .Bounded();

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(expectedMessage);
        }
        finally
        {
            await cts.CancelAsync();

            try
            {
                await Task.WhenAll(waiters);
            }
            catch (OperationCanceledException)
            {
                // Expected as cancelled waiters drain before cts is disposed.
            }
        }
    }

    #region TimeSpan.Zero Safety Deadline Regression Tests

    // Coverage for issue #297 and PR #284 F#2: TryAcquireAsync(AcquireTimeout = TimeSpan.Zero) must bound
    // the single storage attempt by an internal safety deadline so a stalled store cannot hang indefinitely.

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_bound_hanging_try_once_with_safety_deadline_log_metric_and_cleanup(bool useCallerToken)
    {
        var storage = _CreateHangingStorage();
        List<int> captured = [];
        var logger = new DistributedLockTestSupport.CapturingLogger<DistributedLock>(captured);
        using var meterListener = new MeterListener();
        var failedReasons = DistributedLockTestSupport.CaptureFailedReasons(meterListener, "headless.lock.failed");
        var provider = _CreateProvider(storage: storage, logger: logger);
        var resource = _NewResource();
        using var callerCts = new CancellationTokenSource();

        var acquireTask = provider.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            useCallerToken ? callerCts.Token : CancellationToken.None
        );

        _timeProvider.Advance(TimeSpan.FromSeconds(_SafetyDeadlineSeconds + 1));
        await DistributedLockTestSupport.WaitUntilAsync(() => acquireTask.IsCompleted, AbortToken);

        acquireTask.IsCompleted.Should().BeTrue("safety deadline must bound the storage call");
        (await acquireTask.Bounded()).Should().BeNull();

        if (useCallerToken)
        {
            callerCts
                .IsCancellationRequested.Should()
                .BeFalse("safety deadline must fire before the caller's much-later deadline");
        }

        captured.Should().Contain(_SafetyDeadlineFiredEventId);
        captured.Should().NotContain(_FailedToAcquireLockAfterEventId);
        failedReasons.Should().Contain(DistributedLockMetrics.ReasonStalled);
        await _AssertOrphanCleanupAsync(storage, resource);
    }

    [Fact]
    public async Task should_log_contention_at_debug_and_tag_metric_contended_when_try_once_finds_resource_held()
    {
        var storage = _CreateStorageWithInsert(_ => ValueTask.FromResult(DistributedLockAcquireResult.Failed));
        var logger = new LevelCapturingLogger<DistributedLock>();
        using var meterListener = new MeterListener();
        var failedReasons = DistributedLockTestSupport.CaptureFailedReasons(meterListener, "headless.lock.failed");
        var provider = _CreateProvider(storage: storage, logger: logger);

        var result = await provider.TryAcquireAsync(
            _NewResource(),
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            CancellationToken.None
        );

        result.Should().BeNull();
        logger.Entries.Should().Contain((DistributedLockTestSupport.FailedToAcquireLockEventId, LogLevel.Debug));
        logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
        failedReasons.Should().Contain(DistributedLockMetrics.ReasonContended);
    }

    [Fact]
    public async Task should_log_failed_to_acquire_at_warning_when_try_once_storage_call_throws()
    {
        var storage = _CreateStorageWithInsert(_ =>
            ValueTask.FromException<DistributedLockAcquireResult>(new TimeoutException("store unreachable"))
        );
        var logger = new LevelCapturingLogger<DistributedLock>();
        var provider = _CreateProvider(storage: storage, logger: logger);

        var result = await provider.TryAcquireAsync(
            _NewResource(),
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            CancellationToken.None
        );

        result.Should().BeNull();
        logger.Entries.Should().Contain((_FailedToAcquireLockAfterEventId, LogLevel.Warning));
        logger.Entries.Should().NotContain(e => e.EventId == DistributedLockTestSupport.FailedToAcquireLockEventId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_throw_operation_canceled_and_cleanup_orphan_lock_when_cancelled_mid_insert(bool tryOnce)
    {
        var resource = _NewResource();
        using var callerCts = new CancellationTokenSource();
        var storage = _CreateStorageWithInsert(_ =>
        {
            callerCts.Cancel();
            return ValueTask.FromException<DistributedLockAcquireResult>(
                new OperationCanceledException(callerCts.Token)
            );
        });
        var provider = _CreateProvider(storage: storage);
        var options = tryOnce ? new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero } : null;

        var act = async () => await provider.TryAcquireAsync(resource, options, callerCts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await _AssertOrphanCleanupAsync(storage, resource);
    }

    [Fact]
    public async Task should_call_storage_exactly_once_when_acquire_timeout_is_zero_and_resource_is_held()
    {
        var callCount = 0;
        var storage = _CreateStorageWithInsert(_ =>
        {
            Interlocked.Increment(ref callCount);
            return ValueTask.FromResult(DistributedLockAcquireResult.Failed);
        });
        var provider = _CreateProvider(storage: storage);

        var result = await provider.TryAcquireAsync(
            _NewResource(),
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );

        result.Should().BeNull();
        callCount.Should().Be(1);

        _timeProvider.Advance(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 50; i++)
        {
            await Task.Yield();
        }

        callCount.Should().Be(1, "Zero-path must not enter the retry/backoff loop");
    }

    #endregion

    #endregion

    #region ReleaseAsync & RenewAsync Tests

    [Theory]
    [InlineData(true, null, "lock-id", "resource")]
    [InlineData(true, "resource", null, "leaseId")]
    [InlineData(false, null, "lock-id", "resource")]
    [InlineData(false, "resource", null, "leaseId")]
    public async Task should_throw_when_release_or_renew_argument_is_null(
        bool isRelease,
        string? resource,
        string? leaseId,
        string expectedParam
    )
    {
        var provider = _CreateProvider();

        Func<Task> act = isRelease
            ? () => provider.ReleaseAsync(resource!, leaseId!, AbortToken)
            : async () => _ = await provider.RenewAsync(resource!, leaseId!, cancellationToken: AbortToken);

        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName(expectedParam);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_release_lock_and_announce_when_signal_configured(bool useSilentSignal)
    {
        var provider = _CreateProvider(useSilentSignal: useSilentSignal);
        var resource = _NewResource();
        var acquiredLock = await provider.TryAcquireAsync(resource, cancellationToken: AbortToken);
        acquiredLock.Should().NotBeNull();

        await provider.ReleaseAsync(resource, acquiredLock!.LeaseId, AbortToken);

        (await provider.IsLockedAsync(resource, AbortToken)).Should().BeFalse();

        if (!useSilentSignal)
        {
            _releaseSignal.Received(1).Announce(resource, acquiredLock.LeaseId);
        }
    }

    [Fact]
    public async Task should_retry_release_on_transient_error_without_advancing_the_app_clock()
    {
        var storage = Substitute.For<IDistributedLockStorage>();
        var callCount = 0;
        storage
            .RemoveIfEqualAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callCount++;
                return callCount < 3 ? throw new TimeoutException("Transient error") : ValueTask.FromResult(true);
            });
        var provider = _CreateProvider(storage: storage);

        await provider.ReleaseAsync("resource", "lock-id", AbortToken).Bounded();

        callCount.Should().Be(3);
    }

    [Fact]
    public async Task should_retry_a_query_on_transient_error_without_advancing_the_app_clock()
    {
        var storage = Substitute.For<IDistributedLockStorage>();
        var callCount = 0;
        storage
            .ExistsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callCount++;
                return callCount < 2 ? throw new TimeoutException("Transient error") : ValueTask.FromResult(true);
            });
        var provider = _CreateProvider(storage: storage);

        var isLocked = await provider.IsLockedAsync("resource", AbortToken).Bounded();

        isLocked.Should().BeTrue();
        callCount.Should().Be(2);
    }

    [Fact]
    public async Task should_keep_monitor_registered_when_release_fails()
    {
        var storage = _CreateStorageWithInsert(_ =>
            ValueTask.FromResult(
                new DistributedLockAcquireResult(Acquired: true, FencingToken: new LockFencingToken(1))
            )
        );
        storage
            .RemoveIfEqualAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<bool>>(_ => throw new InvalidOperationException("release failed"));
        var provider = _CreateProvider(storage: storage);
        var resource = _NewResource();
        var handle = await provider.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                Monitoring = LockMonitoringMode.Monitor,
                ReleaseOnDispose = false,
            },
            AbortToken
        );
        handle.Should().NotBeNull();

        var act = async () => await provider.ReleaseAsync(resource, handle!.LeaseId, AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
        provider.GetActiveMonitorCount(resource).Should().Be(1);

        await handle!.DisposeAsync();
    }

    [Fact]
    public async Task should_release_and_log_when_the_release_signal_throws()
    {
        var logger = new LevelCapturingLogger<DistributedLock>();
        var releaseSignal = Substitute.For<IDistributedLockReleaseSignal>();
        releaseSignal
            .When(x => x.Announce(Arg.Any<string>(), Arg.Any<string>()))
            .Do(_ => throw new InvalidOperationException("broker unavailable"));
        var provider = _CreateProvider(logger: logger, releaseSignal: releaseSignal);
        var resource = _NewResource();
        var acquiredLock = await provider.TryAcquireAsync(resource, cancellationToken: AbortToken);
        acquiredLock.Should().NotBeNull();

        var act = async () => await provider.ReleaseAsync(resource, acquiredLock!.LeaseId, AbortToken);

        await act.Should().NotThrowAsync();
        (await provider.IsLockedAsync(resource, AbortToken)).Should().BeFalse();
        releaseSignal.Received(1).Announce(resource, acquiredLock!.LeaseId);
        logger
            .Entries.Should()
            .Contain((DistributedLockTestSupport.ReleaseSignalAnnounceFailedEventId, LogLevel.Warning));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_respect_notify_waiters_on_release_for_try_once_lease(bool notifyWaitersOnRelease)
    {
        var provider = _CreateProvider();
        var resource = _NewResource();
        var acquiredLock = await provider.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions
            {
                AcquireTimeout = TimeSpan.Zero,
                NotifyWaitersOnRelease = notifyWaitersOnRelease,
            },
            AbortToken
        );
        acquiredLock.Should().NotBeNull();

        await acquiredLock!.DisposeAsync();

        (await provider.IsLockedAsync(resource, AbortToken)).Should().BeFalse();

        if (notifyWaitersOnRelease)
        {
            _releaseSignal.Received(1).Announce(resource, acquiredLock.LeaseId);
        }
        else
        {
            _releaseSignal.DidNotReceiveWithAnyArgs().Announce(default!, default!);
        }
    }

    [Fact]
    public async Task should_reject_skipping_the_wake_up_when_the_acquirer_waits()
    {
        var provider = _CreateProvider();
        var options = new DistributedLockAcquireOptions
        {
            AcquireTimeout = TimeSpan.FromSeconds(1),
            NotifyWaitersOnRelease = false,
        };

        var act = async () => await provider.TryAcquireAsync(_NewResource(), options, AbortToken);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*NotifyWaitersOnRelease*");
    }

    [Fact]
    public async Task should_return_without_announcing_when_release_exceeds_dispose_timeout()
    {
        var storage = Substitute.For<IDistributedLockStorage>();
        storage
            .RemoveIfEqualAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<bool>(new TaskCompletionSource<bool>().Task));
        var provider = _CreateProvider(
            new DistributedLockOptions { DisposeTimeout = TimeSpan.FromSeconds(5) },
            storage
        );

        var releaseTask = provider.ReleaseAsync("resource", "lock-id", AbortToken);

        for (var i = 0; i < 10; i++)
        {
            await Task.Yield();
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
        }

        var act = async () => await releaseTask.Bounded();

        await act.Should().NotThrowAsync();
        _releaseSignal.DidNotReceiveWithAnyArgs().Announce(default!, default!);
    }

    [Fact]
    public async Task should_observe_abandoned_release_task_fault_after_dispose_timeout()
    {
        // given
        var releaseTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var storage = Substitute.For<IDistributedLockStorage>();
        storage
            .RemoveIfEqualAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<bool>(releaseTcs.Task));
        List<int> captured = [];
        var provider = _CreateProvider(
            new DistributedLockOptions { DisposeTimeout = TimeSpan.FromSeconds(5) },
            storage,
            logger: new DistributedLockTestSupport.CapturingLogger<DistributedLock>(captured)
        );

        // when
        var releaseTask = provider.ReleaseAsync("resource", "lock-id", AbortToken);
        for (var i = 0; i < 10; i++)
        {
            await Task.Yield();
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
        }

        await releaseTask.Bounded();
        releaseTcs.SetException(new InvalidOperationException("late fault"));

        // then — abandoned release task fault is observed and logged as BestEffortLockCleanupFailed (EventId 15)
        await DistributedLockTestSupport.DrainUntilAsync(() => captured.Contains(15), AbortToken);
        captured.Should().Contain(15);
    }

    [Fact]
    public async Task should_not_record_contended_failure_metric_when_cancelled_during_backoff_wait()
    {
        // given
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var provider = _CreateProvider(timeProvider: timeProvider);
        var resource = _NewResource();
        await using var held = await provider.AcquireAsync(resource, cancellationToken: AbortToken);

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
                && string.Equals(instrument.Name, "headless.lock.failed", StringComparison.Ordinal)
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
                        && string.Equals(tag.Key, "headless.lock.reason", StringComparison.Ordinal)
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

        // when — waiter blocks on backoff timer, then caller cancels
        var acquireTask = provider.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = acquireTimeout },
            cts.Token
        );
        await timeProvider.WaitForTimerAsync(dueTime => dueTime < acquireTimeout, AbortToken);
        await cts.CancelAsync();

        // then — throws OperationCanceledException without incrementing contended failure counter
        await FluentActions.Awaiting(() => acquireTask.Bounded()).Should().ThrowAsync<OperationCanceledException>();
        failedReasons.Should().BeEmpty();
    }

    [Fact]
    public async Task should_retry_transient_failure_on_expiration_read_in_get_lock_info()
    {
        // given
        var storage = Substitute.For<IDistributedLockStorage>();
        storage
            .GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<string?>("lease-1"));
        var attempts = 0;
        storage
            .GetExpirationAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    return ValueTask.FromException<TimeSpan?>(new IOException("transient"));
                }

                return ValueTask.FromResult<TimeSpan?>(TimeSpan.FromMinutes(5));
            });

        var provider = _CreateProvider(storage: storage);

        // when
        var info = await provider.GetLockInfoAsync("resource", AbortToken);

        // then
        attempts.Should().Be(2);
        info.Should().NotBeNull();
        info!.TimeToLive.Should().Be(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task should_reject_non_portable_resource_names()
    {
        // given
        var provider = _CreateProvider();

        // when / then
        await FluentActions
            .Awaiting(() => provider.TryAcquireAsync("orders:1 ", cancellationToken: AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");
        await FluentActions
            .Awaiting(() => provider.IsLockedAsync(" orders:1", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");
        await FluentActions
            .Awaiting(() => provider.GetLockInfoAsync("orders\01", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");
    }

    [Fact]
    public void should_have_unique_logger_message_event_ids_across_assembly()
    {
        // given
        var eventIds = typeof(DistributedLock)
            .Assembly.GetTypes()
            .SelectMany(static type =>
                type.GetMethods(
                    System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.Static
                )
            )
            .SelectMany(static method =>
                method
                    .GetCustomAttributes(typeof(LoggerMessageAttribute), inherit: false)
                    .Cast<LoggerMessageAttribute>()
                    .Select(attr => (attr.EventId, Method: $"{method.DeclaringType!.Name}.{method.Name}"))
            )
            .ToList();

        // then
        var duplicates = eventIds.GroupBy(static x => x.EventId).Where(static g => g.Skip(1).Any()).ToList();
        duplicates.Should().BeEmpty();
    }

    [Fact]
    public async Task should_acquire_waiting_lock_with_polling_when_no_release_transport_is_configured()
    {
        var provider = _CreateProvider();
        var resource = _NewResource();
        await using var existing = await provider.AcquireAsync(resource, cancellationToken: AbortToken);
        var acquireTimeout = TimeSpan.FromSeconds(30);
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var waiter = _CreateProvider(useSilentSignal: true, timeProvider: timeProvider);

        var acquireTask = waiter.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = acquireTimeout },
            AbortToken
        );
        await timeProvider.WaitForTimerAsync(dueTime => dueTime < acquireTimeout, AbortToken);
        await existing.ReleaseAsync();

        for (var i = 0; i < 20 && !acquireTask.IsCompleted; i++)
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(500));
            await Task.Yield();
        }

        var acquiredLock = await acquireTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        acquiredLock.Should().NotBeNull();
        acquiredLock!.Resource.Should().Be(resource);
    }

    [Fact]
    public void should_log_once_when_the_default_signal_reaches_no_other_host()
    {
        List<int> captured = [];
        var logger = new DistributedLockTestSupport.CapturingLogger<LocalDistributedLockReleaseSignal>(captured);
        using var serviceProvider = new ServiceCollection().BuildServiceProvider();

        _ = new LocalDistributedLockReleaseSignal(serviceProvider, logger);

        captured.Should().ContainSingle().Which.Should().Be(16);
    }

    [Fact]
    public void should_hand_each_release_to_every_local_listener_when_the_default_signal_announces()
    {
        var first = Substitute.For<IDistributedLockReleaseListener>();
        var second = Substitute.For<IDistributedLockReleaseListener>();
        var services = new ServiceCollection();
        services.AddSingleton(first);
        services.AddSingleton(second);
        using var serviceProvider = services.BuildServiceProvider();
        var signal = new LocalDistributedLockReleaseSignal(serviceProvider, logger: null);

        signal.Announce("resource", "lease");

        first.Received(1).OnReleased("resource", "lease");
        second.Received(1).OnReleased("resource", "lease");
    }

    [Fact]
    public async Task should_renew_lock_and_extend_expiration_if_held()
    {
        var provider = _CreateProvider();
        var resource = _NewResource();
        var acquiredLock = await provider.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { TimeUntilExpires = TimeSpan.FromMinutes(5) },
            AbortToken
        );
        acquiredLock.Should().NotBeNull();
        var expirationBefore = await provider.GetExpirationAsync(resource, AbortToken);

        var result = await provider.RenewAsync(
            resource,
            acquiredLock!.LeaseId,
            timeUntilExpires: TimeSpan.FromMinutes(30),
            cancellationToken: AbortToken
        );

        result.Should().BeTrue();
        var expirationAfter = await provider.GetExpirationAsync(resource, AbortToken);
        expirationAfter.Should().NotBeNull();
        expirationAfter!.Value.Should().BeGreaterThan(expirationBefore!.Value);
    }

    [Fact]
    public async Task should_return_false_if_lock_not_held()
    {
        var provider = _CreateProvider();

        var result = await provider.RenewAsync(
            _NewResource(),
            "non-existent-lock-id",
            timeUntilExpires: TimeSpan.FromMinutes(10),
            cancellationToken: AbortToken
        );

        result.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_release_own_write_and_retry_when_insert_faults_after_committing(bool infiniteTtl)
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var fault = new FaultingLockStorage(new InMemoryDistributedLockStorage(timeProvider));
        var provider = _CreateProvider(storage: fault.Storage, timeProvider: timeProvider);
        var resource = _NewResource();

        var acquireTask = provider.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions
            {
                AcquireTimeout = TimeSpan.FromSeconds(30),
                TimeUntilExpires = infiniteTtl ? Timeout.InfiniteTimeSpan : null,
            },
            AbortToken
        );

        // Fire only the first retry delay: a colliding retry would wait for a second delay that never comes.
        var retryDelay = await timeProvider.WaitForTimerAsync(dueTime => dueTime < TimeSpan.FromSeconds(1), AbortToken);
        timeProvider.Advance(retryDelay);

        var result = await acquireTask.Bounded();

        result.Should().NotBeNull();
        result!.LeaseId.Should().Be(fault.FirstLeaseId);
        fault.InsertCalls.Should().Be(2);
        await _AssertOrphanCleanupAsync(fault.Storage, resource, expectedLeaseId: fault.FirstLeaseId);
    }

    [Fact]
    public async Task should_release_own_write_when_insert_faults_after_committing_and_acquire_timeout_is_zero()
    {
        var fault = new FaultingLockStorage(_storage);
        var provider = _CreateProvider(storage: fault.Storage);
        var resource = _NewResource();
        var options = new DistributedLockAcquireOptions
        {
            AcquireTimeout = TimeSpan.Zero,
            TimeUntilExpires = Timeout.InfiniteTimeSpan,
        };

        var first = await provider.TryAcquireAsync(resource, options, AbortToken);

        first.Should().BeNull();
        await _AssertOrphanCleanupAsync(fault.Storage, resource, expectedLeaseId: fault.FirstLeaseId);

        (await provider.TryAcquireAsync(resource, options, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_release_own_write_on_exit_when_cleanup_also_faults_during_outage()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var fault = new FaultingLockStorage(new InMemoryDistributedLockStorage(timeProvider), failFirstRemove: true);
        var provider = _CreateProvider(storage: fault.Storage, timeProvider: timeProvider);
        var resource = _NewResource();
        var acquireTimeout = TimeSpan.FromSeconds(2);

        var acquireTask = provider.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions
            {
                AcquireTimeout = acquireTimeout,
                TimeUntilExpires = Timeout.InfiniteTimeSpan,
            },
            AbortToken
        );

        await timeProvider.WaitForTimerAsync(dueTime => dueTime < TimeSpan.FromSeconds(1), AbortToken);
        timeProvider.Advance(acquireTimeout);

        var result = await acquireTask.Bounded();

        result.Should().BeNull();
        await _AssertOrphanCleanupAsync(fault.Storage, resource, expectedCalls: 2, expectedLeaseId: fault.FirstLeaseId);

        var later = await provider.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );
        later.Should().NotBeNull();
    }

    /// <summary>
    /// Writes through to a real storage, then throws on the first insert, reproducing a backend whose reply is lost
    /// after the write committed.
    /// </summary>
    private sealed class FaultingLockStorage
    {
        private int _insertCalls;
        private int _removeCalls;

        public FaultingLockStorage(InMemoryDistributedLockStorage inner, bool failFirstRemove = false)
        {
            Storage
                .InsertAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                    _InsertAsync(
                        inner,
                        ci.ArgAt<string>(0),
                        ci.ArgAt<string>(1),
                        ci.ArgAt<TimeSpan?>(2),
                        ci.ArgAt<CancellationToken>(3)
                    )
                );

            Storage
                .RemoveIfEqualAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                    failFirstRemove && Interlocked.Increment(ref _removeCalls) == 1
                        ? ValueTask.FromException<bool>(new TimeoutException("Storage still unreachable."))
                        : inner.RemoveIfEqualAsync(
                            ci.ArgAt<string>(0),
                            ci.ArgAt<string>(1),
                            ci.ArgAt<CancellationToken>(2)
                        )
                );
        }

        public IDistributedLockStorage Storage { get; } = Substitute.For<IDistributedLockStorage>();

        public string? FirstLeaseId { get; private set; }

        public int InsertCalls => Volatile.Read(ref _insertCalls);

        private async ValueTask<DistributedLockAcquireResult> _InsertAsync(
            InMemoryDistributedLockStorage inner,
            string key,
            string leaseId,
            TimeSpan? ttl,
            CancellationToken cancellationToken
        )
        {
            var result = await inner.InsertAsync(key, leaseId, ttl, cancellationToken);

            if (Interlocked.Increment(ref _insertCalls) == 1)
            {
                FirstLeaseId = leaseId;
                throw new TimeoutException("Reply lost after the write committed.");
            }

            return result;
        }
    }

    #endregion

    #region Observability Tests

    [Fact]
    public async Task should_report_unlocked_and_empty_observability_state_when_no_locks_held()
    {
        var provider = _CreateProvider();
        var resource = _NewResource();

        (await provider.IsLockedAsync(resource, AbortToken)).Should().BeFalse();
        (await provider.GetExpirationAsync(resource, AbortToken)).Should().BeNull();
        (await provider.GetLockInfoAsync(resource, AbortToken)).Should().BeNull();
        (await provider.GetActiveLocksCountAsync(AbortToken)).Should().Be(0);
        (await provider.ListActiveLocksAsync(AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_expiration_and_lock_info_for_locked_resource()
    {
        var provider = _CreateProvider();
        var resource = _NewResource();
        var ttl = TimeSpan.FromMinutes(10);
        var acquiredLock = await provider.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { TimeUntilExpires = ttl },
            AbortToken
        );

        var expiration = await provider.GetExpirationAsync(resource, AbortToken);
        var lockInfo = await provider.GetLockInfoAsync(resource, AbortToken);

        expiration.Should().NotBeNull();
        expiration!.Value.Should().BeCloseTo(ttl, TimeSpan.FromSeconds(1));
        lockInfo.Should().NotBeNull();
        lockInfo!.Resource.Should().Be(resource);
        lockInfo.LeaseId.Should().Be(acquiredLock!.LeaseId);
        lockInfo.TimeToLive.Should().NotBeNull();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public async Task should_list_and_count_active_locks(int lockCount)
    {
        var provider = _CreateProvider();
        string[] resources = [.. Enumerable.Range(0, lockCount).Select(i => $"res-{i}-{_NewResource()}")];

        foreach (var resource in resources)
        {
            await provider.TryAcquireAsync(resource, cancellationToken: AbortToken);
        }

        var activeLocks = await provider.ListActiveLocksAsync(AbortToken);
        var activeCount = await provider.GetActiveLocksCountAsync(AbortToken);

        activeLocks.Should().HaveCount(lockCount);
        activeLocks.Select(l => l.Resource).Should().BeEquivalentTo(resources);
        activeCount.Should().Be(lockCount);
    }

    #endregion

    private sealed class FencedProtectedResource
    {
        private LockFencingToken? _lastSeenFence;

        public bool TryWrite(LockFencingToken? fencingToken)
        {
            if (fencingToken is not { } token || token < _lastSeenFence)
            {
                return false;
            }

            _lastSeenFence = token;
            return true;
        }
    }
}
