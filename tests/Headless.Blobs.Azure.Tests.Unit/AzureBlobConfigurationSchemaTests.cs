// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Azure.Storage.Blobs.Models;
using Headless.Blobs;
using Headless.Blobs.Azure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class AzureBlobConfigurationSchemaTests
{
    [Fact]
    public async Task should_validate_azure_blob_schema_contents_defaults_and_payloads()
    {
        AzureStorageOptions.SectionPath.Should().Be("Headless:Blobs:Azure");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Blobs.Azure", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Blobs")
            .GetProperty("properties")
            .GetProperty("Azure")
            .GetProperty("properties");

        props.GetProperty("MaxBulkParallelism").GetProperty("default").GetInt32().Should().Be(10);
        props
            .GetProperty("CacheControl")
            .GetProperty("default")
            .GetString()
            .Should()
            .Be("max-age=7776000, must-revalidate");
        props.GetProperty("ContainerPublicAccessType").GetProperty("default").GetString().Should().Be("None");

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
                      "Azure": {
                        "ContainerPublicAccessType": "Blob",
                        "MaxBulkParallelism": 4,
                        "CacheControl": "public, max-age=60",
                        "HealthCheckContainerName": "uploads"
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
                      "Azure": {
                        "archive": {
                          "ContainerPublicAccessType": "None",
                          "MaxBulkParallelism": 2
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
            .Validate("""{ "Headless": { "Blobs": { "Azure": { "MaxBulkParallelismm": 4 } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Blobs": { "Azure": { "archive": { "MaxBulkParallelismm": 4 } } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Blobs": { "Azure": { "ContainerPublicAccessType": "InvalidAccess" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_azure_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Blobs:Azure:ContainerPublicAccessType"] = "Blob",
                    ["Headless:Blobs:Azure:MaxBulkParallelism"] = "20",
                    ["Headless:Blobs:Azure:CacheControl"] = "public, max-age=60",
                    ["Headless:Blobs:Azure:archive:MaxBulkParallelism"] = "3",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessBlobs(static blobs =>
        {
            blobs.UseAzure();
            blobs.AddNamed("archive", static i => i.UseAzure());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<AzureStorageOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.ContainerPublicAccessType.Should().Be(PublicAccessType.Blob);
        defaultOptions.MaxBulkParallelism.Should().Be(20);
        defaultOptions.CacheControl.Should().Be("public, max-age=60");

        var archiveOptions = monitor.Get("archive");
        archiveOptions.ContainerPublicAccessType.Should().Be(PublicAccessType.None);
        archiveOptions.MaxBulkParallelism.Should().Be(3);
        archiveOptions.CacheControl.Should().Be("max-age=7776000, must-revalidate");
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_azure_blob_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Blobs:Azure:MaxBulkParallelism"] = "0",
                    ["Headless:Blobs:Azure:archive:MaxBulkParallelism"] = "-1",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessBlobs(static blobs =>
        {
            blobs.UseAzure();
            blobs.AddNamed("archive", static i => i.UseAzure());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<AzureStorageOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Blobs:Azure:MaxBulkParallelism", StringComparison.Ordinal)
            );

        var namedAct = () => monitor.Get("archive");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Blobs:Azure:archive:MaxBulkParallelism", StringComparison.Ordinal)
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
