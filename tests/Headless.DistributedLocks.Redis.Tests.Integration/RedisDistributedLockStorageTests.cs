// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.DistributedLocks;
using Headless.DistributedLocks.Redis;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Tests;

/// <summary>
/// Integration tests for <see cref="RedisDistributedLockStorage"/>.
/// Tests verify Redis-specific behaviors: SET NX, PSETEX expiry, and Lua script atomicity.
/// </summary>
[Collection<RedisTestFixture>]
public sealed class RedisDistributedLockStorageTests(RedisTestFixture fixture) : TestBase
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await fixture.FlushAllAsync(AbortToken);
    }

    #region InsertAsync (SET NX behavior)

    [Fact]
    public async Task should_insert_lock_when_key_not_exists()
    {
        // given
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var leaseId = Guid.NewGuid().ToString("N");

        // when
        var result = await fixture.LockStorage.InsertAsync(key, leaseId, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Acquired.Should().BeTrue();
        result.FencingToken.Should().Be(new LockFencingToken(1));
        var stored = await fixture.LockStorage.GetAsync(key, AbortToken);
        stored.Should().Be(leaseId);
    }

    [Fact]
    public async Task should_not_insert_when_key_already_exists()
    {
        // given
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var originalLockId = Guid.NewGuid().ToString("N");
        var newLockId = Guid.NewGuid().ToString("N");
        await fixture.LockStorage.InsertAsync(key, originalLockId, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await fixture.LockStorage.InsertAsync(key, newLockId, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Acquired.Should().BeFalse();
        result.FencingToken.Should().BeNull();
        var stored = await fixture.LockStorage.GetAsync(key, AbortToken);
        stored.Should().Be(originalLockId);
    }

    [Fact]
    public async Task should_issue_monotonic_fencing_tokens_only_for_successful_acquires()
    {
        // given
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var firstLockId = Guid.NewGuid().ToString("N");
        var failedLockId = Guid.NewGuid().ToString("N");
        var secondLockId = Guid.NewGuid().ToString("N");

        // when
        var first = await fixture.LockStorage.InsertAsync(key, firstLockId, TimeSpan.FromMinutes(5), AbortToken);
        var failed = await fixture.LockStorage.InsertAsync(key, failedLockId, TimeSpan.FromMinutes(5), AbortToken);
        await fixture.LockStorage.RemoveIfEqualAsync(key, firstLockId, AbortToken);
        var second = await fixture.LockStorage.InsertAsync(key, secondLockId, TimeSpan.FromMinutes(5), AbortToken);

        // then
        first.FencingToken.Should().Be(new LockFencingToken(1));
        failed.Acquired.Should().BeFalse();
        failed.FencingToken.Should().BeNull();
        second.FencingToken.Should().Be(new LockFencingToken(2));
    }

    [Fact]
    public async Task should_keep_fence_counter_without_ttl()
    {
        // given
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var leaseId = Guid.NewGuid().ToString("N");

        // when
        var result = await fixture.LockStorage.InsertAsync(key, leaseId, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Acquired.Should().BeTrue();
        var lockKey = await _GetSingleKeyAsync("{hflock:*}:value");
        var fenceKey = await _GetSingleKeyAsync("fence:{hflock:*}");
        _GetHashTag(fenceKey).Should().Be(_GetHashTag(lockKey));
        var fenceTtl = await fixture.ConnectionMultiplexer.GetDatabase().KeyTimeToLiveAsync(fenceKey);
        fenceTtl.Should().BeNull();
    }

    [Fact]
    public async Task should_support_lock_keys_containing_redis_hash_tag_characters()
    {
        // given
        var key = $"lock:{{{Faker.Random.AlphaNumeric(10)}}}";
        var leaseId = Guid.NewGuid().ToString("N");

        // when
        var result = await fixture.LockStorage.InsertAsync(key, leaseId, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Acquired.Should().BeTrue();
        (await fixture.LockStorage.GetAsync(key, AbortToken)).Should().Be(leaseId);
        (await fixture.LockStorage.RemoveIfEqualAsync(key, leaseId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_issue_independent_fencing_tokens_per_resource()
    {
        // given
        var firstKey = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var secondKey = $"lock:{Faker.Random.AlphaNumeric(10)}";

        // when
        var first = await fixture.LockStorage.InsertAsync(
            firstKey,
            Guid.NewGuid().ToString("N"),
            TimeSpan.FromMinutes(5),
            AbortToken
        );
        var second = await fixture.LockStorage.InsertAsync(
            secondKey,
            Guid.NewGuid().ToString("N"),
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        first.FencingToken.Should().Be(new LockFencingToken(1));
        second.FencingToken.Should().Be(new LockFencingToken(1));
    }

    [Fact]
    public async Task should_insert_with_nx_atomically_under_concurrent_access()
    {
        // given
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var successCount = 0;
        var lockIds = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid().ToString("N")).ToList();

        // when
        await Parallel.ForEachAsync(lockIds, new ParallelOptions { MaxDegreeOfParallelism = 50 }, async (leaseId, _) =>
        {
            var result = await fixture.LockStorage.InsertAsync(key, leaseId, TimeSpan.FromMinutes(5), AbortToken);
            if (result.Acquired)
            {
                Interlocked.Increment(ref successCount);
            }
        });

        // then - only one should succeed
        successCount.Should().Be(1);
        var stored = await fixture.LockStorage.GetAsync(key, AbortToken);
        stored.Should().NotBeNullOrEmpty();
        lockIds.Should().Contain(stored!);
    }

    #endregion

    #region Expiration (PSETEX behavior)

    [Fact]
    public async Task should_set_expiration_on_insert()
    {
        // given
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var leaseId = Guid.NewGuid().ToString("N");
        var ttl = TimeSpan.FromMinutes(5);

        // when
        await fixture.LockStorage.InsertAsync(key, leaseId, ttl, AbortToken);

        // then
        var expiration = await fixture.LockStorage.GetExpirationAsync(key, AbortToken);
        expiration.Should().NotBeNull();
        expiration!.Value.TotalMinutes.Should().BeGreaterThan(4);
        expiration.Value.TotalMinutes.Should().BeLessThanOrEqualTo(5);
    }

    [Fact]
    public async Task should_expire_lock_after_ttl()
    {
        // given
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var leaseId = Guid.NewGuid().ToString("N");
        var ttl = TimeSpan.FromMilliseconds(100);
        await fixture.LockStorage.InsertAsync(key, leaseId, ttl, AbortToken);

        // when
        // real-wait: the 100 ms key expiry runs on Redis's own clock, which no fake clock moves
        await Task.Delay(200, AbortToken);

        // then
        var exists = await fixture.LockStorage.ExistsAsync(key, AbortToken);
        exists.Should().BeFalse();
    }

    [Fact]
    public async Task should_allow_reacquire_after_expiration()
    {
        // given
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var lockId1 = Guid.NewGuid().ToString("N");
        var lockId2 = Guid.NewGuid().ToString("N");
        await fixture.LockStorage.InsertAsync(key, lockId1, TimeSpan.FromMilliseconds(100), AbortToken);

        // when - wait for expiration
        // real-wait: the 100 ms key expiry runs on Redis's own clock, which no fake clock moves
        await Task.Delay(200, AbortToken);
        var result = await fixture.LockStorage.InsertAsync(key, lockId2, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Acquired.Should().BeTrue();
        var stored = await fixture.LockStorage.GetAsync(key, AbortToken);
        stored.Should().Be(lockId2);
    }

    [Fact]
    public async Task should_insert_without_expiration_when_ttl_is_null()
    {
        // given
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var leaseId = Guid.NewGuid().ToString("N");

        // when
        await fixture.LockStorage.InsertAsync(key, leaseId, ttl: null, AbortToken);

        // then
        var expiration = await fixture.LockStorage.GetExpirationAsync(key, AbortToken);
        expiration.Should().BeNull();
        var exists = await fixture.LockStorage.ExistsAsync(key, AbortToken);
        exists.Should().BeTrue();
    }

    #endregion

    #region RemoveIfEqualAsync (Lua script atomic compare-and-delete)

    [Fact]
    public async Task should_remove_when_lock_id_matches()
    {
        // given
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var leaseId = Guid.NewGuid().ToString("N");
        await fixture.LockStorage.InsertAsync(key, leaseId, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await fixture.LockStorage.RemoveIfEqualAsync(key, leaseId, AbortToken);

        // then
        result.Should().BeTrue();
        var exists = await fixture.LockStorage.ExistsAsync(key, AbortToken);
        exists.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_remove_when_lock_id_does_not_match()
    {
        // given
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var leaseId = Guid.NewGuid().ToString("N");
        var wrongLockId = Guid.NewGuid().ToString("N");
        await fixture.LockStorage.InsertAsync(key, leaseId, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await fixture.LockStorage.RemoveIfEqualAsync(key, wrongLockId, AbortToken);

        // then
        result.Should().BeFalse();
        var exists = await fixture.LockStorage.ExistsAsync(key, AbortToken);
        exists.Should().BeTrue();
        var stored = await fixture.LockStorage.GetAsync(key, AbortToken);
        stored.Should().Be(leaseId);
    }

    [Fact]
    public async Task should_not_remove_when_key_does_not_exist()
    {
        // given
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var leaseId = Guid.NewGuid().ToString("N");

        // when
        var result = await fixture.LockStorage.RemoveIfEqualAsync(key, leaseId, AbortToken);

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public async Task should_remove_atomically_with_lua_script()
    {
        // given - simulate concurrent removal attempts
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var leaseId = Guid.NewGuid().ToString("N");
        await fixture.LockStorage.InsertAsync(key, leaseId, TimeSpan.FromMinutes(5), AbortToken);

        var removeCount = 0;

        // when - multiple concurrent remove attempts
        await Parallel.ForEachAsync(
            Enumerable.Range(0, 20),
            new ParallelOptions { MaxDegreeOfParallelism = 20 },
            async (_, _) =>
            {
                var result = await fixture.LockStorage.RemoveIfEqualAsync(key, leaseId, AbortToken);
                if (result)
                {
                    Interlocked.Increment(ref removeCount);
                }
            }
        );

        // then - only one should succeed due to atomic Lua script
        removeCount.Should().Be(1);
    }

    #endregion

    #region ReplaceIfEqualAsync (Lua script atomic compare-and-swap)

    [Fact]
    public async Task should_replace_when_expected_id_matches()
    {
        // given
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var originalId = Guid.NewGuid().ToString("N");
        var newId = Guid.NewGuid().ToString("N");
        await fixture.LockStorage.InsertAsync(key, originalId, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await fixture.LockStorage.ReplaceIfEqualAsync(
            key,
            originalId,
            newId,
            TimeSpan.FromMinutes(10),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        var stored = await fixture.LockStorage.GetAsync(key, AbortToken);
        stored.Should().Be(newId);
    }

    [Fact]
    public async Task should_not_replace_when_expected_id_does_not_match()
    {
        // given
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var originalId = Guid.NewGuid().ToString("N");
        var wrongExpectedId = Guid.NewGuid().ToString("N");
        var newId = Guid.NewGuid().ToString("N");
        await fixture.LockStorage.InsertAsync(key, originalId, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await fixture.LockStorage.ReplaceIfEqualAsync(
            key,
            wrongExpectedId,
            newId,
            TimeSpan.FromMinutes(10),
            AbortToken
        );

        // then
        result.Should().BeFalse();
        var stored = await fixture.LockStorage.GetAsync(key, AbortToken);
        stored.Should().Be(originalId);
    }

    [Fact]
    public async Task should_update_expiration_on_replace()
    {
        // given
        var key = $"lock:{Faker.Random.AlphaNumeric(10)}";
        var originalId = Guid.NewGuid().ToString("N");
        var newId = Guid.NewGuid().ToString("N");
        await fixture.LockStorage.InsertAsync(key, originalId, TimeSpan.FromMinutes(1), AbortToken);

        // when
        await fixture.LockStorage.ReplaceIfEqualAsync(key, originalId, newId, TimeSpan.FromMinutes(30), AbortToken);

        // then
        var expiration = await fixture.LockStorage.GetExpirationAsync(key, AbortToken);
        expiration.Should().NotBeNull();
        expiration!.Value.TotalMinutes.Should().BeGreaterThan(25);
    }

    #endregion

    #region GetAllByPrefixAsync and GetCountAsync

    [Fact]
    public async Task should_get_all_locks_by_prefix()
    {
        // given
        var prefix = $"test-prefix-{Faker.Random.AlphaNumeric(5)}:";
        var key1 = $"{prefix}resource1";
        var key2 = $"{prefix}resource2";
        var lockId1 = Guid.NewGuid().ToString("N");
        var lockId2 = Guid.NewGuid().ToString("N");
        await fixture.LockStorage.InsertAsync(key1, lockId1, TimeSpan.FromMinutes(5), AbortToken);
        await fixture.LockStorage.InsertAsync(key2, lockId2, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await fixture.LockStorage.GetAllByPrefixAsync(prefix, AbortToken);

        // then
        result.Should().HaveCount(2);
        result.Should().ContainKey(key1).WhoseValue.Should().Be(lockId1);
        result.Should().ContainKey(key2).WhoseValue.Should().Be(lockId2);
    }

    [Fact]
    public async Task should_get_count_by_prefix()
    {
        // given
        var prefix = $"count-prefix-{Faker.Random.AlphaNumeric(5)}:";
        var key1 = $"{prefix}resource1";
        var key2 = $"{prefix}resource2";
        var key3 = $"{prefix}resource3";
        await fixture.LockStorage.InsertAsync(key1, "id1", TimeSpan.FromMinutes(5), AbortToken);
        await fixture.LockStorage.InsertAsync(key2, "id2", TimeSpan.FromMinutes(5), AbortToken);
        await fixture.LockStorage.InsertAsync(key3, "id3", TimeSpan.FromMinutes(5), AbortToken);

        // when
        var count = await fixture.LockStorage.GetCountAsync(prefix, AbortToken);

        // then
        count.Should().Be(3);
    }

    [Fact]
    public async Task should_filter_prefix_queries_with_glob_metacharacters_and_unicode_without_matching_other_prefixes()
    {
        // given
        var prefix = $"tenant:[a*?]-{{π}}-{Faker.Random.AlphaNumeric(4)}:";
        var matchingKey = $"{prefix}order-1";
        var siblingKey = $"tenant:a-{{π}}-{Faker.Random.AlphaNumeric(4)}:order-2";
        var matchingLeaseId = Guid.NewGuid().ToString("N");
        var siblingLeaseId = Guid.NewGuid().ToString("N");

        await fixture.LockStorage.InsertAsync(matchingKey, matchingLeaseId, TimeSpan.FromMinutes(5), AbortToken);
        await fixture.LockStorage.InsertAsync(siblingKey, siblingLeaseId, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var byPrefix = await fixture.LockStorage.GetAllByPrefixAsync(prefix, AbortToken);
        var withExpiration = await fixture.LockStorage.GetAllWithExpirationByPrefixAsync(prefix, AbortToken);
        var count = await fixture.LockStorage.GetCountAsync(prefix, AbortToken);

        // then
        byPrefix.Should().ContainSingle();
        byPrefix.Should().ContainKey(matchingKey).WhoseValue.Should().Be(matchingLeaseId);
        withExpiration.Should().ContainSingle();
        withExpiration.Should().ContainKey(matchingKey);
        withExpiration[matchingKey].LeaseId.Should().Be(matchingLeaseId);
        withExpiration[matchingKey].Ttl.Should().NotBeNull();
        count.Should().Be(1);
    }

    #endregion

    #region Lease-loss deadline

    [Fact]
    public async Task should_signal_lease_loss_while_redis_key_still_has_ttl_when_monitored_lease_is_not_renewed()
    {
        // given - a monitor-mode lease of 3s that nothing renews. Redis expires the key 3s after the acquire was
        // sent; the handle must report loss before that, while the key is still there.
        var provider = new DistributedLock(
            fixture.LockStorage,
            Substitute.For<IDistributedLockReleaseSignal>(),
            new DistributedLockOptions(),
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            TimeProvider.System,
            LoggerFactory.CreateLogger<DistributedLock>()
        );
        await using var handle = await provider.TryAcquireAsync(
            Faker.Random.AlphaNumeric(10),
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(3),
                Monitoring = LockMonitoringMode.Monitor,
            },
            AbortToken
        );
        handle.Should().NotBeNull();
        var lockKey = await _GetSingleKeyAsync("{hflock:*}:value");
        var lostSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = handle!.LostToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            lostSignal
        );

        // when
        await lostSignal.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        var remainingTtl = await fixture.ConnectionMultiplexer.GetDatabase().KeyTimeToLiveAsync(lockKey);

        // then
        remainingTtl.Should().NotBeNull("the key must still exist when the handle reports loss");
        remainingTtl!.Value.Should().BePositive();
    }

    [Fact]
    public async Task should_honor_mid_flight_cancellation_on_non_scripted_reads()
    {
        // given — a mocked IDatabase whose non-scripted operations stay stalled in flight
        var stalledTtl = new TaskCompletionSource<TimeSpan?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalledExists = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalledGet = new TaskCompletionSource<RedisValue>(TaskCreationOptions.RunContinuationsAsynchronously);

        var db = Substitute.For<IDatabase>();
        db.KeyTimeToLiveAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(stalledTtl.Task);
        db.KeyExistsAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(stalledExists.Task);
        db.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(stalledGet.Task);

        var endpoint = new System.Net.DnsEndPoint("localhost", 6379);
        var server = Substitute.For<IServer>();
        server.IsReplica.Returns(false);
        server.IsConnected.Returns(true);
        var encodedKey = Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes("cancel-prefix:item"));
        server
            .KeysAsync(
                Arg.Any<int>(),
                Arg.Any<RedisValue>(),
                Arg.Any<int>(),
                Arg.Any<long>(),
                Arg.Any<int>(),
                Arg.Any<CommandFlags>()
            )
            .Returns(_YieldSingleKey((RedisKey)("{hflock:" + encodedKey + "}:value")));

        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        multiplexer.GetEndPoints(Arg.Any<bool>()).Returns([endpoint]);
        multiplexer.GetServer(endpoint, Arg.Any<object?>()).Returns(server);

        var storage = new RedisDistributedLockStorage(multiplexer, fixture.ScriptsLoader);

        // when / then — cancelling mid-flight preempts every non-scripted read instead of hanging
        await _AssertCancelsMidFlightAsync(ct => storage.GetExpirationAsync("k", ct).AsTask());
        await _AssertCancelsMidFlightAsync(ct => storage.ExistsAsync("k", ct).AsTask());
        await _AssertCancelsMidFlightAsync(ct => storage.GetAsync("k", ct).AsTask());
        await _AssertCancelsMidFlightAsync(ct => storage.GetAllByPrefixAsync("cancel-prefix:", ct).AsTask());
        await _AssertCancelsMidFlightAsync(ct =>
            storage.GetAllWithExpirationByPrefixAsync("cancel-prefix:", ct).AsTask()
        );
    }

    private async Task _AssertCancelsMidFlightAsync<T>(Func<CancellationToken, Task<T>> operation)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var task = operation(cts.Token);
        task.IsCompleted.Should().BeFalse();

        await cts.CancelAsync();

        var act = async () => await task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static async IAsyncEnumerable<RedisKey> _YieldSingleKey(RedisKey key)
    {
        yield return key;
        await Task.CompletedTask;
    }

    #endregion

    private async Task<RedisKey> _GetSingleKeyAsync(string pattern)
    {
        var keys = new List<RedisKey>();

        foreach (var endpoint in fixture.ConnectionMultiplexer.GetEndPoints())
        {
            var server = fixture.ConnectionMultiplexer.GetServer(endpoint);
            if (server.IsReplica || !server.IsConnected)
            {
                continue;
            }

            await foreach (var key in server.KeysAsync(pattern: pattern).WithCancellation(AbortToken))
            {
                keys.Add(key);
            }
        }

        keys.Should().ContainSingle();

        return keys[0];
    }

    private static string _GetHashTag(RedisKey key)
    {
        var value = key.ToString();
        var start = value.IndexOf('{', StringComparison.Ordinal);
        var end = value.IndexOf('}', start + 1, StringComparison.Ordinal);

        return value[(start + 1)..end];
    }
}
