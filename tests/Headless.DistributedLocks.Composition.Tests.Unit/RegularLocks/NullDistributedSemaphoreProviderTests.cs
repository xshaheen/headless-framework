// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests.RegularLocks;

public sealed class NullDistributedSemaphoreProviderTests : TestBase
{
    [Fact]
    public void should_expose_injected_time_provider()
    {
        // given
        var timeProvider = new FakeTimeProvider();

        // when
        var provider = new NullDistributedSemaphoreProvider(timeProvider);

        // then
        provider.TimeProvider.Should().BeSameAs(timeProvider);
    }

    [Fact]
    public void should_expose_null_logger_when_none_is_injected()
    {
        // given / when — composite coordination reads Logger off the provider, so it can never be null
        var provider = new NullDistributedSemaphoreProvider(new FakeTimeProvider());

        // then
        provider.Logger.Should().NotBeNull();
    }

    [Fact]
    public async Task should_reject_infinite_time_until_expires()
    {
        // given
        var provider = new NullDistributedSemaphoreProvider(TimeProvider.System);
        var semaphore = provider.CreateSemaphore("test.resource", maxCount: 1);

        // when
        var act = async () =>
            await semaphore.TryAcquireAsync(
                new DistributedLockAcquireOptions { TimeUntilExpires = Timeout.InfiniteTimeSpan }
            );

        // then
        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("options");
    }

    [Fact]
    public void should_validate_arguments_when_create_semaphore()
    {
        // given
        var provider = new NullDistributedSemaphoreProvider(TimeProvider.System);

        // when / then — the sentinel keeps the same argument contract as real providers
        var emptyResource = () => provider.CreateSemaphore("  ", maxCount: 1);
        emptyResource.Should().Throw<ArgumentException>().WithParameterName("resource");

        var zeroCount = () => provider.CreateSemaphore("resource", maxCount: 0);
        zeroCount.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("maxCount");
    }

    [Fact]
    public async Task should_grant_slot_immediately_with_unmonitored_lease()
    {
        // given
        var provider = new NullDistributedSemaphoreProvider(TimeProvider.System);
        var semaphore = provider.CreateSemaphore("test.resource", maxCount: 2);

        // when
        await using var slot = await semaphore.AcquireAsync(cancellationToken: AbortToken);
        var trySlot = await semaphore.TryAcquireAsync(cancellationToken: AbortToken);

        // then — never contends, exposes the semaphore identity, cannot observe loss
        semaphore.Resource.Should().Be("test.resource");
        semaphore.MaxCount.Should().Be(2);
        slot.Resource.Should().Be("test.resource");
        slot.LeaseId.Should().NotBeNullOrEmpty();
        slot.FencingToken.Should().BeNull();
        slot.CanObserveLoss.Should().BeFalse();
        trySlot.Should().NotBeNull();

        await trySlot!.DisposeAsync();
    }

    [Fact]
    public async Task should_succeed_and_increment_renewal_count_when_slot_renew()
    {
        // given
        var provider = new NullDistributedSemaphoreProvider(TimeProvider.System);
        var semaphore = provider.CreateSemaphore("test.resource", maxCount: 1);
        await using var slot = await semaphore.AcquireAsync(cancellationToken: AbortToken);
        slot.RenewalCount.Should().Be(0);

        // when
        var renewed = await slot.RenewAsync(cancellationToken: AbortToken);

        // then
        renewed.Should().BeTrue();
        slot.RenewalCount.Should().Be(1);
    }

    [Fact]
    public async Task should_always_be_zero_when_holder_count()
    {
        // given — the sentinel stores nothing, so observability reads are empty even while held
        var provider = new NullDistributedSemaphoreProvider(TimeProvider.System);
        var semaphore = provider.CreateSemaphore("test.resource", maxCount: 1);
        await using var slot = await semaphore.AcquireAsync(cancellationToken: AbortToken);

        // when
        var count = await provider.GetHolderCountAsync("test.resource", AbortToken);

        // then
        count.Should().Be(0);
    }

    [Fact]
    public async Task should_honor_already_cancelled_token()
    {
        // given
        var provider = new NullDistributedSemaphoreProvider(TimeProvider.System);
        var semaphore = provider.CreateSemaphore("test.resource", maxCount: 1);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // when
        var act = async () => await semaphore.AcquireAsync(cancellationToken: cts.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_validate_constructor_and_acquire_option_bounds()
    {
        // given
        var nullTimeProvider = () => new NullDistributedSemaphoreProvider(null!);
        var provider = new NullDistributedSemaphoreProvider(TimeProvider.System);
        var semaphore = provider.CreateSemaphore("test.resource", maxCount: 1);

        // when / then
        nullTimeProvider.Should().Throw<ArgumentNullException>().WithParameterName("timeProvider");
        var trailingSpace = () => provider.CreateSemaphore("test.resource ", maxCount: 1);
        trailingSpace.Should().Throw<ArgumentException>().WithParameterName("resource");

        await FluentActions
            .Awaiting(() =>
                semaphore.TryAcquireAsync(
                    new DistributedLockAcquireOptions { TimeUntilExpires = TimeSpan.Zero },
                    AbortToken
                )
            )
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions
            .Awaiting(() =>
                semaphore.TryAcquireAsync(
                    new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(-2) },
                    AbortToken
                )
            )
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions
            .Awaiting(() =>
                semaphore.TryAcquireAsync(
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

        // Semaphore slot renewal matches DistributedSemaphoreProvider: rejects zero/negative TTL, accepts infinite.
        await using var slot = await semaphore.AcquireAsync(cancellationToken: AbortToken);
        await FluentActions
            .Awaiting(() => slot.RenewAsync(TimeSpan.Zero, AbortToken))
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>();
        (await slot.RenewAsync(Timeout.InfiniteTimeSpan, AbortToken)).Should().BeTrue();
    }
}
