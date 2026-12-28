// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Headless.Encryption;
using Headless.MultiTenancy;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class BlindIndexerTests : TestBase
{
    private const string _Purpose = "Beneficiary.NationalId";
    private const string _NationalId = "29001011234567";

    private readonly FakeTimeProvider _clock = new(
        DateTimeOffset.Parse("2026-10-30T00:00:00Z", CultureInfo.InvariantCulture)
    );
    private readonly InMemoryDataKeyStore _store;

    public BlindIndexerTests() => _store = new(_clock);

    [Fact]
    public async Task should_hash_the_same_value_the_same_way_under_one_purpose_and_scope()
    {
        using var host = new EncryptionTestHost(_store);
        var context = new BlindIndexContext(_Purpose) { Scope = "charity-a" };

        var first = await host.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);
        var second = await host.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);

        first.Hash.Should().Equal(second.Hash);
        first.Hash.Should().HaveCount(BlindIndexContext.MaxLength);
        first.KeyVersion.Should().Be(1);
        _store.Snapshot().Should().ContainSingle(k => k.Kind == DataKeyKind.Lookup && k.Scope == "charity-a");
    }

    [Fact]
    public async Task should_hash_differently_per_purpose_and_per_value()
    {
        using var host = new EncryptionTestHost(_store);

        var nationalId = await host.BlindIndexer.ComputeAsync(_Tenant("charity-a"), _NationalId, AbortToken);
        var otherPurpose = await host.BlindIndexer.ComputeAsync(
            new BlindIndexContext("Beneficiary.Phone") { Scope = "charity-a" },
            _NationalId,
            AbortToken
        );
        var otherValue = await host.BlindIndexer.ComputeAsync(_Tenant("charity-a"), "29001011234568", AbortToken);

        otherPurpose.Hash.Should().NotEqual(nationalId.Hash);
        otherValue.Hash.Should().NotEqual(nationalId.Hash);
    }

    [Fact]
    public async Task should_hash_differently_per_tenant_and_the_same_under_the_host_scope()
    {
        using var host = new EncryptionTestHost(_store);

        var tenantA = await host.BlindIndexer.ComputeAsync(_Tenant("charity-a"), _NationalId, AbortToken);
        var tenantB = await host.BlindIndexer.ComputeAsync(_Tenant("charity-b"), _NationalId, AbortToken);

        BlindIndex hostFromA;
        BlindIndex hostFromB;

        using (host.CurrentTenant.Change("charity-a"))
        {
            hostFromA = await host.BlindIndexer.ComputeAsync(BlindIndexContext.Host(_Purpose), _NationalId, AbortToken);
        }

        using (host.CurrentTenant.Change("charity-b"))
        {
            hostFromB = await host.BlindIndexer.ComputeAsync(BlindIndexContext.Host(_Purpose), _NationalId, AbortToken);
        }

        tenantA.Hash.Should().NotEqual(tenantB.Hash);
        hostFromA.Hash.Should().Equal(hostFromB.Hash);
        hostFromA.Hash.Should().NotEqual(tenantA.Hash);
    }

    [Fact]
    public async Task should_use_the_current_tenant_when_the_context_names_no_scope()
    {
        using var host = new EncryptionTestHost(_store);
        var explicitScope = await host.BlindIndexer.ComputeAsync(_Tenant("charity-a"), _NationalId, AbortToken);

        using var _ = host.CurrentTenant.Change("charity-a");
        var ambient = await host.BlindIndexer.ComputeAsync(new BlindIndexContext(_Purpose), _NationalId, AbortToken);

        ambient.Hash.Should().Equal(explicitScope.Hash);
        var context = new BlindIndexContext(_Purpose);
        (await host.BlindIndexer.GetActiveKeyVersionAsync(context, AbortToken)).Should().Be(1);
        host.BlindIndexer.TryGetCachedActiveKeyVersion(context).Should().Be(1);
        (await host.BlindIndexer.ComputeForVersionAsync(context, _NationalId, 1, AbortToken))
            .Should()
            .Be(explicitScope);
    }

    [Fact]
    public async Task should_refuse_a_tenant_scoped_hash_with_no_tenant_instead_of_using_the_host_key()
    {
        using var host = new EncryptionTestHost(_store);

        var act = async () =>
            await host.BlindIndexer.ComputeAsync(new BlindIndexContext(_Purpose), _NationalId, AbortToken);

        await act.Should().ThrowAsync<MissingTenantContextException>().WithMessage("*BlindIndexContext.Host*");
        var context = new BlindIndexContext(_Purpose);
        var read = () => host.BlindIndexer.GetActiveKeyVersionAsync(context, AbortToken).AsTask();
        var cached = () => host.BlindIndexer.TryGetCachedActiveKeyVersion(context);
        var hash = () => host.BlindIndexer.ComputeForVersionAsync(context, _NationalId, 1, AbortToken).AsTask();
        await read.Should().ThrowAsync<MissingTenantContextException>();
        cached.Should().Throw<MissingTenantContextException>().WithMessage("*BlindIndexContext.Host*");
        await hash.Should().ThrowAsync<MissingTenantContextException>();
        _store.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task should_truncate_to_the_requested_length()
    {
        using var host = new EncryptionTestHost(_store);

        var full = await host.BlindIndexer.ComputeAsync(_Tenant("charity-a"), _NationalId, AbortToken);
        var shortened = await host.BlindIndexer.ComputeAsync(
            new BlindIndexContext(_Purpose) { Scope = "charity-a", Length = 16 },
            _NationalId,
            AbortToken
        );

        shortened.Hash.Should().Equal(full.Hash[..16]);
    }

    [Theory]
    [InlineData(BlindIndexContext.MinLength - 1)]
    [InlineData(BlindIndexContext.MaxLength + 1)]
    public void should_refuse_a_length_outside_the_bounds(int length)
    {
        var act = () => new BlindIndexContext(_Purpose) { Length = length };

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task should_return_no_candidates_and_create_no_key_for_a_scope_without_a_lookup_key()
    {
        using var host = new EncryptionTestHost(_store);

        var candidates = await host.BlindIndexer.ComputeCandidatesAsync(_Tenant("charity-a"), _NationalId, AbortToken);

        candidates.Should().BeEmpty();
        var context = _Tenant("charity-a");
        (await host.BlindIndexer.GetActiveKeyVersionAsync(context, AbortToken)).Should().BeNull();
        (await host.BlindIndexer.ComputeForVersionAsync(context, _NationalId, 1, AbortToken)).Should().BeNull();
        _store.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task should_read_the_version_without_unwrapping_and_hash_only_the_requested_key()
    {
        var context = new BlindIndexContext(_Purpose) { Scope = "charity-a", Length = 13 };
        using var writer = new EncryptionTestHost(_store);
        var first = await writer.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);
        await writer.Manager.RotateAsync("charity-a", DataKeyKind.Lookup, AbortToken);

        // A fresh reader cannot unwrap version two. Reading metadata and verifying version one must still work.
        var active = _store.Snapshot().Single(k => k.Version == 2);
        active.WrappedKey.Ciphertext[0] ^= 1;
        using var reader = new EncryptionTestHost(_store);
        (await reader.BlindIndexer.GetActiveKeyVersionAsync(context, AbortToken)).Should().Be(2);
        (await reader.BlindIndexer.ComputeForVersionAsync(context, _NationalId, 1, AbortToken)).Should().Be(first);
        (await reader.BlindIndexer.ComputeForVersionAsync(context, _NationalId, 3, AbortToken)).Should().BeNull();

        await writer.Manager.ShredAsync("charity-a", AbortToken);
        (await reader.BlindIndexer.GetActiveKeyVersionAsync(context, AbortToken)).Should().BeNull();
        (await reader.BlindIndexer.ComputeForVersionAsync(context, _NationalId, 1, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_refuse_to_hash_with_a_cached_key_renumbered_in_the_store()
    {
        using var host = new EncryptionTestHost(_store);
        var context = BlindIndexContext.Host(_Purpose);
        await host.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);
        _store.RenumberVersion(_store.Snapshot().Single().KeyId, 2);

        var hash = () => host.BlindIndexer.ComputeForVersionAsync(context, _NationalId, 2, AbortToken).AsTask();

        await hash.Should().ThrowAsync<CryptographicException>();
    }

    [Fact]
    public async Task should_reject_invalid_versions_and_honor_cancellation_before_reading()
    {
        using var host = new EncryptionTestHost(_store);
        var context = BlindIndexContext.Host(_Purpose);
        var invalid = () => host.BlindIndexer.ComputeForVersionAsync(context, _NationalId, 0, AbortToken).AsTask();
        await invalid.Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("version");

        var canceled = new CancellationToken(canceled: true);
        var read = () => host.BlindIndexer.GetActiveKeyVersionAsync(context, canceled).AsTask();
        var hash = () => host.BlindIndexer.ComputeForVersionAsync(context, _NationalId, 1, canceled).AsTask();
        await read.Should().ThrowAsync<OperationCanceledException>();
        await hash.Should().ThrowAsync<OperationCanceledException>();
        _store.ActiveReads.Should().Be(0);
        _store.ScopeListings.Should().Be(0);
    }

    [Fact]
    public async Task should_pick_up_another_hosts_rotation_immediately_after_clearing_the_local_cache()
    {
        using var writer = new EncryptionTestHost(_store);
        using var reader = new EncryptionTestHost(_store);
        var context = BlindIndexContext.Host(_Purpose);
        var old = await reader.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);
        await writer.Manager.RotateAsync(FieldContext.HostScope, DataKeyKind.Lookup, AbortToken);
        var current = await writer.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);

        (await reader.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken)).Should().Be(old);
        (await reader.BlindIndexer.GetActiveKeyVersionAsync(context, AbortToken)).Should().Be(current.KeyVersion);
        reader.Services.GetRequiredService<IDataKeyCacheInvalidator>().Clear();
        (await reader.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken)).Should().Be(current);
    }

    [Fact]
    public async Task should_read_the_version_list_from_the_store_on_every_candidate_call()
    {
        using var host = new EncryptionTestHost(_store);
        var context = _Tenant("charity-a");
        var v1 = await host.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);
        var listingsBefore = _store.ScopeListings;

        var first = await host.BlindIndexer.ComputeCandidatesAsync(context, _NationalId, AbortToken);
        var second = await host.BlindIndexer.ComputeCandidatesAsync(context, _NationalId, AbortToken);

        first.Should().Equal(v1);
        second.Should().Equal(v1);
        (_store.ScopeListings - listingsBefore).Should().Be(2);
    }

    [Fact]
    public async Task should_find_a_value_another_host_indexed_under_a_version_it_rotated_in_while_this_host_is_warm()
    {
        // given: host A's candidate lookups are warm at version 1
        using var hostA = new EncryptionTestHost(_store);
        using var hostB = new EncryptionTestHost(_store);
        var context = _Tenant("t1");
        await hostA.BlindIndexer.ComputeAsync(context, "x", AbortToken);
        (await hostA.BlindIndexer.ComputeCandidatesAsync(context, "x", AbortToken))
            .Select(c => c.KeyVersion)
            .Should()
            .Equal(1);

        // when: host B rotates and indexes a new value under version 2
        await hostB.Manager.RotateAsync("t1", DataKeyKind.Lookup, AbortToken);
        var written = await hostB.BlindIndexer.ComputeAsync(context, "y", AbortToken);
        var candidates = await hostA.BlindIndexer.ComputeCandidatesAsync(context, "y", AbortToken);

        // then: host A hashes under both versions with no cache clear, so its query finds B's row
        written.KeyVersion.Should().Be(2);
        candidates.Select(c => c.KeyVersion).Should().Equal(2, 1);
        candidates.Should().Contain(written);
    }

    [Fact]
    public async Task should_match_rows_under_both_versions_after_a_rotation_and_drop_the_old_one_once_retired()
    {
        using var host = new EncryptionTestHost(_store, clock: _clock);
        var context = _Tenant("charity-a");
        var stored = await host.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);

        await host.Manager.RotateAsync("charity-a", DataKeyKind.Lookup, AbortToken);
        var rehashed = await host.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);
        var duringRotation = await host.BlindIndexer.ComputeCandidatesAsync(context, _NationalId, AbortToken);

        rehashed.KeyVersion.Should().Be(2);
        rehashed.Hash.Should().NotEqual(stored.Hash);
        duringRotation.Select(c => c.KeyVersion).Should().Equal(2, 1);
        duringRotation[0].Hash.Should().Equal(rehashed.Hash);
        duringRotation[1].Hash.Should().Equal(stored.Hash);

        _clock.Advance(TimeSpan.FromHours(1));
        (await host.Manager.RetireAsync("charity-a", DataKeyKind.Lookup, 1, AbortToken)).Should().BeTrue();
        var afterRetirement = await host.BlindIndexer.ComputeCandidatesAsync(context, _NationalId, AbortToken);

        afterRetirement.Should().ContainSingle().Which.KeyVersion.Should().Be(2);
        afterRetirement[0].Hash.Should().Equal(rehashed.Hash);
    }

    [Fact]
    public async Task should_rehash_a_row_stored_under_an_older_version_and_leave_a_current_one()
    {
        using var host = new EncryptionTestHost(_store);
        var context = _Tenant("charity-a");
        var stored = await host.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);
        (await host.BlindIndexer.RehashAsync(context, _NationalId, stored.KeyVersion, AbortToken)).Should().BeNull();

        await host.Manager.RotateAsync("charity-a", DataKeyKind.Lookup, AbortToken);
        var rehashed = await host.BlindIndexer.RehashAsync(context, _NationalId, stored.KeyVersion, AbortToken);
        var current = await host.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);

        rehashed.Should().Be(current);
        rehashed!.Value.KeyVersion.Should().Be(2);
        (await host.BlindIndexer.RehashAsync(context, _NationalId, 2, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_not_move_a_row_back_to_the_version_a_stale_host_still_caches()
    {
        using var hostA = new EncryptionTestHost(_store);
        using var hostB = new EncryptionTestHost(_store);
        var context = _Tenant("charity-a");
        await hostB.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);

        // host A rotates and rehashes the row; host B's cached active key is still version 1
        await hostA.Manager.RotateAsync("charity-a", DataKeyKind.Lookup, AbortToken);
        var onA = await hostA.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);

        var onB = await hostB.BlindIndexer.RehashAsync(context, _NationalId, onA.KeyVersion, AbortToken);

        onB.Should().BeNull();
    }

    [Fact]
    public async Task should_refuse_to_rehash_for_a_shredded_tenant()
    {
        using var host = new EncryptionTestHost(_store);
        await host.BlindIndexer.ComputeAsync(_Tenant("charity-a"), _NationalId, AbortToken);
        await host.Manager.ShredAsync("charity-a", AbortToken);

        var act = () => host.BlindIndexer.RehashAsync(_Tenant("charity-a"), _NationalId, 1, AbortToken).AsTask();

        await act.Should().ThrowAsync<DataKeyScopeShreddedException>();
    }

    [Fact]
    public async Task should_show_another_hosts_rotation_to_queries_at_once()
    {
        using var hostA = new EncryptionTestHost(_store);
        using var hostB = new EncryptionTestHost(_store);
        var context = _Tenant("charity-a");
        await hostB.BlindIndexer.ComputeCandidatesAsync(context, _NationalId, AbortToken);
        await hostA.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);

        await hostA.Manager.RotateAsync("charity-a", DataKeyKind.Lookup, AbortToken);
        var written = await hostA.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);
        var candidates = await hostB.BlindIndexer.ComputeCandidatesAsync(context, _NationalId, AbortToken);

        candidates.Should().Contain(c => c.KeyVersion == written.KeyVersion && c.Hash.SequenceEqual(written.Hash));
    }

    [Fact]
    public async Task should_refuse_to_retire_the_active_version_or_a_data_key()
    {
        using var host = new EncryptionTestHost(_store);
        await host.Manager.EnsureAsync("charity-a", AbortToken);

        var retireActive = () => host.Manager.RetireAsync("charity-a", DataKeyKind.Lookup, 1, AbortToken);
        var retireData = () => host.Manager.RetireAsync("charity-a", DataKeyKind.Data, 1, AbortToken);

        await retireActive.Should().ThrowAsync<InvalidOperationException>().WithMessage("*active*");
        await retireData.Should().ThrowAsync<ArgumentException>().WithMessage("*Only lookup keys*");
        _store.Snapshot().Should().HaveCount(2);
    }

    [Fact]
    public async Task should_report_false_when_retiring_a_version_that_does_not_exist()
    {
        using var host = new EncryptionTestHost(_store);
        await host.Manager.EnsureAsync("charity-a", AbortToken);

        var retired = await host.Manager.RetireAsync("charity-a", DataKeyKind.Lookup, 7, AbortToken);

        retired.Should().BeFalse();
    }

    [Fact]
    public async Task should_stop_hashing_for_a_shredded_tenant_and_leave_the_host_hash_unchanged()
    {
        using var host = new EncryptionTestHost(_store);
        var hostBefore = await host.BlindIndexer.ComputeAsync(
            BlindIndexContext.Host(_Purpose),
            _NationalId,
            AbortToken
        );
        await host.BlindIndexer.ComputeAsync(_Tenant("charity-a"), _NationalId, AbortToken);

        await host.Manager.ShredAsync("charity-a", AbortToken);

        var write = () => host.BlindIndexer.ComputeAsync(_Tenant("charity-a"), _NationalId, AbortToken).AsTask();
        await write.Should().ThrowAsync<DataKeyScopeShreddedException>();
        var candidates = await host.BlindIndexer.ComputeCandidatesAsync(_Tenant("charity-a"), _NationalId, AbortToken);
        candidates.Should().BeEmpty();
        var hostAfter = await host.BlindIndexer.ComputeAsync(BlindIndexContext.Host(_Purpose), _NationalId, AbortToken);
        hostAfter.Hash.Should().Equal(hostBefore.Hash);
    }

    [Fact]
    public async Task should_hash_under_a_new_key_after_the_tenant_is_reopened()
    {
        using var host = new EncryptionTestHost(_store);
        var before = await host.BlindIndexer.ComputeAsync(_Tenant("charity-a"), _NationalId, AbortToken);
        await host.Manager.ShredAsync("charity-a", AbortToken);

        await host.Manager.EnsureAsync("charity-a", AbortToken);
        var after = await host.BlindIndexer.ComputeAsync(_Tenant("charity-a"), _NationalId, AbortToken);

        after.Hash.Should().NotEqual(before.Hash);
    }

    [Fact]
    public async Task should_keep_the_value_and_key_material_out_of_logs_and_exceptions()
    {
        using var logs = new RecordingLoggerProvider();
        using var host = new EncryptionTestHost(_store, logs: logs, clock: _clock);
        await host.BlindIndexer.ComputeAsync(_Tenant("charity-a"), _NationalId, AbortToken);
        await host.Manager.RotateAsync("charity-a", DataKeyKind.Lookup, AbortToken);
        _clock.Advance(TimeSpan.FromHours(1));
        await host.Manager.RetireAsync("charity-a", DataKeyKind.Lookup, 1, AbortToken);
        await host.Manager.ShredAsync("charity-a", AbortToken);

        var write = () => host.BlindIndexer.ComputeAsync(_Tenant("charity-a"), _NationalId, AbortToken).AsTask();
        var noTenant = () =>
            host.BlindIndexer.ComputeAsync(new BlindIndexContext(_Purpose), _NationalId, AbortToken).AsTask();
        var shredded = await write.Should().ThrowAsync<DataKeyScopeShreddedException>();
        var missing = await noTenant.Should().ThrowAsync<MissingTenantContextException>();

        var rendered = logs.Entries.Select(static e => e.Rendered).ToList();
        rendered.Should().NotBeEmpty();
        rendered.Should().NotContain(m => m.Contains(_NationalId, StringComparison.Ordinal));
        rendered.Should().NotContain(m => m.Contains(EncryptionTestHost.KeyOneValue, StringComparison.Ordinal));
        shredded.Which.Message.Should().NotContain(_NationalId);
        missing.Which.Message.Should().NotContain(_NationalId);
    }

    [Fact]
    public void should_compare_blind_indexes_by_version_and_hash_bytes()
    {
        var index = new BlindIndex(1, [1, 2, 3]);
        var same = new BlindIndex(1, [1, 2, 3]);
        var otherVersion = new BlindIndex(2, [1, 2, 3]);
        var otherHash = new BlindIndex(1, [1, 2, 4]);

        (index == same).Should().BeTrue();
        index.Equals((object)same).Should().BeTrue();
        index.GetHashCode().Should().Be(same.GetHashCode());
        (index != otherVersion).Should().BeTrue();
        (index != otherHash).Should().BeTrue();
        index.Equals("not an index").Should().BeFalse();
        default(BlindIndex).Should().Be(default(BlindIndex));
    }

    [Fact]
    public async Task should_refuse_value_with_lone_surrogate_instead_of_sharing_an_index()
    {
        // given - the lenient UTF-8 encoder mapped both lone surrogates to U+FFFD, so the two values hashed alike
        using var host = new EncryptionTestHost(_store);
        var context = _Tenant("charity-a");

        // when
        var high = async () => await host.BlindIndexer.ComputeAsync(context, "a\uD800", AbortToken);
        var low = async () => await host.BlindIndexer.ComputeAsync(context, "a\uDC00", AbortToken);

        // then
        await high.Should().ThrowExactlyAsync<ArgumentException>().WithParameterName("value");
        await low.Should().ThrowExactlyAsync<ArgumentException>().WithParameterName("value");
        _store.Snapshot().Should().BeEmpty("invalid input must not create keys");
    }

    [Fact]
    public async Task should_refuse_lone_surrogate_before_store_access_on_all_single_value_methods()
    {
        // given
        using var host = new EncryptionTestHost(_store);
        var uninitialized = _Tenant("charity-new");
        var current = _Tenant("charity-current");
        var shredded = _Tenant("charity-shredded");
        await host.Manager.EnsureAsync("charity-current", AbortToken);
        await host.Manager.EnsureAsync("charity-shredded", AbortToken);
        await host.Manager.ShredAsync("charity-shredded", AbortToken);
        var bad = "a\uD800";

        // when / then: uninitialized scope
        await host
            .BlindIndexer.Invoking(x => x.ComputeCandidatesAsync(uninitialized, bad, AbortToken).AsTask())
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("value");
        await host
            .BlindIndexer.Invoking(x => x.ComputeForVersionAsync(uninitialized, bad, 1, AbortToken).AsTask())
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("value");
        await host
            .BlindIndexer.Invoking(x => x.RehashAsync(uninitialized, bad, 0, AbortToken).AsTask())
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("value");
        _store.Snapshot().Should().NotContain(k => k.Scope == "charity-new");

        // when / then: current version already matches storedKeyVersion
        await host
            .BlindIndexer.Invoking(x => x.RehashAsync(current, bad, 1, AbortToken).AsTask())
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("value");

        // when / then: shredded scope must report ArgumentException rather than DataKeyScopeShreddedException or empty
        await host
            .BlindIndexer.Invoking(x => x.ComputeAsync(shredded, bad, AbortToken).AsTask())
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("value");
        await host
            .BlindIndexer.Invoking(x => x.RehashAsync(shredded, bad, 0, AbortToken).AsTask())
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("value");
        await host
            .BlindIndexer.Invoking(x => x.ComputeCandidatesAsync(shredded, bad, AbortToken).AsTask())
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("value");
        await host
            .BlindIndexer.Invoking(x => x.ComputeForVersionAsync(shredded, bad, 1, AbortToken).AsTask())
            .Should()
            .ThrowExactlyAsync<ArgumentException>()
            .WithParameterName("value");
    }

    [Fact]
    public async Task should_read_cached_active_key_version_without_touching_store_and_reflect_rotation_expiry_clear_and_shred()
    {
        var cacheDuration = TimeSpan.FromMinutes(5);
        using var host = new EncryptionTestHost(_store, options: o => o.KeyCacheDuration = cacheDuration);
        var context = _Tenant("charity-a");

        // Null context is refused
        var nullAct = () => host.BlindIndexer.TryGetCachedActiveKeyVersion(null!);
        nullAct.Should().ThrowExactly<ArgumentNullException>().WithParameterName("context");

        // Uncached scope returns null without reading or writing the store
        host.BlindIndexer.TryGetCachedActiveKeyVersion(context).Should().BeNull();
        _store.ActiveReads.Should().Be(0);
        _store.ScopeListings.Should().Be(0);
        _store.Snapshot().Should().BeEmpty();

        // After computing an index, the cached version is returned with zero store reads
        await host.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);
        var readsAfterCompute = _store.ActiveReads;
        var listingsAfterCompute = _store.ScopeListings;
        host.BlindIndexer.TryGetCachedActiveKeyVersion(context).Should().Be(1);
        _store.ActiveReads.Should().Be(readsAfterCompute);
        _store.ScopeListings.Should().Be(listingsAfterCompute);

        // Local rotation updates the cached active version immediately
        await host.Manager.RotateAsync("charity-a", DataKeyKind.Lookup, AbortToken);
        var readsAfterRotate = _store.ActiveReads;
        var listingsAfterRotate = _store.ScopeListings;
        host.BlindIndexer.TryGetCachedActiveKeyVersion(context).Should().Be(2);
        _store.ActiveReads.Should().Be(readsAfterRotate);
        _store.ScopeListings.Should().Be(listingsAfterRotate);

        // Expiry clears the cached active version without reading the store
        host.Clock.Advance(cacheDuration);
        host.BlindIndexer.TryGetCachedActiveKeyVersion(context).Should().BeNull();
        _store.ActiveReads.Should().Be(readsAfterRotate);
        _store.ScopeListings.Should().Be(listingsAfterRotate);

        // Candidate batch warms the cached active version on a cold cache too
        await host.BlindIndexer.ComputeAllCandidatesAsync(context, [_NationalId], AbortToken);
        var readsAfterCandidates = _store.ActiveReads;
        var listingsAfterCandidates = _store.ScopeListings;
        host.BlindIndexer.TryGetCachedActiveKeyVersion(context).Should().Be(2);
        _store.ActiveReads.Should().Be(readsAfterCandidates);
        _store.ScopeListings.Should().Be(listingsAfterCandidates);

        // Explicit cache invalidation clears the cached active version
        host.Services.GetRequiredService<IDataKeyCacheInvalidator>().Clear();
        host.BlindIndexer.TryGetCachedActiveKeyVersion(context).Should().BeNull();

        // Re-warm then shred clears the cached active version
        await host.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);
        host.BlindIndexer.TryGetCachedActiveKeyVersion(context).Should().Be(2);
        await host.Manager.ShredAsync("charity-a", AbortToken);
        host.BlindIndexer.TryGetCachedActiveKeyVersion(context).Should().BeNull();
    }

    private static BlindIndexContext _Tenant(string tenantId) => new(_Purpose) { Scope = tenantId };
}
