// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.DistributedLocks;
using Microsoft.Extensions.Logging;

namespace Tests;

[Collection<RedisTestFixture>]
public sealed class RedisDistributedSemaphoreProviderTests(RedisTestFixture fixture)
    : DistributedSemaphoreProviderTestsBase
{
    // Deliberately no FlushAllAsync here. The Redis collection runs its classes in parallel
    // (DisableParallelization = false), so a flush in InitializeAsync wipes a sibling test's keys mid-run.
    // Every scenario in the base scopes its resources under a per-test GUID prefix, so isolation is already
    // guaranteed by naming and a flush would only add cross-class interference.

    protected override IDistributedSemaphoreProvider GetSemaphoreProvider(DistributedLockOptions? options = null)
    {
        return new DistributedSemaphoreProvider(
            fixture.SemaphoreStorage,
            Substitute.For<IDistributedLockReleaseSignal>(),
            options ?? new DistributedLockOptions(),
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            TimeProvider.System,
            LoggerFactory.CreateLogger<DistributedSemaphoreProvider>()
        );
    }

    protected override TimeProvider TimeProvider => TimeProvider.System;

    protected override async Task AdvanceTimeAsync(TimeSpan amount, CancellationToken cancellationToken)
    {
        // real-wait: the lease and TTL the base scenarios advance past are enforced by Redis's own clock (key expiry and the scripts' TIME), which no fake clock moves
        await Task.Delay(amount + TimeSpan.FromMilliseconds(50), TimeProvider.System, cancellationToken);
    }
}
