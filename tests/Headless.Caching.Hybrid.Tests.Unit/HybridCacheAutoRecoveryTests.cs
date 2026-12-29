// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests;

public sealed class HybridCacheAutoRecoveryTests : HybridCacheTestBase
{
    private static readonly TimeSpan _Delay = TimeSpan.FromSeconds(5);

    private async ValueTask _AdvanceAndProcessAsync(HybridCache cache)
    {
        FakeTime.Advance(_Delay);
        await cache.RecoveryQueue!.ProcessAsync(AbortToken);
    }

    private async ValueTask _OpenCircuitAsync(HybridCache cache, TogglableRemoteCache l2)
    {
        var primer = Faker.Random.AlphaNumeric(10);
        await l2.UpsertAsync(primer, 1, TimeSpan.FromMinutes(5), AbortToken);
        l2.FailReads = true;
        await cache.GetAsync<int>(primer, AbortToken);
        l2.FailReads = false;
    }

    [Theory]
    [InlineData("upsert")]
    [InlineData("upsert-all")]
    [InlineData("remove-all")]
    public async Task should_propagate_l2_write_failure_when_auto_recovery_disabled(string operation)
    {
        // given — default options: auto-recovery off (bulk ops are also never captured by auto-recovery)
        var (cache, _, l2, _) = CreateTogglableCache();
        l2.FailWrites = true;

        // when
        Func<Task> act = operation switch
        {
            "upsert" => async () =>
                await cache.UpsertAsync(
                    Faker.Random.AlphaNumeric(10),
                    Faker.Random.Int(),
                    TimeSpan.FromMinutes(5),
                    AbortToken
                ),
            "upsert-all" => async () =>
                await cache.UpsertAllAsync(
                    new Dictionary<string, int>(StringComparer.Ordinal) { ["a"] = 1, ["b"] = 2 },
                    TimeSpan.FromMinutes(5),
                    AbortToken
                ),
            "remove-all" => async () => await cache.RemoveAllAsync(["a", "b"], AbortToken),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };

        // then
        await act.Should().ThrowAsync<InvalidOperationException>();
        cache.RecoveryQueue.Should().BeNull();
    }

    [Fact]
    public async Task should_queue_failed_factory_write_and_replay_when_l2_recovers()
    {
        // given
        var (cache, l1, l2, publisher) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        l2.FailWrites = true;
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();

        // when — factory write fails against L2 but caller succeeds against L1
        var result = await cache.GetOrAddAsync(
            key,
            _ => new ValueTask<int?>(value),
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        result.Value.Should().Be(value);
        (await l1.GetAsync<int>(key, AbortToken)).Value.Should().Be(value);
        (await l2.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        cache.RecoveryQueue!.Count.Should().Be(1);

        // when — L2 recovers and replay runs
        l2.FailWrites = false;
        await _AdvanceAndProcessAsync(cache);

        // then — replay landed in L2, queue drained, key invalidation republished (live + post-replay)
        (await l2.GetAsync<int>(key, AbortToken)).Value.Should().Be(value);
        cache.RecoveryQueue.Count.Should().Be(0);
        await publisher
            .Received(2)
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Key == key), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_drop_queued_set_when_l1_entry_changed_before_replay()
    {
        // given — queued Set whose L1 entry is replaced (different physical stamp) before replay
        var (cache, l1, l2, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        l2.FailWrites = true;
        var key = Faker.Random.AlphaNumeric(10);
        await cache.GetOrAddAsync(key, _ => new ValueTask<int?>(1), TimeSpan.FromMinutes(5), AbortToken);
        cache.RecoveryQueue!.Count.Should().Be(1);
        var failedAttempts = l2.SetEntryAttempts;

        await PlantEntryAsync(l1, key, 2, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));

        // when — L2 recovers and pass runs
        l2.FailWrites = false;
        await _AdvanceAndProcessAsync(cache);

        // then — obsolete item dropped silently; stale value not written to L2
        cache.RecoveryQueue.Count.Should().Be(0);
        (await l2.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        l2.SetEntryAttempts.Should().Be(failedAttempts, "the obsolete item must not be replayed against L2");
    }

    [Fact]
    public async Task should_not_attempt_replay_again_before_barrier_elapses()
    {
        // given — two queued items, L2 stays down
        var (cache, _, l2, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        l2.FailWrites = true;
        await cache.GetOrAddAsync("key-1", _ => new ValueTask<int?>(1), TimeSpan.FromMinutes(5), AbortToken);
        await cache.GetOrAddAsync("key-2", _ => new ValueTask<int?>(2), TimeSpan.FromMinutes(5), AbortToken);
        l2.SetEntryAttempts.Should().Be(2);

        // when — first pass attempts every queued item (continue-on-failure)
        await _AdvanceAndProcessAsync(cache);
        l2.SetEntryAttempts.Should().Be(4, "the pass attempts every queued item, not just the first");

        // and — another pass before barrier elapses attempts nothing
        await cache.RecoveryQueue!.ProcessAsync(AbortToken);
        l2.SetEntryAttempts.Should().Be(4, "no replay attempt is allowed before the barrier elapses");

        // and — once barrier elapses, both items are attempted again
        await _AdvanceAndProcessAsync(cache);
        l2.SetEntryAttempts.Should().Be(6);
    }

    [Fact]
    public async Task should_drop_item_after_max_retries_and_keep_processing()
    {
        // given — L2 stays down and retry budget is 2
        var (cache, _, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { EnableAutoRecovery = true, AutoRecoveryMaxRetries = 2 }
        );
        l2.FailWrites = true;
        await cache.GetOrAddAsync(
            Faker.Random.AlphaNumeric(10),
            _ => new ValueTask<int?>(1),
            TimeSpan.FromMinutes(5),
            AbortToken
        );
        cache.RecoveryQueue!.Count.Should().Be(1);

        // when — two failed replay passes exhaust budget
        await _AdvanceAndProcessAsync(cache);
        await _AdvanceAndProcessAsync(cache);

        // then — dropped, and the loop keeps processing newer items
        cache.RecoveryQueue.Count.Should().Be(0);

        var otherKey = Faker.Random.AlphaNumeric(10);
        var otherValue = Faker.Random.Int();
        await cache.UpsertAsync(otherKey, otherValue, TimeSpan.FromMinutes(5), AbortToken);
        cache.RecoveryQueue.Count.Should().Be(1);

        l2.FailWrites = false;
        await _AdvanceAndProcessAsync(cache);
        cache.RecoveryQueue.Count.Should().Be(0);
        (await l2.GetAsync<int>(otherKey, AbortToken)).Value.Should().Be(otherValue);
    }

    [Fact]
    public async Task should_evict_earliest_expiry_item_when_queue_full()
    {
        // given — capacity for two items
        var (cache, _, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { EnableAutoRecovery = true, AutoRecoveryMaxItems = 2 }
        );
        l2.FailWrites = true;

        // when — three failed writes with distinct expirations
        await cache.GetOrAddAsync("key-10m", _ => new ValueTask<int?>(1), TimeSpan.FromMinutes(10), AbortToken);
        await cache.GetOrAddAsync("key-5m", _ => new ValueTask<int?>(2), TimeSpan.FromMinutes(5), AbortToken);
        await cache.GetOrAddAsync("key-15m", _ => new ValueTask<int?>(3), TimeSpan.FromMinutes(15), AbortToken);

        // then — earliest-expiring item was evicted
        cache.RecoveryQueue!.Count.Should().Be(2);
        cache.RecoveryQueue.Contains("key-10m").Should().BeTrue();
        cache.RecoveryQueue.Contains("key-5m").Should().BeFalse("the earliest-expiring item is the eviction victim");
        cache.RecoveryQueue.Contains("key-15m").Should().BeTrue();
    }

    [Theory]
    [InlineData(1, 0, false)] // newer foreign invalidation wins -> drops queued item & invalidates L1
    [InlineData(-1, 1, true)] // older foreign invalidation loses -> keeps queued item & L1 value
    public async Task should_resolve_foreign_invalidation_against_queued_local_op_by_timestamp(
        int timestampOffsetSeconds,
        int expectedQueueCount,
        bool expectL1Retained
    )
    {
        // given — a queued local write
        var (cache, l1, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { EnableAutoRecovery = true, InstanceId = "instance-1" }
        );
        l2.FailWrites = true;
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();
        await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);
        cache.RecoveryQueue!.Count.Should().Be(1);

        // when — peer invalidation arrives with newer (+1s) or older (-1s) timestamp
        await cache.HandleInvalidationAsync(
            new CacheInvalidationMessage
            {
                InstanceId = "instance-2",
                Key = key,
                Timestamp = FakeTime.GetUtcNow().AddSeconds(timestampOffsetSeconds),
            },
            AbortToken
        );

        // then
        cache.RecoveryQueue.Count.Should().Be(expectedQueueCount);
        var l1Entry = await l1.GetAsync<int>(key, AbortToken);
        l1Entry.HasValue.Should().Be(expectL1Retained);

        if (expectL1Retained)
        {
            l1Entry.Value.Should().Be(value);
        }
    }

    [Fact]
    public async Task should_keep_and_replay_a_newer_queued_write_when_a_foreign_prefix_removal_arrives_late()
    {
        // given: a peer removed the prefix, then this node wrote one of its keys while L2 was down
        var (cache, l1, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { EnableAutoRecovery = true, InstanceId = "instance-1" }
        );
        var removedAt = FakeTime.GetUtcNow();
        await l1.UpsertAsync("orders:stale", 1, TimeSpan.FromMinutes(5), AbortToken);
        FakeTime.Advance(TimeSpan.FromSeconds(1));
        l2.FailWrites = true;
        await cache.UpsertAsync("orders:newer", 2, TimeSpan.FromMinutes(5), AbortToken);

        // when
        await cache.HandleInvalidationAsync(
            new CacheInvalidationMessage
            {
                InstanceId = "instance-2",
                Prefix = "orders:",
                Timestamp = removedAt,
            },
            AbortToken
        );

        // then: only the entry the removal is newer than goes, and the queued write still reaches L2
        (await l1.GetAsync<int>("orders:stale", AbortToken)).HasValue.Should().BeFalse();
        (await l1.GetAsync<int>("orders:newer", AbortToken)).Value.Should().Be(2);

        l2.FailWrites = false;
        await _AdvanceAndProcessAsync(cache);
        (await l2.GetAsync<int>("orders:newer", AbortToken)).Value.Should().Be(2);
    }

    [Fact]
    public async Task should_queue_failed_publish_and_republish_on_recovery()
    {
        // given — L2 healthy, backplane down for the first publish
        var failPublish = true;
        var publisher = CreateToggleableBackplane(() => failPublish);
        var (cache, _, l2, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true }, publisher);
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();

        // when — write succeeds, publish fails
        await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);
        (await l2.GetAsync<int>(key, AbortToken)).Value.Should().Be(value);
        cache.RecoveryQueue!.Count.Should().Be(1);

        // and — backplane recovers and cadence elapses
        failPublish = false;
        await _AdvanceAndProcessAsync(cache);

        // then
        cache.RecoveryQueue.Count.Should().Be(0);
        await publisher
            .Received(2)
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Key == key), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_queue_failed_remove_and_replay_when_l2_recovers()
    {
        // given — key exists in both tiers
        var (cache, l1, l2, publisher) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();
        await l1.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);
        await l2.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);

