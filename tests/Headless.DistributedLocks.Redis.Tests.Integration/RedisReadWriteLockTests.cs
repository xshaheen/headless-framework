// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.DistributedLocks;
using Headless.Testing;
using Microsoft.Extensions.Logging;

namespace Tests;

[Collection<RedisTestFixture>]
public sealed class RedisReaderWriterLockProviderTests(RedisTestFixture fixture) : DistributedReadWriteLockTestsBase
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await fixture.FlushAllAsync(AbortToken);
    }

    protected override IDistributedReadWriteLock GetReaderWriterLockProvider(DistributedLockOptions? options = null)
    {
        return new DistributedReadWriteLock(
            fixture.ReaderWriterLockStorage,
            Substitute.For<IDistributedLockReleaseSignal>(),
            options ?? new DistributedLockOptions(),
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            TimeProvider.System,
            LoggerFactory.CreateLogger<DistributedReadWriteLock>()
        );
    }

    protected override TimeProvider TimeProvider => TimeProvider.System;

    protected override async Task AdvanceTimeAsync(TimeSpan amount, CancellationToken cancellationToken)
    {
        // real-wait: the lease and TTL the base scenarios advance past are enforced by Redis's own clock (key expiry and the scripts' TIME), which no fake clock moves
        await Task.Delay(amount + TimeSpan.FromMilliseconds(50), TimeProvider.System, cancellationToken);
    }

    protected override Task WaitForWriterQueuedAsync(string resource, CancellationToken cancellationToken)
    {
        var db = fixture.ConnectionMultiplexer.GetDatabase();

        // Wall-clock leaf: the writer-waiting marker becomes visible asynchronously, so absorb scheduling jitter.
        return Eventually.UntilAsync(
            async _ =>
                (
                    await db.StringGetAsync("{" + DistributedLockOptions.DefaultKeyPrefix + resource + "}:writer")
                ).HasValue,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(25),
            cancellationToken: cancellationToken,
            conditionExpression: "the writer-waiting marker to be visible in Redis"
        );
    }

    [Fact]
    public override Task should_prefer_queued_writer_over_new_reader()
    {
        return base.should_prefer_queued_writer_over_new_reader();
    }

    [Fact]
    public override Task should_fire_handle_lost_token_when_read_lock_ttl_expires()
    {
        return base.should_fire_handle_lost_token_when_read_lock_ttl_expires();
    }

    [Fact]
    public override Task should_fire_handle_lost_token_when_write_lock_ttl_expires()
    {
        return base.should_fire_handle_lost_token_when_write_lock_ttl_expires();
    }

    [Fact]
    public override Task should_auto_extend_write_lock()
    {
        return base.should_auto_extend_write_lock();
    }

    // Redis-specific key-inspection guard: the shared cancel scenario asserts the marker is cleared via the
    // public API; this variant additionally inspects the raw writer-waiting key as a backend guard. Not
    // load-bearing — kept to catch Redis Lua/key regressions that the public-API assertion could not localize.
    [Fact]
    public async Task should_clear_writer_waiting_redis_key_when_try_acquire_write_is_cancelled()
    {
        var provider = GetReaderWriterLockProvider();
        var resource = $"rw:{Faker.Random.AlphaNumeric(10)}";
        await using var reader = await provider.AcquireReadLockAsync(resource, cancellationToken: AbortToken);
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));

        var act = async () =>
            await provider.TryAcquireWriteLockAsync(
                resource,
                new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(5) },
                cts.Token
            );

        await act.Should().ThrowAsync<OperationCanceledException>();

        var db = fixture.ConnectionMultiplexer.GetDatabase();
        var writerKeyValue = await db.StringGetAsync(
            "{" + DistributedLockOptions.DefaultKeyPrefix + resource + "}:writer"
        );
        writerKeyValue.HasValue.Should().BeFalse();
    }
}
