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
