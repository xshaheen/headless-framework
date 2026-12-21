// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using Headless.DistributedLocks.Redis;
using Headless.Redis;
using Headless.Testing.Tests;
using StackExchange.Redis;

namespace Tests;

public sealed class RedisDistributedLockStoragePrefixScanTests : TestBase
{
    [Fact]
    public async Task should_push_hex_prefix_into_scan_pattern_and_skip_get_for_non_matching_keys()
    {
        // given
        const string prefix = "tenant:a*:";
        var expectedPattern = $"{{hflock:{Convert.ToHexString(Encoding.UTF8.GetBytes(prefix))}*}}:value";
        var matchingPhysicalKey = _ToPhysicalKey("tenant:a*:job-1");
        var nonMatchingPhysicalKey = _ToPhysicalKey("tenant:b:job-2");
        var (storage, server, db, scriptsLoader) = _CreateStorage([matchingPhysicalKey, nonMatchingPhysicalKey]);
        using var disposable = scriptsLoader;

        db.StringGetAsync(matchingPhysicalKey, Arg.Any<CommandFlags>()).Returns(Task.FromResult<RedisValue>("lease-1"));

        // when
        var result = await storage.GetAllByPrefixAsync(prefix, AbortToken);

        // then
        result.Should().ContainSingle();
        result.Should().ContainKey("tenant:a*:job-1").WhoseValue.Should().Be("lease-1");
        server
            .Received(1)
            .KeysAsync(
                Arg.Any<int>(),
                Arg.Is<RedisValue>(p => p == expectedPattern),
                Arg.Any<int>(),
                Arg.Any<long>(),
                Arg.Any<int>(),
                Arg.Any<CommandFlags>()
            );
        _ = db.Received(1).StringGetAsync(matchingPhysicalKey, Arg.Any<CommandFlags>());
        _ = db.DidNotReceive().StringGetAsync(nonMatchingPhysicalKey, Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task should_push_hex_prefix_into_scan_pattern_and_skip_get_and_pttl_for_non_matching_keys()
    {
        // given
        const string prefix = "tenant:a:";
        var expectedPattern = $"{{hflock:{Convert.ToHexString(Encoding.UTF8.GetBytes(prefix))}*}}:value";
        var matchingPhysicalKey = _ToPhysicalKey("tenant:a:job-1");
        var nonMatchingPhysicalKey = _ToPhysicalKey("tenant:b:job-2");
        var ttl = TimeSpan.FromMinutes(2);
        var (storage, server, db, scriptsLoader) = _CreateStorage([matchingPhysicalKey, nonMatchingPhysicalKey]);
        using var disposable = scriptsLoader;

        db.StringGetAsync(matchingPhysicalKey, Arg.Any<CommandFlags>()).Returns(Task.FromResult<RedisValue>("lease-1"));
        db.KeyTimeToLiveAsync(matchingPhysicalKey, Arg.Any<CommandFlags>()).Returns(Task.FromResult<TimeSpan?>(ttl));

        // when
        var result = await storage.GetAllWithExpirationByPrefixAsync(prefix, AbortToken);

        // then
        result.Should().ContainSingle();
        result["tenant:a:job-1"].Should().Be(("lease-1", ttl));
        server
            .Received(1)
            .KeysAsync(
                Arg.Any<int>(),
                Arg.Is<RedisValue>(p => p == expectedPattern),
                Arg.Any<int>(),
                Arg.Any<long>(),
                Arg.Any<int>(),
                Arg.Any<CommandFlags>()
            );
        _ = db.Received(1).StringGetAsync(matchingPhysicalKey, Arg.Any<CommandFlags>());
        _ = db.Received(1).KeyTimeToLiveAsync(matchingPhysicalKey, Arg.Any<CommandFlags>());
        _ = db.DidNotReceive().StringGetAsync(nonMatchingPhysicalKey, Arg.Any<CommandFlags>());
        _ = db.DidNotReceive().KeyTimeToLiveAsync(nonMatchingPhysicalKey, Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task should_push_hex_prefix_into_scan_pattern_when_counting_keys()
    {
        // given
        const string prefix = "tenant:c:";
        var expectedPattern = $"{{hflock:{Convert.ToHexString(Encoding.UTF8.GetBytes(prefix))}*}}:value";
        var matchingPhysicalKey = _ToPhysicalKey("tenant:c:job-1");
        var nonMatchingPhysicalKey = _ToPhysicalKey("tenant:d:job-2");
        var (storage, server, _, scriptsLoader) = _CreateStorage([matchingPhysicalKey, nonMatchingPhysicalKey]);
        using var disposable = scriptsLoader;

        // when
        var count = await storage.GetCountAsync(prefix, AbortToken);

        // then
        count.Should().Be(1);
        server
            .Received(1)
            .KeysAsync(
                Arg.Any<int>(),
                Arg.Is<RedisValue>(p => p == expectedPattern),
                Arg.Any<int>(),
                Arg.Any<long>(),
                Arg.Any<int>(),
                Arg.Any<CommandFlags>()
            );
    }

    [Fact]
    public async Task should_use_wildcard_pattern_when_prefix_is_empty()
    {
        // given
        var physicalKey = _ToPhysicalKey("any-key");
        var (storage, server, db, scriptsLoader) = _CreateStorage([physicalKey]);
        using var disposable = scriptsLoader;
        db.StringGetAsync(physicalKey, Arg.Any<CommandFlags>()).Returns(Task.FromResult<RedisValue>("lease-1"));

        // when
        var result = await storage.GetAllByPrefixAsync("", AbortToken);

        // then
        result.Should().ContainSingle();
        server
            .Received(1)
            .KeysAsync(
                Arg.Any<int>(),
                Arg.Is<RedisValue>(p => p == "{hflock:*}:value"),
                Arg.Any<int>(),
                Arg.Any<long>(),
                Arg.Any<int>(),
                Arg.Any<CommandFlags>()
            );
    }

    private static (
        RedisDistributedLockStorage Storage,
        IServer Server,
        IDatabase Database,
        HeadlessRedisScriptsLoader ScriptsLoader
    ) _CreateStorage(RedisKey[] scannedKeys)
    {
        var endpoint = new DnsEndPoint("redis.test", 6379);
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        var server = Substitute.For<IServer>();
        var db = Substitute.For<IDatabase>();

        multiplexer.GetEndPoints(Arg.Any<bool>()).Returns([endpoint]);
        multiplexer.GetServer(endpoint, Arg.Any<object?>()).Returns(server);
        multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        server.IsReplica.Returns(false);
        server.IsConnected.Returns(true);
        server
            .KeysAsync(
                Arg.Any<int>(),
                Arg.Any<RedisValue>(),
                Arg.Any<int>(),
                Arg.Any<long>(),
                Arg.Any<int>(),
                Arg.Any<CommandFlags>()
            )
            .Returns(_YieldKeysAsync(scannedKeys));

        var scriptsLoader = new HeadlessRedisScriptsLoader(multiplexer);
        var storage = new RedisDistributedLockStorage(multiplexer, scriptsLoader);

        return (storage, server, db, scriptsLoader);
    }

    private static RedisKey _ToPhysicalKey(string logicalKey)
    {
        return $"{{hflock:{Convert.ToHexString(Encoding.UTF8.GetBytes(logicalKey))}}}:value";
    }

    private static async IAsyncEnumerable<RedisKey> _YieldKeysAsync(RedisKey[] keys)
    {
        foreach (var key in keys)
        {
            yield return key;
            await Task.Yield();
        }
    }
}
