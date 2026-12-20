// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Encryption;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class DataKeyCacheTests : TestBase
{
    private readonly FakeTimeProvider _clock = new();

    [Fact]
    public void should_keep_a_leased_key_intact_after_eviction_until_the_lease_ends()
    {
        using var cache = _Cache(size: 10);
        var key = Enumerable.Repeat((byte)7, 32).ToArray();
        var stored = _Stored("scope-a");

        var lease = cache.Add(stored, key, cache.Generation)!;
        cache.ForgetScope("scope-a");

        cache.TryAcquire(stored.KeyId).Should().BeNull();
        lease.Key.ToArray().Should().OnlyContain(b => b == 7);

        lease.Dispose();

        key.Should().OnlyContain(b => b == 0);
    }

    [Fact]
    public void should_drop_an_entry_once_it_expires()
    {
        using var cache = _Cache(size: 10);
        var key = new byte[32];
        var stored = _Stored("scope-a");
        cache.Add(stored, key, cache.Generation)!.Dispose();
        cache.SetActive("scope-a", DataKeyKind.Data, stored.KeyId, stored.Version, cache.Generation);

        cache.GetActiveVersion("scope-a", DataKeyKind.Data).Should().Be(stored.Version);

        _clock.Advance(TimeSpan.FromMinutes(1));

        cache.TryAcquire(stored.KeyId).Should().BeNull();
        cache.GetActive("scope-a", DataKeyKind.Data).Should().BeNull();
        cache.GetActiveVersion("scope-a", DataKeyKind.Data).Should().BeNull();
    }

    [Fact]
    public void should_stay_within_its_size_by_dropping_the_earliest_keys()
    {
        using var cache = _Cache(size: 2);
        var first = _Stored("a");
        var second = _Stored("b");
        var third = _Stored("c");

        cache.Add(first, new byte[32], cache.Generation)!.Dispose();
        _clock.Advance(TimeSpan.FromSeconds(1));
        cache.Add(second, new byte[32], cache.Generation)!.Dispose();
        _clock.Advance(TimeSpan.FromSeconds(1));
        cache.Add(third, new byte[32], cache.Generation)!.Dispose();

        cache.Count.Should().Be(2);
        cache.TryAcquire(first.KeyId).Should().BeNull();
        using var kept = cache.TryAcquire(third.KeyId);
        kept.Should().NotBeNull();
    }

    [Fact]
    public void should_release_a_lease_once_when_disposed_twice()
    {
        using var cache = _Cache(size: 10);
        var key = Enumerable.Repeat((byte)7, 32).ToArray();
        var stored = _Stored("scope-a");
        cache.Add(stored, key, cache.Generation)!.Dispose();
        var lease = cache.TryAcquire(stored.KeyId)!;

        lease.Dispose();
        lease.Dispose();

        key.Should().OnlyContain(b => b == 7, "the cache still holds its own reference");
    }

    [Fact]
    public void should_refuse_and_clear_a_key_read_before_its_scope_was_shredded()
    {
        using var cache = _Cache(size: 10);
        var key = Enumerable.Repeat((byte)7, 32).ToArray();
        var stored = _Stored("scope-a");
        var readBeforeShred = cache.Generation;

        cache.ForgetScope("scope-a");

        cache.Add(stored, key, readBeforeShred).Should().BeNull();
        key.Should().OnlyContain(b => b == 0);
        cache.TryAcquire(stored.KeyId).Should().BeNull();

        cache.SetActive("scope-a", DataKeyKind.Data, stored.KeyId, stored.Version, readBeforeShred);
        cache.GetActive("scope-a", DataKeyKind.Data).Should().BeNull();
        cache.GetActiveVersion("scope-a", DataKeyKind.Data).Should().BeNull();
    }

    [Fact]
    public void should_cache_keys_of_a_shredded_scope_read_after_the_shred()
    {
        using var cache = _Cache(size: 10);
        cache.ForgetScope("scope-a");
        var stored = _Stored("scope-a");

        using var lease = cache.Add(stored, new byte[32], cache.Generation);

        using var other = cache.Add(_Stored("scope-b"), new byte[32], generation: 0);

        lease.Should().NotBeNull();
        other.Should().NotBeNull("only the shredded scope is refused");
    }

    [Fact]
    public void should_clear_every_scope_and_refuse_late_fills_without_disturbing_leases_or_new_entries()
    {
        using var cache = _Cache(size: 10);
        var before = cache.Generation;
        var first = _Stored("a");
        var second = _Stored("b");
        var leased = Enumerable.Repeat((byte)7, 32).ToArray();
        var idle = Enumerable.Repeat((byte)8, 32).ToArray();
        var lease = cache.Add(first, leased, before)!;
        cache.Add(second, idle, before)!.Dispose();
        cache.SetActive(first.Scope, first.Kind, first.KeyId, first.Version, before);
        cache.SetActive(second.Scope, second.Kind, second.KeyId, second.Version, before);

        cache.Clear();

        cache.Count.Should().Be(0);
        cache.GetActive(first.Scope, first.Kind).Should().BeNull();
        cache.GetActiveVersion(first.Scope, first.Kind).Should().BeNull();
        cache.GetActive(second.Scope, second.Kind).Should().BeNull();
        cache.GetActiveVersion(second.Scope, second.Kind).Should().BeNull();
        idle.Should().OnlyContain(b => b == 0);
        lease.Key.ToArray().Should().OnlyContain(b => b == 7);
        lease.Dispose();
        leased.Should().OnlyContain(b => b == 0);

        var fresh = _Stored("a");
        cache.Add(fresh, new byte[32], cache.Generation)!.Dispose();
        cache.SetActive(fresh.Scope, fresh.Kind, fresh.KeyId, fresh.Version, cache.Generation);
        var late = Enumerable.Repeat((byte)9, 32).ToArray();
        cache.Add(first, late, before).Should().BeNull();
        cache.SetActive(first.Scope, first.Kind, first.KeyId, first.Version, before);
        late.Should().OnlyContain(b => b == 0);
        cache.GetActive(first.Scope, first.Kind).Should().Be(fresh.KeyId);
        cache.GetActiveVersion(first.Scope, first.Kind).Should().Be(fresh.Version);
        cache.Count.Should().Be(1);
    }

    [Fact]
    public void should_cache_expire_and_invalidate_scope_version_lists()
    {
        using var cache = _Cache(size: 10);
        var id1 = Guid.CreateVersion7();
        var id2 = Guid.CreateVersion7();
        var genBeforeForget = cache.Generation;

        cache.SetVersions("scope-a", DataKeyKind.Lookup, [id2, id1], genBeforeForget);
        cache.GetVersions("scope-a", DataKeyKind.Lookup).Should().Equal(id2, id1);

        // ForgetVersions invalidates the scope/kind and rejects late fills from an older generation
        cache.ForgetVersions("scope-a", DataKeyKind.Lookup);
        cache.GetVersions("scope-a", DataKeyKind.Lookup).Should().BeNull();
        cache.SetVersions("scope-a", DataKeyKind.Lookup, [id1], genBeforeForget);
        cache.GetVersions("scope-a", DataKeyKind.Lookup).Should().BeNull();

        // New generation succeeds, then expires after KeyCacheDuration
        cache.SetVersions("scope-a", DataKeyKind.Lookup, [id2, id1], cache.Generation);
        cache.GetVersions("scope-a", DataKeyKind.Lookup).Should().Equal(id2, id1);

        _clock.Advance(TimeSpan.FromMinutes(1));
        cache.GetVersions("scope-a", DataKeyKind.Lookup).Should().BeNull();

        // ForgetScope and Clear also remove cached version lists
        cache.SetVersions("scope-a", DataKeyKind.Lookup, [id2], cache.Generation);
        cache.SetVersions("scope-b", DataKeyKind.Lookup, [id1], cache.Generation);
        cache.ForgetScope("scope-a");
        cache.GetVersions("scope-a", DataKeyKind.Lookup).Should().BeNull();
        cache.GetVersions("scope-b", DataKeyKind.Lookup).Should().Equal(id1);

        cache.Clear();
        cache.GetVersions("scope-b", DataKeyKind.Lookup).Should().BeNull();
    }

    [Fact]
    public void should_reject_stale_active_fill_after_forget_active()
    {
        using var cache = _Cache(size: 10);
        var stale = _Stored("scope-a");
        var genBeforeForget = cache.Generation;

        cache.SetActive("scope-a", DataKeyKind.Lookup, stale.KeyId, version: 1, genBeforeForget);
        cache.GetActiveVersion("scope-a", DataKeyKind.Lookup).Should().Be(1);

        cache.ForgetActive("scope-a", DataKeyKind.Lookup);
        cache.GetActive("scope-a", DataKeyKind.Lookup).Should().BeNull();
        cache.GetActiveVersion("scope-a", DataKeyKind.Lookup).Should().BeNull();

        cache.SetActive("scope-a", DataKeyKind.Lookup, stale.KeyId, version: 1, genBeforeForget);
        cache.GetActiveVersion("scope-a", DataKeyKind.Lookup).Should().BeNull();

        var fresh = _Stored("scope-a");
        cache.SetActive("scope-a", DataKeyKind.Lookup, fresh.KeyId, version: 2, cache.Generation);
        cache.GetActive("scope-a", DataKeyKind.Lookup).Should().Be(fresh.KeyId);
        cache.GetActiveVersion("scope-a", DataKeyKind.Lookup).Should().Be(2);
    }

    [Fact]
    public void should_not_downgrade_an_unexpired_active_key_to_a_lower_version()
    {
        using var cache = _Cache(size: 10);
        var v1 = _Stored("scope-a");
        var v2 = _Stored("scope-a");
        var generation = cache.Generation;

        cache.SetActive("scope-a", DataKeyKind.Lookup, v2.KeyId, version: 2, generation);
        cache.SetActive("scope-a", DataKeyKind.Lookup, v1.KeyId, version: 1, generation);

        cache.GetActive("scope-a", DataKeyKind.Lookup).Should().Be(v2.KeyId);
        cache.GetActiveVersion("scope-a", DataKeyKind.Lookup).Should().Be(2);

        // Once expired, a new fill is accepted normally.
        _clock.Advance(TimeSpan.FromMinutes(1));
        cache.SetActive("scope-a", DataKeyKind.Lookup, v1.KeyId, version: 1, cache.Generation);
        cache.GetActive("scope-a", DataKeyKind.Lookup).Should().Be(v1.KeyId);
        cache.GetActiveVersion("scope-a", DataKeyKind.Lookup).Should().Be(1);
    }

    private DataKeyCache _Cache(int size) =>
        new(_clock, new EncryptionOptions { KeyCacheDuration = TimeSpan.FromMinutes(1), KeyCacheSize = size });

    private static StoredDataKey _Stored(string scope) =>
        new()
        {
            KeyId = Guid.CreateVersion7(),
            Scope = scope,
            Kind = DataKeyKind.Data,
            Version = 1,
            KekProvider = "Local",
            WrappedKey = new WrappedDataKey { KekId = "k", Ciphertext = [] },
        };
}
