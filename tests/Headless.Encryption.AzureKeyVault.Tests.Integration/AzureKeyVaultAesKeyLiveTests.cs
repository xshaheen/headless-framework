// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Azure;
using Azure.Core;
using Azure.Security.KeyVault.Keys;
using Headless.Encryption;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Runs the AES provider against a real AES-256 key in a Key Vault Premium vault or a Managed HSM. The Lowkey Vault
/// emulator implements no AES key wrap, so these tests skip unless the environment names a key:
/// <list type="bullet">
/// <item><c>HEADLESS_AKV_AES_KEY</c>: the key's URI without a version, such as <c>https://pii.vault.azure.net/keys/pii-aes</c>.</item>
/// <item><c>HEADLESS_AKV_ACCESS_TOKEN</c>: a bearer token for that resource, from
/// <c>az account get-access-token --resource https://vault.azure.net</c> (or <c>https://managedhsm.azure.net</c>).</item>
/// <item><c>HEADLESS_AKV_RSA_KEY</c> (optional): an RSA key in the same vault, for the forgery and migration tests.</item>
/// </list>
/// The identity needs wrapKey and unwrapKey on both keys, and get on the RSA key. The tests create no keys.
/// </summary>
public sealed class AzureKeyVaultAesKeyLiveTests : TestBase
{
    private const string _Purpose = "Beneficiary.NationalId";
    private const string _NationalId = "29001011234567";

    [Fact]
    public async Task should_unwrap_what_it_wrapped_and_refuse_it_in_another_context()
    {
        var live = LiveKeys.FromEnvironment();
        var provider = _Provider(live);
        var context = _Context("charity-a");
        var dataKey = RandomNumberGenerator.GetBytes(32);

        var wrapped = await provider.WrapAsync(dataKey, context, AbortToken);

        (await provider.UnwrapAsync(wrapped, context, AbortToken)).Should().Equal(dataKey);
        wrapped.KekId.Should().StartWith(live.AesKeyUri + "/");
        await FluentActions
            .Awaiting(() => provider.UnwrapAsync(wrapped, _Context("charity-b"), AbortToken).AsTask())
            .Should()
            .ThrowAsync<CryptographicException>();
    }

    [Fact]
    public async Task should_refuse_a_changed_ciphertext_as_a_cryptographic_failure()
    {
        var live = LiveKeys.FromEnvironment();
        var provider = _Provider(live);
        var context = _Context("charity-a");
        var wrapped = await provider.WrapAsync(RandomNumberGenerator.GetBytes(32), context, AbortToken);
        var changed = wrapped.Ciphertext.ToArray();
        changed[^1] ^= 0xFF;

        var act = () =>
            provider
                .UnwrapAsync(new WrappedDataKey { KekId = wrapped.KekId, Ciphertext = changed }, context, AbortToken)
                .AsTask();

        await act.Should().ThrowAsync<CryptographicException>();
    }

    [Fact]
    public async Task should_refuse_a_key_wrapped_with_the_rsa_public_key()
    {
        var live = LiveKeys.FromEnvironment();
        var rsaKey = await live.GetRsaKeyAsync(AbortToken);
        using var publicKey = rsaKey.Key.ToRSA();
        var forged = new WrappedDataKey
        {
            KekId = rsaKey.Id.ToString(),
            Ciphertext = publicKey.Encrypt(RandomNumberGenerator.GetBytes(64), RSAEncryptionPadding.OaepSHA256),
        };

        var act = () => _Provider(live).UnwrapAsync(forged, _Context("charity-a"), AbortToken).AsTask();

        await act.Should().ThrowAsync<CryptographicException>();
    }

