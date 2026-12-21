// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Hashing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class Argon2ConfigurationSchemaTests
{
    private readonly string _repoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_argon2_schema_defaults_and_payloads()
    {
        Argon2idHashOptions.SectionPath.Should().Be("Headless:SecretHasher:Argon2id");

        var schemaPath = Path.Combine(_repoRoot, "src", "Headless.Hashing.Argon2", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("SecretHasher")
            .GetProperty("properties")
            .GetProperty("Argon2id")
            .GetProperty("properties");

        props.GetProperty("MemorySize").GetProperty("default").GetInt32().Should().Be(19_456);
        props.GetProperty("Iterations").GetProperty("default").GetInt32().Should().Be(2);
        props.GetProperty("HashSize").GetProperty("default").GetInt32().Should().Be(32);

        foreach (var property in props.EnumerateObject())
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
                      "Argon2id": {
                        "MemorySize": 47104,
                        "Iterations": 3,
                        "HashSize": 32
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "SecretHasher": { "Argon2id": { "MemorySizee": 19456 } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_argon2_from_canonical_section_and_support_reload()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:SecretHasher:Argon2id:MemorySize"] = "256",
                    ["Headless:SecretHasher:Argon2id:Iterations"] = "3",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSecretHasher(setup => setup.UseArgon2id());

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<Argon2idHashOptions>>();

        monitor.CurrentValue.MemorySize.Should().Be(256);
        monitor.CurrentValue.Iterations.Should().Be(3);

        configuration["Headless:SecretHasher:Argon2id:Iterations"] = "4";
        configuration.Reload();

        monitor.CurrentValue.Iterations.Should().Be(4);
    }

    [Fact]
    public void should_report_key_aware_validation_errors_and_preserve_bare_di_defaults()
    {
        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:SecretHasher:Argon2id:MemorySize"] = "1",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(invalidConfig);
        services.AddHeadlessSecretHasher(setup => setup.UseArgon2id());

        using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IOptions<Argon2idHashOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:SecretHasher:Argon2id:MemorySize*");

        // Bare DI without IConfiguration must still resolve defaults cleanly.
        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessSecretHasher(setup => setup.UseArgon2id());
        using var bareProvider = bareServices.BuildServiceProvider();
        bareProvider.GetRequiredService<IOptions<Argon2idHashOptions>>().Value.MemorySize.Should().Be(19_456);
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
