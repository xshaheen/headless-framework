// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Testing.Tests;
using Headless.Tus;
using Microsoft.Extensions.DependencyInjection;
using tusdotnet.Interfaces;

namespace Tests.DistributedLock;

public sealed class DistributedLockTusCleanupGateTests : TestBase
{
    private readonly IDistributedLock _distributedLock = Substitute.For<IDistributedLock>();

    [Fact]
    public async Task should_claim_the_pass_with_a_zero_wait_lease_that_outlives_the_pass()
    {
        // given
        var lease = Substitute.For<IDistributedLease>();
        DistributedLockAcquireOptions? captured = null;
        _distributedLock
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease)
            .AndDoes(call => captured = call.ArgAt<DistributedLockAcquireOptions?>(1));
        var sut = new DistributedLockTusCleanupGate(_distributedLock, "uploads");

        // when
        await using var claim = await sut.TryClaimPassAsync(TimeSpan.FromMinutes(4), AbortToken);

        // then
        claim.Should().NotBeNull();
        await _distributedLock
            .Received(1)
            .TryAcquireAsync(
                "uploads:expired-uploads-cleanup",
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            );
        captured.Should().NotBeNull();
        captured!.AcquireTimeout.Should().Be(TimeSpan.Zero);
        captured.TimeUntilExpires.Should().Be(TimeSpan.FromMinutes(4));
        captured.ReleaseOnDispose.Should().BeFalse();
        await lease.DidNotReceive().ReleaseAsync();
    }

    [Fact]
    public async Task should_not_claim_the_pass_when_another_node_holds_the_lease()
    {
        // given
        _distributedLock
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns((IDistributedLease?)null);
        var sut = new DistributedLockTusCleanupGate(_distributedLock, "uploads");

        // when
        await using var claim = await sut.TryClaimPassAsync(TimeSpan.FromMinutes(4), AbortToken);

        // then
        claim.Should().BeNull();
    }

    [Fact]
    public async Task should_not_abandon_a_connection_scoped_lock_without_releasing_it()
    {
        // given - PostgreSQL and SQL Server locks have no TTL (DefaultTimeUntilExpires == InfiniteTimeSpan)
        var lease = Substitute.For<IDistributedLease>();
        DistributedLockAcquireOptions? captured = null;
        _distributedLock.DefaultTimeUntilExpires.Returns(Timeout.InfiniteTimeSpan);
        _distributedLock
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease)
            .AndDoes(call => captured = call.ArgAt<DistributedLockAcquireOptions?>(1));
        var sut = new DistributedLockTusCleanupGate(_distributedLock, "uploads");

        // when
        var claim = await sut.TryClaimPassAsync(TimeSpan.FromMinutes(4), AbortToken);

        // then - must NOT use ReleaseOnDispose = false on a non-expiring connection-scoped lock;
        // the returned claim holds the lease until the cleanup pass disposes it.
        claim.Should().BeSameAs(lease);
        captured.Should().NotBeNull();
        captured!.AcquireTimeout.Should().Be(TimeSpan.Zero);
        captured.TimeUntilExpires.Should().BeNull();
        captured.ReleaseOnDispose.Should().BeTrue();
        await lease.DidNotReceive().DisposeAsync();

        await claim!.DisposeAsync();
        await lease.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_clamp_hold_window_below_distributed_lock_ttl_limit()
    {
        // given - PeriodicTimer accepts ~49.7-day intervals whose 90% hold window (~44.7 days) exceeds
        // DistributedLockCoreHelpers' int.MaxValue ms (~24.8-day) lease TTL limit
        var lease = Substitute.For<IDistributedLease>();
        DistributedLockAcquireOptions? captured = null;
        _distributedLock
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease)
            .AndDoes(call => captured = call.ArgAt<DistributedLockAcquireOptions?>(1));
        var sut = new DistributedLockTusCleanupGate(_distributedLock, "uploads");

        // when
        await using var claim = await sut.TryClaimPassAsync(TimeSpan.FromDays(40), AbortToken);

        // then
        claim.Should().NotBeNull();
        captured.Should().NotBeNull();
        captured!.TimeUntilExpires.Should().Be(TimeSpan.FromMilliseconds(int.MaxValue - 1));
    }

    [Fact]
    public async Task should_register_the_cleanup_gate_with_the_lock_provider_and_its_prefix()
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton(_distributedLock);

        // when
        services.AddHeadlessTus(tus => tus.UseStore(Substitute.For<ITusStore>()).UseDistributedLocks("uploads"));
        await using var provider = services.BuildServiceProvider();
        var gate = provider.GetRequiredService<ITusExpiredUploadsCleanupGate>();
        await gate.TryClaimPassAsync(TimeSpan.FromMinutes(4), AbortToken);

        // then
        gate.Should().BeOfType<DistributedLockTusCleanupGate>();
        await _distributedLock
            .Received(1)
            .TryAcquireAsync(
                "uploads:expired-uploads-cleanup",
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            );
    }
}
