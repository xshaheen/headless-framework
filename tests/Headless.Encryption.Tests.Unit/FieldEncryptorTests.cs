// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text;
using Headless.Encryption;
using Headless.MultiTenancy;
using Headless.Testing.Tests;

namespace Tests;

public sealed class FieldEncryptorTests : TestBase
{
    private const string _Purpose = "Beneficiary.NationalId";
    private const string _NationalId = "29001011234567";

    private readonly InMemoryDataKeyStore _store = new();

    [Fact]
    public async Task should_round_trip_a_value_for_the_current_tenant()
    {
        using var host = new EncryptionTestHost(_store);
        using var _ = host.CurrentTenant.Change("charity-a");

        var encrypted = await host.Encryptor.EncryptAsync(_NationalId, new FieldContext(_Purpose), AbortToken);
        var decrypted = await host.Encryptor.DecryptAsync(encrypted, new FieldContext(_Purpose), AbortToken);

        decrypted.GetString().Should().Be(_NationalId);
        decrypted.KeyIsCurrent.Should().BeTrue();
        encrypted.Length.Should().Be(Encoding.UTF8.GetByteCount(_NationalId) + EncryptedValue.Overhead);
    }

    [Fact]
    public async Task should_refuse_an_older_data_key_renumbered_to_become_the_active_one()
    {
        // given: the scope rotated, so its first data key is no longer the one new values use
        using (var writer = new EncryptionTestHost(_store))
        {
            await writer.Encryptor.EncryptAsync(_NationalId, FieldContext.Host(_Purpose), AbortToken);
            await writer.Manager.RotateAsync(FieldContext.HostScope, DataKeyKind.Data, AbortToken);
        }

        var retired = _store.Snapshot().Single(k => k.Kind == DataKeyKind.Data && k.Version == 1);

        // when: someone with write access to the key table makes the retired key the newest version again
        _store.RenumberVersion(retired.KeyId, 3);
        using var host = new EncryptionTestHost(_store);
        var act = () => host.Encryptor.EncryptAsync(_NationalId, FieldContext.Host(_Purpose), AbortToken).AsTask();

        // then: the host refuses the key instead of encrypting new values with it
        await act.Should().ThrowAsync<CryptographicException>();
    }

    [Fact]
    public async Task should_write_the_frame_header_with_the_active_data_key_id()
    {
        using var host = new EncryptionTestHost(_store);

        var encrypted = await host.Encryptor.EncryptAsync(_NationalId, FieldContext.Host(_Purpose), AbortToken);

        var dataKey = _store.Snapshot().Single(k => k.Kind == DataKeyKind.Data);
        encrypted.Frame.Span[0].Should().Be(EncryptedValue.FormatVersion);
        encrypted.Algorithm.Should().Be(0x01);
        encrypted.KeyId.Should().Be(dataKey.KeyId);
        dataKey.Scope.Should().Be(FieldContext.HostScope);
        dataKey.Version.Should().Be(1);
    }

    [Fact]
    public async Task should_produce_different_frames_for_the_same_plaintext()
    {
        using var host = new EncryptionTestHost(_store);
        var context = FieldContext.Host(_Purpose);

        var first = await host.Encryptor.EncryptAsync(_NationalId, context, AbortToken);
        var second = await host.Encryptor.EncryptAsync(_NationalId, context, AbortToken);

        first.Should().NotBe(second);
    }

    [Fact]
    public async Task should_round_trip_a_value_through_its_base64url_text()
    {
        using var host = new EncryptionTestHost(_store);
        var context = FieldContext.Host(_Purpose);

        var text = await host.Encryptor.EncryptToTextAsync(_NationalId, context, AbortToken);

        EncryptedValue.Parse(text).ToBase64Url().Should().Be(text);
        (await host.Encryptor.DecryptTextAsync(text, context, AbortToken)).Should().Be(_NationalId);
    }

    [Fact]
    public async Task should_refuse_text_that_is_not_an_encrypted_value()
    {
        using var host = new EncryptionTestHost(_store);

        var act = async () =>
            await host.Encryptor.DecryptTextAsync("not-a-frame", FieldContext.Host(_Purpose), AbortToken);

        await act.Should().ThrowAsync<FormatException>();
    }