    [Fact]
    public async Task should_move_data_keys_from_the_rsa_key_to_the_aes_key()
    {
        var live = LiveKeys.FromEnvironment();
        var rsaKey = await live.GetRsaKeyAsync(AbortToken);
        var store = new InMemoryDataKeyStore();
        var context = new FieldContext(_Purpose) { Scope = "charity-a" };
        EncryptedValue before;

        await using (var rsa = _Host(live, store, setup => setup.UseAzureKeyVault(o => o.KeyName = rsaKey.Name)))
        {
            before = await rsa.GetRequiredService<IFieldEncryptor>().EncryptAsync(_NationalId, context, AbortToken);
        }

        await using (
            var migrating = _Host(
                live,
                store,
                setup =>
                    setup
                        .UseAzureKeyVaultAesKey(o => o.KeyName = live.AesKeyName)
                        .KeepPreviousKeyEncryptionKey(previous =>
                            previous.UseAzureKeyVault(o => o.KeyName = rsaKey.Name)
                        )
            )
        )
        {
            (await migrating.GetRequiredService<IDataKeyManager>().RewrapAsync(AbortToken)).Should().Be(1);
        }

        await using var migrated = _Host(
            live,
            store,
            setup => setup.UseAzureKeyVaultAesKey(o => o.KeyName = live.AesKeyName)
        );
        store.Snapshot().Should().OnlyContain(k => k.KekProvider == "AzureKeyVaultAes");
        (await migrated.GetRequiredService<IFieldEncryptor>().DecryptStringAsync(before, context, AbortToken))
            .Should()
            .Be(_NationalId);
    }

    private static IKeyEncryptionKeyProvider _Provider(LiveKeys live)
    {
        var services = new ServiceCollection();
        services.AddSingleton(live.Client);
        services.AddHeadlessEncryption(setup =>
        {
            setup.RegisterKeyStore(new InMemoryDataKeyStore().AsExtension());
            setup.UseAzureKeyVaultAesKey(o => o.KeyName = live.AesKeyName);
        });

        return services.BuildServiceProvider().GetRequiredService<IKeyEncryptionKeyProvider>();
    }

    private static ServiceProvider _Host(
        LiveKeys live,
        InMemoryDataKeyStore store,
        Action<HeadlessEncryptionSetupBuilder> keys
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(live.Client);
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

    private sealed class LiveKeys
    {
        private readonly string? _rsaKeyName;

        private LiveKeys(Uri aesKeyUri, KeyVaultKeyIdentifier aes, string token, string? rsaKeyName)
        {
            AesKeyUri = aesKeyUri;
            AesKeyName = aes.Name;
            Client = new KeyClient(aes.VaultUri, new StaticTokenCredential(token));
            _rsaKeyName = rsaKeyName;
        }

        public Uri AesKeyUri { get; }

        public string AesKeyName { get; }

        public KeyClient Client { get; }

        public static LiveKeys FromEnvironment()
        {
            var aesKey = Environment.GetEnvironmentVariable("HEADLESS_AKV_AES_KEY");
            var token = Environment.GetEnvironmentVariable("HEADLESS_AKV_ACCESS_TOKEN");

            // skip: a real Key Vault Premium or Managed HSM AES key (HEADLESS_AKV_AES_KEY, HEADLESS_AKV_ACCESS_TOKEN); Lowkey Vault has no AES key wrap
            Assert.SkipWhen(
                string.IsNullOrWhiteSpace(aesKey) || string.IsNullOrWhiteSpace(token),
                "No real AES key is configured (HEADLESS_AKV_AES_KEY, HEADLESS_AKV_ACCESS_TOKEN)."
            );

            var uri = new Uri(aesKey!.TrimEnd('/'));
            var rsaKey = Environment.GetEnvironmentVariable("HEADLESS_AKV_RSA_KEY");

            return new LiveKeys(
                uri,
                new KeyVaultKeyIdentifier(uri),
                token!,
                string.IsNullOrWhiteSpace(rsaKey) ? null : new KeyVaultKeyIdentifier(new Uri(rsaKey)).Name
            );
        }

        public async Task<KeyVaultKey> GetRsaKeyAsync(CancellationToken cancellationToken)
        {
            // skip: an RSA key in the same vault as the AES key (HEADLESS_AKV_RSA_KEY)
            Assert.SkipWhen(_rsaKeyName is null, "No RSA key is configured beside the AES key (HEADLESS_AKV_RSA_KEY).");

            Response<KeyVaultKey> key = await Client.GetKeyAsync(_rsaKeyName, cancellationToken: cancellationToken);

            return key.Value;
        }
    }

    private sealed class StaticTokenCredential(string token) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new(token, DateTimeOffset.MaxValue);

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