        // when — L2 remove fails
        l2.FailWrites = true;
        var removed = await cache.RemoveAsync(key, AbortToken);

        // then
        removed.Should().BeTrue();
        (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        (await l2.GetAsync<int>(key, AbortToken)).HasValue.Should().BeTrue("the L2 removal is still pending");
        cache.RecoveryQueue!.Count.Should().Be(1);

        // when — L2 recovers and replays
        l2.FailWrites = false;
        await _AdvanceAndProcessAsync(cache);

        // then
        cache.RecoveryQueue.Count.Should().Be(0);
        (await l2.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        await publisher
            .Received(2)
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Key == key), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_keep_set_members_added_after_a_queued_remove()
    {
        // given - a remove that never reached L2 still waits for replay
        var (cache, _, l2, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        var key = Faker.Random.AlphaNumeric(10);
        l2.FailWrites = true;
        await cache.RemoveAsync(key, AbortToken);
        l2.FailWrites = false;
        cache.RecoveryQueue!.GetKind(key).Should().Be(HybridCacheRecoveryKind.Remove);

        // when
        await cache.SetAddAsync<string>(key, ["a", "b"], TimeSpan.FromMinutes(5), AbortToken);
        await _AdvanceAndProcessAsync(cache);

        // then
        (await cache.GetAllSetMembersAsync<string>(key, AbortToken)).Value.Should().BeEquivalentTo("a", "b");
        cache.RecoveryQueue.Count.Should().Be(0);
    }

    [Theory]
    [InlineData("set-add", new string?[0], 5)]
    [InlineData("set-add", new string?[] { null }, 5)]
    [InlineData("set-add", new[] { "c" }, 0)]
    [InlineData("set-remove", new[] { "a" }, 5)]
    public async Task should_replay_queued_remove_when_a_later_set_operation_stores_no_member(
        string operation,
        string?[] members,
        int minutes
    )
    {
        // given - L2 still holds the set that the queued remove is about
        var (cache, _, l2, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        var key = Faker.Random.AlphaNumeric(10);
        await l2.SetAddAsync<string>(key, ["a", "b"], TimeSpan.FromMinutes(5), AbortToken);
        l2.FailWrites = true;
        await cache.RemoveAsync(key, AbortToken);
        l2.FailWrites = false;

        // when
        _ = operation switch
        {
            "set-add" => await cache.SetAddAsync(key, members, TimeSpan.FromMinutes(minutes), AbortToken),
            "set-remove" => await cache.SetRemoveAsync(key, members, TimeSpan.FromMinutes(minutes), AbortToken),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };
        await _AdvanceAndProcessAsync(cache);

        // then
        (await l2.ExistsAsync(key, AbortToken)).Should().BeFalse("nothing was stored after the remove");
    }

    [Fact]
    public async Task should_queue_failed_publish_of_a_set_add_and_republish_on_recovery()
    {
        // given
        var failPublish = true;
        var publisher = CreateToggleableBackplane(() => failPublish);
        var (cache, _, _, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true }, publisher);
        var key = Faker.Random.AlphaNumeric(10);

        // when
        await cache.SetAddAsync<string>(key, ["a"], TimeSpan.FromMinutes(5), AbortToken);
        cache.RecoveryQueue!.GetKind(key).Should().Be(HybridCacheRecoveryKind.PublishInvalidation);
        failPublish = false;
        await _AdvanceAndProcessAsync(cache);

        // then
        cache.RecoveryQueue.Count.Should().Be(0);
        await publisher
            .Received(2)
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Key == key), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_keep_queued_remove_when_an_empty_set_add_cannot_publish_during_its_replay()
    {
        // given - L2 and the backplane are down, and the replay of a queued remove waits for L2
        var key = Faker.Random.AlphaNumeric(10);
        var replayAnswer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var l2 = Substitute.For<IRemoteCache>();
        l2.RemoveAsync(key, Arg.Any<CancellationToken>())
            .Returns(
                _ => ValueTask.FromException<bool>(new InvalidOperationException("L2 is down")),
                _ => new ValueTask<bool>(replayAnswer.Task)
            );
        var cache = CreateHybridCache(
            CreateLocalCache(),
            l2,
            new HybridCacheOptions { EnableAutoRecovery = true },
            CreateFaultingBackplane()
        );
        await cache.RemoveAsync(key, AbortToken);
        var pass = cache.RecoveryQueue!.ProcessAsync(AbortToken);
        pass.IsCompleted.Should().BeFalse("the replay waits for L2");

        // when
        await cache.SetAddAsync<string>(key, [], TimeSpan.FromMinutes(5), AbortToken);
        replayAnswer.SetException(new InvalidOperationException("L2 is still down"));
        await pass;

        // then
        cache
            .RecoveryQueue.GetKind(key)
            .Should()
            .Be(HybridCacheRecoveryKind.Remove, "the remove has not reached L2 yet");
    }

    [Fact]
    public async Task should_tell_the_peers_when_the_caller_cancels_a_set_add_that_dropped_a_waiting_publish()
    {
        // given - the peers missed an earlier change of the key, and its message waits for replay
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var key = Faker.Random.AlphaNumeric(10);
        var failPublish = true;
        var delivered = new List<string?>();
        var publisher = Substitute.For<IHybridCacheBackplane>();
        publisher
            .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>())
            .Returns(call => publish(call.Arg<CacheInvalidationMessage>(), call.Arg<CancellationToken>()));
        var l2 = Substitute.For<IRemoteCache>();
        l2.RemoveAsync(key, Arg.Any<CancellationToken>()).Returns(true);
        l2.SetAddAsync(key, Arg.Any<IEnumerable<string>>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(_ => applyThenCancel());
        var cache = CreateHybridCache(
            CreateLocalCache(),
            l2,
            new HybridCacheOptions { EnableAutoRecovery = true },
            publisher
        );
        await cache.RemoveAsync(key, AbortToken);
        cache.RecoveryQueue!.GetKind(key).Should().Be(HybridCacheRecoveryKind.PublishInvalidation);
        failPublish = false;

        // when
        await cache.SetAddAsync<string>(key, ["a"], TimeSpan.FromMinutes(5), caller.Token);

        // then
        delivered.Should().Equal(key);

        // Like the messaging backplane, which sends nothing for a caller that has already canceled.
        ValueTask publish(CacheInvalidationMessage message, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (failPublish)
            {
                throw new InvalidOperationException("The backplane is down");
            }

            delivered.Add(message.Key);
            return ValueTask.CompletedTask;
        }

        long applyThenCancel()
        {
            caller.Cancel();
            return 1;
        }
    }

    [Fact]
    public async Task should_not_displace_queued_value_op_when_publish_fails_for_same_key()
    {
        // given — full outage: L2 writes and publishes both fail
        var (cache, _, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { EnableAutoRecovery = true },
            CreateFaultingBackplane()
        );
        l2.FailWrites = true;
        var key = Faker.Random.AlphaNumeric(10);

        // when
        await cache.UpsertAsync(key, Faker.Random.Int(), TimeSpan.FromMinutes(5), AbortToken);

        // then — value op survives; failed publish is subsumed
        cache.RecoveryQueue!.Count.Should().Be(1);
        cache.RecoveryQueue.GetKind(key).Should().Be(HybridCacheRecoveryKind.SetEntry);
    }

    [Fact]
    public async Task should_replace_queued_publish_when_value_op_queued_for_same_key()
    {
        // given — backplane-only outage queues a publish for the key
        var (cache, _, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { EnableAutoRecovery = true },
            CreateFaultingBackplane()
        );
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(key, Faker.Random.Int(), TimeSpan.FromMinutes(5), AbortToken);
        cache.RecoveryQueue!.GetKind(key).Should().Be(HybridCacheRecoveryKind.PublishInvalidation);

        // when — later write fails against L2 too
        l2.FailWrites = true;
        await cache.UpsertAsync(key, Faker.Random.Int(), TimeSpan.FromMinutes(5), AbortToken);

        // then — last intent wins: value op replaced queued publish
        cache.RecoveryQueue.Count.Should().Be(1);
        cache.RecoveryQueue.GetKind(key).Should().Be(HybridCacheRecoveryKind.SetEntry);
    }

    [Fact]
    public async Task should_skip_l2_and_queue_recovery_when_remove_and_expire_run_while_circuit_is_open()
    {
        // given — breaker + auto-recovery enabled; two keys present in both tiers
        var breakerDuration = TimeSpan.FromSeconds(30);
        var (cache, l1, l2, _) = CreateTogglableCache(
            new HybridCacheOptions
            {
                EnableAutoRecovery = true,
                DistributedCacheCircuitBreakerDuration = breakerDuration,
            }
        );
        var removeKey = Faker.Random.AlphaNumeric(10);
        var expireKey = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(removeKey, 1, TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync(expireKey, 2, TimeSpan.FromMinutes(5), AbortToken);

        // trip the circuit breaker on a failed write, then bring L2 back while circuit stays open
        l2.FailWrites = true;
        await cache.UpsertAsync(Faker.Random.AlphaNumeric(10), 3, TimeSpan.FromMinutes(5), AbortToken);
        l2.FailWrites = false;

        // when — remove and expire run while circuit is open
        var removed = await cache.RemoveAsync(removeKey, AbortToken);
        var expired = await cache.ExpireAsync(expireKey, AbortToken);

        // then — neither called L2 while the circuit was open; both updated L1 and queued recovery
        removed.Should().BeTrue();
        expired.Should().BeTrue();
        (await l2.GetAsync<int>(removeKey, AbortToken))
            .HasValue.Should()
            .BeTrue("open circuit must skip live L2 remove");
        (await l2.GetAsync<int>(expireKey, AbortToken))
            .HasValue.Should()
            .BeTrue("open circuit must skip live L2 expire");
        (await l1.GetAsync<int>(removeKey, AbortToken)).HasValue.Should().BeFalse();
        (await l1.GetAsync<int>(expireKey, AbortToken)).HasValue.Should().BeFalse();
        cache.RecoveryQueue!.GetKind(removeKey).Should().Be(HybridCacheRecoveryKind.Remove);
        cache.RecoveryQueue.GetKind(expireKey).Should().Be(HybridCacheRecoveryKind.Expire);
    }

    [Fact]
    public async Task should_queue_recovery_for_get_or_add_and_upsert_entry_while_circuit_is_open()
    {
        // given — breaker + auto-recovery enabled; circuit tripped by a failed write
        var breakerDuration = TimeSpan.FromSeconds(30);
        var (cache, _, l2, _) = CreateTogglableCache(
            new HybridCacheOptions
            {
                EnableAutoRecovery = true,
                DistributedCacheCircuitBreakerDuration = breakerDuration,
            }
        );
        l2.FailWrites = true;
        await cache.UpsertAsync(Faker.Random.AlphaNumeric(10), 1, TimeSpan.FromMinutes(5), AbortToken);
        l2.FailWrites = false;

        var entryKey = Faker.Random.AlphaNumeric(10);
        var factoryKey = Faker.Random.AlphaNumeric(10);

        // when — framed writes run while circuit is open (SkipDistributedCacheWrite = false)
        await cache.UpsertEntryAsync(
            entryKey,
            10,
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
            AbortToken
        );
        var result = await cache.GetOrAddAsync(
            factoryKey,
            _ => new ValueTask<int?>(20),
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
            AbortToken
        );

        // then — both queued recovery and replay to L2 after the circuit closes
        result.Value.Should().Be(20);
        cache.RecoveryQueue!.GetKind(entryKey).Should().Be(HybridCacheRecoveryKind.SetEntry);
        cache.RecoveryQueue.GetKind(factoryKey).Should().Be(HybridCacheRecoveryKind.SetEntry);

        FakeTime.Advance(breakerDuration + TimeSpan.FromSeconds(1));
        await cache.RecoveryQueue.ProcessAsync(AbortToken);
        (await l2.GetAsync<int>(entryKey, AbortToken)).Value.Should().Be(10);
        (await l2.GetAsync<int>(factoryKey, AbortToken)).Value.Should().Be(20);
    }

    [Fact]
    public async Task should_queue_and_replay_scalar_upsert_when_l1_rejects_oversized_entry()
    {
        // given — L1 declines oversized entries (returning false instead of throwing); L2 fails during the outage
        using var l1 = new InMemoryCache(
            FakeTime,
            new InMemoryCacheOptions
            {
                MaxEntrySize = 10,
                ShouldThrowOnMaxEntrySizeExceeded = false,
                SizeCalculator = static _ => 100,
            }
        );
        using var l2Inner = new InMemoryCache(FakeTime, new InMemoryCacheOptions());
        using var l2 = new TogglableRemoteCache(l2Inner);
        var cache = CreateHybridCache(l1, l2, new HybridCacheOptions { EnableAutoRecovery = true });

        // when — L2 fails and L1 declines "k" because it exceeds MaxEntrySize
        l2.FailWrites = true;
        var result = await cache.UpsertAsync("k", 42, TimeSpan.FromMinutes(5), AbortToken);

        // then — UpsertAsync reported true, queued recovery, and replays to L2 once L2 recovers
        result.Should().BeTrue();
        cache.RecoveryQueue!.GetKind("k").Should().Be(HybridCacheRecoveryKind.SetEntry);

        l2.FailWrites = false;
        await _AdvanceAndProcessAsync(cache);
        (await l2Inner.GetAsync<int>("k", AbortToken)).Value.Should().Be(42);
    }

    [Fact]
    public async Task should_queue_and_replay_scalar_upsert_when_unrelated_bulk_op_bumps_global_generation()
    {
        // given — L1 hook runs an unrelated bulk UpsertAllAsync (bumping _l1GlobalGeneration) right inside UpsertAsync
        using var innerL1 = new InMemoryCache(FakeTime, new InMemoryCacheOptions());
        var l1 = new UpsertHookInMemoryCache(innerL1);
        using var l2Inner = new InMemoryCache(FakeTime, new InMemoryCacheOptions());
        using var l2 = new TogglableRemoteCache(l2Inner);
        var cache = CreateHybridCache(l1, l2, new HybridCacheOptions { EnableAutoRecovery = true });

        var triggered = false;
        l1.AfterUpsert = async key =>
        {
            if (triggered || !string.Equals(key, "target", StringComparison.Ordinal))
            {
                return;
            }

            triggered = true;
            await cache.HandleInvalidationAsync(
                new CacheInvalidationMessage { InstanceId = "peer", Keys = ["unrelated"] },
                AbortToken
            );
        };

        // when — degraded scalar upsert runs while L2 is failing and unrelated bulk op bumps global generation
        l2.FailWrites = true;
        await cache.UpsertAsync("target", 7, TimeSpan.FromMinutes(5), AbortToken);

        // then — recovery queued and replays "target" = 7 to L2
        cache.RecoveryQueue!.GetKind("target").Should().Be(HybridCacheRecoveryKind.SetEntry);
        l2.FailWrites = false;
        await _AdvanceAndProcessAsync(cache);
        (await l2Inner.GetAsync<int>("target", AbortToken)).Value.Should().Be(7);
    }

    [Fact]
    public async Task should_replay_skip_memory_cache_write_entry_when_l2_recovers()
    {
        // given — auto-recovery on; L2 failing
        var (cache, l1, l2, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        l2.FailWrites = true;
        var key = Faker.Random.AlphaNumeric(10);

        // when — UpsertEntryAsync writes L2-only (SkipMemoryCacheWrite = true) while L2 fails
        await cache.UpsertEntryAsync(
            key,
            42,
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), SkipMemoryCacheWrite = true },
            AbortToken
        );
        (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        cache.RecoveryQueue!.GetKind(key).Should().Be(HybridCacheRecoveryKind.SetEntry);

        // and — L2 recovers and auto-recovery runs
        l2.FailWrites = false;
        await _AdvanceAndProcessAsync(cache);

        // then — replay landed in L2 instead of dropping as obsolete because L1 was skipped
        (await l2.GetAsync<int>(key, AbortToken)).Value.Should().Be(42);
        cache.RecoveryQueue.Count.Should().Be(0);
    }

    [Fact]
    public async Task should_not_resurrect_tag_invalidated_or_cleared_upsert_entry_on_plain_remote_cache_replay()
    {
        // given — plain IRemoteCache L2 (no IFactoryCacheStore) + InMemoryCache L1 + auto-recovery
        var l1 = CreateLocalCache();
        var l2 = Substitute.For<IRemoteCache>();
        var failWrites = true;
        l2.UpsertAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
                failWrites
                    ? ValueTask.FromException<bool>(new InvalidOperationException("l2 down"))
                    : new ValueTask<bool>(true)
            );
        l2.RemoveByTagAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);
        l2.ClearAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);
        var cache = CreateHybridCache(l1, l2, new HybridCacheOptions { EnableAutoRecovery = true });

        await cache.UpsertEntryAsync(
            "tagged",
            "v1",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = ["t"] },
            AbortToken
        );
        await cache.UpsertEntryAsync(
            "cleared",
            "v2",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
            AbortToken
        );

