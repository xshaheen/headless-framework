// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Blobs;
using Headless.Blobs.CloudflareR2;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class CloudflareR2BlobConfigurationSchemaTests
{
    [Fact]
    public async Task should_validate_cloudflare_r2_blob_schema_contents_defaults_and_payloads()
    {
        R2BlobStorageOptions.SectionPath.Should().Be("Headless:Blobs:CloudflareR2");

        var schemaPath = Path.Combine(
            _FindRepoRoot(),
            "src",
            "Headless.Blobs.CloudflareR2",
            "ConfigurationSchema.json"
        );
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Blobs")
            .GetProperty("properties")
            .GetProperty("CloudflareR2")
            .GetProperty("properties");

        props.GetProperty("Jurisdiction").GetProperty("default").GetString().Should().Be("Default");
        props
            .GetProperty("CacheControl")
            .GetProperty("default")
            .GetString()
            .Should()
            .Be("must-revalidate, max-age=7776000");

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
                    "Blobs": {
                      "CloudflareR2": {
                        "AccountId": "acc123",
                        "AccessKeyId": "key",
                        "SecretAccessKey": "secret",
                        "Jurisdiction": "EuropeanUnion",
                        "PublicContainerBaseUrls": { "assets": "https://cdn.example.com" }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Blobs": {
                      "CloudflareR2": {
                        "media": {
                          "AccountId": "acc456",
                          "AccessKeyId": "key2",
                          "SecretAccessKey": "secret2"
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Blobs": { "CloudflareR2": { "AccountIdd": "acc123" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Blobs": { "CloudflareR2": { "media": { "AccountIdd": "acc123" } } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Blobs": { "CloudflareR2": { "Jurisdiction": "Mars" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_cloudflare_r2_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Blobs:CloudflareR2:AccountId"] = "default-acc",
                    ["Headless:Blobs:CloudflareR2:AccessKeyId"] = "default-key",
                    ["Headless:Blobs:CloudflareR2:SecretAccessKey"] = "default-secret",
                    ["Headless:Blobs:CloudflareR2:Jurisdiction"] = "EuropeanUnion",
                    ["Headless:Blobs:CloudflareR2:media:AccountId"] = "media-acc",
                    ["Headless:Blobs:CloudflareR2:media:AccessKeyId"] = "media-key",
                    ["Headless:Blobs:CloudflareR2:media:SecretAccessKey"] = "media-secret",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessBlobs(static blobs =>
        {
            blobs.UseCloudflareR2();
            blobs.AddNamed("media", static i => i.UseCloudflareR2());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<R2BlobStorageOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.AccountId.Should().Be("default-acc");
        defaultOptions.Jurisdiction.Should().Be(R2Jurisdiction.EuropeanUnion);

        var mediaOptions = monitor.Get("media");
        mediaOptions.AccountId.Should().Be("media-acc");
        mediaOptions.Jurisdiction.Should().Be(R2Jurisdiction.Default);
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_cloudflare_r2_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Blobs:CloudflareR2:AccessKeyId"] = "key",
                    ["Headless:Blobs:CloudflareR2:SecretAccessKey"] = "secret",
                    ["Headless:Blobs:CloudflareR2:media:AccessKeyId"] = "key2",
                    ["Headless:Blobs:CloudflareR2:media:SecretAccessKey"] = "secret2",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessBlobs(static blobs =>
        {
            blobs.UseCloudflareR2();
            blobs.AddNamed("media", static i => i.UseCloudflareR2());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<R2BlobStorageOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Blobs:CloudflareR2:AccountId", StringComparison.Ordinal)
            );

        var namedAct = () => monitor.Get("media");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Blobs:CloudflareR2:media:AccountId", StringComparison.Ordinal)
            );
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
