// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;

namespace Tests;

/// <summary>
/// Behavioral tests for <see cref="HybridCache.ExpireAsync"/> — expires L1+L2, publishes an Expire
/// <see cref="CacheInvalidationMessage"/>, and (on the receive path) logically expires the peer L1 while
/// preserving its fail-safe reserve.
/// </summary>
public sealed class HybridCacheExpireTests : HybridCacheTestBase
{
    private static CacheEntryOptions _FailSafeOptions() =>
        CreateFailSafeOptions(duration: TimeSpan.FromMinutes(1), failSafeMaxDuration: TimeSpan.FromMinutes(10));

    [Fact]
    public async Task should_expire_both_tiers_and_publish_expire_invalidation()
    {
        // given
        var (cache, l1, l2, publisher) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int(1, 100);
        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<int?>(value), TimeSpan.FromMinutes(5), AbortToken);

        // when
        var expired = await cache.ExpireAsync(key, AbortToken);

        // then — both tiers expired (plain reads miss) and an Expire invalidation is published for this key
        expired.Should().BeTrue();
        (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        (await l2.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        await publisher
            .Received(1)
            .PublishAsync(
                Arg.Is<CacheInvalidationMessage>(m => m.Key == key && m.Expire),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_logically_expire_peer_l1_preserving_reserve_when_receiving_expire_invalidation(bool bulk)
    {
        // given — fail-safe entries (Physical > Logical, non-sliding) planted directly into L1
        var (cache, l1, _, _) = CreateCache();
        var options = _FailSafeOptions();
        (string Key, int StaleValue)[] entries = bulk
            ?
            [
                (Faker.Random.AlphaNumeric(10), Faker.Random.Int(1, 100)),
                (Faker.Random.AlphaNumeric(10), Faker.Random.Int(101, 200)),
            ]
            : [(Faker.Random.AlphaNumeric(10), Faker.Random.Int(1, 100))];

        foreach (var (key, staleValue) in entries)
        {
            await PlantEntryAsync(l1, key, staleValue, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        }

        // when — a peer broadcasts a single-key or bulk Expire invalidation
        var message = bulk
            ? new CacheInvalidationMessage
            {
                InstanceId = "instance-2",
                Keys = [.. entries.Select(e => e.Key)],
                Expire = true,
            }
            : new CacheInvalidationMessage
            {
                InstanceId = "instance-2",
                Key = entries[0].Key,
                Expire = true,
            };
        await cache.HandleInvalidationAsync(message, AbortToken);

        // then — plain reads miss, but each fail-safe reserve survives and is served stale by a failing factory
        foreach (var (key, staleValue) in entries)
        {
            (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();

            var result = await cache.GetOrAddAsync<int>(
                key,
                _ => throw new InvalidOperationException("upstream unavailable"),
                options,
                AbortToken
            );
            result.HasValue.Should().BeTrue();
            result.Value.Should().Be(staleValue);
            result.IsStale.Should().BeTrue("the Expire receive path preserves the peer L1 reserve");
        }
    }

    [Fact]
    public async Task should_remove_peer_l1_without_reserve_when_receiving_non_expire_invalidation()
    {
        // given — same fail-safe entry planted directly into L1, contrasted against a plain (Remove) invalidation
        var (cache, l1, _, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var options = _FailSafeOptions();
        await PlantEntryAsync(l1, key, Faker.Random.Int(1, 100), TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));

        // when — a peer broadcasts a plain (non-Expire) invalidation
        await cache.HandleInvalidationAsync(
            new CacheInvalidationMessage { InstanceId = "instance-2", Key = key },
            AbortToken
        );

        // then — the entry is removed outright: no reserve remains, a failing factory propagates
        (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        var act = async () =>
            await cache.GetOrAddAsync<int>(
                key,
                _ => throw new InvalidOperationException("no reserve"),
                options,
                AbortToken
            );
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("no reserve");
    }

    [Fact]
    public async Task should_return_false_and_publish_nothing_when_expiring_an_absent_key()
    {
        // given
        var (cache, _, _, publisher) = CreateCache();

        // when
        var expired = await cache.ExpireAsync(Faker.Random.AlphaNumeric(10), AbortToken);

        // then
        expired.Should().BeFalse();
        await publisher.DidNotReceive().PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_expire_l1_and_publish_when_l2_is_degraded()
    {
        // given — degraded L2 with auto-recovery on so failing L2 expiration is swallowed and queued
        var (cache, l1, l2, publisher) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = true });
        var key = Faker.Random.AlphaNumeric(10);
        await cache.GetOrAddAsync(
            key,
            _ => ValueTask.FromResult<int?>(Faker.Random.Int(1, 100)),
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // when — L2 is now failing
        l2.FailWrites = true;
        var expired = await cache.ExpireAsync(key, AbortToken);

        // then — conservatively reports true, L1 expired, Expire invalidation published, Expire item queued
        expired.Should().BeTrue();
        (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        await publisher
            .Received(1)
            .PublishAsync(
                Arg.Is<CacheInvalidationMessage>(m => m.Key == key && m.Expire),
                Arg.Any<CancellationToken>()
            );
        cache.RecoveryQueue!.Count.Should().Be(1);
        cache.RecoveryQueue.GetKind(key).Should().Be(HybridCacheRecoveryKind.Expire);
    }

    [Fact]
    public async Task should_replay_expire_against_l2_and_publish_expire_invalidation_on_recovery()
    {
        // given — auto-recovery on; key exists in both tiers
        var recoveryDelay = TimeSpan.FromSeconds(5);
        var (cache, _, l2, publisher) = CreateTogglableCache(
            new HybridCacheOptions { EnableAutoRecovery = true, AutoRecoveryDelay = recoveryDelay }
        );
        var key = Faker.Random.AlphaNumeric(10);
        await cache.GetOrAddAsync(
            key,
            _ => ValueTask.FromResult<int?>(Faker.Random.Int(1, 100)),
            TimeSpan.FromMinutes(5),
            AbortToken
        );
        (await l2.GetAsync<int>(key, AbortToken)).HasValue.Should().BeTrue();

        // when — L2 fails; ExpireAsync queues the expiration for recovery
        l2.FailWrites = true;
        await cache.ExpireAsync(key, AbortToken);
        cache.RecoveryQueue!.Count.Should().Be(1);
        cache.RecoveryQueue.GetKind(key).Should().Be(HybridCacheRecoveryKind.Expire);
        var removeAttemptsBefore = l2.RemoveAttempts;

        // and — L2 recovers and the recovery cadence elapses
        l2.FailWrites = false;
        FakeTime.Advance(recoveryDelay);
        await cache.RecoveryQueue.ProcessAsync(AbortToken);

        // then — replay called l2.ExpireAsync, L2 entry is gone, second Expire invalidation published, queue drained
        l2.RemoveAttempts.Should().Be(removeAttemptsBefore + 1, "replay must call ExpireAsync on L2, not RemoveAsync");
        (await l2.GetAsync<int>(key, AbortToken))
            .HasValue.Should()
            .BeFalse("the replayed ExpireAsync must remove the key from L2");
        await publisher
            .Received(2)
            .PublishAsync(
                Arg.Is<CacheInvalidationMessage>(m => m.Key == key && m.Expire),
                Arg.Any<CancellationToken>()
            );
        cache.RecoveryQueue.Count.Should().Be(0);
    }

    [Fact]
    public async Task should_replay_expire_for_fail_safe_entry_whose_reserve_stays_in_l1()
    {
        // given — fail-safe entry present in both tiers so ExpireAsync retains the L1 physical reserve
        var recoveryDelay = TimeSpan.FromSeconds(5);
        var (cache, l1, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { EnableAutoRecovery = true, AutoRecoveryDelay = recoveryDelay }
        );
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertEntryAsync(key, 42, _FailSafeOptions(), AbortToken);

        // when — L2 fails; ExpireAsync expires L1 (keeping its fail-safe reserve) and queues recovery
        FakeTime.Advance(TimeSpan.FromSeconds(1));
        l2.FailWrites = true;
        await cache.ExpireAsync(key, AbortToken);
        cache.RecoveryQueue!.GetKind(key).Should().Be(HybridCacheRecoveryKind.Expire);
        (await ((IFactoryCacheStore)l1).TryGetEntryAsync<int>(key, cancellationToken: AbortToken))
            .Found.Should()
            .BeTrue("the fail-safe physical reserve remains in L1");

        // and — L2 recovers and auto-recovery runs
        l2.FailWrites = false;
        FakeTime.Advance(recoveryDelay);
        await cache.RecoveryQueue.ProcessAsync(AbortToken);

        // then — replay expired L2 instead of dropping as obsolete because of L1's retained reserve
        (await l2.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        cache.RecoveryQueue.Count.Should().Be(0);
    }

    [Fact]
    public async Task should_not_replay_remove_over_newer_no_expiration_write()
    {
        // given — DefaultLocalExpiration = null so a no-expiration bulk upsert leaves PhysicalExpiresAt == null in L1
        var recoveryDelay = TimeSpan.FromSeconds(5);
        var (cache, _, l2, _) = CreateTogglableCache(
            new HybridCacheOptions
            {
                DefaultLocalExpiration = null,
                EnableAutoRecovery = true,
                AutoRecoveryDelay = recoveryDelay,
            }
        );
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(key, "old", TimeSpan.FromMinutes(5), AbortToken);

        // when — RemoveAsync fails on L2 and queues recovery; then a newer no-expiration entry is written
        FakeTime.Advance(TimeSpan.FromSeconds(1));
        l2.FailWrites = true;
        await cache.RemoveAsync(key, AbortToken);
        cache.RecoveryQueue!.GetKind(key).Should().Be(HybridCacheRecoveryKind.Remove);

        FakeTime.Advance(TimeSpan.FromSeconds(1));
        l2.FailWrites = false;
        await cache.UpsertAllAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { [key] = "newer" },
            expiration: null,
            AbortToken
        );

        // and — recovery runs
        FakeTime.Advance(recoveryDelay);
        await cache.RecoveryQueue.ProcessAsync(AbortToken);

        // then — queued remove was dropped as obsolete and did not delete the newer no-expiration value from L2
        (await l2.GetAsync<string>(key, AbortToken)).Value.Should().Be("newer");
    }
}
