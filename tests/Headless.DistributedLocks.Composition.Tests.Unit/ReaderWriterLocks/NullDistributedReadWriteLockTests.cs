// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests.ReaderWriterLocks;

public sealed class NullDistributedReadWriteLockTests : TestBase
{
    private readonly FakeTimeProvider _timeProvider = new();

    private NullDistributedReadWriteLock _CreateProvider()
    {
        return new(_timeProvider);
    }

    [Fact]
    public void should_expose_injected_time_provider()
    {
        var provider = _CreateProvider();

        provider.TimeProvider.Should().BeSameAs(_timeProvider);
    }

    [Fact]
    public void should_expose_null_logger_when_none_is_injected()
    {
        // given / when — composite coordination reads Logger off the provider, so it can never be null
        var provider = _CreateProvider();

        // then
        provider.Logger.Should().NotBeNull();
    }

    [Fact]
    public async Task should_acquire_read_lock_immediately()
    {
        // given
        var provider = _CreateProvider();
        var resource = Faker.Random.AlphaNumeric(10);

        // when
        await using var lease = await provider.AcquireReadLockAsync(resource, cancellationToken: AbortToken);

        // then — the null provider never contends and reports no loss-observation capability
        lease.Resource.Should().Be(resource);
        lease.LeaseId.Should().NotBeNullOrEmpty();
        lease.FencingToken.Should().BeNull();
        lease.CanObserveLoss.Should().BeFalse();
        lease.AcquiredAt.Should().Be(_timeProvider.GetUtcNow());
    }

    [Fact]
    public async Task should_acquire_write_lock_immediately()
    {
        // given
        var provider = _CreateProvider();
        var resource = Faker.Random.AlphaNumeric(10);

        // when
        await using var lease = await provider.AcquireWriteLockAsync(resource, cancellationToken: AbortToken);

        // then
        lease.Resource.Should().Be(resource);
        lease.LeaseId.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task should_never_return_null_when_try_acquire()
    {
        // given
        var provider = _CreateProvider();
        var resource = Faker.Random.AlphaNumeric(10);

        // when
        var readLease = await provider.TryAcquireReadLockAsync(resource, cancellationToken: AbortToken);
        var writeLease = await provider.TryAcquireWriteLockAsync(resource, cancellationToken: AbortToken);

        // then
        readLease.Should().NotBeNull();
        writeLease.Should().NotBeNull();

        await readLease!.DisposeAsync();
        await writeLease!.DisposeAsync();
    }

    [Fact]
    public async Task should_report_unlocked_and_zero_readers()
    {
        // given — even while a lease is held, the null provider reports no contention state
        var provider = _CreateProvider();
        var resource = Faker.Random.AlphaNumeric(10);
        await using var lease = await provider.AcquireWriteLockAsync(resource, cancellationToken: AbortToken);

        // when / then
        (await provider.IsReadLockedAsync(resource, AbortToken)).Should().BeFalse();
        (await provider.IsWriteLockedAsync(resource, AbortToken)).Should().BeFalse();
        (await provider.GetReaderCountAsync(resource, AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_succeed_and_increment_renewal_count_when_renew()
    {
        // given
        var provider = _CreateProvider();
        await using var lease = await provider.AcquireReadLockAsync(
            Faker.Random.AlphaNumeric(10),
            cancellationToken: AbortToken
        );
        lease.RenewalCount.Should().Be(0);

        // when
        var renewed = await lease.RenewAsync(cancellationToken: AbortToken);

        // then
        renewed.Should().BeTrue();
        lease.RenewalCount.Should().Be(1);
    }

    [Fact]
    public async Task should_reject_monitoring_with_infinite_lease()
    {
        // given — the same contract as the real providers: lease monitoring needs a finite TTL
        var provider = _CreateProvider();
        var options = new DistributedLockAcquireOptions
        {
            Monitoring = LockMonitoringMode.Monitor,
            TimeUntilExpires = Timeout.InfiniteTimeSpan,
        };

        // when
        var act = async () => await provider.AcquireWriteLockAsync(Faker.Random.AlphaNumeric(10), options, AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("options");
    }

    [Fact]
    public async Task should_honor_already_cancelled_token()
    {
        // given
        var provider = _CreateProvider();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // when
        var act = async () =>
            await provider.AcquireReadLockAsync(Faker.Random.AlphaNumeric(10), cancellationToken: cts.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_validate_constructor_and_method_arguments()
    {
        // given
        var nullTimeProvider = () => new NullDistributedReadWriteLock(null!);
        var provider = _CreateProvider();

        // when / then
        nullTimeProvider.Should().Throw<ArgumentNullException>().WithParameterName("timeProvider");

        await FluentActions
            .Awaiting(() => provider.AcquireReadLockAsync(" ", cancellationToken: AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");
        await FluentActions
            .Awaiting(() => provider.AcquireWriteLockAsync("orders:1 ", cancellationToken: AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");
        await FluentActions
            .Awaiting(() => provider.IsReadLockedAsync(" ", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");
        await FluentActions
            .Awaiting(() => provider.IsWriteLockedAsync(" ", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");
        await FluentActions
            .Awaiting(() => provider.GetReaderCountAsync(" ", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("resource");

        await FluentActions
            .Awaiting(() =>
                provider.TryAcquireReadLockAsync(
                    "resource",
                    new DistributedLockAcquireOptions { TimeUntilExpires = TimeSpan.FromSeconds(-5) },
                    AbortToken
                )
            )
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions
            .Awaiting(() =>
                provider.TryAcquireWriteLockAsync(
                    "resource",
                    new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(-2) },
                    AbortToken
                )
            )
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions
            .Awaiting(() =>
                provider.TryAcquireWriteLockAsync(
                    "resource",
                    new DistributedLockAcquireOptions
                    {
                        AcquireTimeout = TimeSpan.FromSeconds(5),
                        NotifyWaitersOnRelease = false,
                    },
                    AbortToken
                )
            )
            .Should()
            .ThrowAsync<ArgumentException>();
    }
}
