// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Tests;

[Collection<RedisTestFixture>]
public sealed class RedisDistributedLockKeyPrefixTests(RedisTestFixture fixture) : DistributedLockKeyPrefixTestsBase
{
    protected override bool AppliesHostPrefix => true;

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IConnectionMultiplexer>(fixture.ConnectionMultiplexer);
    }

    protected override void UseProvider(HeadlessDistributedLocksSetupBuilder setup)
    {
        setup.UseRedis();
    }
}
