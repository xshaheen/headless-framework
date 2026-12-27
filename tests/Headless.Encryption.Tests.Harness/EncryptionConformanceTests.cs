// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless.Encryption;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// The provider-neutral contract of the encryption key stores, run against a real database. A provider leaf derives
/// from it, supplies its <see cref="IEncryptionFixture" />, and overrides every test with <c>[Fact]</c>.
/// </summary>
/// <remarks>
/// Tests that share the default table use their own tenant scopes; tests that touch every key (re-wrap, paging) get a
/// table of their own.
/// </remarks>
public abstract class EncryptionConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : IEncryptionFixture
{
    private const string _SharedTable = "enc_shared";
    private const string _Purpose = "Beneficiary.NationalId";
    private const string _NationalId = "29001011234567";

    protected TFixture Fixture { get; } = fixture;

    [Fact]
    public virtual async Task should_provision_the_host_keys_and_round_trip_a_tenant_value()
    {
        await using var host = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);

        // The deploy step ran; the host-keys check a starting host runs now passes.
        await host
            .Services.GetServices<IResourceProvisioner>()
            .Single(p => string.Equals(p.Kind, "EncryptionKeys", StringComparison.Ordinal))
            .VerifyAsync(AbortToken);

        var hostKeys = await host.Store.ListScopeAsync(FieldContext.HostScope, AbortToken);
        hostKeys.Select(k => k.Kind).Should().BeEquivalentTo([DataKeyKind.Data, DataKeyKind.Lookup]);
        var schema = host.Services.GetServices<SchemaContribution>().Single();
        schema.HostStateTables.Should().Contain(_SharedTable).And.HaveCount(2);
        schema.HostStateTables.Should().BeEquivalentTo(schema.Objects.Select(o => o.Name));