        // when — tag invalidation and clear run during outage, then L2 recovers and replays
        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync("t", AbortToken);
        await cache.ClearAsync(AbortToken);

        failWrites = false;
        l2.ClearReceivedCalls();
        await _AdvanceAndProcessAsync(cache);

        // then — neither invalidated entry is replayed to the plain L2
        await l2.DidNotReceive()
            .UpsertAsync("tagged", Arg.Any<string?>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
        await l2.DidNotReceive()
            .UpsertAsync("cleared", Arg.Any<string?>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_not_overflow_when_queueing_recovery_with_large_auto_recovery_delay_and_retries()
    {
        // given — valid timer delay (40 days <= 49.7d ceiling) and large retry count whose product overflows TimeSpan.MaxValue
        var (cache, _, l2, _) = CreateTogglableCache(
            new HybridCacheOptions
            {
                EnableAutoRecovery = true,
                AutoRecoveryDelay = TimeSpan.FromDays(40),
                AutoRecoveryMaxRetries = int.MaxValue,
            },
            CreateFaultingBackplane()
        );
        l2.FailWrites = true;
        l2.FailMarkerBumps = true;

        // when / then — none of remove, expire, publish, or marker recovery overflows
        await FluentActions.Awaiting(async () => await cache.RemoveAsync("k1", AbortToken)).Should().NotThrowAsync();
        await FluentActions.Awaiting(async () => await cache.ExpireAsync("k2", AbortToken)).Should().NotThrowAsync();
        await FluentActions
            .Awaiting(async () => await cache.RemoveByTagAsync("tag1", AbortToken))
            .Should()
            .NotThrowAsync();

        l2.FailWrites = false;
        await FluentActions
            .Awaiting(async () => await cache.UpsertAsync("k3", 1, TimeSpan.FromMinutes(5), AbortToken))
            .Should()
            .NotThrowAsync();
    }

    [Fact]
    public async Task should_preserve_queued_writes_and_replay_after_subscription_gap_l1_flush()
    {
        // given — L2 holds stale values; L1 holds an unrelated cached read plus two pending auto-recovery writes
        var (cache, l1, l2, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        await cache.UpsertAsync("other", "other-stale", TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync("scalar-key", "old", TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertEntryAsync(
            "entry-key",
            "old-entry",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
            AbortToken
        );

        FakeTime.Advance(TimeSpan.FromSeconds(1));
        l2.FailWrites = true;
        await cache.UpsertAsync("scalar-key", "new", TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertEntryAsync(
            "entry-key",
            "new-entry",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
            AbortToken
        );

        // when — time advances and backplane reconnects, flushing L1 before the recovery timer fires
        FakeTime.Advance(TimeSpan.FromSeconds(2));
        await cache.FlushLocalAfterSubscriptionGapAsync(generation: 2, AbortToken);

        // then — unrelated L1 entry is flushed, while pending recovery writes remain in L1 and replay to L2
        (await l1.GetAsync<string>("other", AbortToken)).HasValue.Should().BeFalse();
        (await l1.GetAsync<string>("scalar-key", AbortToken)).Value.Should().Be("new");
        (await l1.GetAsync<string>("entry-key", AbortToken)).Value.Should().Be("new-entry");

        l2.FailWrites = false;
        await _AdvanceAndProcessAsync(cache);
        (await l2.GetAsync<string>("scalar-key", AbortToken)).Value.Should().Be("new");
        (await l2.GetAsync<string>("entry-key", AbortToken)).Value.Should().Be("new-entry");
    }

    [Fact]
    public async Task should_reject_pre_flush_factory_write_across_hybrid_l1_and_l2()
    {
        // given — a hybrid factory started before FlushAsync
        var (cache, l1, l2, _) = CreateCache();
        const string key = "hybrid-stale-after-flush";
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) };

        var getOrAddTask = cache
            .GetOrAddAsync(
                key,
                async ct =>
                {
                    factoryStarted.SetResult();
                    return await factoryGate.Task.WaitAsync(ct).ConfigureAwait(false);
                },
                options,
                AbortToken
            )
            .AsTask();

        await factoryStarted.Task.Bounded();

        // when — time advances, FlushAsync runs, and then the pre-flush factory returns
        FakeTime.Advance(TimeSpan.FromMilliseconds(50));
        await cache.FlushAsync(AbortToken);
        FakeTime.Advance(TimeSpan.FromMilliseconds(50));

        factoryGate.SetResult("stale-pre-flush");
        _ = await getOrAddTask.Bounded();

        // then — neither L1 nor L2 serves the stale pre-flush value
        (await l1.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        (await l2.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_still_promote_older_l2_entries_into_l1_after_subscription_gap_flush()
    {
        // given — an entry was written to L2 before this node's subscription connected
        var (cache, l1, l2, _) = CreateCache();
        const string key = "pre-connect-l2-entry";
        await l2.UpsertAsync(key, "from-l2", TimeSpan.FromMinutes(10), AbortToken);

        // when — time advances and the subscription connects (wiping L1 locally without a logical flush)
        FakeTime.Advance(TimeSpan.FromMinutes(1));
        await cache.FlushLocalAfterSubscriptionGapAsync(generation: 1, AbortToken);

        // then — reading the key from hybrid cache promotes the pre-connect L2 entry into L1
        var read = await cache.GetAsync<string>(key, AbortToken);
        read.HasValue.Should().BeTrue();
        read.Value.Should().Be("from-l2");
        (await l1.GetAsync<string>(key, AbortToken)).Value.Should().Be("from-l2");
    }

    [Fact]
    public async Task should_preserve_newer_queued_write_when_older_peer_flush_all_arrives()
    {
        // given — two queued writes: "older" at T0, then T1 (peer FlushAll timestamp), then "newer" at T2
        var (cache, l1, l2, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        l2.FailWrites = true;
        await cache.UpsertAsync("older", "v-old", TimeSpan.FromMinutes(5), AbortToken);

        FakeTime.Advance(TimeSpan.FromSeconds(1));
        var flushTimestamp = FakeTime.GetUtcNow();

        FakeTime.Advance(TimeSpan.FromSeconds(1));
        await cache.UpsertAsync("newer", "v-new", TimeSpan.FromMinutes(5), AbortToken);

        // when — delayed peer FlushAll stamped T1 arrives
        await cache.HandleInvalidationAsync(
            new CacheInvalidationMessage
            {
                InstanceId = "peer",
                FlushAll = true,
                Timestamp = flushTimestamp,
            },
            AbortToken
        );

        // then — older write was dropped and wiped, while newer write survived in L1 and replays to L2
        (await l1.GetAsync<string>("older", AbortToken)).HasValue.Should().BeFalse();
        (await l1.GetAsync<string>("newer", AbortToken)).Value.Should().Be("v-new");

        l2.FailWrites = false;
        await _AdvanceAndProcessAsync(cache);
        (await l2.GetAsync<string>("older", AbortToken)).HasValue.Should().BeFalse();
        (await l2.GetAsync<string>("newer", AbortToken)).Value.Should().Be("v-new");
    }

    [Fact]
    public async Task should_preserve_degraded_scalar_upsert_racing_with_subscription_gap_flush()
    {
        // given — subscription-gap flush arrives right after the degraded L1 write and before recovery is enqueued
        using var innerL1 = new InMemoryCache(FakeTime, new InMemoryCacheOptions());
        var l1 = new UpsertHookInMemoryCache(innerL1);
        using var l2Inner = new InMemoryCache(FakeTime, new InMemoryCacheOptions());
        using var l2 = new TogglableRemoteCache(l2Inner);
        var cache = CreateHybridCache(l1, l2, new HybridCacheOptions { EnableAutoRecovery = true });

        Task? racingFlush = null;
        l1.AfterUpsert = key =>
        {
            if (racingFlush is null && string.Equals(key, "target", StringComparison.Ordinal))
            {
                racingFlush = cache.FlushLocalAfterSubscriptionGapAsync(generation: 2, AbortToken).AsTask();
            }

            return ValueTask.CompletedTask;
        };

        // when — degraded upsert runs and races the subscription-gap flush
        l2.FailWrites = true;
        var result = await cache.UpsertAsync("target", 7, TimeSpan.FromMinutes(5), AbortToken);
        racingFlush.Should().NotBeNull();
        await racingFlush!.Bounded();

        // then — the write survived in L1 and recovery queue and replays to L2
        result.Should().BeTrue();
        (await innerL1.GetAsync<int>("target", AbortToken)).Value.Should().Be(7);
        cache.RecoveryQueue!.GetKind("target").Should().Be(HybridCacheRecoveryKind.SetEntry);

        l2.FailWrites = false;
        await _AdvanceAndProcessAsync(cache);
        (await l2Inner.GetAsync<int>("target", AbortToken)).Value.Should().Be(7);
    }

    private sealed class UpsertHookInMemoryCache(InMemoryCache inner) : IInMemoryCache, IFactoryCacheStore
    {
        public Func<string, ValueTask>? AfterUpsert { get; set; }

        public CacheEntryOptions? DefaultEntryOptions => inner.DefaultEntryOptions;
        public ICacheEvents Events => inner.Events;

        public async ValueTask<bool> UpsertAsync<T>(
            string key,
            T? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
        {
            var result = await inner.UpsertAsync(key, value, expiration, cancellationToken).ConfigureAwait(false);
            if (AfterUpsert is not null)
            {
                await AfterUpsert(key).ConfigureAwait(false);
            }

            return result;
        }

        ValueTask<CacheStoreEntry<T>> IFactoryCacheStore.TryGetEntryAsync<T>(
            string key,
            FactoryCacheReadOptions readOptions,
            CancellationToken cancellationToken
        ) => ((IFactoryCacheStore)inner).TryGetEntryAsync<T>(key, readOptions, cancellationToken);

        ValueTask<CacheStoreEntry<T>[]> IFactoryCacheStore.TryGetAllEntriesAsync<T>(
            IReadOnlyList<string> keys,
            FactoryCacheReadOptions readOptions,
            CancellationToken cancellationToken
        ) => ((IFactoryCacheStore)inner).TryGetAllEntriesAsync<T>(keys, readOptions, cancellationToken);

        ValueTask<bool> IFactoryCacheStore.SetEntryAsync<T>(
            string key,
            in CacheStoreEntryWrite<T> entry,
            CancellationToken cancellationToken
        ) => ((IFactoryCacheStore)inner).SetEntryAsync(key, in entry, cancellationToken);

        ValueTask IFactoryCacheStore.TryRearmSlidingAsync(
            string key,
            TimeSpan slidingExpiration,
            DateTime physicalExpiresAt,
            DateTime now,
            CancellationToken cancellationToken
        ) =>
            ((IFactoryCacheStore)inner).TryRearmSlidingAsync(
                key,
                slidingExpiration,
                physicalExpiresAt,
                now,
                cancellationToken
            );

        public ValueTask<CacheValue<T>> GetOrAddAsync<T>(
            string key,
            Func<CancellationToken, ValueTask<T?>> factory,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        ) => inner.GetOrAddAsync(key, factory, options, cancellationToken);

        public ValueTask<CacheValue<T>> GetOrAddAsync<T>(
            string key,
            Func<CacheFactoryContext<T>, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        ) => inner.GetOrAddAsync(key, factory, options, cancellationToken);

        public ValueTask<bool> UpsertEntryAsync<T>(
            string key,
            T? value,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        ) => inner.UpsertEntryAsync(key, value, options, cancellationToken);

        public ValueTask<int> UpsertAllAsync<T>(
            IDictionary<string, T> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.UpsertAllAsync(value, expiration, cancellationToken);

        public ValueTask<bool> TryInsertAsync<T>(
            string key,
            T? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.TryInsertAsync(key, value, expiration, cancellationToken);

        public ValueTask<int> TryInsertAllAsync<T>(
            IDictionary<string, T> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.TryInsertAllAsync(value, expiration, cancellationToken);

        public ValueTask<bool> TryReplaceAsync<T>(
            string key,
            T? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.TryReplaceAsync(key, value, expiration, cancellationToken);

        public ValueTask<bool> TryReplaceIfEqualAsync<T>(
            string key,
            T? expected,
            T? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.TryReplaceIfEqualAsync(key, expected, value, expiration, cancellationToken);

        public ValueTask<double> IncrementAsync(
            string key,
            double amount,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.IncrementAsync(key, amount, expiration, cancellationToken);

        public ValueTask<long> IncrementAsync(
            string key,
            long amount,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.IncrementAsync(key, amount, expiration, cancellationToken);

        public ValueTask<double> SetIfHigherAsync(
            string key,
            double value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.SetIfHigherAsync(key, value, expiration, cancellationToken);

        public ValueTask<long> SetIfHigherAsync(
            string key,
            long value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.SetIfHigherAsync(key, value, expiration, cancellationToken);

        public ValueTask<double> SetIfLowerAsync(
            string key,
            double value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.SetIfLowerAsync(key, value, expiration, cancellationToken);

        public ValueTask<long> SetIfLowerAsync(
            string key,
            long value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.SetIfLowerAsync(key, value, expiration, cancellationToken);

        public ValueTask<long> SetAddAsync<T>(
            string key,
            IEnumerable<T> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.SetAddAsync(key, value, expiration, cancellationToken);

        public ValueTask<IDictionary<string, CacheValue<T>>> GetAllAsync<T>(
            IEnumerable<string> cacheKeys,
            CancellationToken cancellationToken = default
        ) => inner.GetAllAsync<T>(cacheKeys, cancellationToken);

        public ValueTask<IDictionary<string, CacheValue<T>>> GetByPrefixAsync<T>(
            string prefix,
            CancellationToken cancellationToken = default
        ) => inner.GetByPrefixAsync<T>(prefix, cancellationToken);

        public ValueTask<IReadOnlyList<string>> GetAllKeysByPrefixAsync(
            string prefix,
            CancellationToken cancellationToken = default
        ) => inner.GetAllKeysByPrefixAsync(prefix, cancellationToken);

        public ValueTask<CacheValue<T>> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            inner.GetAsync<T>(key, cancellationToken);

        public ValueTask<long> GetCountAsync(string prefix = "", CancellationToken cancellationToken = default) =>
            inner.GetCountAsync(prefix, cancellationToken);

        public ValueTask<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
            inner.ExistsAsync(key, cancellationToken);

        public ValueTask<TimeSpan?> GetExpirationAsync(string key, CancellationToken cancellationToken = default) =>
            inner.GetExpirationAsync(key, cancellationToken);

        public ValueTask<CacheValue<ICollection<T>>> GetSetAsync<T>(
            string key,
            int pageIndex = 1,
            int pageSize = 100,
            CancellationToken cancellationToken = default
        ) => inner.GetSetAsync<T>(key, pageIndex, pageSize, cancellationToken);

        public ValueTask<CacheValue<ICollection<T>>> GetAllSetMembersAsync<T>(
            string key,
            CancellationToken cancellationToken = default
        ) => inner.GetAllSetMembersAsync<T>(key, cancellationToken);

        public ValueTask RefreshAsync(string key, CancellationToken cancellationToken = default) =>
            inner.RefreshAsync(key, cancellationToken);

        public ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            inner.RemoveAsync(key, cancellationToken);

        public ValueTask<bool> ExpireAsync(string key, CancellationToken cancellationToken = default) =>
            inner.ExpireAsync(key, cancellationToken);

        public ValueTask<bool> RemoveIfEqualAsync<T>(
            string key,
            T? expected,
            CancellationToken cancellationToken = default
        ) => inner.RemoveIfEqualAsync(key, expected, cancellationToken);

        public ValueTask<int> RemoveAllAsync(
            IEnumerable<string> cacheKeys,
            CancellationToken cancellationToken = default
        ) => inner.RemoveAllAsync(cacheKeys, cancellationToken);

        public ValueTask<int> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default) =>
            inner.RemoveByPrefixAsync(prefix, cancellationToken);

        public ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default) =>
            inner.RemoveByTagAsync(tag, cancellationToken);

        public ValueTask ClearAsync(CancellationToken cancellationToken = default) =>
            inner.ClearAsync(cancellationToken);

        public ValueTask<long> SetRemoveAsync<T>(
            string key,
            IEnumerable<T> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.SetRemoveAsync(key, value, expiration, cancellationToken);

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) =>
            inner.FlushAsync(cancellationToken);
    }

    [Fact]
    public async Task should_publish_invalidation_with_original_write_timestamp_after_successful_set_replay()
    {
        // given — L2 down, backplane healthy
        var (cache, _, l2, publisher) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        l2.FailWrites = true;
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();
        var writeTime = FakeTime.GetUtcNow();

        await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);
        cache.RecoveryQueue!.GetKind(key).Should().Be(HybridCacheRecoveryKind.SetEntry);

        // when
        l2.FailWrites = false;
        await _AdvanceAndProcessAsync(cache);

        // then — replay republished invalidation stamped with original write time
        cache.RecoveryQueue.Count.Should().Be(0);
        (await l2.GetAsync<int>(key, AbortToken)).Value.Should().Be(value);
        await publisher
            .Received(2)
            .PublishAsync(
                Arg.Is<CacheInvalidationMessage>(m => m.Key == key && m.Timestamp == writeTime),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_queue_residual_publish_when_post_replay_publish_fails()
    {
        // given — full outage queues a SetEntry
        var failPublish = true;
        var publisher = CreateToggleableBackplane(() => failPublish);
        var (cache, _, l2, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true }, publisher);
        l2.FailWrites = true;
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();
        await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);
        cache.RecoveryQueue!.GetKind(key).Should().Be(HybridCacheRecoveryKind.SetEntry);

        // when — only L2 recovers; Set replays, post-replay publish fails -> residual PublishInvalidation queued
        l2.FailWrites = false;
        await cache.RecoveryQueue.ProcessAsync(AbortToken);
        (await l2.GetAsync<int>(key, AbortToken)).Value.Should().Be(value);
        cache.RecoveryQueue.Count.Should().Be(1);
        cache.RecoveryQueue.GetKind(key).Should().Be(HybridCacheRecoveryKind.PublishInvalidation);

        // when — backplane recovers and next pass runs
        failPublish = false;
        await cache.RecoveryQueue.ProcessAsync(AbortToken);

        // then — residual invalidation went out (initial + post-replay + residual = 3)
        cache.RecoveryQueue.Count.Should().Be(0);
        await publisher
            .Received(3)
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Key == key), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_bound_residual_publish_retries_when_backplane_stays_down()
    {
        // given — full outage with retry budget 2; backplane never recovers
        var publisher = CreateFaultingBackplane();
        var (cache, _, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { EnableAutoRecovery = true, AutoRecoveryMaxRetries = 2 },
            publisher
        );
        l2.FailWrites = true;
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(key, Faker.Random.Int(), TimeSpan.FromMinutes(5), AbortToken);

        // when — L2 recovers: Set replays, failed post-replay publish queues residual
        l2.FailWrites = false;
        await cache.RecoveryQueue!.ProcessAsync(AbortToken);
        cache.RecoveryQueue.GetKind(key).Should().Be(HybridCacheRecoveryKind.PublishInvalidation);

        // and — residual exhausts its budget across passes
        await cache.RecoveryQueue.ProcessAsync(AbortToken);
        cache.RecoveryQueue.Count.Should().Be(1, "one retry left in the budget");
        FakeTime.Advance(_Delay);

        // then — residual dropped and never retried again
        cache.RecoveryQueue.Count.Should().Be(0);
        var publishAttempts = publisher.ReceivedCalls().Count();
        await _AdvanceAndProcessAsync(cache);
        publisher.ReceivedCalls().Should().HaveCount(publishAttempts, "the dropped residual must not be retried");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_queue_failed_marker_bump_and_replay_when_l2_recovers(bool byTag)
    {
        // given — entry present in both tiers
        var (cache, l1, l2, publisher) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);
        await cache.UpsertEntryAsync(
            key,
            42,
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = byTag ? [tag] : null },
            AbortToken
        );

        // when — tag invalidation or logical clear while L2 marker bump fails
        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
        l2.FailMarkerBumps = true;

        if (byTag)
        {
            await cache.RemoveByTagAsync(tag, AbortToken);
        }
        else
        {
            await cache.ClearAsync(AbortToken);
        }

        // then — L1 invalidated locally, bump queued, L2 still serves entry
        cache.RecoveryQueue!.Count.Should().Be(1);
        (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        (await l2.GetAsync<int>(key, AbortToken)).HasValue.Should().BeTrue();

        // when — L2 recovers and replays
        l2.FailMarkerBumps = false;
        await _AdvanceAndProcessAsync(cache);

        // then — L2 now misses, queue drained, and tag invalidation re-broadcast on replay
        cache.RecoveryQueue.Count.Should().Be(0);
        (await l2.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();

        if (byTag)
        {
            await publisher
                .Received(2)
                .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Tag == tag), Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task should_queue_marker_bump_without_attempting_l2_when_circuit_is_open()
    {
        // given — distributed circuit is already open
        var (cache, _, l2, _) = CreateTogglableCache(
            new HybridCacheOptions
            {
                EnableAutoRecovery = true,
                DistributedCacheCircuitBreakerDuration = TimeSpan.FromSeconds(30),
            }
        );
        await _OpenCircuitAsync(cache, l2);
        var attemptsBefore = l2.RemoveAttempts;

        // when
        await cache.RemoveByTagAsync(Faker.Random.AlphaNumeric(8), AbortToken);

        // then — queued for replay with no live L2 marker write attempted
        cache.RecoveryQueue!.Count.Should().Be(1);
        l2.RemoveAttempts.Should().Be(attemptsBefore);
    }

    [Fact]
    public async Task should_queue_scalar_upsert_without_attempting_l2_when_circuit_is_open()
    {
        // given — distributed circuit open, auto-recovery on, background distributed ops off
        var (cache, l1, l2, _) = CreateTogglableCache(
            new HybridCacheOptions
            {
                EnableAutoRecovery = true,
                DistributedCacheCircuitBreakerDuration = TimeSpan.FromSeconds(30),
            }
        );
        await _OpenCircuitAsync(cache, l2);

        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();
        var attemptsBefore = l2.UpsertAttempts;
        var setEntryAttemptsBefore = l2.SetEntryAttempts;

        // when — scalar upsert runs while circuit is open
        var updated = await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);

        // then — L1 updated, live L2 upsert skipped, write queued for replay
        updated.Should().BeTrue();
        l2.UpsertAttempts.Should().Be(attemptsBefore, "the circuit-open branch must skip the live L2 upsert");
        (await l1.GetAsync<int>(key, AbortToken)).Value.Should().Be(value);
        (await l2.GetAsync<int>(key, AbortToken))
            .HasValue.Should()
            .BeFalse("nothing reached L2 while the circuit was open");
        cache.RecoveryQueue!.Count.Should().Be(1);

        // when — recovery pass runs
        await _AdvanceAndProcessAsync(cache);

        // then — queued write replayed through SetEntry and queue drained
        cache.RecoveryQueue.Count.Should().Be(0);
        (await l2.GetAsync<int>(key, AbortToken)).Value.Should().Be(value);
        l2.UpsertAttempts.Should().Be(attemptsBefore, "the replay writes through SetEntry, not the plain upsert");
        l2.SetEntryAttempts.Should()
            .Be(setEntryAttemptsBefore + 1, "the replay performed exactly one L2 write carrying the original stamps");
    }

    [Fact]
    public async Task should_replay_scalar_upsert_without_expiration_as_a_non_expiring_entry()
    {
        // given
        var (cache, _, l2, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        l2.FailWrites = true;
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(key, "v", expiration: null, AbortToken);
        cache.RecoveryQueue!.Count.Should().Be(1);

        // when
        l2.FailWrites = false;
        await _AdvanceAndProcessAsync(cache);

        // then — replayed entry carries no expiry
        cache.RecoveryQueue.Count.Should().Be(0);
        var entry = await ((IFactoryCacheStore)l2).TryGetEntryAsync<string>(key, cancellationToken: AbortToken);
        entry.Found.Should().BeTrue();
        entry.Value.Should().Be("v");
        entry.PhysicalExpiresAt.Should().Be(DateTime.MaxValue);
    }

    [Fact]
    public async Task should_replay_scalar_upsert_with_remaining_ttl_when_l2_is_not_an_entry_store()
    {
        // given — non-IFactoryCacheStore L2 whose first upsert fails
        var l1 = CreateLocalCache();
        var l2 = Substitute.For<IRemoteCache>();
        var key = Faker.Random.AlphaNumeric(10);
        var ttl = TimeSpan.FromMinutes(5);
        l2.UpsertAsync(key, "v", Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(_ => throw new InvalidOperationException("L2 write failed"), _ => ValueTask.FromResult(true));

        var cache = CreateHybridCache(l1, l2, new HybridCacheOptions { EnableAutoRecovery = true });
        await cache.UpsertAsync(key, "v", ttl, AbortToken);
        cache.RecoveryQueue!.Count.Should().Be(1);

        // when — 1 minute passes and recovery runs
        FakeTime.Advance(TimeSpan.FromMinutes(1));
        await cache.RecoveryQueue.ProcessAsync(AbortToken);

        // then — replay writes the remaining four minutes of the original five-minute TTL
        cache.RecoveryQueue.Count.Should().Be(0);
        await l2.Received(2).UpsertAsync(key, "v", Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
        await l2.Received(1).UpsertAsync(key, "v", ttl - TimeSpan.FromMinutes(1), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_await_in_flight_recovery_pass_on_drain_not_a_gate_blocked_noop_tick()
    {
        // given — recovery queue with one item parked on a gate
        var options = new HybridCacheOptions { EnableAutoRecovery = true };
        using var queue = new HybridCacheRecoveryQueue(options, FakeTime, NullLogger.Instance);
        var replayStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replayGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replayCount = 0;

        queue.Enqueue(
            Faker.Random.AlphaNumeric(10),
            HybridCacheRecoveryKind.SetEntry,
            FakeTime.GetUtcNow().AddMinutes(5),
            async ct =>
            {
                Interlocked.Increment(ref replayCount);
                replayStarted.TrySetResult();
                await replayGate.Task.WaitAsync(ct).ConfigureAwait(false);
                return HybridCacheRecoveryReplayOutcome.Replayed;
            }
        );

        // when — tick1 starts the pass and parks; tick2 fires while gate is held
        FakeTime.Advance(options.AutoRecoveryDelay);
        await replayStarted.Task.Bounded();
        FakeTime.Advance(options.AutoRecoveryDelay);

        // then — DrainAsync awaits the actually-in-flight pass
        var drainTask = queue.DrainAsync(AbortToken);
        drainTask.IsCompleted.Should().BeFalse("the real recovery pass is still replaying, so the drain must wait");

        // when — blocked replay completes
        replayGate.SetResult();
        await drainTask.Bounded();

        // then
        replayCount.Should().Be(1, "the gate-blocked no-op tick must not start a second replay pass");
    }

    [Fact]
    public async Task should_replay_tag_marker_at_original_timestamp_so_a_later_write_survives()
    {
        // given
        var (cache, _, l2, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);
        var options = new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] };
        await cache.UpsertEntryAsync(key, 1, options, AbortToken);

        // when — tag invalidation fails L2 bump, then a newer write lands during the outage
        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
        l2.FailMarkerBumps = true;
        await cache.RemoveByTagAsync(tag, AbortToken);

        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
        await cache.UpsertEntryAsync(key, 2, options, AbortToken);

        // and — recover and replay the queued marker at its original timestamp
        l2.FailMarkerBumps = false;
        await _AdvanceAndProcessAsync(cache);

        // then — newer write survives on L2
        (await l2.GetAsync<int>(key, AbortToken)).Value.Should().Be(2);
    }

    [Fact]
    public async Task should_not_drop_queued_marker_bump_on_incoming_flush_all()
    {
        // given — queued tag marker bump
        var (cache, _, l2, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        l2.FailMarkerBumps = true;
        await cache.RemoveByTagAsync(Faker.Random.AlphaNumeric(8), AbortToken);
        cache.RecoveryQueue!.Count.Should().Be(1);

        // when — foreign FlushAll arrives with strictly newer timestamp
        await cache.HandleInvalidationAsync(
            new CacheInvalidationMessage
            {
                InstanceId = "other",
                FlushAll = true,
                Timestamp = FakeTime.GetUtcNow() + TimeSpan.FromSeconds(1),
            },
            AbortToken
        );

        // then — raise-only/idempotent marker bump is exempt from conflict drop
        cache.RecoveryQueue.Count.Should().Be(1);
    }

    [Fact]
    public async Task should_coalesce_repeated_marker_bumps_for_the_same_tag()
    {
        // given
        var (cache, _, l2, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        var tag = Faker.Random.AlphaNumeric(8);
        l2.FailMarkerBumps = true;

        // when — two failed bumps for the same tag
        await cache.RemoveByTagAsync(tag, AbortToken);
        FakeTime.Advance(TimeSpan.FromMilliseconds(1));
        await cache.RemoveByTagAsync(tag, AbortToken);

        // then — coalesced into a single queued item
        cache.RecoveryQueue!.Count.Should().Be(1);
    }
}
