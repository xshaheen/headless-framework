// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Blobs;
using Headless.Blobs.S3;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class S3BlobConfigurationSchemaTests
{
    [Fact]
    public async Task should_validate_s3_and_s3_compatible_blob_schema_contents_defaults_and_payloads()
    {
        S3BlobStorageOptions.SectionPath.Should().Be("Headless:Blobs:S3");
        S3CompatibleBlobStorageOptions.SectionPath.Should().Be("Headless:Blobs:S3Compatible");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Blobs.S3", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var blobsProps = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Blobs")
            .GetProperty("properties");

        var s3Props = blobsProps.GetProperty("S3").GetProperty("properties");
        s3Props.TryGetProperty("CannedAcl", out _).Should().BeFalse();
        s3Props.GetProperty("UseChunkEncoding").GetProperty("default").GetBoolean().Should().BeTrue();
        s3Props.GetProperty("DisablePayloadSigning").GetProperty("default").GetBoolean().Should().BeFalse();
        s3Props.GetProperty("MaxBulkParallelism").GetProperty("default").GetInt32().Should().Be(10);

        var compatProps = blobsProps.GetProperty("S3Compatible").GetProperty("properties");
        compatProps.GetProperty("AuthenticationRegion").GetProperty("default").GetString().Should().Be("us-east-1");
        compatProps.GetProperty("AllowInsecureHttp").GetProperty("default").GetBoolean().Should().BeFalse();
        compatProps.GetProperty("MaxBulkParallelism").GetProperty("default").GetInt32().Should().Be(10);

        foreach (var property in s3Props.EnumerateObject().Concat(compatProps.EnumerateObject()))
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
                      "S3": {
                        "UseChunkEncoding": false,
                        "MaxBulkParallelism": 6,
                        "archive": {
                          "MaxBulkParallelism": 2
                        }
                      },
                      "S3Compatible": {
                        "ServiceUrl": "https://minio.internal:9000",
                        "AccessKeyId": "ak",
                        "SecretAccessKey": "sk",
                        "secondary": {
                          "ServiceUrl": "https://minio2.internal:9000",
                          "AccessKeyId": "ak2",
                          "SecretAccessKey": "sk2"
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
            .Validate("""{ "Headless": { "Blobs": { "S3": { "MaxBulkParallelismm": 6 } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Blobs": { "S3": { "archive": { "MaxBulkParallelismm": 6 } } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Blobs": { "S3Compatible": { "ServiceUrll": "https://a" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate(
                """{ "Headless": { "Blobs": { "S3Compatible": { "secondary": { "ServiceUrll": "https://a" } } } } }"""
            )
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_s3_and_use_s3_compatible()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Blobs:S3:MaxBulkParallelism"] = "16",
                    ["Headless:Blobs:S3:UseChunkEncoding"] = "false",
                    ["Headless:Blobs:S3:archive:MaxBulkParallelism"] = "3",
                    ["Headless:Blobs:S3Compatible:ServiceUrl"] = "https://minio.default:9000",
                    ["Headless:Blobs:S3Compatible:AccessKeyId"] = "ak1",
                    ["Headless:Blobs:S3Compatible:SecretAccessKey"] = "sk1",
                    ["Headless:Blobs:S3Compatible:MaxBulkParallelism"] = "12",
                    ["Headless:Blobs:S3Compatible:secondary:ServiceUrl"] = "https://minio.secondary:9000",
                    ["Headless:Blobs:S3Compatible:secondary:AccessKeyId"] = "ak2",
                    ["Headless:Blobs:S3Compatible:secondary:SecretAccessKey"] = "sk2",
                }
            )
            .Build();

        var s3Services = new ServiceCollection();
        s3Services.AddSingleton<IConfiguration>(configuration);
        s3Services.AddHeadlessBlobs(static blobs =>
        {
            blobs.UseS3();
            blobs.AddNamed("archive", static i => i.UseS3());
            blobs.AddNamed("secondary", static i => i.UseS3Compatible());
        });

        using var s3Provider = s3Services.BuildServiceProvider();
        var s3Monitor = s3Provider.GetRequiredService<IOptionsMonitor<S3BlobStorageOptions>>();
        s3Monitor.CurrentValue.MaxBulkParallelism.Should().Be(16);
        s3Monitor.CurrentValue.UseChunkEncoding.Should().BeFalse();
        s3Monitor.Get("archive").MaxBulkParallelism.Should().Be(3);
        s3Monitor.Get("archive").UseChunkEncoding.Should().BeTrue();

        var compatNamed = s3Provider
            .GetRequiredService<IOptionsMonitor<S3CompatibleBlobStorageOptions>>()
            .Get("secondary");
        compatNamed.ServiceUrl.Should().Be("https://minio.secondary:9000");
        compatNamed.MaxBulkParallelism.Should().Be(10);

        var compatServices = new ServiceCollection();
        compatServices.AddSingleton<IConfiguration>(configuration);
        compatServices.AddHeadlessBlobs(static blobs => blobs.UseS3Compatible());

        using var compatProvider = compatServices.BuildServiceProvider();
        var compatDefault = compatProvider.GetRequiredService<IOptions<S3CompatibleBlobStorageOptions>>().Value;
        compatDefault.ServiceUrl.Should().Be("https://minio.default:9000");
        compatDefault.MaxBulkParallelism.Should().Be(12);
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_s3_and_s3_compatible_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Blobs:S3:MaxBulkParallelism"] = "0",
                    ["Headless:Blobs:S3:archive:MaxBulkParallelism"] = "0",
                    ["Headless:Blobs:S3Compatible:AccessKeyId"] = "ak",
                    ["Headless:Blobs:S3Compatible:SecretAccessKey"] = "sk",
                    ["Headless:Blobs:S3Compatible:secondary:AccessKeyId"] = "ak2",
                    ["Headless:Blobs:S3Compatible:secondary:SecretAccessKey"] = "sk2",
                }
            )
            .Build();

        var s3Services = new ServiceCollection();
        s3Services.AddSingleton<IConfiguration>(configuration);
        s3Services.AddHeadlessBlobs(static blobs =>
        {
            blobs.UseS3();
            blobs.AddNamed("archive", static i => i.UseS3());
            blobs.AddNamed("secondary", static i => i.UseS3Compatible());
        });

        using var s3Provider = s3Services.BuildServiceProvider();
        var s3Monitor = s3Provider.GetRequiredService<IOptionsMonitor<S3BlobStorageOptions>>();

        var defaultS3Act = () => s3Monitor.CurrentValue;
        defaultS3Act
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Blobs:S3:MaxBulkParallelism", StringComparison.Ordinal)
            );

        var namedS3Act = () => s3Monitor.Get("archive");
        namedS3Act
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Blobs:S3:archive:MaxBulkParallelism", StringComparison.Ordinal)
            );

        var namedCompatAct = () =>
            s3Provider.GetRequiredService<IOptionsMonitor<S3CompatibleBlobStorageOptions>>().Get("secondary");
        namedCompatAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Blobs:S3Compatible:secondary:ServiceUrl", StringComparison.Ordinal)
            );

        var compatServices = new ServiceCollection();
        compatServices.AddSingleton<IConfiguration>(configuration);
        compatServices.AddHeadlessBlobs(static blobs => blobs.UseS3Compatible());

        using var compatProvider = compatServices.BuildServiceProvider();
        var defaultCompatAct = () =>
            compatProvider.GetRequiredService<IOptions<S3CompatibleBlobStorageOptions>>().Value;
        defaultCompatAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Blobs:S3Compatible:ServiceUrl", StringComparison.Ordinal)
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
