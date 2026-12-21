// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Hashing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests.Setup;

public sealed class HashingConfigurationSchemaTests
{
    private readonly string _repoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_hashing_schema_defaults_enums_and_payloads()
    {
        SetupSecretHashing.OptionsSectionPath.Should().Be("Headless:SecretHasher");
        Pbkdf2Sha256HashOptions.SectionPath.Should().Be("Headless:SecretHasher:Pbkdf2Sha256");

        var schemaPath = Path.Combine(_repoRoot, "src", "Headless.Hashing", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("SecretHasher")
            .GetProperty("properties");

        props.GetProperty("MaxSecretLength").GetProperty("default").GetInt32().Should().Be(1024);

        var costCheckProps = props.GetProperty("CostCheck").GetProperty("properties");
        costCheckProps.GetProperty("Mode").GetProperty("default").GetString().Should().Be("Warn");
        costCheckProps.GetProperty("MaximumDuration").GetProperty("default").GetString().Should().Be("00:00:01");

        var pbkdf2Props = props.GetProperty("Pbkdf2Sha256").GetProperty("properties");
        pbkdf2Props.GetProperty("Iterations").GetProperty("default").GetInt32().Should().Be(600_000);
        pbkdf2Props.GetProperty("SaltSize").GetProperty("default").GetInt32().Should().Be(16);
        pbkdf2Props.GetProperty("HashSize").GetProperty("default").GetInt32().Should().Be(32);

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        foreach (var property in pbkdf2Props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "SecretHasher": {
                      "MaxSecretLength": 2048,
                      "CostCheck": {
                        "Mode": "Off",
                        "MinimumDuration": "00:00:00.010",
                        "MaximumDuration": "00:00:02"
                      },
                      "Pbkdf2Sha256": {
                        "Iterations": 700000,
                        "SaltSize": 16,
                        "HashSize": 32
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "SecretHasher": { "MaxSecretLengthh": 100 } } }""").Should().NotBeEmpty();
        schema
            .Validate("""{ "Headless": { "SecretHasher": { "CostCheck": { "Mode": "Invalid" } } } }""")
            .Should()
            .NotBeEmpty();
        schema
            .Validate("""{ "Headless": { "SecretHasher": { "Pbkdf2Sha256": { "Iterationss": 1000 } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_secret_hasher_and_pbkdf2_from_canonical_sections_and_support_reload()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:SecretHasher:MaxSecretLength"] = "256",
                    ["Headless:SecretHasher:CostCheck:Mode"] = "Off",
                    ["Headless:SecretHasher:Pbkdf2Sha256:Iterations"] = "1500",
                    ["Headless:SecretHasher:Pbkdf2Sha256:HashSize"] = "48",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSecretHasher(setup =>
        {
            setup.Configure();
            setup.UsePbkdf2Sha256();
        });

        using var provider = services.BuildServiceProvider();

        var shared = provider.GetRequiredService<IOptions<SecretHasherOptions>>().Value;
        shared.MaxSecretLength.Should().Be(256);
        shared.CostCheck.Mode.Should().Be(SecretHasherCostCheckMode.Off);

        var monitor = provider.GetRequiredService<IOptionsMonitor<Pbkdf2Sha256HashOptions>>();
        monitor.CurrentValue.Iterations.Should().Be(1500);
        monitor.CurrentValue.HashSize.Should().Be(48);

        configuration["Headless:SecretHasher:Pbkdf2Sha256:Iterations"] = "2500";
        configuration.Reload();

        monitor.CurrentValue.Iterations.Should().Be(2500);
    }

    [Fact]
    public void should_report_key_aware_validation_errors_and_preserve_bare_di_defaults()
    {
        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:SecretHasher:MaxSecretLength"] = "0",
                    ["Headless:SecretHasher:Pbkdf2Sha256:Iterations"] = "0",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(invalidConfig);
        services.AddHeadlessSecretHasher(setup =>
        {
            setup.Configure();
            setup.UsePbkdf2Sha256();
        });

        using var provider = services.BuildServiceProvider();

        var sharedAct = () => provider.GetRequiredService<IOptions<SecretHasherOptions>>().Value;
        sharedAct.Should().Throw<OptionsValidationException>().WithMessage("*Headless:SecretHasher:MaxSecretLength*");

        var pbkdf2Act = () => provider.GetRequiredService<IOptions<Pbkdf2Sha256HashOptions>>().Value;
        pbkdf2Act
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:SecretHasher:Pbkdf2Sha256:Iterations*");

        // Bare DI without IConfiguration must still resolve defaults cleanly.
        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessSecretHasher(setup => setup.UsePbkdf2Sha256());
        using var bareProvider = bareServices.BuildServiceProvider();
        bareProvider.GetRequiredService<IOptions<Pbkdf2Sha256HashOptions>>().Value.Iterations.Should().Be(600_000);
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