    [Fact]
    public async Task should_refuse_a_value_copied_to_another_tenant()
    {
        using var host = new EncryptionTestHost(_store);
        var encrypted = await host.Encryptor.EncryptAsync(
            _NationalId,
            new FieldContext(_Purpose) { Scope = "charity-a" },
            AbortToken
        );
        await host.Manager.EnsureAsync("charity-b", AbortToken);

        var act = () =>
            host
                .Encryptor.DecryptAsync(encrypted, new FieldContext(_Purpose) { Scope = "charity-b" }, AbortToken)
                .AsTask();

        (await act.Should().ThrowAsync<FieldDecryptionException>())
            .Which.Failure.Should()
            .Be(FieldDecryptionFailure.AuthenticationFailed);
    }

    [Fact]
    public async Task should_refuse_a_value_copied_to_another_purpose()
    {
        using var host = new EncryptionTestHost(_store);
        var encrypted = await host.Encryptor.EncryptAsync(_NationalId, FieldContext.Host(_Purpose), AbortToken);

        var act = () =>
            host.Encryptor.DecryptAsync(encrypted, FieldContext.Host("Beneficiary.Phone"), AbortToken).AsTask();

        (await act.Should().ThrowAsync<FieldDecryptionException>())
            .Which.Failure.Should()
            .Be(FieldDecryptionFailure.AuthenticationFailed);
    }

    [Fact]
    public async Task should_require_the_same_binding_to_decrypt()
    {
        using var host = new EncryptionTestHost(_store);
        var rowA = new FieldContext(_Purpose) { Scope = FieldContext.HostScope, Binding = "row-a"u8.ToArray() };
        var rowB = new FieldContext(_Purpose) { Scope = FieldContext.HostScope, Binding = "row-b"u8.ToArray() };
        var encrypted = await host.Encryptor.EncryptAsync(_NationalId, rowA, AbortToken);

        (await host.Encryptor.DecryptStringAsync(encrypted, rowA, AbortToken)).Should().Be(_NationalId);

        var swapped = () => host.Encryptor.DecryptAsync(encrypted, rowB, AbortToken).AsTask();
        var unbound = () => host.Encryptor.DecryptAsync(encrypted, FieldContext.Host(_Purpose), AbortToken).AsTask();

        await swapped.Should().ThrowAsync<FieldDecryptionException>();
        await unbound.Should().ThrowAsync<FieldDecryptionException>();
    }

    [Fact]
    public async Task should_round_trip_and_bind_when_purpose_and_binding_are_longer_than_the_stack_buffer()
    {
        using var host = new EncryptionTestHost(_store);
        var purpose = new string('p', 300);
        var binding = Enumerable.Range(0, 400).Select(static i => (byte)i).ToArray();
        var otherBinding = (byte[])binding.Clone();
        otherBinding[^1] ^= 1;
        var context = new FieldContext(purpose) { Scope = FieldContext.HostScope, Binding = binding };
        var otherContext = new FieldContext(purpose) { Scope = FieldContext.HostScope, Binding = otherBinding };

        var encrypted = await host.Encryptor.EncryptAsync(_NationalId, context, AbortToken);

        (await host.Encryptor.DecryptStringAsync(encrypted, context, AbortToken)).Should().Be(_NationalId);

        var swapped = () => host.Encryptor.DecryptAsync(encrypted, otherContext, AbortToken).AsTask();

        await swapped.Should().ThrowAsync<FieldDecryptionException>();
    }

    [Fact]
    public async Task should_refuse_a_frame_with_any_flipped_bit()
    {
        using var host = new EncryptionTestHost(_store);
        var context = FieldContext.Host(_Purpose);
        var frame = (await host.Encryptor.EncryptAsync(_NationalId, context, AbortToken)).ToArray();

        for (var i = 0; i < frame.Length; i++)
        {
            var tampered = (byte[])frame.Clone();
            tampered[i] ^= 0x01;

            // The version byte makes the bytes no frame at all; any other byte fails as a decryption.
            if (!EncryptedValue.TryFromBytes(tampered, out var value))
            {
                i.Should().Be(0);

                continue;
            }

            var act = () => host.Encryptor.DecryptAsync(value, context, AbortToken).AsTask();

            await act.Should().ThrowAsync<FieldDecryptionException>($"byte {i} was flipped");
        }
    }

