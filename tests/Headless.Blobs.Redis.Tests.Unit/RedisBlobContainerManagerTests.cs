// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Tests;

public sealed class RedisBlobContainerManagerTests : TestBase
{
    private readonly IDatabase _database = Substitute.For<IDatabase>();
    private readonly IConnectionMultiplexer _multiplexer = Substitute.For<IConnectionMultiplexer>();

    private ServiceProvider _CreateServices()
    {
        _multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(_database);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessBlobs(blobs => blobs.UseRedis(options => options.ConnectionMultiplexer = _multiplexer));

        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(2L, true)]
    [InlineData(1L, true)]
    [InlineData(0L, false)]
    public async Task delete_container_deletes_both_hashes_in_one_atomic_command(long removedCount, bool expected)
    {
        _database.KeyDeleteAsync(Arg.Any<RedisKey[]>(), Arg.Any<CommandFlags>()).Returns(removedCount);

        await using var sp = _CreateServices();
        var manager = sp.GetRequiredService<IBlobContainerManager>();

        var deleted = await manager.DeleteContainerAsync("docs", AbortToken);

        deleted.Should().Be(expected);
        await _database
            .Received(1)
            .KeyDeleteAsync(
                Arg.Is<RedisKey[]>(keys =>
                    keys.Length == 2 && keys[0] == (RedisKey)"{docs}/" && keys[1] == (RedisKey)"blob-info/{docs}/"
                ),
                Arg.Any<CommandFlags>()
            );
        await _database.DidNotReceive().KeyDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>());
    }
}
