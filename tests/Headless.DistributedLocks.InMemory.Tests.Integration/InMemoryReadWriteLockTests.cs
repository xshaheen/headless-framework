// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.DistributedLocks;
using Headless.DistributedLocks.InMemory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class InMemoryReaderWriterLockProviderTests : DistributedReadWriteLockTestsBase
{
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly IGuidGenerator _guidGenerator = new SequentialGuidGenerator(SequentialGuidType.Version7);

    protected override IDistributedReadWriteLock GetReaderWriterLockProvider(DistributedLockOptions? options = null)
    {
        return new DistributedReadWriteLock(
            new InMemoryDistributedReadWriteLockStorage(_timeProvider),
            Substitute.For<IDistributedLockReleaseSignal>(),
            options ?? new DistributedLockOptions(),
            _guidGenerator,
            _timeProvider,
            LoggerFactory.CreateLogger<DistributedReadWriteLock>()
        );
    }

    protected override TimeProvider TimeProvider => _timeProvider;

    protected override async Task AdvanceTimeAsync(TimeSpan amount, CancellationToken cancellationToken)
    {
        var step = TimeSpan.FromMilliseconds(100);
        var remaining = amount;

        while (remaining > TimeSpan.Zero)
        {
            var currentStep = remaining < step ? remaining : step;
            _timeProvider.Advance(currentStep);
            remaining -= currentStep;

            await DrainUntilAsync(() => false, cancellationToken);
        }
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
}