        using (host.CurrentTenant.Change(_Scope("round-trip")))
        {
            var encrypted = await host.Encryptor.EncryptAsync(_NationalId, new FieldContext(_Purpose), AbortToken);
            var decrypted = await host.Encryptor.DecryptAsync(encrypted, new FieldContext(_Purpose), AbortToken);

            decrypted.GetString().Should().Be(_NationalId);
            decrypted.KeyIsCurrent.Should().BeTrue();
        }
    }

    [Fact]
    public virtual async Task should_create_one_data_key_when_two_hosts_race_on_a_new_tenant()
    {
        await using var hostA = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        await using var hostB = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        var scope = _Scope("race");
        var context = new FieldContext(_Purpose) { Scope = scope };

        var frames = await Task.WhenAll(
            Enumerable
                .Range(0, 20)
                .Select(i =>
                    Task.Run(
                        async () =>
                            await (i % 2 == 0 ? hostA : hostB).Encryptor.EncryptAsync(_NationalId, context, AbortToken),
                        AbortToken
                    )
                )
        );

        var keys = await hostA.Store.ListScopeAsync(scope, AbortToken);
        keys.Should().ContainSingle().Which.Version.Should().Be(1);
        frames.Select(f => f.KeyId).Distinct().Should().ContainSingle().Which.Should().Be(keys[0].KeyId);
        (await hostB.Encryptor.DecryptStringAsync(frames[0], context, AbortToken)).Should().Be(_NationalId);
        (await hostA.Encryptor.DecryptStringAsync(frames[1], context, AbortToken)).Should().Be(_NationalId);
    }

    [Fact]
    public virtual async Task should_keep_a_new_data_key_when_a_callers_transaction_scope_rolls_back()
    {
        await using var hostA = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        await using var hostB = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        var context = new FieldContext(_Purpose) { Scope = _Scope("rolled-back") };
        EncryptedValue encrypted;

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            encrypted = await hostA.Encryptor.EncryptAsync(_NationalId, context, AbortToken);
        }

        // Host A cached the key when it created it, so only another host shows whether the table still holds it.
        (await hostB.Encryptor.DecryptStringAsync(encrypted, context, AbortToken)).Should().Be(_NationalId);
    }

    [Fact]
    public virtual async Task should_decrypt_both_versions_and_flag_the_old_one_after_rotation()
    {
        await using var host = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        var scope = _Scope("rotate");
        var context = new FieldContext(_Purpose) { Scope = scope };
        var old = await host.Encryptor.EncryptAsync(_NationalId, context, AbortToken);

        var newKeyId = await host.Manager.RotateAsync(scope, DataKeyKind.Data, AbortToken);
        var fresh = await host.Encryptor.EncryptAsync(_NationalId, context, AbortToken);

        fresh.KeyId.Should().Be(newKeyId).And.NotBe(old.KeyId);
        (await host.Store.GetActiveAsync(scope, DataKeyKind.Data, AbortToken))!.Version.Should().Be(2);

        var oldDecryption = await host.Encryptor.DecryptAsync(old, context, AbortToken);
        oldDecryption.GetString().Should().Be(_NationalId);
        oldDecryption.KeyIsCurrent.Should().BeFalse();
        (await host.Encryptor.DecryptAsync(fresh, context, AbortToken)).KeyIsCurrent.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_stop_decrypting_on_every_host_within_the_cache_duration_after_a_shred()
    {
        await using var hostA = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        await using var hostB = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        var shredded = _Scope("shred");
        var kept = _Scope("kept");
        var shreddedContext = new FieldContext(_Purpose) { Scope = shredded };
        var keptContext = new FieldContext(_Purpose) { Scope = kept };
        var gone = await hostA.Encryptor.EncryptAsync(_NationalId, shreddedContext, AbortToken);
        var stays = await hostA.Encryptor.EncryptAsync(_NationalId, keptContext, AbortToken);
        (await hostB.Encryptor.DecryptStringAsync(gone, shreddedContext, AbortToken)).Should().Be(_NationalId);

        (await hostA.Manager.ShredAsync(shredded, AbortToken)).Should().Be(1);

        (await hostA.Store.ListScopeAsync(shredded, AbortToken)).Should().BeEmpty();
        await _ShouldBeMissingAsync(hostA, gone, shreddedContext);

        hostB.Clock.Advance(TimeSpan.FromMinutes(5));

        await _ShouldBeMissingAsync(hostB, gone, shreddedContext);
        (await hostB.Encryptor.DecryptStringAsync(stays, keptContext, AbortToken)).Should().Be(_NationalId);
    }

    [Fact]
    public virtual async Task should_reload_replaced_keys_on_a_reused_host_even_when_the_version_starts_over()
    {
        await using var host = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        await using var other = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        var scope = _Scope("reset");
        var field = new FieldContext(_Purpose) { Scope = scope };
        var lookup = new BlindIndexContext(_Purpose) { Scope = scope };
        var encrypted = await host.Encryptor.EncryptAsync(_NationalId, field, AbortToken);
        var original = await host.BlindIndexer.ComputeAsync(lookup, _NationalId, AbortToken);

        await other.Manager.ShredAsync(scope, AbortToken);
        await other.Manager.EnsureAsync(scope, AbortToken);
        var replacement = await other.BlindIndexer.ComputeAsync(lookup, _NationalId, AbortToken);
        replacement.KeyVersion.Should().Be(original.KeyVersion);
        replacement.Hash.Should().NotEqual(original.Hash);
        host.Services.GetRequiredService<IDataKeyCacheInvalidator>().Clear();

        await _ShouldBeMissingAsync(host, encrypted, field);
        (await host.BlindIndexer.ComputeAsync(lookup, _NationalId, AbortToken)).Should().Be(replacement);
    }

    [Fact]
    public virtual async Task should_leave_no_key_when_a_shred_races_first_encryptions_and_refuse_new_ones()
    {
        await using var hostA = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        await using var hostB = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        var scope = _Scope("shred-race");
        var context = new FieldContext(_Purpose) { Scope = scope };

        var encryptions = Enumerable
            .Range(0, 20)
            .Select(i =>
                Task.Run(
                    async () =>
                    {
                        try
                        {
                            await (i % 2 == 0 ? hostA : hostB).Encryptor.EncryptAsync(_NationalId, context, AbortToken);
                        }
                        catch (DataKeyScopeShreddedException)
                        {
                            // Queued behind the shred: refused, as a final shred must be.
                        }
                    },
                    AbortToken
                )
            )
            .ToList();
        var shred = Task.Run(() => hostB.Manager.ShredAsync(scope, AbortToken), AbortToken);
        await Task.WhenAll([.. encryptions, shred]);

        // Every insert either landed before the shred, which deleted it, or saw the shred and was refused.
        (await hostA.Store.ListScopeAsync(scope, AbortToken)).Should().BeEmpty();

        var encrypt = () => hostB.Encryptor.EncryptAsync(_NationalId, context, AbortToken).AsTask();
        await encrypt.Should().ThrowAsync<DataKeyScopeShreddedException>();

        await hostA.Manager.EnsureAsync(scope, AbortToken);
        (await hostA.Store.ListScopeAsync(scope, AbortToken)).Should().HaveCount(2);
        var encrypted = await hostA.Encryptor.EncryptAsync(_NationalId, context, AbortToken);
        (await hostB.Encryptor.DecryptStringAsync(encrypted, context, AbortToken)).Should().Be(_NationalId);
    }

    [Fact]
    public virtual async Task should_report_whether_a_scope_is_shredded_across_shred_and_reopen()
    {
        await using var hostA = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        await using var hostB = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        var scope = _Scope("shred-query");
        var emptyScope = _Scope("shred-empty");
        var upper = scope.ToUpperInvariant();

        // Unknown and live scopes are not shredded.
        (await hostA.Manager.IsScopeShreddedAsync(scope, AbortToken)).Should().BeFalse();
        (await hostA.Store.IsScopeShreddedAsync(scope, AbortToken)).Should().BeFalse();
        await hostA.Manager.EnsureAsync(scope, AbortToken);
        (await hostA.Manager.IsScopeShreddedAsync(scope, AbortToken)).Should().BeFalse();

        // Shredding marks the scope shredded immediately across hosts, without waiting for cache expiry.
        (await hostA.Manager.ShredAsync(scope, AbortToken)).Should().Be(2);
        (await hostA.Manager.IsScopeShreddedAsync(scope, AbortToken)).Should().BeTrue();
        (await hostB.Manager.IsScopeShreddedAsync(scope, AbortToken)).Should().BeTrue();
        (await hostB.Store.IsScopeShreddedAsync(scope, AbortToken)).Should().BeTrue();
        (await hostA.Manager.IsScopeShreddedAsync(upper, AbortToken)).Should().BeFalse();

        // Shredding a scope that never had keys still marks it shredded.
        (await hostA.Manager.ShredAsync(emptyScope, AbortToken)).Should().Be(0);
        (await hostB.Manager.IsScopeShreddedAsync(emptyScope, AbortToken)).Should().BeTrue();

        // Reopening via EnsureAsync clears the shredded marker.
        await hostA.Manager.EnsureAsync(scope, AbortToken);
        (await hostA.Manager.IsScopeShreddedAsync(scope, AbortToken)).Should().BeFalse();
        (await hostB.Manager.IsScopeShreddedAsync(scope, AbortToken)).Should().BeFalse();

        // Reopening directly via TryInsertAsync(reopenShreddedScope: true) also clears the shredded marker.
        (await hostA.Store.TryInsertAsync(_Key(emptyScope, version: 1), reopenShreddedScope: true, AbortToken))
            .Should()
            .Be(DataKeyInsertResult.Inserted);
        (await hostB.Store.IsScopeShreddedAsync(emptyScope, AbortToken)).Should().BeFalse();

        // Direct store queries refuse malformed or overlong scopes before hitting the database so providers never
        // disagree (for example, SQL Server trailing-space padding vs ordinal comparison).
        await FluentActions
            .Awaiting(() => hostA.Store.IsScopeShreddedAsync(null!, AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>()
            .WithParameterName("scope");
        await FluentActions
            .Awaiting(() => hostA.Store.IsScopeShreddedAsync(scope + " ", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("scope");
        await FluentActions
            .Awaiting(() => hostA.Store.IsScopeShreddedAsync(" " + scope, AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("scope");
        await FluentActions
            .Awaiting(() => hostA.Store.IsScopeShreddedAsync("nul\0char", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("scope");
        await FluentActions
            .Awaiting(() => hostA.Store.IsScopeShreddedAsync("a\uD800", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("scope");
        await FluentActions
            .Awaiting(() =>
                hostA.Store.IsScopeShreddedAsync(new string('t', DataKeyFieldLimits.ScopeMaxLength + 1), AbortToken)
            )
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("scope");
    }

    [Fact]
    public virtual async Task should_list_only_currently_shredded_scopes()
    {
        var table = EncryptionFixtureExtensions.UniqueTable();
        await using var hostA = await Fixture.CreateHostAsync(table, cancellationToken: AbortToken);
        await using var hostB = await Fixture.CreateHostAsync(table, cancellationToken: AbortToken);
        var live = _Scope("list-live");
        var shreddedA = _Scope("list-shred-a");
        var shreddedUpper = shreddedA.ToUpperInvariant();
        var shreddedEmpty = _Scope("list-shred-empty");
        var reopenedViaEnsure = _Scope("list-reopen-ensure");
        var reopenedViaInsert = _Scope("list-reopen-insert");

        // Prime both hosts before any shred so a second host must bypass caching to observe mutations.
        (await hostA.Manager.ListShreddedScopesAsync(AbortToken)).Should().BeEmpty();
        (await hostB.Manager.ListShreddedScopesAsync(AbortToken)).Should().BeEmpty();
        (await hostA.Store.ListShreddedScopesAsync(AbortToken)).Should().BeEmpty();

        await hostA.Manager.EnsureAsync(live, AbortToken);
        await hostA.Manager.EnsureAsync(shreddedA, AbortToken);
        await hostA.Manager.EnsureAsync(shreddedUpper, AbortToken);
        await hostA.Manager.EnsureAsync(reopenedViaEnsure, AbortToken);

        await hostA.Manager.ShredAsync(shreddedA, AbortToken);
        await hostA.Manager.ShredAsync(shreddedEmpty, AbortToken);
        await hostA.Manager.ShredAsync(reopenedViaEnsure, AbortToken);
        await hostA.Manager.ShredAsync(reopenedViaInsert, AbortToken);

        // Host B sees the shredded scopes immediately without advancing its clock.
        (await hostB.Manager.ListShreddedScopesAsync(AbortToken))
            .Should()
            .BeEquivalentTo([shreddedA, shreddedEmpty, reopenedViaEnsure, reopenedViaInsert]);

        await hostA.Manager.EnsureAsync(reopenedViaEnsure, AbortToken);
        (await hostA.Store.TryInsertAsync(_Key(reopenedViaInsert, version: 1), reopenShreddedScope: true, AbortToken))
            .Should()
            .Be(DataKeyInsertResult.Inserted);

        // Host B sees both reopens immediately without advancing its clock.
        (await hostA.Manager.ListShreddedScopesAsync(AbortToken)).Should().BeEquivalentTo([shreddedA, shreddedEmpty]);
        (await hostB.Manager.ListShreddedScopesAsync(AbortToken)).Should().BeEquivalentTo([shreddedA, shreddedEmpty]);
        (await hostB.Store.ListShreddedScopesAsync(AbortToken)).Should().BeEquivalentTo([shreddedA, shreddedEmpty]);
    }

    [Fact]
    public virtual async Task should_rewrap_every_key_so_old_values_decrypt_under_the_new_key_encryption_key()
    {
        var table = EncryptionFixtureExtensions.UniqueTable();
        var context = new FieldContext(_Purpose) { Scope = _Scope("rewrap") };
        EncryptedValue encrypted;

        await using (var before = await Fixture.CreateHostAsync(table, cancellationToken: AbortToken))
        {
            encrypted = await before.Encryptor.EncryptAsync(_NationalId, context, AbortToken);
        }

        await using (
            var rotating = await Fixture.CreateHostAsync(
                table,
                EncryptionFixtureExtensions.UseBothKeysWithKeyTwoActive,
                cancellationToken: AbortToken
            )
        )
        {
            // The host Data and Lookup keys plus the tenant's Data key.
            (await rotating.Manager.RewrapAsync(AbortToken)).Should().Be(3);
            (await rotating.Manager.RewrapAsync(AbortToken)).Should().Be(0);
            (await rotating.Store.ListAsync(null, 100, AbortToken))
                .Should()
                .OnlyContain(k => k.WrappedKey.KekId == EncryptionFixtureExtensions.KeyTwo);
        }

        await using var after = await Fixture.CreateHostAsync(
            table,
            EncryptionFixtureExtensions.UseKeyTwoOnly,
            cancellationToken: AbortToken
        );
        (await after.Encryptor.DecryptStringAsync(encrypted, context, AbortToken)).Should().Be(_NationalId);
    }

    [Fact]
    public virtual async Task should_refuse_an_insert_whose_version_is_taken()
    {
        await using var host = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        var scope = _Scope("insert");

        (await host.Store.TryInsertAsync(_Key(scope, version: 1), false, AbortToken))
            .Should()
            .Be(DataKeyInsertResult.Inserted);
        (await host.Store.TryInsertAsync(_Key(scope, version: 1), false, AbortToken))
            .Should()
            .Be(DataKeyInsertResult.VersionTaken);
        (await host.Store.TryInsertAsync(_Key(scope, version: 2), false, AbortToken))
            .Should()
            .Be(DataKeyInsertResult.Inserted);

        var active = await host.Store.GetActiveAsync(scope, DataKeyKind.Data, AbortToken);
        active!.Version.Should().Be(2);
        (await host.Store.GetAsync(active.KeyId, AbortToken))!.WrappedKey.Ciphertext.Should().Equal(1, 2, 3);
        (await host.Store.GetActiveAsync(scope, DataKeyKind.Lookup, AbortToken)).Should().BeNull();
        (await host.Store.GetAsync(Guid.CreateVersion7(), AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task should_delete_a_version_only_while_a_newer_one_exists()
    {
        await using var host = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        var scope = _Scope("retire");
        var v2 = _Key(scope, version: 2, DataKeyKind.Lookup);
        await host.Store.TryInsertAsync(_Key(scope, version: 1, DataKeyKind.Lookup), false, AbortToken);
        await host.Store.TryInsertAsync(v2, false, AbortToken);
        await host.Store.TryInsertAsync(_Key(scope, version: 1), false, AbortToken);

        var negativeAge = () =>
            host.Store.DeleteSupersededVersionAsync(scope, DataKeyKind.Lookup, 1, TimeSpan.FromSeconds(-1), AbortToken);
        await negativeAge.Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("minimumSupersededAge");

        (await host.Store.DeleteSupersededVersionAsync(scope, DataKeyKind.Lookup, 2, TimeSpan.Zero, AbortToken))
            .Status.Should()
            .Be(DataKeyDeleteSupersededStatus.NotSuperseded);
        (await host.Store.DeleteSupersededVersionAsync(scope, DataKeyKind.Data, 1, TimeSpan.Zero, AbortToken))
            .Status.Should()
            .Be(DataKeyDeleteSupersededStatus.NotSuperseded);

        var storedV2 = (await host.Store.GetVersionAsync(scope, DataKeyKind.Lookup, 2, AbortToken))!;
        var tooEarly = await host.Store.DeleteSupersededVersionAsync(
            scope,
            DataKeyKind.Lookup,
            1,
            TimeSpan.FromMinutes(5),
            AbortToken
        );
        tooEarly.Status.Should().Be(DataKeyDeleteSupersededStatus.TooEarly);
        tooEarly.EarliestRetryAt.Should().Be(storedV2.CreatedAt.ToUniversalTime() + TimeSpan.FromMinutes(5));

        (await host.Store.DeleteSupersededVersionAsync(scope, DataKeyKind.Lookup, 1, TimeSpan.Zero, AbortToken))
            .Status.Should()
            .Be(DataKeyDeleteSupersededStatus.Deleted);
        (await host.Store.DeleteSupersededVersionAsync(scope, DataKeyKind.Lookup, 1, TimeSpan.Zero, AbortToken))
            .Status.Should()
            .Be(DataKeyDeleteSupersededStatus.NotSuperseded);

        var remaining = await host.Store.ListScopeAsync(scope, AbortToken);
        remaining
            .Select(k => (k.Kind, k.Version))
            .Should()
            .BeEquivalentTo([(DataKeyKind.Lookup, 2), (DataKeyKind.Data, 1)]);
    }

    [Fact]
    public virtual async Task should_match_a_blind_index_across_hosts_through_a_rotation_and_retirement()
    {
        await using var writer = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        await using var reader = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        var scope = _Scope("blind");
        var context = new BlindIndexContext(_Purpose) { Scope = scope };

        (await reader.BlindIndexer.ComputeCandidatesAsync(context, _NationalId, AbortToken)).Should().BeEmpty();
        (await reader.BlindIndexer.GetActiveKeyVersionAsync(context, AbortToken)).Should().BeNull();
        await writer.Manager.RotateAsync(scope, DataKeyKind.Data, AbortToken);
        (await reader.BlindIndexer.ComputeForVersionAsync(context, _NationalId, 1, AbortToken)).Should().BeNull();
        var first = await writer.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);

        // The reader's candidate lookups are warm at version 1 before the writer rotates.
        (await reader.BlindIndexer.ComputeCandidatesAsync(context, _NationalId, AbortToken)).Should().Equal(first);
        await writer.Manager.RotateAsync(scope, DataKeyKind.Lookup, AbortToken);
        var second = await writer.BlindIndexer.ComputeAsync(context, _NationalId, AbortToken);
        (await reader.BlindIndexer.GetActiveKeyVersionAsync(context, AbortToken)).Should().Be(2);
        (await reader.BlindIndexer.ComputeForVersionAsync(context, _NationalId, 1, AbortToken)).Should().Be(first);
        (await reader.BlindIndexer.ComputeForVersionAsync(context, _NationalId, 2, AbortToken)).Should().Be(second);
        var both = await reader.BlindIndexer.ComputeCandidatesAsync(context, _NationalId, AbortToken);

        both.Select(c => c.KeyVersion).Should().Equal(2, 1);
        both[0].Hash.Should().Equal(second.Hash);
        both[1].Hash.Should().Equal(first.Hash);
        (await reader.BlindIndexer.RehashAsync(context, _NationalId, first.KeyVersion, AbortToken)).Should().Be(second);

        var superseding = (await writer.Store.GetVersionAsync(scope, DataKeyKind.Lookup, 2, AbortToken))!;
        var expectedDeadline = superseding.CreatedAt.ToUniversalTime() + TimeSpan.FromMinutes(5);

        // Even a host clock skewed far ahead of the store cannot bypass the store-clock cache window.
        var storeNow = await writer.Store.GetUtcNowAsync(AbortToken);
        writer.Clock.AdjustTime(storeNow + TimeSpan.FromHours(24));

        var retireTooEarly = () => writer.Manager.RetireAsync(scope, DataKeyKind.Lookup, 1, AbortToken);
        var refused = (await retireTooEarly.Should().ThrowAsync<LookupKeyRetirementTooEarlyException>()).Which;
        refused.Scope.Should().Be(scope);
        refused.Version.Should().Be(1);
        refused.EarliestRetryAt.Should().Be(expectedDeadline);
        (await reader.BlindIndexer.ComputeForVersionAsync(context, _NationalId, 1, AbortToken)).Should().Be(first);

        // Once the superseding key has aged past KeyCacheDuration on the store's clock, retirement succeeds even when
        // the retiring host's own clock is skewed far behind.
        storeNow = await writer.Store.GetUtcNowAsync(AbortToken);
        await Fixture.BackdateKeyCreatedAtAsync(
            _SharedTable,
            superseding.KeyId,
            storeNow - TimeSpan.FromMinutes(6),
            AbortToken
        );
        await using var slowHost = await Fixture.CreateHostAsync(
            _SharedTable,
            cancellationToken: AbortToken,
            initialUtcNow: DateTimeOffset.Parse("2000-01-01T00:00:00Z", CultureInfo.InvariantCulture)
        );

        (await slowHost.Manager.RetireAsync(scope, DataKeyKind.Lookup, 1, AbortToken)).Should().BeTrue();
        (await reader.BlindIndexer.ComputeForVersionAsync(context, _NationalId, 1, AbortToken)).Should().BeNull();
        var remaining = await reader.BlindIndexer.ComputeCandidatesAsync(context, _NationalId, AbortToken);

        remaining.Should().ContainSingle().Which.Hash.Should().Equal(second.Hash);
    }

    [Fact]
    public virtual async Task should_keep_scopes_that_differ_only_by_case_apart()
    {
        await using var host = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        var lower = _Scope("case");
        var upper = lower.ToUpperInvariant();

        await host.Manager.EnsureAsync(lower, AbortToken);
        await host.Manager.EnsureAsync(upper, AbortToken);
        (await host.Manager.ShredAsync(upper, AbortToken)).Should().Be(2);

        (await host.Store.ListScopeAsync(lower, AbortToken)).Should().HaveCount(2);
    }

    [Fact]
    public virtual async Task should_page_every_key_in_id_order()
    {
        var table = EncryptionFixtureExtensions.UniqueTable();
        await using var host = await Fixture.CreateHostAsync(table, cancellationToken: AbortToken);

        for (var i = 0; i < 4; i++)
        {
            await host.Manager.EnsureAsync(_Scope("page"), AbortToken);
        }

        var all = new List<StoredDataKey>();
        Guid? after = null;

        while (true)
        {
            var page = await host.Store.ListAsync(after, 3, AbortToken);
            all.AddRange(page);

            if (page.Count < 3)
            {
                break;
            }

            after = page[^1].KeyId;
        }

        // Two host keys and two keys for each of four tenants, each read once.
        all.Should().HaveCount(10);
        all.Should().OnlyHaveUniqueItems(k => k.KeyId);
    }

    [Fact]
    public virtual async Task should_replace_the_wrapped_form_of_one_key()
    {
        await using var host = await Fixture.CreateHostAsync(_SharedTable, cancellationToken: AbortToken);
        var key = _Key(_Scope("replace"), version: 1);
        await host.Store.TryInsertAsync(key, false, AbortToken);

        var replaced = await host.Store.ReplaceWrappedKeyAsync(
            key.KeyId,
            "Other",
            new WrappedDataKey { KekId = "kek-9", Ciphertext = [0xF0, 0xF1] },
            AbortToken
        );

        replaced.Should().BeTrue();
        var stored = await host.Store.GetAsync(key.KeyId, AbortToken);
        stored!.KekProvider.Should().Be("Other");
        stored.WrappedKey.KekId.Should().Be("kek-9");
        stored.WrappedKey.Ciphertext.Should().Equal([0xF0, 0xF1]);
        (await host.Store.ReplaceWrappedKeyAsync(Guid.CreateVersion7(), "Other", stored.WrappedKey, AbortToken))
            .Should()
            .BeFalse();
    }

    [Fact]
    public virtual async Task should_fail_the_start_naming_the_deploy_step_when_the_key_table_is_missing()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddHeadlessEncryption(setup =>
        {
            Fixture.ConfigureKeyStore(setup, EncryptionFixtureExtensions.UniqueTable());
            setup.UseLocalKey(EncryptionFixtureExtensions.UseKeyOne);
        });
        using var host = builder.Build();

        await FluentActions
            .Awaiting(() => host.StartAsync(AbortToken))
            .Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage("*resources provision*");
    }

    [Fact]
    public virtual async Task should_report_an_unreachable_database_from_the_store()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessEncryption(setup =>
        {
            Fixture.ConfigureUnreachableKeyStore(setup);
            setup.UseLocalKey(EncryptionFixtureExtensions.UseKeyOne);
        });
        await using var provider = services.BuildServiceProvider();
        var encryptor = provider.GetRequiredService<IFieldEncryptor>();

        var act = () => encryptor.EncryptAsync(_NationalId, FieldContext.Host(_Purpose), AbortToken).AsTask();

        await act.Should().ThrowAsync<Exception>();
    }

    private async Task _ShouldBeMissingAsync(EncryptionHost host, EncryptedValue value, FieldContext context)
    {
        var act = () => host.Encryptor.DecryptAsync(value, context, AbortToken).AsTask();

        (await act.Should().ThrowAsync<FieldDecryptionException>())
            .Which.Failure.Should()
            .Be(FieldDecryptionFailure.KeyNotFound);
    }

    private static string _Scope(string name) => $"{name}-{Guid.NewGuid():N}"[..Math.Min(40, name.Length + 33)];

    private static StoredDataKey _Key(string scope, int version, DataKeyKind kind = DataKeyKind.Data) =>
        new()
        {
            KeyId = Guid.CreateVersion7(),
            Scope = scope,
            Kind = kind,
            Version = version,
            KekProvider = "Local",
            WrappedKey = new WrappedDataKey { KekId = "kek-1", Ciphertext = [1, 2, 3] },
        };
}
