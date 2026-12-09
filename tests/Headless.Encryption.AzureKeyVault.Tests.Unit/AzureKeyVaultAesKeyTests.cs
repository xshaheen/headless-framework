// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Azure;
using Headless.Encryption;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class AzureKeyVaultAesKeyTests : TestBase
{
    private const string _KeyName = "pii-aes";
    private const string _RsaKeyName = "pii-rsa";
    private const string _Purpose = "Beneficiary.NationalId";
    private const string _NationalId = "29001011234567";

    private readonly FakeKeyVault _vault = new();

    protected override async ValueTask DisposeAsyncCore()
    {
        _vault.Dispose();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_unwrap_what_it_wrapped_and_name_the_exact_key_version()
    {
        var version = _vault.AddAesKey(_KeyName);
        var provider = _Provider();
        var context = _Context("charity-a");
        var dataKey = RandomNumberGenerator.GetBytes(32);

        var wrapped = await provider.WrapAsync(dataKey, context, AbortToken);
        var unwrapped = await provider.UnwrapAsync(wrapped, context, AbortToken);

        unwrapped.Should().Equal(dataKey);
        provider.Name.Should().Be("AzureKeyVaultAes");
        wrapped.KekId.Should().Be(_vault.KeyId(_KeyName, version));
    }

    [Theory]
    [InlineData("charity-b", DataKeyKind.Data, 1)]
    [InlineData("charity-a", DataKeyKind.Lookup, 1)]
    [InlineData("charity-a", DataKeyKind.Data, 2)]
    public async Task should_refuse_a_wrapped_key_moved_to_another_context(string scope, DataKeyKind kind, int version)
    {
        _vault.AddAesKey(_KeyName);
        var provider = _Provider();
        var original = _Context("charity-a");
        var wrapped = await provider.WrapAsync(RandomNumberGenerator.GetBytes(32), original, AbortToken);
        var moved = new KeyWrapContext
        {
            Scope = scope,
            KeyId = original.KeyId,
            Kind = kind,
            Version = version,
        };

        var act = () => provider.UnwrapAsync(wrapped, moved, AbortToken).AsTask();

        await act.Should().ThrowAsync<CryptographicException>().WithMessage("*moved or changed*");
    }

    [Fact]
    public async Task should_wrap_with_the_new_version_after_rotation_and_still_unwrap_with_the_old_one()
    {
        var first = _vault.AddAesKey(_KeyName);
        var provider = _Provider();
        var context = _Context("charity-a");
        var dataKey = RandomNumberGenerator.GetBytes(32);
        var before = await provider.WrapAsync(dataKey, context, AbortToken);

        var second = _vault.AddAesKey(_KeyName);
        var after = await provider.WrapAsync(dataKey, context, AbortToken);

        before.KekId.Should().EndWith(first);
        after.KekId.Should().EndWith(second);
        (await provider.UnwrapAsync(before, context, AbortToken)).Should().Equal(dataKey);
        (await provider.UnwrapAsync(after, context, AbortToken)).Should().Equal(dataKey);
    }

    [Fact]
    public async Task should_refuse_a_key_wrapped_with_an_rsa_public_key_in_the_same_vault()
    {
        _vault.AddAesKey(_KeyName);
        var rsaVersion = _vault.AddRsaKey(_RsaKeyName);
        var provider = _Provider();
        var context = _Context("charity-a");
        // Anyone who can read the RSA key can produce this, whatever payload they choose.
        var forged = new WrappedDataKey
        {
            KekId = _vault.KeyId(_RsaKeyName, rsaVersion),
            Ciphertext = _vault.EncryptWithPublicKey(_RsaKeyName, rsaVersion, RandomNumberGenerator.GetBytes(64)),
        };

        var act = () => provider.UnwrapAsync(forged, context, AbortToken).AsTask();

        await act.Should().ThrowAsync<CryptographicException>().WithMessage($"*'{_RsaKeyName}'*'{_KeyName}'*");
    }

    [Fact]
    public async Task should_refuse_a_key_wrapped_under_another_aes_key_in_the_same_vault()
    {
        const string otherKeyName = "other-app-aes";
        _vault.AddAesKey(_KeyName);
        _vault.AddAesKey(otherKeyName);
        var context = _Context("charity-a");
        // Someone with wrapKey on another key the host identity can also unwrap with produces a correctly bound payload.
        var planted = await _Provider(otherKeyName).WrapAsync(RandomNumberGenerator.GetBytes(32), context, AbortToken);

        var act = () => _Provider().UnwrapAsync(planted, context, AbortToken).AsTask();

        await act.Should().ThrowAsync<CryptographicException>().WithMessage($"*'{otherKeyName}'*");
    }

    [Fact]
    public async Task should_unwrap_a_key_whose_identifier_names_the_key_in_another_case()
    {
        _vault.AddAesKey(_KeyName);
        var context = _Context("charity-a");
        var dataKey = RandomNumberGenerator.GetBytes(32);
        var wrapped = await _Provider().WrapAsync(dataKey, context, AbortToken);

        // Key Vault treats object names case-insensitively, so the configured name may differ in case from the stored id.
        var unwrapped = await _Provider(_KeyName.ToUpperInvariant()).UnwrapAsync(wrapped, context, AbortToken);

        unwrapped.Should().Equal(dataKey);
    }

    [Fact]
    public async Task should_refuse_a_key_wrapped_under_an_aes_key_the_vault_does_not_hold()
    {
        var version = _vault.AddAesKey(_KeyName);
        var provider = _Provider();
        using var foreign = Aes.Create();
        foreign.Key = RandomNumberGenerator.GetBytes(32);
        var forged = new WrappedDataKey
        {
            KekId = _vault.KeyId(_KeyName, version),
            Ciphertext = foreign.EncryptKeyWrapPadded(RandomNumberGenerator.GetBytes(64)),
        };

        var act = () => provider.UnwrapAsync(forged, _Context("charity-a"), AbortToken).AsTask();

        (await act.Should().ThrowAsync<CryptographicException>())
            .WithInnerException<RequestFailedException>()
            .Which.Status.Should()
            .Be(400);
    }

    [Fact]
    public async Task should_refuse_a_key_whose_version_is_gone()
    {
        _vault.AddAesKey(_KeyName);
        var provider = _Provider();
        var wrapped = await provider.WrapAsync(RandomNumberGenerator.GetBytes(32), _Context("charity-a"), AbortToken);
        var unknown = new WrappedDataKey
        {
            KekId = _vault.KeyId(_KeyName, Guid.NewGuid().ToString("N")),
            Ciphertext = wrapped.Ciphertext,
        };

        var act = () => provider.UnwrapAsync(unknown, _Context("charity-a"), AbortToken).AsTask();

        (await act.Should().ThrowAsync<CryptographicException>())
            .WithInnerException<RequestFailedException>()
            .Which.Status.Should()
            .Be(404);
    }

    [Fact]
    public async Task should_refuse_a_key_wrapped_in_another_vault_or_without_a_version()
    {
        var version = _vault.AddAesKey(_KeyName);
        var provider = _Provider();
        var context = _Context("charity-a");
        var wrapped = await provider.WrapAsync(RandomNumberGenerator.GetBytes(32), context, AbortToken);
        var otherVault = new WrappedDataKey
        {
            KekId = $"https://other-vault.managedhsm.azure.net/keys/{_KeyName}/{version}",
            Ciphertext = wrapped.Ciphertext,
        };
        var versionless = new WrappedDataKey
        {
            KekId = new Uri(_vault.VaultUri, $"keys/{_KeyName}").ToString(),
            Ciphertext = wrapped.Ciphertext,
        };

        await FluentActions
            .Awaiting(() => provider.UnwrapAsync(otherVault, context, AbortToken).AsTask())
            .Should()
            .ThrowAsync<CryptographicException>()
            .WithMessage("*other-vault*");
        await FluentActions
            .Awaiting(() => provider.UnwrapAsync(versionless, context, AbortToken).AsTask())
            .Should()
            .ThrowAsync<CryptographicException>()
            .WithMessage("*not a versioned*");
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task should_leave_access_throttling_and_outage_failures_as_service_errors(int status)
    {
        _vault.AddAesKey(_KeyName);
        var provider = _Provider();
        var context = _Context("charity-a");
        var wrapped = await provider.WrapAsync(RandomNumberGenerator.GetBytes(32), context, AbortToken);
        _vault.FailWith = status;

        var act = () => provider.UnwrapAsync(wrapped, context, AbortToken).AsTask();

        (await act.Should().ThrowExactlyAsync<RequestFailedException>()).Which.Status.Should().Be(status);
    }

    [Fact]
    public async Task should_move_data_keys_from_the_rsa_key_to_the_aes_key_and_keep_old_values_readable()
    {
        _vault.AddRsaKey(_RsaKeyName);
        _vault.AddAesKey(_KeyName);
        var store = new InMemoryDataKeyStore();
        var context = new FieldContext(_Purpose) { Scope = "charity-a" };
        EncryptedValue before;

        await using (var rsa = _Host(store, setup => setup.UseAzureKeyVault(o => o.KeyName = _RsaKeyName)))
        {
            before = await rsa.GetRequiredService<IFieldEncryptor>().EncryptAsync(_NationalId, context, AbortToken);
        }

        await using (var aesOnly = _Host(store, setup => setup.UseAzureKeyVaultAesKey(o => o.KeyName = _KeyName)))
        {
            // Until the keys move, a host without the RSA provider must not read them.
            await FluentActions
                .Awaiting(() =>
                    aesOnly
                        .GetRequiredService<IFieldEncryptor>()
                        .DecryptStringAsync(before, context, AbortToken)
                        .AsTask()
                )
                .Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("*'AzureKeyVault'*");
        }

        await using (
            var migrating = _Host(
                store,
                setup =>
                    setup
                        .UseAzureKeyVaultAesKey(o => o.KeyName = _KeyName)
                        .KeepPreviousKeyEncryptionKey(previous =>
                            previous.UseAzureKeyVault(o => o.KeyName = _RsaKeyName)
                        )
            )
        )
        {
            (await migrating.GetRequiredService<IFieldEncryptor>().DecryptStringAsync(before, context, AbortToken))
                .Should()
                .Be(_NationalId);
            (await migrating.GetRequiredService<IDataKeyManager>().RewrapAsync(AbortToken)).Should().Be(1);
            (await migrating.GetRequiredService<IDataKeyManager>().RewrapAsync(AbortToken)).Should().Be(0);
        }

        store
            .Snapshot()
            .Should()
            .OnlyContain(k =>
                k.KekProvider == "AzureKeyVaultAes" && k.WrappedKey.KekId.Contains(_KeyName, StringComparison.Ordinal)
            );

        await using var migrated = _Host(store, setup => setup.UseAzureKeyVaultAesKey(o => o.KeyName = _KeyName));
        (await migrated.GetRequiredService<IFieldEncryptor>().DecryptStringAsync(before, context, AbortToken))
            .Should()
            .Be(_NationalId);
    }

    [Fact]
    public async Task should_move_data_keys_from_the_local_key_to_the_aes_key()
    {
        _vault.AddAesKey(_KeyName);
        var store = new InMemoryDataKeyStore();
        var context = new FieldContext(_Purpose) { Scope = "charity-a" };
        EncryptedValue before;

        await using (var local = _Host(store, setup => setup.UseLocalKey(EncryptionFixtureExtensions.UseKeyOne)))
        {
            before = await local.GetRequiredService<IFieldEncryptor>().EncryptAsync(_NationalId, context, AbortToken);
        }

        await using (
            var migrating = _Host(
                store,
                setup =>
                    setup
                        .UseAzureKeyVaultAesKey(o => o.KeyName = _KeyName)
                        .KeepPreviousKeyEncryptionKey(previous =>
                            previous.UseLocalKey(EncryptionFixtureExtensions.UseKeyOne)
                        )
            )
        )
        {
            (await migrating.GetRequiredService<IDataKeyManager>().RewrapAsync(AbortToken)).Should().Be(1);
        }

        await using var migrated = _Host(store, setup => setup.UseAzureKeyVaultAesKey(o => o.KeyName = _KeyName));
        (await migrated.GetRequiredService<IFieldEncryptor>().DecryptStringAsync(before, context, AbortToken))
            .Should()
            .Be(_NationalId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("pii_kek")]
    public void should_refuse_a_key_name_key_vault_cannot_hold(string keyName)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_vault.Client);
        services.AddHeadlessEncryption(setup =>
        {
            setup.RegisterKeyStore(new InMemoryDataKeyStore().AsExtension());
            setup.UseAzureKeyVaultAesKey(o => o.KeyName = keyName);
        });
        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IKeyEncryptionKeyProvider>();

        act.Should().Throw<OptionsValidationException>().WithMessage("*KeyName*");
    }

    private IKeyEncryptionKeyProvider _Provider(string keyName = _KeyName)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_vault.Client);
        services.AddHeadlessEncryption(setup =>
        {
            setup.RegisterKeyStore(new InMemoryDataKeyStore().AsExtension());
            setup.UseAzureKeyVaultAesKey(o => o.KeyName = keyName);
        });

        return services.BuildServiceProvider().GetRequiredService<IKeyEncryptionKeyProvider>();
    }

    private ServiceProvider _Host(InMemoryDataKeyStore store, Action<HeadlessEncryptionSetupBuilder> keys)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_vault.Client);
        services.AddHeadlessEncryption(setup =>
        {
            setup.RegisterKeyStore(store.AsExtension());
            keys(setup);
        });

        return services.BuildServiceProvider();
    }

    private static KeyWrapContext _Context(string scope) =>
        new()
        {
            Scope = scope,
            KeyId = Guid.CreateVersion7(),
            Kind = DataKeyKind.Data,
            Version = 1,
        };
}
