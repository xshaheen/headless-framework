// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Testing.Tests;
using Headless.Tus;

namespace Tests.DistributedLock;

public sealed class DistributedLockTusFileLockTests : TestBase
{
    private readonly IDistributedLock _distributedLockProvider = Substitute.For<IDistributedLock>();

    #region Lock

    [Fact]
    public async Task should_acquire_lock_via_provider()
    {
        // given
        const string fileId = "test-file-123";
        var distributedLock = Substitute.For<IDistributedLease>();

        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(distributedLock);

        await using var sut = new DistributedLockTusFileLock(fileId, _distributedLockProvider);

        // when
        var result = await sut.Lock();

        // then
        result.Should().BeTrue();
    }

    [Fact]
    public async Task should_return_false_when_lock_unavailable()
    {
        // given
        const string fileId = "test-file-123";
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns((IDistributedLease?)null);

        await using var sut = new DistributedLockTusFileLock(fileId, _distributedLockProvider);

        // when
        var result = await sut.Lock();

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public async Task should_use_correct_resource_name()
    {
        // given
        const string fileId = "my-upload-id";
        await using var sut = new DistributedLockTusFileLock(fileId, _distributedLockProvider);

        // when
        await sut.Lock();

        // then
        await _distributedLockProvider
            .Received(1)
            .TryAcquireAsync(
                "tus-file-lock-my-upload-id",
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_use_custom_resource_prefix_when_provided()
    {
        // given - two endpoints sharing one lock backend must not contend on equal file ids
        const string fileId = "my-upload-id";
        await using var sut = new DistributedLockTusFileLock(fileId, _distributedLockProvider, "tus-avatars");

        // when
        await sut.Lock();

        // then
        await _distributedLockProvider
            .Received(1)
            .TryAcquireAsync(
                "tus-avatars-my-upload-id",
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_not_reacquire_when_lock_already_held()
    {
        // given - a second Lock() on the same instance must not overwrite (and leak) the held lease
        const string fileId = "test-file";
        var distributedLock = Substitute.For<IDistributedLease>();

        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(distributedLock);

        await using var sut = new DistributedLockTusFileLock(fileId, _distributedLockProvider);
        await sut.Lock();

        // when
        var second = await sut.Lock();

        // then
        second.Should().BeTrue();
        await _distributedLockProvider
            .Received(1)
            .TryAcquireAsync(
                Arg.Any<string>(),
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_retry_acquisition_when_previous_lock_attempt_failed()
    {
        // given - the re-entrancy guard must not turn a failed attempt into a permanent failure
        const string fileId = "test-file";
        var distributedLock = Substitute.For<IDistributedLease>();

        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(null, distributedLock);

        await using var sut = new DistributedLockTusFileLock(fileId, _distributedLockProvider);

        // when
        var first = await sut.Lock();
        var second = await sut.Lock();

        // then
        first.Should().BeFalse();
        second.Should().BeTrue();
    }

    [Fact]
    public async Task should_use_finite_lease_so_a_crashed_holder_is_recoverable()
    {
        // given
        const string fileId = "test-file";
        await using var sut = new DistributedLockTusFileLock(fileId, _distributedLockProvider);

        // when
        await sut.Lock();

        // then: null TTL uses the provider's finite default; an infinite lease would stay stuck after a crash
        await _distributedLockProvider
            .Received(1)
            .TryAcquireAsync(
                Arg.Any<string>(),
                Arg.Is<DistributedLockAcquireOptions?>(o => o != null && o.TimeUntilExpires == null),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_auto_extend_lease_while_held()
    {
        // given
        const string fileId = "test-file";
        await using var sut = new DistributedLockTusFileLock(fileId, _distributedLockProvider);

        // when
        await sut.Lock();

        // then: AutoExtend keeps the lease alive across long uploads while still expiring on crash
        await _distributedLockProvider
            .Received(1)
            .TryAcquireAsync(
                Arg.Any<string>(),
                Arg.Is<DistributedLockAcquireOptions?>(o => o != null && o.Monitoring == LockMonitoringMode.AutoExtend),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_use_zero_acquire_timeout()
    {
        // given
        const string fileId = "test-file";
        await using var sut = new DistributedLockTusFileLock(fileId, _distributedLockProvider);

        // when
        await sut.Lock();

        // then
        await _distributedLockProvider
            .Received(1)
            .TryAcquireAsync(
                Arg.Any<string>(),
                Arg.Is<DistributedLockAcquireOptions?>(o => o != null && o.AcquireTimeout == TimeSpan.Zero),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_expose_lease_lost_token_through_tus_leased_file_lock()
    {
        // given
        const string fileId = "test-file";
        using var lostCts = new CancellationTokenSource();
        var distributedLock = Substitute.For<IDistributedLease>();
        distributedLock.LostToken.Returns(lostCts.Token);

        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(distributedLock);

        await using var sut = new DistributedLockTusFileLock(fileId, _distributedLockProvider);

        // when
        var leased = (object)sut as tusdotnet.Interfaces.ITusLeasedFileLock;
        var beforeLock = leased?.LockLostToken;
        await sut.Lock();
        var whileHeld = leased?.LockLostToken;
        await lostCts.CancelAsync();
        var isCancelledWhileHeld = whileHeld?.IsCancellationRequested;
        await sut.ReleaseIfHeld();
        var afterRelease = leased?.LockLostToken;

        // then
        leased.Should().NotBeNull();
        beforeLock.Should().Be(CancellationToken.None);
        isCancelledWhileHeld.Should().BeTrue();
        afterRelease.Should().Be(CancellationToken.None);
    }

    #endregion

    #region ReleaseIfHeld

    [Fact]
    public async Task should_release_lock_when_held()
    {
        // given
        const string fileId = "test-file";
        var distributedLock = Substitute.For<IDistributedLease>();

        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(distributedLock);

        await using var sut = new DistributedLockTusFileLock(fileId, _distributedLockProvider);
        await sut.Lock();

        // when
        await sut.ReleaseIfHeld();

        // then: disposing the lease releases it (ReleaseOnDispose) and stops the auto-extend monitor
        await distributedLock.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_noop_release_when_not_held()
    {
        // given
        const string fileId = "test-file";
        _distributedLockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns((IDistributedLease?)null);

        await using var sut = new DistributedLockTusFileLock(fileId, _distributedLockProvider);
        await sut.Lock(); // Lock fails, _distributedLock remains null

        // when
        await sut.ReleaseIfHeld();

        // then - no exception and ReleaseAsync not called
        await _distributedLockProvider
            .DidNotReceive()
            .ReleaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    #endregion
}
