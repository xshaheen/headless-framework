// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Azure.Core;
using Azure.Security.KeyVault.Keys;
using Headless.Encryption;
using Headless.Encryption.AzureKeyVault;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class AzureKeyVaultConfigurationSchemaTests
{
    private readonly string _repoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_azure_key_vault_schema_sections_defaults_and_payloads()
    {
        AzureKeyVaultKeyEncryptionKeyOptions.SectionPath.Should().Be("Headless:Encryption:AzureKeyVault");
        AzureKeyVaultAesKeyOptions.SectionPath.Should().Be("Headless:Encryption:AzureKeyVaultAes");

        var schemaPath = Path.Combine(
            _repoRoot,
            "src",
            "Headless.Encryption.AzureKeyVault",
            "ConfigurationSchema.json"
        );
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var encryptionProps = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Encryption")
            .GetProperty("properties");

        var rsaProps = encryptionProps.GetProperty("AzureKeyVault").GetProperty("properties");
        rsaProps.GetProperty("KeyName").GetProperty("default").GetString().Should().Be("");
        rsaProps.GetProperty("KeyName").GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();

        var aesProps = encryptionProps.GetProperty("AzureKeyVaultAes").GetProperty("properties");
        aesProps.GetProperty("KeyName").GetProperty("default").GetString().Should().Be("");
        aesProps.GetProperty("KeyName").GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Encryption": {
                      "AzureKeyVault": { "KeyName": "pii-kek" },
                      "AzureKeyVaultAes": { "KeyName": "pii-aes" }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Encryption": { "AzureKeyVault": { "KeyNamee": "x" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Encryption": { "AzureKeyVaultAes": { "KeyNamee": "x" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_rsa_and_aes_key_vault_options_from_canonical_sections()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Encryption:AzureKeyVault:KeyName"] = "pii-rsa-key",
                    ["Headless:Encryption:AzureKeyVaultAes:KeyName"] = "pii-aes-key",
                }
            )
            .Build();

        var rsaServices = new ServiceCollection();
        rsaServices.AddSingleton<IConfiguration>(configuration);
        rsaServices.AddSingleton(new KeyClient(new Uri("https://example.vault.azure.net/"), new StubTokenCredential()));
        rsaServices.AddHeadlessEncryption(setup =>
        {
            setup.RegisterKeyStore(new InMemoryDataKeyStore().AsExtension());
            setup.UseAzureKeyVault();
        });

        using var rsaProvider = rsaServices.BuildServiceProvider();
        rsaProvider
            .GetRequiredService<IOptions<AzureKeyVaultKeyEncryptionKeyOptions>>()
            .Value.KeyName.Should()
            .Be("pii-rsa-key");

        var aesServices = new ServiceCollection();
        aesServices.AddSingleton<IConfiguration>(configuration);
        aesServices.AddSingleton(new KeyClient(new Uri("https://example.vault.azure.net/"), new StubTokenCredential()));
        aesServices.AddHeadlessEncryption(setup =>
        {
            setup.RegisterKeyStore(new InMemoryDataKeyStore().AsExtension());
            setup.UseAzureKeyVaultAesKey();
        });

        using var aesProvider = aesServices.BuildServiceProvider();
        aesProvider.GetRequiredService<IOptions<AzureKeyVaultAesKeyOptions>>().Value.KeyName.Should().Be("pii-aes-key");
    }

    [Fact]
    public void should_support_parameterless_keep_previous_key_encryption_key_and_reload()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Encryption:AzureKeyVault:KeyName"] = "old-rsa-key",
                    ["Headless:Encryption:AzureKeyVaultAes:KeyName"] = "new-aes-key",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(new KeyClient(new Uri("https://example.vault.azure.net/"), new StubTokenCredential()));
        services.AddHeadlessEncryption(setup =>
        {
            setup.RegisterKeyStore(new InMemoryDataKeyStore().AsExtension());
            setup.UseAzureKeyVaultAesKey();
            setup.KeepPreviousKeyEncryptionKey(previous => previous.UseAzureKeyVault());
        });

        using var provider = services.BuildServiceProvider();
        var aesMonitor = provider.GetRequiredService<IOptionsMonitor<AzureKeyVaultAesKeyOptions>>();
        var rsaMonitor = provider.GetRequiredService<IOptionsMonitor<AzureKeyVaultKeyEncryptionKeyOptions>>();

        aesMonitor.CurrentValue.KeyName.Should().Be("new-aes-key");
        rsaMonitor.CurrentValue.KeyName.Should().Be("old-rsa-key");

        configuration["Headless:Encryption:AzureKeyVaultAes:KeyName"] = "rotated-aes-key";
        configuration.Reload();

        aesMonitor.CurrentValue.KeyName.Should().Be("rotated-aes-key");
    }

    [Fact]
    public void should_report_key_aware_validation_errors_for_invalid_key_vault_sections()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Encryption:AzureKeyVault:KeyName"] = "",
                    ["Headless:Encryption:AzureKeyVaultAes:KeyName"] = "",
                }
            )
            .Build();

        var rsaServices = new ServiceCollection();
        rsaServices.AddSingleton<IConfiguration>(configuration);
        rsaServices.AddHeadlessEncryption(setup =>
        {
            setup.RegisterKeyStore(new InMemoryDataKeyStore().AsExtension());
            setup.UseAzureKeyVault();
        });

        using var rsaProvider = rsaServices.BuildServiceProvider();
        var rsaAct = () => rsaProvider.GetRequiredService<IOptions<AzureKeyVaultKeyEncryptionKeyOptions>>().Value;
        rsaAct.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Encryption:AzureKeyVault:KeyName*");

        var aesServices = new ServiceCollection();
        aesServices.AddSingleton<IConfiguration>(configuration);
        aesServices.AddHeadlessEncryption(setup =>
        {
            setup.RegisterKeyStore(new InMemoryDataKeyStore().AsExtension());
            setup.UseAzureKeyVaultAesKey();
        });

        using var aesProvider = aesServices.BuildServiceProvider();
        var aesAct = () => aesProvider.GetRequiredService<IOptions<AzureKeyVaultAesKeyOptions>>().Value;
        aesAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Encryption:AzureKeyVaultAes:KeyName*");
    }

    private sealed class StubTokenCredential : TokenCredential
    {
        private static readonly DateTimeOffset _Expiry = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("stub-token", _Expiry);

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private static string _FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "headless-framework.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate repository root above '{AppContext.BaseDirectory}'.");
    }
}
