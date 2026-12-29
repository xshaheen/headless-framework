// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Threading.RateLimiting;
using Headless.Primitives;
using Headless.RateLimiting;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class PartitionedAttemptRateLimiterTests : TestBase
{
    private static readonly AttemptQuota _Quota = new(5, TimeSpan.FromMinutes(1));

    [Fact]
    public async Task should_defer_sync_attempt_admit_when_allowed_and_surface_retry_after_when_rejected()
    {
        var limiter = Substitute.For<IAttemptLimiter>();
        limiter
            .AcquireAsync("http:api", "user-1", _Quota, Arg.Any<CancellationToken>())
            .Returns(
                new AttemptResult("http:api", count: 1, limit: 5, retryAfter: TimeSpan.FromMinutes(1)),
                new AttemptResult("http:api", count: 6, limit: 5, retryAfter: TimeSpan.FromSeconds(17))
            );

        await using var partitioned = new PartitionedAttemptRateLimiter<string>(
            limiter,
            subject => new AttemptPartition("http:api", subject, _Quota)
        );

        partitioned.GetStatistics("user-1").Should().BeNull();

        using var syncLease = partitioned.AttemptAcquire("user-1");
        syncLease.IsAcquired.Should().BeFalse();
        syncLease.MetadataNames.Should().BeEmpty();
        syncLease.TryGetMetadata(MetadataName.RetryAfter, out _).Should().BeFalse();
        syncLease.TryGetMetadata(RateLimitMetadataNames.Limit, out _).Should().BeFalse();
        syncLease.TryGetMetadata(RateLimitMetadataNames.Window, out _).Should().BeFalse();

        using var allowed = await partitioned.AcquireAsync("user-1", cancellationToken: AbortToken);
        allowed.IsAcquired.Should().BeTrue();
        allowed.MetadataNames.Should().BeEmpty();
        allowed.TryGetMetadata(RateLimitMetadataNames.Limit, out _).Should().BeFalse();

        using var rejected = await partitioned.AcquireAsync("user-1", cancellationToken: AbortToken);
        rejected.IsAcquired.Should().BeFalse();
        rejected
            .MetadataNames.Should()
            .BeEquivalentTo([
                MetadataName.RetryAfter.Name,
                RateLimitMetadataNames.Limit,
                RateLimitMetadataNames.Window,
            ]);
        rejected.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter).Should().BeTrue();
        retryAfter.Should().Be(TimeSpan.FromSeconds(17));
        rejected
            .TryGetMetadata(MetadataName.Create<int>(RateLimitMetadataNames.Limit), out var limit)
            .Should()
            .BeTrue();
        limit.Should().Be(5);
        rejected
            .TryGetMetadata(MetadataName.Create<TimeSpan>(RateLimitMetadataNames.Window), out var window)
            .Should()
            .BeTrue();
        window.Should().Be(TimeSpan.FromMinutes(1));
        rejected.TryGetMetadata(MetadataName.ReasonPhrase, out _).Should().BeFalse();
    }

    [Fact]
    public async Task should_admit_without_calling_store_when_partition_selector_returns_null()
    {
        var limiter = Substitute.For<IAttemptLimiter>();
        await using var partitioned = new PartitionedAttemptRateLimiter<string>(limiter, static _ => null);

        using var lease = await partitioned.AcquireAsync("health", cancellationToken: AbortToken);

        lease.IsAcquired.Should().BeTrue();
        await limiter
            .DidNotReceiveWithAnyArgs()
            .AcquireAsync(default!, default!, default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_fail_closed_by_default_on_store_error_and_timeout()
    {
        var limiter = Substitute.For<IAttemptLimiter>();
        limiter
            .AcquireAsync("otp", "user-1", _Quota, Arg.Any<CancellationToken>())
            .Returns<ValueTask<AttemptResult>>(_ =>
                throw new AttemptLimiterUnavailableException("otp", new InvalidOperationException("redis down"))
            );

        await using var errorLimiter = new PartitionedAttemptRateLimiter<string>(
            limiter,
            subject => new AttemptPartition("otp", subject, _Quota)
        );

        var errorAct = async () => await errorLimiter.AcquireAsync("user-1", cancellationToken: AbortToken);
        var errorEx = await errorAct.Should().ThrowAsync<AttemptLimiterUnavailableException>();
        errorEx.Which.Purpose.Should().Be("otp");
        errorEx
            .Which.InnerException.Should()
            .BeOfType<InvalidOperationException>()
            .Which.Message.Should()
            .Be("redis down");

        var slow = new TaskCompletionSource<AttemptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowLimiter = Substitute.For<IAttemptLimiter>();
        slowLimiter
            .AcquireAsync("otp", "user-1", _Quota, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<AttemptResult>(slow.Task));

        await using var timeoutLimiter = new PartitionedAttemptRateLimiter<string>(
            slowLimiter,
            subject => new AttemptPartition("otp", subject, _Quota),
            new PartitionedAttemptRateLimiterOptions { StoreTimeout = TimeSpan.FromMilliseconds(20) }
        );

        var timeoutAct = async () => await timeoutLimiter.AcquireAsync("user-1", cancellationToken: AbortToken);
        var timeoutEx = await timeoutAct.Should().ThrowAsync<AttemptLimiterUnavailableException>();
        timeoutEx.Which.Purpose.Should().Be("otp");
        timeoutEx.Which.InnerException.Should().BeOfType<TimeoutException>();

        // Faulting the abandoned task later is observed cleanly.
        slow.SetException(new InvalidOperationException("late fault"));
    }

    [Fact]
    public async Task should_fail_open_on_store_error_and_timeout_logging_only_non_pii_purpose()
    {
        using var logs = new RecordingLoggerProvider();
        var observed = new List<AttemptStoreFailureContext>();
        var limiter = Substitute.For<IAttemptLimiter>();
        limiter
            .AcquireAsync("http:public", "secret-subject-123", _Quota, Arg.Any<CancellationToken>())
            .Returns<ValueTask<AttemptResult>>(_ =>
                throw new AttemptLimiterUnavailableException("http:public", new InvalidOperationException("redis down"))
            );

        await using var errorLimiter = new PartitionedAttemptRateLimiter<string>(
            limiter,
            subject => new AttemptPartition("http:public", subject, _Quota),
            new PartitionedAttemptRateLimiterOptions
            {
                StoreFailureBehavior = AttemptStoreFailureBehavior.FailOpen,
                OnStoreUnavailable = observed.Add,
            },
            logs.CreateLogger<PartitionedAttemptRateLimiter<string>>()
        );

        using var lease1 = await errorLimiter.AcquireAsync("secret-subject-123", cancellationToken: AbortToken);
        lease1.IsAcquired.Should().BeTrue();

        var slow = new TaskCompletionSource<AttemptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowLimiter = Substitute.For<IAttemptLimiter>();
        slowLimiter
            .AcquireAsync("http:public", "secret-subject-123", _Quota, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<AttemptResult>(slow.Task));

        await using var timeoutLimiter = new PartitionedAttemptRateLimiter<string>(
            slowLimiter,
            subject => new AttemptPartition("http:public", subject, _Quota),
            new PartitionedAttemptRateLimiterOptions
            {
                StoreFailureBehavior = AttemptStoreFailureBehavior.FailOpen,
                StoreTimeout = TimeSpan.FromMilliseconds(20),
                OnStoreUnavailable = observed.Add,
            },
            logs.CreateLogger<PartitionedAttemptRateLimiter<string>>()
        );

        using var lease2 = await timeoutLimiter.AcquireAsync("secret-subject-123", cancellationToken: AbortToken);
        lease2.IsAcquired.Should().BeTrue();

        observed.Should().HaveCount(2);
        observed[0].IsTimeout.Should().BeFalse();
        observed[0].Purpose.Should().Be("http:public");
        observed[1].IsTimeout.Should().BeTrue();
        observed[1].Purpose.Should().Be("http:public");

        logs.Entries.Should().HaveCount(2);
        logs.Entries.Should().OnlyContain(static e => e.Level == LogLevel.Warning);
        logs.Entries.Select(static e => e.Message)
            .Should()
            .NotContain(static m => m.Contains("secret-subject-123", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_propagate_caller_cancellation_even_in_fail_open_mode()
    {
        using var cts = new CancellationTokenSource();
        var pending = new TaskCompletionSource<AttemptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var limiter = Substitute.For<IAttemptLimiter>();
        limiter
            .AcquireAsync("http:public", "user-1", _Quota, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<AttemptResult>(pending.Task));

        await using var partitioned = new PartitionedAttemptRateLimiter<string>(
            limiter,
            subject => new AttemptPartition("http:public", subject, _Quota),
            new PartitionedAttemptRateLimiterOptions
            {
                StoreFailureBehavior = AttemptStoreFailureBehavior.FailOpen,
                StoreTimeout = TimeSpan.FromSeconds(10),
            }
        );

        await cts.CancelAsync();
        var act = async () => await partitioned.AcquireAsync("user-1", cancellationToken: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void should_reject_invalid_constructor_and_partition_arguments()
    {
        var limiter = Substitute.For<IAttemptLimiter>();

        var nullLimiter = () => new PartitionedAttemptRateLimiter<string>(null!, static _ => null);
        var nullSelector = () => new PartitionedAttemptRateLimiter<string>(limiter, null!);
        var invalidBehavior = () =>
            new PartitionedAttemptRateLimiter<string>(
                limiter,
                static _ => null,
                new PartitionedAttemptRateLimiterOptions { StoreFailureBehavior = (AttemptStoreFailureBehavior)99 }
            );
        var nonPositiveTimeout = () =>
            new PartitionedAttemptRateLimiter<string>(
                limiter,
                static _ => null,
                new PartitionedAttemptRateLimiterOptions { StoreTimeout = TimeSpan.Zero }
            );
        var blankPurpose = () => new AttemptPartition("  ", "sub", _Quota);
        var blankSubject = () => new AttemptPartition("p", "  ", _Quota);
        var nullQuota = () => new AttemptPartition("p", "sub", null!);

        nullLimiter.Should().Throw<ArgumentNullException>();
        nullSelector.Should().Throw<ArgumentNullException>();
        invalidBehavior.Should().Throw<InvalidEnumArgumentException>();
        nonPositiveTimeout.Should().Throw<ArgumentOutOfRangeException>();
        blankPurpose.Should().Throw<ArgumentException>();
        blankSubject.Should().Throw<ArgumentException>();
        nullQuota.Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task should_reject_permit_counts_other_than_one_without_charging_the_store(int permitCount)
    {
        var limiter = Substitute.For<IAttemptLimiter>();
        await using var partitioned = new PartitionedAttemptRateLimiter<string>(
            limiter,
            subject => new AttemptPartition("http:api", subject, _Quota)
        );

        var attempt = () => partitioned.AttemptAcquire("user-1", permitCount);
        var acquire = async () => await partitioned.AcquireAsync("user-1", permitCount, AbortToken);

        attempt.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(permitCount));
        (await acquire.Should().ThrowAsync<ArgumentOutOfRangeException>()).WithParameterName(nameof(permitCount));
        await limiter
            .DidNotReceiveWithAnyArgs()
            .AcquireAsync(default!, default!, default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_log_and_preserve_failure_policy_when_on_store_unavailable_callback_throws()
    {
        using var logs = new RecordingLoggerProvider();
        var limiter = Substitute.For<IAttemptLimiter>();
        var storeFailure = new AttemptLimiterUnavailableException("http:api", new InvalidOperationException("down"));
        limiter
            .AcquireAsync("http:api", "user-1", _Quota, Arg.Any<CancellationToken>())
            .Returns<ValueTask<AttemptResult>>(_ => throw storeFailure);

        // FailOpen: a throwing observational callback must not turn load shedding into a 500 or skip the warning log.
        await using var failOpen = new PartitionedAttemptRateLimiter<string>(
            limiter,
            subject => new AttemptPartition("http:api", subject, _Quota),
            new PartitionedAttemptRateLimiterOptions
            {
                StoreFailureBehavior = AttemptStoreFailureBehavior.FailOpen,
                OnStoreUnavailable = static _ => throw new InvalidOperationException("telemetry sink failed"),
            },
            logs.CreateLogger<PartitionedAttemptRateLimiter<string>>()
        );

        using var openLease = await failOpen.AcquireAsync("user-1", cancellationToken: AbortToken);
        openLease.IsAcquired.Should().BeTrue();

        // FailClosed: a throwing callback must not replace AttemptLimiterUnavailableException.
        await using var failClosed = new PartitionedAttemptRateLimiter<string>(
            limiter,
            subject => new AttemptPartition("http:api", subject, _Quota),
            new PartitionedAttemptRateLimiterOptions
            {
                StoreFailureBehavior = AttemptStoreFailureBehavior.FailClosed,
                OnStoreUnavailable = static _ => throw new InvalidOperationException("telemetry sink failed"),
            },
            logs.CreateLogger<PartitionedAttemptRateLimiter<string>>()
        );

        var closedAct = async () => await failClosed.AcquireAsync("user-1", cancellationToken: AbortToken);
        (await closedAct.Should().ThrowAsync<AttemptLimiterUnavailableException>())
            .Which.Should()
            .BeSameAs(storeFailure);

        // Direct AcquireAsync with AttemptAcquireOptions also preserves FailOpen / FailClosed.
        var directOpen = await limiter.AcquireAsync(
            "http:api",
            "user-1",
            _Quota,
            new AttemptAcquireOptions
            {
                StoreFailureBehavior = AttemptStoreFailureBehavior.FailOpen,
                OnStoreUnavailable = static _ => throw new InvalidOperationException("sink failed"),
            },
            AbortToken
        );
        directOpen.IsAllowed.Should().BeTrue();
        directOpen.IsFailOpen.Should().BeTrue();

        logs.Entries.Where(static e =>
                e.Message.Contains("Attempt rate-limiter counter store failed", StringComparison.Ordinal)
            )
            .Should()
            .HaveCount(2);
    }
}
