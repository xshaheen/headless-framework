// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Azure;
using Headless.Encryption;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class AzureKeyVaultRsaKeyTests : TestBase
{
    private const string _KeyName = "pii-rsa";

    private readonly FakeKeyVault _vault = new();

    protected override async ValueTask DisposeAsyncCore()
    {
        _vault.Dispose();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_refuse_a_changed_ciphertext_as_a_cryptographic_failure()
    {
        _vault.AddRsaKey(_KeyName);
        var provider = _Provider();
        var context = new KeyWrapContext
        {
            Scope = "charity-a",
            KeyId = Guid.CreateVersion7(),
            Kind = DataKeyKind.Data,
            Version = 1,
        };
        var wrapped = await provider.WrapAsync(RandomNumberGenerator.GetBytes(32), context, AbortToken);
        var changed = wrapped.Ciphertext.ToArray();
        changed[0] ^= 0xFF;

        var act = () =>
            provider
                .UnwrapAsync(new WrappedDataKey { KekId = wrapped.KekId, Ciphertext = changed }, context, AbortToken)
                .AsTask();

        provider.Name.Should().Be("AzureKeyVault");
        (await act.Should().ThrowAsync<CryptographicException>())
            .WithInnerException<RequestFailedException>()
            .Which.Status.Should()
            .Be(400);
    }

    private IKeyEncryptionKeyProvider _Provider()
    {
        var services = new ServiceCollection();
        services.AddHeadlessEncryption(setup =>
        {
            setup.RegisterKeyStore(new InMemoryDataKeyStore().AsExtension());
            setup.UseAzureKeyVault(o => o.KeyName = _KeyName, _ => _vault.Client);
        });

        return services.BuildServiceProvider().GetRequiredService<IKeyEncryptionKeyProvider>();
    }
}