    [Fact]
    public async Task should_report_an_unknown_algorithm()
    {
        using var host = new EncryptionTestHost(_store);
        var context = FieldContext.Host(_Purpose);
        var frame = (await host.Encryptor.EncryptAsync(_NationalId, context, AbortToken)).ToArray();
        frame[1] = 0x7F;

        var act = () => host.Encryptor.DecryptAsync(EncryptedValue.FromBytes(frame), context, AbortToken).AsTask();

        (await act.Should().ThrowAsync<FieldDecryptionException>())
            .Which.Failure.Should()
            .Be(FieldDecryptionFailure.UnsupportedAlgorithm);
    }

    [Fact]
    public async Task should_throw_when_no_scope_and_no_current_tenant()
    {
        using var host = new EncryptionTestHost(_store);

        var act = () => host.Encryptor.EncryptAsync(_NationalId, new FieldContext(_Purpose), AbortToken).AsTask();

        await act.Should()
            .ThrowAsync<MissingTenantContextException>()
            .WithMessage($"Encrypting or decrypting '{_Purpose}' needs a tenant*");
        _store.Snapshot().Should().BeEmpty();
    }

    [Theory]
    [InlineData(" padded")]
    [InlineData("nul\0char")]
    public async Task should_refuse_a_scope_that_is_not_portable_key_text(string scope)
    {
        using var host = new EncryptionTestHost(_store);

        var act = () =>
            host.Encryptor.EncryptAsync(_NationalId, new FieldContext(_Purpose) { Scope = scope }, AbortToken).AsTask();

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_refuse_a_scope_longer_than_the_column()
    {
        using var host = new EncryptionTestHost(_store);
        var scope = new string('t', DataKeyFieldLimits.ScopeMaxLength + 1);

        var act = () =>
            host.Encryptor.EncryptAsync(_NationalId, new FieldContext(_Purpose) { Scope = scope }, AbortToken).AsTask();

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_create_one_data_key_when_first_encryptions_race()
    {
        using var hostA = new EncryptionTestHost(_store);
        using var hostB = new EncryptionTestHost(_store);
        var context = new FieldContext(_Purpose) { Scope = "charity-race" };

        var frames = await Task.WhenAll(
            Enumerable
                .Range(0, 40)
                .Select(i =>
                    Task.Run(
                        async () =>
                            await (i % 2 == 0 ? hostA : hostB).Encryptor.EncryptAsync(_NationalId, context, AbortToken),
                        AbortToken
                    )
                )
        );

        var keys = _store
            .Snapshot()
            .Where(k => string.Equals(k.Scope, "charity-race", StringComparison.Ordinal))
            .ToList();
        keys.Should().ContainSingle();
        frames.Select(f => f.KeyId).Distinct().Should().ContainSingle().Which.Should().Be(keys[0].KeyId);

        foreach (var frame in frames)
        {
            (await hostB.Encryptor.DecryptStringAsync(frame, context, AbortToken)).Should().Be(_NationalId);
        }
    }

    [Fact]
    public async Task should_report_a_missing_key_after_its_scope_is_shredded()
    {
        using var host = new EncryptionTestHost(_store);
        var shredded = new FieldContext(_Purpose) { Scope = "charity-gone" };
        var kept = new FieldContext(_Purpose) { Scope = "charity-kept" };
        var gone = await host.Encryptor.EncryptAsync(_NationalId, shredded, AbortToken);
        var stays = await host.Encryptor.EncryptAsync(_NationalId, kept, AbortToken);

        (await host.Manager.ShredAsync("charity-gone", AbortToken)).Should().Be(1);

        var act = () => host.Encryptor.DecryptAsync(gone, shredded, AbortToken).AsTask();
        (await act.Should().ThrowAsync<FieldDecryptionException>())
            .Which.Failure.Should()
            .Be(FieldDecryptionFailure.KeyNotFound);
        (await host.Encryptor.DecryptStringAsync(stays, kept, AbortToken)).Should().Be(_NationalId);
    }

    [Fact]
    public async Task should_refuse_new_keys_for_a_shredded_scope_until_it_is_reopened()
    {
        using var host = new EncryptionTestHost(_store);
        var context = new FieldContext(_Purpose) { Scope = "charity-closed" };
        var before = await host.Encryptor.EncryptAsync(_NationalId, context, AbortToken);
        await host.Manager.ShredAsync("charity-closed", AbortToken);

        var encrypt = () => host.Encryptor.EncryptAsync(_NationalId, context, AbortToken).AsTask();
        var rotate = () => host.Manager.RotateAsync("charity-closed", DataKeyKind.Data, AbortToken);

        (await encrypt.Should().ThrowAsync<DataKeyScopeShreddedException>()).Which.Scope.Should().Be("charity-closed");
        await rotate.Should().ThrowAsync<DataKeyScopeShreddedException>();
        _store.Snapshot().Should().NotContain(k => k.Scope == "charity-closed");

        await host.Manager.EnsureAsync("charity-closed", AbortToken);
        var after = await host.Encryptor.EncryptAsync(_NationalId, context, AbortToken);

        after.KeyId.Should().NotBe(before.KeyId);
        (await host.Encryptor.DecryptStringAsync(after, context, AbortToken)).Should().Be(_NationalId);
        var old = () => host.Encryptor.DecryptAsync(before, context, AbortToken).AsTask();
        (await old.Should().ThrowAsync<FieldDecryptionException>())
            .Which.Failure.Should()
            .Be(FieldDecryptionFailure.KeyNotFound);
    }

    [Fact]
    public async Task should_report_shredded_scope_state_across_hosts_and_clear_it_when_reopened()
    {
        using var hostA = new EncryptionTestHost(_store, options: o => o.KeyCacheDuration = TimeSpan.FromMinutes(5));
        using var hostB = new EncryptionTestHost(_store, options: o => o.KeyCacheDuration = TimeSpan.FromMinutes(5));

        (await hostA.Manager.IsScopeShreddedAsync("charity-unknown", AbortToken)).Should().BeFalse();
        (await hostA.Manager.IsScopeShreddedAsync(FieldContext.HostScope, AbortToken)).Should().BeFalse();

        await hostA.Manager.EnsureAsync("charity-a", AbortToken);
        await hostA.Manager.EnsureAsync("CHARITY-A", AbortToken);
        (await hostA.Manager.IsScopeShreddedAsync("charity-a", AbortToken)).Should().BeFalse();

        // Shredding is visible immediately on another host without advancing the clock.
        await hostA.Manager.ShredAsync("charity-a", AbortToken);
        await hostA.Manager.ShredAsync("charity-never-created", AbortToken);
        await hostA.Manager.ShredAsync(FieldContext.HostScope, AbortToken);

        (await hostB.Manager.IsScopeShreddedAsync("charity-a", AbortToken)).Should().BeTrue();
        (await hostB.Manager.IsScopeShreddedAsync("CHARITY-A", AbortToken)).Should().BeFalse();
        (await hostB.Manager.IsScopeShreddedAsync("charity-never-created", AbortToken)).Should().BeTrue();
        (await hostB.Manager.IsScopeShreddedAsync(FieldContext.HostScope, AbortToken)).Should().BeTrue();
        (await hostB.Manager.ListShreddedScopesAsync(AbortToken))
            .Should()
            .BeEquivalentTo([FieldContext.HostScope, "charity-a", "charity-never-created"]);

        // Reopening clears the shredded marker in both queries.
        await hostA.Manager.EnsureAsync("charity-a", AbortToken);
        (await hostB.Manager.IsScopeShreddedAsync("charity-a", AbortToken)).Should().BeFalse();
        (await hostB.Manager.ListShreddedScopesAsync(AbortToken))
            .Should()
            .BeEquivalentTo([FieldContext.HostScope, "charity-never-created"]);
    }

    [Theory]
    [InlineData(" padded")]
    [InlineData("padded ")]
    [InlineData("nul\0char")]
    public async Task should_refuse_invalid_scope_when_checking_shredded_state(string scope)
    {
        using var host = new EncryptionTestHost(_store);

        var act = () => host.Manager.IsScopeShreddedAsync(scope, AbortToken);

        await act.Should().ThrowAsync<ArgumentException>().WithParameterName(nameof(scope));
    }

    [Fact]
    public async Task should_refuse_null_lone_surrogate_or_overlong_scope_when_checking_shredded_state()
    {
        using var host = new EncryptionTestHost(_store);
        var tooLong = new string('t', DataKeyFieldLimits.ScopeMaxLength + 1);

        var nullAct = () => host.Manager.IsScopeShreddedAsync(null!, AbortToken);
        var surrogateAct = () => host.Manager.IsScopeShreddedAsync("a\uD800", AbortToken);
        var longAct = () => host.Manager.IsScopeShreddedAsync(tooLong, AbortToken);

        await nullAct.Should().ThrowAsync<ArgumentNullException>().WithParameterName("scope");
        await surrogateAct.Should().ThrowAsync<ArgumentException>().WithParameterName("scope");
        await longAct.Should().ThrowAsync<ArgumentException>().WithParameterName("scope");
    }

    [Fact]
    public async Task should_refuse_invalid_scope_on_store_is_scope_shredded_query()
    {
        var tooLong = new string('t', DataKeyFieldLimits.ScopeMaxLength + 1);

        await FluentActions
            .Awaiting(() => _store.IsScopeShreddedAsync(null!, AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>()
            .WithParameterName("scope");
        await FluentActions
            .Awaiting(() => _store.IsScopeShreddedAsync("tenant ", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("scope");
        await FluentActions
            .Awaiting(() => _store.IsScopeShreddedAsync("nul\0char", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("scope");
        await FluentActions
            .Awaiting(() => _store.IsScopeShreddedAsync("a\uD800", AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("scope");
        await FluentActions
            .Awaiting(() => _store.IsScopeShreddedAsync(tooLong, AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithParameterName("scope");
    }

    [Fact]
    public async Task should_stop_decrypting_on_another_host_once_its_cached_key_expires_after_a_shred()
    {
        using var hostA = new EncryptionTestHost(_store, options: o => o.KeyCacheDuration = TimeSpan.FromMinutes(5));
        using var hostB = new EncryptionTestHost(_store, options: o => o.KeyCacheDuration = TimeSpan.FromMinutes(5));
        var context = new FieldContext(_Purpose) { Scope = "charity-ttl" };
        var encrypted = await hostA.Encryptor.EncryptAsync(_NationalId, context, AbortToken);
        (await hostB.Encryptor.DecryptStringAsync(encrypted, context, AbortToken)).Should().Be(_NationalId);

        await hostA.Manager.ShredAsync("charity-ttl", AbortToken);

        // Host B still holds the unwrapped key until its cache entry expires.
        (await hostB.Encryptor.DecryptStringAsync(encrypted, context, AbortToken)).Should().Be(_NationalId);

        hostB.Clock.Advance(TimeSpan.FromMinutes(5));

        var act = () => hostB.Encryptor.DecryptAsync(encrypted, context, AbortToken).AsTask();
        (await act.Should().ThrowAsync<FieldDecryptionException>())
            .Which.Failure.Should()
            .Be(FieldDecryptionFailure.KeyNotFound);
    }

    [Fact]
    public async Task should_encrypt_with_the_new_key_and_flag_old_values_after_rotation()
    {
        using var host = new EncryptionTestHost(_store);
        var context = new FieldContext(_Purpose) { Scope = "charity-rotate" };
        var old = await host.Encryptor.EncryptAsync(_NationalId, context, AbortToken);

        var newKeyId = await host.Manager.RotateAsync("charity-rotate", DataKeyKind.Data, AbortToken);
        var fresh = await host.Encryptor.EncryptAsync(_NationalId, context, AbortToken);

        newKeyId.Should().NotBe(old.KeyId);
        fresh.KeyId.Should().Be(newKeyId);

        var oldDecryption = await host.Encryptor.DecryptAsync(old, context, AbortToken);
        oldDecryption.GetString().Should().Be(_NationalId);
        oldDecryption.KeyIsCurrent.Should().BeFalse();
        (await host.Encryptor.DecryptAsync(fresh, context, AbortToken)).KeyIsCurrent.Should().BeTrue();
        _store
            .Snapshot()
            .Where(k =>
                string.Equals(k.Scope, "charity-rotate", StringComparison.Ordinal) && k.Kind == DataKeyKind.Data
            )
            .Select(k => k.Version)
            .Should()
            .BeEquivalentTo([1, 2]);
    }

    [Fact]
    public async Task should_keep_old_values_readable_after_the_key_encryption_key_is_rotated_and_rewrapped()
    {
        var context = new FieldContext(_Purpose) { Scope = "charity-rewrap" };
        EncryptedValue encrypted;

        using (var before = new EncryptionTestHost(_store))
        {
            encrypted = await before.Encryptor.EncryptAsync(_NationalId, context, AbortToken);
            await before.Manager.EnsureAsync("charity-other", AbortToken);
        }

        using (var rotating = new EncryptionTestHost(_store, keys: _BothKeysActive(EncryptionTestHost.KeyTwo)))
        {
            (await rotating.Manager.RewrapAsync(AbortToken)).Should().Be(_store.Snapshot().Count);
            (await rotating.Manager.RewrapAsync(AbortToken)).Should().Be(0);
        }

        _store.Snapshot().Should().OnlyContain(k => k.WrappedKey.KekId == EncryptionTestHost.KeyTwo);

        using var after = new EncryptionTestHost(_store, keys: o =>
        {
            o.Keys[EncryptionTestHost.KeyTwo] = EncryptionTestHost.KeyTwoValue;
            o.ActiveKeyId = EncryptionTestHost.KeyTwo;
        });
        (await after.Encryptor.DecryptStringAsync(encrypted, context, AbortToken)).Should().Be(_NationalId);
    }

    [Fact]
    public async Task should_create_a_data_and_a_lookup_key_once_when_ensured_twice()
    {
        using var host = new EncryptionTestHost(_store);

        await host.Manager.EnsureAsync("charity-onboard", AbortToken);
        await host.Manager.EnsureAsync("charity-onboard", AbortToken);

        _store
            .Snapshot()
            .Where(k => string.Equals(k.Scope, "charity-onboard", StringComparison.Ordinal))
            .Select(k => (k.Kind, k.Version))
            .Should()
            .BeEquivalentTo([(DataKeyKind.Data, 1), (DataKeyKind.Lookup, 1)]);
    }

    [Fact]
    public async Task should_refuse_the_default_encrypted_value()
    {
        using var host = new EncryptionTestHost(_store);

        var act = () => host.Encryptor.DecryptAsync(default, FieldContext.Host(_Purpose), AbortToken).AsTask();

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_rewrap_keys_across_several_pages()
    {
        using (var before = new EncryptionTestHost(_store))
        {
            for (var i = 0; i < 60; i++)
            {
                await before.Manager.EnsureAsync($"charity-{i:D3}", AbortToken);
            }
        }

        using var rotating = new EncryptionTestHost(_store, keys: _BothKeysActive(EncryptionTestHost.KeyTwo));

        (await rotating.Manager.RewrapAsync(AbortToken)).Should().Be(120);
        _store.Snapshot().Should().OnlyContain(k => k.WrappedKey.KekId == EncryptionTestHost.KeyTwo);
    }

    [Fact]
    public async Task should_refuse_to_rotate_an_undefined_key_kind()
    {
        using var host = new EncryptionTestHost(_store);

        var act = () => host.Manager.RotateAsync("charity-a", (DataKeyKind)9, AbortToken);

        await act.Should().ThrowAsync<ArgumentException>();
        _store.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task should_start_a_rotation_at_version_one_for_a_scope_without_keys()
    {
        using var host = new EncryptionTestHost(_store);

        var keyId = await host.Manager.RotateAsync("charity-new", DataKeyKind.Lookup, AbortToken);

        _store
            .Snapshot()
            .Should()
            .ContainSingle(k => k.KeyId == keyId && k.Version == 1 && k.Kind == DataKeyKind.Lookup);
    }

    [Fact]
    public async Task should_refuse_a_key_wrapped_by_another_provider()
    {
        using var host = new EncryptionTestHost(_store);
        var encrypted = await host.Encryptor.EncryptAsync(_NationalId, FieldContext.Host(_Purpose), AbortToken);
        var stored = _store.Snapshot().Single();
        await _store.ReplaceWrappedKeyAsync(stored.KeyId, "AzureKeyVault", stored.WrappedKey, AbortToken);
        using var fresh = new EncryptionTestHost(_store);

        var act = () => fresh.Encryptor.DecryptAsync(encrypted, FieldContext.Host(_Purpose), AbortToken).AsTask();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*AzureKeyVault*Local*");
    }

    private static Action<LocalKeyEncryptionKeyOptions> _BothKeysActive(string active) =>
        o =>
        {
            o.Keys[EncryptionTestHost.KeyOne] = EncryptionTestHost.KeyOneValue;
            o.Keys[EncryptionTestHost.KeyTwo] = EncryptionTestHost.KeyTwoValue;
            o.ActiveKeyId = active;
        };

    [Fact]
    public async Task should_refuse_plaintext_with_lone_surrogate_instead_of_changing_it()
    {
        // given - the lenient UTF-8 encoder rewrote a lone surrogate to U+FFFD, so decryption returned other text
        using var host = new EncryptionTestHost(_store);

        // when
        var act = async () => await host.Encryptor.EncryptAsync("a\uD800", new FieldContext(_Purpose), AbortToken);

        // then
        await act.Should().ThrowExactlyAsync<ArgumentException>().WithParameterName("plaintext");
    }
}
