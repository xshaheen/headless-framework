// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.DistributedLocks;
using Microsoft.Extensions.Logging;

namespace Tests;

[Collection<RedisTestFixture>]
public sealed class RedisDistributedLockConformanceTests(RedisTestFixture fixture) : DistributedLockTestsBase
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await fixture.FlushAllAsync(AbortToken);
    }

    protected override IDistributedLock GetLockProvider()
    {
        return new DistributedLock(
            fixture.LockStorage,
            Substitute.For<IDistributedLockReleaseSignal>(),
            new DistributedLockOptions(),
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            TimeProvider.System,
            LoggerFactory.CreateLogger<DistributedLock>()
        );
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
}
