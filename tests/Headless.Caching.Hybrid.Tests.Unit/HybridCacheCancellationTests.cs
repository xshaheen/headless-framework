// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using NSubstitute.Extensions;

namespace Tests;

/// <summary>
/// What an operation leaves behind when its caller cancels while L2 works. Redis finishes a command it has already
/// received, so the cancellation arrives with the answer. When L2 holds the change, this node and the peers must stop
/// serving what it replaced. When L2 fails, the failure counts as it does for a caller that stayed.
/// </summary>
public sealed class HybridCacheCancellationTests : HybridCacheTestBase
{
    private const string _Prefix = "orders:";
    private const string _Key = "orders:1";
    private const string _OtherKey = "orders:2";
    private const string _BothKeys = "orders:1,orders:2";
    private const string _Tag = "customer:7";
    private const string _Everything = "*";

    private static readonly TimeSpan _Ttl = TimeSpan.FromMinutes(5);

    [Theory]
    [InlineData("upsert", 1, "new", _Key)]
    [InlineData("upsert", 0, null, _Key)]
    [InlineData("upsert-entry", 1, "new", _Key)]
    [InlineData("upsert-all", 2, "new", _BothKeys)]
    [InlineData("upsert-all", 1, null, _BothKeys)]
    [InlineData("try-insert", 1, "new", _Key)]
    [InlineData("try-insert-all", 2, "new", _BothKeys)]
    [InlineData("try-insert-all", 1, null, _BothKeys)]
    [InlineData("try-replace", 1, "new", _Key)]
    [InlineData("try-replace", 0, null, _Key)]
    [InlineData("try-replace-if-equal", 1, null, _Key)]
    [InlineData("try-replace-if-equal", 0, null, _Key)]
    [InlineData("increment", 1, null, _Key)]
    [InlineData("set-add", 1, null, _Key)]
    [InlineData("set-remove", 1, null, _Key)]
    [InlineData("set-remove", 0, null, null)]
    [InlineData("remove", 1, null, _Key)]
    [InlineData("remove", 0, null, null)]
    [InlineData("remove-if-equal", 1, null, _Key)]
    [InlineData("remove-if-equal", 0, null, null)]
    [InlineData("remove-all", 2, null, _BothKeys)]
    [InlineData("remove-all", 0, null, null)]
    [InlineData("remove-by-prefix", 2, null, _Prefix)]
    [InlineData("remove-by-prefix", 0, null, null)]
    [InlineData("expire", 1, null, _Key)]
    [InlineData("expire", 0, null, null)]
    [InlineData("refresh", 0, "old", null)]
    public async Task should_finish_the_write_when_the_caller_cancels_as_l2_answers(
        string operation,
        int changed,
        string? local,
        string? announced
    )
    {
        // given
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var delivered = new List<string>();
        var l1 = CreateLocalCache();
        await l1.UpsertAsync(_Key, "old", _Ttl, AbortToken);
        var l2 = _CreateRemote(() =>
        {
            caller.Cancel();
            return changed;
        });
        var cache = CreateHybridCache(l1, l2, backplane: _CreateBackplane(delivered));

        // when
        var result = await _WriteAsync(cache, operation, caller.Token);

        // then
        caller.IsCancellationRequested.Should().BeTrue();
        result.Should().Be(changed);
        (await l1.GetAsync<string>(_Key, AbortToken)).Value.Should().Be(local, "L2 has already answered");
        delivered.Should().Equal(announced is null ? [] : [announced]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_return_the_factory_value_when_the_caller_cancels_as_l2_answers(bool l2StoresEntries)
    {
        // given - an L2 like Redis stores the entry with its metadata, a plain one only the value
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var delivered = new List<string>();
        var l1 = CreateLocalCache();
        var l2 = l2StoresEntries
            ? CreateRemoteAdapter(options: _CancelInsideTheWrite(caller))
            : _CreateRemote(() =>
            {
                caller.Cancel();
                return 1;
            });
        var cache = CreateHybridCache(l1, l2, backplane: _CreateBackplane(delivered));

        // when
        var result = await cache.GetOrAddAsync(_Key, _ => new ValueTask<string?>("new"), _Ttl, caller.Token);

        // then
        caller.IsCancellationRequested.Should().BeTrue();
        result.Value.Should().Be("new");
        (await l1.GetAsync<string>(_Key, AbortToken)).Value.Should().Be("new");
        delivered.Should().Equal(_Key);
    }

    [Fact]
    public async Task should_reach_l2_and_the_peers_when_the_caller_cancels_after_l1_took_a_refresh()
    {
        // given - L2 lost the key, so the refresh competes for the expired copy on this node and is written here first
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var delivered = new List<string>();
        var l1 = CreateLocalCache(options: _CancelInsideTheWrite(caller));
        var l2 = CreateRemoteAdapter();
        var cache = CreateHybridCache(l1, l2, backplane: _CreateBackplane(delivered));
        var options = CreateFailSafeOptions(duration: TimeSpan.FromMinutes(1));
        await cache.GetOrAddAsync(_Key, _ => new ValueTask<string?>("old"), options, AbortToken);
        await l2.RemoveAsync(_Key, AbortToken);
        FakeTime.Advance(TimeSpan.FromMinutes(2));
        delivered.Clear();

        // when
        var result = await cache.GetOrAddAsync(_Key, _ => new ValueTask<string?>("new"), options, caller.Token);

        // then
        caller.IsCancellationRequested.Should().BeTrue();
        result.Value.Should().Be("new");
        (await l2.GetAsync<string>(_Key, AbortToken)).Value.Should().Be("new");
        delivered.Should().Equal(_Key);
    }

    [Theory]
    [InlineData("upsert", 1, _Key)]
    [InlineData("upsert-all", 2, _BothKeys)]
    public async Task should_reach_l2_and_the_peers_when_the_caller_cancels_after_l1_took_a_background_write(
        string operation,
        int changed,
        string announced
    )
    {
        // given - auto-recovery reads a single key back from L1 before the L2 write is detached
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var delivered = new List<string>();
        var l1 = CreateLocalCache(options: _CancelInsideTheWrite(caller));
        var l2 = CreateRemoteAdapter();
        var cache = CreateHybridCache(
            l1,
            l2,
            new HybridCacheOptions { AllowBackgroundDistributedCacheOperations = true, EnableAutoRecovery = true },
            _CreateBackplane(delivered)
        );

        // when
        var result = await _WriteAsync(cache, operation, caller.Token);

        // then - the in-memory L2 answers inline, so the detached write has landed
        caller.IsCancellationRequested.Should().BeTrue();
        result.Should().Be(changed);
        (await l2.GetCountAsync(_Prefix, AbortToken)).Should().Be(changed);
        delivered.Should().Equal(announced);
    }

    [Theory]
    [InlineData("upsert-all", _BothKeys)]
    [InlineData("try-insert-all", _BothKeys)]
    [InlineData("remove-all", _BothKeys)]
    [InlineData("remove-by-prefix", _Prefix)]
    public async Task should_drop_every_key_here_and_on_the_peers_when_the_caller_cancels_a_bulk_write_midway(
        string operation,
        string announced
    )
    {
        // given - L2 stops between two batches, as a Redis prefix sweep does, so some keys may have changed already
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var delivered = new List<string>();
        var l1 = CreateLocalCache();
        await l1.UpsertAsync(_Key, "old", _Ttl, AbortToken);
        await l1.UpsertAsync(_OtherKey, "old", _Ttl, AbortToken);
        var l2 = _CreateRemote(() =>
        {
            caller.Cancel();
            throw new OperationCanceledException(caller.Token);
        });
        var cache = CreateHybridCache(l1, l2, _WithCircuitBreaker(), _CreateBackplane(delivered));

        // when
        var act = async () => await _WriteAsync(cache, operation, caller.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await l1.GetCountAsync(_Prefix, AbortToken)).Should().Be(0);
        delivered.Should().Equal(announced);

        // An open circuit would keep the next read away from L2
        l2.ClearReceivedCalls();
        await cache.GetAsync<string>(_Key, AbortToken);
        l2.ReceivedCalls().Should().NotBeEmpty("a caller that leaves says nothing about the health of L2");
    }

    [Theory]
    [InlineData("upsert", 1, "new", _Key)]
    [InlineData("upsert-entry", 1, "new", _Key)]
    [InlineData("upsert-all", 2, "new", _BothKeys)]
    [InlineData("try-insert", 0, "old", null)]
    [InlineData("try-insert-all", null, null, _BothKeys)]
    [InlineData("try-replace", 0, null, null)]
    [InlineData("try-replace-if-equal", null, null, null)]
    [InlineData("increment", null, null, null)]
    [InlineData("set-add", null, null, null)]
    [InlineData("set-remove", null, null, null)]
    [InlineData("remove", null, null, null)]
    [InlineData("remove-if-equal", null, null, null)]
    [InlineData("remove-all", null, null, _BothKeys)]
    [InlineData("remove-by-prefix", null, null, _Prefix)]
    [InlineData("remove-by-tag", 0, null, _Tag)]
    [InlineData("expire", null, null, null)]
    [InlineData("clear", 0, null, _Everything)]
    [InlineData("flush", 0, null, _Everything)]
    public async Task should_open_the_circuit_when_l2_fails_a_write_after_its_caller_cancelled(
        string operation,
        int? changed,
        string? local,
        string? announced
    )
    {
        // given - the Redis client takes no token, so its timeout reaches a caller that has already cancelled
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var delivered = new List<string>();
        var l1 = CreateLocalCache();
        await l1.UpsertEntryAsync(_Key, "old", new CacheEntryOptions { Duration = _Ttl, Tags = [_Tag] }, AbortToken);
        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
        var l2 = _CreateRemote(() =>
        {
            caller.Cancel();
            throw new TimeoutException("l2 timed out");
        });
        var cache = CreateHybridCache(l1, l2, _WithCircuitBreaker(), _CreateBackplane(delivered));

        // when
        var act = async () => await _WriteAsync(cache, operation, caller.Token);

        // then - only a bulk insert ends differently for a caller that stayed: it returns 0 and keeps the L1 entries
        if (changed is null)
        {
            await act.Should().ThrowAsync<TimeoutException>();
        }
        else
        {
            (await act()).Should().Be(changed);
        }

        caller.IsCancellationRequested.Should().BeTrue();
        (await l1.GetAsync<string>(_Key, AbortToken)).Value.Should().Be(local);
        delivered.Should().Equal(announced is null ? [] : [announced]);

        l2.ClearReceivedCalls();
        await cache.GetAsync<string>("orders:3", AbortToken);
        l2.ReceivedCalls().Should().BeEmpty("the failed write opened the circuit");
    }

    [Theory]
    [InlineData("get", false)]
    [InlineData("get", true)]
    [InlineData("get-or-add", false)]
    [InlineData("get-or-add", true)]
    public async Task should_cancel_the_caller_and_open_the_circuit_when_l2_fails_a_read_after_its_caller_cancelled(
        string operation,
        bool hasReadTimeout
    )
    {
        // given
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var options = _WithCircuitBreaker();
        options.DistributedCacheHardTimeout = hasReadTimeout ? TimeSpan.FromSeconds(5) : Timeout.InfiniteTimeSpan;
        var (cache, _, l2, _) = CreateTogglableCache(options);
        l2.FailReads = true;
        l2.BeforeFailure = caller.Cancel;
        var factoryRuns = 0;

        // when
        var act = async () =>
            operation is "get"
                ? await cache.GetAsync<string>(_Key, caller.Token)
                : await cache.GetOrAddAsync(_Key, runFactory, _Ttl, caller.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        factoryRuns.Should().Be(0, "nobody waits for the value");

        var attempts = l2.ReadAttempts;
        await cache.GetAsync<string>(_OtherKey, AbortToken);
        l2.ReadAttempts.Should().Be(attempts, "the failed read opened the circuit");

        ValueTask<string?> runFactory(CancellationToken cancellationToken)
        {
            factoryRuns++;
            return new ValueTask<string?>("new");
        }
    }

    [Theory]
    [InlineData("upsert", "new")]
    [InlineData("remove", null)]
    [InlineData("expire", null)]
    [InlineData("remove-by-tag", null)]
    [InlineData("clear", null)]
    [InlineData("flush", null)]
    public async Task should_replay_a_write_that_l2_failed_after_its_caller_cancelled(string operation, string? stored)
    {
        // given
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var (cache, _, l2, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        await cache.UpsertEntryAsync(_Key, "old", new CacheEntryOptions { Duration = _Ttl, Tags = [_Tag] }, AbortToken);
        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
        l2.FailWrites = true;
        l2.FailMarkerBumps = true;
        l2.BeforeFailure = caller.Cancel;

        // when
        await _WriteAsync(cache, operation, caller.Token);

        l2.FailWrites = false;
        l2.FailMarkerBumps = false;
        FakeTime.Advance(TimeSpan.FromSeconds(5));
        await cache.RecoveryQueue!.ProcessAsync(AbortToken);

        // then
        caller.IsCancellationRequested.Should().BeTrue();
        (await l2.GetAsync<string>(_Key, AbortToken)).Value.Should().Be(stored, "the other nodes read it from L2");
    }

    // The marker never reaches L2 and nothing replays it, so only this node's own view of L2 keeps the old value out.
    [Theory]
    [InlineData("remove-by-tag")]
    [InlineData("clear")]
    public async Task should_not_read_the_old_value_here_when_the_caller_cancels_before_l2_is_marked(string operation)
    {
        // given
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var backplane = Substitute.For<IHybridCacheBackplane>();
        var (cache, _, _, _) = CreateTogglableCache(backplane: backplane);
        await cache.UpsertEntryAsync(_Key, "old", new CacheEntryOptions { Duration = _Ttl, Tags = [_Tag] }, AbortToken);
        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
        backplane
            .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                caller.Cancel();
                return ValueTask.FromCanceled(caller.Token);
            });

        // when
        var act = async () => await _WriteAsync(cache, operation, caller.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await cache.GetAsync<string>(_Key, AbortToken)).HasValue.Should().BeFalse();
    }

    // This node marks its view of L2 first. A cancel right after that must not leave the old value in L1.
    [Fact]
    public async Task should_wipe_l1_when_the_caller_cancels_between_the_two_tiers_of_a_flush()
    {
        // given
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var l1 = CreateLocalCache();
        await l1.UpsertAsync(_Key, "old", _Ttl, AbortToken);
        var l2 = Substitute.For<IRemoteCache, ISeedableTagMarkerCache>();
        ((ISeedableTagMarkerCache)l2)
            .When(markers => markers.SeedRemoveMarker(Arg.Any<DateTimeOffset>()))
            .Do(_ => caller.Cancel());
        var cache = CreateHybridCache(l1, l2, backplane: _CreateBackplane([]));

        // when
        var act = async () => await _WriteAsync(cache, "flush", caller.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await l1.GetAsync<string>(_Key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_stop_the_l2_write_when_the_caller_cancels_and_l1_took_no_new_value(bool restamp)
    {
        // given - L2 lost the key, so the write competes for the expired copy on this node. A restamp only extends that
        // copy, and the other write skips L1.
        var (cache, l1, l2, _) = CreateGatedCache();
        await PlantEntryAsync(l1, _Key, "old", TimeSpan.FromMinutes(-1), TimeSpan.FromMinutes(4));
        var store = (IFactoryCacheStore)cache;
        var stale = await store.TryGetEntryAsync<string>(_Key, cancellationToken: AbortToken);
        var now = FakeTime.GetUtcNow().UtcDateTime;
        var write = new CacheStoreEntryWrite<string>
        {
            Value = restamp ? stale.Value : "new",
            IsNull = false,
            LogicalExpiresAt = now.AddSeconds(30),
            PhysicalExpiresAt = now.AddMinutes(4),
            IsRestamp = restamp,
            SkipMemoryCacheWrite = !restamp,
            ExpectedConcurrencyStamp = stale.ConcurrencyStamp,
        };
        l2.WriteGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        // when
        var pending = store.SetEntryAsync(_Key, in write, caller.Token).AsTask();
        await l2.WriteStarted.Task.Bounded();
        await caller.CancelAsync();
        var act = async () => await pending.Bounded();

        // then - a refresh holds the key's lock until this write returns
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    #region Test Helpers

    // Answers every write with the number of keys it changed, whatever shape the operation reports it in.
    private static IRemoteCache _CreateRemote(Func<int> answer)
    {
        var l2 = Substitute.For<IRemoteCache>();
        l2.ReturnsForAll(_ => ValueTask.FromResult(answer() > 0));
        l2.ReturnsForAll(_ => ValueTask.FromResult(answer()));
        l2.ReturnsForAll(_ => ValueTask.FromResult((long)answer()));
        l2.ReturnsForAll(_ =>
        {
            answer();
            return ValueTask.CompletedTask;
        });
        return l2;
    }

    private static HybridCacheOptions _WithCircuitBreaker()
    {
        return new HybridCacheOptions { DistributedCacheCircuitBreakerDuration = TimeSpan.FromSeconds(30) };
    }

    // An in-memory cache calls its size calculator inside the write, after it has checked the token.
    private static InMemoryCacheOptions _CancelInsideTheWrite(CancellationTokenSource caller)
    {
        return new InMemoryCacheOptions
        {
            SizeCalculator = value =>
            {
                if (value is "new")
                {
                    caller.Cancel();
                }

                return 1;
            },
        };
    }

    // Like the Redis and messaging backplanes, which send nothing for a caller that has already cancelled.
    private static IHybridCacheBackplane _CreateBackplane(List<string> delivered)
    {
        var backplane = Substitute.For<IHybridCacheBackplane>();
        backplane
            .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                var message = call.Arg<CacheInvalidationMessage>();
                delivered.Add(
                    message.Key ?? message.Prefix ?? message.Tag ?? string.Join(',', message.Keys ?? [_Everything])
                );

                return ValueTask.CompletedTask;
            });
        return backplane;
    }

    private static async Task<long> _WriteAsync(HybridCache cache, string operation, CancellationToken token)
    {
        string[] keys = [_Key, _OtherKey];
        var values = keys.ToDictionary(key => key, _ => "new", StringComparer.Ordinal);

        return operation switch
        {
            "upsert" => count(await cache.UpsertAsync(_Key, "new", _Ttl, token)),
            "upsert-entry" => count(
                await cache.UpsertEntryAsync(_Key, "new", new CacheEntryOptions { Duration = _Ttl }, token)
            ),
            "upsert-all" => await cache.UpsertAllAsync(values, _Ttl, token),
            "try-insert" => count(await cache.TryInsertAsync(_Key, "new", _Ttl, token)),
            "try-insert-all" => await cache.TryInsertAllAsync(values, _Ttl, token),
            "try-replace" => count(await cache.TryReplaceAsync(_Key, "new", _Ttl, token)),
            "try-replace-if-equal" => count(await cache.TryReplaceIfEqualAsync(_Key, "old", "new", _Ttl, token)),
            "increment" => await cache.IncrementAsync(_Key, 1L, _Ttl, token),
            "set-add" => await cache.SetAddAsync<string>(_Key, ["new"], _Ttl, token),
            "set-remove" => await cache.SetRemoveAsync<string>(_Key, ["new"], _Ttl, token),
            "remove" => count(await cache.RemoveAsync(_Key, token)),
            "remove-if-equal" => count(await cache.RemoveIfEqualAsync(_Key, "old", token)),
            "remove-all" => await cache.RemoveAllAsync(keys, token),
            "remove-by-prefix" => await cache.RemoveByPrefixAsync(_Prefix, token),
            "remove-by-tag" => await none(cache.RemoveByTagAsync(_Tag, token)),
            "expire" => count(await cache.ExpireAsync(_Key, token)),
            "refresh" => await none(cache.RefreshAsync(_Key, token)),
            "clear" => await none(cache.ClearAsync(token)),
            "flush" => await none(cache.FlushAsync(token)),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };

        static long count(bool changed) => changed ? 1 : 0;

        static async ValueTask<long> none(ValueTask write)
        {
            await write;
            return 0;
        }
    }

    #endregion
}
