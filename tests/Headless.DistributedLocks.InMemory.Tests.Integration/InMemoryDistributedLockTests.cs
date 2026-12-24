// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class InMemoryDistributedLockTests : DistributedLockTestsBase
{
    protected override IDistributedLock GetLockProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
        {
            setup.ConfigureOptions(static options => options.KeyPrefix = Options.KeyPrefix);
            setup.UseInMemory();
        });

        return services.BuildServiceProvider().GetRequiredService<IDistributedLock>();
    }

    [Fact]
    public override Task should_timeout_when_try_to_lock_acquired_resource()
    {
        return base.should_timeout_when_try_to_lock_acquired_resource();
    }

    [Fact]
    public override Task should_get_expiration_for_locked_resource()
    {
        return base.should_get_expiration_for_locked_resource();
    }

    [Fact]
    public override Task should_get_lock_info_for_locked_resource()
    {
        return base.should_get_lock_info_for_locked_resource();
    }

    [Fact]
    public async Task should_count_no_active_locks_when_only_lock_released()
    {
        // Each GetLockProvider call builds its own in-memory store, so the global count is exact here, unlike
        // the shared stores the cross-provider harness also runs against.
        var locker = GetLockProvider();
        var handle = await locker.TryAcquireAsync(Faker.Random.String2(3, 10), cancellationToken: AbortToken);
        handle.Should().NotBeNull();

        await handle!.ReleaseAsync();

        (await locker.GetActiveLocksCountAsync(AbortToken)).Should().Be(0);
    }
}
