// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Headless.Encryption;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class SetupEncryptionAzureKeyVaultTests : TestBase
{
    private const string _AesKey = "pii-aes";
    private const string _RsaKey = "pii-rsa";

    private readonly FakeKeyVault _vault = new();

    public static TheoryData<string> Overloads =>
        [
            "rsa-configuration",
            "rsa-action",
            "rsa-action-with-services",
            "aes-configuration",
            "aes-action",
            "aes-action-with-services",
        ];

    protected override async ValueTask DisposeAsyncCore()
    {
        _vault.Dispose();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [MemberData(nameof(Overloads))]
    public async Task should_register_a_provider_that_wraps_with_the_configured_key(string overload)
    {
        _vault.AddAesKey(_AesKey);
        _vault.AddRsaKey(_RsaKey);
        var aes = overload.StartsWith("aes", StringComparison.Ordinal);
        var keyName = aes ? _AesKey : _RsaKey;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal) { ["KeyName"] = keyName })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton(_vault.Client);
        services.AddSingleton(new KeyNameSource(keyName));
        services.AddHeadlessEncryption(setup =>
        {
            setup.RegisterKeyStore(new InMemoryDataKeyStore().AsExtension());
            _ = overload switch
            {
                "rsa-configuration" => setup.UseAzureKeyVault(configuration),
                "rsa-action" => setup.UseAzureKeyVault(o => o.KeyName = keyName),
                "rsa-action-with-services" => setup.UseAzureKeyVault(
                    (o, sp) => o.KeyName = sp.GetRequiredService<KeyNameSource>().Name
                ),
                "aes-configuration" => setup.UseAzureKeyVaultAesKey(configuration),
                "aes-action" => setup.UseAzureKeyVaultAesKey(o => o.KeyName = keyName),
                _ => setup.UseAzureKeyVaultAesKey((o, sp) => o.KeyName = sp.GetRequiredService<KeyNameSource>().Name),
            };
        });
        await using var provider = services.BuildServiceProvider();
        var kek = provider.GetRequiredService<IKeyEncryptionKeyProvider>();

        var wrapped = await kek.WrapAsync(
            RandomNumberGenerator.GetBytes(32),
            new KeyWrapContext
            {
                Scope = "charity-a",
                KeyId = Guid.CreateVersion7(),
                Kind = DataKeyKind.Data,
                Version = 1,
            },
            AbortToken
        );

        kek.Name.Should().Be(aes ? "AzureKeyVaultAes" : "AzureKeyVault");
        wrapped.KekId.Should().Contain($"/keys/{keyName}/");
    }

    [Theory]
    [InlineData("pii-kek\n")]
    [InlineData("pii-kek\r\n")]
    [InlineData("\npii-kek")]
    public void should_reject_key_names_with_line_breaks_during_options_validation(string keyName)
    {
        var rsaServices = new ServiceCollection();
        rsaServices.AddSingleton(_vault.Client);
        rsaServices.AddHeadlessEncryption(setup =>
        {
            setup.RegisterKeyStore(new InMemoryDataKeyStore().AsExtension());
            setup.UseAzureKeyVault(o => o.KeyName = keyName);
        });

        var aesServices = new ServiceCollection();
        aesServices.AddSingleton(_vault.Client);
        aesServices.AddHeadlessEncryption(setup =>
        {
            setup.RegisterKeyStore(new InMemoryDataKeyStore().AsExtension());
            setup.UseAzureKeyVaultAesKey(o => o.KeyName = keyName);
        });

        using var rsaProvider = rsaServices.BuildServiceProvider();
        using var aesProvider = aesServices.BuildServiceProvider();

        rsaProvider
            .Invoking(static sp => sp.GetRequiredService<IKeyEncryptionKeyProvider>())
            .Should()
            .Throw<Microsoft.Extensions.Options.OptionsValidationException>();
        aesProvider
            .Invoking(static sp => sp.GetRequiredService<IKeyEncryptionKeyProvider>())
            .Should()
            .Throw<Microsoft.Extensions.Options.OptionsValidationException>();
    }

    private sealed record KeyNameSource(string Name);
}
