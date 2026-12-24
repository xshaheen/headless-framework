// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Azure.Storage.Blobs.Models;
using Headless.Tus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;
using tusdotnet.Stores;

namespace Tests;

public sealed class TusConfigurationSchemaTests
{
    [Fact]
    public async Task should_validate_tus_core_schema_contents_defaults_and_payloads()
    {
        TusUploadEndpointOptions.SectionPath.Should().Be("Headless:Tus:Endpoints");
        TusExpiredUploadsCleanupOptions.SectionPath.Should().Be("Headless:Tus:ExpiredUploadsCleanup");

        var schemaJson = await _ReadSchemaAsync("Headless.Tus");
        using var doc = JsonDocument.Parse(schemaJson);

        var tusProps = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Tus")
            .GetProperty("properties");

        var endpointProps = tusProps.GetProperty("Endpoints").GetProperty("properties");
        endpointProps.GetProperty("Expiration").GetProperty("default").GetString().Should().Be("1.00:00:00");
        endpointProps.GetProperty("VerifyFileSignature").GetProperty("default").GetBoolean().Should().BeTrue();
        endpointProps.GetProperty("AllowDeferredLength").GetProperty("default").GetBoolean().Should().BeTrue();

        var cleanupProps = tusProps.GetProperty("ExpiredUploadsCleanup").GetProperty("properties");
        cleanupProps.GetProperty("Enabled").GetProperty("default").GetBoolean().Should().BeTrue();
        cleanupProps.GetProperty("Interval").GetProperty("default").GetString().Should().Be("00:05:00");

        foreach (var property in endpointProps.EnumerateObject().Concat(cleanupProps.EnumerateObject()))
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Tus": {
                      "Endpoints": {
                        "MaxSize": 10485760,
                        "AllowedContentTypes": ["image/png"],
                        "avatars": {
                          "MaxSize": 2097152,
                          "AllowEmptyUploads": false
                        }
                      },
                      "ExpiredUploadsCleanup": {
                        "Enabled": true,
                        "Interval": "00:10:00"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "Tus": { "Endpoints": { "MaxSizee": 100 } } } }""").Should().NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Tus": { "Endpoints": { "avatars": { "MaxSizee": 100 } } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Tus": { "ExpiredUploadsCleanup": { "Enabledd": false } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_tus_endpoints_and_cleanup_via_parameterless_overloads_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Tus:Endpoints:MaxSize"] = "10485760",
                    ["Headless:Tus:Endpoints:AllowEmptyUploads"] = "true",
                    ["Headless:Tus:Endpoints:avatars:MaxSize"] = "2097152",
                    ["Headless:Tus:ExpiredUploadsCleanup:Enabled"] = "false",
                    ["Headless:Tus:ExpiredUploadsCleanup:Interval"] = "00:02:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessTus(tus =>
        {
            tus.UseStore(new TusDiskStore(Path.GetTempPath()));
            tus.ConfigureExpiredUploadsCleanup();
            tus.AddUploadEndpoint();
            tus.AddUploadEndpoint("avatars");
        });

        using var provider = services.BuildServiceProvider();
        var endpoints = provider.GetRequiredService<IOptionsMonitor<TusUploadEndpointOptions>>();
        endpoints.CurrentValue.MaxSize.Should().Be(10_485_760);
        endpoints.CurrentValue.AllowEmptyUploads.Should().BeTrue();
        endpoints.Get("avatars").MaxSize.Should().Be(2_097_152);
        endpoints.Get("avatars").AllowEmptyUploads.Should().BeFalse();

        var cleanup = provider.GetRequiredService<IOptions<TusExpiredUploadsCleanupOptions>>().Value;
        cleanup.Enabled.Should().BeFalse();
        cleanup.Interval.Should().Be(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_tus_core_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Tus:Endpoints:MaxSize"] = "0",
                    ["Headless:Tus:Endpoints:avatars:MaxSize"] = "-5",
                    ["Headless:Tus:ExpiredUploadsCleanup:Interval"] = "00:00:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessTus(tus =>
        {
            tus.UseStore(new TusDiskStore(Path.GetTempPath()));
            tus.ConfigureExpiredUploadsCleanup();
            tus.AddUploadEndpoint();
            tus.AddUploadEndpoint("avatars");
        });

        using var provider = services.BuildServiceProvider();
        var endpoints = provider.GetRequiredService<IOptionsMonitor<TusUploadEndpointOptions>>();

        var defaultEndpointAct = () => endpoints.CurrentValue;
        defaultEndpointAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Tus:Endpoints:MaxSize", StringComparison.Ordinal));

        var namedEndpointAct = () => endpoints.Get("avatars");
        namedEndpointAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Tus:Endpoints:avatars:MaxSize", StringComparison.Ordinal)
            );

        var cleanupAct = () => provider.GetRequiredService<IOptions<TusExpiredUploadsCleanupOptions>>().Value;
        cleanupAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Tus:ExpiredUploadsCleanup:Interval", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_validate_and_bind_tus_azure_schema()
    {
        TusAzureStoreOptions.SectionPath.Should().Be("Headless:Tus:Azure");

        var schemaJson = await _ReadSchemaAsync("Headless.Tus.Azure");
        using var doc = JsonDocument.Parse(schemaJson);
        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Tus")
            .GetProperty("properties")
            .GetProperty("Azure")
            .GetProperty("properties");

        props.GetProperty("ContainerName").GetProperty("default").GetString().Should().Be("tus-uploads");
        props.GetProperty("ContainerPublicAccessType").GetProperty("default").GetString().Should().Be("None");
        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);
        schema
            .Validate(
                """{ "Headless": { "Tus": { "Azure": { "ContainerName": "uploads", "ContainerPublicAccessType": "Blob" } } } }"""
            )
            .Should()
            .BeEmpty();
        schema
            .Validate("""{ "Headless": { "Tus": { "Azure": { "ContainerNamee": "uploads" } } } }""")
            .Should()
            .NotBeEmpty();
        schema
            .Validate("""{ "Headless": { "Tus": { "Azure": { "ContainerPublicAccessType": "Bogus" } } } }""")
            .Should()
            .NotBeEmpty();

        var validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Tus:Azure:ContainerName"] = "my-tus",
                    ["Headless:Tus:Azure:ContainerPublicAccessType"] = "Blob",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(validConfig);
        services.AddHeadlessTus(static tus => tus.UseAzure());
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<TusAzureStoreOptions>>().Value;
        options.ContainerName.Should().Be("my-tus");
        options.ContainerPublicAccessType.Should().Be(PublicAccessType.Blob);

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Headless:Tus:Azure:ContainerName"] = "" }
            )
            .Build();
        var invalidServices = new ServiceCollection();
        invalidServices.AddLogging();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessTus(static tus => tus.UseAzure());
        using var invalidProvider = invalidServices.BuildServiceProvider();

        var act = () => invalidProvider.GetRequiredService<IOptions<TusAzureStoreOptions>>().Value;
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Tus:Azure:ContainerName", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_validate_and_bind_tus_cloudflare_r2_schema()
    {
        TusCloudflareR2StoreOptions.SectionPath.Should().Be("Headless:Tus:CloudflareR2");

        var schemaJson = await _ReadSchemaAsync("Headless.Tus.CloudflareR2");
        using var doc = JsonDocument.Parse(schemaJson);
        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Tus")
            .GetProperty("properties")
            .GetProperty("CloudflareR2")
            .GetProperty("properties");

        props.GetProperty("Jurisdiction").GetProperty("default").GetString().Should().Be("Default");
        props.GetProperty("Prefix").GetProperty("default").GetString().Should().Be("uploads/");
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
                    "Tus": {
                      "CloudflareR2": {
                        "AccountId": "acc123",
                        "AccessKeyId": "ak",
                        "SecretAccessKey": "sk",
                        "Bucket": "tus-bucket",
                        "Jurisdiction": "EuropeanUnion"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();
        schema
            .Validate("""{ "Headless": { "Tus": { "CloudflareR2": { "Buckett": "tus-bucket" } } } }""")
            .Should()
            .NotBeEmpty();
        schema
            .Validate("""{ "Headless": { "Tus": { "CloudflareR2": { "Jurisdiction": "Moon" } } } }""")
            .Should()
            .NotBeEmpty();

        var validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Tus:CloudflareR2:AccountId"] = "acc123",
                    ["Headless:Tus:CloudflareR2:AccessKeyId"] = "ak",
                    ["Headless:Tus:CloudflareR2:SecretAccessKey"] = "sk",
                    ["Headless:Tus:CloudflareR2:Bucket"] = "tus-bucket",
                    ["Headless:Tus:CloudflareR2:Jurisdiction"] = "EuropeanUnion",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(validConfig);
        services.AddHeadlessTus(static tus => tus.UseCloudflareR2());
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<TusCloudflareR2StoreOptions>>().Value;
        options.Bucket.Should().Be("tus-bucket");
        options.Jurisdiction.Should().Be(TusCloudflareR2Jurisdiction.EuropeanUnion);

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Tus:CloudflareR2:AccountId"] = "acc123",
                    ["Headless:Tus:CloudflareR2:AccessKeyId"] = "ak",
                    ["Headless:Tus:CloudflareR2:SecretAccessKey"] = "sk",
                }
            )
            .Build();
        var invalidServices = new ServiceCollection();
        invalidServices.AddLogging();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessTus(static tus => tus.UseCloudflareR2());
        using var invalidProvider = invalidServices.BuildServiceProvider();

        var act = () => invalidProvider.GetRequiredService<IOptions<TusCloudflareR2StoreOptions>>().Value;
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Tus:CloudflareR2:Bucket", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_validate_and_bind_tus_filesystem_schema()
    {
        TusFileSystemStoreOptions.SectionPath.Should().Be("Headless:Tus:FileSystem");

        var schemaJson = await _ReadSchemaAsync("Headless.Tus.FileSystem");
        using var doc = JsonDocument.Parse(schemaJson);
        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Tus")
            .GetProperty("properties")
            .GetProperty("FileSystem")
            .GetProperty("properties");

        props.GetProperty("RestrictDirectoryAccess").GetProperty("default").GetBoolean().Should().BeTrue();
        props.GetProperty("OrphanGracePeriod").GetProperty("default").GetString().Should().Be("1.00:00:00");
        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);
        schema
            .Validate(
                """{ "Headless": { "Tus": { "FileSystem": { "BaseDirectoryPath": "/var/lib/tus", "MinimumFreeBytes": 1024 } } } }"""
            )
            .Should()
            .BeEmpty();
        schema
            .Validate("""{ "Headless": { "Tus": { "FileSystem": { "BaseDir": "/var/lib/tus" } } } }""")
            .Should()
            .NotBeEmpty();

        var targetDir = Path.Combine(Path.GetTempPath(), "headless-tus-fs");
        var validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Tus:FileSystem:BaseDirectoryPath"] = targetDir,
                    ["Headless:Tus:FileSystem:RestrictDirectoryAccess"] = "false",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(validConfig);
        services.AddHeadlessTus(static tus => tus.UseFileSystem());
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<TusFileSystemStoreOptions>>().Value;
        options.BaseDirectoryPath.Should().Be(targetDir);
        options.RestrictDirectoryAccess.Should().BeFalse();

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Tus:FileSystem:BaseDirectoryPath"] = "relative/path",
                }
            )
            .Build();
        var invalidServices = new ServiceCollection();
        invalidServices.AddLogging();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessTus(static tus => tus.UseFileSystem());
        using var invalidProvider = invalidServices.BuildServiceProvider();

        var act = () => invalidProvider.GetRequiredService<IOptions<TusFileSystemStoreOptions>>().Value;
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Tus:FileSystem:BaseDirectoryPath", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_validate_and_bind_tus_s3_schema()
    {
        TusS3StoreOptions.SectionPath.Should().Be("Headless:Tus:S3");

        var schemaJson = await _ReadSchemaAsync("Headless.Tus.S3");
        using var doc = JsonDocument.Parse(schemaJson);
        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Tus")
            .GetProperty("properties")
            .GetProperty("S3")
            .GetProperty("properties");

        props.GetProperty("Provider").GetProperty("default").GetString().Should().Be("Aws");
        props.GetProperty("Prefix").GetProperty("default").GetString().Should().Be("uploads/");
        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);
        schema
            .Validate("""{ "Headless": { "Tus": { "S3": { "Bucket": "tus-bucket", "Provider": "S3Compatible" } } } }""")
            .Should()
            .BeEmpty();
        schema.Validate("""{ "Headless": { "Tus": { "S3": { "Buckett": "tus-bucket" } } } }""").Should().NotBeEmpty();
        schema
            .Validate("""{ "Headless": { "Tus": { "S3": { "Provider": "UnknownProvider" } } } }""")
            .Should()
            .NotBeEmpty();

        var validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Tus:S3:Bucket"] = "tus-s3-bucket",
                    ["Headless:Tus:S3:Provider"] = "S3Compatible",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(validConfig);
        services.AddHeadlessTus(static tus => tus.UseS3());
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<TusS3StoreOptions>>().Value;
        options.Bucket.Should().Be("tus-s3-bucket");
        options.Provider.Should().Be(TusS3Provider.S3Compatible);

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Headless:Tus:S3:Prefix"] = "uploads/" }
            )
            .Build();
        var invalidServices = new ServiceCollection();
        invalidServices.AddLogging();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessTus(static tus => tus.UseS3());
        using var invalidProvider = invalidServices.BuildServiceProvider();

        var act = () => invalidProvider.GetRequiredService<IOptions<TusS3StoreOptions>>().Value;
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Tus:S3:Bucket", StringComparison.Ordinal));
    }

    private static async Task<string> _ReadSchemaAsync(string packageName)
    {
        var schemaPath = Path.Combine(_FindRepoRoot(), "src", packageName, "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();
        return await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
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
