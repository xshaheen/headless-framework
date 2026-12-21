// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Blobs;
using Headless.Blobs.Redis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;
using StackExchange.Redis;

namespace Tests;

public sealed class RedisBlobConfigurationSchemaTests
{
    [Fact]
    public async Task should_validate_redis_blob_schema_contents_defaults_and_payloads()
    {
        RedisBlobStorageOptions.SectionPath.Should().Be("Headless:Blobs:Redis");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Blobs.Redis", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Blobs")
            .GetProperty("properties")
            .GetProperty("Redis")
            .GetProperty("properties");

        props.TryGetProperty("ConnectionMultiplexer", out _).Should().BeFalse();
        props.TryGetProperty("LoggerFactory", out _).Should().BeFalse();
        props.TryGetProperty("Serializer", out _).Should().BeFalse();

        props.GetProperty("MaxBulkParallelism").GetProperty("default").GetInt32().Should().Be(10);
        props.GetProperty("MaxBlobSizeBytes").GetProperty("default").GetInt64().Should().Be(10L * 1024 * 1024);

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """{ "Headless": { "Blobs": { "Redis": { "MaxBulkParallelism": 5, "MaxBlobSizeBytes": 1024 } } } }"""
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Blobs": { "Redis": { "exports": { "MaxBlobSizeBytes": 2048 } } } } }""")
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Blobs": { "Redis": { "MaxBulkParallelismm": 5 } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Blobs": { "Redis": { "exports": { "MaxBulkParallelismm": 5 } } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_redis_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Blobs:Redis:MaxBulkParallelism"] = "25",
                    ["Headless:Blobs:Redis:MaxBlobSizeBytes"] = "4096",
                    ["Headless:Blobs:Redis:exports:MaxBlobSizeBytes"] = "8192",
                }
            )
            .Build();

        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(multiplexer);
        services.AddHeadlessBlobs(static blobs =>
        {
            blobs.UseRedis();
            blobs.AddNamed("exports", static i => i.UseRedis());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<RedisBlobStorageOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.ConnectionMultiplexer.Should().BeSameAs(multiplexer);
        defaultOptions.MaxBulkParallelism.Should().Be(25);
        defaultOptions.MaxBlobSizeBytes.Should().Be(4096);

        var namedOptions = monitor.Get("exports");
        namedOptions.ConnectionMultiplexer.Should().BeSameAs(multiplexer);
        namedOptions.MaxBulkParallelism.Should().Be(10);
        namedOptions.MaxBlobSizeBytes.Should().Be(8192);
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_redis_blob_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Blobs:Redis:MaxBulkParallelism"] = "0",
                    ["Headless:Blobs:Redis:exports:MaxBlobSizeBytes"] = "-5",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddHeadlessBlobs(static blobs =>
        {
            blobs.UseRedis();
            blobs.AddNamed("exports", static i => i.UseRedis());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<RedisBlobStorageOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Blobs:Redis:MaxBulkParallelism", StringComparison.Ordinal)
            );

        var namedAct = () => monitor.Get("exports");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Blobs:Redis:exports:MaxBlobSizeBytes", StringComparison.Ordinal)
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
