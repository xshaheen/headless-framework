// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Blobs.Redis;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Tests;

public sealed class RedisBlobStorageBatchDeleteTests : TestBase
{
    private readonly IDatabase _database = Substitute.For<IDatabase>();
    private readonly IConnectionMultiplexer _multiplexer = Substitute.For<IConnectionMultiplexer>();

    [Fact]
    public async Task should_batch_bulk_delete_into_chunked_lua_calls_preserving_order_and_invalid_paths()
    {
        // given - 550 valid keys plus 1 invalid path interspersed at index 2
        var batchSizes = new List<int>();
        _database
            .ScriptEvaluateAsync(
                Arg.Any<string>(),
                Arg.Any<RedisKey[]?>(),
                Arg.Any<RedisValue[]?>(),
                Arg.Any<CommandFlags>()
            )
            .Returns(call =>
            {
                var argv = call.ArgAt<RedisValue[]?>(2) ?? [];
                batchSizes.Add(argv.Length);

                // Even-indexed keys report deleted (1), odd-indexed report missing (0).
                var outcomes = new RedisResult[argv.Length];

                for (var i = 0; i < argv.Length; i++)
                {
                    outcomes[i] = RedisResult.Create(i % 2 == 0 ? 1 : 0);
                }

                return Task.FromResult(RedisResult.Create(outcomes));
            });

        var paths = new List<string>(551);

        for (var i = 0; i < 550; i++)
        {
            if (i == 2)
            {
                paths.Add("../escape.txt");
            }

            paths.Add($"item-{i:D4}.txt");
        }

        await using var storage = _CreateStorage();

        // when
        var results = await storage.BulkDeleteAsync("docs", paths, AbortToken);

        // then - 550 valid keys execute in 2 chunked EVALSHA calls (500 + 50), not 550
        batchSizes.Should().Equal(500, 50);
        results.Should().HaveCount(551);
        results[2].Result.IsFailure.Should().BeTrue();
        results[2].Path.Should().Be("../escape.txt");
        results[0].Result.IsSuccess.Should().BeTrue();
        results[0].Result.Value.Should().BeTrue();
        results[1].Result.IsSuccess.Should().BeTrue();
        results[1].Result.Value.Should().BeFalse();
        results[3].Result.IsSuccess.Should().BeTrue();
        results[3].Result.Value.Should().BeTrue();
    }

    [Fact]
    public async Task should_batch_delete_all_into_chunked_lua_calls()
    {
        // given - HSCAN returns 600 fields in one page
        var scanEntries = new RedisResult[1200];

        for (var i = 0; i < 600; i++)
        {
            scanEntries[i * 2] = RedisResult.Create((RedisValue)$"file-{i:D4}.txt");
            scanEntries[(i * 2) + 1] = RedisResult.Create((RedisValue)"{}");
        }

        var deleteBatchSizes = new List<int>();
        _database
            .ScriptEvaluateAsync(
                Arg.Any<string>(),
                Arg.Any<RedisKey[]?>(),
                Arg.Any<RedisValue[]?>(),
                Arg.Any<CommandFlags>()
            )
            .Returns(call =>
            {
                var script = call.ArgAt<string>(0);

                if (script.Contains("HSCAN", StringComparison.Ordinal))
                {
                    return Task.FromResult(
                        RedisResult.Create([RedisResult.Create((RedisValue)"0"), RedisResult.Create(scanEntries)])
                    );
                }

                var argv = call.ArgAt<RedisValue[]?>(2) ?? [];
                deleteBatchSizes.Add(argv.Length);
                var outcomes = Enumerable.Repeat(RedisResult.Create(1), argv.Length).ToArray();

                return Task.FromResult(RedisResult.Create(outcomes));
            });

        await using var storage = _CreateStorage();

        // when
        var deleted = await storage.DeleteAllAsync(new BlobQuery("docs"), AbortToken);

        // then - 600 keys deleted in 2 chunked Lua calls (500 + 100), not 600
        deleted.Should().Be(600);
        deleteBatchSizes.Should().Equal(500, 100);
    }

    [Fact]
    public async Task should_not_retry_bulk_delete_chunk_that_timed_out_after_being_sent()
    {
        // given
        var calls = 0;
        _database
            .ScriptEvaluateAsync(
                Arg.Any<string>(),
                Arg.Any<RedisKey[]?>(),
                Arg.Any<RedisValue[]?>(),
                Arg.Any<CommandFlags>()
            )
            .Returns(_ =>
                ++calls == 1
                    ? Task.FromException<RedisResult>(
                        new RedisTimeoutException(CommandFlags.None, "timed out", CommandStatus.Sent)
                    )
                    : Task.FromResult(RedisResult.Create([RedisResult.Create(0), RedisResult.Create(0)]))
            );

        await using var storage = _CreateStorage();

        // when
        var results = await storage.BulkDeleteAsync("docs", ["a.txt", "b.txt"], AbortToken);

        // then
        calls.Should().Be(1);
        results.Should().HaveCount(2);
        results.Should().AllSatisfy(r => r.Result.IsFailure.Should().BeTrue());
    }

    private RedisBlobStorage _CreateStorage()
    {
        _multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(_database);

        return new RedisBlobStorage(
            Options.Create(new RedisBlobStorageOptions { ConnectionMultiplexer = _multiplexer }),
            new SystemJsonSerializer(),
            new CrossOsNamingNormalizer(),
            new FakeTimeProvider()
        );
    }
}
