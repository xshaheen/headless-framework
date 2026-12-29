// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.DistributedLocks.InMemory;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests.InMemory;

public sealed class InMemoryDistributedReadWriteLockStorageTests : TestBase
{
    private readonly FakeTimeProvider _fakeTime = new();
    private readonly WallClockSteppingTimeProvider _timeProvider;
    private readonly InMemoryDistributedReadWriteLockStorage _storage;

    public InMemoryDistributedReadWriteLockStorageTests()
    {
        _timeProvider = new WallClockSteppingTimeProvider(_fakeTime);
        _storage = new InMemoryDistributedReadWriteLockStorage(_timeProvider);
    }

    [Fact]
    public async Task should_keep_write_lease_until_monotonic_deadline_when_wall_clock_steps()
    {
        var resource = Faker.Random.AlphaNumeric(10);
        var writerId = Guid.NewGuid().ToString("N");
        await _storage.TryAcquireWriteAsync(
            resource,
            writerId,
            DistributedLockCoreHelpers.GetWriterWaitingId(writerId),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5),
            AbortToken
        );

        _timeProvider.WallClockOffset = TimeSpan.FromHours(1);
        var validAfterForwardStep = await _storage.ValidateWriteAsync(resource, writerId, AbortToken);

        _fakeTime.Advance(TimeSpan.FromSeconds(6));
        var validAfterTtl = await _storage.ValidateWriteAsync(resource, writerId, AbortToken);

        validAfterForwardStep.Should().BeTrue();
        validAfterTtl.Should().BeFalse();
    }

    [Fact]
    public async Task should_remove_entry_when_reader_and_writer_released()
    {
        var resource = Faker.Random.AlphaNumeric(10);
        var writerId = Guid.NewGuid().ToString("N");

        await _storage.TryAcquireReadAsync(resource, "reader-1", TimeSpan.FromSeconds(30), AbortToken);
        await _storage.ReleaseReadAsync(resource, "reader-1", AbortToken);
        var entriesAfterReadRelease = _storage.EntryCount;

        await _storage.TryAcquireWriteAsync(
            resource,
            writerId,
            DistributedLockCoreHelpers.GetWriterWaitingId(writerId),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(30),
            AbortToken
        );
        await _storage.ReleaseWriteAsync(resource, writerId, AbortToken);

        entriesAfterReadRelease.Should().Be(0);
        _storage.EntryCount.Should().Be(0);
    }

    [Fact]
    public async Task should_keep_entry_when_only_writer_waiting_marker_remains()
    {
        var resource = Faker.Random.AlphaNumeric(10);
        var writerId = Guid.NewGuid().ToString("N");

        await _storage.TryAcquireReadAsync(resource, "reader-1", TimeSpan.FromSeconds(30), AbortToken);
        var queued = await _storage.TryAcquireWriteAsync(
            resource,
            writerId,
            DistributedLockCoreHelpers.GetWriterWaitingId(writerId),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(30),
            AbortToken
        );
        await _storage.ReleaseReadAsync(resource, "reader-1", AbortToken);

        var entriesWithMarker = _storage.EntryCount;
        var readerBlocked = !await _storage.TryAcquireReadAsync(
            resource,
            "reader-2",
            TimeSpan.FromSeconds(30),
            AbortToken
        );

        await _storage.ReleaseWriteAsync(resource, writerId, AbortToken);

        queued.Should().BeFalse();
        entriesWithMarker.Should().Be(1);
        readerBlocked.Should().BeTrue("the surviving marker still enforces writer preference");
        _storage.EntryCount.Should().Be(0);
    }

    [Fact]
    public async Task should_refresh_writer_waiting_marker_ttl_when_same_writer_retries()
    {
        // given — reader holds lock and writer plants a 10s waiting marker
        var resource = Faker.Random.AlphaNumeric(10);
        var writerId = Guid.NewGuid().ToString("N");
        var waitingId = DistributedLockCoreHelpers.GetWriterWaitingId(writerId);

        (await _storage.TryAcquireReadAsync(resource, "reader-1", TimeSpan.FromMinutes(2), AbortToken))
            .Should()
            .BeTrue();
        (
            await _storage.TryAcquireWriteAsync(
                resource,
                writerId,
                waitingId,
                TimeSpan.FromMinutes(2),
                TimeSpan.FromSeconds(10),
                AbortToken
            )
        )
            .Should()
            .BeFalse();

        // when — same writer retries at t=8s, refreshing its 10s marker to t=18s, then time advances to t=13s
        _fakeTime.Advance(TimeSpan.FromSeconds(8));
        (
            await _storage.TryAcquireWriteAsync(
                resource,
                writerId,
                waitingId,
                TimeSpan.FromMinutes(2),
                TimeSpan.FromSeconds(10),
                AbortToken
            )
        )
            .Should()
            .BeFalse();
        _fakeTime.Advance(TimeSpan.FromSeconds(5));

        // then — refreshed marker is still alive so new readers remain blocked
        var newReaderAcquired = await _storage.TryAcquireReadAsync(
            resource,
            "reader-2",
            TimeSpan.FromSeconds(30),
            AbortToken
        );
        newReaderAcquired.Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_writer_preference_barrier_when_either_of_two_waiting_writers_cancels()
    {
        // given — reader holds lock while two writers queue behind it
        var resource = Faker.Random.AlphaNumeric(10);
        var writer1 = Guid.NewGuid().ToString("N");
        var writer2 = Guid.NewGuid().ToString("N");

        (await _storage.TryAcquireReadAsync(resource, "reader-1", TimeSpan.FromMinutes(2), AbortToken))
            .Should()
            .BeTrue();
        (
            await _storage.TryAcquireWriteAsync(
                resource,
                writer1,
                DistributedLockCoreHelpers.GetWriterWaitingId(writer1),
                TimeSpan.FromMinutes(2),
                TimeSpan.FromSeconds(30),
                AbortToken
            )
        )
            .Should()
            .BeFalse();
        (
            await _storage.TryAcquireWriteAsync(
                resource,
                writer2,
                DistributedLockCoreHelpers.GetWriterWaitingId(writer2),
                TimeSpan.FromMinutes(2),
                TimeSpan.FromSeconds(30),
                AbortToken
            )
        )
            .Should()
            .BeFalse();

        // when — second writer cancels
        await _storage.ReleaseWriteAsync(resource, writer2, AbortToken);

        // then — first writer's barrier stays active
        (await _storage.TryAcquireReadAsync(resource, "reader-2", TimeSpan.FromSeconds(30), AbortToken))
            .Should()
            .BeFalse();

        // when — first writer also cancels, barrier clears
        await _storage.ReleaseWriteAsync(resource, writer1, AbortToken);
        (await _storage.TryAcquireReadAsync(resource, "reader-2", TimeSpan.FromSeconds(30), AbortToken))
            .Should()
            .BeTrue();
    }
}
