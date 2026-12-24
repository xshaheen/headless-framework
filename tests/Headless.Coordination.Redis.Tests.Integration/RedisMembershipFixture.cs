// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Testing.Testcontainers;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Tests;

[CollectionDefinition(nameof(RedisMembershipFixture), DisableParallelization = false)]
public sealed class RedisMembershipFixture
    : HeadlessRedisFixture,
        ICollectionFixture<RedisMembershipFixture>,
        ICoordinationFixture
{
    public ConnectionMultiplexer ConnectionMultiplexer { get; private set; } = null!;

    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var connectionString = Container.GetConnectionString() + ",allowAdmin=true";
        ConnectionMultiplexer = await ConnectionMultiplexer.ConnectAsync(connectionString);
        await FlushAllAsync();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        if (ConnectionMultiplexer is not null)
        {
            await ConnectionMultiplexer.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    public void ConfigureProvider(IServiceCollection services, HeadlessCoordinationSetupBuilder setup)
    {
        services.AddSingleton<IConnectionMultiplexer>(ConnectionMultiplexer);
        setup.UseRedis(static options =>
        {
            options.RedisCleanupInterval = TimeSpan.FromMilliseconds(100);

            // Below every DeadThreshold + DeadRetentionWindow a test configures: the store clamps the retention up
            // to that sum, so a node is pruned at the same age here as on the relational providers.
            options.RedisKnownNodeRetention = TimeSpan.FromMilliseconds(100);
        });
    }

    public async Task<DateTimeOffset> ReadStoreClockAsync(CancellationToken cancellationToken)
    {
        var time = (RedisValue[])
            (await ConnectionMultiplexer.GetDatabase().ExecuteAsync("TIME").WaitAsync(cancellationToken))!;

        // TIME returns whole seconds and microseconds, and the heartbeat script floors its stamp to milliseconds.
        return DateTimeOffset.FromUnixTimeSeconds((long)time[0]).AddMilliseconds((long)time[1] / 1000);
    }
}
