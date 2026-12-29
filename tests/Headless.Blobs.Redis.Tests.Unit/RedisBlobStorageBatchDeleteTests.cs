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
        results[2].IsFailed.Should().BeTrue();
        results[2].Path.Should().Be("../escape.txt");
        results[0].Outcome.Should().Be(BlobBulkOutcome.Succeeded);
        results[1].Outcome.Should().Be(BlobBulkOutcome.NotFound);
        results[3].Outcome.Should().Be(BlobBulkOutcome.Succeeded);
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
        results.Should().AllSatisfy(r => r.IsFailed.Should().BeTrue());
    }

    [Fact]
    public async Task should_retry_bulk_delete_chunk_that_was_never_sent()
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
                        new RedisTimeoutException(CommandFlags.None, "queued", CommandStatus.WaitingInBacklog)
                    )
                    : Task.FromResult(RedisResult.Create([RedisResult.Create(1), RedisResult.Create(0)]))
            );

        await using var storage = _CreateStorage();

        // when
        var results = await storage
            .BulkDeleteAsync("docs", ["a.txt", "b.txt"], AbortToken)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(30), AbortToken);

        // then
        calls.Should().Be(2);
        results[0].Outcome.Should().Be(BlobBulkOutcome.Succeeded);
        results[1].Outcome.Should().Be(BlobBulkOutcome.NotFound);
    }

    [Fact]
    public async Task should_collect_chunk_failures_into_aggregate_exception_and_continue_remaining_chunks_in_delete_all()
    {
        // given - 600 keys split into 2 chunks (500 + 100); first chunk fails, second chunk still runs
        var scanEntries = new RedisResult[1200];

        for (var i = 0; i < 600; i++)
        {
            scanEntries[i * 2] = RedisResult.Create((RedisValue)$"file-{i:D4}.txt");
            scanEntries[(i * 2) + 1] = RedisResult.Create((RedisValue)"{}");
        }

        var deleteCalls = 0;
        _database
            .ScriptEvaluateAsync(
                Arg.Any<string>(),
                Arg.Any<RedisKey[]?>(),
                Arg.Any<RedisValue[]?>(),
                Arg.Any<CommandFlags>()
            )
            .Returns(call =>
            {
                if (call.ArgAt<string>(0).Contains("HSCAN", StringComparison.Ordinal))
                {
                    return Task.FromResult(
                        RedisResult.Create([RedisResult.Create((RedisValue)"0"), RedisResult.Create(scanEntries)])
                    );
                }

                if (++deleteCalls == 1)
                {
                    return Task.FromException<RedisResult>(
                        new RedisTimeoutException(CommandFlags.None, "chunk 1 failed", CommandStatus.Sent)
                    );
                }

                var argv = call.ArgAt<RedisValue[]?>(2) ?? [];
                var outcomes = Enumerable.Repeat(RedisResult.Create(1), argv.Length).ToArray();

                return Task.FromResult(RedisResult.Create(outcomes));
            });

        await using var storage = _CreateStorage();

        // when
        var act = async () => await storage.DeleteAllAsync(new BlobQuery("docs"), AbortToken);

        // then
        var ex = await act.Should().ThrowAsync<AggregateException>();
        ex.Which.InnerExceptions.Should().ContainSingle().Which.Should().BeOfType<RedisTimeoutException>();
        deleteCalls.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_record_backend_timeout_cancellation_and_continue_remaining_chunks_in_delete_all(
        bool useDefaultToken
    )
    {
        // given - 600 keys split into 2 chunks; chunk 1 hits a non-caller TaskCanceledException, chunk 2 still runs
        var scanEntries = new RedisResult[1200];

        for (var i = 0; i < 600; i++)
        {
            scanEntries[i * 2] = RedisResult.Create((RedisValue)$"file-{i:D4}.txt");
            scanEntries[(i * 2) + 1] = RedisResult.Create((RedisValue)"{}");
        }

        var deleteCalls = 0;
        _database
            .ScriptEvaluateAsync(
                Arg.Any<string>(),
                Arg.Any<RedisKey[]?>(),
                Arg.Any<RedisValue[]?>(),
                Arg.Any<CommandFlags>()
            )
            .Returns(call =>
            {
                if (call.ArgAt<string>(0).Contains("HSCAN", StringComparison.Ordinal))
                {
                    return Task.FromResult(
                        RedisResult.Create([RedisResult.Create((RedisValue)"0"), RedisResult.Create(scanEntries)])
                    );
                }

                if (++deleteCalls == 1)
                {
                    return Task.FromException<RedisResult>(new TaskCanceledException("redis timeout"));
                }

                var argv = call.ArgAt<RedisValue[]?>(2) ?? [];
                var outcomes = Enumerable.Repeat(RedisResult.Create(1), argv.Length).ToArray();

                return Task.FromResult(RedisResult.Create(outcomes));
            });

        await using var storage = _CreateStorage();
        var token = useDefaultToken ? CancellationToken.None : AbortToken;

        // when
        var act = async () => await storage.DeleteAllAsync(new BlobQuery("docs"), token);

        // then
        var ex = await act.Should().ThrowAsync<AggregateException>();
        ex.Which.InnerExceptions.Should().ContainSingle().Which.Should().BeOfType<TaskCanceledException>();
        deleteCalls.Should().Be(2);
    }

    [Fact]
    public async Task should_record_backend_timeout_cancellation_in_bulk_delete_with_default_token()
    {
        // given - 501 paths split into 2 chunks; chunk 1 hits a backend TaskCanceledException with CancellationToken.None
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
                    ? Task.FromException<RedisResult>(new TaskCanceledException("redis timeout"))
                    : Task.FromResult(RedisResult.Create([RedisResult.Create(1)]))
            );

        var paths = Enumerable.Range(0, 501).Select(static i => $"file-{i:D4}.txt").ToArray();
        await using var storage = _CreateStorage();

        // when
        var results = await storage.BulkDeleteAsync("docs", paths, CancellationToken.None);

        // then
        calls.Should().Be(2);
        results.Should().HaveCount(501);
        results.Take(500).Should().AllSatisfy(r => r.Exception.Should().BeOfType<TaskCanceledException>());
        results[500].Outcome.Should().Be(BlobBulkOutcome.Succeeded);
    }

    [Fact]
    public async Task should_throw_operation_canceled_in_bulk_delete_even_when_all_paths_are_invalid()
    {
        // given
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await using var storage = _CreateStorage();

        // when
        var act = async () => await storage.BulkDeleteAsync("docs", ["../escape.txt"], cts.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_read_blob_content_and_metadata_in_one_atomic_lua_script()
    {
        // given - one atomic script returns both bytes and serialized BlobInfo
        var serializer = new SystemJsonSerializer();
        var storedInfo = new BlobInfo
        {
            BlobKey = "report.txt",
            Created = DateTimeOffset.UnixEpoch,
            Modified = DateTimeOffset.UnixEpoch,
            Size = 5,
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["version"] = "2" },
        };
        var infoBytes = serializer.SerializeToBytes(storedInfo);

        _database
            .ScriptEvaluateAsync(
                Arg.Any<string>(),
                Arg.Any<RedisKey[]?>(),
                Arg.Any<RedisValue[]?>(),
                Arg.Any<CommandFlags>()
            )
            .Returns(
                Task.FromResult(
                    RedisResult.Create([
                        RedisResult.Create((RedisValue)"hello"u8.ToArray()),
                        RedisResult.Create((RedisValue)infoBytes),
                    ])
                )
            );

        await using var storage = _CreateStorage();

        // when
        await using var download = await storage.OpenReadStreamAsync(
            new BlobLocation("docs", "report.txt"),
            AbortToken
        );

        // then - uses single atomic Lua snapshot instead of two separate HashGetAsync calls
        download.Should().NotBeNull();
        download!.ContentLength.Should().Be(5);
        download.Metadata.Should().ContainKey("version").WhoseValue.Should().Be("2");
        using var reader = new StreamReader(download.Stream);
        (await reader.ReadToEndAsync(AbortToken)).Should().Be("hello");

        await _database
            .Received(1)
            .ScriptEvaluateAsync(
                Arg.Any<string>(),
                Arg.Is<RedisKey[]?>(keys => keys != null && keys.Length == 2),
                Arg.Is<RedisValue[]?>(argv => argv != null && argv.Length == 1 && (string?)argv[0] == "report.txt"),
                Arg.Any<CommandFlags>()
            );
        await _database.DidNotReceiveWithAnyArgs().HashGetAsync(default, default(RedisValue), default);
    }

    [Fact]
    public async Task should_return_null_from_open_read_stream_when_atomic_read_script_returns_null()
    {
        // given
        _database
            .ScriptEvaluateAsync(
                Arg.Any<string>(),
                Arg.Any<RedisKey[]?>(),
                Arg.Any<RedisValue[]?>(),
                Arg.Any<CommandFlags>()
            )
            .Returns(Task.FromResult(RedisResult.Create((RedisValue)RedisValue.Null)));

        await using var storage = _CreateStorage();

        // when
        await using var download = await storage.OpenReadStreamAsync(
            new BlobLocation("docs", "missing.txt"),
            AbortToken
        );

        // then
        download.Should().BeNull();
        await _database.DidNotReceiveWithAnyArgs().HashGetAsync(default, default(RedisValue), default);
    }

    [Fact]
    public async Task should_return_blob_with_null_metadata_when_info_field_is_absent_in_atomic_read()
    {
        // given
        _database
            .ScriptEvaluateAsync(
                Arg.Any<string>(),
                Arg.Any<RedisKey[]?>(),
                Arg.Any<RedisValue[]?>(),
                Arg.Any<CommandFlags>()
            )
            .Returns(
                Task.FromResult(
                    RedisResult.Create([
                        RedisResult.Create((RedisValue)"hello"u8.ToArray()),
                        RedisResult.Create((RedisValue)RedisValue.Null),
                    ])
                )
            );

        await using var storage = _CreateStorage();

        // when
        await using var download = await storage.OpenReadStreamAsync(
            new BlobLocation("docs", "legacy.txt"),
            AbortToken
        );

        // then
        download.Should().NotBeNull();
        download!.ContentLength.Should().Be(5);
        download.Metadata.Should().BeNull();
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
